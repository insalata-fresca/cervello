"""Offline contract tests for cervello-diarize-embed. No live audio, no model download -
the pyannote pipeline layer + ffmpeg decode are faked, so the pure request/response logic
(per-turn segments, per-speaker centroids, L2-normalisation, response shape, error handling,
statelessness) is asserted without the heavy torch/pyannote stack.

Run: pytest diarize-embed/test/
"""

import importlib
import sys
import types
from pathlib import Path

import numpy as np
import pytest

SRC = Path(__file__).resolve().parent.parent / "src"
sys.path.insert(0, str(SRC))

EMBED_DIM = 256


@pytest.fixture()
def app_module(monkeypatch):
    """Import app.py with the heavy deps stubbed so no torch/pyannote/models load."""
    # Stub torch just enough for module import (set_num_threads, from_numpy, device).
    if "torch" not in sys.modules or not hasattr(sys.modules.get("torch"), "_de_stub"):
        torch_stub = types.ModuleType("torch")
        torch_stub._de_stub = True

        class _Tensor:
            def __init__(self, arr):
                self._arr = np.asarray(arr)

            def unsqueeze(self, _axis):
                return _Tensor(self._arr[None, ...])

        torch_stub.set_num_threads = lambda *_a, **_k: None
        torch_stub.from_numpy = lambda a: _Tensor(a)
        torch_stub.device = lambda name: name
        sys.modules["torch"] = torch_stub

    mod = importlib.import_module("app")
    importlib.reload(mod)
    return mod


class _FakeSegment:
    """Stand-in for pyannote.core.Segment (has .start/.end in seconds)."""

    def __init__(self, start, end):
        self.start = start
        self.end = end


class _FakeAnnotation:
    """Minimal stand-in for a pyannote diarization Annotation.

    `turns` is a list of (start, end, label). labels() returns them in first-seen order
    (matching how app.py maps pyannote label strings → s1/s2/… and the embedding row order)."""

    def __init__(self, turns):
        self._turns = turns
        seen = []
        for _s, _e, lab in turns:
            if lab not in seen:
                seen.append(lab)
        self._labels = seen

    def labels(self):
        return list(self._labels)

    def itertracks(self, yield_label=False):
        for s, e, lab in self._turns:
            if yield_label:
                yield _FakeSegment(s, e), None, lab
            else:
                yield _FakeSegment(s, e), None


def test_model_block_reports_pyannote_256(app_module):
    """The served `model` block reports the pyannote stack + the new 256-d embedding dim."""
    assert app_module.EMBED_DIM == EMBED_DIM
    mb = app_module._model_block()
    assert mb == {
        "vad": "pyannote/segmentation-3.0",
        "embed": "pyannote/wespeaker-voxceleb-resnet34-LM",
        "dim": EMBED_DIM,
    }


def test_l2_normalise(app_module):
    v = app_module._l2_normalise(np.array([3.0, 4.0] + [0.0] * (EMBED_DIM - 2), np.float32))
    assert abs(float(np.linalg.norm(v)) - 1.0) < 1e-5
    # zero vector normalises to zero (never NaN)
    z = app_module._l2_normalise(np.zeros(EMBED_DIM, np.float32))
    assert float(np.linalg.norm(z)) == 0.0


def test_l2_normalise_nan_row_emits_zero_vector(app_module):
    """A NaN/inf centroid must collapse to an all-zero vector (clean non-match), never be
    emitted verbatim - a raw NaN row would poison a downstream pgvector cosine query."""
    nan_vec = np.full(EMBED_DIM, np.nan, np.float32)
    out = app_module._l2_normalise(nan_vec)
    assert not np.isnan(out).any()
    assert np.all(out == 0.0)


def test_problem_is_rfc7807(app_module):
    resp = app_module._problem(400, "invalid-audio", "boom")
    assert resp.status_code == 400
    assert resp.media_type == "application/problem+json"


def test_decode_rejects_empty_and_oversize(app_module):
    with pytest.raises(app_module.AudioError):
        app_module._decode_to_wav16k_mono(b"")
    with pytest.raises(app_module.AudioError):
        app_module._decode_to_wav16k_mono(b"x" * (app_module.MAX_AUDIO_BYTES + 1))


def _install_fake_pipeline(app_module, monkeypatch, annotation, embeddings):
    """Wire a fake pyannote pipeline + a fake decode so the endpoint runs end-to-end."""
    monkeypatch.setattr(app_module, "_decode_to_wav16k_mono",
                        lambda b: np.zeros(48000, dtype=np.float32))

    def fake_diarize(_wav):
        return annotation, embeddings

    monkeypatch.setattr(app_module, "_diarize", fake_diarize)
    app_module.MODELS.pipeline = object()  # mark "ready"


def test_response_shape_two_speakers(app_module, monkeypatch):
    """Two speakers, several turns: assert the EXACT contract response shape (segments/
    embeddings/model), per-speaker 256-d L2-normalised centroids, and s1/s2 labelling."""
    from fastapi.testclient import TestClient

    ann = _FakeAnnotation([
        (0.0, 2.0, "SPEAKER_00"),
        (2.0, 4.0, "SPEAKER_01"),
        (4.0, 6.0, "SPEAKER_00"),
    ])
    # pyannote returns one centroid per label in labels() order (SPEAKER_00, SPEAKER_01).
    emb = np.zeros((2, EMBED_DIM), dtype=np.float32)
    emb[0, 0] = 5.0   # speaker s1 direction (unnormalised on purpose)
    emb[1, 1] = 3.0   # speaker s2 direction
    _install_fake_pipeline(app_module, monkeypatch, ann, emb)

    client = TestClient(app_module.app)
    r = client.post("/diarize-embed", content=b"fake-audio-bytes")
    assert r.status_code == 200
    j = r.json()

    assert set(j.keys()) == {"segments", "embeddings", "model"}
    assert j["model"] == {"vad": "pyannote/segmentation-3.0",
                          "embed": "pyannote/wespeaker-voxceleb-resnet34-LM", "dim": EMBED_DIM}
    # three turns → three segments (default min_segment_ms=0 keeps them all)
    assert len(j["segments"]) == 3
    assert [s["speaker"] for s in j["segments"]] == ["s1", "s2", "s1"]
    for seg in j["segments"]:
        assert set(seg.keys()) == {"speaker", "start", "end"}
    # two distinct speakers → two 256-float L2-normalised centroids
    assert len(j["embeddings"]) == 2
    assert [e["speaker"] for e in j["embeddings"]] == ["s1", "s2"]
    for e in j["embeddings"]:
        assert set(e.keys()) == {"speaker", "vector"}
        assert len(e["vector"]) == EMBED_DIM
        assert abs(np.linalg.norm(e["vector"]) - 1.0) < 1e-5


def test_min_segment_ms_filters_short_turns(app_module, monkeypatch):
    """min_segment_ms drops turns shorter than the threshold (advisory post-filter)."""
    from fastapi.testclient import TestClient

    ann = _FakeAnnotation([
        (0.0, 0.3, "SPEAKER_00"),   # 300 ms - dropped at min_segment_ms=1000
        (1.0, 4.0, "SPEAKER_00"),   # 3 s - kept
    ])
    emb = np.zeros((1, EMBED_DIM), dtype=np.float32); emb[0, 0] = 1.0
    _install_fake_pipeline(app_module, monkeypatch, ann, emb)

    client = TestClient(app_module.app)
    r = client.post("/diarize-embed?min_segment_ms=1000", content=b"audio")
    assert r.status_code == 200
    j = r.json()
    assert len(j["segments"]) == 1
    assert j["segments"][0]["start"] == 1.0
    # the speaker still gets a centroid (embeddings are per distinct speaker, not per segment)
    assert len(j["embeddings"]) == 1


def test_no_speech_returns_empty_not_fabricated(app_module, monkeypatch):
    """Zero labels → empty segments + embeddings, never a fabricated speaker."""
    from fastapi.testclient import TestClient

    ann = _FakeAnnotation([])
    emb = np.zeros((0, EMBED_DIM), dtype=np.float32)
    _install_fake_pipeline(app_module, monkeypatch, ann, emb)

    client = TestClient(app_module.app)
    r = client.post("/diarize-embed", content=b"silence")
    assert r.status_code == 200
    j = r.json()
    assert j["segments"] == []
    assert j["embeddings"] == []
    assert j["model"]["dim"] == EMBED_DIM


def test_padded_zero_centroid_is_emitted_not_dropped(app_module, monkeypatch):
    """pyannote may pad a zero centroid for a speaker with no clustered embedding; the row
    is still emitted (zero vector), never invented and never dropped."""
    from fastapi.testclient import TestClient

    ann = _FakeAnnotation([(0.0, 2.0, "SPEAKER_00"), (2.0, 4.0, "SPEAKER_01")])
    emb = np.zeros((2, EMBED_DIM), dtype=np.float32)
    emb[0, 0] = 1.0   # s1 real
    # emb[1] left all-zeros (padded)
    _install_fake_pipeline(app_module, monkeypatch, ann, emb)

    client = TestClient(app_module.app)
    r = client.post("/diarize-embed", content=b"audio")
    j = r.json()
    assert len(j["embeddings"]) == 2
    assert abs(np.linalg.norm(j["embeddings"][0]["vector"]) - 1.0) < 1e-5
    assert float(np.linalg.norm(j["embeddings"][1]["vector"])) == 0.0


def test_undecodable_audio_is_terminal_400(app_module, monkeypatch):
    from fastapi.testclient import TestClient

    def boom(b):
        raise app_module.AudioError("ffmpeg could not decode")

    monkeypatch.setattr(app_module, "_decode_to_wav16k_mono", boom)
    app_module.MODELS.pipeline = object()

    client = TestClient(app_module.app)
    r = client.post("/diarize-embed", content=b"not-audio")
    assert r.status_code == 400
    assert r.headers["content-type"].startswith("application/problem+json")
    assert r.json()["title"] == "invalid-audio"


def test_internal_failure_is_retryable_500(app_module, monkeypatch):
    """An unexpected error inside the pipeline maps to a 500 (retryable engine-side)."""
    from fastapi.testclient import TestClient

    monkeypatch.setattr(app_module, "_decode_to_wav16k_mono",
                        lambda b: np.zeros(16000, dtype=np.float32))

    def kaboom(_wav):
        raise RuntimeError("cuda gremlin")

    monkeypatch.setattr(app_module, "_diarize", kaboom)
    app_module.MODELS.pipeline = object()

    client = TestClient(app_module.app)
    r = client.post("/diarize-embed", content=b"audio")
    assert r.status_code == 500
    assert r.headers["content-type"].startswith("application/problem+json")
    assert r.json()["title"] == "inference-failed"


def test_invalid_params_are_400(app_module, monkeypatch):
    from fastapi.testclient import TestClient

    app_module.MODELS.pipeline = object()
    client = TestClient(app_module.app)
    r = client.post("/diarize-embed?min_segment_ms=notanint", content=b"audio")
    assert r.status_code == 400
    assert r.json()["title"] == "invalid-params"

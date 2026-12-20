"""cervello-diarize-embed: contained Python ML sidecar (memory plane
E2a).

The single deliberate Python ML exception in the cervello data plane (DESIGN §5 stack
honesty; E0.5 §5). It serves ONE endpoint - `POST /diarize-embed` - behind the llm-api
reverse-proxy route `POST /v1/enrich/diarize-embed` on the LLM host. The engine on
cervello-host NEVER calls this directly; it calls the llm-api proxy, which forwards
here on 127.0.0.1:8500 (loopback only).

Contract (single source of truth = owner/cervello-map
openspec/changes/cervello-enrichment-engine/specs/diarize-embed-sidecar/spec.md):

  POST /diarize-embed
    body: raw recording audio bytes (m4a or wav), Content-Type audio/*
          optional query/form params: min_segment_ms, window_ms
    200:  { "segments":   [ { "speaker": "s1", "start": 0.0, "end": 4.2 } ],
            "embeddings": [ { "speaker": "s1", "vector": [ /* 256 L2-normalised floats */ ] } ],
            "model":      { "vad": "pyannote/segmentation-3.0",
                            "embed": "pyannote/wespeaker-voxceleb-resnet34-LM", "dim": 256 } }
    400:  rfc7807 problem+json - undecodable / unusable audio (TERMINAL for the engine)
    500:  rfc7807 problem+json - internal inference failure (the proxy maps our reachability
          failure to a 503 sidecar-unavailable; a 5xx from us is retryable for the engine)

Stack (pyannote quality upgrade, replaces the E0.5 ungated silero-VAD + per-window ECAPA +
scipy-clustering stand-in): pyannote.audio 3.3.x running the GATED
`pyannote/speaker-diarization-3.1` pipeline (segmentation `pyannote/segmentation-3.0` +
embedding `pyannote/wespeaker-voxceleb-resnet34-LM`, 256-d). The pipeline does its own
neural VAD + segmentation + agglomerative clustering end-to-end - it does NOT over-split the
way the per-window-ECAPA + cosine-cut stand-in did (a 2.4 MB clip with ~2–5 speakers
returned 20 speakers on the old path). pyannote is GATED: an HF token is needed ONLY at
BUILD time to download the three model checkpoints (see bake_models.py + Containerfile);
the RUNTIME image loads them offline (HF_HUB_OFFLINE=1) with zero egress and no token.

Confinement (spec: "Transient-audio confinement"): this process persists NOTHING. Audio is
decoded from an in-memory buffer to a private, unlinked temp file used only for the ffmpeg
decode, deleted in a `finally` before the response returns. The decoded waveform is passed
to pyannote in-memory as a `{"waveform", "sample_rate"}` dict - no scratch file, transcript,
or embedding is written to any durable path; embeddings are returned to the caller and are
the engine host engine's to store (pgvector), never this host's. Models are BAKED at build time
(see Containerfile) so there is ZERO runtime egress.
"""

from __future__ import annotations

import logging
import os
import subprocess
import tempfile
from contextlib import asynccontextmanager

import numpy as np
import torch
from fastapi import FastAPI, Request, Response
from fastapi.responses import JSONResponse

# --- constants (the served stack; reported in the `model` block so the engine can gate
#     on model version) ---
# The pyannote 3.1 pipeline bundles neural segmentation (the VAD analogue) + a wespeaker
# embedding. We report both in the `model` block. Keys stay "vad"/"embed" so the wire shape
# of the block is unchanged; only the values + dim change vs the ECAPA stand-in.
DIARIZATION_PIPELINE = "pyannote/speaker-diarization-3.1"
SEGMENTATION_NAME = "pyannote/segmentation-3.0"
EMBED_NAME = "pyannote/wespeaker-voxceleb-resnet34-LM"
# wespeaker-voxceleb-resnet34-LM emits 256-d embeddings (WeSpeaker ResNet34, embed_dim=256).
# Verified from pyannote source (WeSpeakerResNet34(..., 256, ...)). This drives the engine host
# pgvector column dimension (voiceprints.centroid vector(256)) - see the PR migration note.
EMBED_DIM = 256

# Baked model locations (populated at build time - see Containerfile). Pointing the HF cache
# + the local pipeline config at these read-only dirs guarantees no network fetch at runtime.
# INVARIANT: the embedding model path MUST contain the substring "pyannote" so pyannote routes
# to the PyTorch backend, not ONNX (onnxruntime is not installed). pyannote's
# PretrainedSpeakerEmbedding picks the backend by checking whether "pyannote" is a substring of
# the embedding path - our baked path (/opt/models/pyannote/...) satisfies this. Do not rename
# this dir to omit "pyannote".
PIPELINE_CONFIG = os.environ.get(
    "PYANNOTE_PIPELINE_CONFIG", "/opt/models/pyannote/config.yaml"
)

# Defaults for the optional tuning params. pyannote does its own segmentation + clustering,
# so these are advisory hints applied as a post-filter on the emitted turns (kept so the wire
# contract's optional params stay meaningful and the engine's existing calls still work).
DEFAULT_MIN_SEGMENT_MS = 0      # by default keep every pyannote turn (it already filters VAD)
DEFAULT_WINDOW_MS = 0           # 0 == do not re-window pyannote's turns (it segments itself)
TARGET_SR = 16000               # pyannote resamples internally; we hand it 16 kHz mono
MAX_AUDIO_BYTES = 512 * 1024 * 1024  # hard ceiling - reject absurd payloads (terminal 400)

log = logging.getLogger("cervello_diarize_embed")
logging.basicConfig(
    level=os.environ.get("LOG_LEVEL", "INFO"),
    format="%(asctime)s %(levelname)s %(name)s %(message)s",
)

# CPU-only. Never allocate GPU; keep the pipeline on CPU deterministically. The thread count
# is env-driven (the Quadlet sets TORCH_NUM_THREADS to the LLM host-brain vCPU allocation - 12,
# NOT 32; see the role defaults). Default 12 matches the live CT allocation; the image ENV
# provides a fallback.
torch.set_num_threads(int(os.environ.get("TORCH_NUM_THREADS", "12")))
_DEVICE = "cpu"


class AudioError(Exception):
    """Undecodable / unusable audio - TERMINAL (maps to a 400 problem+json)."""


class _Models:
    """Lazily-initialised, process-wide singleton. Loaded once at startup from the BAKED
    on-disk pipeline (no network). Kept on CPU."""

    pipeline = None


MODELS = _Models()


def _load_models() -> None:
    """Load the pyannote speaker-diarization pipeline from the baked local config. Fail
    loudly at startup if the config/checkpoints are absent - a missing model is a build
    defect, not a runtime fetch. HF_HUB_OFFLINE=1 (set in the Containerfile/Quadlet) plus
    the pre-populated HF cache guarantee zero egress; the local config.yaml points
    `segmentation:` + `embedding:` at the baked checkpoint files."""
    # Import here so the (heavy) import cost is at startup, not at module load - the offline
    # contract tests stub torch and monkeypatch the model layer, so they never import this.
    from pyannote.audio import Pipeline

    log.info("loading pyannote pipeline from baked local config %s", PIPELINE_CONFIG)
    if not os.path.isfile(PIPELINE_CONFIG):
        raise RuntimeError(
            f"pyannote pipeline config not found at {PIPELINE_CONFIG} \u2014 the models were not "
            "baked into the image (build defect). The runtime never fetches from HF."
        )
    # from_pretrained(local_config_path) loads a fully-local pipeline: no HF hub call. No
    # use_auth_token here - the token is a BUILD-only secret; runtime is offline + ungated.
    pipeline = Pipeline.from_pretrained(PIPELINE_CONFIG)
    if pipeline is None:
        # from_pretrained returns None on a load failure (e.g. unaccepted gate) instead of
        # raising - treat that as a hard startup failure so we never serve a broken model.
        raise RuntimeError(
            f"pyannote Pipeline.from_pretrained({PIPELINE_CONFIG}) returned None \u2014 the baked "
            "pipeline failed to load (check the baked config.yaml + checkpoint paths)."
        )
    pipeline.to(torch.device(_DEVICE))
    MODELS.pipeline = pipeline
    log.info("pyannote pipeline loaded (CPU) \u2014 sidecar ready")


@asynccontextmanager
async def lifespan(_app: FastAPI):
    _load_models()
    yield
    # No teardown state to flush - nothing is persisted.


app = FastAPI(title="cervello-diarize-embed", lifespan=lifespan)


def _model_block() -> dict:
    """The serving-stack identity block (reported on every 200 + /health)."""
    return {"vad": SEGMENTATION_NAME, "embed": EMBED_NAME, "dim": EMBED_DIM}


@app.get("/health")
def health() -> dict:
    ready = MODELS.pipeline is not None
    return {
        "status": "ok" if ready else "loading",
        "service": "cervello-diarize-embed",
        "model": _model_block(),
        "ready": ready,
    }


def _problem(status: int, title: str, detail: str) -> JSONResponse:
    """rfc7807 problem+json (the contract error shape the engine classifies on)."""
    return JSONResponse(
        status_code=status,
        media_type="application/problem+json",
        content={
            "type": "about:blank",
            "title": title,
            "status": status,
            "detail": detail,
        },
    )


def _decode_to_wav16k_mono(audio_bytes: bytes) -> np.ndarray:
    """ffmpeg-decode arbitrary input (m4a/wav/...) to a float32 mono 16 kHz waveform.

    Uses a private, mode-0600, immediately-unlinked temp file ONLY for the ffmpeg input
    (ffmpeg needs a seekable source for many containers). It is deleted in the `finally`
    before we return - nothing survives the call (confinement)."""
    if not audio_bytes:
        raise AudioError("empty request body \u2014 no audio bytes")
    if len(audio_bytes) > MAX_AUDIO_BYTES:
        raise AudioError(f"audio exceeds {MAX_AUDIO_BYTES} byte ceiling")

    fd, tmp_path = tempfile.mkstemp(prefix="de-", suffix=".src")
    try:
        with os.fdopen(fd, "wb") as fh:
            fh.write(audio_bytes)
        # Decode to raw f32le mono 16 kHz on stdout - no intermediate file written.
        proc = subprocess.run(
            [
                "ffmpeg", "-nostdin", "-hide_banner", "-loglevel", "error",
                "-i", tmp_path,
                "-ac", "1", "-ar", str(TARGET_SR),
                "-f", "f32le", "-",
            ],
            capture_output=True,
            check=False,
        )
        if proc.returncode != 0:
            raise AudioError(
                "ffmpeg could not decode the audio: "
                + proc.stderr.decode("utf-8", "replace")[:300]
            )
        wav = np.frombuffer(proc.stdout, dtype=np.float32)
        if wav.size == 0:
            raise AudioError("decoded audio is empty (no PCM samples)")
        return wav
    finally:
        try:
            os.unlink(tmp_path)
        except OSError:
            pass


def _diarize(wav: np.ndarray):
    """Run the pyannote pipeline on an in-memory 16 kHz mono waveform.

    pyannote's `AudioFile` accepts a mapping `{"waveform": (channel, time) tensor,
    "sample_rate": int}` - channels-first - so we hand it the decoded waveform directly with
    NO scratch file (confinement). `return_embeddings=True` yields a 2-tuple
    `(diarization: Annotation, embeddings: np.ndarray of shape (num_speakers, dim))`, where
    `embeddings[i]` is the representative centroid of the i-th label in `diarization.labels()`
    (pyannote 3.1 re-orders the centroids to that label order - verified from source)."""
    # (channel, time) - a single mono channel. torch tensor, float32.
    waveform = torch.from_numpy(wav.copy()).unsqueeze(0)
    audio = {"waveform": waveform, "sample_rate": TARGET_SR}
    # pipeline(...) delegates to .apply(...); return_embeddings=True → (annotation, ndarray).
    diarization, embeddings = MODELS.pipeline(audio, return_embeddings=True)
    return diarization, embeddings


def _l2_normalise(vec: np.ndarray) -> np.ndarray:
    vec = np.asarray(vec, dtype=np.float32)
    # A NaN/inf row (e.g. a degenerate centroid) must not be emitted verbatim: norm(NaN) is
    # NaN, "norm > 0" is False, so without this the raw NaN vector would fall through to the
    # caller and can poison a downstream pgvector cosine query instead of cleanly non-matching.
    # Collapse NaN/inf to 0 first so it lands in the already-handled zero-vector case below.
    vec = np.nan_to_num(vec, nan=0.0, posinf=0.0, neginf=0.0)
    norm = float(np.linalg.norm(vec))
    if norm > 0:
        vec = vec / norm
    return vec


@app.post("/diarize-embed")
async def diarize_embed(request: Request) -> Response:
    body = await request.body()
    # Optional tuning params (query string; the engine may omit both). Applied as an advisory
    # post-filter on pyannote's turns (min_segment_ms drops shorter turns); window_ms is
    # accepted for wire compatibility but pyannote does its own segmentation so it is a no-op.
    qp = request.query_params
    try:
        min_segment_ms = int(qp.get("min_segment_ms", DEFAULT_MIN_SEGMENT_MS))
        int(qp.get("window_ms", DEFAULT_WINDOW_MS))  # parsed for validation only
    except ValueError:
        return _problem(400, "invalid-params", "min_segment_ms/window_ms must be integers")

    try:
        wav = _decode_to_wav16k_mono(body)
    except AudioError as e:
        # TERMINAL for the engine - do NOT invent segments/embeddings on failure (spec).
        log.info("terminal audio error: %s", e)
        return _problem(400, "invalid-audio", str(e))

    try:
        diarization, embeddings = _diarize(wav)

        labels = list(diarization.labels())
        if not labels:
            # No speech / no speaker detected - a valid, empty result (not an error). The
            # engine gets zero segments + zero embeddings rather than a fabricated speaker.
            return JSONResponse(
                status_code=200,
                content={"segments": [], "embeddings": [], "model": _model_block()},
            )

        # Stable, contract-shaped speaker labels: map pyannote's label strings (e.g.
        # "SPEAKER_00") to the wire "s1", "s2", … in the order pyannote reports them (which is
        # also the row order of the embeddings array - verified from source).
        speaker_of = {label: f"s{i + 1}" for i, label in enumerate(labels)}

        keep_s = min_segment_ms / 1000.0
        segments = []
        for turn, _track, label in diarization.itertracks(yield_label=True):
            if (turn.end - turn.start) < keep_s:
                continue
            segments.append(
                {
                    "speaker": speaker_of[label],
                    "start": round(float(turn.start), 3),
                    "end": round(float(turn.end), 3),
                }
            )

        # Embeddings: ONE L2-normalised centroid per distinct speaker. pyannote already
        # returns one representative centroid per speaker (embeddings[i] ↔ labels()[i]); we
        # L2-normalise so the engine's cosine store gets unit vectors (its pgvector cosine
        # convention). A row may be all-zeros (pyannote pads for speakers with no clustered
        # embedding); a zero vector L2-normalises to zero and is emitted as-is (the engine
        # treats a degenerate centroid as a non-match - it is never a fabricated identity).
        emb_arr = np.asarray(embeddings, dtype=np.float32)
        embeddings_out = []
        for i, label in enumerate(labels):
            vec = _l2_normalise(emb_arr[i]) if i < emb_arr.shape[0] else np.zeros(EMBED_DIM, np.float32)
            embeddings_out.append(
                {"speaker": speaker_of[label], "vector": [float(x) for x in vec]}
            )

        return JSONResponse(
            status_code=200,
            content={
                "segments": segments,
                "embeddings": embeddings_out,
                "model": _model_block(),
            },
        )
    except AudioError as e:
        return _problem(400, "invalid-audio", str(e))
    except Exception as e:  # noqa: BLE001 - internal failure is a 5xx (retryable engine-side)
        log.exception("internal inference failure")
        return _problem(500, "inference-failed", f"internal error: {type(e).__name__}: {e}")
    finally:
        # Belt-and-braces: drop references to the waveform promptly (GC). Nothing is
        # persisted, but we do not want large buffers lingering across requests.
        del body

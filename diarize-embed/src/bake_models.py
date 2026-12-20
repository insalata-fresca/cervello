"""Build-time model baker (run once inside the Containerfile). Downloads the gated pyannote
`speaker-diarization-3.1` pipeline + its two component checkpoints
(`pyannote/segmentation-3.0`, `pyannote/wespeaker-voxceleb-resnet34-LM`) into an on-disk
cache, then writes a fully-LOCAL pipeline `config.yaml` that points at the baked checkpoint
files - so the RUNTIME container fetches NOTHING (zero runtime egress - the confinement +
"models baked at build time" requirement).

The pyannote models are GATED on Hugging Face. Downloading them needs a token, which is a
BUILD-ONLY secret: it is passed to `podman build` as a BuildKit `--secret` mount (id=hf_token)
and read here from /run/secrets/hf_token - it is NEVER an ARG/ENV, never baked into an image
layer, and never printed. The runtime image loads the baked pipeline with HF_HUB_OFFLINE=1 and
no token.

Nothing here runs at request time; it only executes during `podman build`. The runtime process
(app.py) loads `Pipeline.from_pretrained(config.yaml)` fully offline from these baked files.
"""

import os
import pathlib

import torch

# Where the baked pipeline lives inside the image (app.py reads PYANNOTE_PIPELINE_CONFIG).
# INVARIANT: this path MUST contain the substring "pyannote" - pyannote's
# PretrainedSpeakerEmbedding picks the PyTorch vs ONNX backend by checking whether "pyannote"
# is a substring of the embedding model path. Renaming this dir to omit "pyannote" would route
# to the ONNX backend, which is intentionally NOT installed (onnxruntime absent) and would
# break loading. Do not rename.
PYANNOTE_DIR = pathlib.Path(os.environ.get("PYANNOTE_MODEL_DIR", "/opt/models/pyannote"))
PIPELINE_CONFIG = pathlib.Path(
    os.environ.get("PYANNOTE_PIPELINE_CONFIG", str(PYANNOTE_DIR / "config.yaml"))
)
DIARIZATION_PIPELINE = "pyannote/speaker-diarization-3.1"
SEGMENTATION_MODEL = "pyannote/segmentation-3.0"
EMBEDDING_MODEL = "pyannote/wespeaker-voxceleb-resnet34-LM"
EXPECTED_DIM = 256

PYANNOTE_DIR.mkdir(parents=True, exist_ok=True)


def _read_build_secret() -> str:
    """Read the HF token from the BuildKit secret mount (build-time only).

    Order: /run/secrets/hf_token (the BuildKit --secret mount, the intended path) → the
    HF_TOKEN env as a fallback ONLY for local dev builds. The token is never logged."""
    secret_path = os.environ.get("HF_TOKEN_FILE", "/run/secrets/hf_token")
    p = pathlib.Path(secret_path)
    if p.is_file():
        tok = p.read_text().strip()
        if tok:
            return tok
    tok = os.environ.get("HF_TOKEN", "").strip()
    if tok:
        return tok
    raise SystemExit(
        "[bake] no HF token available \u2014 expected the BuildKit secret mount at "
        f"{secret_path} (id=hf_token) or HF_TOKEN in the env for a local build. The pyannote "
        "models are gated and cannot be downloaded without it."
    )


def main() -> None:
    token = _read_build_secret()
    # NEVER print the token or its length.
    print(f"[bake] downloading gated pyannote pipeline {DIARIZATION_PIPELINE}", flush=True)

    from huggingface_hub import hf_hub_download
    from pyannote.audio import Pipeline

    # 1) Materialise the three gated checkpoints into the baked dir as real files. We fetch
    #    them explicitly (rather than only relying on the pipeline's own cache) so the local
    #    config.yaml below can point at concrete, offline-loadable paths inside the image.
    seg_bin = hf_hub_download(
        repo_id=SEGMENTATION_MODEL, filename="pytorch_model.bin",
        token=token, local_dir=str(PYANNOTE_DIR / "segmentation-3.0"),
    )
    emb_bin = hf_hub_download(
        repo_id=EMBEDDING_MODEL, filename="pytorch_model.bin",
        token=token, local_dir=str(PYANNOTE_DIR / "wespeaker-voxceleb-resnet34-LM"),
    )
    print("[bake] segmentation + embedding checkpoints fetched", flush=True)

    # 2) Write a fully-LOCAL pipeline config that references the baked checkpoints by path.
    #    This is the documented pyannote offline pattern: Pipeline.from_pretrained(<config>)
    #    with `segmentation:`/`embedding:` pointing at local files does NO hub call.
    config_text = f"""version: 3.1.0
pipeline:
  name: pyannote.audio.pipelines.SpeakerDiarization
  params:
    clustering: AgglomerativeClustering
    embedding: {emb_bin}
    embedding_batch_size: 32
    embedding_exclude_overlap: true
    segmentation: {seg_bin}
    segmentation_batch_size: 32
params:
  clustering:
    method: centroid
    min_cluster_size: 12
    threshold: 0.7045654963945799
  segmentation:
    min_duration_off: 0.0
"""
    PIPELINE_CONFIG.write_text(config_text)
    print(f"[bake] wrote local pipeline config {PIPELINE_CONFIG}", flush=True)

    # 3) Sanity: load the pipeline OFFLINE from the local config (no token) and prove the
    #    embedding dimension is what the contract + DB migration assume. This runs with the
    #    build-time cache still populated, but from_pretrained(<local config>) does not fetch.
    os.environ["HF_HUB_OFFLINE"] = "1"
    pipeline = Pipeline.from_pretrained(str(PIPELINE_CONFIG))
    assert pipeline is not None, "pipeline failed to load from the baked local config"
    pipeline.to(torch.device("cpu"))

    # Prove the emitted embedding dimension. `_embedding.dimension` is the wespeaker output
    # width; assert it matches the contract (256) so a silent upstream change fails the build.
    dim = int(pipeline._embedding.dimension)  # noqa: SLF001 - build-time sanity only
    assert dim == EXPECTED_DIM, f"unexpected pyannote embedding dim {dim} (expected {EXPECTED_DIM})"
    print(f"[bake] models baked OK (pyannote 3.1, embedding dim={dim})", flush=True)


if __name__ == "__main__":
    main()

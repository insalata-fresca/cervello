# cervello-diarize-embed

The recorded, contained-Python ML **sidecar** for the cervello enrichment engine
(private data plane). The single deliberate Python ML
exception in the cervello data plane, the llm-api is C#/.NET and cannot host PyTorch
without a large rebuild (see the design notes).

## What it is

A stateless FastAPI service serving ONE endpoint, `POST /diarize-embed`, bound to
**loopback only** (`127.0.0.1:8500`) on the **LLM host**. It is fronted by the llm-api
reverse-proxy route `POST /v1/enrich/diarize-embed`. The engine on **cervello-host**
never calls this directly; it calls the llm-api proxy, which forwards here.

```
cervello engine ──▶ the MCP gateway ──▶ the LLM host llm-api  POST /v1/enrich/diarize-embed
                                              │ (reverse proxy, EnrichProxy.cs)
                                              ▼
                                            127.0.0.1:8500  POST /diarize-embed  (THIS sidecar)
```

## Contract

Single source of truth: `owner/cervello-map`
`openspec/changes/cervello-enrichment-engine/specs/diarize-embed-sidecar/spec.md`.

**Request** `POST /diarize-embed`, raw recording audio bytes (m4a or wav) in the body;
optional query params `min_segment_ms` (default 1500) and `window_ms` (default 6000).

**200**
```json
{ "segments":   [ { "speaker": "s1", "start": 0.0, "end": 4.2 } ],
  "embeddings": [ { "speaker": "s1", "vector": [ /* 256 L2-normalised floats */ ] } ],
  "model":      { "vad": "pyannote/segmentation-3.0",
                  "embed": "pyannote/wespeaker-voxceleb-resnet34-LM", "dim": 256 } }
```
- One `segments[]` entry per pyannote speaker turn (`speaker`, `start`, `end` in seconds).
- One `embeddings[]` entry per **distinct speaker** = pyannote's representative centroid,
  L2-normalised (256-d wespeaker-voxceleb-resnet34-LM).
- `model` reports the served stack so the engine can gate on model version. The wire keys
  stay `vad`/`embed`/`dim`; the **dim changed 192 → 256** and the model names changed (this is
  a coordinated change with the engine host engine + pgvector schema, see the PR notes).

**Errors** (rfc7807 `application/problem+json`):
- **400 `invalid-audio`**: undecodable/unusable audio → the engine marks the recording
  `failed_terminal` (do NOT retry; no segments/embeddings are invented).
- **500 `inference-failed`**: internal failure → retryable engine-side. The llm-api
  proxy separately maps sidecar-unreachable to **503 `sidecar-unavailable`**.

## Stack (pyannote: GATED at BUILD only)

- **Pipeline:** `pyannote/speaker-diarization-3.1` (pyannote.audio 3.3.2, CPU). It does
  neural segmentation + embedding + agglomerative clustering end-to-end.
- **Segmentation (VAD analogue):** `pyannote/segmentation-3.0`.
- **Embeddings:** `pyannote/wespeaker-voxceleb-resnet34-LM` (256-d, L2-normalised).
- **Why the change:** the previous earlier ungated stand-in (silero-VAD → ≤6 s windows →
  per-window ECAPA → cosine-cut agglomerative clustering) **over-split badly**, a 2.4 MB clip
  with ~2–5 speakers returned 20 speakers. pyannote's end-to-end pipeline resolves this. It is
  **GATED**: an HF token is needed ONLY at build time to fetch the three checkpoints; the
  runtime image is offline + ungated.

## Confinement invariants

- **Zero runtime egress**: the pyannote pipeline + its two checkpoints are **baked at build
  time** (`bake_models.py`, run in the Containerfile) into `/opt/models/pyannote/*` with a
  local `config.yaml`; runtime loads offline (`HF_HUB_OFFLINE=1`) with no token.
- **Gated models, build-only token**: the HF token (the secret store `cervello/HF_TOKEN`,
  wired as the Forgejo Actions secret `HF_TOKEN`) is passed to `podman build` as a BuildKit
  `--secret id=hf_token`, mounted only for the bake step. It is never a build-arg/ENV, never
  a layer, and never logged.
- **Stateless**: audio is decoded from an in-memory buffer via a private, immediately
  unlinked temp file, deleted before the response returns. No audio/transcript/embedding
  is written to any durable path. Embeddings are the engine host engine's to store (pgvector).
- **CPU-only**: CPU torch wheels; no CUDA in the image.
- **CPU-bounded**: the Quadlet caps CPU (`PodmanArgs=--cpus` + `CPUQuota`) to protect the
  compute host from an unbounded inference loop.

## Deploy

Image-first: CI builds `owner/cervello-map-diarize-embed` → registry → the LLM host
deploy-controller digest-pins the Quadlet. Deployment is a reviewed Ansible role (not included in this bundle).

## Test

`test/test_contract.py`: offline contract + statelessness tests using a synthetic
in-process fake of the model layer (no live audio, no model download). Run with `pytest`.

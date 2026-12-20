# Cervello

Cervello is a personal knowledge engine for meeting recordings. It watches a folder of
recordings, normalises each one into a manifest entry, enriches it (speaker attribution by
voiceprint, transcript correction against a glossary, fact derivation) and proposes changes to a
plain Markdown knowledge map kept in a Git repository. Whatever the engine cannot decide with
enough evidence becomes an "open point" for a human to answer. It never guesses.

This repository is a standalone release of the engine. It builds and tests with public
packages only (nuget.org and PyPI).

## Components

| Path | What it is |
| --- | --- |
| `src/servers/Cervello.Watcher` | Polls a Google Drive folder through an MCP `gdrive` server, stages audio and transcripts content-addressed, pairs them and writes one manifest entry per recording. |
| `src/servers/Cervello.Enrichment` | The enrichment engine library: ports, pipeline stages, decision policy, voiceprint store, knowledge layer and the live adapters behind each port. |
| `src/servers/Cervello.Enrichment.Host` | ASP.NET Core host that drains normalised recordings through the engine and serves the open-points, context-pack and map-read HTTP routes. |
| `src/libs/Sinapsi.Mcp` | Small MCP helpers: a Streamable-HTTP gateway client and server bootstrap. |
| `src/libs/Sinapsi.AgentJwt` | OIDC machine-identity JWT-bearer flow (RFC 7523) with a token cache. |
| `lint` | `cervello-lint`, a deterministic CI tool that enforces the knowledge map rules (sources required, valid refs, no binaries, no raw mail bodies). |
| `diarize-embed` | Python FastAPI sidecar: pyannote diarization plus 256-d speaker embeddings. |
| `test` | xUnit test projects for the three servers. |

## Design principles

- **No fabrication.** Every fact in the map carries a source. `cervello-lint` blocks a change
  that does not.
- **Never guess.** Below the confidence bar the engine asks (an open point) instead of writing.
- **Audio stays local.** Recording bytes and voiceprint centroids never enter Git or leave the
  engine host.
- **Offline by default.** With `CERVELLO_USE_LIVE_ADAPTERS=false` every adapter is an in-memory
  fake: no database, no network.

## Requirements

- .NET SDK 8.0 or later
- Python 3.11 or later for the `diarize-embed` tests
- For live mode only: PostgreSQL with pgvector, an OpenAI-compatible ASR server (for example
  speaches), an LLM API serving `/v1/enrich/*`, a Forgejo or Gitea compatible forge and an MCP
  gateway with a `gdrive` server.

## Build and test

```bash
dotnet build Cervello.sln -c Release
dotnet test Cervello.sln -c Release
```

Tests that need a real PostgreSQL database are skipped unless `CERVELLO_PGVECTOR_IT` is set.

The diarization sidecar tests stub torch and pyannote, so they run without a GPU or a model
download:

```bash
python -m venv .venv && . .venv/bin/activate
pip install numpy==1.26.4 fastapi==0.111.0 httpx python-multipart pytest
python -m pytest -q diarize-embed/test
```

## Configuration

Copy `config.env.example` to `config.env` and adjust it. Each server also ships its own
`config.env.example` with every knob documented. Secrets (database password, bearer tokens,
the machine identity key) are never committed: inject them at deploy time.

## Container images

Each server and the sidecar has a `Containerfile`. Build from the repository root, for example:

```bash
podman build -f src/servers/Cervello.Watcher/Containerfile -t cervello-watcher .
podman build -f src/servers/Cervello.Enrichment.Host/Containerfile -t cervello-enrichment .
podman build -f lint/Containerfile -t cervello-lint lint
```

Building the `diarize-embed` image downloads gated pyannote models and needs a Hugging Face
token supplied as a build secret.

## License

MIT. See [LICENSE](LICENSE).

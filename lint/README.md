# cervello-lint (C#)

Deterministic C# console tool that makes "no fabrication" (`owner/cervello-map`
`DESIGN.md` §1 principle 2) mechanically enforceable. Implements the hard
minimum from `owner/cervello-map`'s `LINT.md`: **R1, R2, R4, R6, R7, R8** as blocking
rules, **R11** as warn-only, and **R3/R9/R10** as phase-gated stubs (inert or
warn-only where mechanically checkable, see each rule class's doc comment).

**This is a CI-time tool, not a persistent service.** It is built as an OCI
image by this repo's Forgejo Actions (image-first) but has **no
Quadlet, no deploy-controller wiring, no running unit**, the `owner/cervello-map`
Actions workflow pulls the published image and runs it once per PR, the same
way any CI job pulls a linter image.

## Usage

```
cervello-lint [--repo <path>] [--config <path>] [--path <glob>] [--diff <range>]
```

- `--repo`: repo root (default: cwd).
- `--config`: path to `.cervello-lint.yaml` (default: `<repo>/.cervello-lint.yaml`).
- `--path`: glob to lint (escape hatch; primary modes are `--diff` and the default).
- `--diff`: git diff range, e.g. `origin/main...HEAD`. **This is how CI invokes it**.
  It lints only files added/modified in the PR, and lets R4 tell a brand-new stub
  dossier apart from a pre-existing one that's merely also touched.
- No `--path`/`--diff`: scans the config's `default_scan_roots` (`map/`,
  `inbox/`, `catalog/` per the Card), useful for a full local sweep.

Exit codes (`LINT.md`): **0** clean · **1** warnings only · **2** blocking.

## Rule set

| Rule | Enforcement here | Notes |
|---|---|---|
| R1 | block | every added/modified timeline line (and every month-file event block) needs ≥1 `source:` ref; warn on `legacy_paths` files |
| R2 | block | every ref uses a registered scheme (`SCHEMAS.md` §1) and parses |
| R3 | inert (no-op) | resolver existence check, requires the host-local resolver (deferred to a later tier) |
| R4 | block | every `[[link]]` resolves to an existing dossier, or a stub (`stub: true`) declared in the same diff; in `--diff` mode a target added in the same change resolves if it is a declared stub or a valid full dossier (passes R8 for its type), and blocks only if it is missing or is a file that is neither |
| R6 | block | no raw RFC-822/Gmail bodies outside `inbox/` (header-block / quoted-printable / >20-line-quote heuristics) |
| R7 | block | no audio files, no files >1 MiB, no base64 blobs >10 KiB |
| R8 | block | dossier frontmatter valid per `SCHEMAS.md` §2/§3 (required fields, valid `updated`); `voice: deleted` persons get no new attribution text |
| R9 | warn (heuristic only) | attribution provenance (deferred to a later tier); a bare "candidate speaker" with no confidence figure warns early |
| R10 | warn (heuristic only) | attention.md redaction (deferred to a later tier); an oversized or header-leaking entry warns early |
| R11 | **warn-only** (initial tier) | pin-on-cite, merged map line citing `drive://`/`gmail://` with no `pin://` warns; blocks once the resolver tier is active |

Rule on/off + thresholds are read from `.cervello-lint.yaml` (repo-versioned in
`owner/cervello-map`, `LintConfig.cs`). Registered ref schemes, default scan roots,
max file size, max base64 blob size, and the RFC-822 quoted-block threshold are
all config-driven, not hardcoded, so they version with the canon per `LINT.md`'s
"Implementation notes".

## Legacy provenance (`legacy_paths`)

`.cervello-lint.yaml` may carry `legacy_paths:`, a list of **exact repo-relative file
paths** (no globs, no frontmatter-based exemption) for verbatim legacy imports whose
historical timeline lines keep informal provenance. On a listed file only, **R1 and R2**
findings are reported as `warn` with the suffix `(legacy provenance, grandfathered)`
instead of `block`; every other rule keeps its severity. Missing key = empty list =
no grandfathering. A listed path that does not exist is itself a `warn` (stale entry,
file `.cervello-lint.yaml`), so the list cannot rot silently.

## Timeline month files (`map/timeline/**/*.md`)

Month files are machine-written, so the lint is strict about their grammar. After the
frontmatter the **only** allowed content is: one H1 `# Timeline <YYYY-MM>`, blank lines,
and event blocks. An event block starts with a heading exactly
`### <YYYY-MM-DDTHH:MM> · <kind> · <title>` at column 0 and runs until the next event
heading or end of file; it holds `- id:`, `- people:`, `- source: <ref> [<ref>...]`,
`- logged:` bullets (up to the first blank line), a blank line, and a free-text body.
`kind` is one of `transcript`, `decision`, `commitment`, `note`, `event`, `session`.

- **R1 (block)**: any other heading (any level, near-misses such as `### 2026-12-01 · note · x`
  without a time, `##`, `####`, a heading with leading spaces, setext headings); any non-blank
  line outside an event block other than the H1 (including legacy `- 2026-12-01 - fact` lines
  and fenced code: a fence hides no stray content and no heading); an unknown `kind` or an invalid date-time; an
  event whose date is not in the file's month; an event with no `- source:` line, or one with
  no ref. Inside an event, a dated bullet is just body text of an event that already needs a
  source. Only the header bullets (up to the first blank line) can supply the `- source:`, and
  a header bullet counts only if it is a real bullet at column 0 (no indentation), outside any
  fenced code block (``` or ~~~) and outside any HTML comment (`<!-- ... -->`, including a
  comment inside the source line itself, whose text is not read).
- **R2**: each ref on the `- source:` line must parse and use a registered scheme
  (`pin`, `drive`, `gmail`, `rec`, `bundle`, `opencloud`, `chat`, or path form).
- **R4**: `[[slug]]` links on `- people:` lines and anywhere in an event (heading, bullets,
  body) are checked like in any dossier: unresolved = `block`, same stub rule.
  `- people: none` is valid.
- **R8**: only month files live under `map/timeline/`: any non-`.md` file there is a `block`.
  Frontmatter needs `type: timeline`, `month: YYYY-MM`, `updated: YYYY-MM-DD`; the file
  name must be `<YYYY-MM>.md`, `month:` must equal it, and the H1 must be
  `# Timeline <same YYYY-MM>`.
- The line-level `- YYYY-MM-DD - ...` heuristics (R1/R2 legacy scan, R11) are not applied to
  month files.

## Config errors

A `.cervello-lint.yaml` that cannot be read (unparseable YAML, a key of the wrong type such as
`legacy_paths` given as a string, a non-boolean rule value) prints one line
`cervello-lint: unusable config ...` and exits **2**. This holds for every key, not only
`legacy_paths`. Also unusable (same one line, exit 2): a duplicate key at any level, and a null,
empty or non-string item in `legacy_paths` or `registered_schemes` (an unquoted `5`, `true`,
`null`, `~`, an empty `-`, a map or a list; quote it to make it a string). An empty or
comment-only file means defaults. `--config <path>` naming a file that does not exist is an
error (one line, exit 2: an explicitly named config fails closed); only the implicit default
`<repo>/.cervello-lint.yaml` being absent means defaults. An option given without a value
(`--config`, `--repo`, `--path`, `--diff`) prints the usage error and exits 2.
`legacy_paths` entries that are absolute or contain a `..` segment are reported as `warn`
(invalid entry, ignored: they grant nothing), like stale entries.

The optional person keys `title`, `team`, `reports_to`, `linkedin`, `tier`,
`last_seen`, `migrated_from`, `stub` are accepted by R8.

## Design notes

- **`R4`'s added-vs-modified distinction** requires `--diff`: in that mode the
  tool separately resolves `git diff --diff-filter=A` to know which dossier
  files are genuinely new, so a link to a **pre-existing, merely-touched**
  dossier never wrongly demands `stub: true`, and a newly added target is accepted
  when it is a declared stub or a complete R8-valid dossier (two full dossiers added
  together may link to each other, as in a full scan). In non-diff (full-scan) modes
  there's no such distinction available, so R4 falls back to disk-existence
  only there, see `Rules/R4WikiLinkResolves.cs`.
- **Fenced code blocks and doc prose are not map content.** Lines inside
  ` ``` ` fences, and prose that merely *mentions* the timeline-line/`[[link]]`
  grammar (as `LINT.md`/`SCHEMAS.md`/`timeline.md`'s own header commentary
  does), are excluded from R1/R2/R4/R11's line scan, see
  `MarkdownFences.cs` and `R4WikiLinkResolves.IsInsideLinkSection`.
  `map/people/_TEMPLATE.md` and `map/threads/_TEMPLATE.md` are excluded
  entirely (`LintFile.IsTemplateFile`).
- **No resolver in bare CI.** `LINT.md`: "resolver existence-checks call the
  host-local resolver when running on the memory-plane host, and degrade to
  scheme/parse checks only when run in bare CI." This tool implements exactly
  the scheme/parse tier (R2); R3 (full existence) is a wired no-op until a
  resolver exists.

## Tests

`test/CervelloLint.Tests/`: xUnit. Fixture-based: `Fixtures/pass/` (clean map),
`Fixtures/pass_stub/` (a valid new stub dossier), and one `Fixtures/fail_r*/`
per blocking rule, plus unit tests for R4's stub-resolution edge cases
(including a real git-repo diff-range end-to-end proof), R11's warn-only
guarantee, exit-code aggregation, and config parsing/fallback.

```
dotnet test lint/test/CervelloLint.Tests
```

## Build

```
dotnet build lint/src/CervelloLint
dotnet run --project lint/src/CervelloLint -- --repo <path-to-cervello-checkout>
```

# Fixtures and expected answers

Everything here is **invented** (names, jobs, sentences). Contract: `../../cervello-memoria-contract.md`. `gen_fixtures.py` (stdlib Python)
regenerates every JSON file, the two repo trees and `seed.history.jsonl`; edit the generator, never the outputs. `march/march-scenario.sql` is a standalone SQL check of the DDL (32 checks, all `ok = t` on PostgreSQL 17).

## 0. How a test uses these files

- **Clock** `2026-12-02T09:12` (Europe/Zurich). Requests carry `logged_at` where the clock matters.
- **Seed**: `seed.history.jsonl` is a full history export (format `cervello-mem-export/2`, contract section 11, head = 3, includes the vocabulary and normalisation vectors). Load it with `POST /v3/import-history` into an empty schema.
  It holds: revision 1 = chart `alpha` import (7 member rows, 3 units, operator `self` on Tomas Berg), revision 2 = chart `beta` import (7 rows, 3 units, 2 candidate `same_as` links, both `proposed`). Every member row is its own provisional entity (`entity_key` namespace `chart_row`),
  revision 3 = six events with 18 participations (one participant is the mention "Fred"). Entities: 14 persons, 6 org units, 6 events. Counts are in `head.response.json`.
- **Pairs** `<name>.request.json` / `<name>.response.json` run against the seed (head 3) **independently**, unless in a folder: `seq-merge/` and `march/` run in file-name order against the seed / an empty schema respectively.
- **Matching**: compare JSON values, key order ignored. A string `"<id:x>"` in an expected response matches any freshly minted id whose prefix is `x_` (`s` statement, `e` entity, `w` review, `x` retraction, `i` import, `n` evidence); the same placeholder appearing twice need not match the same id.
  `{{march-01.results[0].statement}}` in a request is replaced by that value from the earlier response of the same folder. All other ids are fixed by the seed and must match exactly.
- Ids: persons `e_...a001-a007` (alpha: Marta Quill, Iris Valdez, Tomas Berg, Noor Fenwick, Dario Lenz, Jo Marek, Tomas Lindqvist), `e_...b001-b007` (beta: Wanda Oyelaran, Iris Valdez, Pavel Rho, Ines Calloway, Jo Marek, Henrik Sato, Lea Abate), units `e_...c001-c003` (Alpha Desk, Analytics, Operations) and `e_...c004-c006` (Beta Desk, Quant, Risk); events `e_...d001-d006`; mention `m_...f001`.
- **Repo trees** for the import routes (read through `IRepoFiles`, mounted as the repo root of the test): `repo-1/` holds `org/org_chart.json` (snapshot 1) and `map/people/*.md` (two dossiers); `repo-2/` holds `org/org_chart.json` (snapshot 2). `import-org-1` runs on `repo-1`, `import-org-2` on `repo-2` after the seed, `import-dossiers` on `repo-1`. `expected_sha256` in the requests is the sha256 of those files' bytes.
- Structure deliberately exercised: two people sharing a first name (Tomas Berg, Tomas Lindqvist); one person in two charts (Iris Valdez, alpha Analytics and beta Quant); one homonym pair that is in fact two people (Jo Marek, alpha Operations and beta Risk). The source cannot tell the last two cases apart, so **both become candidate links** and neither is accepted; the operator accepts or rejects them in one `review` batch.

## 1. The March scenario (peer review), `march/`

`P` reports to someone. The harness finds ids of P, A, B, C through `entity_key` namespace `march`. Revisions: 1 = Feb 1, 2 = Mar 1, 3 = Mar 10, 4 = Mar 15.

| rev | recorded | write |
|---|---|---|
| 1 | Feb 1 | `reports_to(P, A)`, start day Jan 1, end `last_seen` Feb 1 (explicit; statement S1) |
| 2 | Mar 1 | correction: S1 retracted whole, `reports_to(P, B)` from Jan 1, last seen Mar 1 (S2, `corrects` S1); operator evidence on S2 and on the retraction |
| 3 | Mar 10 | `reports_to(P, C)` from Mar 5, last seen Mar 10 (S3); S2 retracted on `[Mar 5, infinity)` |
| 4 | Mar 15 | undo of revision 2. First attempt (`04a`): `confirmation_required`, code `dependents`: revision 3 acts on S2, and restoring S1 overlaps from Mar 5. Second (`04b`) acknowledges revision 3 and limits the restoration of S1 to `(-infinity, Mar 5)`. Written: S2 retracted whole; S1's retraction lifted ONLY before Mar 5; the evidence rows added by revision 2 voided (history kept) |

Expected FULL visible set of `reports_to` of P (class in brackets), at every pair; the SQL check asserts all 16:

| valid on | rev 1 (known Feb 2) | rev 2 (Mar 2) | rev 3 (Mar 12) | rev 4 (now) |
|---|---|---|---|---|
| Feb 15 | A (possible, carried) | B (supported) | B (supported) | A (possible, carried) |
| Mar 4 | A (possible) | B (possible, carried) | B (possible) | A (possible) |
| Mar 5 | A (possible) | B (possible) | C (supported) | C (supported), **A not visible** |
| Mar 6 | A (possible) | B (possible) | C (supported) | C (supported), **A not visible** |

`march/march-scenario.sql` also checks: the history of S1 (asserted, evidence, review, `corrected_by`, retraction with its evidence, `retraction_lifted`); evidence in force 3 at rev 3 and 1 at rev 4; negation (a `member_of` affirmed on Oct 12 and a `negated` one on Dec 2: possible on Dec 5 at rev 5, absent at rev 6, supported on Oct 12 at rev 6, possible on Nov 1); and the wording rows of section 2.

## 2. Time verdicts (contract 3.3, verified by `march/march-scenario.sql` against `mem.time_verdict`)

| stored row (said 2026-12-02) | question date | class / reason |
|---|---|---|
| "since yesterday": start day Dec 1, end `last_seen` Dec 2 | Dec 1 / Dec 2 | supported in_range / supported in_range |
| "changed role yesterday" (a note): start day Dec 1, end `open` | Dec 2 | possible open_ended (a transition note, never supported) |
| "recently": start `approx` (no window), end `open` | Dec 2 / Dec 9 | **unknown dates_unknown** / unknown dates_unknown (the logging day does not support it) |
| "no longer works with Luca": negated, start unknown, end `last_seen` Dec 2 | with an affirmed `last_seen Oct 12` claim: Dec 5 | the affirmed claim is demoted (no longer visible); on Oct 12 it stays supported |
| "ended at an unknown date" (start unknown, end `unknown`) | Dec 5 | unknown dates_unknown |
| "since July": start month 2026-07, end `last_seen` Dec 2 | Jul 15 / Jul 31 | possible in_window / supported in_range |
| snapshot observed Oct 12: start unknown, end `last_seen` Oct 12 | Oct 12 / Nov 1 | supported observed / possible carried |
| same, plus a later snapshot observing the row on Nov 20 | Nov 20 | supported observed |
| "2024 to 2025": start year 2024, end year 2025 | 2025-06-01 | possible in_window |

## 3. Tool pairs

| pair | what it shows |
|---|---|
| `resolve.first-name-with-context` | "Tomas" with context Dario Lenz, meeting 2026-12-01 (event `d006` excluded): Tomas Lindqvist is `high` (3 shared events in the 90 days before, reports to Dario, `P = 0`), Tomas Berg `medium` (1 event, `P = 3` through the unit tree) |
| `resolve.accented-full-name` | "iris valdéz" (accent folded): ONE candidate holding both Iris Valdez entities, `identity.status = candidate_group`, label `medium`, `suggested_action = ask_operator`; the link is named, nothing is merged |
| `resolve.unknown-name` | no candidate, `new_entity_hint = true` |
| `recall.person-as-of-snapshot-date` | Iris Valdez (alpha) as of 2026-10-12: every imported statement `supported`, reason `observed` (the snapshot date); the candidate link shown as `proposed`, not authoritative |
| `recall.person-depth-1` | Dario Lenz today: statements `possible` (carried since Oct 12), 8 related entities (unit, boss, two reports, four events), none above the bounds |
| `explain.statement` | the job title of Iris Valdez (alpha): source record with its original row, history, review |
| `explain.change-set` | revision 3: counts and items |
| `explain.candidate` | why Iris Valdez (beta) is a candidate for "iris valdéz": the reasons of resolve plus the link evidence |
| `remember.assert-vague-time` | "moved to another team recently": `note` on Iris (beta), start `approx` without window, end `open`, wording kept, revision 4; it is unknown at every date |
| `remember.preview` | same operation with `confirm = false`: `preview`, `ids_final = false`, head stays 3 |
| `remember.merge-needs-confirmation` | an agent-only `merge`: `confirmation_required`, code `identity_change`, nothing written |
| `remember.correct-needs-confirmation` | an agent-inference-only `correct` of an imported statement: code `confirmed_statement` |
| `seq-merge/` | 01 merge with the operator's words (revision 4); 02 resolve: `accepted_group`, `high`; 03 undo of revision 4 (no dependents; revision 5); 04 resolve: back to `candidate_group`, `medium` |
| `head.response.json` | `GET /v3/head` on the seed |

Other behaviours the tests must cover without a file: replaying `remember.assert-vague-time` with the same key answers the stored result with `replayed: true` and writes nothing; the same key with a different operation list answers `409 idempotency_conflict`;
a `rejected` review on a `same_as` link stops the grouping in resolve; an `expected_revision` below head answers `409 stale_revision`; a `retract` with a range ends only `[from, to)` in `recall` with `as_of`; `review` with `targets` accepts many links in one batch (needs one operator statement, attached to each review); an `undo` whose restoration overlaps a later write without `restore_limits` is `confirmation_required`; a reviewed statement later re-reviewed is not overwritten by an undo of the earlier review; two concurrent identical `remember` calls produce one change-set.

## 4. Imports

- `import-org-1.*` (on `repo-1`) is the request that produced revisions 1 and 2 of the seed (alpha declared complete, beta not; operator = Tomas Berg, Analytics); counts: alpha 57 statements, beta 56 plus 2 candidate links = 58. Each of the 14 rows is its own entity.
- `import-org-2.*` (on `repo-2`, after the seed) is a second snapshot observed 2026-11-20 (alpha complete, beta not). Matching is by (unit, normalised name); no homonyms share a unit in the fixture, so `ambiguous` is 0. Alpha: `added 1` (Rosa Delgado), `removed 1` (Tomas Lindqvist), `changed 1` (Noor Fenwick's job title becomes Senior Analyst), `unchanged 5`.
  Resolved diff alpha: Noor's job title gets a new statement with start `approx` window 2026-10-13..2026-11-20 and the old one a range retraction `[2026-11-20, infinity)`; Tomas Lindqvist's `member_of`, `job_title`, `site`, `contract_kind`, `is_external` and derived `reports_to` are retracted from 2026-11-20 (alpha is complete; his `name` stays); Rosa is a new occurrence with 6 statements plus a derived `reports_to`; 43 evidence rows are added, each to a claim whose value the row still holds. Beta (not complete): Lea Abate absent: `removed 1`, **nothing is ended**; 44 evidence rows. Follow-up reads: Noor's job title on 2026-11-20 is "Senior Analyst" (supported); on 2026-10-12 it is "Analyst" (supported).
  Tests to add without a file: (a) swap the order of two homonymous rows in one unit: no claim changes; (b) a member present at D1, omitted by an incomplete D2 and by a complete D3: ended at D3; (c) a snapshot observed before an already imported later one is imported late: no existing statement changes, its removals end at the later observation.
- `import-dossiers.*` (on `repo-1`, `repo_dir` `map/people`) imports two invented dossiers: 17 statements, 2 candidate links (the first dossier's name equals both Iris Valdez occurrences; the second matches nobody); the empty `## Timeline` section writes nothing.
- Git events import: no fixture file; the test builds a two-month `map/timeline` in memory with 3 events, 2 naming slugs registered by the dossier import and 1 an unknown slug (a mention), runs the importer twice and expects the second run to write no statement.

## 5. Round trip (contract section 11)

Import `seed.history.jsonl`, export, compare bytes with the file; then compare READ equivalence on the original and the restored copy (contract 11: the fixed battery of resolve, recall, explain, `resolved_at` at every `march/queries.json` pair, `events_of`, `identity_closure`, `statement_history`); run every `*.request.json` against the imported copy and compare to its `*.response.json`; run `march/` on a second empty copy. Importing under another `semantic_version` or vocabulary is `409 semantics_mismatch`. A footer that does not match the lines is `400 bad_footer`; a second `import-history` into a non-empty layer is `409 not_empty`.

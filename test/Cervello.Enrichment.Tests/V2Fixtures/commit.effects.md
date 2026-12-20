# Commit effects of the fixture (normative)

Input: `commit.request.json` (the 9.4 decisions rendered to `attributed.md`), run against the fixture
store (`people/*.md` and `timeline/2026-11.md`, mounted at `map/people/` and `map/timeline/`, nothing
else), clock `2026-12-02T09:12`, `logged_by` `claude`, `tool` `cervello_transcript_save`.

## Backend: `POST /v2/transcripts/commit`

Git writes, in this order (each one Forgejo contents call), the file bytes being the files of
`expected/` of this folder (SHA-256 in the second column):

| # | path in `owner/cervello-map` | action | expected file | sha256 |
|---|---|---|---|---|
| 1 | `transcripts/2026/2026-12-01_0931_marta-paolo.md` | created | `expected/transcripts/2026/2026-12-01_0931_marta-paolo.md` (identical to `attributed.md`) | `6cc86d2adb23d338a6edd65a693aa23ec697d7029e87147ff887009abff06214` |
| 2 | `map/timeline/2026-12.md` | created | `expected/map/timeline/2026-12.md` | `02d2e26720d70bb00822a6f04edaa7a7abc9fd25ea75313270c41fe0baeac3ab` |
| 3 | `map/people/marta-rinaldi.md` | updated | `expected/map/people/marta-rinaldi.md` | `7f7472cf9a4a0efbdaf7da85d60e2f0548a4f36b82cdcf7bb604097bfe78f243` |
| 4 | `map/people/paolo-bianchi.md` | updated | `expected/map/people/paolo-bianchi.md` | `51a3be7beb0ed7b9106b889d7de26e7625455fab2f6c0cbeb621fc23a80e8e63` |

Events: `ev_2026-12-01_0931_marta-paolo` (transcript) and `ev_20261201T0931_593b9625` (decision). The hash input of the
second is the five fields `decision`, `2026-12-01T09:31`, `Supplier contract signing moved to next Monday`,
`marta-rinaldi,paolo-bianchi`, `opencloud://cervello/transcripts/2026/2026-12-01_0931_marta-paolo/attributed.md` joined by `\n`, no trailing newline.

In the two people files only `last_seen` (`2026-11-28` becomes `2026-12-01`, `2026-11-26` becomes
`2026-12-01`) and `updated` (becomes `2026-12-02`) change. Response: `commit.response.json`.

A second identical request: `status: "unchanged"`, every `action` `unchanged`, no write. The same
`transcript_id` with another `raw_sha256`: `400 id_conflict`, nothing written. The same request with
`status: "needs_review"` after this commit (body of `commit.none.request.json`): `status: "unchanged"`, `kept: "attributed"`.

## Mode `none` (raw item without clean version)

`commit.none.request.json` against the same store writes the index copy `expected.none/transcripts/2026/2026-12-01_0931_marta-paolo.md`
(identical to `attributed.none.md`, status `needs_review`), `expected.none/map/timeline/2026-12.md`
(one transcript event whose text is `Transcript archived, speaker attribution still to do.`, `logged` line
`claude:cervello_inbox_process @ 2026-12-02T09:12`) and the same two people updates.

## Bridge: `cervello_transcript_save(confirm=true)` against the inbox of 9.2

Fake OpenCloud with the inbox of 9.2, fake backend answering from these files. The calls, in this order
(reads included; any other order or extra write is a failure):

1. `META` + `READ` `cervello/inbox/{stem}.txt`; `POST /v2/transcripts/render` (mode `decisions`; response `render.response.json`).
2. `WRITE` `cervello/inbox/{stem}.decisions.json` (bytes of `decisions.json`), `WRITE` `cervello/inbox/{stem}.attributed.md` (bytes of `attributed.md`).
3. `LIST` `cervello/inbox`; `READ` raw; `READ` decisions; `POST /v2/transcripts/render` again; `POST /v2/transcripts/commit` (body `commit.request.json`).
4. `MKDIR` `cervello/transcripts/2026/2026-12-01_0931_marta-paolo`; `WRITE` its `attributed.md`; `MOVE` the inbox decisions file to `<archive>/decisions.json`; (no audio); `DELETE` the inbox `.attributed.md`; `MOVE` the raw to `<archive>/original.txt`.

where `{stem}` is `Dec 1 at 09.31 Marta Paolo`. Afterwards `cervello/inbox/` is empty and the result is
`bridge.save.result.json`. With an audio file `Dec 1 at 09.31 Marta Paolo.m4a` in the inbox, one more step sits between
the decisions move and the `DELETE`: `MKDIR cervello/audio/2026`, `MOVE` it to `cervello/audio/2026/2026-12-01_0931_marta-paolo.m4a`.

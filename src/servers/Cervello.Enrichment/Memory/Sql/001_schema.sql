-- Cervello knowledge layer: schema `mem` (PostgreSQL 17, database `cervello` on cervello-host).
-- Contract: docs/design/cervello-memoria-contract.md (section 1 is the reading guide for this file).
-- Revision 2 (review K0r): polarity, explicit supported observation dates, range-limited restoration, evidence on every action.
-- Idempotent: every statement is `create ... if not exists`, `create or replace`, or `on conflict do nothing`.
-- It is migration 001 of the runner (package A, contract section 12). It never touches an existing table
-- outside schema `mem`. Append-only: no row of the ledger tables is ever updated or deleted (triggers at the end).

create extension if not exists pg_trgm;      -- trusted extension: the database owner may create it
create extension if not exists unaccent;     -- trusted extension
create extension if not exists btree_gist;   -- trusted extension (reserved for range indexes; no table uses it yet)

create schema if not exists mem;

-- ---------------------------------------------------------------------------------------------
-- Housekeeping
-- ---------------------------------------------------------------------------------------------
create table if not exists mem.schema_migration (
  version    int primary key,
  name       text not null,
  sha256     text not null,
  applied_at timestamptz not null default now()
);

-- The single write boundary (contract 5.3): a writer locks this one row (`select ... for update`), so change-sets are
-- serialised, revisions are gapless and a reader that reads `revision` in its snapshot sees every row up to it.
create table if not exists mem.ledger_head (
  singleton boolean primary key default true check (singleton),
  revision  bigint  not null default 0
);
insert into mem.ledger_head (singleton, revision) values (true, 0) on conflict do nothing;

-- Pins what historical reads mean (contract 11): bumped by a migration that changes predicate_def, mem.norm or the time rules.
create table if not exists mem.semantics (
  singleton  boolean primary key default true check (singleton),
  version    int not null,
  norm_rule  text not null
);
insert into mem.semantics (singleton, version, norm_rule) values (true, 1, 'mem.norm/1: lower(unaccent(t)), runs of non-alphanumerics to one space, trimmed') on conflict do nothing;

-- Accent-, case- and punctuation-insensitive form of a text. All name matching goes through it.
create or replace function mem.norm(t text) returns text language sql immutable parallel safe as $$
  select nullif(btrim(regexp_replace(regexp_replace(lower(public.unaccent('public.unaccent'::regdictionary, t)),
                      '[^[:alnum:]]+', ' ', 'g'), '\s+', ' ', 'g')), '')
$$;

-- ---------------------------------------------------------------------------------------------
-- The ledger: one row per write (M5). `revision` is the ordered knowledge-time clock.
-- ---------------------------------------------------------------------------------------------
create table if not exists mem.change_set (
  revision          bigint primary key check (revision > 0),
  id                uuid not null unique,
  recorded_at       timestamptz not null,
  actor             text not null,                       -- a label ('operator', 'import:org-chart'); never a name or content
  source            jsonb not null,                      -- where the knowledge came from (M5): {"type":"chat","ref":"chat://claude/2026-12-02"} | {"type":"import","ref":"import:<id>"}
  interface         text not null check (interface in ('claude', 'chatgpt', 'other', 'import', 'system')),
  tool              text not null,                       -- cervello_remember, cervello_transcript_save, import.org-chart, ...
  kind              text not null check (kind in ('write', 'import', 'undo', 'history_import')),
  idempotency_key   text not null unique check (length(idempotency_key) between 8 and 200),
  request_sha256    text not null check (request_sha256 ~ '^[0-9a-f]{64}$'),   -- canonical digest of the request (contract 5.2)
  expected_revision bigint,
  undo_of           bigint references mem.change_set (revision),
  summary           jsonb not null default '{}'::jsonb,  -- counts only
  result            jsonb not null                       -- the committed response, replayed verbatim on an idempotent retry
);
create index if not exists change_set_undo_of_idx on mem.change_set (undo_of) where undo_of is not null;

-- ---------------------------------------------------------------------------------------------
-- Entities, mentions, external keys (M1, M7)
-- ---------------------------------------------------------------------------------------------
create table if not exists mem.entity (
  id          uuid primary key,
  kind        text not null check (kind ~ '^[a-z][a-z0-9_]{0,39}$'),   -- open vocabulary: person, org_unit, event, project, ...
  created_provisional boolean not null default false,                   -- CREATION state only: made from a name or a source row, not yet matched; current status is derived (mem.entity_status)
  change_set  bigint not null references mem.change_set (revision)
);
create index if not exists entity_kind_idx on mem.entity (kind);

-- A stable external key of an entity: ('chart', 'alpha|iris valdez'), ('slug', 'marta-rinaldi'), ('legacy_event', 'ev_...').
create table if not exists mem.entity_key (
  namespace  text not null,
  key        text not null,
  entity     uuid not null references mem.entity (id),
  change_set bigint not null references mem.change_set (revision),
  primary key (namespace, key)
);
create index if not exists entity_key_entity_idx on mem.entity_key (entity);

-- An unresolved reference: the words as they appeared, with where they appeared. A statement may have it as subject.
create table if not exists mem.mention (
  id         uuid primary key,
  surface    text not null check (length(surface) between 1 and 200),   -- the words as written
  kind_hint  text,
  context    jsonb not null default '{}'::jsonb,
  change_set bigint not null references mem.change_set (revision)
);
create index if not exists mention_norm_idx on mem.mention (mem.norm(surface));

-- ---------------------------------------------------------------------------------------------
-- Documents (D3): exact revisions of bytes that live in OpenCloud (or git for dossiers). No text is copied here.
-- ---------------------------------------------------------------------------------------------
create table if not exists mem.document (
  id           uuid primary key,
  kind         text not null,                        -- transcript, note, dossier, org_chart, ...
  archive_path text not null unique,                 -- opencloud://cervello/transcripts/2026/<id>/attributed.md | git:map/people/<slug>.md
  change_set   bigint not null references mem.change_set (revision)
);
create table if not exists mem.document_revision (
  id         uuid primary key,
  document   uuid not null references mem.document (id),
  sha256     text not null check (sha256 ~ '^[0-9a-f]{64}$'),
  bytes      bigint,
  change_set bigint not null references mem.change_set (revision),
  unique (document, sha256)
);

-- ---------------------------------------------------------------------------------------------
-- Imports and their immutable source records (M8)
-- ---------------------------------------------------------------------------------------------
create table if not exists mem.import (
  id              uuid primary key,
  change_set      bigint not null unique references mem.change_set (revision),
  kind            text not null check (kind in ('org_chart', 'dossiers', 'git_events', 'calendar')),
  scope           text not null,                      -- 'chart:alpha', 'dossiers', 'git:map/timeline', 'calendar:exchange'
  file_sha256     text not null check (file_sha256 ~ '^[0-9a-f]{64}$'),
  observed_on     date not null,                      -- the date the source state was observed (M8)
  complete        boolean not null,                   -- declared complete for `scope`: an omitted row may end a membership
  previous_import uuid references mem.import (id),    -- the previous import of the same scope, if any
  meta            jsonb not null default '{}'::jsonb  -- source file name, url, last_modified, counts
);
create index if not exists import_scope_idx on mem.import (scope, observed_on);

create table if not exists mem.source_record (
  id              uuid primary key,
  import          uuid not null references mem.import (id),
  record_key      text not null,                      -- stable inside the scope (contract 9.1): the join key of a second snapshot
  path            text not null,                      -- where in the source, e.g. 'charts[0].root.units[1].members[2]'
  original        jsonb not null,                     -- the row as read, untouched
  original_sha256 text not null check (original_sha256 ~ '^[0-9a-f]{64}$'),
  unique (import, record_key)
);
create index if not exists source_record_key_idx on mem.source_record (record_key);

-- ---------------------------------------------------------------------------------------------
-- Events: the core is one append-only row per version; participation is statements (predicate participated_in).
-- ---------------------------------------------------------------------------------------------
create table if not exists mem.event_version (
  id                uuid primary key,
  event             uuid not null references mem.entity (id),          -- an entity of kind 'event'
  change_set        bigint not null references mem.change_set (revision),
  void              boolean not null default false,                     -- true: the event is withdrawn as of this revision
  kind              text,                                               -- transcript, decision, commitment, note, event, session, meeting, ...
  occurred_at       timestamp,                                          -- local wall clock (Europe/Zurich); date part is used when precision is coarser
  occurred_prec     text check (occurred_prec in ('minute', 'day', 'month', 'year', 'unknown')),
  occurred_on       date generated always as (occurred_at::date) stored,
  title             text,
  summary           text,
  document_revision uuid references mem.document_revision (id),
  locator           jsonb,
  unique (event, change_set),
  check ((void and kind is null and occurred_at is null and title is null)
      or (not void and kind is not null and occurred_prec is not null and title is not null
          and ((occurred_prec = 'unknown') = (occurred_at is null))))
);
create index if not exists event_version_event_idx on mem.event_version (event, change_set desc);
create index if not exists event_version_day_idx on mem.event_version (occurred_on) where not void;

-- ---------------------------------------------------------------------------------------------
-- Statements (M2, M3, M5): the unit of knowledge. Immutable.
-- Valid time (contract 3.1): start and end each have a precision and an interval of possible dates.
-- `anchor` is the logging or wording date: it ORDERS and BOUNDS, it never makes a date supported.
-- A date is supported only by an explicit range, an explicit last_seen date, or an import observation date.
-- ---------------------------------------------------------------------------------------------
create table if not exists mem.statement (
  id              uuid primary key,
  change_set      bigint not null references mem.change_set (revision),
  seq             int    not null,
  subject_entity  uuid references mem.entity (id),
  subject_mention uuid references mem.mention (id),
  predicate       text not null check (predicate ~ '^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)*$' and length(predicate) <= 80),
  polarity        text not null default 'affirmed' check (polarity in ('affirmed', 'negated')),   -- negated: the claim does NOT hold
  value_kind      text not null check (value_kind in ('entity', 'literal', 'text', 'unknown', 'none')),
  value_entity    uuid references mem.entity (id),
  value_literal   jsonb,
  value_text      text,
  qualifiers      jsonb not null default '{}'::jsonb check (jsonb_typeof(qualifiers) = 'object'),
  scope_key       text generated always as (coalesce(qualifiers ->> 'scope', '')) stored,
  value_norm      text generated always as (case when value_kind = 'text' then mem.norm(value_text) end) stored,
  basis           text not null check (basis in ('declared', 'observed', 'inferred')),
  certainty       text not null default 'firm' check (certainty in ('firm', 'likely', 'tentative', 'doubtful')),
  corrects        uuid references mem.statement (id),
  vf_prec         text not null default 'unknown' check (vf_prec in ('day', 'month', 'year', 'approx', 'unknown')),
  vf_lo           date,
  vf_hi           date,
  vt_prec         text not null default 'open' check (vt_prec in ('day', 'month', 'year', 'approx', 'unknown', 'last_seen', 'open')),
  vt_lo           date,
  vt_hi           date,
  wording         text,
  said_at         date,
  anchor          date not null,
  unique (change_set, seq),
  check ((subject_entity is null) <> (subject_mention is null)),
  check ((value_kind = 'entity'  and value_entity is not null and value_literal is null and value_text is null)
      or (value_kind = 'literal' and value_literal is not null and value_entity is null and value_text is null)
      or (value_kind = 'text'    and value_text is not null and value_entity is null and value_literal is null)
      or (value_kind in ('unknown', 'none') and value_entity is null and value_literal is null and value_text is null)),
  -- every disjunct is wrapped so a NULL endpoint yields false, never "unknown" (which a CHECK would accept)
  check (coalesce(
        (vf_prec = 'day'   and vf_lo is not null and vf_hi = vf_lo)
     or (vf_prec = 'month' and vf_lo is not null and vf_lo = date_trunc('month', vf_lo::timestamp)::date
                           and vf_hi = (date_trunc('month', vf_lo::timestamp) + interval '1 month' - interval '1 day')::date)
     or (vf_prec = 'year'  and vf_lo is not null and vf_lo = date_trunc('year', vf_lo::timestamp)::date
                           and vf_hi = (date_trunc('year', vf_lo::timestamp) + interval '1 year' - interval '1 day')::date)
     or (vf_prec = 'unknown' and vf_lo is null and vf_hi is null)
     or (vf_prec = 'approx' and ((vf_lo is null and vf_hi is null) or (vf_lo <= vf_hi))), false)),
  check (coalesce(
        (vt_prec = 'day'   and vt_lo is not null and vt_hi = vt_lo)
     or (vt_prec = 'month' and vt_lo is not null and vt_lo = date_trunc('month', vt_lo::timestamp)::date
                           and vt_hi = (date_trunc('month', vt_lo::timestamp) + interval '1 month' - interval '1 day')::date)
     or (vt_prec = 'year'  and vt_lo is not null and vt_lo = date_trunc('year', vt_lo::timestamp)::date
                           and vt_hi = (date_trunc('year', vt_lo::timestamp) + interval '1 year' - interval '1 day')::date)
     or (vt_prec in ('unknown', 'open') and vt_lo is null and vt_hi is null)
     or (vt_prec = 'last_seen' and vt_lo is not null and vt_hi = vt_lo)
     or (vt_prec = 'approx' and ((vt_lo is null and vt_hi is null) or (vt_lo <= vt_hi))), false))
);
create index if not exists statement_subject_idx   on mem.statement (subject_entity, predicate);
create index if not exists statement_mention_idx   on mem.statement (subject_mention) where subject_mention is not null;
create index if not exists statement_value_idx     on mem.statement (value_entity, predicate) where value_entity is not null;
create index if not exists statement_pred_idx      on mem.statement (predicate, change_set);
create index if not exists statement_corrects_idx  on mem.statement (corrects) where corrects is not null;
create index if not exists statement_name_trgm_idx on mem.statement using gin (value_norm gin_trgm_ops) where predicate in ('name', 'alias');
create index if not exists statement_name_eq_idx   on mem.statement (value_norm) where predicate in ('name', 'alias');

-- Review (M3): proposed | accepted | rejected as ledger entries; the latest at a revision is the state.
create table if not exists mem.review (
  id         uuid primary key,
  statement  uuid not null references mem.statement (id),
  state      text not null check (state in ('proposed', 'accepted', 'rejected')),
  change_set bigint not null references mem.change_set (revision),
  reason     text,
  unique (statement, change_set)
);
create index if not exists review_statement_idx on mem.review (statement, change_set desc);

-- Retraction (M6). Effective range is HALF-OPEN: [eff_from, eff_to), a null side is infinite, `whole` = (-inf, inf).
-- A row with `restores` lifts that earlier retraction ONLY over its own range (range-limited restoration, contract 4.6);
-- the retraction itself is never deleted. same_as is identity: whole-only (checked by trigger below).
create table if not exists mem.retraction (
  id         uuid primary key,
  change_set bigint not null references mem.change_set (revision),
  target     uuid not null references mem.statement (id),
  whole      boolean not null,
  eff_from   date,
  eff_to     date,
  restores   uuid references mem.retraction (id),
  reason     text,
  check ((whole and eff_from is null and eff_to is null) or (not whole and (eff_from is not null or eff_to is not null))),
  check (eff_from is null or eff_to is null or eff_from < eff_to)
);
create index if not exists retraction_target_idx   on mem.retraction (target);
create index if not exists retraction_restores_idx on mem.retraction (restores) where restores is not null;

-- Evidence (M4), add-only, attached to exactly one ledger action: a statement (incl. an identity link), a review, or a retraction.
create table if not exists mem.evidence (
  id                uuid primary key,
  statement         uuid references mem.statement (id),
  review            uuid references mem.review (id),
  retraction        uuid references mem.retraction (id),
  change_set        bigint not null references mem.change_set (revision),
  kind              text not null check (kind in ('source_record', 'document_span', 'operator_statement', 'agent_inference', 'reference')),
  source_record     uuid references mem.source_record (id),
  document_revision uuid references mem.document_revision (id),   -- document_span: a revision-specific reference (path + sha256)
  locator           jsonb,                                         -- document_span: {"block": 12} or {"char_from": 1, "char_to": 9}; never text
  interface         text,
  wording           text,
  said_at           date,
  premises          uuid[],
  rationale         text,
  ref               text,                                          -- reference: an unverified pointer (URL, rec://, gmail://)
  limitation        text,                                          -- reference: what is NOT established by it
  check (num_nonnulls(statement, review, retraction) = 1),
  check ((kind = 'source_record' and source_record is not null)
      or (kind = 'document_span' and document_revision is not null and locator is not null)
      or (kind = 'operator_statement' and wording is not null and said_at is not null)
      or (kind = 'agent_inference' and premises is not null and rationale is not null)
      or (kind = 'reference' and ref is not null and limitation is not null))
);
create index if not exists evidence_statement_idx  on mem.evidence (statement) where statement is not null;
create index if not exists evidence_review_idx     on mem.evidence (review) where review is not null;
create index if not exists evidence_retraction_idx on mem.evidence (retraction) where retraction is not null;
create index if not exists evidence_source_idx     on mem.evidence (source_record) where source_record is not null;

-- Evidence can become ineffective (undo of the revision that added it) without being deleted; the latest state wins.
create table if not exists mem.evidence_state (
  id         uuid primary key,
  evidence   uuid not null references mem.evidence (id),
  state      text not null check (state in ('void', 'effective')),
  change_set bigint not null references mem.change_set (revision),
  reason     text,
  unique (evidence, change_set)
);

-- ---------------------------------------------------------------------------------------------
-- The typed core. Reference data pinned by mem.semantics.version and exported with the history.
-- ---------------------------------------------------------------------------------------------
create table if not exists mem.predicate_def (
  name           text primary key,
  subject_kinds  text[],
  value_kinds    text[] not null,
  value_ekinds   text[],
  cardinality    text not null check (cardinality in ('single', 'multi')),
  description    text not null
);
insert into mem.predicate_def (name, subject_kinds, value_kinds, value_ekinds, cardinality, description) values
  ('name',           null,         '{text}',                       null,         'multi',  'a name of the subject; the display name is the preferred or earliest accepted one'),
  ('alias',          null,         '{text}',                       null,         'multi',  'another way the subject is written or called'),
  ('same_as',        null,         '{entity}',                     null,         'multi',  'identity link between two entities of the same kind; revision-only (never range-retracted)'),
  ('refers_to',      null,         '{entity}',                     null,         'multi',  'a mention (subject) refers to this entity'),
  ('part_of',        '{org_unit}', '{entity,unknown,none}',        '{org_unit}', 'single', 'unit tree: the subject unit is a child of the value unit'),
  ('member_of',      '{person}',   '{entity,unknown,none}',        '{org_unit}', 'multi',  'membership of a person in a unit'),
  ('reports_to',     '{person}',   '{entity,unknown,none}',        '{person}',   'single', 'the subject person reports to the value person'),
  ('head_of',        '{person}',   '{entity,unknown,none}',        '{org_unit}', 'multi',  'the subject person heads the unit'),
  ('job_title',      '{person}',   '{text,unknown,none}',          null,         'single', 'job title as written'),
  ('site',           '{person}',   '{text,unknown,none}',          null,         'single', 'site code as written'),
  ('contract_kind',  '{person}',   '{text,unknown,none}',          null,         'single', 'contract kind as written'),
  ('is_external',    '{person}',   '{literal,unknown}',            null,         'single', 'boolean literal'),
  ('self',           '{person}',   '{none}',                       null,         'multi',  'this entity is the operator; at most one effective accepted statement overall'),
  ('participated_in','{person}',   '{entity}',                     '{event}',    'multi',  'the subject (entity or mention) took part in the event'),
  ('note',           null,         '{text}',                       null,         'multi',  'free wording kept as said, against an entity or a mention (context, never authoritative)')
on conflict (name) do nothing;

-- Guards on the ledger rows that need a cross-table rule.
create or replace function mem.check_retraction() returns trigger language plpgsql as $$
declare tgt mem.retraction;
begin
  if exists (select 1 from mem.statement s where s.id = new.target and s.predicate = 'same_as') and not new.whole then
    raise exception 'same_as is revision-only: retract and restore it whole' using errcode = '23514';
  end if;
  if new.restores is not null then
    select * into tgt from mem.retraction where id = new.restores;
    if tgt.id is null or tgt.restores is not null or tgt.target <> new.target then
      raise exception 'a restoring row must name an earlier retraction of the same target' using errcode = '23514';
    end if;
  end if;
  return new;
end $$;
drop trigger if exists trg_retraction_check on mem.retraction;
create trigger trg_retraction_check before insert on mem.retraction for each row execute function mem.check_retraction();

create or replace function mem.check_evidence() returns trigger language plpgsql as $$
begin
  if new.kind = 'source_record' and new.statement is null then
    raise exception 'source_record evidence attaches to a statement' using errcode = '23514';
  end if;
  return new;
end $$;
drop trigger if exists trg_evidence_check on mem.evidence;
create trigger trg_evidence_check before insert on mem.evidence for each row execute function mem.check_evidence();

-- ---------------------------------------------------------------------------------------------
-- Read functions. Every one takes the knowledge revision p_rev it answers for (contract 3.3, 4.4).
-- ---------------------------------------------------------------------------------------------
create or replace function mem.head() returns bigint language sql stable as $$ select revision from mem.ledger_head $$;

-- Verdict of one statement for one question date (contract 3.3). Retractions and polarity are handled by the caller.
create or replace function mem.time_verdict(p_x date, p_vf_prec text, p_vf_lo date, p_vf_hi date,
                                            p_vt_prec text, p_vt_lo date, p_vt_hi date, p_anchor date,
                                            p_obs date[] default '{}')
returns table (verdict_class text, verdict_reason text) language plpgsql immutable rows 1 as $$
declare
  start_known boolean; seen boolean; sure_from date; sure_to date; poss_from date; poss_to date; bounded boolean; first_obs date; last_sup date;
begin
  p_obs := coalesce(p_obs, '{}');
  start_known := p_vf_prec in ('day', 'month', 'year') or (p_vf_prec = 'approx' and p_vf_hi is not null);
  seen        := p_vt_prec = 'last_seen';
  sure_from   := case when start_known then p_vf_hi end;
  sure_to     := case when p_vt_prec in ('day', 'month', 'year') or (p_vt_prec = 'approx' and p_vt_hi is not null) or seen then p_vt_lo end;
  if sure_from is not null and sure_to is not null and sure_from <= p_x and p_x <= sure_to then
    return query select 'supported'::text, 'in_range'::text; return;
  end if;
  if (seen and p_x = p_vt_lo) or p_x = any (p_obs) then
    return query select 'supported'::text, 'observed'::text; return;
  end if;
  select min(d), max(d) into first_obs, last_sup from unnest(p_obs || case when seen then array[p_vt_lo] else '{}'::date[] end) d;
  poss_from := case when start_known then p_vf_lo else first_obs end;
  if p_vt_prec in ('day', 'month', 'year') or (p_vt_prec = 'approx' and p_vt_hi is not null) then
    poss_to := p_vt_hi; bounded := true;
  elsif p_vt_prec in ('last_seen', 'open') then
    poss_to := null; bounded := false;                                  -- carried: possible, never supported
  else
    poss_to := p_anchor - 1; bounded := true;                           -- ended at an unknown date, before the anchor
  end if;
  if poss_from is not null and poss_from <= p_x and (not bounded or p_x <= poss_to) then
    return query select 'possible'::text, (case when bounded then 'in_window' when last_sup is null then 'open_ended' when p_x > last_sup then 'carried' else 'in_window' end)::text; return;
  end if;
  return query select 'unknown'::text,
    (case when poss_from is null or not start_known and p_x < poss_from then 'dates_unknown'
          when p_x < poss_from then 'before_start'
          when bounded and p_x > poss_to then 'ended'
          else 'outside_range' end)::text;
end $$;

-- Retraction effect per target at p_rev: union of the retracted ranges minus what restoring rows lifted (daterange, half-open).
create or replace function mem.retraction_effect(p_rev bigint) returns table (target uuid, eff datemultirange) language sql stable as $$
  select t.target, range_agg(t.eff) from (
    select r.target,
           datemultirange(daterange(r.eff_from, r.eff_to, '[)'))
             - coalesce((select range_agg(daterange(q.eff_from, q.eff_to, '[)')) from mem.retraction q
                          where q.restores = r.id and q.change_set <= p_rev), '{}'::datemultirange) as eff
      from mem.retraction r where r.restores is null and r.change_set <= p_rev) t
  group by t.target
$$;

create or replace function mem.latest_review(p_rev bigint) returns table (statement uuid, state text) language sql stable as $$
  select distinct on (r.statement) r.statement, r.state from mem.review r
   where r.change_set <= p_rev order by r.statement, r.change_set desc
$$;

-- Evidence in force at p_rev: not voided by its latest state row.
create or replace function mem.evidence_effective(p_rev bigint) returns setof mem.evidence language sql stable as $$
  select e.* from mem.evidence e
   where e.change_set <= p_rev
     and coalesce((select s.state from mem.evidence_state s where s.evidence = e.id and s.change_set <= p_rev
                    order by s.change_set desc limit 1), 'effective') = 'effective'
$$;

-- Accepted identity closure (M7): only same_as, whole, never range-edited. Canonical = lowest (change_set, id) of the component.
create or replace function mem.identity_closure(p_rev bigint) returns table (entity uuid, canonical uuid) language sql stable as $$
  with recursive
  edge(a, b) as (
    select s.subject_entity, s.value_entity
      from mem.statement s
      join mem.latest_review(p_rev) lr on lr.statement = s.id and lr.state = 'accepted'
     where s.predicate = 'same_as' and s.polarity = 'affirmed' and s.change_set <= p_rev and s.value_kind = 'entity' and s.subject_entity is not null
       and not exists (select 1 from mem.retraction_effect(p_rev) t where t.target = s.id and not isempty(t.eff))),
  und(a, b) as (select a, b from edge union select b, a from edge),
  reach(root, node) as (select a, a from und union select r.root, u.b from reach r join und u on u.a = r.node)
  select r.root, (array_agg(e.id order by e.change_set, e.id))[1]
    from reach r join mem.entity e on e.id = r.node group by r.root
$$;

-- A mention projects to a person only when ALL its effective accepted refers_to links agree on ONE canonical id.
create or replace function mem.mention_projection(p_rev bigint) returns table (mention uuid, canonical uuid) language sql stable as $$
  with ic as (select * from mem.identity_closure(p_rev))
  select s.subject_mention, (array_agg(distinct coalesce(ic.canonical, s.value_entity)))[1]
    from mem.statement s
    join mem.latest_review(p_rev) lr on lr.statement = s.id and lr.state = 'accepted'
    left join ic on ic.entity = s.value_entity
   where s.predicate = 'refers_to' and s.polarity = 'affirmed' and s.change_set <= p_rev and s.subject_mention is not null and s.value_kind = 'entity'
     and not exists (select 1 from mem.retraction_effect(p_rev) t where t.target = s.id and not isempty(t.eff))
   group by s.subject_mention having count(distinct coalesce(ic.canonical, s.value_entity)) = 1
$$;

-- Every statement visible at p_rev with review, retraction effect, canonical ids and supporting observation dates
-- (dates come from source_record -> import only, through evidence in force).
create or replace function mem.statement_state(p_rev bigint)
returns table (id uuid, change_set bigint, seq int, subject uuid, subject_canonical uuid, subject_mention uuid, predicate text, polarity text,
               value_kind text, value_entity uuid, value_canonical uuid, value_literal jsonb, value_text text, qualifiers jsonb,
               scope_key text, basis text, certainty text, corrects uuid, review text, retracted datemultirange, whole_retracted boolean,
               vf_prec text, vf_lo date, vf_hi date, vt_prec text, vt_lo date, vt_hi date, wording text, said_at date,
               anchor date, obs date[])
language sql stable as $$
  with ic as (select * from mem.identity_closure(p_rev)), mp as (select * from mem.mention_projection(p_rev)),
       re as (select * from mem.retraction_effect(p_rev) where not isempty(eff)),
       ob as (select e.statement, array_agg(distinct i.observed_on) as d
                from mem.evidence_effective(p_rev) e join mem.source_record sr on sr.id = e.source_record
                join mem.import i on i.id = sr.import where e.kind = 'source_record' group by e.statement)
  select s.id, s.change_set, s.seq, s.subject_entity, coalesce(c1.canonical, s.subject_entity, mp.canonical), s.subject_mention, s.predicate, s.polarity,
         s.value_kind, s.value_entity, coalesce(c2.canonical, s.value_entity), s.value_literal, s.value_text, s.qualifiers,
         s.scope_key, s.basis, s.certainty, s.corrects, coalesce(lr.state, 'proposed'), re.eff,
         coalesce(re.eff = datemultirange(daterange(null, null)), false),
         s.vf_prec, s.vf_lo, s.vf_hi, s.vt_prec, s.vt_lo, s.vt_hi, s.wording, s.said_at, s.anchor, coalesce(ob.d, '{}')
    from mem.statement s
    left join ic c1 on c1.entity = s.subject_entity
    left join ic c2 on c2.entity = s.value_entity
    left join mp on mp.mention = s.subject_mention
    left join mem.latest_review(p_rev) lr on lr.statement = s.id
    left join re on re.target = s.id
    left join ob on ob.statement = s.id
   where s.change_set <= p_rev
$$;

-- The RESOLVED view for one question date. CORE predicates only (inner join on predicate_def); `note` stays available
-- as context. Affirmed, accepted, in force on that date, supported or possible. A negated statement never appears as a value:
-- it demotes the carried tail of the same claim from its own observation date on (it opposes, it does not invent an end).
create or replace function mem.resolved_at(p_date date, p_rev bigint)
returns table (statement uuid, subject_canonical uuid, predicate text, scope_key text, value_kind text, value_canonical uuid,
               value_literal jsonb, value_text text, certainty text, verdict_class text, verdict_reason text,
               rank int, is_top boolean, conflict boolean)
language sql stable as $$
  with st as (select * from mem.statement_state(p_rev)),
  base as (
    select s.*, v.verdict_class, v.verdict_reason, d.cardinality
      from st s
      join mem.predicate_def d on d.name = s.predicate
      cross join lateral mem.time_verdict(p_date, s.vf_prec, s.vf_lo, s.vf_hi, s.vt_prec, s.vt_lo, s.vt_hi, s.anchor, s.obs) v
     where s.review = 'accepted' and s.polarity = 'affirmed' and s.subject_canonical is not null
       and not coalesce(s.retracted @> p_date, false)),
  -- The opposing statements are few: they are filtered ONCE here, so the per-row probe below scans a handful of rows and not the
  -- whole statement set (the probe over `st` was quadratic: 18,000 statements took minutes, measured 2026-12-02).
  neg as materialized (
    select m.subject_canonical, m.predicate, m.scope_key, m.value_kind, m.value_canonical, m.value_text, m.value_literal, m.vt_lo
      from st m
     where m.polarity = 'negated' and m.review = 'accepted' and not coalesce(m.retracted @> p_date, false)
       and m.vt_prec = 'last_seen' and m.vt_lo <= p_date and m.subject_canonical is not null),
  cut as (
    select b.* from base b
     where not (b.verdict_reason = 'carried' and exists (
             select 1 from neg m
              where m.subject_canonical = b.subject_canonical and m.predicate = b.predicate and m.scope_key = b.scope_key
                and m.value_kind = b.value_kind and m.value_canonical is not distinct from b.value_canonical
                and m.value_text is not distinct from b.value_text and m.value_literal is not distinct from b.value_literal
                and m.vt_lo > coalesce(b.vt_lo, b.anchor)))),
  live as (select * from cut where verdict_class in ('supported', 'possible')),
  -- sig: one text per distinct value (kind, canonical id, text, literal); chr(1) separates, chr(2) stands for NULL.
  ranked as (
    select l.*, row_number() over (partition by l.subject_canonical, l.predicate, l.scope_key
              order by (l.verdict_class = 'possible'),
                       case l.certainty when 'firm' then 0 when 'likely' then 1 when 'tentative' then 2 else 3 end,
                       l.vf_hi desc nulls last, l.change_set desc, l.id) as rk,
           (coalesce(l.value_kind, chr(2)) || chr(1) || coalesce(l.value_canonical::text, chr(2)) || chr(1)
              || coalesce(l.value_text, chr(2)) || chr(1) || coalesce(l.value_literal::text, chr(2))) collate "C" as sig
      from live l),
  -- conflict = another row of the same claim slot and verdict class carries a different value: one window pass, no per-row probe.
  marked as (
    select r.*, (min(r.sig) over w) is distinct from (max(r.sig) over w) as differs
      from ranked r
    window w as (partition by r.subject_canonical, r.predicate, r.scope_key, r.verdict_class))
  select r.id, r.subject_canonical, r.predicate, r.scope_key, r.value_kind, r.value_canonical, r.value_literal, r.value_text,
         r.certainty, r.verdict_class, r.verdict_reason, r.rk::int,
         (r.cardinality = 'multi' or r.rk = 1),
         (r.cardinality = 'single' and r.rk = 1 and r.differs)
    from marked r
$$;

create or replace function mem.event_current(p_rev bigint) returns setof mem.event_version language sql stable as $$
  select v.* from (select distinct on (e.event) e.* from mem.event_version e where e.change_set <= p_rev
                    order by e.event, e.change_set desc) v where not v.void
$$;

-- The days an event may have occurred on, half-open; null when unknown.
create or replace function mem.event_window(p_prec text, p_at timestamp) returns daterange language sql immutable as $$
  select case p_prec
    when 'minute' then daterange(p_at::date, p_at::date + 1)
    when 'day'    then daterange(p_at::date, p_at::date + 1)
    when 'month'  then daterange(date_trunc('month', p_at)::date, (date_trunc('month', p_at) + interval '1 month')::date)
    when 'year'   then daterange(date_trunc('year', p_at)::date, (date_trunc('year', p_at) + interval '1 year')::date) end
$$;

-- Participants of an event as known at p_rev: the event version visible at p_rev gives the date; accepted, affirmed participations
-- not retracted on that date; a mention counts through its projection.
create or replace function mem.participants_at(p_event uuid, p_rev bigint)
returns table (statement uuid, subject uuid, subject_mention uuid, canonical uuid, qualifiers jsonb) language sql stable as $$
  select s.id, s.subject, s.subject_mention, s.subject_canonical, s.qualifiers
    from mem.statement_state(p_rev) s join mem.event_current(p_rev) ev on ev.event = s.value_entity
   where s.predicate = 'participated_in' and s.polarity = 'affirmed' and s.value_entity = p_event and s.review = 'accepted'
     and not coalesce(s.retracted @> ev.occurred_on, false)
$$;

-- Events of an entity (through closure and mention projection) overlapping [p_from, p_to] (inclusive dates), as known at p_rev.
-- occ_window lets the caller apply the "whole window inside the look-back" rule for coarse events (contract 5.4).
create or replace function mem.events_of(p_entity uuid, p_from date, p_to date, p_rev bigint)
returns table (event uuid, occurred_at timestamp, occurred_prec text, kind text, title text, via_statement uuid, occ_window daterange)
language sql stable as $$
  with me as (select coalesce((select canonical from mem.identity_closure(p_rev) where entity = p_entity), p_entity) as c)
  select ev.event, ev.occurred_at, ev.occurred_prec, ev.kind, ev.title, s.id, mem.event_window(ev.occurred_prec, ev.occurred_at)
    from mem.statement_state(p_rev) s
    join me on s.subject_canonical = me.c
    join mem.event_current(p_rev) ev on ev.event = s.value_entity
   where s.predicate = 'participated_in' and s.polarity = 'affirmed' and s.review = 'accepted'
     and not coalesce(s.retracted @> ev.occurred_on, false)
     and mem.event_window(ev.occurred_prec, ev.occurred_at) && daterange(p_from, p_to, '[]')
   order by ev.occurred_at, ev.event
$$;

-- Current identity status, derived (never stored): canonical, merged_into, candidate (a proposed link exists), single.
create or replace function mem.entity_status(p_rev bigint) returns table (entity uuid, status text, canonical uuid, created_provisional boolean)
language sql stable as $$
  with ic as (select * from mem.identity_closure(p_rev)),
       cand as (select s.subject_entity as e from mem.statement s join mem.latest_review(p_rev) lr on lr.statement = s.id and lr.state = 'proposed'
                 where s.predicate = 'same_as' and s.change_set <= p_rev
                union select s.value_entity from mem.statement s join mem.latest_review(p_rev) lr on lr.statement = s.id and lr.state = 'proposed'
                 where s.predicate = 'same_as' and s.change_set <= p_rev)
  select e.id, case when ic.canonical is not null and ic.canonical <> e.id then 'merged_into'
                    when ic.canonical is not null then 'canonical'
                    when e.id in (select cand.e from cand) then 'candidate' else 'single' end,
         coalesce(ic.canonical, e.id), e.created_provisional
    from mem.entity e left join ic on ic.entity = e.id where e.change_set <= p_rev
$$;

-- History of one statement: assertion, evidence on it or on its reviews and retractions, evidence state changes, reviews,
-- retractions and restorations, corrections.
create or replace function mem.statement_history(p_statement uuid)
returns table (revision bigint, recorded_at timestamptz, action text, detail jsonb) language sql stable as $$
  select c.revision, c.recorded_at, 'asserted', jsonb_build_object('id', s.id)
    from mem.statement s join mem.change_set c on c.revision = s.change_set where s.id = p_statement
  union all
  select c.revision, c.recorded_at, 'evidence_added', jsonb_build_object('id', e.id, 'kind', e.kind,
         'on', case when e.statement is not null then 'statement' when e.review is not null then 'review' else 'retraction' end)
    from mem.evidence e join mem.change_set c on c.revision = e.change_set
   where e.statement = p_statement
      or e.review in (select id from mem.review where statement = p_statement)
      or e.retraction in (select id from mem.retraction where target = p_statement)
  union all
  select c.revision, c.recorded_at, 'evidence_' || x.state, jsonb_build_object('evidence', x.evidence, 'reason', x.reason)
    from mem.evidence_state x join mem.evidence e on e.id = x.evidence join mem.change_set c on c.revision = x.change_set
   where e.statement = p_statement
  union all
  select c.revision, c.recorded_at, 'review_' || r.state, jsonb_build_object('id', r.id, 'reason', r.reason)
    from mem.review r join mem.change_set c on c.revision = r.change_set where r.statement = p_statement
  union all
  select c.revision, c.recorded_at, case when t.restores is null then 'retracted' else 'retraction_lifted' end,
         jsonb_build_object('id', t.id, 'whole', t.whole, 'from', t.eff_from, 'to', t.eff_to, 'restores', t.restores, 'reason', t.reason)
    from mem.retraction t join mem.change_set c on c.revision = t.change_set where t.target = p_statement
  union all
  select c.revision, c.recorded_at, 'corrected_by', jsonb_build_object('id', s2.id)
    from mem.statement s2 join mem.change_set c on c.revision = s2.change_set where s2.corrects = p_statement
  order by 1, 3
$$;

create or replace view mem.v_identity_now as select * from mem.identity_closure(mem.head());
create or replace view mem.v_statement_now as select * from mem.statement_state(mem.head());
create or replace view mem.v_entity_status_now as select * from mem.entity_status(mem.head());

-- ---------------------------------------------------------------------------------------------
-- Append-only guard: no update, delete or truncate on any ledger table (ledger_head, schema_migration, semantics and
-- predicate_def are bookkeeping; changing the last two is a migration that bumps mem.semantics.version).
-- ---------------------------------------------------------------------------------------------
create or replace function mem.forbid_mutation() returns trigger language plpgsql as $$
begin
  raise exception 'mem.% is append-only', tg_table_name using errcode = '55000';
end $$;

do $$
declare t text;
begin
  foreach t in array array['change_set', 'entity', 'entity_key', 'mention', 'document', 'document_revision', 'import',
                           'source_record', 'event_version', 'statement', 'review', 'retraction', 'evidence', 'evidence_state'] loop
    execute format('drop trigger if exists %I on mem.%I', 'trg_' || t || '_rows', t);
    execute format('create trigger %I before update or delete on mem.%I for each row execute function mem.forbid_mutation()',
                   'trg_' || t || '_rows', t);
    execute format('drop trigger if exists %I on mem.%I', 'trg_' || t || '_trunc', t);
    execute format('create trigger %I before truncate on mem.%I for each statement execute function mem.forbid_mutation()',
                   'trg_' || t || '_trunc', t);
  end loop;
end $$;

-- ---------------------------------------------------------------------------------------------
-- A database created before the calendar import has the older import kind check: replace it (idempotent; a constraint change fires no row trigger).
-- ---------------------------------------------------------------------------------------------
do $$
begin
  if not exists (select 1 from pg_constraint c where c.conrelid = 'mem.import'::regclass and c.conname = 'import_kind_check'
                  and pg_get_constraintdef(c.oid) like '%calendar%') then
    alter table mem.import drop constraint if exists import_kind_check;
    alter table mem.import add constraint import_kind_check check (kind in ('org_chart', 'dossiers', 'git_events', 'calendar'));
  end if;
end $$;

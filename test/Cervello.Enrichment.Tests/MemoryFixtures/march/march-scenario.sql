-- The March scenario of the peer review (revision 2 of the contract), replayed by direct inserts into an empty `mem` schema.
-- Run on a scratch database:  psql -v ON_ERROR_STOP=1 -f ../../schema.sql -f march-scenario.sql
-- Every check prints `expected` next to `got`; every row must have ok = t. Not part of the service: it checks that the DDL
-- functions (time_verdict, range-limited restoration, evidence state, negation) give the contract answers.
-- Ids are invented. P = person, A, B, C = three other persons. Retraction ranges are half-open [from, to).
begin;
create or replace function pg_temp.cs(p_rev bigint, p_at timestamptz, p_tool text, p_undo bigint default null) returns void language sql as $$
  insert into mem.change_set (revision, id, recorded_at, actor, source, interface, tool, kind, idempotency_key, request_sha256, undo_of, result)
  values (p_rev, ('00000000-0000-0000-0000-0000000000' || lpad(p_rev::text, 2, '0'))::uuid, p_at, 'operator',
          jsonb_build_object('type', 'chat', 'ref', 'chat://claude/' || p_at::date), 'claude', p_tool,
          case when p_undo is null then 'write' else 'undo' end, 'march-scenario-' || p_rev, repeat('0', 64), p_undo, '{}'::jsonb);
  update mem.ledger_head set revision = p_rev;
$$;
create or replace function pg_temp.u(p text) returns uuid language sql as $$ select ('00000000-0000-0000-0000-' || lpad(p, 12, '0'))::uuid $$;
-- rev 1 (Feb 1): reports_to(P, A) valid from Jan 1, last seen true on Feb 1 (an explicit observation date)
select pg_temp.cs(1, '2026-02-01T09:00Z', 'cervello_remember');
insert into mem.entity (id, kind, change_set) values (pg_temp.u('a'), 'person', 1), (pg_temp.u('b'), 'person', 1), (pg_temp.u('c'), 'person', 1), (pg_temp.u('f0'), 'person', 1);
insert into mem.statement (id, change_set, seq, subject_entity, predicate, value_kind, value_entity, basis, certainty, vf_prec, vf_lo, vf_hi, vt_prec, vt_lo, vt_hi, anchor)
values (pg_temp.u('101'), 1, 0, pg_temp.u('f0'), 'reports_to', 'entity', pg_temp.u('a'), 'declared', 'firm', 'day', '2026-01-01', '2026-01-01', 'last_seen', '2026-02-01', '2026-02-01', '2026-02-01');
insert into mem.review (id, statement, state, change_set) values (pg_temp.u('201'), pg_temp.u('101'), 'accepted', 1);
insert into mem.evidence (id, statement, change_set, kind, wording, said_at) values (pg_temp.u('401'), pg_temp.u('101'), 1, 'operator_statement', 'P reports to A', '2026-02-01');
-- rev 2 (Mar 1): correction, S1 retracted whole, S2 (B) corrects S1
select pg_temp.cs(2, '2026-03-01T09:00Z', 'cervello_remember');
insert into mem.statement (id, change_set, seq, subject_entity, predicate, value_kind, value_entity, basis, certainty, corrects, vf_prec, vf_lo, vf_hi, vt_prec, vt_lo, vt_hi, anchor)
values (pg_temp.u('102'), 2, 0, pg_temp.u('f0'), 'reports_to', 'entity', pg_temp.u('b'), 'declared', 'firm', pg_temp.u('101'), 'day', '2026-01-01', '2026-01-01', 'last_seen', '2026-03-01', '2026-03-01', '2026-03-01');
insert into mem.review (id, statement, state, change_set) values (pg_temp.u('202'), pg_temp.u('102'), 'accepted', 2);
insert into mem.retraction (id, change_set, target, whole, reason) values (pg_temp.u('301'), 2, pg_temp.u('101'), true, 'correction');
insert into mem.evidence (id, statement, change_set, kind, wording, said_at) values (pg_temp.u('402'), pg_temp.u('102'), 2, 'operator_statement', 'P reports to B, not A', '2026-03-01');
insert into mem.evidence (id, retraction, change_set, kind, wording, said_at) values (pg_temp.u('403'), pg_temp.u('301'), 2, 'operator_statement', 'A was wrong', '2026-03-01');
-- rev 3 (Mar 10): P moves to C effective Mar 5; S2 retracted from Mar 5 on
select pg_temp.cs(3, '2026-03-10T09:00Z', 'cervello_remember');
insert into mem.statement (id, change_set, seq, subject_entity, predicate, value_kind, value_entity, basis, certainty, vf_prec, vf_lo, vf_hi, vt_prec, vt_lo, vt_hi, anchor)
values (pg_temp.u('103'), 3, 0, pg_temp.u('f0'), 'reports_to', 'entity', pg_temp.u('c'), 'declared', 'firm', 'day', '2026-03-05', '2026-03-05', 'last_seen', '2026-03-10', '2026-03-10', '2026-03-10');
insert into mem.review (id, statement, state, change_set) values (pg_temp.u('203'), pg_temp.u('103'), 'accepted', 3);
insert into mem.retraction (id, change_set, target, whole, eff_from, reason) values (pg_temp.u('302'), 3, pg_temp.u('102'), false, '2026-03-05', 'moved to C');
-- rev 4 (Mar 15): undo of rev 2, restoration LIMITED to [-inf, Mar 5) because rev 3 overlaps from Mar 5 (operator resolution);
-- S2 retracted whole; evidence added by rev 2 voided (kept in history)
select pg_temp.cs(4, '2026-03-15T09:00Z', 'cervello_remember', 2);
insert into mem.retraction (id, change_set, target, whole, eff_to, restores, reason) values (pg_temp.u('303'), 4, pg_temp.u('101'), false, '2026-03-05', pg_temp.u('301'), 'undo of 2, limited to before Mar 5');
insert into mem.retraction (id, change_set, target, whole, reason) values (pg_temp.u('304'), 4, pg_temp.u('102'), true, 'undo of 2');
insert into mem.evidence_state (id, evidence, state, change_set, reason) values (pg_temp.u('501'), pg_temp.u('402'), 'void', 4, 'undo of 2'), (pg_temp.u('502'), pg_temp.u('403'), 'void', 4, 'undo of 2');
commit;

-- 1. FULL visible set of reports_to at every (valid date, revision) pair, not only the top row
create temp table exp1(valid_on date, rev int, expected text);
insert into exp1 values
 ('2026-02-15',1,'a possible'), ('2026-03-04',1,'a possible'), ('2026-03-05',1,'a possible'), ('2026-03-06',1,'a possible'),
 ('2026-02-15',2,'b supported'), ('2026-03-04',2,'b possible'), ('2026-03-05',2,'b possible'), ('2026-03-06',2,'b possible'),
 ('2026-02-15',3,'b supported'), ('2026-03-04',3,'b possible'), ('2026-03-05',3,'c supported'), ('2026-03-06',3,'c supported'),
 ('2026-02-15',4,'a possible'), ('2026-03-04',4,'a possible'), ('2026-03-05',4,'c supported'), ('2026-03-06',4,'c supported');
select e.valid_on, e.rev, e.expected,
       coalesce((select string_agg(right(r.value_canonical::text, 1) || ' ' || r.verdict_class, ', ' order by r.value_canonical)
                   from mem.resolved_at(e.valid_on, e.rev) r where r.predicate = 'reports_to'), '') as got,
       e.expected = coalesce((select string_agg(right(r.value_canonical::text, 1) || ' ' || r.verdict_class, ', ' order by r.value_canonical)
                   from mem.resolved_at(e.valid_on, e.rev) r where r.predicate = 'reports_to'), '') as ok
  from exp1 e order by e.rev, e.valid_on;

-- 2. history of S1 shows the retraction, the lifting limited to a range, and the evidence on the retraction
select 'history S1' as check, string_agg(action, ' > ' order by revision, action) as got,
       string_agg(action, ' > ' order by revision, action) = 'asserted > evidence_added > review_accepted > corrected_by > evidence_added > retracted > retraction_lifted' as ok
  from mem.statement_history(pg_temp.u('101'));
-- 3. evidence added by the undone revision is void (not deleted) at rev 4 and effective at rev 3
select 'evidence effective rev3/rev4' as check, (select count(*) from mem.evidence_effective(3)) || '/' || (select count(*) from mem.evidence_effective(4)) as got,
       (select count(*) from mem.evidence_effective(3)) = 3 and (select count(*) from mem.evidence_effective(4)) = 1 as ok;

-- 4. polarity: member_of observed affirmed on Oct 12, negated on Dec 2 ("no longer"); no end date is invented
begin;
select pg_temp.cs(5, '2026-12-02T09:00Z', 'cervello_remember');
insert into mem.entity (id, kind, change_set) values (pg_temp.u('d1'), 'org_unit', 5);
insert into mem.statement (id, change_set, seq, subject_entity, predicate, polarity, value_kind, value_entity, basis, certainty, vt_prec, vt_lo, vt_hi, anchor)
values (pg_temp.u('111'), 5, 0, pg_temp.u('f0'), 'member_of', 'affirmed', 'entity', pg_temp.u('d1'), 'declared', 'firm', 'last_seen', '2026-10-12', '2026-10-12', '2026-10-12');
insert into mem.review (id, statement, state, change_set) values (pg_temp.u('211'), pg_temp.u('111'), 'accepted', 5);
select pg_temp.cs(6, '2026-12-02T10:00Z', 'cervello_remember');
insert into mem.statement (id, change_set, seq, subject_entity, predicate, polarity, value_kind, value_entity, basis, certainty, vt_prec, vt_lo, vt_hi, wording, said_at, anchor)
values (pg_temp.u('112'), 6, 0, pg_temp.u('f0'), 'member_of', 'negated', 'entity', pg_temp.u('d1'), 'declared', 'firm', 'last_seen', '2026-12-02', '2026-12-02', 'no longer', '2026-12-02', '2026-12-02');
insert into mem.review (id, statement, state, change_set) values (pg_temp.u('212'), pg_temp.u('112'), 'accepted', 6);
commit;
select 'negation ' || e.valid_on || ' rev ' || e.rev as check, e.expected,
       coalesce((select string_agg(r.verdict_class, ',') from mem.resolved_at(e.valid_on, e.rev) r where r.predicate = 'member_of'), 'none') as got,
       e.expected = coalesce((select string_agg(r.verdict_class, ',') from mem.resolved_at(e.valid_on, e.rev) r where r.predicate = 'member_of'), 'none') as ok
  from (values ('2026-12-05'::date, 5, 'possible'), ('2026-12-05', 6, 'none'), ('2026-10-12', 6, 'supported'), ('2026-11-01', 6, 'possible')) e(valid_on, rev, expected);

-- 5. wording and logging dates never support: "recently", "no longer" as an affirmed end, "prefers", the logging date
select v.name as check, v.expected, (select verdict_class || '/' || verdict_reason from mem.time_verdict(v.x, v.vfp, v.vfl, v.vfh, v.vtp, v.vtl, v.vth, '2026-12-02')) as got,
       v.expected = (select verdict_class || '/' || verdict_reason from mem.time_verdict(v.x, v.vfp, v.vfl, v.vfh, v.vtp, v.vtl, v.vth, '2026-12-02')) as ok
  from (values
    ('recently, on the logging day',  '2026-12-02'::date, 'approx',  null::date, null::date, 'open', null::date, null::date, 'unknown/dates_unknown'),
    ('recently, a week later',        '2026-12-09',       'approx',  null,       null,       'open', null,       null,       'unknown/dates_unknown'),
    ('yesterday, day after',          '2026-12-02',       'day',     '2026-12-01','2026-12-01','open', null,      null,       'possible/open_ended'),
    ('yesterday, the day itself',     '2026-12-01',       'day',     '2026-12-01','2026-12-01','last_seen','2026-12-02','2026-12-02','supported/in_range'),
    ('ended at an unknown date',      '2026-12-05',       'unknown', null,       null,       'unknown', null,    null,       'unknown/dates_unknown'),
    ('since July, Jul 15',            '2026-07-15',       'month',   '2026-07-01','2026-07-31','last_seen','2026-12-02','2026-12-02','possible/in_window'),
    ('since July, Jul 31',            '2026-07-31',       'month',   '2026-07-01','2026-07-31','last_seen','2026-12-02','2026-12-02','supported/in_range'),
    ('snapshot Oct 12, same day',     '2026-10-12',       'unknown', null,       null,       'last_seen','2026-10-12','2026-10-12','supported/observed'),
    ('snapshot Oct 12, Nov 1',        '2026-11-01',       'unknown', null,       null,       'last_seen','2026-10-12','2026-10-12','possible/carried'),
    ('2024 to 2025, 2025-06-01',      '2025-06-01',       'year',    '2024-01-01','2024-12-31','year', '2025-01-01','2025-12-31','possible/in_window')
  ) v(name, x, vfp, vfl, vfh, vtp, vtl, vth, expected);

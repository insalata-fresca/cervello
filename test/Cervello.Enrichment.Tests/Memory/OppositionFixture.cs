namespace Cervello.Enrichment.Tests.Memory;

/// <summary>
/// A hand-made ledger (4 revisions, direct inserts) that exercises every branch of the read rules: negated + accepted + last_seen opposition, a range
/// retraction, a whole retraction, a range-limited restoration, an accepted same_as closure (then retracted whole), a mention projection, conflicting
/// single-valued values, the literal 1 against 1.0, every precision pair of the valid-time columns, observation dates (one voided later), review changes
/// and the id order that .NET and PostgreSQL disagree on. Invented data only.
/// </summary>
internal static class OppositionFixture
{
    public const string Header = """
        create sequence pg_temp.sq;
        create function pg_temp.e(n int) returns uuid language sql as $$ select ('ee000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid $$;
        create function pg_temp.s(n int) returns uuid language sql as $$ select ('5a000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid $$;
        create function pg_temp.cs(p_rev bigint, p_at timestamptz) returns void language sql as $$
          insert into mem.change_set (revision, id, recorded_at, actor, source, interface, tool, kind, idempotency_key, request_sha256, result)
          values (p_rev, ('c5000000-0000-0000-0000-' || lpad(p_rev::text, 12, '0'))::uuid, p_at, 'operator', '{"type":"chat","ref":"chat://test"}'::jsonb, 'claude', 'test', 'write',
                  'equivalence-fixture-' || p_rev, repeat('0', 64), '{}'::jsonb);
          update mem.ledger_head set revision = p_rev;
        $$;
        create function pg_temp.ent(n int, p_kind text, p_cs bigint) returns void language sql as $$
          insert into mem.entity (id, kind, change_set) values (pg_temp.e(n), p_kind, p_cs) $$;
        create function pg_temp.imp(p_n int, p_cs bigint, p_observed date) returns uuid language plpgsql as $$
        declare i uuid := ('1a000000-0000-0000-0000-' || lpad(p_n::text, 12, '0'))::uuid;
        begin
          insert into mem.import (id, change_set, kind, scope, file_sha256, observed_on, complete) values (i, p_cs, 'org_chart', 'chart:fx' || p_n, repeat('b', 64), p_observed, true);
          insert into mem.source_record (id, import, record_key, path, original, original_sha256)
            values (('5c000000-0000-0000-0000-' || lpad(p_n::text, 12, '0'))::uuid, i, 'row', 'rows/0', '{}'::jsonb, repeat('a', 64));
          return i;
        end $$;
        create function pg_temp.st(p_id uuid, p_cs bigint, p_subj uuid, p_pred text, p_pol text default 'affirmed', p_kind text default 'text',
                                   p_vent uuid default null, p_vlit jsonb default null, p_vtext text default null, p_cert text default 'firm', p_scope text default '',
                                   p_vfp text default 'unknown', p_vfl date default null, p_vfh date default null,
                                   p_vtp text default 'open', p_vtl date default null, p_vth date default null,
                                   p_anchor date default '2026-06-10', p_review text default 'accepted', p_mention uuid default null) returns uuid language plpgsql as $$
        begin
          insert into mem.statement (id, change_set, seq, subject_entity, subject_mention, predicate, polarity, value_kind, value_entity, value_literal, value_text, qualifiers,
                                     basis, certainty, vf_prec, vf_lo, vf_hi, vt_prec, vt_lo, vt_hi, anchor)
          values (p_id, p_cs, nextval('pg_temp.sq'), p_subj, p_mention, p_pred, p_pol, p_kind, p_vent, p_vlit, p_vtext,
                  case when p_scope = '' then '{}'::jsonb else jsonb_build_object('scope', p_scope) end,
                  'declared', p_cert, p_vfp, p_vfl, p_vfh, p_vtp, p_vtl, p_vth, p_anchor);
          if p_review is not null then
            insert into mem.review (id, statement, state, change_set) values (gen_random_uuid(), p_id, p_review, p_cs);
          end if;
          return p_id;
        end $$;
        create function pg_temp.obs(p_stmt uuid, p_cs bigint, p_n int) returns uuid language sql as $$
          insert into mem.evidence (id, statement, change_set, kind, source_record)
          values (gen_random_uuid(), p_stmt, p_cs, 'source_record', ('5c000000-0000-0000-0000-' || lpad(p_n::text, 12, '0'))::uuid) returning id $$;
        create function pg_temp.ret(p_target uuid, p_cs bigint, p_whole boolean, p_from date, p_to date, p_restores uuid default null) returns uuid language sql as $$
          insert into mem.retraction (id, change_set, target, whole, eff_from, eff_to, restores) values (gen_random_uuid(), p_cs, p_target, p_whole, p_from, p_to, p_restores) returning id $$;
        """;

    /// <summary>The script, in the order it must run; each element is one command.</summary>
    public static readonly string[] Steps =
    [
        Header,
        // ── revision 1 ────────────────────────────────────────────────────────────────────────────────────────────
        """
        select pg_temp.cs(1, '2026-06-12 09:00+00');
        select pg_temp.ent(n, 'person', 1) from generate_series(1, 7) n;           -- 1 A, 2 A2, 3 B, 4 C, 5 D, 6 E, 7 F
        select pg_temp.ent(8, 'org_unit', 1); select pg_temp.ent(9, 'org_unit', 1); select pg_temp.ent(10, 'person', 1);   -- 8 U1, 9 U2, 10 G
        select pg_temp.imp(1, 1, '2026-06-10');
        insert into mem.mention (id, surface, kind_hint, change_set) values ('aa000000-0000-0000-0000-000000000001', 'Annie', 'person', 1), ('aa000000-0000-0000-0000-000000000002', 'Pat', 'person', 1);

        -- opposition: a carried claim, later negated; same text, other scope (not cut); a negation older than the claim (not cut); a negation that is only proposed
        select pg_temp.obs(pg_temp.st(pg_temp.s(1), 1, pg_temp.e(1), 'job_title', p_vtext => 'Analyst', p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01', p_vtp => 'last_seen', p_vtl => '2026-06-10', p_vth => '2026-06-10'), 1, 1);
        select pg_temp.st(pg_temp.s(2), 1, pg_temp.e(1), 'job_title', p_vtext => 'Analyst', p_scope => 'other', p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01', p_vtp => 'last_seen', p_vtl => '2026-06-10', p_vth => '2026-06-10');
        select pg_temp.st(pg_temp.s(3), 1, pg_temp.e(1), 'job_title', p_vtext => 'Founder', p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01', p_vtp => 'last_seen', p_vtl => '2026-07-20', p_vth => '2026-07-20', p_anchor => '2026-07-20');
        select pg_temp.st(pg_temp.s(4), 1, pg_temp.e(1), 'job_title', 'negated', p_vtext => 'Founder', p_vtp => 'last_seen', p_vtl => '2026-07-10', p_vth => '2026-07-10', p_anchor => '2026-07-10');
        select pg_temp.st(pg_temp.s(5), 1, pg_temp.e(1), 'job_title', 'negated', p_vtext => 'Analyst', p_scope => 'other', p_vtp => 'last_seen', p_vtl => '2026-07-01', p_vth => '2026-07-01', p_anchor => '2026-07-01', p_review => 'proposed');
        select pg_temp.st(pg_temp.s(6), 1, pg_temp.e(1), 'job_title', p_vtext => 'Temp', p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01', p_vtp => 'last_seen', p_vtl => '2026-05-01', p_vth => '2026-05-01', p_anchor => '2026-05-01');
        select pg_temp.st(pg_temp.s(7), 1, pg_temp.e(1), 'job_title', 'negated', p_vtext => 'Temp', p_vtp => 'last_seen', p_vtl => '2026-07-01', p_vth => '2026-07-01', p_anchor => '2026-07-01');
        -- literal 1 against 1.0 (jsonb equal, text different): opposition cuts across them, the conflict flag does not
        select pg_temp.obs(pg_temp.st(pg_temp.s(10), 1, pg_temp.e(4), 'is_external', p_kind => 'literal', p_vlit => '1', p_vfp => 'day', p_vfl => '2026-03-01', p_vfh => '2026-03-01', p_vtp => 'last_seen', p_vtl => '2026-06-10', p_vth => '2026-06-10'), 1, 1);
        select pg_temp.st(pg_temp.s(11), 1, pg_temp.e(4), 'is_external', p_kind => 'literal', p_vlit => '1.0', p_vfp => 'day', p_vfl => '2026-03-01', p_vfh => '2026-03-01', p_vtp => 'day', p_vtl => '2026-12-31', p_vth => '2026-12-31');
        select pg_temp.st(pg_temp.s(12), 1, pg_temp.e(4), 'is_external', p_kind => 'literal', p_vlit => '{"a": [1.0, 2], "b": 1}', p_scope => 'obj', p_vfp => 'day', p_vfl => '2026-03-01', p_vfh => '2026-03-01', p_vtp => 'last_seen', p_vtl => '2026-06-10', p_vth => '2026-06-10');
        -- conflicting single-valued values, supported at the same time; possible ones, and ids that .NET and PostgreSQL order differently
        select pg_temp.st(pg_temp.s(20), 1, pg_temp.e(3), 'site', p_vtext => 'VIE', p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01', p_vtp => 'day', p_vtl => '2026-12-31', p_vth => '2026-12-31');
        select pg_temp.st(pg_temp.s(21), 1, pg_temp.e(3), 'site', p_vtext => 'ZRH', p_cert => 'likely', p_vfp => 'day', p_vfl => '2026-03-01', p_vfh => '2026-03-01', p_vtp => 'day', p_vtl => '2026-10-31', p_vth => '2026-10-31');
        select pg_temp.st(pg_temp.s(22), 1, pg_temp.e(3), 'site', p_vtext => 'BSL', p_cert => 'tentative', p_vfp => 'unknown', p_vtp => 'open');
        select pg_temp.st('aaaaaaaa-0000-0000-0000-000000000001', 1, pg_temp.e(7), 'site', p_vtext => 'X1', p_vfp => 'day', p_vfl => '2026-02-01', p_vfh => '2026-02-01');
        select pg_temp.st('00000001-0000-0000-0000-000000000002', 1, pg_temp.e(7), 'site', p_vtext => 'X2', p_vfp => 'day', p_vfl => '2026-02-01', p_vfh => '2026-02-01');
        select pg_temp.st('7fffffff-ffff-0000-0000-000000000003', 1, pg_temp.e(7), 'site', p_vtext => 'X1', p_vfp => 'day', p_vfl => '2026-02-01', p_vfh => '2026-02-01');
        -- ranking of a single-valued entity slot: certainty, latest valid-from end, null last
        select pg_temp.st(pg_temp.s(30), 1, pg_temp.e(7), 'reports_to', p_kind => 'entity', p_vent => pg_temp.e(1), p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01');
        select pg_temp.st(pg_temp.s(31), 1, pg_temp.e(7), 'reports_to', p_kind => 'entity', p_vent => pg_temp.e(4), p_cert => 'likely', p_vfp => 'day', p_vfl => '2026-05-01', p_vfh => '2026-05-01');
        select pg_temp.obs(pg_temp.st(pg_temp.s(32), 1, pg_temp.e(7), 'reports_to', p_kind => 'entity', p_vent => pg_temp.e(5), p_vfp => 'unknown'), 1, 1);
        select pg_temp.st(pg_temp.s(33), 1, pg_temp.e(7), 'reports_to', p_kind => 'entity', p_vent => pg_temp.e(10), p_vfp => 'approx', p_vfl => '2026-02-01', p_vfh => '2026-02-28');
        select pg_temp.st(pg_temp.s(34), 1, pg_temp.e(7), 'reports_to', p_kind => 'unknown', p_vfp => 'approx');
        -- retractions (made at revision 3): range, whole, range with a restored part, open on one side
        select pg_temp.st(pg_temp.s(40), 1, pg_temp.e(5), 'site', p_vtext => 'R1', p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01', p_vtp => 'day', p_vtl => '2026-12-31', p_vth => '2026-12-31');
        select pg_temp.st(pg_temp.s(41), 1, pg_temp.e(5), 'job_title', p_vtext => 'R2', p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01');
        select pg_temp.st(pg_temp.s(42), 1, pg_temp.e(5), 'contract_kind', p_vtext => 'R3', p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01', p_vtp => 'day', p_vtl => '2026-12-31', p_vth => '2026-12-31');
        select pg_temp.st(pg_temp.s(43), 1, pg_temp.e(5), 'job_title', p_vtext => 'R4', p_scope => 'r4', p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01', p_vtp => 'day', p_vtl => '2026-12-31', p_vth => '2026-12-31');
        select pg_temp.st(pg_temp.s(44), 1, pg_temp.e(5), 'job_title', p_vtext => 'R5', p_scope => 'r5', p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01', p_vtp => 'day', p_vtl => '2026-12-31', p_vth => '2026-12-31');
        -- identity: a mention that projects (one accepted refers_to), one that does not (two that disagree), and statements about the entity that is merged at revision 2
        select pg_temp.st(pg_temp.s(50), 1, null, 'refers_to', p_kind => 'entity', p_vent => pg_temp.e(1), p_mention => 'aa000000-0000-0000-0000-000000000001');
        select pg_temp.st(pg_temp.s(51), 1, null, 'refers_to', p_kind => 'entity', p_vent => pg_temp.e(1), p_mention => 'aa000000-0000-0000-0000-000000000002');
        select pg_temp.st(pg_temp.s(52), 1, null, 'refers_to', p_kind => 'entity', p_vent => pg_temp.e(3), p_mention => 'aa000000-0000-0000-0000-000000000002');
        select pg_temp.st(pg_temp.s(53), 1, null, 'note', p_vtext => 'about Annie', p_mention => 'aa000000-0000-0000-0000-000000000001', p_vfp => 'day', p_vfl => '2026-02-01', p_vfh => '2026-02-01');
        select pg_temp.st(pg_temp.s(54), 1, null, 'note', p_vtext => 'about Pat', p_mention => 'aa000000-0000-0000-0000-000000000002', p_vfp => 'day', p_vfl => '2026-02-01', p_vfh => '2026-02-01');
        select pg_temp.st(pg_temp.s(55), 1, pg_temp.e(2), 'job_title', p_vtext => 'Intern', p_vfp => 'day', p_vfl => '2026-02-01', p_vfh => '2026-02-01', p_vtp => 'day', p_vtl => '2026-11-30', p_vth => '2026-11-30');
        select pg_temp.st(pg_temp.s(56), 1, pg_temp.e(2), 'member_of', p_kind => 'entity', p_vent => pg_temp.e(8), p_vfp => 'month', p_vfl => '2026-02-01', p_vfh => '2026-02-28', p_vtp => 'year', p_vtl => '2026-01-01', p_vth => '2026-12-31');
        select pg_temp.st(pg_temp.s(57), 1, pg_temp.e(1), 'member_of', p_kind => 'entity', p_vent => pg_temp.e(9), p_vfp => 'year', p_vfl => '2026-01-01', p_vfh => '2026-12-31');
        select pg_temp.st(pg_temp.s(58), 1, pg_temp.e(8), 'part_of', p_kind => 'entity', p_vent => pg_temp.e(9), p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01');
        select pg_temp.st(pg_temp.s(59), 1, pg_temp.e(7), 'self', p_kind => 'none', p_vfp => 'day', p_vfl => '2026-01-01', p_vfh => '2026-01-01');
        select pg_temp.st(pg_temp.s(60), 1, pg_temp.e(4), 'same_as', p_kind => 'entity', p_vent => pg_temp.e(5), p_review => 'proposed');
        -- review changes (proposed, rejected, proposed then accepted at 3, accepted then rejected at 4) and an observation voided at 3
        select pg_temp.st(pg_temp.s(70), 1, pg_temp.e(10), 'site', p_vtext => 'P-prop', p_vfp => 'day', p_vfl => '2026-02-01', p_vfh => '2026-02-01', p_vtp => 'day', p_vtl => '2026-12-01', p_vth => '2026-12-01', p_review => 'proposed');
        select pg_temp.st(pg_temp.s(71), 1, pg_temp.e(10), 'site', p_vtext => 'P-rej', p_vfp => 'day', p_vfl => '2026-02-01', p_vfh => '2026-02-01', p_vtp => 'day', p_vtl => '2026-12-01', p_vth => '2026-12-01', p_review => 'rejected');
        select pg_temp.st(pg_temp.s(72), 1, pg_temp.e(10), 'site', p_vtext => 'P-later', p_vfp => 'day', p_vfl => '2026-02-01', p_vfh => '2026-02-01', p_vtp => 'day', p_vtl => '2026-12-01', p_vth => '2026-12-01', p_review => 'proposed');
        select pg_temp.st(pg_temp.s(73), 1, pg_temp.e(10), 'site', p_vtext => 'P-lost', p_vfp => 'day', p_vfl => '2026-02-01', p_vfh => '2026-02-01', p_vtp => 'day', p_vtl => '2026-12-01', p_vth => '2026-12-01');
        select pg_temp.obs(pg_temp.st(pg_temp.s(74), 1, pg_temp.e(10), 'job_title', p_vtext => 'V', p_vfp => 'unknown', p_vtp => 'open'), 1, 1);
        -- every precision pair of the valid-time columns, with and without observation dates (every 2nd: revision 1 date; every 5th: also a second date from revision 2)
        with f(fp, fl, fh) as (values ('day', '2026-03-10'::date, '2026-03-10'::date), ('month', '2026-03-01', '2026-03-31'), ('year', '2026-01-01', '2026-12-31'),
                                      ('approx', '2026-02-15', '2026-04-15'), ('approx', null, null), ('unknown', null, null)),
             t(tp, tl, th) as (values ('day', '2026-08-20'::date, '2026-08-20'::date), ('month', '2026-08-01', '2026-08-31'), ('year', '2026-01-01', '2026-12-31'),
                                      ('approx', '2026-07-01', '2026-09-30'), ('approx', null, null), ('unknown', null, null), ('last_seen', '2026-06-10', '2026-06-10'), ('open', null, null)),
             g as (select row_number() over () as n, * from f cross join t)
        select pg_temp.st(('9e000000-0000-0000-0000-' || lpad(g.n::text, 12, '0'))::uuid, 1, pg_temp.e(6), 'job_title', p_vtext => 'G' || g.n, p_scope => 'g' || g.n,
                          p_cert => (array['firm', 'likely', 'tentative', 'doubtful'])[g.n % 4 + 1], p_vfp => g.fp, p_vfl => g.fl, p_vfh => g.fh, p_vtp => g.tp, p_vtl => g.tl, p_vth => g.th,
                          p_anchor => (array['2026-03-20', '2026-07-01', '2026-12-02'])[g.n % 3 + 1]::date) from g;
        select pg_temp.obs(('9e000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, 1, 1) from generate_series(2, 48, 2) n;
        """,
        // ── revision 2 ────────────────────────────────────────────────────────────────────────────────────────────
        """
        select pg_temp.cs(2, '2026-08-20 09:00+00');
        select pg_temp.imp(2, 2, '2026-04-20');
        select pg_temp.st(pg_temp.s(100), 2, pg_temp.e(1), 'job_title', 'negated', p_vtext => 'Analyst', p_vtp => 'last_seen', p_vtl => '2026-08-15', p_vth => '2026-08-15', p_anchor => '2026-08-15');
        select pg_temp.st(pg_temp.s(101), 2, pg_temp.e(1), 'job_title', p_vtext => 'Lead', p_cert => 'likely', p_vfp => 'day', p_vfl => '2026-09-01', p_vfh => '2026-09-01', p_anchor => '2026-08-15');
        select pg_temp.st(pg_temp.s(102), 2, pg_temp.e(4), 'is_external', 'negated', p_kind => 'literal', p_vlit => '1.00', p_vtp => 'last_seen', p_vtl => '2026-08-01', p_vth => '2026-08-01', p_anchor => '2026-08-01');
        select pg_temp.st(pg_temp.s(103), 2, pg_temp.e(4), 'is_external', 'negated', p_kind => 'literal', p_vlit => '{"b": 1.00, "a": [1, 2.0]}', p_scope => 'obj', p_vtp => 'last_seen', p_vtl => '2026-09-01', p_vth => '2026-09-01', p_anchor => '2026-09-01');
        select pg_temp.st(pg_temp.s(104), 2, pg_temp.e(2), 'same_as', p_kind => 'entity', p_vent => pg_temp.e(1));
        select pg_temp.obs(pg_temp.s(n), 2, 2) from (values (20), (30)) v(n);
        select pg_temp.obs(('9e000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, 2, 2) from generate_series(5, 48, 5) n;
        """,
        // ── revision 3 ────────────────────────────────────────────────────────────────────────────────────────────
        """
        select pg_temp.cs(3, '2026-09-25 09:00+00');
        select pg_temp.imp(3, 3, '2026-09-15');
        select pg_temp.ret(pg_temp.s(40), 3, false, '2026-04-01', '2026-06-01');
        select pg_temp.ret(pg_temp.s(41), 3, true, null, null);
        select pg_temp.ret(pg_temp.s(42), 3, false, '2026-04-01', '2026-06-01');
        select pg_temp.ret(pg_temp.s(43), 3, false, '2026-10-01', null);
        select pg_temp.ret(pg_temp.s(44), 3, false, null, '2026-02-01');
        select pg_temp.ret(pg_temp.s(7), 3, false, '2026-07-15', '2026-08-01');
        insert into mem.review (id, statement, state, change_set) values (gen_random_uuid(), pg_temp.s(72), 'accepted', 3);
        insert into mem.evidence_state (id, evidence, state, change_set) select gen_random_uuid(), e.id, 'void', 3 from mem.evidence e where e.statement = pg_temp.s(74);
        select pg_temp.obs(('9e000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, 3, 3) from generate_series(7, 48, 7) n;
        """,
        // ── revision 4 ────────────────────────────────────────────────────────────────────────────────────────────
        """
        select pg_temp.cs(4, '2026-10-10 09:00+00');
        select pg_temp.ret(pg_temp.s(42), 4, false, '2026-04-15', '2026-05-01', (select r.id from mem.retraction r where r.target = pg_temp.s(42) and r.restores is null));
        select pg_temp.ret(pg_temp.s(104), 4, true, null, null);
        insert into mem.review (id, statement, state, change_set) values (gen_random_uuid(), pg_temp.s(73), 'rejected', 4);
        """,
    ];
}

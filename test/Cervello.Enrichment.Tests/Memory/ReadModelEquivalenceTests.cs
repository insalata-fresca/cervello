using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>
/// The per-date view of the read model is a port of the SQL functions (mem.time_verdict, the opposition of contract 3.3, mem.resolved_at). These tests prove the
/// port gives the same answers as the reference on a real PostgreSQL 17: on a grid of valid-time columns, on the fixtures of the memory tests and on a
/// hand-made ledger that exercises the rules that matter. The SQL functions stay the reference; a failure names the first differing row.
/// </summary>
public sealed class ReadModelEquivalenceTests(ITestOutputHelper output)
{
    // ── the verdict function on a grid ──────────────────────────────────────────────────────────────────────────────

    [MemFact]
    public async Task The_verdict_port_matches_mem_time_verdict_on_every_precision_pair_anchor_observation_set_and_date()
    {
        await using var layer = await TestLayer.CreateAsync();
        await using var conn = await layer.OpenAsync();
        await using var c = new NpgsqlCommand("""
            with f(fp, fl, fh) as (values ('day', '2026-03-10'::date, '2026-03-10'::date), ('month', '2026-03-01', '2026-03-31'), ('year', '2026-01-01', '2026-12-31'),
                                          ('approx', '2026-02-15', '2026-04-15'), ('approx', null, null), ('unknown', null, null)),
                 t(tp, tl, th) as (values ('day', '2026-08-20'::date, '2026-08-20'::date), ('month', '2026-08-01', '2026-08-31'), ('year', '2026-01-01', '2026-12-31'),
                                          ('approx', '2026-07-01', '2026-09-30'), ('approx', null, null), ('unknown', null, null), ('last_seen', '2026-06-10', '2026-06-10'), ('open', null, null)),
                 a(anchor) as (values ('2026-03-20'::date), ('2026-07-01'), ('2026-12-02')),
                 o(obs) as (values ('{}'::date[]), ('{2026-05-10}'), ('{2026-02-01,2026-06-10}'), ('{2026-09-01}')),
                 d(x) as (select generate_series('2026-01-01'::date, '2026-12-31', '9 days')::date union select '1990-01-01' union select '2099-12-31' union select y from (values ('2026-03-09'::date), ('2026-03-10'), ('2026-03-11'),
                          ('2026-08-19'), ('2026-08-20'), ('2026-08-21'), ('2026-06-09'), ('2026-06-10'), ('2026-06-11'), ('2026-07-01'), ('2026-09-30'), ('2026-10-01'), ('2026-02-14'), ('2026-04-16')) z(y))
            select f.fp, f.fl, f.fh, t.tp, t.tl, t.th, a.anchor, o.obs, d.x, v.verdict_class, v.verdict_reason
              from f cross join t cross join a cross join o cross join d
              cross join lateral mem.time_verdict(d.x, f.fp, f.fl, f.fh, t.tp, t.tl, t.th, a.anchor, o.obs) v
            """, conn) { CommandTimeout = 300 };
        long n = 0;
        var seen = new HashSet<string>();
        await using var r = await c.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            DateOnly? D(int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateOnly>(i);
            var obs = r.GetFieldValue<DateOnly[]>(7);
            var x = r.GetFieldValue<DateOnly>(8);
            var got = TimeVerdict.Compute(x, r.GetString(0), D(1), D(2), r.GetString(3), D(4), D(5), r.GetFieldValue<DateOnly>(6), obs);
            var want = (r.GetString(9), r.GetString(10));
            Assert.True(got == want, $"vf {r.GetString(0)} {D(1)}..{D(2)}, vt {r.GetString(3)} {D(4)}..{D(5)}, anchor {r.GetFieldValue<DateOnly>(6)}, obs [{string.Join(",", obs)}], x {x}: SQL {want}, port {got}");
            seen.Add(want.Item1 + "/" + want.Item2);
            n++;
        }
        output.WriteLine($"{n} combinations compared; outcomes seen: {string.Join(", ", seen.OrderBy(s => s))}");
        Assert.True(n > 30_000);
        Assert.Contains("supported/in_range", seen); Assert.Contains("supported/observed", seen); Assert.Contains("possible/carried", seen);
        Assert.Contains("possible/open_ended", seen); Assert.Contains("possible/in_window", seen); Assert.Contains("unknown/dates_unknown", seen);
        Assert.Contains("unknown/before_start", seen); Assert.Contains("unknown/ended", seen);
    }

    // ── value equality of literals: the key of a JSON value is equal exactly when jsonb says the values are ─────────────────

    [MemFact]
    public async Task The_json_key_of_a_literal_is_equal_exactly_when_jsonb_equality_says_so()
    {
        await using var layer = await TestLayer.CreateAsync();
        string[] values =
        [
            "1", "1.0", "1.00", "10e-1", "0.1e1", "1e0", "-1", "-0", "0", "0.0", "0e5", "2", "1.5", "15e-1", "100", "1e2", "1E2", "1.0e+2", "0.001", "1e-3", "123456789012345678901234567890", "1.23456789012345678901234567890e29",
            "true", "false", "null", "\"1\"", "\"a\"", "\"A\"", "\"\"", "[]", "{}", "[1]", "[1.0]", "[1,2]", "[2,1]", "[1, 2.0]", "{\"a\":1}", "{\"a\":1.0}", "{\"a\":1,\"b\":2}", "{\"b\":2.00,\"a\":1}", "{\"a\":[1,{\"c\":1.0}]}", "{\"a\":[1.0,{\"c\":1}]}",
            "\"\\u00e9\"", "\"é\"", "{\"a\":null}", "{}", "[null]", "[[]]", "[{}]",
        ];
        await using var conn = await layer.OpenAsync();
        var compared = 0;
        foreach (var a in values)
            foreach (var b in values)
            {
                await using var c = new NpgsqlCommand("select @a::jsonb = @b::jsonb", conn);
                c.Parameters.AddWithValue("a", NpgsqlTypes.NpgsqlDbType.Text, a); c.Parameters.AddWithValue("b", NpgsqlTypes.NpgsqlDbType.Text, b);
                var sql = (bool)(await c.ExecuteScalarAsync())!;
                var port = JsonKey.Of(a) == JsonKey.Of(b);
                Assert.True(sql == port, $"{a} against {b}: jsonb says {sql}, the key says {port}");
                compared++;
            }
        output.WriteLine($"{compared} pairs compared");
    }

    // ── the fixtures ────────────────────────────────────────────────────────────────────────────────────────────────

    private async Task Report(string label, TestLayer layer, int maxDates, long[]? revisions = null)
    {
        var head = await ReadEquivalence.HeadAsync(layer);
        var revs = revisions ?? Enumerable.Range(1, (int)head).Select(i => (long)i).ToArray();
        var dates = await ReadEquivalence.InterestingDatesAsync(layer, maxDates);
        Assert.True(revs.Length >= 2, "at least two revisions");
        Assert.True(dates.Count >= 12, "at least twelve dates");
        var st = await ReadEquivalence.CheckAsync(layer, label, dates, revs);
        output.WriteLine($"{label}: head {head}, revisions [{string.Join(",", revs)}], {st}");
        Assert.True(st.Verdicts > 0 && st.ResolvedRows >= 0);
    }

    [MemFact]
    public async Task The_seed_history_gives_the_same_answers_as_the_sql_functions()
    {
        await using var layer = await (await TestLayer.CreateAsync()).LoadSeedAsync();
        await Report("seed.history", layer, 40);
    }

    [MemFact]
    public async Task Views_of_one_revision_share_one_base_and_never_touch_each_other_or_it()
    {
        await using var layer = await (await TestLayer.CreateAsync()).LoadSeedAsync();
        await using var tx = await layer.Db.BeginReadAsync(null, default);
        var dates = await ReadEquivalence.InterestingDatesAsync(layer, 30);
        string Fingerprint(ReadModel m) => string.Join(";", m.Stmts.Select(s => m.ClassOf(s)[0] + m.ReasonOf(s) + (m.RetractedAt(s) ? "r" : ""))) + "|" + string.Join(";", m.Resolved.Select(r => $"{r.Statement}{r.Rank}{r.IsTop}{r.Conflict}{r.Class}"));
        string BaseFingerprint(ReadBase b) => string.Join(";", b.Stmts.Select(s => $"{s.Id}{s.Review}{s.Polarity}{s.VtPrec}{s.VtLo}{s.Retracted.Count}{s.Whole}{s.Qualifiers.ToJsonString()}"));
        var b = await ReadBase.GetAsync(tx, default);
        var baseBefore = BaseFingerprint(b);
        var expected = dates.ToDictionary(d => d, d => Fingerprint(ReadModel.Of(b, d)));

        // the same date again, after every other date: unchanged; the cache hands out one view per date over one base
        foreach (var d in dates.AsEnumerable().Reverse()) Assert.Equal(expected[d], Fingerprint(ReadModel.Of(b, d)));
        var v1 = await ReadModel.LoadAsync(tx, dates[3], true, default);
        var v1b = await ReadModel.LoadAsync(tx, dates[3], false, default);
        var v2 = await ReadModel.LoadAsync(tx, dates[7], true, default);
        Assert.Same(v1, v1b); Assert.NotSame(v1, v2); Assert.Same(v1.Base, v2.Base); Assert.Same(b, v1.Base);

        // many readers at once, on the shared base and on shared cached views
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 400), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, ct) =>
        {
            await using var t = await layer.Db.BeginReadAsync(null, ct);
            var d = dates[i % dates.Count];
            var m = i % 2 == 0 ? await ReadModel.LoadAsync(t, d, true, ct) : ReadModel.Of(await ReadBase.GetAsync(t, ct), d);
            if (Fingerprint(m) != expected[d]) failures.Add($"{d}");
        });
        Assert.Empty(failures);
        Assert.Equal(baseBefore, BaseFingerprint(b));
    }

    private static readonly string[] MarchSteps = ["01-import", "02-correction", "03-move", "04a-undo", "04b-undo"];

    [MemFact]
    public async Task The_march_scenario_gives_the_same_answers_as_the_sql_functions_at_every_revision()
    {
        await using var layer = await TestLayer.CreateAsync();
        var responses = new Dictionary<string, JsonNode>();
        foreach (var step in MarchSteps)
        {
            var req = (JsonObject)MemFixtures.Substitute(MemFixtures.Json($"march/{step}.request.json"), responses);
            var got = await layer.Remember(req);
            if (!step.Contains('b')) responses["march-" + step[..2]] = got;
        }
        await Report("march scenario", layer, 40);
    }

    [MemFact]
    public async Task The_merge_and_undo_sequence_gives_the_same_answers_as_the_sql_functions()
    {
        await using var layer = await (await TestLayer.CreateAsync()).LoadSeedAsync();
        await layer.Remember(MemFixtures.Obj("seq-merge/01-merge.request.json"));
        await layer.Remember(MemFixtures.Obj("seq-merge/03-undo.request.json"));
        await Report("seed + merge + undo", layer, 30, [2, 3, 4, 5]);
    }

    [MemFact]
    public async Task A_hand_made_ledger_of_oppositions_retractions_identity_conflicts_and_literals_gives_the_same_answers_as_the_sql_functions()
    {
        await using var layer = await TestLayer.CreateAsync();
        await using (var conn = await layer.OpenAsync())
            foreach (var step in OppositionFixture.Steps)
            {
                await using var c = new NpgsqlCommand(step, conn);
                await c.ExecuteNonQueryAsync();
            }
        Assert.Equal(4, await ReadEquivalence.HeadAsync(layer));
        var count = await layer.Scalar<long>("select count(*) from mem.statement");
        output.WriteLine($"hand-made ledger: {count} statements");
        await Report("hand-made ledger", layer, 90);

        // the fixture is not vacuous: each rule that matters is seen to act, at a known revision and date
        Guid S(int n) => Guid.Parse($"5a000000-0000-0000-0000-{n:D12}");
        async Task<ReadModel> View(long rev, string day)
        {
            await using var tx = await layer.Db.BeginReadAsync(rev, default);
            return ReadModel.Of(await ReadBase.GetAsync(tx, default), DateOnly.Parse(day));
        }
        var m2 = await View(2, "2026-09-05");
        Assert.Equal(("unknown", "negated_by"), (m2.ClassOf(m2.ById[S(1)]), m2.ReasonOf(m2.ById[S(1)])));          // a later accepted negation cuts the carried claim
        Assert.Equal("possible", m2.ClassOf(m2.ById[S(2)]));                                                           // other scope: not cut; proposed negation ignored
        Assert.Equal("possible", m2.ClassOf(m2.ById[S(3)]));                                                           // the negation is older than the claim: not cut
        var m1 = await View(1, "2026-09-05");
        Assert.Equal("possible", m1.ClassOf(m1.ById[S(1)]));                                                           // revision 1 has no negation yet
        var lit = await View(2, "2026-08-10");
        Assert.Equal("negated_by", lit.ReasonOf(lit.ById[S(10)]));                                                     // 1 is cut by a negated 1.00 (jsonb equal)
        Assert.Equal("carried", lit.ReasonOf(lit.ById[S(12)]));                                                        // its negation is dated 2026-09-01: not yet
        var obj = await View(2, "2026-09-10");
        Assert.Equal("negated_by", obj.ReasonOf(obj.ById[S(12)]));                                                     // {"a":[1.0,2],"b":1} cut by {"b":1.00,"a":[1,2.0]}
        var conflict = await View(2, "2026-04-01");
        Assert.Contains(conflict.Resolved, r => r.Predicate == "is_external" && r.IsTop && r.Conflict);                  // 1 against 1.0: equal for the cut, different for the conflict flag
        Assert.Contains(conflict.Resolved, r => r.Predicate == "site" && r.Class == "supported" && r.IsTop && r.Conflict);
        var m3 = await View(3, "2026-05-10");
        Assert.True(m3.RetractedAt(m3.ById[S(40)]) && m3.RetractedAt(m3.ById[S(41)]) && m3.RetractedAt(m3.ById[S(42)]));
        Assert.False(m3.RetractedAt(m3.ById[S(43)]) || m3.RetractedAt(m3.ById[S(44)]));
        var m4 = await View(4, "2026-04-20");
        Assert.False(m4.RetractedAt(m4.ById[S(42)]));                                                                  // the restored part of a retracted range
        Assert.True(m4.RetractedAt(m4.ById[S(40)]));
        var a2 = Guid.Parse("ee000000-0000-0000-0000-000000000002"); var a = Guid.Parse("ee000000-0000-0000-0000-000000000001");
        Assert.Equal(a, (await View(2, "2026-09-05")).CanonOf(a2));                                                    // the accepted same_as closure
        Assert.Equal(a2, (await View(4, "2026-09-05")).CanonOf(a2));                                                   // ... retracted whole at revision 4
        Assert.Contains((await View(2, "2026-09-05")).Resolved, r => r.SubjectCanon == a && r.Predicate == "job_title" && r.Scope == "" && r.Rank >= 1);
    }
}

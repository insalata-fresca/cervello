using Cervello.Enrichment.Memory;
using Npgsql;
using Xunit.Sdk;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>
/// Compares the in-memory per-date view of the read model with the SQL reference (mem.time_verdict over mem.statement_state, and mem.resolved_at) on a
/// loaded layer, for a list of revisions and question dates. The first difference fails the test with the row, both ways.
/// </summary>
internal static class ReadEquivalence
{
    public sealed record Stats(int Revisions, int Dates, long Verdicts, long ResolvedRows)
    {
        public override string ToString() => $"{Revisions} revisions x {Dates} dates: {Verdicts} statement verdicts and {ResolvedRows} resolved rows compared";
    }

    private sealed record Verdict(string RawClass, string RawReason, bool Retracted, string Class, string Reason);

    // the reference for the verdict of a statement: time_verdict, then the retraction at X and the opposition of a later accepted negation (contract 3.3 steps 1 and 7)
    private const string VerdictSql = """
        with st as (select * from mem.statement_state(@r)),
             v as (select s.*, t.verdict_class as vc, t.verdict_reason as vr
                     from st s cross join lateral mem.time_verdict(@x::date, s.vf_prec, s.vf_lo, s.vf_hi, s.vt_prec, s.vt_lo, s.vt_hi, s.anchor, s.obs) t),
             neg as materialized (select m.* from st m where m.polarity = 'negated' and m.review = 'accepted' and not coalesce(m.retracted @> @x::date, false)
                                     and m.vt_prec = 'last_seen' and m.vt_lo <= @x::date)
        select v.id, v.vc, v.vr, coalesce(v.retracted @> @x::date, false),
               case when coalesce(v.retracted @> @x::date, false) then 'unknown'
                    when v.vr = 'carried' and v.polarity = 'affirmed' and exists (
                         select 1 from neg m where m.subject_canonical is not distinct from v.subject_canonical and m.predicate = v.predicate and m.scope_key = v.scope_key
                            and m.value_kind = v.value_kind and m.value_canonical is not distinct from v.value_canonical and m.value_text is not distinct from v.value_text
                            and m.value_literal is not distinct from v.value_literal and m.vt_lo > coalesce(v.vt_lo, v.anchor)) then 'unknown'
                    else v.vc end,
               case when coalesce(v.retracted @> @x::date, false) then 'retracted_range'
                    when v.vr = 'carried' and v.polarity = 'affirmed' and exists (
                         select 1 from neg m where m.subject_canonical is not distinct from v.subject_canonical and m.predicate = v.predicate and m.scope_key = v.scope_key
                            and m.value_kind = v.value_kind and m.value_canonical is not distinct from v.value_canonical and m.value_text is not distinct from v.value_text
                            and m.value_literal is not distinct from v.value_literal and m.vt_lo > coalesce(v.vt_lo, v.anchor)) then 'negated_by'
                    else v.vr end
          from v
        """;

    private const string ResolvedSql = """
        select statement, subject_canonical, predicate, scope_key, value_kind, value_canonical, value_literal::text, value_text, certainty,
               verdict_class, verdict_reason, rank, is_top, conflict
          from mem.resolved_at(@x::date, @r)
        """;

    public static async Task<Stats> CheckAsync(TestLayer layer, string label, IReadOnlyList<DateOnly> dates, IReadOnlyList<long> revisions)
    {
        long verdicts = 0, resolved = 0;
        foreach (var rev in revisions)
        {
            await using var tx = await layer.Db.BeginReadAsync(rev, default);
            var b = await ReadBase.GetAsync(tx, default);
            foreach (var x in dates)
            {
                var where = $"{label}, revision {rev}, question date {x:yyyy-MM-dd}";
                var view = ReadModel.Of(b, x);

                // 1. the verdict of every statement
                var expected = new Dictionary<Guid, Verdict>();
                await using (var c = tx.Cmd(VerdictSql))
                {
                    c.Parameters.AddWithValue("r", rev); c.Parameters.AddWithValue("x", x);
                    await using var r = await c.ExecuteReaderAsync();
                    while (await r.ReadAsync()) expected[r.GetGuid(0)] = new Verdict(r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetString(4), r.GetString(5));
                }
                if (expected.Count != b.Stmts.Count) throw new XunitException($"{where}: SQL has {expected.Count} statements, the model {b.Stmts.Count}");
                foreach (var s in b.Stmts)
                {
                    if (!expected.TryGetValue(s.Id, out var e)) throw new XunitException($"{where}: statement {s.Id} is not in statement_state");
                    var raw = view.RawVerdictOf(s);
                    var got = new Verdict(raw.Class, raw.Reason, view.RetractedAt(s), view.ClassOf(s), view.ReasonOf(s));
                    if (got != e)
                        throw new XunitException($"{where}: statement {s.Id} ({s.Predicate} {s.Polarity} {s.ValueKind} scope '{s.Scope}' vf {s.VfPrec} {s.VfLo:yyyy-MM-dd}..{s.VfHi:yyyy-MM-dd} vt {s.VtPrec} {s.VtLo:yyyy-MM-dd}..{s.VtHi:yyyy-MM-dd} anchor {s.Anchor:yyyy-MM-dd} obs [{string.Join(",", s.Obs)}])\n  SQL:   {e}\n  model: {got}");
                    verdicts++;
                }

                // 2. every row of mem.resolved_at
                var sql = new Dictionary<Guid, ResolvedRow>();
                await using (var c = tx.Cmd(ResolvedSql))
                {
                    c.Parameters.AddWithValue("r", rev); c.Parameters.AddWithValue("x", x);
                    await using var r = await c.ExecuteReaderAsync();
                    while (await r.ReadAsync())
                        sql[r.GetGuid(0)] = new ResolvedRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), ReadModel.G(r, 5), ReadModel.S(r, 6), ReadModel.S(r, 7),
                            r.GetString(8), r.GetString(9), r.GetString(10), r.GetInt32(11), r.GetBoolean(12), r.GetBoolean(13));
                }
                var model = new Dictionary<Guid, ResolvedRow>();
                foreach (var row in view.Resolved)
                    if (!model.TryAdd(row.Statement, row)) throw new XunitException($"{where}: the model returns statement {row.Statement} twice");
                foreach (var (id, row) in sql.OrderBy(kv => kv.Key))
                {
                    if (!model.TryGetValue(id, out var m)) throw new XunitException($"{where}: resolved_at has a row the model lacks\n  SQL: {row}");
                    if (m != row) throw new XunitException($"{where}: resolved row differs\n  SQL:   {row}\n  model: {m}");
                }
                foreach (var (id, row) in model.OrderBy(kv => kv.Key))
                    if (!sql.ContainsKey(id)) throw new XunitException($"{where}: the model has a row resolved_at lacks\n  model: {row}");
                resolved += sql.Count;
            }
        }
        return new Stats(revisions.Count, dates.Count, verdicts, resolved);
    }

    /// <summary>The dates a layer is interesting at: every date column of the ledger and a day either side, far past and far future, and a few fixed days around the test clock; thinned evenly to at most <paramref name="max"/> (the first and last are kept).</summary>
    public static async Task<List<DateOnly>> InterestingDatesAsync(TestLayer layer, int max)
    {
        var set = new SortedSet<DateOnly> { new(1990, 1, 1), new(2025, 1, 1), new(2026, 1, 1), new(2026, 6, 15), new(2026, 10, 31), new(2026, 11, 15), new(2026, 12, 2), new(2026, 12, 15), new(2027, 6, 1), new(2099, 12, 31) };
        await using var conn = await layer.OpenAsync();
        await using var c = new NpgsqlCommand("""
            select distinct d from (
              select vf_lo d from mem.statement union select vf_hi from mem.statement union select vt_lo from mem.statement union select vt_hi from mem.statement
              union select anchor from mem.statement union select observed_on from mem.import union select eff_from from mem.retraction union select eff_to from mem.retraction) x
             where d is not null order by 1
            """, conn);
        var core = new List<DateOnly>();
        await using (var r = await c.ExecuteReaderAsync())
            while (await r.ReadAsync()) core.Add(r.GetFieldValue<DateOnly>(0));
        foreach (var d in core) { set.Add(d.AddDays(-1)); set.Add(d); set.Add(d.AddDays(1)); }       // a day before, on and after each
        var all = set.ToList();
        if (all.Count <= max) return all;
        var keep = new HashSet<DateOnly> { all[0], all[^1], new(1990, 1, 1), new(2099, 12, 31) };
        var stride = (double)all.Count / (max - keep.Count);
        for (var i = 0; keep.Count < max && i * stride < all.Count; i++) keep.Add(all[(int)(i * stride)]);
        return all.Where(keep.Contains).ToList();
    }

    public static async Task<long> HeadAsync(TestLayer layer) => await layer.Scalar<long>("select revision from mem.ledger_head");
}

using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Npgsql;
using Xunit;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>Contract section 11: export(A), imported into an empty layer B, exports byte-identical, and B answers the same read queries.</summary>
public sealed class RoundTripTests
{
    private static async Task<List<string>> Lines(TestLayer l, string sql, params (string, object)[] args)
    {
        await using var c = await l.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v);
        var rows = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "~" : r.GetValue(i).ToString())));
        return rows;
    }

    /// <summary>The SQL read battery: identity closure at every revision, events of every person, history of every statement.</summary>
    private static async Task<string> SqlBattery(TestLayer l)
    {
        var sb = new StringBuilder();
        var head = await l.Scalar<long>("select revision from mem.ledger_head");
        for (var rev = 0L; rev <= head; rev++)
        {
            sb.AppendLine($"closure@{rev}");
            foreach (var row in await Lines(l, "select to_jsonb(c)::text from mem.identity_closure(@r) c order by entity", ("r", rev))) sb.AppendLine(row);
            sb.AppendLine($"status@{rev}");
            foreach (var row in await Lines(l, "select to_jsonb(c)::text from mem.entity_status(@r) c order by entity", ("r", rev))) sb.AppendLine(row);
            sb.AppendLine($"resolved@{rev}");
            foreach (var row in await Lines(l, "select to_jsonb(c)::text from mem.resolved_at(date '2026-12-02', @r) c order by statement", ("r", rev))) sb.AppendLine(row);
        }
        foreach (var p in await Lines(l, "select id::text from mem.entity where kind = 'person' order by id"))
        {
            sb.AppendLine("events_of " + p);
            foreach (var row in await Lines(l, "select to_jsonb(e)::text from mem.events_of(@p::uuid, date '0001-01-01', date '9999-12-31', mem.head()) e order by event", ("p", p)))
                sb.AppendLine(row);
        }
        foreach (var s in await Lines(l, "select id::text from mem.statement order by id"))
        {
            sb.AppendLine("history " + s);
            foreach (var row in (await Lines(l, "select to_jsonb(h)::text from mem.statement_history(@s::uuid) h", ("s", s))).Order(StringComparer.Ordinal)) sb.AppendLine(row);
        }
        return sb.ToString();
    }

    [MemFact]
    public async Task Export_import_export_is_byte_identical_and_the_sql_reads_agree()
    {
        await using var a = await TestLayer.CreateAsync();
        await a.LoadSeedAsync();
        var first = await HistoryTests.ExportString(a);

        await using var b = await TestLayer.CreateAsync();
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(first)))
        {
            var r = await b.History.ImportAsync(ms, CancellationToken.None);
            Assert.Equal(3, r["revision"]!.GetValue<long>());
        }
        var second = await HistoryTests.ExportString(b);
        Assert.True(first == second, "export(import(export(A))) differs from export(A)");

        var battery = await SqlBattery(a);
        Assert.True(battery.Length > 10_000);
        Assert.Equal(battery, await SqlBattery(b));
    }

    [MemFact]
    public async Task A_restored_layer_keeps_working_the_ledger_head_and_the_append_only_guard()
    {
        await using var a = await TestLayer.CreateAsync();
        await a.LoadSeedAsync();
        Assert.Equal(3, await a.Scalar<long>("select mem.head()"));
        var ex = await Assert.ThrowsAsync<PostgresException>(() => a.Exec("update mem.entity set kind = 'x'"));
        Assert.Equal("55000", ex.SqlState);
    }

    /// <summary>The IMemory half of the battery (resolve, recall, explain over every fixture request): needs the read side; run it once that is merged.</summary>
    [Trait("needs", "read-side")]
    [MemFact]
    public async Task The_restored_layer_answers_every_fixture_request_like_the_original()
    {
        await using var a = await TestLayer.CreateAsync();
        await a.LoadSeedAsync();
        await using var b = await TestLayer.CreateAsync();
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(await HistoryTests.ExportString(a)))) await b.History.ImportAsync(ms, CancellationToken.None);

        var n = 0;
        foreach (var name in MemFixtures.Pairs().Where(p => p.StartsWith("resolve.") || p.StartsWith("recall.") || p.StartsWith("explain.")))
        {
            var req = MemFixtures.Obj(name + ".request.json");
            Func<TestLayer, Task<JsonObject>> ask = name.StartsWith("resolve.") ? l => l.Memory.ResolveAsync((JsonObject)req.DeepClone(), default)
                : name.StartsWith("recall.") ? l => l.Memory.RecallAsync((JsonObject)req.DeepClone(), default)
                : l => l.Memory.ExplainAsync((JsonObject)req.DeepClone(), default);
            Assert.Equal(CanonJson.Serialize(await ask(a)), CanonJson.Serialize(await ask(b)));
            n++;
        }
        Assert.True(n >= 8);
    }
}

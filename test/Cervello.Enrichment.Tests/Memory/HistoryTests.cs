using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.V2;
using Xunit;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>History import and export (contract section 11): validation errors, determinism and the cutoff.</summary>
public sealed class HistoryTests
{
    internal static string[] SeedLines() => MemFixtures.Text("seed.history.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Re-joins lines and recomputes the footer (rows and sha256) so a test can edit the body and keep the file valid.</summary>
    internal static byte[] WithFooter(IEnumerable<string> bodyLines)
    {
        var body = string.Concat(bodyLines.Select(l => l + "\n"));
        var rows = bodyLines.Count() - 1;
        var footer = CanonJson.Serialize(new JsonObject { ["t"] = "footer", ["rows"] = rows, ["sha256"] = Wire.Sha256(body) });
        return Encoding.UTF8.GetBytes(body + footer + "\n");
    }

    internal static async Task<string> ExportString(TestLayer l, long? upto = null)
    {
        using var ms = new MemoryStream();
        await l.History.ExportAsync(upto, ms, CancellationToken.None);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task<V2Exception> Fails(TestLayer l, byte[] data)
    {
        using var ms = new MemoryStream(data);
        return await Assert.ThrowsAsync<V2Exception>(() => l.History.ImportAsync(ms, CancellationToken.None));
    }

    [MemFact]
    public async Task The_seed_imports_with_its_counts_and_footer_hash()
    {
        await using var l = await TestLayer.CreateAsync();
        await using var s = new MemoryStream(MemFixtures.Bytes("seed.history.jsonl"));
        var r = await l.History.ImportAsync(s, CancellationToken.None);
        Assert.Equal(3, r["revision"]!.GetValue<long>());
        Assert.Equal(133, r["counts"]!["statement"]!.GetValue<long>());
        Assert.Equal("7bef0912afda15818e253586e46546f242fe38bb980de678fd9a7edb210a6ea5", r["sha256"]!.GetValue<string>());
        Assert.Equal(3, await l.Scalar<long>("select revision from mem.ledger_head"));
    }

    [MemFact]
    public async Task A_second_import_into_a_non_empty_layer_is_409_not_empty()
    {
        await using var l = await TestLayer.CreateAsync();
        await l.LoadSeedAsync();
        var ex = await Fails(l, MemFixtures.Bytes("seed.history.jsonl"));
        Assert.Equal((409, "not_empty"), (ex.Status, ex.Code));
    }

    [MemFact]
    public async Task A_footer_that_does_not_match_is_400_bad_footer()
    {
        await using var l = await TestLayer.CreateAsync();
        var text = MemFixtures.Text("seed.history.jsonl").Replace("\"mem.norm/1\"", "\"mem.norm/1\" ", StringComparison.Ordinal);   // legal JSON, other bytes
        var ex = await Fails(l, Encoding.UTF8.GetBytes(text));
        Assert.Equal((400, "bad_footer"), (ex.Status, ex.Code));
        Assert.Equal(0, await l.Scalar<long>("select count(*) from mem.change_set"));   // one transaction: nothing stays
    }

    [MemFact]
    public async Task A_truncated_stream_is_bad_footer_and_writes_nothing()
    {
        await using var l = await TestLayer.CreateAsync();
        var bytes = MemFixtures.Bytes("seed.history.jsonl");
        var ex = await Fails(l, bytes[..(bytes.Length / 2)]);
        Assert.Equal("bad_footer", ex.Code);
        var lines = SeedLines();
        var noFooter = Encoding.UTF8.GetBytes(string.Concat(lines.Take(lines.Length - 1).Select(x => x + "\n")));
        Assert.Equal("bad_footer", (await Fails(l, noFooter)).Code);
        Assert.Equal(0, await l.Scalar<long>("select count(*) from mem.entity"));
    }

    [MemFact]
    public async Task Another_semantic_version_or_vocabulary_or_normalisation_is_409_semantics_mismatch()
    {
        await using var l = await TestLayer.CreateAsync();
        var lines = SeedLines().Take(SeedLines().Length - 1).ToList();
        var version = lines.ToList(); version[0] = version[0].Replace("\"semantic_version\":1", "\"semantic_version\":2");
        Assert.Equal((409, "semantics_mismatch"), (await Fails(l, WithFooter(version))).Let(e => (e.Status, e.Code)));
        var vocab = lines.ToList(); vocab[2] = vocab[2].Replace("\"cardinality\":\"multi\"", "\"cardinality\":\"single\"");
        Assert.Equal("semantics_mismatch", (await Fails(l, WithFooter(vocab))).Code);
        var norm = lines.ToList(); norm[0] = norm[0].Replace("[\"Iris Valdéz\",\"iris valdez\"]", "[\"Iris Valdéz\",\"iris valdéz\"]");
        Assert.Equal("semantics_mismatch", (await Fails(l, WithFooter(norm))).Code);
    }

    [MemFact]
    public async Task A_reference_to_a_missing_row_is_400_bad_reference()
    {
        await using var l = await TestLayer.CreateAsync();
        var lines = SeedLines().Take(SeedLines().Length - 1).Where(x => !x.Contains("\"id\":\"e_0000000000000000000000000000a003\"") || !x.Contains("\"t\":\"entity\"")).ToList();
        var ex = await Fails(l, WithFooter(lines));
        Assert.Equal((400, "bad_reference"), (ex.Status, ex.Code));
    }

    [MemFact]
    public async Task Revisions_must_be_gapless_from_one()
    {
        await using var l = await TestLayer.CreateAsync();
        var lines = SeedLines().Take(SeedLines().Length - 1).Where(x => !x.Contains("\"t\":\"change_set\"") || !x.Contains("\"revision\":2,")).ToList();
        var ex = await Fails(l, WithFooter(lines));
        Assert.Equal(400, ex.Status);
    }

    [MemFact]
    public async Task Export_of_the_seed_has_the_same_rows_as_the_seed_and_is_deterministic()
    {
        await using var l = await TestLayer.CreateAsync();
        await l.LoadSeedAsync();
        var a = await ExportString(l);
        var b = await ExportString(l);
        Assert.Equal(a, b);
        var seed = SeedLines(); var mine = a.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(seed.Length, mine.Length);
        Assert.Equal(seed[0], mine[0]);                                   // the header: counts, pinned vectors
        Assert.Contains("\"t\":\"footer\"", mine[^1]);                      // the footer hash differs from the seed's: section 11 orders entity rows by (change_set, id), the seed does not
        Assert.Equal(Wire.Sha256(string.Concat(mine.Take(mine.Length - 1).Select(x => x + "\n"))), JsonNode.Parse(mine[^1])!["sha256"]!.GetValue<string>());
        Assert.Equal(seed.Skip(1).Take(seed.Length - 2).Order(StringComparer.Ordinal).Count(), mine.Skip(1).Take(mine.Length - 2).Count());
        var s = seed.Skip(1).Take(seed.Length - 2).Order(StringComparer.Ordinal).ToList();
        var m = mine.Skip(1).Take(mine.Length - 2).Order(StringComparer.Ordinal).ToList();
        for (var i = 0; i < s.Count; i++) Assert.True(s[i] == m[i], $"line differs:\n seed {s[i]}\n mine {m[i]}");
    }

    [MemFact]
    public async Task Export_upto_a_revision_keeps_only_rows_up_to_it_and_rejects_a_revision_above_head()
    {
        await using var l = await TestLayer.CreateAsync();
        await l.LoadSeedAsync();
        var one = (await ExportString(l, 1)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var header = JsonNode.Parse(one[0])!;
        Assert.Equal(1, header["head"]!.GetValue<long>());
        Assert.Equal(1, header["counts"]!["change_set"]!.GetValue<long>());
        Assert.Equal(1, header["counts"]!["import"]!.GetValue<long>());
        Assert.Equal(10, header["counts"]!["entity"]!.GetValue<long>());
        Assert.DoesNotContain(one, x => x.Contains("\"t\":\"event_version\""));
        // a cut export is itself a valid history: it imports into an empty layer
        await using var l2 = await TestLayer.CreateAsync();
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(one.Select(x => x + "\n"))));
        Assert.Equal(1, (await l2.History.ImportAsync(ms, CancellationToken.None))["revision"]!.GetValue<long>());
        var ex = await Assert.ThrowsAsync<V2Exception>(() => ExportString(l, 4));
        Assert.Equal("unknown_revision", ex.Code);
    }
}

internal static class LetExt
{
    public static TR Let<T, TR>(this T x, Func<T, TR> f) => f(x);
}

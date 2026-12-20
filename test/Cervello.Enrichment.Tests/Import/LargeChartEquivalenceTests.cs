using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryImport;
using Cervello.Enrichment.Tests.Memory;
using Cervello.Enrichment.Tests.V2;
using Cervello.Enrichment.V2.Repo;
using Xunit;
using Xunit.Abstractions;

namespace Cervello.Enrichment.Tests.Import;

/// <summary>The large synthetic chart of the layer end-to-end test (480 units, 2,300 rows), imported twice (the second snapshot drops 100 rows and is observed a month later), read at many dates through the port and through SQL.</summary>
public sealed class LargeChartEquivalenceTests(ITestOutputHelper output)
{
    [MemFact]
    public async Task A_large_chart_imported_twice_gives_the_same_answers_as_the_sql_functions()
    {
        await using var layer = await TestLayer.CreateAsync();
        var repo = new InMemoryRepoFiles();
        var org = new OrgChartImport(layer.Memory, repo, layer.Clock);
        var first = LayerEndToEndTests.LargeChart(480, 2300);
        var second = LayerEndToEndTests.LargeChart(480, 2200).Replace("2026-11-01T07:00:00Z", "2026-12-01T07:00:00Z", StringComparison.Ordinal);
        Assert.NotEqual(first, second);
        var sw = Stopwatch.StartNew();
        repo.Seed("org/big.json", first);
        var r1 = await org.RunAsync(ImportRig.El(new JsonObject { ["import_key"] = "big-2026-11-01", ["repo_path"] = "org/big.json", ["complete_scopes"] = new JsonArray("big") }), default);
        repo.Seed("org/big.json", second);
        var r2 = await org.RunAsync(ImportRig.El(new JsonObject { ["import_key"] = "big-2026-12-01", ["repo_path"] = "org/big.json", ["complete_scopes"] = new JsonArray("big") }), default);
        Assert.Equal("committed", r1["status"]!.GetValue<string>());
        Assert.Equal("committed", r2["status"]!.GetValue<string>());
        Assert.Equal(2, await layer.Memory.HeadAsync(default));
        output.WriteLine($"two imports: {await layer.Scalar<long>("select count(*) from mem.statement")} statements, {sw.Elapsed.TotalSeconds:F0} s");

        var dates = await ReadEquivalence.InterestingDatesAsync(layer, 14);
        Assert.True(dates.Count >= 12);
        var st = await ReadEquivalence.CheckAsync(layer, "large chart (2,300 rows, two snapshots)", dates, [1, 2]);
        output.WriteLine($"large chart: dates [{string.Join(", ", dates.Select(d => d.ToString("yyyy-MM-dd")))}]\n  {st}");
    }
}

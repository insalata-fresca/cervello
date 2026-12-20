using System.Diagnostics;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Xunit;
using Xunit.Abstractions;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>The read path on a layer of production size: the date-independent facts are loaded once per revision, everything that depends on the question date is derived in memory.</summary>
public sealed class ReadModelPerfTests(ITestOutputHelper output)
{
    [MemFact]
    public async Task A_layer_of_forty_five_thousand_statements_reads_fast_at_a_new_revision_and_at_a_new_date()
    {
        await using var l = await TestLayer.CreateAsync();
        var sw = Stopwatch.StartNew();
        var count = await BigLayer.BuildAsync(l, 3, 2600);
        output.WriteLine($"layer built: {count} statements, head {await l.Memory.HeadAsync(default)}, {sw.Elapsed.TotalSeconds:F1} s");
        Assert.True(count >= 45000);

        // first read after a new revision
        sw.Restart();
        await using (var tx = await l.Db.BeginReadAsync(null, default))
        {
            var m = await ReadModel.LoadAsync(tx, new DateOnly(2026, 12, 2), true, default);
            output.WriteLine($"first read at a new revision: {sw.Elapsed.TotalMilliseconds:F0} ms ({m.Stmts.Count} statements, {m.Resolved.Count} resolved rows)");
        }
        var first = sw.Elapsed;

        // a NEW question date at the revision that is loaded now
        sw.Restart();
        int resolved;
        await using (var tx = await l.Db.BeginReadAsync(null, default))
        {
            var m = await ReadModel.LoadAsync(tx, new DateOnly(2026, 11, 20), true, default);
            resolved = m.Resolved.Count + m.Stmts.Count(s => m.ClassOf(s) == "supported");
        }
        var newDate = sw.Elapsed;
        output.WriteLine($"read for a new question date at a loaded revision: {newDate.TotalMilliseconds:F0} ms ({resolved})");

        // resolve of 3 texts at yet another date (one throw-away call first: the first Resolve of a process pays for compiling the resolver, which no request of a running service does)
        await l.Memory.ResolveAsync(new JsonObject { ["texts"] = new JsonArray("Nobody Here"), ["kind"] = "person", ["meeting_date"] = "2026-09-14" }, default);
        // best of three, each at a date this process has not read before
        var resolve = TimeSpan.MaxValue;
        JsonObject res = null!;
        foreach (var day in new[] { "2026-10-05", "2026-10-06", "2026-10-07" })
        {
            sw.Restart();
            res = await l.Memory.ResolveAsync(new JsonObject
            {
                ["texts"] = new JsonArray(BigLayer.PersonName("c0", 7), BigLayer.PersonName("c1", 1234).Split(' ')[0], "Nobody Here"), ["kind"] = "person", ["meeting_date"] = day,
            }, default);
            output.WriteLine($"ResolveAsync of 3 texts at a new date ({day}): {sw.Elapsed.TotalMilliseconds:F0} ms ({res["results"]!.AsArray().Count} results)");
            if (sw.Elapsed < resolve) resolve = sw.Elapsed;
        }
        Assert.Equal(3, res["results"]!.AsArray().Count);

        Assert.True(first < TimeSpan.FromSeconds(2.5), $"first read took {first.TotalSeconds:F1} s");
        Assert.True(newDate < TimeSpan.FromMilliseconds(150), $"a new date took {newDate.TotalMilliseconds:F0} ms");
        Assert.True(resolve < TimeSpan.FromMilliseconds(500), $"resolve took {resolve.TotalMilliseconds:F0} ms");
    }
}

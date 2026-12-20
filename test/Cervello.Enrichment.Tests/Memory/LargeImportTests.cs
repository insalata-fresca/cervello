using System.Diagnostics;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Xunit;
using Xunit.Abstractions;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>Synthetic org chart of the size the operator expects (about 2,300 member rows, about 14,000 operations): one atomic change-set, measured.</summary>
public sealed class LargeImportTests(ITestOutputHelper output)
{
    [MemFact]
    public async Task A_chart_of_two_thousand_rows_is_one_change_set_and_finishes_in_reasonable_time()
    {
        await using var l = await TestLayer.CreateAsync();
        const int rows = 2300;
        var records = new JsonArray();
        var ops = new JsonArray();
        string Row(int i) => $"big|u{i % 40}|person {i}|0";
        records.Add(new JsonObject { ["key"] = "big|unit|u0", ["path"] = "units/u0", ["original"] = new JsonObject { ["id"] = "u0" } });
        for (var i = 0; i < rows; i++)
        {
            records.Add(new JsonObject { ["key"] = Row(i), ["path"] = "members/" + Row(i), ["original"] = new JsonObject { ["name"] = "Person " + i, ["job"] = "Job " + i % 17 } });
            JsonObject Subject() => new() { ["key"] = new JsonObject { ["ns"] = "chart_row", ["key"] = Row(i) }, ["create"] = new JsonObject { ["kind"] = "person", ["provisional"] = true } };
            JsonObject Op(string pred, JsonNode value) => new()
            {
                ["op"] = "assert", ["subject"] = Subject(), ["predicate"] = pred, ["value"] = value, ["basis"] = "declared",
                ["valid"] = new JsonObject { ["to"] = new JsonObject { ["precision"] = "last_seen", ["date"] = "2026-10-12" } },
                ["qualifiers"] = new JsonObject { ["scope"] = "chart:big/unit:u" + i % 40 },
                ["evidence"] = new JsonArray(new JsonObject { ["kind"] = "source_record", ["record_key"] = Row(i) }),
            };
            ops.Add(Op("name", new JsonObject { ["text"] = "Person " + i }));
            ops.Add(Op("job_title", new JsonObject { ["text"] = "Job " + i % 17 }));
            ops.Add(Op("site", new JsonObject { ["text"] = "VIE" }));
            ops.Add(Op("contract_kind", new JsonObject { ["text"] = "permanent" }));
            ops.Add(Op("is_external", new JsonObject { ["literal"] = false }));
            ops.Add(Op("note", new JsonObject { ["text"] = "row " + i }));
        }
        var req = new JsonObject
        {
            ["idempotency_key"] = "big-import-0001",
            ["import"] = new JsonObject
            {
                ["kind"] = "org_chart", ["scope"] = "chart:big", ["file_sha256"] = new string('c', 64), ["observed_on"] = "2026-10-12", ["complete"] = true,
                ["previous_import"] = null, ["meta"] = new JsonObject(), ["records"] = records,
            },
            ["operations"] = ops,
        };
        var sw = Stopwatch.StartNew();
        var done = await l.Memory.RememberAsync(req, new WriteContext("import", "import.org-chart"), default);
        sw.Stop();
        output.WriteLine($"{ops.Count} operations, {records.Count} source records, one change-set: {sw.Elapsed.TotalSeconds:F1} s");
        Assert.Equal("committed", done["status"]!.GetValue<string>());
        Assert.Equal(1, await l.Memory.HeadAsync(default));
        Assert.Equal(rows * 6, await l.Scalar<long>("select count(*) from mem.statement"));
        Assert.Equal(rows, await l.Scalar<long>("select count(*) from mem.entity"));
        Assert.True(sw.Elapsed < TimeSpan.FromMinutes(3), $"took {sw.Elapsed}");
    }
}

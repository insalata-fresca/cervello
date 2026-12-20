using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>Synthetic charts of production size, built through the real write path (invented names only).</summary>
internal static class BigLayer
{
    private static readonly string[] First = ["Ada", "Bo", "Cy", "Dee", "Eli", "Fay", "Gus", "Hal", "Ivy", "Jun", "Kit", "Lou", "Mia", "Ned", "Oda", "Pia", "Quin", "Rex", "Sol", "Tia"];

    private static readonly string[] Syllables = ["ba", "ko", "ri", "tu", "me", "sa", "lo", "vi", "ne", "do", "fu", "ga", "pe", "zi"];

    /// <summary>The invented name of row <paramref name="i"/> of chart <paramref name="tag"/>: a first name shared by a twentieth of the rows and a surname of four syllables that is distinct per row.</summary>
    public static string PersonName(string tag, int i)
    {
        var n = (tag[^1] - '0') * 10000 + i;
        var sur = string.Concat(Enumerable.Range(0, 4).Select(k => Syllables[n / (int)System.Math.Pow(Syllables.Length, k) % Syllables.Length]));
        return $"{First[i % First.Length]} {char.ToUpperInvariant(sur[0])}{sur[1..]}";
    }

    /// <summary>One chart import of <paramref name="rows"/> member rows, 6 statements per row, each with a source record (so each carries an observation date).</summary>
    public static JsonObject ChartImport(string tag, int rows, string observedOn, string lastSeen, int units = 40)
    {
        var records = new JsonArray();
        var ops = new JsonArray();
        string Row(int i) => $"{tag}|u{i % units}|person {i}|0";
        records.Add(new JsonObject { ["key"] = $"{tag}|unit|u0", ["path"] = "units/u0", ["original"] = new JsonObject { ["id"] = "u0" } });
        for (var i = 0; i < rows; i++)
        {
            records.Add(new JsonObject { ["key"] = Row(i), ["path"] = "members/" + Row(i), ["original"] = new JsonObject { ["name"] = PersonName(tag, i), ["job"] = "Job " + i % 17 } });
            JsonObject Subject() => new() { ["key"] = new JsonObject { ["ns"] = "chart_row", ["key"] = Row(i) }, ["create"] = new JsonObject { ["kind"] = "person", ["provisional"] = true } };
            JsonObject Op(string pred, JsonNode value) => new()
            {
                ["op"] = "assert", ["subject"] = Subject(), ["predicate"] = pred, ["value"] = value, ["basis"] = "declared",
                ["valid"] = new JsonObject { ["to"] = new JsonObject { ["precision"] = "last_seen", ["date"] = lastSeen } },
                ["qualifiers"] = new JsonObject { ["scope"] = $"chart:{tag}/unit:u" + i % units },
                ["evidence"] = new JsonArray(new JsonObject { ["kind"] = "source_record", ["record_key"] = Row(i) }),
            };
            ops.Add(Op("name", new JsonObject { ["text"] = PersonName(tag, i) }));
            ops.Add(Op("job_title", new JsonObject { ["text"] = "Job " + i % 17 }));
            ops.Add(Op("site", new JsonObject { ["text"] = "VIE" }));
            ops.Add(Op("contract_kind", new JsonObject { ["text"] = "permanent" }));
            ops.Add(Op("is_external", new JsonObject { ["literal"] = false }));
            ops.Add(Op("note", new JsonObject { ["text"] = "row " + i }));
        }
        return new JsonObject
        {
            ["idempotency_key"] = "big-import-" + tag,
            ["import"] = new JsonObject
            {
                ["kind"] = "org_chart", ["scope"] = "chart:" + tag, ["file_sha256"] = new string((char)('a' + tag.Length % 6), 63) + tag.Length.ToString("x"), ["observed_on"] = observedOn, ["complete"] = true,
                ["previous_import"] = null, ["meta"] = new JsonObject(), ["records"] = records,
            },
            ["operations"] = ops,
        };
    }

    /// <summary>Adds <paramref name="imports"/> charts of <paramref name="rows"/> rows each; returns the number of statements of the layer.</summary>
    public static async Task<long> BuildAsync(TestLayer l, int imports, int rows)
    {
        for (var k = 0; k < imports; k++)
        {
            var req = ChartImport("c" + k, rows, $"2026-1{k % 3}-1{k % 9 + 1}", $"2026-1{k % 3}-1{k % 9 + 1}");
            var done = await l.Memory.RememberAsync(req, new WriteContext("import", "import.org-chart"), default);
            if (done["status"]!.GetValue<string>() != "committed") throw new InvalidOperationException("import " + k + ": " + done.ToJsonString());
        }
        return await l.Scalar<long>("select count(*) from mem.statement");
    }
}

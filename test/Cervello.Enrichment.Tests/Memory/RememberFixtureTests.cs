using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.V2;
using Xunit;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>The fixture pairs of the write route, the sequences (seq-merge, march) and the March scenario at every (date, revision) pair through the service API.</summary>
public sealed class RememberFixtureTests
{
    // the contract allows these keys of an undo result beyond the fixture sample, and the question text is prose for the agent
    private static readonly HashSet<string> UndoExtras = new() { "voided_evidence", "restored", "skipped" };
    private static readonly HashSet<string> Prose = new() { "question" };

    public static IEnumerable<object[]> RememberPairs() =>
        MemFixtures.Pairs().Where(p => p.StartsWith("remember.", StringComparison.Ordinal)).Select(p => new object[] { p });

    [MemTheory]
    [MemberData(nameof(RememberPairs))]
    public async Task Each_remember_pair_reproduces_on_the_seed(string pair)
    {
        await using var layer = await (await TestLayer.CreateAsync()).LoadSeedAsync();
        var req = MemFixtures.Obj(pair + ".request.json");
        var expected = MemFixtures.Json(pair + ".response.json");
        var got = await layer.Remember(req);
        FixtureMatch.AssertMatches(expected, got, UndoExtras, pair == "remember.preview" ? null : null, pair);
        if (pair == "remember.preview" || expected["status"]!.GetValue<string>() == "confirmation_required")
            Assert.Equal(3, await layer.Memory.HeadAsync(CancellationToken.None));       // nothing written
        else Assert.Equal(4, await layer.Memory.HeadAsync(CancellationToken.None));
    }

    [MemFact]
    public async Task Merge_with_the_operators_words_then_undo_changes_the_grouping_back()
    {
        await using var layer = await (await TestLayer.CreateAsync()).LoadSeedAsync();
        var resolve = MemFixtures.Obj("seq-merge/02-resolve-after-merge.request.json");
        FixtureMatch.AssertMatches(MemFixtures.Json("seq-merge/01-merge.response.json"), await layer.Remember(MemFixtures.Obj("seq-merge/01-merge.request.json")), UndoExtras, Prose, "01 merge");
        FixtureMatch.AssertMatches(MemFixtures.Json("seq-merge/02-resolve-after-merge.response.json"), await layer.Memory.ResolveAsync(resolve, default), null, null, "02 resolve");
        FixtureMatch.AssertMatches(MemFixtures.Json("seq-merge/03-undo.response.json"), await layer.Remember(MemFixtures.Obj("seq-merge/03-undo.request.json")), UndoExtras, Prose, "03 undo");
        FixtureMatch.AssertMatches(MemFixtures.Json("seq-merge/04-resolve-after-undo.response.json"), await layer.Memory.ResolveAsync(MemFixtures.Obj("seq-merge/04-resolve-after-undo.request.json"), default), null, null, "04 resolve");
    }

    private static readonly string[] MarchSteps = ["01-import", "02-correction", "03-move", "04a-undo", "04b-undo"];

    [MemFact]
    public async Task March_scenario_writes_and_answers_at_every_date_and_revision()
    {
        await using var layer = await TestLayer.CreateAsync();
        var responses = new Dictionary<string, JsonNode>();
        foreach (var step in MarchSteps)
        {
            var req = (JsonObject)MemFixtures.Substitute(MemFixtures.Json($"march/{step}.request.json"), responses);
            var got = await layer.Remember(req);
            var key = "march-" + step[..2];
            if (!step.Contains('b')) responses[key] = got;               // 04a is not an answer to chain from; 04b is the last
            FixtureMatch.AssertMatches(MemFixtures.Substitute(MemFixtures.Json($"march/{step}.response.json"), responses), got, UndoExtras, Prose, step);
        }
        Assert.Equal(4, await layer.Memory.HeadAsync(CancellationToken.None));

        var p = await layer.Scalar<Guid>("select entity from mem.entity_key where namespace = 'march' and key = 'P'");
        var names = new Dictionary<string, string>();
        foreach (var k in new[] { "A", "B", "C" })
            names[Wire.Id(Wire.Entity, await layer.Scalar<Guid>("select entity from mem.entity_key where namespace = 'march' and key = @k", ("k", k)))] = k;
        var queries = (JsonArray)MemFixtures.Json("march/queries.json")["queries"]!;
        Assert.Equal(16, queries.Count);
        foreach (var q in queries.Cast<JsonObject>())
        {
            var answer = await layer.Memory.RecallAsync(new JsonObject
            {
                ["entities"] = new JsonArray(Wire.Id(Wire.Entity, p)),
                ["as_of"] = q["valid_on"]!.GetValue<string>(), ["revision"] = q["revision"]!.GetValue<long>(),
            }, default);
            var rows = ((JsonArray?)answer["entities"]![0]!["resolved"]!["reports_to"] ?? new JsonArray())
                .Select(x => $"{names[x!["value"]!["entity"]!.GetValue<string>()]} {x["class"]!.GetValue<string>()}").OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var want = q["expect_visible"]!.AsArray().Select(x => x!.GetValue<string>()).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Assert.True(want.SequenceEqual(rows), $"valid on {q["valid_on"]} at revision {q["revision"]}: expected [{string.Join(", ", want)}] but was [{string.Join(", ", rows)}]");
        }
    }
}

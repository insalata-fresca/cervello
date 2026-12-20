using System.Text.Json.Nodes;
using Xunit;

namespace Cervello.Enrichment.Tests.Memory;

public sealed class ExplainTests(SeededLayerFixture fx) : IClassFixture<SeededLayerFixture>
{
    private TestLayer L => fx.Layer!;

    [MemTheory]
    [InlineData("explain.statement")]
    [InlineData("explain.candidate")]
    public async Task Fixture_pair_is_reproduced(string name)
    {
        var got = await L.Memory.ExplainAsync(MemFixtures.Obj(name + ".request.json"), CancellationToken.None);
        FixtureMatch.AssertMatches(MemFixtures.Json(name + ".response.json"), JsonNode.Parse(got.ToJsonString()), label: name);
    }

    [MemFact]
    public async Task Change_set_fixture_matches_apart_from_the_sample_items()
    {
        var got = await L.Memory.ExplainAsync(MemFixtures.Obj("explain.change-set.request.json"), CancellationToken.None);
        FixtureMatch.AssertMatches(MemFixtures.Json("explain.change-set.response.json"), JsonNode.Parse(got.ToJsonString()), skip: new HashSet<string> { "items" }, label: "explain.change-set");
        var items = got["change_set"]!["items"]!.AsArray();
        Assert.Equal("event_version", items[0]!["type"]!.GetValue<string>());
        Assert.Equal(6 + 18 + 18 + 6 + 18, items.Count);      // event versions, statements, reviews, entities, evidence
    }

    [MemFact]
    public async Task Request_validation_and_not_found()
    {
        foreach (var bad in new[] { "{}", "{\"statement\":\"s_00000000000000000000000000001001\",\"change_set\":1}", "{\"statement\":\"nope\"}", "{\"change_set\":0}", "{\"statement\":\"s_00000000000000000000000000001001\",\"text\":\"x\"}" })
            Assert.Equal(400, (await ReadAsserts.Fails(() => L.Memory.ExplainAsync((JsonObject)JsonNode.Parse(bad)!, CancellationToken.None))).Status);
        Assert.Equal(404, (await ReadAsserts.Fails(() => L.Memory.ExplainAsync(new JsonObject { ["statement"] = "s_00000000000000000000000000009999" }, CancellationToken.None))).Status);
        Assert.Equal(404, (await ReadAsserts.Fails(() => L.Memory.ExplainAsync(new JsonObject { ["change_set"] = 9 }, CancellationToken.None))).Status);
        Assert.Equal(404, (await ReadAsserts.Fails(() => L.Memory.ExplainAsync(new JsonObject { ["candidate"] = "e_00000000000000000000000000009999" }, CancellationToken.None))).Status);
    }

    [MemFact]
    public async Task A_statement_is_invisible_at_an_earlier_revision()
    {
        var e = await ReadAsserts.Fails(() => L.Memory.ExplainAsync(new JsonObject { ["statement"] = "s_00000000000000000000000000001085", ["revision"] = 2 }, CancellationToken.None));
        Assert.Equal(404, e.Status);
    }
}

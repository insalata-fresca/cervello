using System.Text.Json.Nodes;
using Xunit;

namespace Cervello.Enrichment.Tests.Memory;

public sealed class ResolveTests(SeededLayerFixture fx) : IClassFixture<SeededLayerFixture>
{
    private TestLayer L => fx.Layer!;

    [MemTheory]
    [InlineData("resolve.first-name-with-context")]
    [InlineData("resolve.accented-full-name")]
    [InlineData("resolve.unknown-name")]
    public async Task Fixture_pair_is_reproduced(string name)
    {
        var got = await L.Memory.ResolveAsync(MemFixtures.Obj(name + ".request.json"), CancellationToken.None);
        FixtureMatch.AssertMatches(MemFixtures.Json(name + ".response.json"), JsonNode.Parse(got.ToJsonString()), label: name);
    }

    [MemTheory]
    [InlineData("texts", "[]")]
    [InlineData("limit", "11")]
    [InlineData("meeting_date", "\"12/01/2026\"")]
    [InlineData("zzz", "1")]
    public async Task Bad_requests_are_400(string key, string value)
    {
        var req = new JsonObject { ["texts"] = new JsonArray("Tomas") };
        req[key] = JsonNode.Parse(value);
        var e = await ReadAsserts.Fails(() => L.Memory.ResolveAsync(req, CancellationToken.None));
        Assert.Equal(400, e.Status);
    }

    [MemFact]
    public async Task Missing_texts_unknown_revision_and_unknown_context()
    {
        Assert.Equal("missing_field", (await ReadAsserts.Fails(() => L.Memory.ResolveAsync(new JsonObject(), CancellationToken.None))).Code);
        var e = await ReadAsserts.Fails(() => L.Memory.ResolveAsync(new JsonObject { ["texts"] = new JsonArray("x"), ["revision"] = 99 }, CancellationToken.None));
        Assert.Equal("unknown_revision", e.Code);
        var n = await ReadAsserts.Fails(() => L.Memory.ResolveAsync(new JsonObject { ["texts"] = new JsonArray("x"), ["context_entities"] = new JsonArray("e_00000000000000000000000000009999") }, CancellationToken.None));
        Assert.Equal(404, n.Status);
    }

    [MemFact]
    public async Task An_earlier_revision_answers_that_revision()
    {
        var got = await L.Memory.ResolveAsync(new JsonObject { ["texts"] = new JsonArray("Tomas"), ["revision"] = 1 }, CancellationToken.None);
        Assert.Equal(1, got["revision"]!.GetValue<long>());
        var cands = got["results"]![0]!["candidates"]!.AsArray();
        Assert.Equal(2, cands.Count);                       // chart alpha only: Tomas Berg and Tomas Lindqvist
        Assert.NotEqual("high", cands[0]!["label"]!.GetValue<string>());
    }

    [MemFact]
    public async Task Any_order_prefix_and_misspelled_names_are_found()
    {
        async Task<JsonArray> Run(string t) => (await L.Memory.ResolveAsync(new JsonObject { ["texts"] = new JsonArray(t) }, CancellationToken.None))["results"]![0]!["candidates"]!.AsArray();
        var swap = await Run("Lindqvist Tomas");
        Assert.Equal("e_0000000000000000000000000000a007", swap[0]!["entity"]!.GetValue<string>());
        Assert.Equal(90, swap[0]!["signals"]!["name_quality"]!.GetValue<int>());
        var typo = await Run("Marta Quil");
        Assert.Equal("e_0000000000000000000000000000a001", typo[0]!["entity"]!.GetValue<string>());
        Assert.True(typo[0]!["signals"]!["name_quality"]!.GetValue<int>() >= 60);
        Assert.Empty(await Run("Zzyzx Qwerty"));
    }

    [MemFact]
    public async Task A_rejected_same_as_stops_the_grouping()
    {
        await using var l = await (await TestLayer.CreateAsync()).LoadSeedAsync();
        await ReadAsserts.AddChangeSet(l, 4, "reject-0001");
        await l.Exec("insert into mem.review (id, statement, state, change_set) values (gen_random_uuid(), '00000000-0000-0000-0000-000000001072'::uuid, 'rejected', 4)");
        await l.Exec("update mem.ledger_head set revision = 4");
        var got = await l.Memory.ResolveAsync(new JsonObject { ["texts"] = new JsonArray("iris valdez") }, CancellationToken.None);
        var cands = got["results"]![0]!["candidates"]!.AsArray();
        Assert.Equal(2, cands.Count);
        Assert.All(cands, c => Assert.Equal("single", c!["identity"]!["status"]!.GetValue<string>()));
    }

    [MemFact]
    public async Task An_accepted_link_gives_the_seq_merge_answer()
    {
        await using var l = await (await TestLayer.CreateAsync()).LoadSeedAsync();
        await ReadAsserts.AddChangeSet(l, 4, "merge-0001");
        await l.Exec("insert into mem.review (id, statement, state, change_set) values (gen_random_uuid(), '00000000-0000-0000-0000-000000001072'::uuid, 'accepted', 4)");
        await l.Exec("update mem.ledger_head set revision = 4");
        var got = await l.Memory.ResolveAsync(MemFixtures.Obj("seq-merge/02-resolve-after-merge.request.json"), CancellationToken.None);
        FixtureMatch.AssertMatches(MemFixtures.Json("seq-merge/02-resolve-after-merge.response.json"), JsonNode.Parse(got.ToJsonString()), label: "seq-merge/02");
    }
}

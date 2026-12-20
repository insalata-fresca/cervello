using System.Text.Json.Nodes;
using Xunit;

namespace Cervello.Enrichment.Tests.Memory;

public sealed class RecallTests(SeededLayerFixture fx) : IClassFixture<SeededLayerFixture>
{
    private TestLayer L => fx.Layer!;

    [MemTheory]
    [InlineData("recall.person-as-of-snapshot-date")]
    [InlineData("recall.person-depth-1")]
    public async Task Fixture_pair_is_reproduced(string name)
    {
        var got = await L.Memory.RecallAsync(MemFixtures.Obj(name + ".request.json"), CancellationToken.None);
        FixtureMatch.AssertMatches(MemFixtures.Json(name + ".response.json"), JsonNode.Parse(got.ToJsonString()), label: name);
    }

    [MemFact]
    public async Task Request_validation()
    {
        foreach (var bad in new[] { "{}", "{\"entities\":[]}", "{\"entities\":[\"e_00000000000000000000000000009999\"]}", "{\"entities\":[\"x\"],\"depth\":3}",
                                    "{\"entities\":[\"x\"],\"zzz\":1}", "{\"entities\":[\"x\"],\"as_of\":\"2026\"}", "{\"entities\":[\"e_0000000000000000000000000000a005\"],\"revision\":99}" })
        {
            var e = await ReadAsserts.Fails(() => L.Memory.RecallAsync((JsonObject)JsonNode.Parse(bad)!, CancellationToken.None));
            Assert.True(e.Status is 400 or 404, bad);
        }
    }

    [MemFact]
    public async Task A_mention_is_recalled()
    {
        var got = await L.Memory.RecallAsync(new JsonObject { ["entities"] = new JsonArray("m_0000000000000000000000000000f001") }, CancellationToken.None);
        var e = got["entities"]![0]!;
        Assert.Equal("Fred", e["display_name"]!.GetValue<string>());
        Assert.Equal("m_0000000000000000000000000000f001", e["entity"]!.GetValue<string>());
        Assert.Equal(1, e["events"]!["total"]!.GetValue<int>());
    }

    [MemFact]
    public async Task Predicate_filter_and_depth_2_stay_bounded()
    {
        var got = await L.Memory.RecallAsync(new JsonObject
        {
            ["entities"] = new JsonArray("e_0000000000000000000000000000a005"), ["depth"] = 2, ["predicates"] = new JsonArray("job_title", "reports_to"),
        }, CancellationToken.None);
        var e = got["entities"]![0]!;
        Assert.Equal(new[] { "job_title", "reports_to" }, e["statements"]!.AsObject().Select(kv => kv.Key).OrderBy(x => x).ToArray());
        Assert.True(got["related"]!.AsArray().Count <= 40);
        Assert.All(got["related"]!.AsArray(), r => Assert.InRange(r!["depth"]!.GetValue<int>(), 1, 2));
    }

    [MemFact]
    public async Task Range_retraction_negation_and_the_statement_bound()
    {
        await using var l = await (await TestLayer.CreateAsync()).LoadSeedAsync();
        // revision 4: Dario's job title is retracted on [2026-11-01, inf); a negated member_of (same scope and value) is seen on 2026-11-15
        await ReadAsserts.AddChangeSet(l, 4, "retract-0001");
        await l.Exec("insert into mem.retraction (id, change_set, target, whole, eff_from, eff_to) values (gen_random_uuid(), 4, '00000000-0000-0000-0000-000000001022', false, '2026-11-01', null)");
        await l.Exec("insert into mem.statement (id, change_set, seq, subject_entity, predicate, polarity, value_kind, value_entity, qualifiers, basis, certainty, vf_prec, vt_prec, vt_lo, vt_hi, anchor) " +
                     "values ('00000000-0000-0000-0000-00000000aa01', 4, 0, '00000000-0000-0000-0000-00000000a005', 'member_of', 'negated', 'entity', '00000000-0000-0000-0000-00000000c003', " +
                     "'{\"scope\":\"chart:alpha/unit:u-a2\"}', 'declared', 'firm', 'unknown', 'last_seen', '2026-11-15', '2026-11-15', '2026-11-15')");
        await l.Exec("insert into mem.review (id, statement, state, change_set) values (gen_random_uuid(), '00000000-0000-0000-0000-00000000aa01', 'accepted', 4)");
        await l.Exec("insert into mem.evidence (id, statement, change_set, kind, wording, said_at, interface) values (gen_random_uuid(), '00000000-0000-0000-0000-00000000aa01', 4, 'operator_statement', 'no longer', '2026-11-15', 'other')");
        await l.Exec("update mem.ledger_head set revision = 4");

        var got = await l.Memory.RecallAsync(new JsonObject { ["entities"] = new JsonArray("e_0000000000000000000000000000a005"), ["as_of"] = "2026-11-20" }, CancellationToken.None);
        var ent = got["entities"]![0]!;
        var jt = ent["statements"]!["job_title"]![0]!;
        Assert.Equal("unknown", jt["time"]!["class"]!.GetValue<string>());
        Assert.Equal("retracted_range", jt["time"]!["reason"]!.GetValue<string>());
        Assert.Equal("2026-11-01", jt["retracted"]!["from"]!.GetValue<string>());
        Assert.Null(jt["retracted"]!["to"]);
        Assert.False(ent["resolved"]!.AsObject().ContainsKey("job_title"));
        var member = ent["statements"]!["member_of"]!.AsArray().First(s => s!["polarity"]!.GetValue<string>() == "affirmed")!;
        Assert.Equal("negated_by", member["time"]!["reason"]!.GetValue<string>());
        Assert.False(ent["resolved"]!.AsObject().ContainsKey("member_of"));
        var before = await l.Memory.RecallAsync(new JsonObject { ["entities"] = new JsonArray("e_0000000000000000000000000000a005"), ["as_of"] = "2026-10-20" }, CancellationToken.None);
        Assert.Equal("possible", before["entities"]![0]!["statements"]!["job_title"]![0]!["time"]!["class"]!.GetValue<string>());

        // the bound: 250 notes, the newest 200 are kept
        await ReadAsserts.AddChangeSet(l, 5, "notes-0001");
        await l.Exec("insert into mem.statement (id, change_set, seq, subject_entity, predicate, value_kind, value_text, basis, anchor) " +
                     "select gen_random_uuid(), 5, g, '00000000-0000-0000-0000-00000000a005', 'note', 'text', 'n' || g, 'declared', '2026-12-02' from generate_series(1, 250) g");
        await l.Exec("insert into mem.review (id, statement, state, change_set) select gen_random_uuid(), id, 'accepted', 5 from mem.statement where change_set = 5");
        await l.Exec("insert into mem.evidence (id, statement, change_set, kind, wording, said_at, interface) select gen_random_uuid(), id, 5, 'operator_statement', 'w', '2026-12-02', 'other' from mem.statement where change_set = 5");
        await l.Exec("update mem.ledger_head set revision = 5");
        var big = (await l.Memory.RecallAsync(new JsonObject { ["entities"] = new JsonArray("e_0000000000000000000000000000a005") }, CancellationToken.None))["entities"]![0]!;
        Assert.True(big["truncated"]!.GetValue<bool>());
        Assert.Equal(200, big["statements"]!.AsObject().Sum(kv => kv.Value!.AsArray().Count));
        Assert.Equal(200, big["statements"]!["note"]!.AsArray().Count);
        Assert.False(big["resolved"]!.AsObject().ContainsKey("note"));          // note is context, never resolved
    }
}

using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.V2;
using Xunit;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>The requests of package B: add_evidence, extra keys and $ref premises, complete participant lists, replay by key, name lookup, baseline bounds, event source.</summary>
public sealed class RememberFollowupTests
{
    private static string E(string tail) => "e_" + new string('0', 28) + tail;
    private const string Op = """{"kind":"operator_statement","wording":"the operator said so","said_at":"2026-12-02"}""";
    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;
    private static JsonObject Req(string key, string ops, string? extra = null) =>
        J($$"""{"idempotency_key":"{{key}}","evidence":[{{Op}}],"operations":{{ops}},"logged_at":"2026-12-02T09:12"{{(extra is null ? "" : "," + extra)}}}""");

    [MemFact]
    public async Task Add_evidence_appends_to_an_existing_statement_without_touching_it()
    {
        await using var l = await (await TestLayer.CreateAsync()).LoadSeedAsync();
        var st = await l.Scalar<string>("select 's_' || replace(id::text, '-', '') from mem.statement where subject_entity = @e and predicate = 'job_title'", ("e", Guid.Parse("00000000-0000-0000-0000-00000000a004")));
        var done = await l.Remember(Req("addev-0001", $$"""[{"op":"add_evidence","target":"{{st}}"}]""".Replace("}]", ",\"evidence\":[{\"kind\":\"reference\",\"ref\":\"rec://x\",\"limitation\":\"unverified\"}]}]")));
        Assert.Equal("created", done["results"]![0]!["action"]!.GetValue<string>());
        Assert.Equal(1, done["results"]![0]!["evidence_added"]!.GetValue<int>());
        Assert.Equal(134, await l.Scalar<long>("select count(*) from mem.evidence"));
        Assert.Equal(133, await l.Scalar<long>("select count(*) from mem.statement"));
        var again = await l.Remember(Req("addev-0002", $$"""[{"op":"add_evidence","target":"{{st}}","evidence":[{"kind":"reference","ref":"rec://x","limitation":"unverified"}]}]"""));
        Assert.Equal("exists", again["results"]![0]!["action"]!.GetValue<string>());
    }

    [MemFact]
    public async Task Extra_keys_provisional_flag_and_statement_refs_as_premises_work()
    {
        await using var l = await TestLayer.CreateAsync();
        var ops = """
          [{"op":"assert","ref":"$s1","subject":{"key":{"ns":"dossier","key":"anna"},"keys":[{"ns":"slug","key":"anna"},{"ns":"alt","key":"a-1"}],"create":{"kind":"person","provisional":false}},"predicate":"name","value":{"text":"Anna"},"basis":"declared"},
           {"op":"assert","subject":"$none","predicate":"note","value":{"text":"x"},"basis":"declared"}]
          """;
        Assert.Equal("unknown_reference", (await Assert.ThrowsAsync<V2Exception>(() => l.Remember(Req("keys-0001", ops)))).Code);
        var ok = """
          [{"op":"assert","ref":"$s1","subject":{"key":{"ns":"dossier","key":"anna"},"keys":[{"ns":"slug","key":"anna"},{"ns":"alt","key":"a-1"}],"create":{"kind":"person","provisional":false}},"predicate":"name","value":{"text":"Anna"},"basis":"declared"},
           {"op":"assert","subject":{"key":{"ns":"slug","key":"anna"}},"predicate":"note","value":{"text":"inferred"},"basis":"inferred","evidence":[{"kind":"agent_inference","premises":["$s1"],"rationale":"from the name"}]},
           {"op":"add_evidence","target":"$s1","evidence":[{"kind":"reference","ref":"rec://y","limitation":"unverified"}]}]
          """;
        var done = await l.Remember(Req("keys-0002", ok));
        Assert.Equal("committed", done["status"]!.GetValue<string>());
        Assert.Equal(3, await l.Scalar<long>("select count(*) from mem.entity_key"));
        Assert.False(await l.Scalar<bool>("select created_provisional from mem.entity"));
        Assert.Equal("proposed", await l.Scalar<string>("select state from mem.review r join mem.statement s on s.id = r.statement where s.predicate = 'note'"));
        var hit = await l.Memory.FindByNormNameAsync("anna", "person", default);
        var m = Assert.Single(hit);
        Assert.Equal("name", m.Predicate);
        Assert.Empty(await l.Memory.FindByNormNameAsync("anna", "org_unit", default));
    }

    [MemFact]
    public async Task A_complete_participant_list_retracts_the_missing_ones_and_the_answer_lists_the_participations()
    {
        await using var l = await (await TestLayer.CreateAsync()).LoadSeedAsync();
        string Ev(string people) => $$"""[{"op":"event","key":{"ns":"legacy_event","key":"ev_ev1"},"participants_complete":true,"participants":[{{people}}]}]""";
        var done = await l.Remember(Req("part-0001", Ev($"\"{E("a001")}\",\"{E("a005")}\"")));      // ev1 had dario(a005), tomasL(a007), tomasB(a003)
        var r = done["results"]![0]!;
        Assert.Equal(2, r["retracted_participants"]!.AsArray().Count);
        Assert.Equal(2, r["participations"]!.AsArray().Count);
        var events = await l.Memory.EventsAsync(E("a007"), new DateTime(2026, 9, 1), new DateTime(2026, 9, 30), null, null, 10, false, default);
        Assert.Empty(events);
    }

    [MemFact]
    public async Task Replay_by_key_import_replay_with_another_body_baseline_bounds_and_event_source()
    {
        await using var l = await TestLayer.CreateAsync();
        JsonObject Imp(string key, string observed, string name) => J("""
          {"idempotency_key":"__KEY__","import":{"kind":"org_chart","scope":"chart:z","file_sha256":"__SHA__","observed_on":"__OBS__","complete":false,"previous_import":null,"meta":{},
            "records":[{"key":"z|u|ann|0","path":"p","original":{"name":"Ann"}}]},
           "operations":[{"op":"assert","subject":{"key":{"ns":"chart_row","key":"z|u|ann|0"},"create":{"kind":"person"}},"predicate":"name","value":{"text":"__NAME__"},"basis":"declared",
             "valid":{"to":{"precision":"last_seen","date":"__OBS__"}},"evidence":[{"kind":"source_record","record_key":"z|u|ann|0"}]}]}
          """.Replace("__SHA__", new string('d', 64)).Replace("__KEY__", key).Replace("__OBS__", observed).Replace("__NAME__", name));
        var ctx = new WriteContext("import", "import.org-chart");
        var first = await l.Memory.RememberAsync(Imp("imp-key-0001", "2026-10-12", "Ann"), ctx, default);
        Assert.Null(await l.Memory.TryReplayAsync("never-used-key", default));
        var stored = await l.Memory.TryReplayAsync("imp-key-0001", default);
        Assert.True(stored!["replayed"]!.GetValue<bool>());
        Assert.Equal(first["import"]!.GetValue<string>(), stored["import"]!.GetValue<string>());
        var other = await l.Memory.RememberAsync(Imp("imp-key-0001", "2026-10-12", "Anne"), ctx, default);   // re-planned body, same key
        Assert.True(other["replayed"]!.GetValue<bool>());
        Assert.Equal(1, await l.Memory.HeadAsync(default));

        await l.Memory.RememberAsync(Imp("imp-key-0002", "2026-11-20", "Ann"), ctx, default);                  // a later snapshot of the same row
        var b = await l.Memory.BaselineAsync("chart:z", new DateOnly(2026, 10, 12), default);
        var rec = Assert.Single(b.Records);
        Assert.Equal(new DateOnly(2026, 11, 20), rec.NextObservedOn);
        Assert.Equal("text:Ann", rec.Claims[0].ValueKey);
        var later = await l.Memory.BaselineAsync("chart:z", new DateOnly(2026, 12, 1), default);
        Assert.Null(Assert.Single(later.Records).NextObservedOn);

        var ev = await l.Remember(Req("src-0001", """[{"op":"event","kind":"note","occurred":{"at":"2026-12-01T10:00","precision":"minute"},"title":"T","locator":{"sources":["chat://x"]},"document":{"archive_path":"opencloud://cervello/notes/2026/n1.md","sha256":"__S__"}}]""".Replace("__S__", new string('e', 64))));
        var rows = await l.Memory.EventsAsync(null, new DateTime(2026, 12, 1), new DateTime(2026, 12, 2), null, null, 10, false, default);
        Assert.Equal("opencloud://cervello/notes/2026/n1.md", Assert.Single(rows).Source);
        Assert.Equal("chat://x", rows[0].Locator!["sources"]![0]!.GetValue<string>());
        Assert.NotNull(ev);
    }
}

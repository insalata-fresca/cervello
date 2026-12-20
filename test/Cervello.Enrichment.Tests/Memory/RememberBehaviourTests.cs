using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.V2;
using Npgsql;
using Xunit;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>The write route beyond the fixtures: idempotency, concurrency, the gates, undo edge cases, events, imports, validation, immutability, the migrator.</summary>
public sealed class RememberBehaviourTests
{
    private static string E(string tail) => "e_" + new string('0', 28) + tail;
    private static string S(string tail) => "s_" + new string('0', 28) + tail;
    private const string Op = """{"kind":"operator_statement","wording":"the operator said so","said_at":"2026-12-02"}""";
    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;
    private static JsonObject Req(string key, string ops, string? extra = null, string evidence = Op) =>
        J($$"""{"idempotency_key":"{{key}}","evidence":[{{evidence}}],"operations":{{ops}},"logged_at":"2026-12-02T09:12"{{(extra is null ? "" : "," + extra)}}}""");
    private static string Note(string subject, string text) =>
        $$"""{"op":"assert","subject":"{{subject}}","predicate":"note","value":{"text":"{{text}}"},"basis":"declared"}""";

    private static async Task<V2Exception> Fails(Task<JsonObject> t) => await Assert.ThrowsAsync<V2Exception>(() => t);

    private static async Task<TestLayer> Seeded() => await (await TestLayer.CreateAsync()).LoadSeedAsync();

    [MemFact]
    public async Task A_replay_answers_the_stored_result_and_a_different_request_under_the_same_key_conflicts()
    {
        await using var l = await Seeded();
        var first = await l.Remember(Req("replay-0001", $"[{Note(E("b002"), "one")}]"));
        var again = await l.Remember(Req("replay-0001", $"[{Note(E("b002"), "one")}]"));
        Assert.True(again["replayed"]!.GetValue<bool>());
        Assert.Equal(Wire.Canon(first["results"]), Wire.Canon(again["results"]));
        Assert.Equal(4, await l.Memory.HeadAsync(default));
        var ex = await Fails(l.Remember(Req("replay-0001", $"[{Note(E("b002"), "two")}]")));
        Assert.Equal((409, "idempotency_conflict"), (ex.Status, ex.Code));
    }

    [MemFact]
    public async Task A_stale_expected_revision_is_a_409_and_a_preview_does_not_consume_the_key()
    {
        await using var l = await Seeded();
        var stale = await Fails(l.Remember(Req("stale-0001", $"[{Note(E("b002"), "x")}]", "\"expected_revision\":2")));
        Assert.Equal("stale_revision", stale.Code);
        Assert.Equal(3, stale.Details!["head"]!.GetValue<long>());
        var preview = await l.Remember(Req("preview-0001", $"[{Note(E("b002"), "x")}]", "\"confirm\":false"));
        Assert.Equal("preview", preview["status"]!.GetValue<string>());
        Assert.False(preview["ids_final"]!.GetValue<bool>());
        Assert.Equal(3, await l.Memory.HeadAsync(default));
        var real = await l.Remember(Req("preview-0001", $"[{Note(E("b002"), "x")}]", "\"expected_revision\":3"));
        Assert.Equal(4, real["revision"]!.GetValue<long>());
    }

    [MemFact]
    public async Task Concurrent_writers_get_gapless_revisions_and_identical_requests_make_one_change_set()
    {
        await using var l = await Seeded();
        var many = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => l.Remember(Req($"conc-distinct-{i}", $"[{Note(E("b002"), "n" + i)}]"))));
        Assert.Equal(Enumerable.Range(4, 8).Select(x => (long)x), many.Select(m => m["revision"]!.GetValue<long>()).OrderBy(x => x));
        Assert.Equal(8, await l.Scalar<long>("select count(*) from mem.change_set where revision > 3"));
        Assert.Equal(11, await l.Scalar<long>("select max(revision) from mem.change_set"));
        Assert.Equal(11, await l.Memory.HeadAsync(default));

        var same = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => l.Remember(Req("conc-same-0001", $"[{Note(E("b002"), "same")}]"))));
        Assert.Equal(1, same.Count(x => !x["replayed"]!.GetValue<bool>()));
        Assert.Equal(12, await l.Memory.HeadAsync(default));
        Assert.Equal(1, await l.Scalar<long>("select count(*) from mem.change_set where idempotency_key = 'conc-same-0001'"));
    }

    [MemFact]
    public async Task Assert_is_idempotent_per_claim_and_polarity_is_stored_and_returned()
    {
        await using var l = await Seeded();
        var neg = """{"op":"assert","subject":"__S__","predicate":"works_with","value":{"entity":"__V__"},"basis":"declared","polarity":"negated","valid":{"from":{"precision":"unknown"},"to":{"precision":"last_seen","date":"2026-12-02"},"wording":"no longer"}}"""
            .Replace("__S__", E("a002")).Replace("__V__", E("a005"));
        var r1 = await l.Remember(Req("polar-0001", $"[{neg}]"));
        Assert.Equal("created", r1["results"]![0]!["action"]!.GetValue<string>());
        var r2 = await l.Remember(Req("polar-0002", $"[{neg}]"));
        Assert.Equal("exists", r2["results"]![0]!["action"]!.GetValue<string>());
        Assert.Equal(r1["results"]![0]!["statement"]!.GetValue<string>(), r2["results"]![0]!["statement"]!.GetValue<string>());
        Assert.Equal("negated", await l.Scalar<string>("select polarity from mem.statement where predicate = 'works_with'"));
        var recall = await l.Memory.RecallAsync(J($$"""{"entities":["{{E("a002")}}"]}"""), default);
        Assert.Equal("negated", recall["entities"]![0]!["statements"]!["works_with"]![0]!["polarity"]!.GetValue<string>());
        var bad = await Fails(l.Remember(Req("polar-0003", $"[{neg.Replace("negated", "maybe")}]")));
        Assert.Equal((400, "invalid_field"), (bad.Status, bad.Code));
        var relate = """{"op":"relate","subject":"__S__","predicate":"works_with","object":"__V__","basis":"declared","polarity":"negated"}""".Replace("__S__", E("a003")).Replace("__V__", E("a005"));
        await l.Remember(Req("polar-0004", $"[{relate}]"));
        Assert.Equal(2, await l.Scalar<long>("select count(*) from mem.statement where polarity = 'negated'"));
    }

    [MemFact]
    public async Task A_range_retraction_ends_only_the_half_open_range_in_recall()
    {
        await using var l = await Seeded();
        var target = await l.Scalar<string>("select 's_' || replace(id::text, '-', '') from mem.statement where subject_entity = @e and predicate = 'job_title'", ("e", Guid.Parse("00000000-0000-0000-0000-00000000a004")));
        var retract = $$"""[{"op":"retract","target":"{{target}}","range":{"from":"2026-11-01","to":"2026-12-01"},"reason":"wrong for November"}]""";
        var done = await l.Remember(Req("range-0001", retract));
        Assert.Equal("created", done["results"]![0]!["action"]!.GetValue<string>());
        string Class(string day, long rev) =>
            l.Memory.RecallAsync(J($$"""{"entities":["{{E("a004")}}"],"as_of":"{{day}}","revision":{{rev}}}"""), default).Result["entities"]![0]!["statements"]!["job_title"]![0]!["time"]!["class"]!.GetValue<string>();
        Assert.Equal("unknown", Class("2026-11-15", 4));          // inside [from, to)
        Assert.Equal("possible", Class("2026-12-01", 4));         // the end is open: the retraction does not cover it
        Assert.Equal("possible", Class("2026-10-31", 4));
        Assert.Equal("possible", Class("2026-11-15", 3));         // as known before the retraction
        var again = await l.Remember(Req("range-0002", retract));
        Assert.Equal("exists", again["results"]![0]!["action"]!.GetValue<string>());
    }

    [MemFact]
    public async Task A_same_as_written_by_assert_or_relate_is_accepted_only_with_the_operators_words()
    {
        await using var l = await Seeded();
        var weak = """{"kind":"reference","ref":"rec://r1","limitation":"unverified"}""";
        var asserted = $$"""{"op":"assert","subject":"{{E("a001")}}","predicate":"same_as","value":{"entity":"{{E("a003")}}"},"basis":"declared","review":"accepted"}""";
        var related = $$"""{"op":"relate","subject":"{{E("a001")}}","predicate":"same_as","object":"{{E("a003")}}","basis":"declared","review":"accepted"}""";
        var before = await l.Memory.HeadAsync(default);
        foreach (var (key, op) in new[] { ("sameas-0001", asserted), ("sameas-0002", related) })
        {
            var ask = await l.Remember(Req(key, $"[{op}]", null, weak));
            Assert.NotEqual("committed", ask["status"]!.GetValue<string>());
            Assert.Equal("identity_change", ask["requests"]![0]!["code"]!.GetValue<string>());
            Assert.Equal("operator_statement", ask["requests"]![0]!["needs"]!.GetValue<string>());
        }
        Assert.Equal(before, await l.Memory.HeadAsync(default));
        Assert.Equal(0, await l.Scalar<long>("select count(*) from mem.statement where predicate = 'same_as' and subject_entity = @e", ("e", Guid.Parse("00000000-0000-0000-0000-00000000a001"))));

        var ok = await l.Remember(Req("sameas-0003", $"[{asserted}]"));              // the batch evidence is the operator's words
        Assert.Equal("committed", ok["status"]!.GetValue<string>());
        Assert.Equal("accepted", await l.Scalar<string>("select r.state from mem.review r join mem.statement s on s.id = r.statement where s.predicate = 'same_as' and s.subject_entity = @e", ("e", Guid.Parse("00000000-0000-0000-0000-00000000a001"))));
    }

    [MemFact]
    public async Task A_proposed_same_as_with_weak_evidence_still_commits()
    {
        await using var l = await Seeded();
        var weak = """{"kind":"reference","ref":"rec://r1","limitation":"unverified"}""";
        var proposed = $$"""{"op":"assert","subject":"{{E("a001")}}","predicate":"same_as","value":{"entity":"{{E("a003")}}"},"basis":"inferred","certainty":"tentative","review":"proposed"}""";
        var done = await l.Remember(Req("sameas-0004", $"[{proposed}]", null, weak));
        Assert.Equal("committed", done["status"]!.GetValue<string>());
        Assert.Equal("proposed", await l.Scalar<string>("select r.state from mem.review r join mem.statement s on s.id = r.statement where s.predicate = 'same_as' and s.subject_entity = @e", ("e", Guid.Parse("00000000-0000-0000-0000-00000000a001"))));
    }

    [MemFact]
    public async Task Review_with_many_targets_accepts_all_links_in_one_batch_and_needs_the_operator()
    {
        await using var l = await Seeded();
        var links = await l.Remember(Req("review-0000", "[]".Replace("[]", "[" + Note(E("a001"), "probe") + "]")));   // a harmless write to learn nothing: keep the key space tidy
        var ids = await GetLinks(l);
        Assert.Equal(2, ids.Count);
        var ask = await l.Remember(Req("review-0001", $$"""[{"op":"review","targets":["{{ids[0]}}","{{ids[1]}}"],"state":"accepted"}]""", null, """{"kind":"agent_inference","premises":["__P__"],"rationale":"x"}""".Replace("__P__", ids[0])));
        Assert.Equal("review_needs_operator", ask["requests"]![0]!["code"]!.GetValue<string>());
        var ok = await l.Remember(Req("review-0002", $$"""[{"op":"review","targets":["{{ids[0]}}","{{ids[1]}}"],"state":"accepted"}]"""));
        Assert.Equal(2, ok["results"]![0]!["reviews"]!.AsArray().Count);
        Assert.Equal(2, await l.Scalar<long>("select count(*) from mem.review where change_set = @c and state = 'accepted'", ("c", 5L)));
        Assert.Equal(2, await l.Scalar<long>("select count(*) from mem.evidence where review is not null and change_set = 5"));
        // a rejected link stops the grouping in resolve
        await l.Remember(Req("review-0003", $$"""[{"op":"review","target":"{{ids[0]}}","state":"rejected"}]"""));
        var resolved = await l.Memory.ResolveAsync(J("""{"texts":["iris valdez"],"meeting_date":"2026-12-01"}"""), default);
        Assert.Equal(2, resolved["results"]![0]!["candidates"]!.AsArray().Count);
    }

    private static async Task<List<string>> GetLinks(TestLayer l)
    {
        var list = new List<string>();
        await using var c = await l.OpenAsync();
        await using var cmd = new NpgsqlCommand("select 's_' || replace(id::text, '-', '') from mem.statement where predicate = 'same_as' order by id", c);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(r.GetString(0));
        return list;
    }

    [MemFact]
    public async Task Undo_edge_cases_already_undone_imports_alone_and_a_superseded_review()
    {
        await using var l = await Seeded();
        var links = await GetLinks(l);
        var merged = await l.Remember(Req("undo-0001", $$"""[{"op":"merge","a":"{{E("a002")}}","b":"{{E("b002")}}"}]"""));        // revision 4: accepts the proposed link
        Assert.Equal("committed", merged["status"]!.GetValue<string>());
        await l.Remember(Req("undo-0002", $$"""[{"op":"review","target":"{{links[0]}}","state":"rejected"}]"""));                  // revision 5 supersedes it
        var asks = await l.Remember(Req("undo-0003", """[{"op":"undo","change_set":4}]"""));
        Assert.Equal("dependents", asks["requests"]![0]!["code"]!.GetValue<string>());
        Assert.Equal("reviews_statement", asks["requests"]![0]!["dependents"]![0]!["reason"]!.GetValue<string>());
        Assert.Equal(5, asks["requests"]![0]!["dependents"]![0]!["revision"]!.GetValue<long>());
        Assert.Equal(5, await l.Memory.HeadAsync(default));
        var undone = await l.Remember(Req("undo-0004", """[{"op":"undo","change_set":4}]""", "\"acknowledge_dependents\":[5]"));
        Assert.Equal("committed", undone["status"]!.GetValue<string>());
        Assert.Equal("superseded", undone["results"]![0]!["skipped"]![0]!["reason"]!.GetValue<string>());
        Assert.Equal("rejected", await l.Scalar<string>("select state from mem.review where statement = @s order by change_set desc limit 1", ("s", Guid.Parse(links[0][2..]))));
        Assert.Equal(1, await l.Scalar<long>("select count(*) from mem.evidence_state where change_set = 6 and state = 'void'"));

        var twice = await Fails(l.Remember(Req("undo-0005", """[{"op":"undo","change_set":4}]""")));
        Assert.Equal((409, "already_undone"), (twice.Status, twice.Code));
        var imp = await Fails(l.Remember(Req("undo-0006", """[{"op":"undo","change_set":1}]""")));
        Assert.Equal("undo_import_unsupported", imp.Code);
        var alone = await Fails(l.Remember(Req("undo-0007", $$"""[{"op":"undo","change_set":5},{{Note(E("a001"), "x")}}]""")));
        Assert.Equal("undo_must_be_alone", alone.Code);
        var unknown = await Fails(l.Remember(Req("undo-0008", """[{"op":"undo","change_set":99}]""")));
        Assert.Equal("unknown_change_set", unknown.Code);
    }

    [MemFact]
    public async Task Events_write_versions_and_participants_and_an_undo_skips_a_superseded_version()
    {
        await using var l = await Seeded();
        string Ev(string title, string extra = "") => $$"""{"op":"event","ref":"$ev","key":{"ns":"legacy_event","key":"ev_new1"},"kind":"decision","occurred":{"at":"2026-12-01T09:31","precision":"minute"},"title":"{{title}}"{{extra}}}""";
        var withPeople = ",\"participants\":[\"" + E("a003") + "\",{\"text\":\"Zed\"}]";
        var first = await l.Remember(Req("event-0001", "[" + Ev("Budget call", withPeople) + "]"));
        Assert.Equal("created", first["results"]![0]!["action"]!.GetValue<string>());
        Assert.Equal(2, first["results"]![0]!["participants"]!.AsArray().Count);
        Assert.Single(first["results"]![0]!["mentions"]!.AsArray());
        var rows = await l.Memory.EventsAsync(E("a003"), new DateTime(2026, 12, 1), new DateTime(2026, 12, 2), null, null, 10, false, default);
        Assert.Equal(2, rows.Count);                               // the seed's Ops review two and the new one
        Assert.Contains(rows, r => r.Title == "Budget call" && r.LegacyKey == "ev_new1" && r.PeopleRefs.Contains(E("a003")));
        Assert.Equal(new DateOnly(2026, 12, 1), await l.Memory.LastSeenAsync(E("a003"), default));
        var same = await l.Remember(Req("event-0002", "[" + Ev("Budget call") + "]"));
        Assert.Equal("exists", same["results"]![0]!["action"]!.GetValue<string>());
        await l.Remember(Req("event-0003", "[" + Ev("Budget call, renamed") + "]"));                      // revision 5: a new version
        var ask = await l.Remember(Req("event-0004", """[{"op":"undo","change_set":4}]"""));
        Assert.Equal("edits_event", ask["requests"]![0]!["dependents"]!.AsArray().Select(d => d!["reason"]!.GetValue<string>()).First(x => x == "edits_event"));
        var done = await l.Remember(Req("event-0005", """[{"op":"undo","change_set":4}]""", "\"acknowledge_dependents\":[5]"));
        Assert.Contains(done["results"]![0]!["skipped"]!.AsArray(), s => s!["event_version"] is not null);
        Assert.Equal("Budget call, renamed", await l.Scalar<string>("select title from mem.event_current(6) where event = (select entity from mem.entity_key where key = 'ev_new1')"));
        // the participations of revision 4 are retracted whole
        Assert.Equal(2, await l.Scalar<long>("select count(*) from mem.retraction where change_set = 6 and whole"));
    }

    [MemFact]
    public async Task An_import_envelope_writes_source_records_and_observation_dates_and_the_baseline_reads_them_back()
    {
        await using var l = await TestLayer.CreateAsync();
        var req = J("""
        {"idempotency_key":"import-0001","logged_by":"import","tool":"import.org-chart","logged_at":"2026-12-02T09:00",
         "import":{"kind":"org_chart","scope":"chart:t","file_sha256":"__SHA__","observed_on":"2026-10-12","complete":true,"previous_import":null,"meta":{},
                   "records":[{"key":"t|u|ann|0","path":"members/t|u|ann|0","original":{"name":"Ann","job":"Analyst"}}]},
         "operations":[
           {"op":"assert","subject":{"key":{"ns":"chart_row","key":"t|u|ann|0"},"create":{"kind":"person","provisional":true}},"predicate":"name","value":{"text":"Ann"},"basis":"declared","valid":{"to":{"precision":"last_seen","date":"2026-10-12"}},"evidence":[{"kind":"source_record","record_key":"t|u|ann|0"}]},
           {"op":"assert","subject":{"key":{"ns":"chart_row","key":"t|u|ann|0"}},"predicate":"job_title","value":{"text":"Analyst"},"basis":"declared","valid":{"to":{"precision":"last_seen","date":"2026-10-12"}},"evidence":[{"kind":"source_record","record_key":"t|u|ann|0"}],"qualifiers":{"scope":"chart:t/unit:u"}}]}
        """.Replace("__SHA__", new string('a', 64)));
        var done = await l.Memory.RememberAsync(req, new WriteContext("import", "import.org-chart"), default);
        Assert.StartsWith("i_", done["import"]!.GetValue<string>());
        Assert.Equal("import", await l.Scalar<string>("select kind from mem.change_set where revision = 1"));
        Assert.Equal("accepted", await l.Scalar<string>("select state from mem.review r join mem.statement s on s.id = r.statement where s.predicate = 'job_title'"));
        var ann = await l.Scalar<string>("select 'e_' || replace(entity::text, '-', '') from mem.entity_key where key = 't|u|ann|0'");
        var recall = await l.Memory.RecallAsync(J($$"""{"entities":["{{ann}}"],"as_of":"2026-10-12"}"""), default);
        Assert.Equal("observed", recall["entities"]![0]!["statements"]!["job_title"]![0]!["time"]!["reason"]!.GetValue<string>());
        var baseline = await l.Memory.BaselineAsync("chart:t", new DateOnly(2026, 11, 20), default);
        Assert.Single(baseline.ImportIds);
        Assert.True(baseline.PreviousComplete);
        var rec = Assert.Single(baseline.Records);
        Assert.Equal(ann, rec.EntityId);
        Assert.Equal(new[] { "t|u|ann|0" }, rec.RecordKeys);
        Assert.Equal("Analyst", rec.LastOriginal["job"]!.GetValue<string>());
        Assert.Contains(rec.Claims, c => c.Predicate == "job_title" && c.ValueKey == "text:Analyst" && c.LastObservedOn == new DateOnly(2026, 10, 12));
        // an undo of an import is refused, and source_record evidence is refused without an envelope
        var undo = await Fails(l.Remember(Req("import-0002", """[{"op":"undo","change_set":1}]""")));
        Assert.Equal("undo_import_unsupported", undo.Code);
        var noEnv = await Fails(l.Remember(Req("import-0003", $"""[{Note(ann, "x")}]""", null, """{"kind":"source_record","record_key":"t|u|ann|0"}""")));
        Assert.Equal("invalid_field", noEnv.Code);
    }

    [MemTheory]
    [InlineData("""[{"op":"assert","subject":"__A__","predicate":"note","value":{"text":"x"},"basis":"declared","surprise":1}]""", "invalid_field")]
    [InlineData("""[{"op":"explode"}]""", "invalid_field")]
    [InlineData("""[{"op":"assert","subject":"__A__","predicate":"note","basis":"declared"}]""", "missing_field")]
    [InlineData("""[{"op":"assert","subject":"__A__","predicate":"note","value":{"text":"x"}}]""", "missing_field")]
    [InlineData("""[{"op":"assert","subject":"$later","predicate":"note","value":{"text":"x"},"basis":"declared"}]""", "unknown_reference")]
    [InlineData("""[{"op":"assert","subject":"e_ffffffffffffffffffffffffffffffff","predicate":"note","value":{"text":"x"},"basis":"declared"}]""", "unknown_entity")]
    [InlineData("""[{"op":"assert","subject":"__A__","predicate":"member_of","value":{"text":"x"},"basis":"declared"}]""", "predicate_rule")]
    [InlineData("""[{"op":"assert","subject":"__A__","predicate":"reports_to","value":{"entity":"__A__"},"basis":"declared"}]""", "predicate_rule")]
    [InlineData("""[{"op":"assert","subject":"__A__","predicate":"same_as","value":{"entity":"__U__"},"basis":"declared"}]""", "kind_mismatch")]
    [InlineData("""[{"op":"assert","subject":"__U__","predicate":"part_of","value":{"entity":"__U2__"},"basis":"declared"},{"op":"assert","subject":"__U2__","predicate":"part_of","value":{"entity":"__U__"},"basis":"declared"}]""", "cycle")]
    [InlineData("""[{"op":"assert","subject":"__A__","predicate":"note","value":{"text":"x"},"basis":"declared","valid":{"to":{"precision":"last_seen"}}}]""", "date_required")]
    [InlineData("""[{"op":"assert","subject":"__A__","predicate":"note","value":{"text":"x"},"basis":"declared","valid":{"from":{"precision":"day","date":"2026-13-01"}}}]""", "invalid_field")]
    [InlineData("""[{"op":"retract","target":"s_ffffffffffffffffffffffffffffffff"}]""", "unknown_statement")]
    [InlineData("""[{"op":"retract","target":"__LINK__","range":{"from":"2026-01-01","to":null}}]""", "same_as_range")]
    [InlineData("""[{"op":"assert","subject":"__A__","predicate":"note","value":{"text":"x"},"basis":"declared","evidence":[]}]""", "evidence_required")]
    [InlineData("""[{"op":"assert","subject":"__A__","predicate":"note","value":{"text":"x"},"basis":"declared","evidence":[{"kind":"document_span","document":{"archive_path":"a","sha256":"__SHA__"}}]}]""", "evidence_required")]
    [InlineData("""[{"op":"assert","subject":"__A__","predicate":"note","value":{"text":"x"},"basis":"declared","evidence":[{"kind":"reference","ref":"rec://x"}]}]""", "evidence_required")]
    public async Task Validation_failures_are_400_with_a_machine_code_and_nothing_is_written(string ops, string code)
    {
        await using var l = await Seeded();
        var unit = E("c001"); var unit2 = E("c002");
        var link = (await GetLinks(l))[0];
        ops = ops.Replace("__A__", E("a002")).Replace("__U__", unit).Replace("__U2__", unit2).Replace("__LINK__", link).Replace("__SHA__", new string('b', 64));
        var ex = await Fails(l.Remember(Req("valid-" + Guid.NewGuid().ToString("N")[..10], ops)));
        Assert.Equal(400, ex.Status);
        Assert.Equal(code, ex.Code);
        Assert.NotNull(ex.Details);
        Assert.Equal(3, await l.Memory.HeadAsync(default));
    }

    [MemFact]
    public async Task Envelope_errors_and_the_second_self_gate()
    {
        await using var l = await Seeded();
        Assert.Equal("invalid_field", (await Fails(l.Remember(J("""{"idempotency_key":"short","operations":[]}""")))).Code);
        Assert.Equal("invalid_field", (await Fails(l.Remember(J("""{"idempotency_key":"envelope-0001","operations":[{"op":"retract","target":"s_x"}],"nope":1}""")))).Code);
        Assert.Equal("too_large", (await Fails(l.Remember(Req("envelope-0002", "[" + string.Join(",", Enumerable.Repeat(Note(E("a001"), "x"), 101)) + "]")))).Code);
        var self = $$"""[{"op":"assert","subject":"{{E("a002")}}","predicate":"self","value":{"none":true},"basis":"declared"}]""";
        var gate = await l.Remember(Req("self-0001", self, null, """{"kind":"agent_inference","premises":["__P__"],"rationale":"x"}""".Replace("__P__", S("1001"))));
        Assert.Equal("second_self", gate["requests"]![0]!["code"]!.GetValue<string>());
        var withWords = await l.Remember(Req("self-0002", self));       // the operator's words, but the old self is not retracted in the batch
        Assert.Equal("confirmation_required", withWords["status"]!.GetValue<string>());
        var oldSelf = await l.Scalar<string>("select 's_' || replace(id::text, '-', '') from mem.statement where predicate = 'self'");
        var swap = await l.Remember(Req("self-0003", $$"""[{"op":"retract","target":"{{oldSelf}}"},{{self.TrimStart('[')}}"""));
        Assert.Equal("committed", swap["status"]!.GetValue<string>());
    }

    [MemFact]
    public async Task The_ledger_refuses_updates_and_deletes_and_merge_split_round_trips()
    {
        await using var l = await Seeded();
        var ex = await Assert.ThrowsAsync<PostgresException>(() => l.Exec("update mem.statement set certainty = 'doubtful'"));
        Assert.Equal("55000", ex.SqlState);
        await Assert.ThrowsAsync<PostgresException>(() => l.Exec("delete from mem.review"));
        await l.Remember(Req("split-0001", $$"""[{"op":"merge","a":"{{E("a002")}}","b":"{{E("b002")}}"}]"""));
        var split = await l.Remember(Req("split-0002", $$"""[{"op":"split","a":"{{E("a002")}}","b":"{{E("b002")}}"}]"""));
        Assert.False(split["results"]![0]!["still_connected"]!.GetValue<bool>());
        Assert.Equal("candidate_group", (await l.Memory.ResolveAsync(J("""{"texts":["iris valdez"],"meeting_date":"2026-12-01"}"""), default))["results"]![0]!["candidates"]![0]!["identity"]!["status"]!.GetValue<string>());
    }

    [MemFact]
    public async Task The_migrator_is_idempotent_leaves_other_schemas_alone_and_names_a_missing_extension()
    {
        await using var l = await TestLayer.CreateAsync(migrate: false);
        await l.Exec("create table public.bystander (id int primary key); insert into public.bystander values (1); create schema other; create table other.t (x int);");
        var m = new MemoryMigrator(l.Db);
        Assert.True(await m.MigrateAsync(default));
        Assert.False(await m.MigrateAsync(default));
        Assert.Equal(1, await l.Scalar<long>("select count(*) from public.bystander"));
        Assert.Equal(0, await l.Scalar<long>("select count(*) from other.t"));
        Assert.Equal(1, await l.Scalar<long>("select count(*) from mem.schema_migration"));
        Assert.Equal(0, await l.Scalar<long>("select revision from mem.ledger_head"));
        await using var none = await TestLayer.CreateAsync(migrate: false);
        await none.Exec("drop extension pg_trgm");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new MemoryMigrator(none.Db).MigrateAsync(default));
        Assert.Contains("pg_trgm", ex.Message);
        Assert.Equal(0, await none.Scalar<long>("select count(*) from pg_extension where extname = 'pg_trgm'"));   // it did not create it
    }
}

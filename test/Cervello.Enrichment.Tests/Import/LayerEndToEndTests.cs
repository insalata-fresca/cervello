using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryImport;
using Cervello.Enrichment.Tests.Memory;
using Cervello.Enrichment.Tests.V2;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Xunit;
using Xunit.Abstractions;

namespace Cervello.Enrichment.Tests.Import;

/// <summary>
/// Package B against the REAL <see cref="MemoryService"/> on a real PostgreSQL 17 (<c>CERVELLO_MEM_TEST_CONNECTION</c>; skipped with a message
/// without it): the whole chain on invented data. Each test owns a throw-away database.
/// </summary>
public sealed class LayerEndToEndTests(ITestOutputHelper output)
{
    private static JsonElement El(JsonNode n) => ImportRig.El(n);

    private sealed class World : IAsyncDisposable
    {
        public TestLayer Layer = null!;
        public InMemoryRepoFiles Repo = new();
        public IMemory Mem => Layer.Memory;
        public IV2Clock Clock => Layer.Clock;
        public OrgChartImport Org => new(Mem, Repo, Clock);
        public DossierImport Dossiers => new(Mem, Repo, Clock);
        public GitEventsImport GitEvents => new(Mem, Repo, Clock);
        public V2Env Env => new(Repo, Clock, null, Mem);

        public static async Task<World> CreateAsync()
        {
            var w = new World { Layer = await TestLayer.CreateAsync() };
            foreach (var tree in new[] { "repo-1" })
            {
                var root = Path.Combine(ImportRig.Dir, tree);
                foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                    w.Repo.Seed(Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllBytes(f));
            }
            return w;
        }

        public void SeedSnapshot2() => Repo.Seed("org/org_chart.json", File.ReadAllBytes(Path.Combine(ImportRig.Dir, "repo-2", "org", "org_chart.json")));

        public async Task<(JsonObject first, JsonObject second)> ImportBothSnapshots()
        {
            var first = await Org.RunAsync(El(ImportRig.Json("import-org-1.request.json")), default);
            SeedSnapshot2();
            var second = await Org.RunAsync(El(ImportRig.Json("import-org-2.request.json")), default);
            return (first, second);
        }

        public Task<JsonObject> Resolve(JsonObject req) => Mem.ResolveAsync(req, default);
        public Task<JsonObject> Recall(string entity, string? asOf = null, int depth = 0)
        {
            var r = new JsonObject { ["entities"] = new JsonArray(entity), ["depth"] = depth };
            if (asOf is not null) r["as_of"] = asOf;
            return Mem.RecallAsync(r, default);
        }

        public ValueTask DisposeAsync() => Layer.DisposeAsync();
    }

    private static string Class(JsonObject recall, string predicate) =>
        recall["entities"]![0]!["statements"]![predicate]!.AsArray().First(s => s!["retracted"] is null)!["time"]!["class"]!.GetValue<string>();

    // ── (a) org chart: snapshot 1 then 2 into the real layer ────────────────────────────────────

    [MemFact]
    public async Task A_org_chart_snapshots_resolve_recall_and_time_verdicts()
    {
        await using var w = await World.CreateAsync();
        var (first, second) = await w.ImportBothSnapshots();
        Assert.Equal("committed", first["status"]!.GetValue<string>());
        Assert.Equal(57, first["imports"]![0]!["resolved_diff"]!["statements_added"]!.GetValue<int>());
        Assert.Equal(58, first["imports"]![1]!["resolved_diff"]!["statements_added"]!.GetValue<int>());
        Assert.Equal("committed", second["status"]!.GetValue<string>());
        Assert.Equal(43, second["imports"]![0]!["resolved_diff"]!["evidence_added"]!.GetValue<int>());
        Assert.Equal(7, second["imports"]![0]!["resolved_diff"]!["retractions_added"]!.GetValue<int>());
        Assert.StartsWith("i_", first["imports"]![0]!["import"]!.GetValue<string>());

        // a first name shared by two people: two separate provisional entities
        var tomas = await w.Resolve(new JsonObject { ["texts"] = new JsonArray("Tomas"), ["limit"] = 10 });
        var tomasMembers = tomas["results"]![0]!["candidates"]!.AsArray().SelectMany(c => c!["members"]!.AsArray()).Select(m => m!["entity"]!.GetValue<string>()).Distinct().ToList();
        Assert.True(tomasMembers.Count >= 2);
        Assert.Equal(tomasMembers.Count, tomas["results"]![0]!["candidates"]!.AsArray().Count);            // two different names: never one candidate

        // equal names: two entities, ONE group, a PROPOSED link, nothing merged
        var iris = await w.Resolve(new JsonObject { ["texts"] = new JsonArray("Iris Valdez") });
        var group = iris["results"]![0]!["candidates"]![0]!;
        Assert.Equal("candidate_group", group["identity"]!["status"]!.GetValue<string>());
        Assert.Equal(1, group["identity"]!["links"]!.AsArray().Count);
        var members = group["members"]!.AsArray();
        Assert.Equal(2, members.Count);
        Assert.Equal(["chart:alpha", "chart:beta"], members.Select(m => m!["scope"]!.GetValue<string>()).OrderBy(x => x).ToArray());
        Assert.NotEqual("high", group["label"]!.GetValue<string>());

        // recall of the alpha occurrence: membership, job and the snapshot verdicts
        var alpha = members.First(m => m!["scope"]!.GetValue<string>() == "chart:alpha")!["entity"]!.GetValue<string>();
        var atSnapshot = await w.Recall(alpha, "2026-10-12");
        Assert.Equal("supported", Class(atSnapshot, "member_of"));
        Assert.Equal("supported", Class(atSnapshot, "job_title"));
        var jobTitle = atSnapshot["entities"]![0]!["statements"]!["job_title"]![0]!;
        Assert.Equal("Analytics Lead", jobTitle["value"]!["text"]!.GetValue<string>());
        Assert.Equal("observed", jobTitle["time"]!["reason"]!.GetValue<string>());
        Assert.Equal("supported", Class(await w.Recall(alpha, "2026-11-20"), "member_of"));              // seen again by snapshot 2
        Assert.Equal("possible", Class(await w.Recall(alpha, "2026-11-25"), "member_of"));               // carried after the last observation
        Assert.Equal("unknown", Class(await w.Recall(alpha, "2026-09-01"), "member_of"));                // a snapshot says nothing about earlier dates
        // the candidate link is visible and proposed
        var links = atSnapshot["entities"]![0]!["identity"]!["candidate_links"]!.AsArray();
        Assert.Equal("proposed", links[0]!["review"]!.GetValue<string>());

        // Noor's job: Analyst supported at snapshot 1, Senior Analyst supported at snapshot 2
        var noor = (await w.Resolve(new JsonObject { ["texts"] = new JsonArray("Noor Fenwick") }))["results"]![0]!["candidates"]![0]!["entity"]!.GetValue<string>();
        Assert.Equal("Analyst", JobAt(await w.Recall(noor, "2026-10-12")));
        Assert.Equal("Senior Analyst", JobAt(await w.Recall(noor, "2026-11-20")));
        Assert.Equal(first["operator"]!.GetValue<string>(), (await w.Resolve(new JsonObject { ["texts"] = new JsonArray("Tomas Berg") }))["results"]![0]!["candidates"]![0]!["entity"]!.GetValue<string>());
    }

    private static string JobAt(JsonObject recall) =>
        recall["entities"]![0]!["resolved"]!["job_title"]![0]!["value"]!["text"]!.GetValue<string>();

    // ── (b) dossiers ────────────────────────────────────────────────────────────────────────────

    [MemFact]
    public async Task B_dossiers_keep_their_sections_as_free_text_with_evidence_and_reimport_supersedes_a_changed_field()
    {
        await using var w = await World.CreateAsync();
        await w.ImportBothSnapshots();
        var res = await w.Dossiers.RunAsync(El(ImportRig.Json("import-dossiers.request.json")), default);
        Assert.Equal("committed", res["status"]!.GetValue<string>());
        Assert.Equal(17, res["statements"]!.GetValue<int>());
        Assert.Equal(2, res["candidate_links"]!.GetValue<int>());

        var recall = await w.Recall("iris-valdez");                                                       // the legacy slug resolves
        var notes = recall["entities"]![0]!["statements"]!["note"]!.AsArray();
        Assert.Equal(3, notes.Count);
        var chi = notes.Single(n => n!["qualifiers"]!["section"]!.GetValue<string>() == "chi_e")!;
        Assert.Equal("Invented sentence one about the person.", chi["value"]!["text"]!.GetValue<string>());
        Assert.Equal("source_record", chi["evidence"]![0]!["kind"]!.GetValue<string>());
        Assert.False(chi["authoritative"]!.GetValue<bool>());                                              // free text is context, never authoritative
        Assert.Equal("Prefers invented written briefs.", notes.Single(n => n!["qualifiers"]!["section"]!.GetValue<string>() == "da_ricordare")!["value"]!["text"]!.GetValue<string>());
        Assert.Equal(2, recall["entities"]![0]!["identity"]!["candidate_links"]!.AsArray().Count);

        // the same dossiers again under another key: evidence only; a changed single-valued field: the old value is retracted
        var again = ImportRig.Json("import-dossiers.request.json");
        again["import_key"] = "dossiers-2026-12-03";
        var evidenceOnly = await w.Dossiers.RunAsync(El(again), default);
        Assert.Equal(0, evidenceOnly["statements"]!.GetValue<int>());
        Assert.Equal(17, evidenceOnly["evidence_added"]!.GetValue<int>());
        var changed = Encoding.UTF8.GetString(w.Repo.ReadAsync("map/people/iris-valdez.md", default).Result!.Bytes).Replace("tier: 2", "tier: 1");
        w.Repo.Seed("map/people/iris-valdez.md", changed);
        again["import_key"] = "dossiers-2026-12-04";
        var superseded = await w.Dossiers.RunAsync(El(again), default);
        Assert.Equal(1, superseded["statements"]!.GetValue<int>());
        Assert.Equal(1, superseded["retractions"]!.GetValue<int>());
        var tier = (await w.Recall("iris-valdez"))["entities"]![0]!["statements"]!["dossier.tier"]!.AsArray();
        Assert.Equal(1, Assert.Single(tier)!["value"]!["literal"]!.GetValue<long>());          // the superseded 2 is wholly retracted: recall omits it, explain keeps it
    }

    // ── (c) the V2 services with CERVELLO_LAYER_WRITES on ───────────────────────────────────────

    private static JsonObject CommitFor(string status, params string[] people)
    {
        var req = V2Fixtures.Json(status == "attributed" ? "commit.request.json" : "commit.none.request.json").AsObject();
        var md = req["attributed_md"]!.GetValue<string>().Replace("[marta-rinaldi, paolo-bianchi]", "[" + string.Join(", ", people) + "]", StringComparison.Ordinal);
        req["attributed_md"] = md;
        req["participants"] = new JsonArray(people.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray());
        if (status == "attributed")
            req["events"] = new JsonArray(new JsonObject
            {
                ["kind"] = "decision", ["title"] = "Supplier contract signing moved", ["text"] = "The signing moves to next Monday.", ["at"] = "2026-12-01T09:31",
                ["people"] = new JsonArray(people.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
            });
        return req;
    }

    [MemFact]
    public async Task B_a_timeline_log_with_only_a_rec_source_keeps_the_people_the_operator_passed()
    {
        await using var w = await World.CreateAsync();
        await w.ImportBothSnapshots();
        await w.Dossiers.RunAsync(El(ImportRig.Json("import-dossiers.request.json")), default);
        var timeline = new TimelineService(w.Env);
        JsonObject Log(string logged) => new()
        {
            ["kind"] = "note", ["title"] = "A call with two people", ["text"] = "Body.", ["people"] = new JsonArray("iris-valdez", "fred-okoye"),
            ["at"] = "2026-12-02T08:30", ["source"] = "rec://abc123", ["logged_by"] = logged, ["confirm"] = true,
        };
        var logged = await timeline.LogAsync(El(Log("claude")), default);
        Assert.Equal("created", logged["status"]!.GetValue<string>());
        foreach (var person in new[] { "iris-valdez", "fred-okoye" })
        {
            var q = await timeline.EventsAsync(person, "2026-12-01", "2026-12-03", null, null, null, "asc", default);
            var ev = Assert.Single(q["events"]!.AsArray())!;
            Assert.Equal("rec://abc123", ev["source"]!.GetValue<string>());
            Assert.Equal(["fred-okoye", "iris-valdez"], ev["people"]!.AsArray().Select(x => x!.GetValue<string>()).Order().ToArray());
        }
        Assert.Equal(2, await w.Layer.Scalar<long>("select count(*) from mem.statement s join mem.review r on r.statement = s.id where s.predicate = 'participated_in' and r.state = 'accepted'"));
        var again = await timeline.LogAsync(El(Log("claude")), default);          // a retry replays: the evidence carries no wall clock
        Assert.Equal(logged["event"]?["id"]?.ToString(), again["event"]?["id"]?.ToString());
    }

    [MemFact]
    public async Task C_the_V2_services_write_and_read_the_layer()
    {
        await using var w = await World.CreateAsync();
        await w.ImportBothSnapshots();
        await w.Dossiers.RunAsync(El(ImportRig.Json("import-dossiers.request.json")), default);
        var env = w.Env;
        var transcripts = new TranscriptService(env); var timeline = new TimelineService(env); var notes = new NoteService(env);

        var committed = await transcripts.CommitAsync(El(CommitFor("attributed", "iris-valdez", "fred-okoye")), default);
        Assert.Equal("committed", committed["status"]!.GetValue<string>());
        Assert.Equal("ev_2026-12-01_0931_marta-paolo", committed["events"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("2026-12-01", committed["people"]![0]!["last_seen"]!.GetValue<string>());
        Assert.Equal("fred-okoye", committed["people"]![0]!["slug"]!.GetValue<string>());

        // the timeline answers from the layer with its source
        var q = await timeline.EventsAsync("iris-valdez", "2026-12-01", "2026-12-02", null, null, null, "asc", default);
        Assert.Equal(2, q["count"]!.GetValue<int>());
        var ev = q["events"]!.AsArray().First(e => e!["kind"]!.GetValue<string>() == "transcript")!;
        Assert.Equal("ev_2026-12-01_0931_marta-paolo", ev["id"]!.GetValue<string>());
        Assert.StartsWith("opencloud://cervello/transcripts/2026/", ev["source"]!.GetValue<string>());
        Assert.Contains("iris-valdez", ev["people"]!.AsArray().Select(p => p!.GetValue<string>()));

        // resolve for a participant now lists the co-participation reason
        var iris = (await w.Mem.RefToEntityAsync("iris-valdez", default))!;
        var resolved = await w.Resolve(new JsonObject
        {
            ["texts"] = new JsonArray("Fred"), ["context_entities"] = new JsonArray(iris), ["meeting_date"] = "2026-12-02",
        });
        var reasons = resolved["results"]![0]!["candidates"]![0]!["reasons"]!.AsArray().Select(r => r!["signal"]!.GetValue<string>()).ToList();
        Assert.Contains("co_participation", reasons);

        // a needs_review commit afterwards changes nothing
        var head = await w.Mem.HeadAsync(default);
        var kept = await transcripts.CommitAsync(El(CommitFor("needs_review", "iris-valdez", "fred-okoye")), default);
        Assert.Equal("attributed", kept["kept"]!.GetValue<string>());
        Assert.Equal(head, await w.Mem.HeadAsync(default));

        // a retry of the first commit: unchanged
        Assert.Equal("unchanged", (await transcripts.CommitAsync(El(CommitFor("attributed", "iris-valdez", "fred-okoye")), default))["status"]!.GetValue<string>());

        // a note and a timeline log produce their events
        var render = await notes.RenderAsync(El(new JsonObject
        {
            ["title"] = "Weekly plan", ["text"] = "Context.\n\n- one", ["kind"] = "session", ["people"] = new JsonArray("iris-valdez"), ["at"] = "2026-12-02T08:00", ["logged_by"] = "claude",
        }), default);
        var noteDone = await notes.CommitAsync(El(new JsonObject
        {
            ["note_id"] = render["note_id"]!.GetValue<string>(), ["content"] = render["content"]!.GetValue<string>(), ["title"] = "Weekly plan", ["kind"] = "session",
            ["people"] = new JsonArray("iris-valdez"), ["at"] = "2026-12-02T08:00", ["logged_by"] = "claude", ["tool"] = "cervello_note_save",
        }), default);
        Assert.Equal("created", noteDone["event"]!["action"]!.GetValue<string>());
        var logged = await timeline.LogAsync(El(new JsonObject
        {
            ["kind"] = "note", ["title"] = "A logged note", ["text"] = "Body.", ["people"] = new JsonArray("iris-valdez"), ["at"] = "2026-12-02T08:30",
            ["source"] = "chat://claude/2026-12-02 rec://abc123", ["logged_by"] = "claude", ["confirm"] = true,
        }), default);
        Assert.Equal("created", logged["status"]!.GetValue<string>());
        var after = await timeline.EventsAsync("iris-valdez", "2026-12-01", "2026-12-03", null, null, null, "asc", default);
        Assert.Equal(4, after["count"]!.GetValue<int>());
        var logEvent = after["events"]!.AsArray().First(e => e!["title"]!.GetValue<string>() == "A logged note")!;
        Assert.Equal("chat://claude/2026-12-02 rec://abc123", logEvent["source"]!.GetValue<string>());     // the real source comes back
        Assert.Contains(after["events"]!.AsArray(), e => e!["id"]!.GetValue<string>() == "ev_" + render["note_id"]!.GetValue<string>());

        // a re-attribution that drops a participant retracts that participation
        var fredBefore = await timeline.EventsAsync("fred-okoye", "2026-12-01", "2026-12-02", "transcript", null, null, null, default);
        Assert.Equal(1, fredBefore["count"]!.GetValue<int>());
        var reattributed = CommitFor("attributed", "iris-valdez");
        reattributed["summary"] = "Only Iris is confirmed after listening again.";
        reattributed["attributed_md"] = reattributed["attributed_md"]!.GetValue<string>() + "\nRe-attributed.\n";
        var re = await transcripts.CommitAsync(El(reattributed), default);
        Assert.Equal("committed", re["status"]!.GetValue<string>());
        var fredAfter = await timeline.EventsAsync("fred-okoye", "2026-12-01", "2026-12-02", "transcript", null, null, null, default);
        Assert.Equal(0, fredAfter["count"]!.GetValue<int>());
        Assert.Equal(1, (await timeline.EventsAsync("iris-valdez", "2026-12-01", "2026-12-02", "transcript", null, null, null, default))["count"]!.GetValue<int>());
        // git: the index copy only
        Assert.DoesNotContain(w.Repo.Paths(), p => p.StartsWith("map/timeline/", StringComparison.Ordinal));
    }

    // ── (d) the events already in git ───────────────────────────────────────────────────────────

    [MemFact]
    public async Task D_git_events_import_into_the_real_layer()
    {
        await using var w = await World.CreateAsync();
        await w.ImportBothSnapshots();
        await w.Dossiers.RunAsync(El(ImportRig.Json("import-dossiers.request.json")), default);
        w.Repo.Seed("map/timeline/2026-10.md", TimelineFile.NewFile("2026-10", "2026-12-01", new[]
        {
            TimelineFile.RenderBlock(new TimelineEvent("ev_20261005T0900_aaaaaaaa", "2026-10-05T09:00", "decision", "First", ["iris-valdez"], "chat://claude/2026-10-05 rec://r1", "claude:cervello_timeline_log @ 2026-10-05T09:01", "Body one.")),
            TimelineFile.RenderBlock(new TimelineEvent("ev_20261011T1000_bbbbbbbb", "2026-10-11T10:00", "note", "Second", ["fred-okoye", "someone-unknown"], "gmail://thread1", "claude:cervello_timeline_log @ 2026-10-11T10:01", "Body two.")),
        }));
        var run = await w.GitEvents.RunAsync(new DateOnly(2026, 12, 2), w.Clock.NowLocal, default);
        Assert.Equal("committed", run["status"]!.GetValue<string>());
        Assert.Equal(2, run["counts"]!["events"]!.GetValue<int>());
        Assert.Equal(2, run["counts"]!["participants"]!.GetValue<int>());
        Assert.Equal(1, run["counts"]!["mentions"]!.GetValue<int>());
        var events = await new TimelineService(w.Env).EventsAsync("iris-valdez", "2026-10-01", "2026-10-31", null, null, null, null, default);
        Assert.Equal("ev_20261005T0900_aaaaaaaa", events["events"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("chat://claude/2026-10-05 rec://r1", events["events"]![0]!["source"]!.GetValue<string>());
        var head = await w.Mem.HeadAsync(default);
        Assert.Equal("unchanged", (await w.GitEvents.RunAsync(new DateOnly(2026, 12, 2), w.Clock.NowLocal, default))["status"]!.GetValue<string>());
        Assert.Equal(head, await w.Mem.HeadAsync(default));
    }

    // ── (e) a large synthetic chart ─────────────────────────────────────────────────────────────

    /// <summary>480 units under the root, 2,300 member rows in total, one head per unit; the names are invented and all distinct.</summary>
    internal static string LargeChart(int units, int rows)
    {
        string[] first = ["Ada", "Bo", "Cy", "Dee", "Eli", "Fay", "Gus", "Hal", "Ivy", "Jun", "Kit", "Lou", "Mia", "Ned", "Oda", "Pia", "Quin", "Rex", "Sol", "Tia"];
        var unitArr = new JsonArray();
        var n = 0;
        for (var u = 0; u < units; u++)
        {
            var members = new JsonArray();
            var count = rows / units + (u < rows % units ? 1 : 0);
            for (var m = 0; m < count; m++, n++)
                members.Add(new JsonObject
                {
                    ["name"] = $"{first[n % first.Length]} Testperson{n:D5}", ["job"] = m == 0 ? "Lead" : "Specialist", ["site"] = "VIE", ["contract"] = "permanent",
                    ["external"] = false, ["head"] = m == 0,
                });
            unitArr.Add(new JsonObject { ["id"] = $"u{u:D3}", ["title"] = $"Unit {u:D3}", ["members"] = members, ["units"] = new JsonArray() });
        }
        return new JsonObject
        {
            ["charts"] = new JsonArray(new JsonObject
            {
                ["id"] = "big", ["label"] = "Big", ["source"] = new JsonObject { ["last_modified"] = "2026-11-01T07:00:00Z" },
                ["root"] = new JsonObject { ["id"] = "big", ["title"] = "Big", ["members"] = new JsonArray(), ["units"] = unitArr },
            }),
        }.ToJsonString();
    }

    [MemFact]
    public async Task E_a_large_chart_imports_as_one_change_set_and_a_repeat_is_unchanged_by_replay()
    {
        await using var w = await World.CreateAsync();
        w.Repo.Seed("org/big.json", LargeChart(480, 2300));
        var req = new JsonObject { ["import_key"] = "big-2026-11-01", ["repo_path"] = "org/big.json", ["complete_scopes"] = new JsonArray("big") };
        var sw = Stopwatch.StartNew();
        var res = await w.Org.RunAsync(El(req), default);
        sw.Stop();
        output.WriteLine($"large import: 480 units, 2300 rows, {sw.Elapsed.TotalSeconds:F1} s, head {await w.Mem.HeadAsync(default)}");
        Assert.Equal("committed", res["status"]!.GetValue<string>());
        Assert.Equal(2300, res["entities"]!["person"]!.GetValue<int>());
        Assert.Equal(481, res["entities"]!["org_unit"]!.GetValue<int>());
        Assert.Equal(2300, res["imports"]![0]!["source_diff"]!["added"]!.GetValue<int>());
        Assert.Equal(1, await w.Mem.HeadAsync(default));                                                   // ONE change-set
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(120), $"took {sw.Elapsed.TotalSeconds:F0} s");

        // reads on a chart of production size must stay interactive (the resolved view was quadratic: minutes on 18,000 statements)
        var swRead = Stopwatch.StartNew();
        var one = await w.Mem.ResolveAsync(new JsonObject { ["texts"] = new JsonArray("Ada Testperson00000", "Bo"), ["kind"] = "person", ["meeting_date"] = "2026-12-02" }, default);
        output.WriteLine($"resolve on the large chart: {swRead.Elapsed.TotalSeconds:F1} s");
        Assert.Equal(2, one["results"]!.AsArray().Count);
        // a whole name as written is the first candidate and can be used without asking, whatever the first-name homonyms are
        Assert.Equal("Ada Testperson00000", one["results"]![0]!["candidates"]![0]!["display_name"]!.GetValue<string>());
        Assert.Equal("use", one["results"]![0]!["suggested_action"]!.GetValue<string>());
        Assert.Equal("ask_operator", one["results"]![1]!["suggested_action"]!.GetValue<string>());
        Assert.True(swRead.Elapsed < TimeSpan.FromSeconds(10), $"resolve took {swRead.Elapsed.TotalSeconds:F0} s");
        var swWarm = Stopwatch.StartNew();
        var two = await w.Mem.ResolveAsync(new JsonObject { ["texts"] = new JsonArray("Cy Testperson00002"), ["kind"] = "person", ["meeting_date"] = "2026-12-02" }, default);
        output.WriteLine($"second resolve at the same revision: {swWarm.Elapsed.TotalMilliseconds:F0} ms");
        Assert.Single(two["results"]!.AsArray());
        Assert.True(swWarm.Elapsed < TimeSpan.FromSeconds(3), $"second resolve took {swWarm.Elapsed.TotalSeconds:F1} s");

        var sw2 = Stopwatch.StartNew();
        var again = await w.Org.RunAsync(El(req), default);
        output.WriteLine($"identical repeat: {sw2.Elapsed.TotalMilliseconds:F0} ms");
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(1, await w.Mem.HeadAsync(default));
    }

    // ── (f) history export, then import into a fresh schema ─────────────────────────────────────

    [MemFact]
    public async Task F_the_exported_history_gives_the_same_answers_in_a_fresh_schema()
    {
        await using var w = await World.CreateAsync();
        await w.ImportBothSnapshots();
        await w.Dossiers.RunAsync(El(ImportRig.Json("import-dossiers.request.json")), default);
        var transcripts = new TranscriptService(w.Env);
        await transcripts.CommitAsync(El(CommitFor("attributed", "iris-valdez", "fred-okoye")), default);
        await new TimelineService(w.Env).LogAsync(El(new JsonObject
        {
            ["kind"] = "note", ["title"] = "A logged note", ["text"] = "Body.", ["people"] = new JsonArray("iris-valdez"), ["at"] = "2026-12-02T08:30",
            ["source"] = "chat://claude/2026-12-02", ["logged_by"] = "claude", ["confirm"] = true,
        }), default);

        await using var export = new MemoryStream();
        await w.Layer.History.ExportAsync(null, export, default);
        await using var fresh = await TestLayer.CreateAsync();
        export.Position = 0;
        await fresh.History.ImportAsync(export, default);
        Assert.Equal(await w.Mem.HeadAsync(default), await fresh.Memory.HeadAsync(default));

        var iris = (await w.Mem.RefToEntityAsync("iris-valdez", default))!;
        Assert.Equal(iris, await fresh.Memory.RefToEntityAsync("iris-valdez", default));
        var group = (await w.Resolve(new JsonObject { ["texts"] = new JsonArray("Iris Valdez") }))["results"]![0]!["candidates"]![0]!["members"]!.AsArray();
        var alpha = group.First(m => m!["scope"]!.GetValue<string>() == "chart:alpha")!["entity"]!.GetValue<string>();

        var queries = new List<(string Name, Func<IMemory, Task<JsonObject>> Run)>
        {
            ("resolve-iris", m => m.ResolveAsync(new JsonObject { ["texts"] = new JsonArray("Iris Valdez") }, default)),
            ("resolve-tomas", m => m.ResolveAsync(new JsonObject { ["texts"] = new JsonArray("Tomas") }, default)),
            ("resolve-fred-ctx", m => m.ResolveAsync(new JsonObject { ["texts"] = new JsonArray("Fred"), ["context_entities"] = new JsonArray(iris), ["meeting_date"] = "2026-12-02" }, default)),
            ("recall-a-1012", m => m.RecallAsync(new JsonObject { ["entities"] = new JsonArray(alpha), ["as_of"] = "2026-10-12" }, default)),
            ("recall-a-1125", m => m.RecallAsync(new JsonObject { ["entities"] = new JsonArray(alpha), ["as_of"] = "2026-11-25" }, default)),
            ("recall-a-0901", m => m.RecallAsync(new JsonObject { ["entities"] = new JsonArray(alpha), ["as_of"] = "2026-09-01", ["depth"] = 1 }, default)),
            ("recall-dossier", m => m.RecallAsync(new JsonObject { ["entities"] = new JsonArray("iris-valdez"), ["as_of"] = "2026-12-02", ["depth"] = 1 }, default)),
        };
        foreach (var (name, run) in queries)
            Assert.True(JsonNode.DeepEquals(await run(w.Mem), await run(fresh.Memory)), "answers differ after restore: " + name);

        var from = new DateTime(2026, 1, 1); var to = new DateTime(2026, 12, 31);
        var a = await w.Mem.EventsAsync(iris, from, to, null, null, 50, false, default);
        var b = await fresh.Memory.EventsAsync(iris, from, to, null, null, 50, false, default);
        Assert.Equal(a.Count, b.Count);
        Assert.True(a.Count >= 2);
        Assert.Equal(a.Select(e => (e.LegacyKey, e.Title, e.Source)), b.Select(e => (e.LegacyKey, e.Title, e.Source)));
    }
}

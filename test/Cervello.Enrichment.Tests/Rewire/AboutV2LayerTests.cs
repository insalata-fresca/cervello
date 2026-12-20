using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.Tests.Memory;
using Cervello.Enrichment.Tests.V2;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Xunit;

namespace Cervello.Enrichment.Tests.Rewire;

/// <summary>
/// Contract 15.3 end to end: the <c>/v2/</c> services over the REAL <see cref="MemoryService"/> on PostgreSQL (skipped without
/// <c>CERVELLO_MEM_TEST_CONNECTION</c>). People are the invented fixture people of <c>V2Fixtures/people</c>, registered under their slugs.
/// </summary>
public sealed class AboutV2LayerTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static JsonElement J(JsonNode n) => JsonDocument.Parse(n.ToJsonString()).RootElement.Clone();
    private static readonly JsonObject Said = new() { ["kind"] = "operator_statement", ["wording"] = "invented test wording", ["said_at"] = "2026-12-01" };

    private sealed class Rig : IAsyncDisposable
    {
        public TestLayer L = null!;
        public InMemoryRepoFiles Repo = new();
        public V2Env Env = null!;
        public string Thread = "", Goal = "", Event = "";
        public readonly Dictionary<string, string> Person = new(StringComparer.Ordinal);
        public TimelineService Timeline => new(Env);
        public NoteService Notes => new(Env);
        public TranscriptService Transcripts => new(Env);

        public static async Task<Rig> CreateAsync()
        {
            var r = new Rig { L = await TestLayer.CreateAsync(now: V2Fixtures.Clock) };
            r.Env = new V2Env(r.Repo, r.L.Clock, null, r.L.Memory);
            var ops = new JsonArray();
            var stems = Directory.GetFiles(Path.Combine(V2Fixtures.Dir, "people"), "*.md").Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToList();
            foreach (var stem in stems)
                ops.Add(new JsonObject
                {
                    ["op"] = "assert",
                    ["subject"] = new JsonObject { ["key"] = new JsonObject { ["ns"] = "slug", ["key"] = stem }, ["create"] = new JsonObject { ["kind"] = "person" } },
                    ["predicate"] = "name", ["value"] = new JsonObject { ["text"] = stem.Replace('-', ' ') }, ["basis"] = "declared", ["evidence"] = new JsonArray(Said.DeepClone()),
                });
            foreach (var (kind, name) in new[] { ("thread", "Invented thread"), ("goal", "Invented goal") })
                ops.Add(new JsonObject
                {
                    ["op"] = "assert", ["subject"] = new JsonObject { ["new"] = new JsonObject { ["kind"] = kind, ["name"] = name } },
                    ["predicate"] = "note", ["value"] = new JsonObject { ["text"] = "invented" }, ["basis"] = "declared", ["evidence"] = new JsonArray(Said.DeepClone()),
                });
            ops.Add(new JsonObject
            {
                ["op"] = "event", ["key"] = new JsonObject { ["ns"] = "legacy_event", ["key"] = "ev_other" }, ["kind"] = "event",
                ["occurred"] = new JsonObject { ["at"] = "2026-11-01T10:00", ["precision"] = "minute" }, ["title"] = "Another invented event",
                ["evidence"] = new JsonArray(Said.DeepClone()),
            });
            var ans = await r.L.Remember(new JsonObject { ["idempotency_key"] = "v2-about-world", ["operations"] = ops });
            var results = ans["results"]!.AsArray();
            for (var i = 0; i < stems.Count; i++)
                r.Person[stems[i]!] = (await r.L.Memory.RefToEntityAsync(stems[i]!, default))!;
            r.Thread = results[stems.Count]!["entities"]!.AsArray()[0]!.GetValue<string>();
            r.Goal = results[stems.Count + 1]!["entities"]!.AsArray()[0]!.GetValue<string>();
            r.Event = results[stems.Count + 2]!["event"]!.GetValue<string>();
            return r;
        }

        public ValueTask DisposeAsync() => L.DisposeAsync();
    }

    private static JsonObject Log(Action<JsonObject>? tweak = null)
    {
        var o = new JsonObject
        {
            ["kind"] = "decision", ["title"] = "Move the signing", ["text"] = "Signing moves to next Monday.", ["at"] = "2026-12-01T09:31",
            ["people"] = new JsonArray("marta-rinaldi"), ["source"] = "chat://claude/2026-12-02", ["logged_by"] = "claude", ["confirm"] = true,
        };
        tweak?.Invoke(o);
        return o;
    }

    private static JsonArray A(params string[] refs) => new(refs.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());

    [MemFact]
    public async Task Timeline_log_with_about_then_more_about_then_the_same_answers_created_updated_unchanged_with_one_id()
    {
        await using var rig = await Rig.CreateAsync();
        var first = await rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread))), default);
        Assert.Equal("created", first["status"]!.GetValue<string>());
        var id = first["id"]!.GetValue<string>();
        // about is not part of the event id hash
        Assert.Equal(TimelineFile.HashedEventId("decision", "2026-12-01T09:31", "Move the signing", ["marta-rinaldi"], "chat://claude/2026-12-02"), id);

        var more = await rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread, rig.Goal, "paolo-bianchi"))), default);
        Assert.Equal(("updated", id), (more["status"]!.GetValue<string>(), more["id"]!.GetValue<string>()));
        var same = await rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread, rig.Goal, "paolo-bianchi"))), default);
        Assert.Equal(("unchanged", id), (same["status"]!.GetValue<string>(), same["id"]!.GetValue<string>()));
        var head = await rig.L.Memory.HeadAsync(default);

        // the query: about= on a thread, a goal and a person who did not take part; the output field `about` (slug when registered)
        var byThread = await rig.Timeline.EventsAsync(null, "2026-11-01", "2026-12-31", null, null, null, null, default, about: rig.Thread);
        var ev = Assert.Single(byThread["events"]!.AsArray())!;
        Assert.Equal(id, ev["id"]!.GetValue<string>());
        Assert.Equal(new[] { rig.Goal, rig.Thread, "paolo-bianchi" }.Order(StringComparer.Ordinal), ev["about"]!.AsArray().Select(x => x!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.Equal(["marta-rinaldi"], ev["people"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Single((await rig.Timeline.EventsAsync(null, "2026-11-01", "2026-12-31", null, null, null, null, default, about: rig.Goal))["events"]!.AsArray());
        Assert.Single((await rig.Timeline.EventsAsync(null, "2026-11-01", "2026-12-31", null, null, null, null, default, about: "paolo-bianchi"))["events"]!.AsArray());
        Assert.Single((await rig.Timeline.EventsAsync(null, "2026-11-01", "2026-12-31", null, null, null, null, default, about: "marta-rinaldi"))["events"]!.AsArray());
        // person keeps its meaning: Paolo did not take part
        Assert.Empty((await rig.Timeline.EventsAsync("paolo-bianchi", "2026-11-01", "2026-12-31", null, null, null, null, default))["events"]!.AsArray());
        Assert.Single((await rig.Timeline.EventsAsync("marta-rinaldi", "2026-11-01", "2026-12-31", null, null, null, null, default, about: rig.Thread))["events"]!.AsArray());
        Assert.Empty((await rig.Timeline.EventsAsync("paolo-bianchi", "2026-11-01", "2026-12-31", null, null, null, null, default, about: rig.Thread))["events"]!.AsArray());
        // every event carries the field, possibly empty
        var all = await rig.Timeline.EventsAsync(null, "2026-11-01", "2026-12-31", null, null, null, null, default);
        Assert.Equal(2, all["events"]!.AsArray().Count);
        Assert.Empty(all["events"]!.AsArray().Single(e => e!["id"]!.GetValue<string>() == "ev_other")!["about"]!.AsArray());

        // errors: unknown entity and an event, on the log (preview too) and on the query; nothing is written
        var unknown = await Assert.ThrowsAsync<V2Exception>(() => rig.Timeline.LogAsync(J(Log(o => o["about"] = A("e_" + new string('0', 31) + "7"))), default));
        Assert.Equal((400, "unknown_entity", "about[0]"), (unknown.Status, unknown.Code, unknown.Details![0]!["path"]!.GetValue<string>()));
        var slug = await Assert.ThrowsAsync<V2Exception>(() => rig.Timeline.LogAsync(J(Log(o => { o["about"] = A("nobody-registered"); o["confirm"] = false; })), default));
        Assert.Equal((400, "unknown_entity"), (slug.Status, slug.Code));
        var evt = await Assert.ThrowsAsync<V2Exception>(() => rig.Timeline.LogAsync(J(Log(o => { o["about"] = A(rig.Event); o["confirm"] = false; })), default));
        Assert.Equal((400, "about_event"), (evt.Status, evt.Code));
        var q404 = await Assert.ThrowsAsync<V2Exception>(() => rig.Timeline.EventsAsync(null, null, null, null, null, null, null, default, about: "e_" + new string('0', 31) + "7"));
        Assert.Equal((404, "unknown_entity"), (q404.Status, q404.Code));
        var q400 = await Assert.ThrowsAsync<V2Exception>(() => rig.Timeline.EventsAsync(null, null, null, null, null, null, null, default, about: rig.Event));
        Assert.Equal((400, "about_event"), (q400.Status, q400.Code));
        Assert.Equal(head, await rig.L.Memory.HeadAsync(default));
    }

    [MemFact]
    public async Task Note_commit_and_transcript_commit_carry_about_on_their_events()
    {
        await using var rig = await Rig.CreateAsync();

        // a note about a thread
        JsonObject Body(JsonArray? about)
        {
            var o = new JsonObject
            {
                ["title"] = "Invented plan", ["text"] = "Context\n\n- point one", ["kind"] = "session", ["people"] = A("stig-keller"),
                ["at"] = "2026-12-02T09:30", ["logged_by"] = "claude",
            };
            if (about is not null) o["about"] = about;
            return o;
        }
        var render = await rig.Notes.RenderAsync(J(Body(A(rig.Thread))), default);
        JsonObject Commit(JsonArray about)
        {
            var c = Body(about);
            c.Remove("text");
            c["note_id"] = render["note_id"]!.GetValue<string>(); c["content"] = render["content"]!.GetValue<string>(); c["tool"] = "cervello_note_save";
            return c;
        }
        var note = await rig.Notes.CommitAsync(J(Commit(A(rig.Thread))), default);
        Assert.Equal(("committed", "created"), (note["status"]!.GetValue<string>(), note["event"]!["action"]!.GetValue<string>()));
        var noteMore = await rig.Notes.CommitAsync(J(Commit(A(rig.Thread, rig.Goal))), default);
        Assert.Equal("updated", noteMore["event"]!["action"]!.GetValue<string>());
        var noteSame = await rig.Notes.CommitAsync(J(Commit(A(rig.Thread, rig.Goal))), default);
        Assert.Equal(("unchanged", "unchanged"), (noteSame["status"]!.GetValue<string>(), noteSame["event"]!["action"]!.GetValue<string>()));
        var noteEvent = "ev_" + render["note_id"]!.GetValue<string>();
        var noteRows = await rig.Timeline.EventsAsync(null, "2026-12-01", "2026-12-31", null, null, null, null, default, about: rig.Goal);
        Assert.Equal([noteEvent], noteRows["events"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).ToArray());
        var badNote = await Assert.ThrowsAsync<V2Exception>(() => rig.Notes.CommitAsync(J(Commit(A(rig.Event))), default));
        Assert.Equal((400, "about_event"), (badNote.Status, badNote.Code));

        // a transcript: the transcript event about the thread, its decision about the goal
        var req = V2Fixtures.Json("commit.request.json").AsObject();
        req["about"] = A(rig.Thread);
        req["events"]![0]!.AsObject()["about"] = A(rig.Goal);
        var tr = await rig.Transcripts.CommitAsync(J(req), default);
        Assert.Equal("committed", tr["status"]!.GetValue<string>());
        var ids = tr["events"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).ToList();
        Assert.Equal(["created", "created"], tr["events"]!.AsArray().Select(e => e!["action"]!.GetValue<string>()).ToArray());
        var onThread = (await rig.Timeline.EventsAsync(null, "2026-11-01", "2026-12-31", null, null, null, null, default, about: rig.Thread))["events"]!.AsArray()
            .Select(e => e!["id"]!.GetValue<string>()).ToList();
        Assert.Contains(ids[0], onThread);
        Assert.DoesNotContain(ids[1], onThread);
        var onGoal = (await rig.Timeline.EventsAsync(null, "2026-11-01", "2026-12-31", null, null, null, null, default, about: rig.Goal))["events"]!.AsArray()
            .Select(e => e!["id"]!.GetValue<string>()).ToList();
        Assert.Contains(ids[1], onGoal);
        Assert.Contains(noteEvent, onGoal);
        // the same commit again replays
        var again = await rig.Transcripts.CommitAsync(J(req), default);
        Assert.Equal(["unchanged", "unchanged"], again["events"]!.AsArray().Select(e => e!["action"]!.GetValue<string>()).ToArray());
        // an unknown about on an events[] item: 400 unknown_entity with its path
        req["events"]![0]!.AsObject()["about"] = A("e_" + new string('0', 31) + "9");
        var bad = await Assert.ThrowsAsync<V2Exception>(() => rig.Transcripts.CommitAsync(J(req), default));
        Assert.Equal((400, "unknown_entity", "events[0].about[0]"), (bad.Status, bad.Code, bad.Details![0]!["path"]!.GetValue<string>()));
    }

    // ── review round 1 ──────────────────────────────────────────────────────────────────────────

    private static JsonObject TranscriptWithGuest()
    {
        var req = V2Fixtures.Json("commit.request.json").AsObject();
        req["participants_unresolved"] = A("Invented Guest");
        req["attributed_md"] = req["attributed_md"]!.GetValue<string>().Replace("participants_unresolved: []", "participants_unresolved: [Invented Guest]", StringComparison.Ordinal);
        return req;
    }

    private static async Task<long> Count(Rig rig, string sql, params (string, object?)[] args) => await rig.L.Scalar<long>(sql, args);

    [MemFact]
    public async Task Adding_about_to_a_saved_transcript_writes_only_the_links_and_keeps_a_projected_mention_participation()
    {
        await using var rig = await Rig.CreateAsync();
        var req = TranscriptWithGuest();
        var first = await rig.Transcripts.CommitAsync(J(req), default);
        Assert.Equal("committed", first["status"]!.GetValue<string>());
        var transcriptEvent = await rig.L.Scalar<Guid>("select entity from mem.entity_key where namespace = 'legacy_event' and key = 'ev_2026-12-01_0931_marta-paolo'");
        var mention = await rig.L.Scalar<Guid>("select subject_mention from mem.statement where predicate = 'participated_in' and subject_mention is not null and value_entity = @e", ("e", transcriptEvent));
        // the operator says the guest is Stig: the mention now projects to Stig, so the transcript is on Stig's timeline
        var stig = rig.Person["stig-keller"];
        await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-refers-to", ["operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "relate", ["subject"] = Wire.Id(Wire.Mention, mention), ["predicate"] = "refers_to", ["object"] = stig, ["basis"] = "declared",
                ["evidence"] = new JsonArray(Said.DeepClone()),
            }),
        });
        var evId = Wire.Id(Wire.Entity, transcriptEvent);
        Assert.Contains(evId, (await rig.L.Memory.EventsAsync(stig, new DateTime(2026, 11, 1), new DateTime(2026, 12, 31), null, null, 100, true, default)).Select(e => e.EventId));
        var mentionsBefore = await Count(rig, "select count(*) from mem.mention");
        var retractionsBefore = await Count(rig, "select count(*) from mem.retraction");

        // the same transcript again, with one about ref: only the link is written
        req["about"] = A(rig.Thread);
        var again = await rig.Transcripts.CommitAsync(J(req), default);
        Assert.Equal(["updated", "unchanged"], again["events"]!.AsArray().Select(e => e!["action"]!.GetValue<string>()).ToArray());
        var rev = await rig.L.Memory.HeadAsync(default);
        Assert.Equal(1, await Count(rig, "select count(*) from mem.statement where change_set = @r", ("r", rev)));
        Assert.Equal(1, await Count(rig, "select count(*) from mem.statement where change_set = @r and predicate = 'about'", ("r", rev)));
        Assert.Equal(mentionsBefore, await Count(rig, "select count(*) from mem.mention"));
        Assert.Equal(retractionsBefore, await Count(rig, "select count(*) from mem.retraction"));
        Assert.StartsWith("about:", await rig.L.Scalar<string>("select idempotency_key from mem.change_set where revision = @r", ("r", rev)));
        var onSven = await rig.L.Memory.EventsAsync(stig, new DateTime(2026, 11, 1), new DateTime(2026, 12, 31), null, null, 100, true, default);
        Assert.Contains(evId, onSven.Select(e => e.EventId));
        Assert.Contains(Wire.Id(Wire.Mention, mention), onSven.Single(e => e.EventId == evId).PeopleRefs);
        Assert.Equal([rig.Thread], onSven.Single(e => e.EventId == evId).AboutRefs);

        // a repeat of that request replays; a reordered or repeated list is the same request
        var repeat = await rig.Transcripts.CommitAsync(J(req), default);
        Assert.Equal(["unchanged", "unchanged"], repeat["events"]!.AsArray().Select(e => e!["action"]!.GetValue<string>()).ToArray());
        Assert.Equal(rev, await rig.L.Memory.HeadAsync(default));
        req["about"] = A(rig.Goal, rig.Thread);
        req["events"]![0]!.AsObject()["about"] = A(rig.Goal, rig.Thread);
        var both = await rig.Transcripts.CommitAsync(J(req), default);
        Assert.Equal(["updated", "updated"], both["events"]!.AsArray().Select(e => e!["action"]!.GetValue<string>()).ToArray());
        req["about"] = A(rig.Thread, rig.Goal, rig.Thread);
        req["events"]![0]!.AsObject()["about"] = A(rig.Thread, rig.Goal);
        var reordered = await rig.Transcripts.CommitAsync(J(req), default);
        Assert.Equal(["unchanged", "unchanged"], reordered["events"]!.AsArray().Select(e => e!["action"]!.GetValue<string>()).ToArray());
        Assert.Equal(mentionsBefore, await Count(rig, "select count(*) from mem.mention"));
        Assert.Equal(retractionsBefore, await Count(rig, "select count(*) from mem.retraction"));
        Assert.Contains(evId, (await rig.L.Memory.EventsAsync(stig, new DateTime(2026, 11, 1), new DateTime(2026, 12, 31), null, null, 100, true, default)).Select(e => e.EventId));
    }

    [MemFact]
    public async Task Timeline_log_and_note_commit_write_links_apart_and_a_reordered_list_is_the_same_request()
    {
        await using var rig = await Rig.CreateAsync();
        // timeline: first without about, then with; then a reordered and repeated list
        Assert.Equal("created", (await rig.Timeline.LogAsync(J(Log()), default))["status"]!.GetValue<string>());
        var participations = await Count(rig, "select count(*) from mem.statement where predicate = 'participated_in'");
        Assert.Equal("updated", (await rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread, rig.Goal))), default))["status"]!.GetValue<string>());
        Assert.StartsWith("about:", await rig.L.Scalar<string>("select idempotency_key from mem.change_set order by revision desc limit 1"));
        var head = await rig.L.Memory.HeadAsync(default);
        Assert.Equal("unchanged", (await rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Goal, rig.Thread, rig.Goal))), default))["status"]!.GetValue<string>());
        Assert.Equal(head, await rig.L.Memory.HeadAsync(default));
        Assert.Equal(participations, await Count(rig, "select count(*) from mem.statement where predicate = 'participated_in'"));
        // a re-log that changes only the text, without about, answers as before 15.3
        Assert.Equal("created", (await rig.Timeline.LogAsync(J(Log(o => o["text"] = "Signing moves to next Tuesday.")), default))["status"]!.GetValue<string>());

        // note: about given in two orders is one request
        var render = await rig.Notes.RenderAsync(J(new JsonObject
        {
            ["title"] = "Invented plan", ["text"] = "Context", ["kind"] = "session", ["people"] = A("stig-keller"), ["at"] = "2026-12-02T09:30", ["logged_by"] = "claude",
        }), default);
        JsonObject Commit(JsonArray about) => new()
        {
            ["note_id"] = render["note_id"]!.GetValue<string>(), ["content"] = render["content"]!.GetValue<string>(), ["title"] = "Invented plan", ["kind"] = "session",
            ["people"] = A("stig-keller"), ["at"] = "2026-12-02T09:30", ["logged_by"] = "claude", ["tool"] = "cervello_note_save", ["about"] = about,
        };
        Assert.Equal("created", (await rig.Notes.CommitAsync(J(Commit(A(rig.Thread, rig.Goal))), default))["event"]!["action"]!.GetValue<string>());
        head = await rig.L.Memory.HeadAsync(default);
        var same = await rig.Notes.CommitAsync(J(Commit(A(rig.Goal, rig.Thread))), default);
        Assert.Equal(("unchanged", "unchanged"), (same["status"]!.GetValue<string>(), same["event"]!["action"]!.GetValue<string>()));
        Assert.Equal(head, await rig.L.Memory.HeadAsync(default));
    }

    [MemFact]
    public async Task About_refs_do_not_use_up_the_person_pre_scan_of_a_transcript_commit()
    {
        await using var rig = await Rig.CreateAsync();
        var req = V2Fixtures.Json("commit.request.json").AsObject();
        var template = req["events"]![0]!.AsObject();
        var events = new JsonArray();
        for (var i = 0; i < 20; i++)
        {
            var e = (JsonObject)template.DeepClone();
            e["title"] = "Invented decision " + i;
            e["about"] = new JsonArray(Enumerable.Range(0, 20).Select(k => (JsonNode)JsonValue.Create($"e_{i:x2}{k:x2}{new string('0', 28)}")!).ToArray());
            events.Add(e);
        }
        req["events"] = events;
        // 400 distinct about refs before the people: the people still resolve, and the refs fail as about refs
        var ex = await Assert.ThrowsAsync<V2Exception>(() => rig.Transcripts.CommitAsync(J(req), default));
        Assert.Equal((400, "unknown_entity"), (ex.Status, ex.Code));
        Assert.Equal("events[0].about[0]", ex.Details![0]!["path"]!.GetValue<string>());
    }

    [MemFact]
    public async Task Render_checks_and_returns_about_and_the_commit_built_from_it_keeps_the_links()
    {
        await using var rig = await Rig.CreateAsync();
        var plain = await rig.Transcripts.RenderAsync(V2Fixtures.Element("render.request.json"), default);
        Assert.DoesNotContain("\"about\"", plain["decisions_json"]!.GetValue<string>());

        var req = V2Fixtures.Json("render.request.json").AsObject();
        req["decisions"]!["events"]![0]!.AsObject()["about"] = A("thread:invented-thread", rig.Goal);
        await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-thread-key", ["operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "assert", ["subject"] = new JsonObject { ["key"] = new JsonObject { ["ns"] = "slug", ["key"] = "thread:invented-thread" }, ["create"] = new JsonObject { ["kind"] = "thread" } },
                ["predicate"] = "note", ["value"] = new JsonObject { ["text"] = "invented" }, ["basis"] = "declared", ["evidence"] = new JsonArray(Said.DeepClone()),
            }),
        });
        var threadKeyed = (await rig.L.Memory.RefToEntityAsync("thread:invented-thread", default))!;
        var render = await rig.Transcripts.RenderAsync(J(req), default);
        var decisionsJson = render["decisions_json"]!.GetValue<string>();
        Assert.Contains("\"about\"", decisionsJson);
        var renderedAbout = render["events"]![0]!["about"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { rig.Goal, "thread:invented-thread" }.Order(StringComparer.Ordinal), renderedAbout);
        // a re-render of the saved sidecar is byte-identical
        req["decisions"] = JsonNode.Parse(decisionsJson);
        Assert.Equal(decisionsJson, (await rig.Transcripts.RenderAsync(J(req), default))["decisions_json"]!.GetValue<string>());
        // a bad ref fails at preview
        req["decisions"]!["events"]![0]!.AsObject()["about"] = A(rig.Event);
        var bad = await Assert.ThrowsAsync<V2Exception>(() => rig.Transcripts.RenderAsync(J(req), default));
        Assert.Equal((400, "about_event"), (bad.Status, bad.Code));

        // the commit is built from the render answer, as the bridge does
        var commit = new JsonObject
        {
            ["transcript_id"] = render["transcript_id"]!.DeepClone(), ["recorded_at"] = render["recorded_at"]!.DeepClone(), ["title"] = render["title"]!.DeepClone(),
            ["status"] = render["transcript_status"]!.DeepClone(), ["raw_sha256"] = render["raw_sha256"]!.DeepClone(), ["attributed_md"] = render["attributed_md"]!.DeepClone(),
            ["participants"] = render["participants"]!.DeepClone(), ["participants_unresolved"] = render["participants_unresolved"]!.DeepClone(),
            ["aliases"] = render["aliases"]!.DeepClone(), ["summary"] = render["summary"]!.DeepClone(), ["events"] = render["events"]!.DeepClone(),
            ["tool"] = "cervello_transcript_save", ["logged_by"] = "claude",
        };
        var saved = await rig.Transcripts.CommitAsync(J(commit), default);
        Assert.Equal("committed", saved["status"]!.GetValue<string>());
        var decisionId = saved["events"]![1]!["id"]!.GetValue<string>();
        var onThread = await rig.Timeline.EventsAsync(null, "2026-11-01", "2026-12-31", null, null, null, null, default, about: "thread:invented-thread");
        var ev = Assert.Single(onThread["events"]!.AsArray())!;
        Assert.Equal(decisionId, ev["id"]!.GetValue<string>());
        Assert.Contains("thread:invented-thread", ev["about"]!.AsArray().Select(x => x!.GetValue<string>()));   // output returns the registered legacy key
        Assert.Contains(threadKeyed, (await rig.L.Memory.EventsAsync(threadKeyed, new DateTime(2026, 11, 1), new DateTime(2026, 12, 31), null, null, 10, true, default)).Single().AboutRefs);
    }

    // ── review round 2: about never takes part in the base save ─────────────────────────────────

    private static async Task<V2Exception?> Fails(Func<Task> f)
    {
        try { await f(); return null; } catch (V2Exception e) { return e; }
    }

    private static JsonObject NoteCommit(JsonObject render, string? summary, JsonArray? about)
    {
        var c = new JsonObject
        {
            ["note_id"] = render["note_id"]!.GetValue<string>(), ["content"] = render["content"]!.GetValue<string>(), ["title"] = "Invented plan", ["kind"] = "session",
            ["people"] = A("stig-keller"), ["at"] = "2026-12-02T09:30", ["logged_by"] = "claude", ["tool"] = "cervello_note_save",
        };
        if (summary is not null) c["summary"] = summary;
        if (about is not null) c["about"] = about.DeepClone();
        return c;
    }

    private static async Task<JsonObject> NoteRender(Rig rig) => (await rig.Notes.RenderAsync(J(new JsonObject
    {
        ["title"] = "Invented plan", ["text"] = "Context", ["kind"] = "session", ["people"] = A("stig-keller"), ["at"] = "2026-12-02T09:30", ["logged_by"] = "claude",
    }), default)).AsObject();

    [MemFact]
    public async Task Finding_1_a_changed_note_summary_answers_409_with_or_without_about_as_on_main()
    {
        foreach (var withAbout in new[] { false, true })
        {
            await using var rig = await Rig.CreateAsync();
            var render = await NoteRender(rig);
            var about = withAbout ? A(rig.Thread) : null;
            Assert.Equal("committed", (await rig.Notes.CommitAsync(J(NoteCommit(render, "Invented summary one", about)), default))["status"]!.GetValue<string>());
            var head = await rig.L.Memory.HeadAsync(default);
            var ex = await Fails(() => rig.Notes.CommitAsync(J(NoteCommit(render, "Invented summary two", about)), default));
            Assert.Equal((409, "idempotency_conflict"), (ex!.Status, ex.Code));
            Assert.Equal(head, await rig.L.Memory.HeadAsync(default));
        }
    }

    [MemFact]
    public async Task Finding_2_an_edited_transcript_with_about_gets_exactly_the_base_answer_of_the_same_edit_without_about()
    {
        var outcomes = new List<string>();
        foreach (var withAbout in new[] { false, true })
        {
            await using var rig = await Rig.CreateAsync();
            var req = V2Fixtures.Json("commit.request.json").AsObject();
            if (withAbout) req["about"] = A(rig.Thread);
            await rig.Transcripts.CommitAsync(J(req), default);
            var edits = new List<Action<JsonObject>>
            {
                o => o["summary"] = "An invented, edited summary.",
                o => o["events"]![0]!.AsObject()["title"] = "An invented, edited decision",
            };
            foreach (var edit in edits)
            {
                var changed = (JsonObject)req.DeepClone();
                edit(changed);
                if (withAbout) changed["about"] = A(rig.Thread, rig.Goal);
                var ex = await Fails(() => rig.Transcripts.CommitAsync(J(changed), default));
                outcomes.Add(ex is null ? "ok" : $"{ex.Status}:{ex.Code}");
            }
            // no event entity ever reaches the ledger without its core fields
            Assert.Equal(0, await Count(rig, "select count(*) from mem.entity e where e.kind = 'event' and not exists (select 1 from mem.event_version v where v.event = e.id)"));
        }
        output.WriteLine("edited summary, edited decision; without about | with about: " + string.Join(" ", outcomes));
        Assert.Equal(outcomes.Take(2), outcomes.Skip(2));
    }

    [MemFact]
    public async Task Finding_3_concurrent_and_later_saves_with_other_about_lists_never_retract_a_participation()
    {
        await using var rig = await Rig.CreateAsync();
        // concurrent first saves of one transcript (it has an unresolved guest) with different about lists
        var a = TranscriptWithGuest(); a["about"] = A(rig.Thread);
        var b = TranscriptWithGuest(); b["about"] = A(rig.Goal);
        var both = await Task.WhenAll(rig.Transcripts.CommitAsync(J(a), default), rig.Transcripts.CommitAsync(J(b), default));
        Assert.All(both, r => Assert.Equal("committed", r["status"]!.GetValue<string>()));
        Assert.Equal(0, await Count(rig, "select count(*) from mem.retraction"));
        Assert.Equal(1, await Count(rig, "select count(*) from mem.mention"));
        var evId = Wire.Id(Wire.Entity, await rig.L.Scalar<Guid>("select entity from mem.entity_key where namespace = 'legacy_event' and key = 'ev_2026-12-01_0931_marta-paolo'"));
        var row = (await rig.L.Memory.EventsAsync(null, new DateTime(2026, 11, 1), new DateTime(2026, 12, 31), "transcript", null, 10, true, default)).Single(e => e.EventId == evId);
        Assert.Equal(new[] { rig.Goal, rig.Thread }.Order(StringComparer.Ordinal), row.AboutRefs);
        Assert.Equal(3, row.PeopleRefs.Count);                       // two people and the guest mention
        // a later client that omits about: the base replays, nothing is removed, nothing is retracted
        var head = await rig.L.Memory.HeadAsync(default);
        var plain = await rig.Transcripts.CommitAsync(J(TranscriptWithGuest()), default);
        Assert.Equal(["unchanged", "unchanged"], plain["events"]!.AsArray().Select(e => e!["action"]!.GetValue<string>()).ToArray());
        Assert.Equal(head, await rig.L.Memory.HeadAsync(default));
        Assert.Equal(0, await Count(rig, "select count(*) from mem.retraction"));

        // the same for timeline log: concurrent with different lists, then without about
        var logs = await Task.WhenAll(rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread))), default), rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Goal))), default));
        Assert.Contains(logs, r => r["status"]!.GetValue<string>() == "created");
        Assert.Equal(logs[0]["id"]!.GetValue<string>(), logs[1]["id"]!.GetValue<string>());
        Assert.Equal(1, await Count(rig, "select count(*) from mem.statement s join mem.entity_key k on k.entity = s.value_entity where s.predicate = 'participated_in' and k.key = @k",
            ("k", logs[0]["id"]!.GetValue<string>())));
        Assert.Equal("unchanged", (await rig.Timeline.LogAsync(J(Log()), default))["status"]!.GetValue<string>());
        Assert.Equal(0, await Count(rig, "select count(*) from mem.retraction"));
    }

    [MemFact]
    public async Task Finding_4_duplicate_child_events_with_about_never_answer_500()
    {
        var outcomes = new List<string>();
        foreach (var withAbout in new[] { false, true })
        {
            await using var rig = await Rig.CreateAsync();
            var req = V2Fixtures.Json("commit.request.json").AsObject();
            var twin = (JsonObject)req["events"]![0]!.DeepClone();
            if (withAbout) { req["events"]![0]!.AsObject()["about"] = A(rig.Thread); twin["about"] = A(rig.Goal, rig.Thread); }
            req["events"]!.AsArray().Add(twin);
            string outcome;
            try
            {
                var r = await rig.Transcripts.CommitAsync(J(req), default);
                outcome = string.Join(",", r["events"]!.AsArray().Select(e => e!["action"]!.GetValue<string>()));
                if (withAbout)
                {
                    var dup = r["events"]![1]!["id"]!.GetValue<string>();
                    var onGoal = await rig.Timeline.EventsAsync(null, "2026-11-01", "2026-12-31", null, null, null, null, default, about: rig.Goal);
                    Assert.Equal([dup], onGoal["events"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).ToArray());
                }
            }
            catch (V2Exception e) { outcome = $"{e.Status}:{e.Code}"; }
            Assert.DoesNotContain("500", outcome);
            outcomes.Add(outcome);
        }
        output.WriteLine("duplicate child events, without about | with about: " + string.Join(" | ", outcomes));
        Assert.Equal(outcomes[0], outcomes[1]);
    }

    /// <summary>The real layer, except that the first committed links batch fails (as a database outage would).</summary>
    private sealed class LinksFailOnce(IMemory inner) : IMemory
    {
        public int Failures;
        public Task<JsonObject> RememberAsync(JsonObject request, WriteContext ctx, CancellationToken ct) => inner.RememberAsync(request, ctx, ct);
        public async Task<JsonObject> LinkAboutAsync(JsonObject request, WriteContext ctx, CancellationToken ct)
        {
            if (Failures == 0 && request["confirm"]?.GetValue<bool>() != false)
            {
                Failures++;
                throw new V2Exception(502, "bad_gateway", "db_unavailable", "the knowledge layer is unavailable");
            }
            return await inner.LinkAboutAsync(request, ctx, ct);
        }
        public Task<JsonObject> ResolveAsync(JsonObject request, CancellationToken ct) => inner.ResolveAsync(request, ct);
        public Task<JsonObject> RecallAsync(JsonObject request, CancellationToken ct) => inner.RecallAsync(request, ct);
        public Task<JsonObject> ExplainAsync(JsonObject request, CancellationToken ct) => inner.ExplainAsync(request, ct);
        public Task<string?> RefToEntityAsync(string reference, CancellationToken ct) => inner.RefToEntityAsync(reference, ct);
        public Task<string> EntityRefForOutputAsync(string entityId, CancellationToken ct) => inner.EntityRefForOutputAsync(entityId, ct);
        public Task<DateOnly?> LastSeenAsync(string entityId, CancellationToken ct) => inner.LastSeenAsync(entityId, ct);
        public Task<IReadOnlyList<EventRow>> EventsAsync(string? entityId, DateTime from, DateTime to, string? kind, string? q, int limit, bool descending, CancellationToken ct) =>
            inner.EventsAsync(entityId, from, to, kind, q, limit, descending, ct);
        public Task<IReadOnlyList<EventRow>> EventsFilteredAsync(string? participant, string? involving, DateTime from, DateTime to, string? kind, string? q, int limit, bool descending, CancellationToken ct) =>
            inner.EventsFilteredAsync(participant, involving, from, to, kind, q, limit, descending, ct);
        public Task<string?> EntityKindAsync(string entityId, CancellationToken ct) => inner.EntityKindAsync(entityId, ct);
        public Task<ImportBaseline> BaselineAsync(string scope, DateOnly observedOn, CancellationToken ct) => inner.BaselineAsync(scope, observedOn, ct);
        public Task<long> HeadAsync(CancellationToken ct) => inner.HeadAsync(ct);
        public Task<JsonObject?> TryReplayAsync(string idempotencyKey, CancellationToken ct) => inner.TryReplayAsync(idempotencyKey, ct);
        public Task<IReadOnlyList<NameMatch>> FindByNormNameAsync(string normName, string kind, CancellationToken ct) => inner.FindByNormNameAsync(normName, kind, ct);
        public Task<IReadOnlyList<string>> ListEntityIdsAsync(string kind, CancellationToken ct) => inner.ListEntityIdsAsync(kind, ct);
        public Task<IReadOnlyDictionary<string, string>> EvidenceRefsAsync(IReadOnlyList<string> evidenceIds, long revision, CancellationToken ct) => inner.EvidenceRefsAsync(evidenceIds, revision, ct);
    }

    [MemFact]
    public async Task When_step_2_fails_the_route_answers_its_error_and_the_same_request_then_writes_the_links()
    {
        await using var rig = await Rig.CreateAsync();
        var flaky = new LinksFailOnce(rig.L.Memory);
        var timeline = new TimelineService(new V2Env(rig.Repo, rig.L.Clock, null, flaky));
        var ex = await Fails(() => timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread))), default));
        Assert.Equal((502, "db_unavailable"), (ex!.Status, ex.Code));
        Assert.Equal(1, await Count(rig, "select count(*) from mem.entity_key where namespace = 'legacy_event' and key like 'ev_20261201T0931_%'"));   // the base committed
        Assert.Equal(0, await Count(rig, "select count(*) from mem.statement where predicate = 'about'"));
        var again = await timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread))), default);
        Assert.Equal("updated", again["status"]!.GetValue<string>());
        Assert.Equal(1, await Count(rig, "select count(*) from mem.statement where predicate = 'about'"));
        Assert.Equal(1, flaky.Failures);
    }

    [MemFact]
    public async Task A_preview_checks_about_and_writes_nothing_and_a_bad_ref_writes_nothing_at_all()
    {
        await using var rig = await Rig.CreateAsync();
        var head = await rig.L.Memory.HeadAsync(default);
        var preview = await rig.Timeline.LogAsync(J(Log(o => { o["about"] = A(rig.Thread); o["confirm"] = false; })), default);
        Assert.Equal("preview", preview["status"]!.GetValue<string>());
        var bad = await Fails(() => rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread, "e_" + new string('0', 31) + "5"))), default));
        Assert.Equal((400, "unknown_entity"), (bad!.Status, bad.Code));
        var shape = await Fails(() => rig.Transcripts.CommitAsync(J(TranscriptWithGuest().Also(o => o["events"]![0]!.AsObject()["about"] = "not-an-array")), default));
        Assert.Equal(400, shape!.Status);
        Assert.Equal(head, await rig.L.Memory.HeadAsync(default));
    }

    [MemFact]
    public async Task Undo_of_the_base_save_names_the_links_change_set_as_a_dependent_and_the_export_round_trips()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread))), default);
        var head = await rig.L.Memory.HeadAsync(default);
        Assert.StartsWith("about:", await rig.L.Scalar<string>("select idempotency_key from mem.change_set where revision = @r", ("r", head)));
        var ask = await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-undo-base", ["evidence"] = new JsonArray(Said.DeepClone()),
            ["operations"] = new JsonArray(new JsonObject { ["op"] = "undo", ["change_set"] = head - 1 }),
        });
        Assert.Equal("confirmation_required", ask["status"]!.GetValue<string>());
        var dep = ask["requests"]![0]!["dependents"]!.AsArray().Single(d => d!["revision"]!.GetValue<long>() == head)!;
        Assert.Equal("uses_entity", dep["reason"]!.GetValue<string>());

        var first = await Memory.HistoryTests.ExportString(rig.L);
        await using var b = await TestLayer.CreateAsync();
        using (var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(first))) await b.History.ImportAsync(ms, default);
        Assert.Equal(first, await Memory.HistoryTests.ExportString(b));
        var x = await b.Memory.EventsAsync(rig.Thread, new DateTime(2026, 11, 1), new DateTime(2026, 12, 31), null, null, 10, true, default);
        Assert.Equal([rig.Thread], x.Single().AboutRefs);
    }

    [MemFact]
    public async Task A_qualified_legacy_key_names_an_entity_only_of_that_kind()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-qualified", ["operations"] = new JsonArray(
                new JsonObject
                {
                    ["op"] = "assert", ["subject"] = new JsonObject { ["key"] = new JsonObject { ["ns"] = "slug", ["key"] = "thread:kestrel" }, ["create"] = new JsonObject { ["kind"] = "thread" } },
                    ["predicate"] = "note", ["value"] = new JsonObject { ["text"] = "invented" }, ["basis"] = "declared", ["evidence"] = new JsonArray(Said.DeepClone()),
                },
                new JsonObject
                {
                    ["op"] = "assert", ["subject"] = new JsonObject { ["key"] = new JsonObject { ["ns"] = "slug", ["key"] = "goal:osprey" }, ["create"] = new JsonObject { ["kind"] = "thread" } },
                    ["predicate"] = "note", ["value"] = new JsonObject { ["text"] = "invented" }, ["basis"] = "declared", ["evidence"] = new JsonArray(Said.DeepClone()),
                }),
        });
        Assert.Equal("created", (await rig.Timeline.LogAsync(J(Log(o => o["about"] = A("thread:kestrel"))), default))["status"]!.GetValue<string>());
        var wrong = await Fails(() => rig.Timeline.LogAsync(J(Log(o => o["about"] = A("goal:osprey"))), default));
        Assert.Equal((400, "unknown_entity"), (wrong!.Status, wrong.Code));
        var q = await Fails(() => rig.Timeline.EventsAsync(null, null, null, null, null, null, null, default, about: "goal:osprey"));
        Assert.Equal((404, "unknown_entity"), (q!.Status, q.Code));
    }

    [Fact]
    public void The_link_request_merges_an_event_listed_twice_and_carries_no_key_and_no_evidence()
    {
        var logged = new LoggedInfo("claude", new DateTime(2026, 12, 2, 9, 12, 0));
        var plan = new TimelineLogPlan("ev_x", "decision", "2026-12-01T09:31", false, "Invented", "Invented text.", "chat://claude/2026-12-02", logged, []);
        var baseBatch = LayerBatches.TimelineLog(plan);
        string t1 = "e_" + new string('1', 32), t2 = "e_" + new string('2', 32);
        var a = LayerLinks.Request(baseBatch, [new EventLinks("ev_x", [t2]), new EventLinks("ev_x", [t1, t2])], true)!;
        var op = Assert.Single(a["links"]!.AsArray())!;
        Assert.Equal([t1, t2], op["about"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal(new[] { "about", "event" }, op.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));   // no document: the timeline base op has none
        Assert.False(a.ContainsKey("idempotency_key"));
        Assert.Null(LayerLinks.Request(baseBatch, [new EventLinks("ev_x", [])], true));
        Assert.DoesNotContain("\"about\"", baseBatch.ToJsonString());   // the base batch never carries about
    }

    // ── review rounds 3 and 4: the link step is stateless ──────────────────────────────────────

    private static async Task<long> Head(Rig rig) => await rig.L.Memory.HeadAsync(default);

    /// <summary>A link request on the rig's own event, one entry per target list (an entry may repeat a pair).</summary>
    private static JsonObject LinkRequest(params string[][] entries) => new()
    {
        ["confirm"] = true,
        ["links"] = new JsonArray(entries.Select(t => (JsonNode)new JsonObject
        {
            ["event"] = new JsonObject { ["ns"] = "legacy_event", ["key"] = "ev_other" }, ["about"] = A(t),
        }).ToArray()),
    };

    private static Task<JsonObject> Link(Rig rig, JsonObject request, string tool = "test") => rig.L.Memory.LinkAboutAsync(request, new WriteContext("claude", tool), default);

    private static string Inserted(JsonObject answer, int i = 0) => answer["inserted"]![i]!["statement"]!.GetValue<string>();

    [MemFact]
    public async Task Finding_1_a_kept_attributed_transcript_with_about_answers_409_and_writes_nothing()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Transcripts.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        var head = await Head(rig);
        var paths = rig.Repo.Paths().ToList();
        var none = V2Fixtures.Json("commit.none.request.json").AsObject();
        none["about"] = A(rig.Thread);
        var ex = await Fails(() => rig.Transcripts.CommitAsync(J(none), default));
        Assert.Equal((409, "about_on_kept_transcript"), (ex!.Status, ex.Code));
        Assert.Equal(head, await Head(rig));
        Assert.Equal(paths, rig.Repo.Paths().ToList());
        // without about the kept answer is main's
        var kept = await rig.Transcripts.CommitAsync(V2Fixtures.Element("commit.none.request.json"), default);
        Assert.Equal("attributed", kept["kept"]!.GetValue<string>());
    }

    [MemFact]
    public async Task Finding_2_timeline_log_with_about_needs_at_also_in_a_preview()
    {
        await using var rig = await Rig.CreateAsync();
        var head = await Head(rig);
        foreach (var confirm in new[] { true, false })
        {
            var ex = await Fails(() => rig.Timeline.LogAsync(J(Log(o => { o.Remove("at"); o["about"] = A(rig.Thread); o["confirm"] = confirm; })), default));
            Assert.Equal((400, "at_required_with_about"), (ex!.Status, ex.Code));
        }
        Assert.Equal(head, await Head(rig));
        Assert.Equal("created", (await rig.Timeline.LogAsync(J(Log(o => o.Remove("at"))), default))["status"]!.GetValue<string>());   // without about: main's default
    }

    [MemFact]
    public async Task Two_concurrent_requests_for_one_missing_link_write_one_statement_and_one_revision()
    {
        await using var rig = await Rig.CreateAsync();
        var head = await Head(rig);
        // two requests, same missing link, different evidence (the wording names the tool)
        var answers = await Task.WhenAll(Link(rig, LinkRequest([rig.Thread]), "test-a"), Link(rig, LinkRequest([rig.Thread]), "test-b"));
        Assert.Equal(1, answers.Count(x => x["written"]!.GetValue<bool>()));
        var loser = answers.Single(x => !x["written"]!.GetValue<bool>());
        Assert.Empty(loser["inserted"]!.AsArray());
        Assert.Equal([rig.Thread], loser["in_force"]!.AsArray().Select(x => x!["target"]!.GetValue<string>()).ToArray());
        Assert.Equal(1, await Count(rig, "select count(*) from mem.statement where predicate = 'about'"));
        Assert.Equal(head + 1, await Head(rig));
        var evidence = await Count(rig, "select count(*) from mem.evidence");
        // in force: a third request with other evidence writes nothing, not even evidence, and spends no revision
        var third = await Link(rig, LinkRequest([rig.Thread]), "test-c");
        Assert.False(third["written"]!.GetValue<bool>());
        Assert.Equal((evidence, head + 1), (await Count(rig, "select count(*) from mem.evidence"), await Head(rig)));
        // the same missing pair listed twice, and through two entries: one statement
        var twice = await Link(rig, LinkRequest([rig.Goal, rig.Goal], [rig.Goal]));
        Assert.Single(twice["inserted"]!.AsArray());
        Assert.Equal(2, await Count(rig, "select count(*) from mem.statement where predicate = 'about'"));
        Assert.Equal(head + 2, await Head(rig));
    }

    [MemFact]
    public async Task Finding_3_in_force_is_the_reads_test_a_proposed_or_retracted_link_gets_a_fresh_accepted_one_and_the_closure_counts()
    {
        await using var rig = await Rig.CreateAsync();
        // a proposed link (agent inference) is not in force
        var proposed = await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-proposed", ["operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "relate", ["subject"] = rig.Event, ["predicate"] = "about", ["object"] = rig.Goal, ["basis"] = "declared", ["review"] = "proposed",
                ["evidence"] = new JsonArray(Said.DeepClone()),
            }),
        });
        Assert.Equal("committed", proposed["status"]!.GetValue<string>());
        Assert.Equal("proposed", await rig.L.Scalar<string>("select v.state from mem.review v join mem.statement s on s.id = v.statement where s.predicate = 'about'"));
        var fresh = await Link(rig, LinkRequest([rig.Goal]));
        Assert.True(fresh["written"]!.GetValue<bool>());
        Assert.Equal("accepted", await rig.L.Scalar<string>("select v.state from mem.review v where v.statement = @s", ("s", Guid.Parse(Inserted(fresh)[2..]))));
        Assert.Equal(2, await Count(rig, "select count(*) from mem.statement where predicate = 'about'"));
        // a link retracted on the event's date is not in force: a fresh one is written
        var first = await Link(rig, LinkRequest([rig.Thread]));
        var sid = Inserted(first);
        await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-retract", ["operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "retract", ["target"] = sid, ["range"] = "whole", ["reason"] = "invented", ["evidence"] = new JsonArray(Said.DeepClone()),
            }),
        });
        var again = await Link(rig, LinkRequest([rig.Thread]));
        Assert.True(again["written"]!.GetValue<bool>());
        // the closure: a link to a merged twin is in force for the other
        var twin = (await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-twin", ["operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "assert", ["subject"] = new JsonObject { ["new"] = new JsonObject { ["kind"] = "thread", ["name"] = "Invented thread twin" } },
                ["predicate"] = "note", ["value"] = new JsonObject { ["text"] = "invented" }, ["basis"] = "declared", ["evidence"] = new JsonArray(Said.DeepClone()),
            }),
        }))["results"]![0]!["entities"]![0]!.GetValue<string>();
        await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-merge", ["operations"] = new JsonArray(new JsonObject { ["op"] = "merge", ["a"] = rig.Thread, ["b"] = twin, ["evidence"] = new JsonArray(Said.DeepClone()) }),
        });
        var viaTwin = await Link(rig, LinkRequest([twin]));
        Assert.False(viaTwin["written"]!.GetValue<bool>());
        Assert.Equal([twin], viaTwin["in_force"]!.AsArray().Select(x => x!["target"]!.GetValue<string>()).ToArray());
    }

    private static JsonObject Undo(long cs, string key, JsonArray? ack = null) => new()
    {
        ["idempotency_key"] = "about-test-undo-" + key, ["evidence"] = new JsonArray(Said.DeepClone()), ["acknowledge_dependents"] = ack ?? new JsonArray(),
        ["operations"] = new JsonArray(new JsonObject { ["op"] = "undo", ["change_set"] = cs }),
    };

    private static async Task<JsonObject> UndoAcknowledged(Rig rig, long cs, string key)
    {
        var ask = await rig.L.Remember(Undo(cs, key));
        if (ask["status"]!.GetValue<string>() != "confirmation_required") return ask;
        var deps = new JsonArray(ask["requests"]![0]!["dependents"]!.AsArray().Select(d => (JsonNode)d!["revision"]!.GetValue<long>()).Distinct().ToArray());
        return await rig.L.Remember(Undo(cs, key + "-ack", deps));
    }

    [MemFact]
    public async Task A_void_event_answers_409_event_withdrawn_and_nothing_is_written()
    {
        // void, then resend
        await using (var rig = await Rig.CreateAsync())
        {
            var first = await rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread))), default);
            await rig.L.Remember(new JsonObject
            {
                ["idempotency_key"] = "about-test-void", ["operations"] = new JsonArray(new JsonObject
                {
                    ["op"] = "event", ["key"] = new JsonObject { ["ns"] = "legacy_event", ["key"] = first["id"]!.GetValue<string>() }, ["void"] = true,
                    ["evidence"] = new JsonArray(Said.DeepClone()),
                }),
            });
            var head = await Head(rig);
            var ex = await Fails(() => rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread))), default));
            Assert.Equal((409, "event_withdrawn"), (ex!.Status, ex.Code));
            Assert.Equal(head, await Head(rig));
        }
    }

    private static async Task<string[]> AboutOf(Rig rig, string legacyKey)
    {
        var id = Wire.Id(Wire.Entity, await rig.L.Scalar<Guid>("select entity from mem.entity_key where namespace = 'legacy_event' and key = @k", ("k", legacyKey)));
        return (await rig.L.Memory.EventsAsync(null, new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), null, null, 100, true, default))
            .Single(e => e.EventId == id).AboutRefs.ToArray();
    }

    [MemFact]
    public async Task Review_4_scenario_1_a_resend_after_a_retraction_inserts_the_link_again_and_a_pure_no_op_spends_nothing()
    {
        await using var rig = await Rig.CreateAsync();
        var first = await rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread, rig.Goal))), default);
        var id = first["id"]!.GetValue<string>();
        var threadLink = await rig.L.Scalar<Guid>("select id from mem.statement where predicate = 'about' and value_entity = @t", ("t", Guid.Parse(rig.Thread[2..])));
        await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-retract-a", ["operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "retract", ["target"] = Wire.Id(Wire.Statement, threadLink), ["range"] = "whole", ["reason"] = "invented", ["evidence"] = new JsonArray(Said.DeepClone()),
            }),
        });
        Assert.Equal([rig.Goal], await AboutOf(rig, id));
        // the resend asserts the link again: it is inserted again and the answer says so
        var resend = await rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread, rig.Goal))), default);
        Assert.Equal("updated", resend["status"]!.GetValue<string>());
        Assert.Equal(new[] { rig.Goal, rig.Thread }.Order(StringComparer.Ordinal), await AboutOf(rig, id));
        // a byte-identical resend with every link in force writes nothing and spends no revision
        var head = await Head(rig);
        Assert.Equal("unchanged", (await rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread, rig.Goal))), default))["status"]!.GetValue<string>());
        Assert.Equal(head, await Head(rig));
    }

    [MemFact]
    public async Task Review_4_scenario_2_new_evidence_for_a_live_pair_writes_no_document_and_no_revision()
    {
        await using var rig = await Rig.CreateAsync();
        var req = V2Fixtures.Json("commit.request.json").AsObject();
        req["about"] = A(rig.Thread);
        await rig.Transcripts.CommitAsync(J(req), default);
        var (head, docs, revs) = (await Head(rig), await Count(rig, "select count(*) from mem.document"), await Count(rig, "select count(*) from mem.document_revision"));
        // the link step again, from another tool (other evidence, the same document): nothing is written
        var again = await rig.L.Memory.LinkAboutAsync(new JsonObject
        {
            ["links"] = new JsonArray(new JsonObject
            {
                ["event"] = new JsonObject { ["ns"] = "legacy_event", ["key"] = "ev_2026-12-01_0931_marta-paolo" }, ["about"] = A(rig.Thread),
                ["document"] = new JsonObject { ["archive_path"] = "opencloud://cervello/transcripts/2026/invented/other.md", ["sha256"] = new string('a', 64) },
            }),
        }, new WriteContext("claude", "another_tool"), default);
        Assert.False(again["written"]!.GetValue<bool>());
        Assert.Equal((head, docs, revs), (await Head(rig), await Count(rig, "select count(*) from mem.document"), await Count(rig, "select count(*) from mem.document_revision")));
    }

    [MemFact]
    public async Task Review_4_scenario_3_a_corrected_save_after_an_undone_links_change_set_succeeds_and_the_link_is_in_force()
    {
        await using var rig = await Rig.CreateAsync();
        var first = await rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread))), default);
        var id = first["id"]!.GetValue<string>();
        Assert.Equal("committed", (await UndoAcknowledged(rig, await Head(rig), "links"))["status"]!.GetValue<string>());
        Assert.Empty(await AboutOf(rig, id));
        var corrected = await rig.Timeline.LogAsync(J(Log(o => { o["text"] = "Invented, corrected text."; o["about"] = A(rig.Thread); })), default);
        Assert.Equal(id, corrected["id"]!.GetValue<string>());
        Assert.Equal("updated", corrected["status"]!.GetValue<string>());
        Assert.Equal([rig.Thread], await AboutOf(rig, id));
    }

    [MemFact]
    public async Task Review_4_scenario_4_ten_references_then_a_chat_source_no_people_and_one_about_save_the_event_and_the_link()
    {
        await using var rig = await Rig.CreateAsync();
        var sources = string.Join(' ', Enumerable.Range(1, 10).Select(i => $"rec://invented-{i}")) + " chat://claude/2026-12-02";
        var r = await rig.Timeline.LogAsync(J(Log(o => { o["source"] = sources; o["people"] = new JsonArray(); o["about"] = A(rig.Thread); })), default);
        Assert.Equal("created", r["status"]!.GetValue<string>());
        Assert.Equal([rig.Thread], await AboutOf(rig, r["id"]!.GetValue<string>()));
        Assert.Equal("accepted", await rig.L.Scalar<string>("select v.state from mem.review v join mem.statement s on s.id = v.statement where s.predicate = 'about'"));
        Assert.Equal("about confirmed in cervello_timeline_log", await rig.L.Scalar<string>(
            "select e.wording from mem.evidence e join mem.statement s on s.id = e.statement where s.predicate = 'about' and e.kind = 'operator_statement'"));
    }

    [MemFact]
    public async Task A_timeline_preview_with_about_runs_the_base_preview_and_returns_the_link_plan()
    {
        await using var rig = await Rig.CreateAsync();
        var head = await Head(rig);
        var fresh = await rig.Timeline.LogAsync(J(Log(o => { o["about"] = A(rig.Thread); o["confirm"] = false; })), default);
        Assert.Equal("preview", fresh["status"]!.GetValue<string>());
        Assert.Equal([rig.Thread], fresh["about_plan"]!["write"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        await rig.Timeline.LogAsync(J(Log(o => o["about"] = A(rig.Thread))), default);
        head = await Head(rig);
        var plan = await rig.Timeline.LogAsync(J(Log(o => { o["about"] = A(rig.Thread, rig.Goal); o["confirm"] = false; })), default);
        Assert.Equal([rig.Goal], plan["about_plan"]!["write"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal([rig.Thread], plan["about_plan"]!["in_force"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal(head, await Head(rig));
        // a request that would 409 on confirm says so in the preview: same event id and text, another precision of at
        await rig.Timeline.LogAsync(J(Log(o => o["at"] = "2026-12-01T00:00")), default);
        var conflict = await Fails(() => rig.Timeline.LogAsync(J(Log(o => { o["at"] = "2026-12-01"; o["about"] = A(rig.Thread); o["confirm"] = false; })), default));
        Assert.Equal((409, "idempotency_conflict"), (conflict!.Status, conflict.Code));
        // without about a preview is main's: no layer call, no plan
        Assert.Null((await rig.Timeline.LogAsync(J(Log(o => o["confirm"] = false)), default))["about_plan"]);
    }

    [MemFact]
    public async Task A_bare_slug_names_only_a_person()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-bare-slug", ["operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "assert", ["subject"] = new JsonObject { ["key"] = new JsonObject { ["ns"] = "slug", ["key"] = "invented-topic" }, ["create"] = new JsonObject { ["kind"] = "thread" } },
                ["predicate"] = "note", ["value"] = new JsonObject { ["text"] = "invented" }, ["basis"] = "declared", ["evidence"] = new JsonArray(Said.DeepClone()),
            }),
        });
        var ex = await Fails(() => rig.Timeline.LogAsync(J(Log(o => o["about"] = A("invented-topic"))), default));
        Assert.Equal((400, "unknown_entity"), (ex!.Status, ex.Code));
        Assert.Equal("created", (await rig.Timeline.LogAsync(J(Log(o => o["about"] = A("paolo-bianchi"))), default))["status"]!.GetValue<string>());
    }

    [MemFact]
    public async Task An_undated_event_answers_409_event_undated_and_nothing_is_written()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-undated", ["operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "event", ["key"] = new JsonObject { ["ns"] = "legacy_event", ["key"] = "ev_undated" }, ["kind"] = "event",
                ["occurred"] = new JsonObject { ["precision"] = "unknown" }, ["title"] = "An invented undated event", ["evidence"] = new JsonArray(Said.DeepClone()),
            }),
        });
        var head = await Head(rig);
        foreach (var confirm in new[] { true, false })
        {
            var ex = await Fails(() => rig.L.Memory.LinkAboutAsync(new JsonObject
            {
                ["confirm"] = confirm,
                ["links"] = new JsonArray(new JsonObject { ["event"] = new JsonObject { ["ns"] = "legacy_event", ["key"] = "ev_undated" }, ["about"] = A(rig.Thread) }),
            }, new WriteContext("claude", "test"), default));
            Assert.Equal((409, "event_undated"), (ex!.Status, ex.Code));
        }
        Assert.Equal(head, await Head(rig));
        Assert.Equal(0, await Count(rig, "select count(*) from mem.statement where predicate = 'about'"));
    }

    [MemFact]
    public async Task A_preview_of_a_new_event_lists_one_entry_per_canonical_target()
    {
        await using var rig = await Rig.CreateAsync();
        var twin = (await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-new-twin", ["operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "assert", ["subject"] = new JsonObject { ["new"] = new JsonObject { ["kind"] = "thread", ["name"] = "Invented thread twin" } },
                ["predicate"] = "note", ["value"] = new JsonObject { ["text"] = "invented" }, ["basis"] = "declared", ["evidence"] = new JsonArray(Said.DeepClone()),
            }),
        }))["results"]![0]!["entities"]![0]!.GetValue<string>();
        await rig.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-test-new-merge", ["operations"] = new JsonArray(new JsonObject { ["op"] = "merge", ["a"] = rig.Thread, ["b"] = twin, ["evidence"] = new JsonArray(Said.DeepClone()) }),
        });
        var preview = await rig.L.Memory.LinkAboutAsync(new JsonObject
        {
            ["confirm"] = false,
            ["links"] = new JsonArray(new JsonObject { ["event"] = new JsonObject { ["ns"] = "legacy_event", ["key"] = "ev_not_yet" }, ["about"] = A(rig.Thread, twin) }),
        }, new WriteContext("claude", "test"), default);
        Assert.Single(preview["would_insert"]!.AsArray());
        // the route answers the same through about_plan
        var plan = await rig.Timeline.LogAsync(J(Log(o => { o["about"] = A(rig.Thread, twin); o["confirm"] = false; })), default);
        Assert.Single(plan["about_plan"]!["write"]!.AsArray());
    }

    [Fact]
    public async Task Without_the_layer_about_names_no_entity()
    {
        var env = V2Fixtures.Env(V2Fixtures.Store());
        var ex = await Assert.ThrowsAsync<V2Exception>(() => new TimelineService(env).LogAsync(J(Log(o => o["about"] = A("marta-rinaldi"))), default));
        Assert.Equal((400, "unknown_entity"), (ex.Status, ex.Code));
        var q = await Assert.ThrowsAsync<V2Exception>(() => new TimelineService(env).EventsAsync(null, null, null, null, null, null, null, default, about: "marta-rinaldi"));
        Assert.Equal((404, "unknown_entity"), (q.Status, q.Code));
        // without about the old route answers as before, each event with an empty about
        var events = await new TimelineService(env).EventsAsync(null, "2026-01-01", "2026-12-31", null, null, 100, null, default);
        Assert.All(events["events"]!.AsArray(), e => Assert.Empty(e!["about"]!.AsArray()));
    }
}

internal static class JsonObjectTestExtensions
{
    public static JsonObject Also(this JsonObject o, Action<JsonObject> f) { f(o); return o; }
}

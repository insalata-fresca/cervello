using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.V2;
using Xunit;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>
/// Contract 15.1 and 15.2 on a real PostgreSQL: an event linked by <c>about</c> to any entity that did not take part in it, read back by
/// <see cref="IMemory.EventsAsync"/> and by recall through the identity closure, honouring review, retraction, undo and the history export.
/// Everything is invented.
/// </summary>
public sealed class AboutLinkTests
{
    private static readonly JsonObject Said = new() { ["kind"] = "operator_statement", ["wording"] = "invented test wording", ["said_at"] = "2026-12-01" };
    private static readonly DateTime From = new(2026, 1, 1), To = new(2026, 12, 31, 23, 59, 0);

    private sealed class World : IAsyncDisposable
    {
        public TestLayer L = null!;
        public string Ada = "", Bo = "", Cy = "", Thread = "", Thread2 = "", Goal = "";
        public IMemory M => L.Memory;

        public static async Task<World> CreateAsync()
        {
            var w = new World { L = await TestLayer.CreateAsync() };
            var ans = await w.L.Remember(Batch("about-world",
                New("person", "Ada Quill"), New("person", "Bo Fenn"), New("person", "Cy Marr"),
                New("thread", "Invented thread"), New("thread", "Invented thread, other copy"), New("goal", "Invented goal")));
            var ids = ans["results"]!.AsArray().Select(r => r!["entities"]!.AsArray()[0]!.GetValue<string>()).ToList();
            (w.Ada, w.Bo, w.Cy, w.Thread, w.Thread2, w.Goal) = (ids[0], ids[1], ids[2], ids[3], ids[4], ids[5]);
            return w;
        }

        public async Task<IReadOnlyList<EventRow>> Events(string? entity) => await M.EventsAsync(entity, From, To, null, null, 100, true, default);
        public async Task<string[]> EventIds(string? entity) => (await Events(entity)).Select(e => e.EventId).ToArray();

        public ValueTask DisposeAsync() => L.DisposeAsync();
    }

    private static JsonObject New(string kind, string name) => new()
    {
        ["op"] = "assert", ["subject"] = new JsonObject { ["new"] = new JsonObject { ["kind"] = kind, ["name"] = name } },
        ["predicate"] = "note", ["value"] = new JsonObject { ["text"] = "invented" }, ["basis"] = "declared", ["evidence"] = new JsonArray(Said.DeepClone()),
    };

    private static JsonObject Batch(string key, params JsonObject[] ops) => new() { ["idempotency_key"] = "about-test-" + key, ["operations"] = new JsonArray(ops) };

    private static JsonObject Event(string key, string day, JsonArray participants, JsonArray about, JsonArray? evidence = null) => new()
    {
        ["op"] = "event", ["key"] = new JsonObject { ["ns"] = "legacy_event", ["key"] = key }, ["kind"] = "decision",
        ["occurred"] = new JsonObject { ["at"] = day + "T10:00", ["precision"] = "minute" }, ["title"] = "Invented decision " + key,
        ["participants"] = participants, ["about"] = about, ["evidence"] = evidence ?? new JsonArray(Said.DeepClone()),
    };

    private static JsonArray A(params string[] ids) => new(ids.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());

    // ── 15.1: writing ───────────────────────────────────────────────────────────────────────────

    [MemFact]
    public async Task An_event_is_about_entities_of_any_kind_and_the_links_are_statements_of_its_change_set()
    {
        await using var w = await World.CreateAsync();
        var ans = await w.L.Remember(Batch("about-1", Event("ev_a1", "2026-11-10", A(w.Ada), A(w.Thread, w.Goal, w.Bo))));
        Assert.Equal("committed", ans["status"]!.GetValue<string>());
        var r = ans["results"]![0]!;
        Assert.Equal(3, r["about"]!.AsArray().Count);
        Assert.Equal(3, r["abouts"]!.AsArray().Count);
        var rev = ans["revision"]!.GetValue<long>();

        // one statement per link: subject the event, value the entity, basis declared, certainty firm, accepted (operator evidence), same change-set as the event
        var rows = await w.L.Scalar<long>("""
            select count(*) from mem.statement s join mem.review v on v.statement = s.id
             where s.predicate = 'about' and s.change_set = @r and s.basis = 'declared' and s.certainty = 'firm' and s.value_kind = 'entity'
               and v.state = 'accepted' and s.subject_entity = (select event from mem.event_version where change_set = @r)
               and exists (select 1 from mem.evidence e where e.statement = s.id and e.kind = 'operator_statement')
            """, ("r", rev));
        Assert.Equal(3, rows);
        // the open predicate route: no vocabulary row was added
        Assert.Equal(0, await w.L.Scalar<long>("select count(*) from mem.predicate_def where name = 'about'"));

        // a re-send with one more link adds only that link; an identical re-send adds nothing
        var more = await w.L.Remember(Batch("about-2", Event("ev_a1", "2026-11-10", A(w.Ada), A(w.Thread, w.Goal, w.Bo, w.Thread2))));
        Assert.Equal("created", more["results"]![0]!["action"]!.GetValue<string>());
        Assert.Single(more["results"]![0]!["about"]!.AsArray());
        Assert.Equal(4, more["results"]![0]!["abouts"]!.AsArray().Count);
        Assert.Empty(more["results"]![0]!["entities"]!.AsArray());
        var same = await w.L.Remember(Batch("about-3", Event("ev_a1", "2026-11-10", A(w.Ada), A(w.Thread))));
        Assert.Equal("exists", same["results"]![0]!["action"]!.GetValue<string>());
        Assert.Equal(4, await w.L.Scalar<long>("select count(*) from mem.statement where predicate = 'about'"));
    }

    [MemFact]
    public async Task About_refuses_an_event_an_unknown_entity_a_mention_and_a_link_without_evidence()
    {
        await using var w = await World.CreateAsync();
        var first = await w.L.Remember(Batch("about-r0", Event("ev_r0", "2026-11-10", A(w.Ada), A())));
        var ev = first["results"]![0]!["event"]!.GetValue<string>();

        var self = await Assert.ThrowsAsync<V2Exception>(() => w.L.Remember(Batch("about-r1", Event("ev_r1", "2026-11-11", A(w.Ada), A(ev)))));
        Assert.Equal((400, "about_event"), (self.Status, self.Code));
        var unknown = await Assert.ThrowsAsync<V2Exception>(() => w.L.Remember(Batch("about-r2", Event("ev_r2", "2026-11-11", A(), A("e_" + new string('0', 31) + "1")))));
        Assert.Equal((400, "unknown_entity"), (unknown.Status, unknown.Code));
        var mention = await Assert.ThrowsAsync<V2Exception>(() => w.L.Remember(Batch("about-r3",
            Event("ev_r3", "2026-11-11", A(), new JsonArray(new JsonObject { ["mention"] = new JsonObject { ["text"] = "Somebody" } })))));
        Assert.Equal((400, "invalid_field"), (mention.Status, mention.Code));
        var noEvidence = await Assert.ThrowsAsync<V2Exception>(() => w.L.Remember(Batch("about-r4", Event("ev_r4", "2026-11-11", A(), A(w.Thread), new JsonArray()))));
        Assert.Equal((400, "evidence_required"), (noEvidence.Status, noEvidence.Code));
        var relate = await Assert.ThrowsAsync<V2Exception>(() => w.L.Remember(Batch("about-r5", new JsonObject
        {
            ["op"] = "relate", ["subject"] = ev, ["predicate"] = "about", ["object"] = ev, ["basis"] = "declared", ["evidence"] = new JsonArray(Said.DeepClone()),
        })));
        Assert.Equal((400, "about_event"), (relate.Status, relate.Code));
        Assert.Equal(first["revision"]!.GetValue<long>(), await w.L.Scalar<long>("select revision from mem.ledger_head"));   // nothing written by a refused batch
        Assert.Equal(0, await w.L.Scalar<long>("select count(*) from mem.statement where predicate = 'about'"));
    }

    // ── 15.2: reading ───────────────────────────────────────────────────────────────────────────

    [MemFact]
    public async Task EventsAsync_returns_events_taken_part_in_or_about_the_entity_through_the_closure()
    {
        await using var w = await World.CreateAsync();
        var a = await w.L.Remember(Batch("about-e1", Event("ev_e1", "2026-11-10", A(w.Ada), A(w.Thread, w.Bo))));
        var b = await w.L.Remember(Batch("about-e2", Event("ev_e2", "2026-11-12", A(w.Bo), A(w.Goal))));
        var e1 = a["results"]![0]!["event"]!.GetValue<string>();
        var e2 = b["results"]![0]!["event"]!.GetValue<string>();

        Assert.Equal([e1], await w.EventIds(w.Thread));
        Assert.Equal([e2], await w.EventIds(w.Goal));
        Assert.Equal([e1], await w.EventIds(w.Ada));
        Assert.Equal([e2, e1], await w.EventIds(w.Bo));               // took part in e2, e1 is about Bo
        Assert.Empty(await w.EventIds(w.Cy));
        Assert.Equal([e2, e1], await w.EventIds(null));

        // the old meaning of a person filter: participation only
        Assert.Equal([e2], (await w.M.EventsFilteredAsync(w.Bo, null, From, To, null, null, 100, true, default)).Select(e => e.EventId).ToArray());
        Assert.Equal([e2], (await w.M.EventsFilteredAsync(w.Bo, w.Goal, From, To, null, null, 100, true, default)).Select(e => e.EventId).ToArray());
        Assert.Empty(await w.M.EventsFilteredAsync(w.Ada, w.Goal, From, To, null, null, 100, true, default));

        var row = (await w.Events(w.Thread)).Single();
        Assert.Equal(new[] { w.Bo, w.Thread }.Order(StringComparer.Ordinal), row.AboutRefs);
        Assert.Equal([w.Ada], row.PeopleRefs);
        Assert.Equal("ev_e1", row.LegacyKey);

        // the closure: Thread2 merged into Thread answers Thread's events, both ways
        var merge = await w.L.Remember(Batch("about-merge", new JsonObject { ["op"] = "merge", ["a"] = w.Thread, ["b"] = w.Thread2, ["evidence"] = new JsonArray(Said.DeepClone()) }));
        Assert.Equal("committed", merge["status"]!.GetValue<string>());
        Assert.Equal([e1], await w.EventIds(w.Thread2));
        var c = await w.L.Remember(Batch("about-e3", Event("ev_e3", "2026-11-14", A(), A(w.Thread2))));
        var e3 = c["results"]![0]!["event"]!.GetValue<string>();
        Assert.Equal([e3, e1], await w.EventIds(w.Thread));

        // recall counts them in events
        var rec = await w.M.RecallAsync(new JsonObject { ["entities"] = new JsonArray(w.Thread) }, default);
        Assert.Equal(2, rec["entities"]![0]!["events"]!["total"]!.GetValue<int>());
        Assert.Equal([e3, e1], rec["entities"]![0]!["events"]!["recent"]!.AsArray().Select(x => x!["event"]!.GetValue<string>()).ToArray());
        var bo = await w.M.RecallAsync(new JsonObject { ["entities"] = new JsonArray(w.Bo) }, default);
        Assert.Equal(2, bo["entities"]![0]!["events"]!["total"]!.GetValue<int>());
        var cy = await w.M.RecallAsync(new JsonObject { ["entities"] = new JsonArray(w.Cy) }, default);
        Assert.Equal(0, cy["entities"]![0]!["events"]!["total"]!.GetValue<int>());
        // LastSeen stays "took part" (9.1): Thread never took part in anything
        Assert.Null(await w.M.LastSeenAsync(w.Thread, default));
    }

    [MemFact]
    public async Task A_retracted_a_proposed_and_an_undone_link_no_longer_counts()
    {
        await using var w = await World.CreateAsync();
        var a = await w.L.Remember(Batch("about-x1", Event("ev_x1", "2026-11-10", A(), A(w.Thread, w.Goal))));
        var e1 = a["results"]![0]!["event"]!.GetValue<string>();
        var links = a["results"]![0]!["about"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        var toGoal = (await w.L.Scalar<Guid>("select id from mem.statement where predicate = 'about' and value_entity = @g", ("g", Guid.Parse(w.Goal[2..])))).ToString("N");
        Assert.Contains("s_" + toGoal, links);

        // a range retraction that covers the event's day removes the link; one that does not leaves it
        var outside = await w.L.Remember(Batch("about-x2", new JsonObject
        {
            ["op"] = "retract", ["target"] = "s_" + toGoal, ["range"] = new JsonObject { ["from"] = "2026-12-01", ["to"] = null }, ["reason"] = "invented",
            ["evidence"] = new JsonArray(Said.DeepClone()),
        }));
        Assert.Equal("committed", outside["status"]!.GetValue<string>());
        Assert.Equal([e1], await w.EventIds(w.Goal));
        var whole = await w.L.Remember(Batch("about-x3", new JsonObject
        {
            ["op"] = "retract", ["target"] = "s_" + toGoal, ["range"] = "whole", ["reason"] = "invented", ["evidence"] = new JsonArray(Said.DeepClone()),
        }));
        var wholeRev = whole["revision"]!.GetValue<long>();
        Assert.Empty(await w.EventIds(w.Goal));
        Assert.Equal([w.Thread], (await w.Events(w.Thread)).Single().AboutRefs);
        var rec = await w.M.RecallAsync(new JsonObject { ["entities"] = new JsonArray(w.Goal) }, default);
        Assert.Equal(0, rec["entities"]![0]!["events"]!["total"]!.GetValue<int>());

        // undo of the whole retraction restores the link
        var undo = await w.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-x4", ["evidence"] = new JsonArray(Said.DeepClone()),
            ["operations"] = new JsonArray(new JsonObject { ["op"] = "undo", ["change_set"] = wholeRev }),
        });
        Assert.Equal("committed", undo["status"]!.GetValue<string>());
        Assert.Equal([e1], await w.EventIds(w.Goal));

        // a link that only an agent inferred stays proposed and does not count
        var premise = links[0];
        var inferred = await w.L.Remember(Batch("about-x5", Event("ev_x5", "2026-11-11", A(), A(w.Cy),
            new JsonArray(new JsonObject { ["kind"] = "agent_inference", ["premises"] = new JsonArray(premise), ["rationale"] = "invented" }))));
        Assert.Equal("committed", inferred["status"]!.GetValue<string>());
        Assert.Equal("proposed", await w.L.Scalar<string>("select v.state from mem.review v join mem.statement s on s.id = v.statement where s.predicate = 'about' and s.value_entity = @c",
            ("c", Guid.Parse(w.Cy[2..]))));
        Assert.Empty(await w.EventIds(w.Cy));

        // undo of the change-set that wrote the event and its links: they stop counting, the event entity stays
        var undoEvent = await w.L.Remember(new JsonObject
        {
            ["idempotency_key"] = "about-x6", ["evidence"] = new JsonArray(Said.DeepClone()), ["acknowledge_dependents"] = new JsonArray(),
            ["operations"] = new JsonArray(new JsonObject { ["op"] = "undo", ["change_set"] = a["revision"]!.GetValue<long>() }),
        });
        if (undoEvent["status"]!.GetValue<string>() == "confirmation_required")
        {
            var deps = new JsonArray(undoEvent["requests"]![0]!["dependents"]!.AsArray().Select(d => (JsonNode)d!["revision"]!.GetValue<long>()).Distinct().ToArray());
            var limits = new JsonArray(undoEvent["requests"]![0]!["overlaps"]?.AsArray().Select(o => (JsonNode)new JsonObject
                { ["retraction"] = o!["retraction"]!.GetValue<string>(), ["range"] = o["range"]!.DeepClone() }).ToArray() ?? []);
            undoEvent = await w.L.Remember(new JsonObject
            {
                ["idempotency_key"] = "about-x7", ["evidence"] = new JsonArray(Said.DeepClone()), ["acknowledge_dependents"] = deps,
                ["operations"] = new JsonArray(new JsonObject { ["op"] = "undo", ["change_set"] = a["revision"]!.GetValue<long>(), ["restore_limits"] = limits }),
            });
        }
        Assert.Equal("committed", undoEvent["status"]!.GetValue<string>());
        Assert.Empty(await w.EventIds(w.Thread));
        Assert.Empty(await w.EventIds(w.Goal));
    }

    // ── equivalence with mem.events_of for participation ────────────────────────────────────────

    [MemFact]
    public async Task The_participant_filter_agrees_with_mem_events_of_on_the_seed_and_on_mentions_and_merges()
    {
        await using var l = await TestLayer.CreateAsync();
        await l.LoadSeedAsync();
        // a mention that projects to a person, and a range-retracted participation
        var people = new List<Guid>();
        await using (var c = await l.OpenAsync())
        await using (var cmd = new Npgsql.NpgsqlCommand("select id from mem.entity where kind = 'person' order by id", c))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) people.Add(r.GetGuid(0));
        Assert.NotEmpty(people);
        var p0 = Wire.Id(Wire.Entity, people[0]);
        var ev = await l.Remember(Batch("eq-1",
            Event("ev_eq1", "2026-10-01", new JsonArray(p0, new JsonObject { ["text"] = "Invented Person", ["ref"] = "$m1" }), A()),
            Event("ev_eq2", "2026-10-02", A(p0), A())));
        var mention = ev["results"]![0]!["mentions"]!.AsArray()[0]!.GetValue<string>();
        await l.Remember(Batch("eq-2", new JsonObject
        {
            ["op"] = "relate", ["subject"] = mention, ["predicate"] = "refers_to", ["object"] = p0, ["basis"] = "declared", ["evidence"] = new JsonArray(Said.DeepClone()),
        }));
        var part2 = ev["results"]![1]!["participants"]!.AsArray()[0]!.GetValue<string>();
        await l.Remember(Batch("eq-3", new JsonObject
        {
            ["op"] = "retract", ["target"] = part2, ["range"] = new JsonObject { ["from"] = "2026-10-02", ["to"] = "2026-10-03" }, ["reason"] = "invented",
            ["evidence"] = new JsonArray(Said.DeepClone()),
        }));

        var from = new DateTime(1, 1, 1); var to = new DateTime(9999, 12, 31);
        foreach (var p in people)
        {
            var sql = new List<string>();
            await using (var c = await l.OpenAsync())
            await using (var cmd = new Npgsql.NpgsqlCommand("select event from mem.events_of(@p, date '0001-01-01', date '9999-12-31', mem.head()) where occurred_prec <> 'unknown' order by occurred_at, event", c))
            {
                cmd.Parameters.AddWithValue("p", p);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync()) sql.Add(Wire.Id(Wire.Entity, r.GetGuid(0)));
            }
            var mine = (await l.Memory.EventsFilteredAsync(Wire.Id(Wire.Entity, p), null, from, to, null, null, 10000, false, default)).Select(e => e.EventId).ToList();
            Assert.Equal(sql.Distinct(), mine);   // events_of has one row per participation (direct and through a mention); the events are distinct
        }
        // the participants of each returned event agree with mem.participants_at
        foreach (var row in await l.Memory.EventsAsync(null, from, to, null, null, 10000, false, default))
        {
            var expected = new List<string>();
            await using var c = await l.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand("select coalesce('e_' || replace(subject::text, '-', ''), 'm_' || replace(subject_mention::text, '-', '')) from mem.participants_at(@e, mem.head())", c);
            cmd.Parameters.AddWithValue("e", Guid.Parse(row.EventId[2..]));
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) expected.Add(r.GetString(0));
            Assert.Equal(expected.Distinct().Order(StringComparer.Ordinal), row.PeopleRefs.Order(StringComparer.Ordinal));
        }
        // the mention projected to p0 counts for p0 once (ev_eq1), and the participation retracted on its own day does not (ev_eq2)
        Assert.Equal(["ev_eq1"], (await l.Memory.EventsAsync(p0, new DateTime(2026, 10, 1), new DateTime(2026, 10, 3), null, null, 100, false, default)).Select(e => e.LegacyKey!).ToArray());
    }

    // ── section 11: the history export stays lossless ───────────────────────────────────────────

    [MemFact]
    public async Task The_history_export_round_trips_about_links_byte_identical_and_reads_agree()
    {
        await using var w = await World.CreateAsync();
        await w.L.Remember(Batch("rt-1", Event("ev_rt1", "2026-11-10", A(w.Ada), A(w.Thread, w.Bo))));
        var two = await w.L.Remember(Batch("rt-2", Event("ev_rt2", "2026-11-12", A(w.Bo), A(w.Goal))));
        var toGoal = two["results"]![0]!["about"]!.AsArray()[0]!.GetValue<string>();
        await w.L.Remember(Batch("rt-3", new JsonObject
        {
            ["op"] = "retract", ["target"] = toGoal, ["range"] = "whole", ["reason"] = "invented", ["evidence"] = new JsonArray(Said.DeepClone()),
        }));
        var first = await HistoryTests.ExportString(w.L);
        Assert.Contains("\"predicate\":\"about\"", first);

        await using var b = await TestLayer.CreateAsync();
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(first))) await b.History.ImportAsync(ms, default);
        var second = await HistoryTests.ExportString(b);
        Assert.Equal(first, second);

        foreach (var e in new[] { w.Ada, w.Bo, w.Cy, w.Thread, w.Thread2, w.Goal })
        {
            var x = await w.M.EventsAsync(e, From, To, null, null, 100, true, default);
            var y = await b.Memory.EventsAsync(e, From, To, null, null, 100, true, default);
            Assert.Equal(x.Select(r => (r.EventId, string.Join(",", r.AboutRefs), string.Join(",", r.PeopleRefs))), y.Select(r => (r.EventId, string.Join(",", r.AboutRefs), string.Join(",", r.PeopleRefs))));
            var rx = await w.M.RecallAsync(new JsonObject { ["entities"] = new JsonArray(e) }, default);
            var ry = await b.Memory.RecallAsync(new JsonObject { ["entities"] = new JsonArray(e) }, default);
            Assert.Equal(rx["entities"]![0]!["events"]!.ToJsonString(), ry["entities"]![0]!["events"]!.ToJsonString());
        }
        Assert.Empty(await b.Memory.EventsAsync(w.Goal, From, To, null, null, 100, true, default));
    }

    // ── review round 1 ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Before 15.1 nothing stopped an <c>about</c> from one event to another (an open predicate). Such a row, carried in by a history import (built here
    /// from an export of invented data, then one value edited and the footer recomputed), never surfaces: not as a match, not in <c>AboutRefs</c>, not in recall.
    /// </summary>
    [MemFact]
    public async Task An_old_about_to_an_event_from_a_pre_change_history_never_surfaces()
    {
        await using var w = await World.CreateAsync();
        var b = await w.L.Remember(Batch("old-b", Event("ev_old_b", "2026-11-09", A(w.Ada), A())));
        var evB = b["results"]![0]!["event"]!.GetValue<string>();
        var a = await w.L.Remember(Batch("old-a", Event("ev_old_a", "2026-11-10", A(w.Ada), A(w.Thread))));
        var evA = a["results"]![0]!["event"]!.GetValue<string>();
        var export = await HistoryTests.ExportString(w.L);

        var lines = export.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var at = lines.FindIndex(x => x.Contains("\"predicate\":\"about\"", StringComparison.Ordinal));
        Assert.True(at > 0);
        lines[at] = lines[at].Replace("\"value_entity\":\"" + w.Thread + "\"", "\"value_entity\":\"" + evB + "\"", StringComparison.Ordinal);
        Assert.Contains(evB, lines[at]);
        var body = lines.Take(lines.Count - 1).Select(x => x + "\n").ToList();
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(body)))).ToLowerInvariant();
        var footer = JsonNode.Parse(lines[^1])!.AsObject();
        footer["sha256"] = sha;
        var edited = string.Concat(body) + footer.ToJsonString() + "\n";

        await using var old = await TestLayer.CreateAsync();
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(edited))) await old.History.ImportAsync(ms, default);
        Assert.Equal(1, await old.Scalar<long>("select count(*) from mem.statement s join mem.entity e on e.id = s.value_entity where s.predicate = 'about' and e.kind = 'event'"));

        Assert.Empty(await old.Memory.EventsAsync(evB, From, To, null, null, 100, true, default));
        Assert.Empty((await old.Memory.EventsAsync(null, From, To, null, null, 100, true, default)).Single(e => e.EventId == evA).AboutRefs);
        var rec = await old.Memory.RecallAsync(new JsonObject { ["entities"] = new JsonArray(evB) }, default);
        Assert.Equal(0, rec["entities"]![0]!["events"]!["total"]!.GetValue<int>());
        Assert.Empty(await old.Memory.EventsAsync(w.Thread, From, To, null, null, 100, true, default));
    }

    /// <summary>An <see cref="IMemory"/> written before 15.3 (it implements only the older members) keeps working for the participant filter.</summary>
    [MemFact]
    public async Task A_pre_change_IMemory_implementation_answers_the_new_members_through_their_defaults()
    {
        await using var w = await World.CreateAsync();
        var e1 = (await w.L.Remember(Batch("legacy-1", Event("ev_lg1", "2026-11-10", A(w.Ada, w.Bo), A()))))["results"]![0]!["event"]!.GetValue<string>();
        var e2 = (await w.L.Remember(Batch("legacy-2", Event("ev_lg2", "2026-11-11", A(w.Ada), A()))))["results"]![0]!["event"]!.GetValue<string>();
        IMemory legacy = new PreChangeMemory(w.M);
        Assert.Equal([e2, e1], (await legacy.EventsFilteredAsync(w.Ada, null, From, To, null, null, 10, true, default)).Select(e => e.EventId).ToArray());
        Assert.Equal([e1], (await legacy.EventsFilteredAsync(w.Ada, w.Bo, From, To, null, null, 10, true, default)).Select(e => e.EventId).ToArray());
    }

    private sealed class PreChangeMemory(IMemory inner) : IMemory
    {
        public Task<JsonObject> RememberAsync(JsonObject request, WriteContext ctx, CancellationToken ct) => inner.RememberAsync(request, ctx, ct);
        public Task<JsonObject> ResolveAsync(JsonObject request, CancellationToken ct) => inner.ResolveAsync(request, ct);
        public Task<JsonObject> RecallAsync(JsonObject request, CancellationToken ct) => inner.RecallAsync(request, ct);
        public Task<JsonObject> ExplainAsync(JsonObject request, CancellationToken ct) => inner.ExplainAsync(request, ct);
        public Task<string?> RefToEntityAsync(string reference, CancellationToken ct) => inner.RefToEntityAsync(reference, ct);
        public Task<string> EntityRefForOutputAsync(string entityId, CancellationToken ct) => inner.EntityRefForOutputAsync(entityId, ct);
        public Task<DateOnly?> LastSeenAsync(string entityId, CancellationToken ct) => inner.LastSeenAsync(entityId, ct);
        // a pre-change EventsAsync is participation only
        public Task<IReadOnlyList<EventRow>> EventsAsync(string? entityId, DateTime from, DateTime to, string? kind, string? q, int limit, bool descending, CancellationToken ct) =>
            inner.EventsFilteredAsync(entityId, null, from, to, kind, q, limit, descending, ct);
        public Task<ImportBaseline> BaselineAsync(string scope, DateOnly observedOn, CancellationToken ct) => inner.BaselineAsync(scope, observedOn, ct);
        public Task<long> HeadAsync(CancellationToken ct) => inner.HeadAsync(ct);
        public Task<JsonObject?> TryReplayAsync(string idempotencyKey, CancellationToken ct) => inner.TryReplayAsync(idempotencyKey, ct);
        public Task<IReadOnlyList<NameMatch>> FindByNormNameAsync(string normName, string kind, CancellationToken ct) => inner.FindByNormNameAsync(normName, kind, ct);
        public Task<IReadOnlyList<string>> ListEntityIdsAsync(string kind, CancellationToken ct) => inner.ListEntityIdsAsync(kind, ct);
        public Task<IReadOnlyDictionary<string, string>> EvidenceRefsAsync(IReadOnlyList<string> evidenceIds, long revision, CancellationToken ct) => inner.EvidenceRefsAsync(evidenceIds, revision, ct);
    }
}

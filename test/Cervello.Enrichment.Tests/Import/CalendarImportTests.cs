using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.MemoryImport;
using Cervello.Enrichment.Tests.Memory;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Xunit;
using Xunit.Abstractions;

namespace Cervello.Enrichment.Tests.Import;

/// <summary>
/// <c>POST /v3/import/calendar</c> against the REAL layer on a real PostgreSQL 17 (<c>CERVELLO_MEM_TEST_CONNECTION</c>; skipped with a message
/// without it). Invented names and example.org addresses only. The validation tests need no database.
/// </summary>
public sealed class CalendarImportTests(ITestOutputHelper output)
{
    private const string OperatorEmail = "olivia.operator@example.org";

    // ── fixtures ────────────────────────────────────────────────────────────────────────────────

    private static JsonObject P(string name, string? email, string type = "required", string response = "none") =>
        new() { ["name"] = name, ["email"] = email, ["type"] = type, ["response"] = response };

    private static JsonObject Ev(string key, string start, string end, string title, string my, JsonObject organizer, int? count = null, bool allDay = false,
        bool cancelled = false, string? location = null, params JsonObject[] attendees) => new()
    {
        ["key"] = key, ["start"] = start, ["end"] = end, ["all_day"] = allDay, ["title"] = title, ["cancelled"] = cancelled, ["private"] = false,
        ["my_response"] = my, ["organizer"] = new JsonObject { ["name"] = organizer["name"]!.DeepClone(), ["email"] = organizer["email"]!.DeepClone() },
        ["location"] = location, ["series"] = "single", ["attendee_count"] = count ?? attendees.Length,
        ["attendees"] = new JsonArray(attendees.Select(a => (JsonNode)a.DeepClone()).ToArray()),
    };

    private static string Doc(string generated, params JsonObject[] events) => new JsonObject
    {
        ["format"] = "cervello-calendar/1", ["source"] = "exchange", ["time_zone"] = "Europe/Berlin", ["generated_at"] = generated,
        ["events"] = new JsonArray(events.Select(e => (JsonNode)e.DeepClone()).ToArray()),
    }.ToJsonString();

    private static readonly JsonObject Ada = P("Ada Tester", "ada.tester@example.org");
    private static readonly JsonObject Olivia = P("Olivia Operator", OperatorEmail);

    private const string K1 = "aaaaaaaaaaaaaaaaaaa1", K2 = "aaaaaaaaaaaaaaaaaaa2", K3 = "aaaaaaaaaaaaaaaaaaa3", K4 = "aaaaaaaaaaaaaaaaaaa4",
        K5 = "aaaaaaaaaaaaaaaaaaa5", K6 = "aaaaaaaaaaaaaaaaaaa6", K7 = "aaaaaaaaaaaaaaaaaaa7";

    private static JsonObject Weekly(string title = "Weekly sync", string cyResponse = "accepted") => Ev(K1, "2025-01-06T10:00", "2025-01-06T11:00", title, "accepted", Ada, null, false, false, "Room A",
        Ada, Olivia, P("Bo Example", "bo.example@example.org", "optional", "declined"), P(null!, "room-10-037@example.org", "resource", "accepted"),
        P("Cy Invented", "cy.invented@example.org", "required", cyResponse));

    private static JsonObject Cancelled() => Ev(K2, "2025-01-07T14:00", "2025-01-07T15:00", "Planning", "notResponded", Ada, 1, false, true, null, P("Dee Sample", "dee.sample@example.org"));
    private static JsonObject Future() => Ev(K3, "2026-12-10T09:00", "2026-12-10T10:00", "Future review", "accepted", Ada, 2, false, false, null, Ada, Olivia);
    private static JsonObject AllHands() => Ev(K4, "2025-02-03T09:00", "2025-02-03T10:00", "All hands", "accepted", P("Dee Sample", "dee.sample@example.org"), 120);
    private static JsonObject Offsite() => Ev(K5, "2025-11-18", "2025-11-20", "Offsite", "organizer", Olivia, 3, true, false, null,
        P("Eli Fictional", "eli.fictional@example.org"), P("Fay Madeup", "fay.madeup@example.org"), Olivia);
    private static JsonObject Chat() => Ev(K6, "2025-12-04T18:30", "2025-12-05T02:00", "Optional chat", "tentativelyAccepted", P("Gus Nonesuch", "gus.nonesuch@example.org"), null, false, false, null,
        P("Gus Nonesuch", "gus.nonesuch@example.org"), P("Olivia Operator", OperatorEmail, "optional"), P("Hal Imaginary", "hal.imaginary@example.org", "required", "tentativelyAccepted"), P(null!, "no.name@example.org"));
    private static JsonObject Extra() => Ev(K7, "2025-03-04T08:00", "2025-03-04T09:00", "New workshop", "accepted", Ada, null, false, false, null, Ada, Olivia, P("Ivy Imaginary", "ivy.imaginary@example.org"));

    private static string First() => Doc("2026-12-02T21:34", Weekly(), Cancelled(), Future(), AllHands(), Offsite(), Chat());

    private sealed class World : IAsyncDisposable
    {
        public TestLayer Layer = null!;
        public InMemoryRepoFiles Repo = new();
        public string Operator = "";
        public CalendarImport Cal => new(Layer.Memory, Repo, Layer.Clock);

        public static async Task<World> CreateAsync()
        {
            var w = new World { Layer = await TestLayer.CreateAsync() };
            var answer = await w.Layer.Remember(new JsonObject
            {
                ["idempotency_key"] = "operator-entity-0001", ["confirm"] = true,
                ["operations"] = new JsonArray(new JsonObject
                {
                    ["op"] = "assert", ["subject"] = new JsonObject { ["new"] = new JsonObject { ["kind"] = "person", ["name"] = "Olivia Operator", ["provisional"] = false } },
                    ["predicate"] = "self", ["value"] = new JsonObject { ["none"] = true }, ["basis"] = "declared",
                    ["evidence"] = new JsonArray(new JsonObject { ["kind"] = "operator_statement", ["wording"] = "this is me", ["said_at"] = "2026-12-02" }),
                }),
            });
            w.Operator = answer["results"]![0]!["entities"]![0]!.GetValue<string>();
            return w;
        }

        public void Seed(string path, string json) => Repo.Seed(path, json);

        public Task<JsonObject> Run(string importKey, string path, bool complete = false, bool dry = false, int? max = null, string? until = null, bool withOperator = true, string? sha = null)
        {
            var rq = new JsonObject { ["import_key"] = importKey, ["repo_path"] = path, ["complete"] = complete, ["dry_run"] = dry };
            if (max is not null) rq["max_attendees"] = max;
            if (until is not null) rq["until"] = until;
            if (sha is not null) rq["expected_sha256"] = sha;
            if (withOperator) rq["operator"] = new JsonObject { ["email"] = OperatorEmail, ["entity"] = Operator };
            return Cal.RunAsync(ImportRig.El(rq), default);
        }

        public Task<long> Count(string sql, params (string, object?)[] args) => Layer.Scalar<long>(sql, args);
        public Task<long> Live(string predicate) =>
            Count("select count(*) from mem.statement_state(mem.head()) where predicate = @p and not coalesce(whole_retracted, false)", ("p", predicate));
        public Task<long> Head() => Count("select revision from mem.ledger_head");

        public ValueTask DisposeAsync() => Layer.DisposeAsync();
    }

    // ── (1) the first import ────────────────────────────────────────────────────────────────────

    [MemFact]
    public async Task A_first_import_makes_events_people_invitations_and_the_operators_participation()
    {
        await using var w = await World.CreateAsync();
        w.Seed("calendar/exchange.json", First());
        var res = await w.Run("calendar-import-1", "calendar/exchange.json", until: "2026-12-02");

        Assert.Equal("committed", res["status"]!.GetValue<string>());
        Assert.Equal("calendar:exchange", res["import"]!["scope"]!.GetValue<string>());
        Assert.Equal("2026-12-02", res["import"]!["observed_on"]!.GetValue<string>());
        Assert.StartsWith("i_", res["import"]!["import"]!.GetValue<string>());
        Assert.Equal(4, res["events"]!["imported"]!.GetValue<int>());
        Assert.Equal(1, res["events"]!["skipped_cancelled"]!.GetValue<int>());
        Assert.Equal(1, res["events"]!["skipped_future"]!.GetValue<int>());
        Assert.Equal(1, res["events"]!["without_attendee_list"]!.GetValue<int>());                  // All hands: 120 invited
        Assert.Equal(4, res["import"]!["source_diff"]!["added"]!.GetValue<int>());
        Assert.Equal(8, res["people"]!["created"]!.GetValue<int>());                                  // Ada, Bo, Cy, Dee, Eli, Fay, Gus, Hal
        Assert.Equal(0, res["people"]!["existing"]!.GetValue<int>());

        // events: kind meeting, one entity each, keyed by source|key
        Assert.Equal(4, await w.Count("select count(*) from mem.event_version where not void and kind = 'meeting'"));
        Assert.Equal(4, await w.Count("select count(*) from mem.entity_key where namespace = 'calendar'"));
        Assert.Equal(1, await w.Count("select count(*) from mem.entity_key where namespace = 'calendar' and key = @k", ("k", "exchange|" + K1)));
        Assert.Equal(1, await w.Count("select count(*) from mem.event_version where summary = '10:00–11:00 · organizer Ada Tester · 5 invited · Room A'"));
        Assert.Equal(1, await w.Count("select count(*) from mem.event_version where occurred_prec = 'day' and title = 'Offsite' and summary like 'all day until 2025-11-20%'"));
        Assert.Equal(1, await w.Count("select count(*) from mem.event_version where summary like '18:30–02:00 (+1 day)%'"));

        // people: one per address, provisional, with a name and an address; the operator, the resource, the nameless row never
        Assert.Equal(8, await w.Count("select count(*) from mem.entity_key where namespace = 'email'"));
        Assert.Equal(8, await w.Count("select count(*) from mem.entity e join mem.entity_key k on k.entity = e.id and k.namespace = 'email' where e.kind = 'person' and e.created_provisional"));
        Assert.Equal(0, await w.Count("select count(*) from mem.entity_key where namespace = 'email' and (key like 'room-%' or key like 'no.name%' or key = @o)", ("o", OperatorEmail)));
        Assert.Equal(8, await w.Live("email"));

        // invitations: not the declined, not the operator's accepted meetings, not the 120-invited event
        Assert.Equal(7, await w.Live("invited_to"));                       // Weekly: Ada, Cy · Offsite: Eli, Fay · Chat: Gus, Hal, operator (tentative)
        Assert.Equal(0, await w.Count("select count(*) from mem.statement s join mem.entity_key k on k.entity = s.subject_entity and k.namespace = 'email' and k.key = 'bo.example@example.org' where s.predicate = 'invited_to'"));
        Assert.Equal(2, await w.Count("select count(*) from mem.statement where predicate = 'invited_to' and qualifiers->>'type' = 'organizer'"));          // Ada (Weekly) and Gus (Chat)
        var chat = await w.Count("select count(*) from mem.statement where predicate = 'invited_to' and subject_entity = @o::uuid and qualifiers->>'response' = 'tentativelyAccepted' and qualifiers->>'type' = 'optional'",
            ("o", Guid.Parse(w.Operator[2..])));
        Assert.Equal(1, chat);
        Assert.Equal(7, await w.Count("select count(*) from mem.statement where predicate = 'invited_to' and basis = 'observed' and vf_prec = 'day' and vt_prec = 'day' and vf_lo = vt_lo and scope_key = 'calendar:exchange'"));
        // the operator accepted three meetings (and organises one): participated_in, the core predicate, the event's own day
        Assert.Equal(3, await w.Count("select count(*) from mem.statement where predicate = 'participated_in' and subject_entity = @o::uuid and vf_prec = 'day'", ("o", Guid.Parse(w.Operator[2..]))));
        Assert.Equal(3, await w.Live("participated_in"));
        // an invitation never says participated
        Assert.Equal(0, await w.Count("select count(*) from mem.statement s where s.predicate = 'participated_in' and s.subject_entity <> @o::uuid", ("o", Guid.Parse(w.Operator[2..]))));
        // the import is one change-set of the calendar kind, its records are the events
        Assert.Equal(1, await w.Count("select count(*) from mem.import where kind = 'calendar' and scope = 'calendar:exchange' and not complete"));
        Assert.Equal(4, await w.Count("select count(*) from mem.source_record where record_key like 'exchange|%'"));
        // only proposals of identity: none here, and nothing accepted
        Assert.Equal(0, await w.Count("select count(*) from mem.statement where predicate = 'same_as'"));
    }

    // ── (2) idempotency ─────────────────────────────────────────────────────────────────────────

    [MemFact]
    public async Task The_same_import_key_replays_and_a_new_key_on_the_same_file_writes_nothing_new()
    {
        await using var w = await World.CreateAsync();
        w.Seed("calendar/exchange.json", First());
        await w.Run("calendar-import-1", "calendar/exchange.json", until: "2026-12-02");
        var head = await w.Head();

        var again = await w.Run("calendar-import-1", "calendar/exchange.json", until: "2026-12-02");
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(head, await w.Head());

        var other = await w.Run("calendar-import-2", "calendar/exchange.json", until: "2026-12-02");
        Assert.Equal("unchanged", other["status"]!.GetValue<string>());
        Assert.Equal(4, other["import"]!["source_diff"]!["unchanged"]!.GetValue<int>());
        Assert.Equal(0, other["import"]!["source_diff"]!["added"]!.GetValue<int>());
        Assert.Equal(0, other["import"]!["source_diff"]!["changed"]!.GetValue<int>());
        Assert.Equal(0, other["people"]!["created"]!.GetValue<int>());
        Assert.Equal(head, await w.Head());
        Assert.Equal(1, await w.Count("select count(*) from mem.import where kind = 'calendar'"));
    }

    // ── (3) a second file: one removed, one changed, one added ─────────────────────────────────

    [MemFact]
    public async Task A_second_file_adds_changes_and_only_with_complete_withdraws()
    {
        await using var w = await World.CreateAsync();
        w.Seed("calendar/1.json", First());
        await w.Run("calendar-import-1", "calendar/1.json", until: "2026-12-02");
        Assert.Equal(7, await w.Live("invited_to"));

        // Chat is gone; Weekly changed (title, Cy now declined, Ivy invited... through a new event); Extra is new
        var weekly = Weekly("Weekly sync (moved)", "declined");
        weekly["attendees"]!.AsArray().Add(P("Ivy Imaginary", "ivy.imaginary@example.org"));
        weekly["attendee_count"] = 6;
        w.Seed("calendar/2.json", Doc("2026-12-09T08:00", weekly, AllHands(), Offsite(), Extra()));
        var second = await w.Run("calendar-import-2", "calendar/2.json", until: "2026-12-09");

        Assert.Equal("committed", second["status"]!.GetValue<string>());
        var diff = second["import"]!["source_diff"]!;
        Assert.Equal(1, diff["added"]!.GetValue<int>());
        Assert.Equal(1, diff["changed"]!.GetValue<int>());
        Assert.Equal(1, diff["removed"]!.GetValue<int>());
        Assert.Equal(2, diff["unchanged"]!.GetValue<int>());
        Assert.False(second["import"]!["complete"]!.GetValue<bool>());
        Assert.Equal(1, second["people"]!["created"]!.GetValue<int>());                               // Ivy
        Assert.Equal(1, await w.Count("select count(*) from mem.event_version where title = 'Weekly sync (moved)'"));
        // Cy declined: the invitation ends; Ivy is invited; Ada's stays (one statement, not re-written)
        Assert.Equal(1, await w.Count("select count(*) from mem.retraction"));
        Assert.Equal(1, await w.Count("select count(*) from mem.statement s join mem.entity_key k on k.entity = s.subject_entity and k.key = 'ada.tester@example.org' where s.predicate = 'invited_to' and s.value_entity = (select entity from mem.entity_key where key = 'exchange|" + K1 + "')"));
        // not complete: the withdrawn event stays, its invitations too
        Assert.Equal(1, await w.Count("select count(*) from mem.event_version where title = 'Optional chat' and not void"));
        Assert.Equal(0, await w.Count("select count(*) from mem.event_version where void"));
        Assert.Equal(7 - 1 + 1 /* Ivy on Weekly */ + 1 /* Ivy on Extra */ + 1 /* Ada on Extra */ - 0, await w.Live("invited_to"));

        // the same file, declared complete: the removed event is withdrawn and its relations retracted
        w.Seed("calendar/3.json", Doc("2026-12-10T08:00", weekly, AllHands(), Offsite(), Extra()));
        var third = await w.Run("calendar-import-3", "calendar/3.json", complete: true, until: "2026-12-10");
        Assert.Equal("committed", third["status"]!.GetValue<string>());
        Assert.Equal(1, third["import"]!["source_diff"]!["removed"]!.GetValue<int>());
        Assert.Equal(0, third["import"]!["source_diff"]!["changed"]!.GetValue<int>());
        Assert.Equal(4, third["import"]!["source_diff"]!["unchanged"]!.GetValue<int>());
        Assert.True(third["import"]!["complete"]!.GetValue<bool>());
        Assert.Equal(4, third["import"]!["resolved_diff"]!["retractions_added"]!.GetValue<int>());     // Gus, Hal, the operator's invitation and the marker
        Assert.Equal(1, await w.Count("select count(*) from mem.event_version where void"));
        Assert.Equal(0, await w.Count(
            "select count(*) from mem.statement_state(mem.head()) s where s.predicate = 'invited_to' and not coalesce(s.whole_retracted, false) and s.value_entity = (select entity from mem.entity_key where key = 'exchange|" + K6 + "')"));
        // a repeat of the complete file changes nothing
        var head = await w.Head();
        Assert.Equal("unchanged", (await w.Run("calendar-import-4", "calendar/3.json", complete: true, until: "2026-12-10"))["status"]!.GetValue<string>());
        Assert.Equal(head, await w.Head());
    }

    [MemFact]
    public async Task A_change_of_the_operators_answer_replaces_the_participation_by_an_invitation()
    {
        await using var w = await World.CreateAsync();
        w.Seed("calendar/1.json", Doc("2026-12-02T21:34", Weekly()));
        await w.Run("calendar-import-1", "calendar/1.json");
        Assert.Equal(1, await w.Live("participated_in"));
        var tentative = Weekly();
        tentative["my_response"] = "tentativelyAccepted";
        w.Seed("calendar/2.json", Doc("2026-12-03T21:34", tentative));
        var res = await w.Run("calendar-import-2", "calendar/2.json");
        Assert.Equal(1, res["import"]!["source_diff"]!["changed"]!.GetValue<int>());
        Assert.Equal(0, await w.Live("participated_in"));
        Assert.Equal(3, await w.Live("invited_to"));                                                  // Ada, Cy and now the operator
    }

    [MemFact]
    public async Task A_changed_answer_or_a_moved_day_replaces_the_invitation_and_the_participation_not_the_rest()
    {
        await using var w = await World.CreateAsync();
        w.Seed("calendar/1.json", Doc("2026-12-02T21:34", Weekly()));
        await w.Run("calendar-import-1", "calendar/1.json");
        Assert.Equal(2, await w.Live("invited_to"));

        // Cy answers tentatively: that one invitation is replaced (one retraction, one new statement); Ada's is not touched
        w.Seed("calendar/2.json", Doc("2026-12-03T21:34", Weekly("Weekly sync", "tentativelyAccepted")));
        var second = await w.Run("calendar-import-2", "calendar/2.json");
        Assert.Equal(1, second["import"]!["source_diff"]!["changed"]!.GetValue<int>());
        Assert.Equal(1, second["import"]!["resolved_diff"]!["retractions_added"]!.GetValue<int>());
        Assert.Equal(2, await w.Live("invited_to"));
        Assert.Equal(1, await w.Count("select count(*) from mem.statement where predicate = 'invited_to' and qualifiers->>'response' = 'tentativelyAccepted'"));
        Assert.Equal(1, await w.Count("select count(*) from mem.retraction"));

        // the meeting moves to another day: invitations and the participation are dated again, the event keeps its entity
        var moved = Weekly("Weekly sync", "tentativelyAccepted");
        moved["start"] = "2025-01-07T10:00"; moved["end"] = "2025-01-07T11:00";
        w.Seed("calendar/3.json", Doc("2026-12-04T21:34", moved));
        var third = await w.Run("calendar-import-3", "calendar/3.json");
        Assert.Equal(1, third["import"]!["source_diff"]!["changed"]!.GetValue<int>());
        Assert.Equal(3, third["import"]!["resolved_diff"]!["retractions_added"]!.GetValue<int>());      // two invitations and the participation
        Assert.Equal(2, await w.Live("invited_to"));
        Assert.Equal(1, await w.Live("participated_in"));
        Assert.Equal(1, await w.Count("select count(*) from mem.entity_key where namespace = 'calendar'"));
        Assert.Equal(2, await w.Count("select count(*) from mem.event_version"));
        Assert.Equal(2, await w.Count("select count(*) from mem.statement where predicate = 'invited_to' and vf_lo = date '2025-01-07'"));
    }

    // ── (4) names: only proposals ───────────────────────────────────────────────────────────────

    [MemFact]
    public async Task Equal_names_propose_an_identity_link_and_accept_none()
    {
        await using var w = await World.CreateAsync();
        var seeded = await w.Layer.Remember(new JsonObject
        {
            ["idempotency_key"] = "existing-person-0001", ["confirm"] = true,
            ["operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "assert", ["subject"] = new JsonObject { ["new"] = new JsonObject { ["kind"] = "person", ["name"] = "Cy Invented", ["provisional"] = false } },
                ["predicate"] = "note", ["value"] = new JsonObject { ["text"] = "a colleague" }, ["basis"] = "declared",
                ["evidence"] = new JsonArray(new JsonObject { ["kind"] = "operator_statement", ["wording"] = "a colleague", ["said_at"] = "2026-12-02" }),
            }),
        });
        var existing = seeded["results"]![0]!["entities"]![0]!.GetValue<string>();
        w.Seed("calendar/1.json", Doc("2026-12-02T21:34", Weekly(), Chat()));
        var res = await w.Run("calendar-import-1", "calendar/1.json");

        Assert.Equal(1, res["candidate_links"]!.GetValue<int>());
        Assert.Equal(1, await w.Count("select count(*) from mem.statement where predicate = 'same_as'"));
        Assert.Equal(1, await w.Count("select count(*) from mem.statement_state(mem.head()) where predicate = 'same_as' and review = 'proposed' and certainty = 'tentative' and basis = 'inferred'"));
        Assert.Equal(0, await w.Count("select count(*) from mem.statement_state(mem.head()) where predicate = 'same_as' and review = 'accepted'"));
        Assert.Equal(1, await w.Count("select count(*) from mem.statement where predicate = 'same_as' and subject_entity = @e::uuid", ("e", Guid.Parse(existing[2..]))));
        // the existing person was not merged: two Cy entities, the new one keyed by the address
        Assert.Equal(2, await w.Count("select count(distinct subject_entity) from mem.statement where predicate = 'name' and value_norm = 'cy invented'"));

        // a later import does not propose it again
        w.Seed("calendar/2.json", Doc("2026-12-03T21:34", Weekly("Weekly sync (moved)"), Chat()));
        var again = await w.Run("calendar-import-2", "calendar/2.json");
        Assert.Equal(0, again["candidate_links"]!.GetValue<int>());
        Assert.Equal(1, await w.Count("select count(*) from mem.statement where predicate = 'same_as'"));
    }

    // ── (5) the operator never becomes an entity ────────────────────────────────────────────────

    [MemFact]
    public async Task The_operators_rows_create_no_entity_no_key_and_no_name()
    {
        await using var w = await World.CreateAsync();
        w.Seed("calendar/1.json", First());
        var personsBefore = await w.Count("select count(*) from mem.entity where kind = 'person'");
        await w.Run("calendar-import-1", "calendar/1.json", until: "2026-12-02");
        Assert.Equal(personsBefore + 8, await w.Count("select count(*) from mem.entity where kind = 'person'"));   // the operator is not counted twice
        Assert.Equal(0, await w.Count("select count(*) from mem.entity_key where key = @o", ("o", OperatorEmail)));
        Assert.Equal(1, await w.Count("select count(*) from mem.statement where predicate = 'name' and value_norm = 'olivia operator'"));
        Assert.Equal(0, await w.Count("select count(*) from mem.statement where predicate = 'email' and value_text = @o", ("o", OperatorEmail)));
        Assert.Equal(0, await w.Count("select count(*) from mem.statement where predicate = 'same_as'"));
    }

    [MemFact]
    public async Task An_unknown_operator_entity_is_a_400_and_nothing_is_written()
    {
        await using var w = await World.CreateAsync();
        w.Seed("calendar/1.json", First());
        var head = await w.Head();
        var rq = new JsonObject
        {
            ["import_key"] = "calendar-import-1", ["repo_path"] = "calendar/1.json",
            ["operator"] = new JsonObject { ["email"] = OperatorEmail, ["entity"] = "e_" + new string('0', 32) },
        };
        var ex = await Assert.ThrowsAsync<V2Exception>(() => w.Cal.RunAsync(ImportRig.El(rq), default));
        Assert.Equal("operator_not_found", ex.Code);
        Assert.Equal(head, await w.Head());
    }

    // ── (6) dry run ─────────────────────────────────────────────────────────────────────────────

    [MemFact]
    public async Task A_dry_run_writes_nothing_and_its_key_stays_free()
    {
        await using var w = await World.CreateAsync();
        w.Seed("calendar/1.json", First());
        var head = await w.Head();
        var dry = await w.Run("calendar-import-1", "calendar/1.json", dry: true, until: "2026-12-02");
        Assert.Equal("dry_run", dry["status"]!.GetValue<string>());
        Assert.Equal(4, dry["import"]!["source_diff"]!["added"]!.GetValue<int>());
        Assert.Equal(8, dry["people"]!["created"]!.GetValue<int>());
        Assert.Equal(head, await w.Head());
        Assert.Equal(0, await w.Count("select count(*) from mem.import where kind = 'calendar'"));
        Assert.Equal(0, await w.Count("select count(*) from mem.entity_key where namespace in ('calendar', 'email')"));
        var real = await w.Run("calendar-import-1", "calendar/1.json", until: "2026-12-02");
        Assert.Equal("committed", real["status"]!.GetValue<string>());
    }

    // ── (7) the timeline reads them ─────────────────────────────────────────────────────────────

    [MemFact]
    public async Task The_events_come_back_from_the_timeline_reads_and_the_operators_filter_returns_its_meetings()
    {
        await using var w = await World.CreateAsync();
        w.Seed("calendar/1.json", First());
        await w.Run("calendar-import-1", "calendar/1.json", until: "2026-12-02");

        var all = await w.Layer.Memory.EventsAsync(null, new DateTime(2025, 1, 1), new DateTime(2025, 12, 31, 23, 59, 0), "meeting", null, 50, false, default);
        Assert.Equal(4, all.Count);
        Assert.All(all, e => Assert.Equal("meeting", e.Kind));
        Assert.Equal(["Weekly sync", "All hands", "Offsite", "Optional chat"], all.Select(e => e.Title).ToArray());
        var mine = await w.Layer.Memory.EventsAsync(w.Operator, new DateTime(2025, 1, 1), new DateTime(2025, 12, 31, 23, 59, 0), "meeting", null, 50, true, default);
        Assert.Equal(["Offsite", "All hands", "Weekly sync"], mine.Select(e => e.Title).ToArray());           // accepted or organised, never merely invited
        Assert.Equal("10:00–11:00 · organizer Ada Tester · 5 invited · Room A", mine[2].Summary);

        var timeline = new TimelineService(new V2Env(w.Repo, w.Layer.Clock, null, w.Layer.Memory));
        var viaV2 = await timeline.EventsAsync(w.Operator, "2025-01-01", "2025-12-31", null, null, 50, "asc", default);
        Assert.Equal(3, viaV2["count"]!.GetValue<int>());
        Assert.All(viaV2["events"]!.AsArray(), e => Assert.Equal("meeting", e!["kind"]!.GetValue<string>()));
        Assert.Equal("Weekly sync", viaV2["events"]![0]!["title"]!.GetValue<string>());
        // an invited person's own timeline: the invitation is not a participation
        var ada = await timeline.EventsAsync(await w.Layer.Scalar<string>("select 'e_' || replace(entity::text, '-', '') from mem.entity_key where key = 'ada.tester@example.org'"),
            "2025-01-01", "2025-12-31", null, null, 50, "asc", default);
        Assert.Equal(0, ada["count"]!.GetValue<int>());
    }

    // ── (8) volume ──────────────────────────────────────────────────────────────────────────────

    [MemFact]
    public async Task H_volume_1500_events_700_people_9000_invitations_in_one_change_set()
    {
        await using var w = await World.CreateAsync();
        var events = new List<JsonObject>();
        var people = Enumerable.Range(0, 700).Select(i => P($"Person{i:D4} Testname", $"person{i:D4}@example.org")).ToList();
        for (var i = 0; i < 1500; i++)
        {
            var day = new DateTime(2025, 1, 1).AddDays(i % 330);
            var start = day.AddHours(8 + i % 9);
            var attendees = Enumerable.Range(0, 6).Select(j => people[(i * 6 + j) % 700]).DistinctBy(p => p["email"]!.GetValue<string>()).ToList();
            attendees.Add(Olivia);
            events.Add(Ev($"{i:x20}", start.ToString("yyyy-MM-ddTHH:mm"), start.AddHours(1).ToString("yyyy-MM-ddTHH:mm"), $"Meeting {i:D4}", i % 10 == 0 ? "tentativelyAccepted" : "accepted",
                attendees[0], attendees.Count, false, false, null, attendees.ToArray()));
        }
        w.Seed("calendar/big.json", Doc("2026-12-02T21:34", events.ToArray()));

        var sw = Stopwatch.StartNew();
        var res = await w.Run("calendar-volume-1", "calendar/big.json", until: "2026-12-02");
        var importTime = sw.Elapsed;
        Assert.Equal("committed", res["status"]!.GetValue<string>());
        Assert.Equal(1500, res["import"]!["source_diff"]!["added"]!.GetValue<int>());
        var invited = await w.Live("invited_to");
        output.WriteLine($"volume: {events.Count} events, {res["people"]!["created"]} people, {invited} invitations imported in {importTime.TotalSeconds:F1} s");
        Assert.Equal(700, res["people"]!["created"]!.GetValue<int>());
        Assert.InRange(invited, 9000, 12000);
        Assert.True(importTime < TimeSpan.FromMinutes(3), $"import took {importTime}");

        sw.Restart();
        var resolved = await w.Layer.Memory.ResolveAsync(new JsonObject { ["texts"] = new JsonArray("Person0042 Testname"), ["limit"] = 5 }, default);
        var resolveTime = sw.Elapsed;
        output.WriteLine($"volume: ResolveAsync right after the import answered in {resolveTime.TotalSeconds:F2} s");
        Assert.True(resolveTime < TimeSpan.FromSeconds(20), $"resolve took {resolveTime}");
        Assert.NotEmpty(resolved["results"]![0]!["candidates"]!.AsArray());

        sw.Restart();
        var again = await w.Run("calendar-volume-2", "calendar/big.json", until: "2026-12-02");
        output.WriteLine($"volume: the same file again (unchanged) in {sw.Elapsed.TotalSeconds:F1} s");
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(1500, again["import"]!["source_diff"]!["unchanged"]!.GetValue<int>());
    }

    // ── validation (no database) ────────────────────────────────────────────────────────────────

    private static (ImportRig Rig, CalendarImport Cal) Rig(string json)
    {
        var rig = new ImportRig();
        rig.Repo.Seed("calendar/x.json", json);
        return (rig, new CalendarImport(rig.Mem, rig.Repo, rig.Clock));
    }

    private static JsonElement Req(JsonObject o) => ImportRig.El(o);

    [Fact]
    public async Task A_document_that_is_not_the_contract_is_bad_calendar_doc_with_a_path_and_never_a_value()
    {
        var bad = JsonNode.Parse(Doc("2026-12-02T21:34", Weekly()))!.AsObject();
        bad["events"]![0]!["start"] = "SECRETVALUE";
        var (_, cal) = Rig(bad.ToJsonString());
        var ex = await Assert.ThrowsAsync<V2Exception>(() => cal.RunAsync(Req(new JsonObject { ["import_key"] = "calendar-import-1", ["repo_path"] = "calendar/x.json" }), default));
        Assert.Equal("bad_calendar_doc", ex.Code);
        Assert.Equal("events[0].start", ex.Details![0]!["path"]!.GetValue<string>());
        Assert.DoesNotContain("SECRETVALUE", ex.Details.ToJsonString() + ex.Message);

        foreach (var (mutate, path) in new (Action<JsonObject>, string)[]
        {
            (d => d["format"] = "cervello-calendar/2", "format"),
            (d => d["source"] = "Bad Label", "source"),
            (d => d["generated_at"] = "yesterday", "generated_at"),
            (d => d["events"] = "none", "events"),
            (d => d["events"]![0]!["key"] = "x", "events[0].key"),
            (d => d["events"]![0]!["my_response"] = "maybe", "events[0].my_response"),
            (d => d["events"]![0]!["attendees"]![0]!["type"] = "boss", "events[0].attendees[0].type"),
            (d => d["events"]!.AsArray().Add(d["events"]![0]!.DeepClone()), "events[1].key"),
        })
        {
            var doc = JsonNode.Parse(Doc("2026-12-02T21:34", Weekly()))!.AsObject();
            mutate(doc);
            var (_, c) = Rig(doc.ToJsonString());
            var e = await Assert.ThrowsAsync<V2Exception>(() => c.RunAsync(Req(new JsonObject { ["import_key"] = "calendar-import-1", ["repo_path"] = "calendar/x.json" }), default));
            Assert.Equal("bad_calendar_doc", e.Code);
            Assert.Equal(path, e.Details![0]!["path"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task A_missing_file_a_wrong_sha_and_a_disabled_source_label_are_refused()
    {
        var (_, cal) = Rig(First());
        var nf = await Assert.ThrowsAsync<V2Exception>(() => cal.RunAsync(Req(new JsonObject { ["import_key"] = "calendar-import-1", ["repo_path"] = "calendar/none.json" }), default));
        Assert.Equal("not_found", nf.Code);
        var sha = await Assert.ThrowsAsync<V2Exception>(() => cal.RunAsync(Req(new JsonObject { ["import_key"] = "calendar-import-1", ["repo_path"] = "calendar/x.json", ["expected_sha256"] = new string('a', 64) }), default));
        Assert.Equal("sha_mismatch", sha.Code);
        var unknown = await Assert.ThrowsAsync<V2Exception>(() => cal.RunAsync(Req(new JsonObject { ["import_key"] = "calendar-import-1", ["repo_path"] = "calendar/x.json", ["surprise"] = 1 }), default));
        Assert.Equal("invalid_field", unknown.Code);
        var op = await Assert.ThrowsAsync<V2Exception>(() => cal.RunAsync(Req(new JsonObject
        {
            ["import_key"] = "calendar-import-1", ["repo_path"] = "calendar/x.json", ["operator"] = new JsonObject { ["email"] = OperatorEmail, ["entity"] = "e_" + new string('1', 32) },
        }), default));
        Assert.Equal("operator_not_found", op.Code);
    }

    [Theory]
    [InlineData("exchange", true)]
    [InlineData("google-work", true)]
    [InlineData("g", true)]
    [InlineData("Exchange", false)]
    [InlineData("1abc", false)]
    [InlineData("", false)]
    public void Any_short_lower_case_label_is_a_source(string label, bool ok) => Assert.Equal(ok, CalendarDoc.SourceLabel.IsMatch(label));
}

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Xunit;

namespace Cervello.Enrichment.Tests.V2;

/// <summary>Service-level behaviour of guide, people, timeline and the repository port over the in-memory fake.</summary>
public sealed class V2ServiceTests
{
    private static JsonElement J(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement;
    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;

    private static async Task<V2Exception> Fails(Func<Task> act) => await Assert.ThrowsAsync<V2Exception>(act);

    // ── guide (6.1) ─────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("ingest")]
    [InlineData("recall")]
    [InlineData("people")]
    public async Task Guide_falls_back_to_the_built_in_text_which_is_the_repo_guide_file(string task)
    {
        var svc = new GuideService(V2Fixtures.Store());
        var res = await svc.GetAsync(task, default);
        Assert.Equal("builtin", res["source"]!.GetValue<string>());
        Assert.Equal("builtin", res["version"]!.GetValue<string>());
        Assert.Equal(task, res["task"]!.GetValue<string>());
        Assert.Equal(File.ReadAllText(Path.Combine(V2Fixtures.Dir, "..", "V2Guides", task + ".md")), res["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Guide_is_served_from_git_with_the_short_blob_sha_as_version()
    {
        var repo = V2Fixtures.Store();
        repo.Seed("guide/ingest.md", "# Guida: ingest\nfrom git\n");
        var res = await new GuideService(repo).GetAsync("ingest", default);
        Assert.Equal("git", res["source"]!.GetValue<string>());
        Assert.Equal(InMemoryRepoFiles.BlobSha(Encoding.UTF8.GetBytes("# Guida: ingest\nfrom git\n"))[..7], res["version"]!.GetValue<string>());
        Assert.Equal("# Guida: ingest\nfrom git\n", res["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Guide_never_errors_when_the_store_fails()
    {
        var res = await new GuideService(new ThrowingRepo()).GetAsync("recall", default);
        Assert.Equal("builtin", res["source"]!.GetValue<string>());
    }

    [Fact]
    public async Task Unknown_guide_task_is_404_unknown_task()
    {
        var ex = await Fails(() => new GuideService(V2Fixtures.Store()).GetAsync("nope", default));
        Assert.Equal((404, "not_found", "unknown_task"), (ex.Status, ex.Error, ex.Code));
    }

    // ── people get (6.3) ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task People_get_returns_the_person_the_body_and_recent_events()
    {
        var svc = new PeopleService(V2Fixtures.Env(V2Fixtures.StoreAfterNoneCommit()));
        var res = await svc.GetAsync("marta-rinaldi", true, 5, default);
        Assert.Equal("map/people/marta-rinaldi.md", res["path"]!.GetValue<string>());
        Assert.Equal("Marta Rinaldi", res["person"]!["name"]!.GetValue<string>());
        Assert.Equal("dossier", res["person"]!["tier"]!.GetValue<string>());
        Assert.Null(res["person"]!["team"]);
        Assert.Equal("2026-12-01", res["person"]!["last_seen"]!.GetValue<string>());
        Assert.StartsWith("# Marta Rinaldi\n\n## Chi è\n", res["body"]!.GetValue<string>());
        var ev = Assert.Single(res["recent_events"]!.AsArray());
        Assert.Equal("ev_2026-12-01_0931_marta-paolo", ev!["id"]!.GetValue<string>());
        Assert.Equal(["id", "at", "kind", "title", "source"], ev.AsObject().Select(p => p.Key));
    }

    [Fact]
    public async Task People_get_honours_include_body_and_events_and_defaults_the_tier()
    {
        var svc = new PeopleService(V2Fixtures.Env(V2Fixtures.StoreAfterNoneCommit()));
        var res = await svc.GetAsync("frederic-aubert", false, 0, default);
        Assert.Null(res["body"]);
        Assert.Empty(res["recent_events"]!.AsArray());
        Assert.Null(res["person"]!["tags"]);
        var silvano = await svc.GetAsync("silvano-moretti", true, 20, default);
        Assert.Equal("ev_20261130T1500_bf1ec596", silvano["recent_events"]![0]!["id"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("nobody")]
    [InlineData("Not A Slug")]
    public async Task People_get_unknown_slug_is_404_unknown_person(string slug)
    {
        var ex = await Fails(() => new PeopleService(V2Fixtures.Env(V2Fixtures.Store())).GetAsync(slug, true, 5, default));
        Assert.Equal((404, "unknown_person"), (ex.Status, ex.Code));
    }

    [Fact]
    public async Task People_get_events_out_of_range_is_invalid_field()
    {
        var ex = await Fails(() => new PeopleService(V2Fixtures.Env(V2Fixtures.Store())).GetAsync("marta-rinaldi", true, 21, default));
        Assert.Equal("invalid_field", ex.Code);
    }

    // ── people resolve errors (6.2) ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("""{ "names": [] }""", "invalid_field")]
    [InlineData("""{ }""", "missing_field")]
    [InlineData("""{ "names": ["a\nb"] }""", "invalid_field")]
    [InlineData("""{ "names": ["   "] }""", "invalid_field")]
    [InlineData("""{ "names": "Marta" }""", "invalid_field")]
    [InlineData("""{ "names": ["Marta"], "limit": 11 }""", "invalid_field")]
    [InlineData("""{ "names": ["Marta"], "context_slugs": ["ghost"] }""", "unknown_person")]
    [InlineData("""{ "names": ["Marta"], "extra": 1 }""", "invalid_field")]
    public async Task People_resolve_validation(string body, string code)
    {
        var ex = await Fails(() => new PeopleService(V2Fixtures.Env(V2Fixtures.Store())).ResolveAsync(J(body), default));
        Assert.Equal((400, code), (ex.Status, ex.Code));
    }

    [Fact]
    public async Task People_resolve_accepts_twenty_names_and_rejects_twenty_one()
    {
        var svc = new PeopleService(V2Fixtures.Env(V2Fixtures.Store()));
        var ok = await svc.ResolveAsync(J(new { names = Enumerable.Repeat("Marta", 20) }), default);
        Assert.Equal(20, ok["results"]!.AsArray().Count);
        var ex = await Fails(() => svc.ResolveAsync(J(new { names = Enumerable.Repeat("Marta", 21) }), default));
        Assert.Equal("invalid_field", ex.Code);
    }

    [Fact]
    public async Task People_resolve_skips_underscore_files_and_unreadable_ones()
    {
        var repo = V2Fixtures.Store();
        repo.Seed("map/people/_template.md", "---\ntype: person\nname: Template Person\nupdated: 2026-01-01\n---\n");
        repo.Seed("map/people/broken.md", "no frontmatter at all");
        var res = await new PeopleService(V2Fixtures.Env(repo)).ResolveAsync(J(new { names = new[] { "Template" } }), default);
        Assert.Equal("none", res["results"]![0]!["resolution"]!.GetValue<string>());
    }

    // ── people upsert (6.4) ─────────────────────────────────────────────────────────────────────

    private static object Upsert(object? over = null)
    {
        var d = new Dictionary<string, object?>
        {
            ["name"] = "Chiara Fontana", ["aliases_add"] = new[] { "Chiara F." }, ["org"] = "Acme Legal", ["role_in_my_world"] = "Counsel",
            ["title"] = "Legal Counsel", ["tags_add"] = new[] { "supplier" }, ["bio"] = "Legal counsel who reviews the supplier contracts.",
            ["source"] = "chat://claude/2026-12-02", ["logged_by"] = "claude", ["confirm"] = false,
        };
        if (over is not null)
            foreach (var p in over.GetType().GetProperties()) d[p.Name] = p.GetValue(over);
        return d;
    }

    [Fact]
    public async Task Upsert_create_previews_then_creates_then_is_unchanged()
    {
        var repo = V2Fixtures.Store();
        var svc = new PeopleService(V2Fixtures.Env(repo));
        var preview = await svc.UpsertAsync(J(Upsert()), default);
        Assert.Equal("preview", preview["status"]!.GetValue<string>());
        Assert.Equal("create", preview["mode"]!.GetValue<string>());
        Assert.Equal("map/people/chiara-fontana.md", preview["path"]!.GetValue<string>());
        Assert.StartsWith("---\ntype: person\nname: Chiara Fontana\n", preview["file_preview"]!.GetValue<string>());
        Assert.Null(preview["commit"]);
        Assert.Empty(repo.Writes);

        var created = await svc.UpsertAsync(J(Upsert(new { confirm = true })), default);
        Assert.Equal("created", created["status"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(created["commit"]!.GetValue<string>()));
        Assert.Equal(preview["file_preview"]!.GetValue<string>(), repo.Text("map/people/chiara-fontana.md"));
        Assert.Equal("cervello v2: people/upsert chiara-fontana (claude)", Assert.Single(repo.Writes).Message);

        var again = await svc.UpsertAsync(J(Upsert(new { confirm = true })), default);
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal("update", again["mode"]!.GetValue<string>());
        Assert.Single(repo.Writes);
    }

    [Fact]
    public async Task Upsert_create_reports_a_possible_duplicate_and_writes_nothing()
    {
        var repo = V2Fixtures.Store();
        var svc = new PeopleService(V2Fixtures.Env(repo));
        var res = await svc.UpsertAsync(J(Upsert(new { name = "Marta  Rinaldi", confirm = true, slug = "marta-r" })), default);
        Assert.Equal("possible_duplicate", res["status"]!.GetValue<string>());
        Assert.Equal("marta-rinaldi", res["candidates"]![0]!["slug"]!.GetValue<string>());
        Assert.Empty(repo.Writes);
        var forced = await svc.UpsertAsync(J(Upsert(new { name = "Marta  Rinaldi", confirm = true, slug = "marta-r", force_new = true })), default);
        Assert.Equal("created", forced["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Upsert_update_edits_frontmatter_in_place_never_the_body()
    {
        var repo = V2Fixtures.Store();
        var before = repo.Text("map/people/marta-rinaldi.md")!;
        var svc = new PeopleService(V2Fixtures.Env(repo));
        var body = new { name = "marta rinaldi", team = "Procurement", aliases_add = new[] { "M. Rinaldi", "marta rinaldi" }, tags_add = new[] { "supplier", "vip" },
                         last_seen = "2026-12-01", note = "Prefers Monday meetings", source = "chat://claude/2026-12-02", logged_by = "claude", confirm = true };
        var res = await svc.UpsertAsync(J(body), default);
        Assert.Equal("updated", res["status"]!.GetValue<string>());
        var after = repo.Text("map/people/marta-rinaldi.md")!;
        Assert.Equal(PersonFiles.BodyOf(before) + "- Prefers Monday meetings *(source: chat://claude/2026-12-02)*\n", PersonFiles.BodyOf(after));
        var rec = PersonFiles.Parse("marta-rinaldi", after)!;
        Assert.Equal(["M. Rinaldi"], rec.Aliases);
        Assert.Equal(["supplier", "vip"], rec.Tags);
        Assert.Equal("2026-12-02", rec.Updated);
        Assert.Equal(["team", "aliases", "tags", "last_seen", "note"], res["changes"]!.AsArray().Select(c => c!["field"]!.GetValue<string>()));
        var second = await svc.UpsertAsync(J(body), default);
        Assert.Equal("unchanged", second["status"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{ "slug": "marta-rinaldi", "name": "Someone Else", "confirm": true }""", "name_change_not_supported")]
    [InlineData("""{ "name": "Marta Rinaldi", "bio": "x", "source": "chat://claude/2026-12-02" }""", "bio_on_existing")]
    [InlineData("""{ "name": "Marta Rinaldi", "bio": "x" }""", "missing_field")]
    [InlineData("""{ "name": "New Person", "bio": "x", "source": "nonsense://x" }""", "source_invalid")]
    [InlineData("""{ "name": "New Person", "reports_to": "ghost" }""", "unknown_person")]
    [InlineData("""{ "name": "New Person", "tier": "vip" }""", "invalid_field")]
    [InlineData("""{ "name": "New Person", "linkedin": "http://x" }""", "invalid_field")]
    [InlineData("""{ "name": "New Person", "last_seen": "yesterday" }""", "invalid_field")]
    [InlineData("""{ "name": "New Person", "logged_by": "robot" }""", "invalid_field")]
    [InlineData("""{ "name": "New Person", "org": "multi\nline" }""", "invalid_field")]
    [InlineData("""{ "org": "x" }""", "missing_field")]
    [InlineData("""{ "slug": "Bad Slug", "name": "x y" }""", "invalid_field")]
    [InlineData("""{ "name": "New Person", "surprise": 1 }""", "invalid_field")]
    public async Task Upsert_validation(string body, string code)
    {
        var repo = V2Fixtures.Store();
        var ex = await Fails(() => new PeopleService(V2Fixtures.Env(repo)).UpsertAsync(J(body), default));
        Assert.Equal((400, code), (ex.Status, ex.Code));
        Assert.Empty(repo.Writes);
    }

    [Fact]
    public async Task Upsert_slug_taken_when_the_derived_slug_belongs_to_a_different_name()
    {
        var repo = V2Fixtures.Store();
        // a file whose slug folds from "Marta Rinaldi" but whose stored name is someone else
        repo.Seed("map/people/anna-rossi.md", "---\ntype: person\nname: Anna Maria Rossi\naliases: []\nupdated: 2026-01-01\n---\n\n# Anna Maria Rossi\n");
        var ex = await Fails(() => new PeopleService(V2Fixtures.Env(repo)).UpsertAsync(J(new { name = "Anna Rossi" }), default));
        Assert.Equal("slug_taken", ex.Code);
    }

    [Fact]
    public async Task Upsert_retries_a_create_race_as_an_update()
    {
        var repo = V2Fixtures.Store();
        var svc = new PeopleService(V2Fixtures.Env(repo));
        repo.ConflictNextWrites = 1;
        var res = await svc.UpsertAsync(J(Upsert(new { confirm = true })), default);
        Assert.Equal("created", res["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Upsert_store_outage_is_502_git_unavailable()
    {
        var repo = V2Fixtures.Store();
        repo.FailWritesAfter = 0;
        var ex = await Fails(() => new PeopleService(V2Fixtures.Env(repo)).UpsertAsync(J(Upsert(new { confirm = true })), default));
        Assert.Equal((502, "upstream", "git_unavailable"), (ex.Status, ex.Error, ex.Code));
    }

    // ── timeline log (6.5) ──────────────────────────────────────────────────────────────────────

    private static object Log(object? over = null)
    {
        var d = new Dictionary<string, object?>
        {
            ["at"] = "2026-12-02T10:15", ["kind"] = "decision", ["title"] = "Marta approves the Monday signing",
            ["text"] = "Marta Rinaldi confirmed in chat that the supplier contract is signed next Monday.",
            ["people"] = new[] { "marta-rinaldi" }, ["source"] = "chat://claude/2026-12-02", ["logged_by"] = "claude", ["confirm"] = false,
        };
        if (over is not null)
            foreach (var p in over.GetType().GetProperties()) d[p.Name] = p.GetValue(over);
        return d;
    }

    [Fact]
    public async Task Timeline_log_previews_the_exact_block_then_writes_then_is_unchanged()
    {
        var repo = V2Fixtures.Store();
        var svc = new TimelineService(V2Fixtures.Env(repo));
        var preview = await svc.LogAsync(J(Log()), default);
        Assert.Equal("preview", preview["status"]!.GetValue<string>());
        Assert.Equal("map/timeline/2026-12.md", preview["path"]!.GetValue<string>());
        var id = preview["id"]!.GetValue<string>();
        Assert.Matches("^ev_20261202T1015_[0-9a-f]{8}$", id);
        Assert.Equal($"### 2026-12-02T10:15 · decision · Marta approves the Monday signing\n- id: {id}\n- people: [[marta-rinaldi]]\n- source: chat://claude/2026-12-02\n- logged: claude:cervello_timeline_log @ 2026-12-02T09:12\n\nMarta Rinaldi confirmed in chat that the supplier contract is signed next Monday.",
            preview["block"]!.GetValue<string>());
        Assert.Empty(repo.Writes);

        var created = await svc.LogAsync(J(Log(new { confirm = true })), default);
        Assert.Equal("created", created["status"]!.GetValue<string>());
        Assert.Equal(TimelineFile.NewFile("2026-12", "2026-12-02", [preview["block"]!.GetValue<string>()]), repo.Text("map/timeline/2026-12.md"));

        var again = await svc.LogAsync(J(Log(new { confirm = true, logged_at = "2026-12-05T08:00" })), default);
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Null(again["commit"]);
        Assert.Single(repo.Writes);
    }

    [Fact]
    public async Task Timeline_log_date_only_at_means_midnight_and_the_default_is_now()
    {
        var svc = new TimelineService(V2Fixtures.Env(V2Fixtures.Store()));
        var dateOnly = await svc.LogAsync(J(Log(new { at = "2026-11-03" })), default);
        Assert.StartsWith("### 2026-11-03T00:00 · decision", dateOnly["block"]!.GetValue<string>());
        Assert.Equal("map/timeline/2026-11.md", dateOnly["path"]!.GetValue<string>());
        var now = await svc.LogAsync(J(Log(new { at = (string?)null })), default);
        Assert.StartsWith("### 2026-12-02T09:12 · decision", now["block"]!.GetValue<string>());
    }

    [Fact]
    public async Task Timeline_log_inserts_in_order_inside_an_existing_month_and_normalises()
    {
        var repo = V2Fixtures.Store();
        var svc = new TimelineService(V2Fixtures.Env(repo));
        await svc.LogAsync(J(Log(new { at = "2026-11-01T08:00", confirm = true, title = "a ·  b", text = "line\r\n### sneaky" })), default);
        var events = TimelineFile.Parse(repo.Text("map/timeline/2026-11.md")!);
        Assert.Equal(2, events.Count);
        Assert.Equal("2026-11-01T08:00", events[0].At);
        Assert.Equal("a / b", events[0].Title);
        Assert.Equal("line\n\\### sneaky", events[0].Text);
        Assert.Contains("updated: 2026-12-02", repo.Text("map/timeline/2026-11.md"));
    }

    [Theory]
    [InlineData("""{ "kind": "transcript" }""", "kind_invalid")]
    [InlineData("""{ "kind": "gossip" }""", "kind_invalid")]
    [InlineData("""{ "at": "2026-13-01" }""", "invalid_field")]
    [InlineData("""{ "at": "2026-02-30T10:00" }""", "invalid_field")]
    [InlineData("""{ "at": "2026-12-02T25:00" }""", "invalid_field")]
    [InlineData("""{ "people": ["marta-rinaldi", "ghost"] }""", "unknown_person")]
    [InlineData("""{ "source": "bogus://x" }""", "source_invalid")]
    [InlineData("""{ "source": "chat://other/2026-12-02" }""", "source_invalid")]
    [InlineData("""{ "title": "" }""", "invalid_field")]
    [InlineData("""{ "title": "line\nbreak" }""", "invalid_field")]
    [InlineData("""{ "logged_by": "robot" }""", "invalid_field")]
    [InlineData("""{ "logged_at": "now" }""", "invalid_field")]
    [InlineData("""{ "extra": true }""", "invalid_field")]
    public async Task Timeline_log_validation(string overrides, string code)
    {
        var merged = JsonNode.Parse(JsonSerializer.Serialize(Log()))!.AsObject();
        foreach (var (k, v) in JsonNode.Parse(overrides)!.AsObject().ToList()) merged[k] = v?.DeepClone();
        var repo = V2Fixtures.Store();
        var ex = await Fails(() => new TimelineService(V2Fixtures.Env(repo)).LogAsync(J(merged.ToJsonString()), default));
        Assert.Equal((400, code), (ex.Status, ex.Code));
        Assert.Empty(repo.Writes);
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("title")]
    [InlineData("text")]
    [InlineData("source")]
    public async Task Timeline_log_requires_kind_title_text_and_source(string field)
    {
        var merged = JsonNode.Parse(JsonSerializer.Serialize(Log()))!.AsObject();
        merged.Remove(field);
        var ex = await Fails(() => new TimelineService(V2Fixtures.Env(V2Fixtures.Store())).LogAsync(J(merged.ToJsonString()), default));
        Assert.Equal("missing_field", ex.Code);
    }

    [Fact]
    public async Task Timeline_log_limits_text_to_4000_characters()
    {
        var svc = new TimelineService(V2Fixtures.Env(V2Fixtures.Store()));
        await svc.LogAsync(J(Log(new { text = new string('x', 4000) })), default);
        var ex = await Fails(() => svc.LogAsync(J(Log(new { text = new string('x', 4001) })), default));
        Assert.Equal("invalid_field", ex.Code);
    }

    // ── timeline events (6.6) ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Timeline_events_default_window_and_shape()
    {
        var svc = new TimelineService(V2Fixtures.Env(V2Fixtures.Store()));
        var res = await svc.EventsAsync(null, null, null, null, null, null, null, default);
        Assert.Equal("2026-01-01T00:00", res["window"]!["from"]!.GetValue<string>());
        Assert.Equal("2027-01-31T23:59", res["window"]!["to"]!.GetValue<string>());
        Assert.Equal(1, res["count"]!.GetValue<int>());
        Assert.False(res["truncated"]!.GetValue<bool>());
        var e = res["events"]![0]!;
        Assert.Equal("ev_20261130T1500_bf1ec596", e["id"]!.GetValue<string>());
        Assert.Equal("claude:cervello_timeline_log @ 2026-11-30T15:05", e["logged"]!.GetValue<string>());
        Assert.Equal("Silvano and Stig agreed the roadmap review happens every second Monday.", e["text"]!.GetValue<string>());
        Assert.Equal(["silvano-moretti", "stig-keller"], e["people"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task Timeline_events_filters_orders_limits_and_truncates()
    {
        var repo = V2Fixtures.StoreAfterNoneCommit();
        var svc = new TimelineService(V2Fixtures.Env(repo));
        foreach (var d in new[] { "2026-12-03", "2026-12-04", "2026-12-05" })
            await svc.LogAsync(J(Log(new { at = d, confirm = true, title = "Item " + d, text = "body " + d })), default);

        var desc = await svc.EventsAsync(null, null, null, null, null, 3, null, default);
        Assert.Equal(["2026-12-05T00:00", "2026-12-04T00:00", "2026-12-03T00:00"], desc["events"]!.AsArray().Select(e => e!["at"]!.GetValue<string>()));
        Assert.True(desc["truncated"]!.GetValue<bool>());
        var asc = await svc.EventsAsync(null, null, null, null, null, 2, "asc", default);
        Assert.Equal("ev_20261130T1500_bf1ec596", asc["events"]![0]!["id"]!.GetValue<string>());
        var byPerson = await svc.EventsAsync("stig-keller", null, null, null, null, null, null, default);
        Assert.Equal(1, byPerson["count"]!.GetValue<int>());
        var byKind = await svc.EventsAsync(null, null, null, "transcript", null, null, null, default);
        Assert.Equal("ev_2026-12-01_0931_marta-paolo", Assert.Single(byKind["events"]!.AsArray())!["id"]!.GetValue<string>());
        var byQ = await svc.EventsAsync(null, null, null, null, "ROADMAP", null, null, default);
        Assert.Equal(1, byQ["count"]!.GetValue<int>());
        var byRange = await svc.EventsAsync(null, "2026-12-04", "2026-12-04", null, null, null, null, default);
        Assert.Equal("2026-12-04T00:00", Assert.Single(byRange["events"]!.AsArray())!["at"]!.GetValue<string>());
        Assert.Equal("2026-12-04T00:00", byRange["window"]!["from"]!.GetValue<string>());
        Assert.Equal("2026-12-04T23:59", byRange["window"]!["to"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("2020-01-01", "2026-12-31", "window_too_large")]
    [InlineData("nope", null, "invalid_field")]
    public async Task Timeline_events_window_and_date_validation(string from, string? to, string code)
    {
        var ex = await Fails(() => new TimelineService(V2Fixtures.Env(V2Fixtures.Store())).EventsAsync(null, from, to, null, null, null, null, default));
        Assert.Equal((400, code), (ex.Status, ex.Code));
    }

    [Fact]
    public async Task Timeline_events_exactly_36_months_is_allowed_and_unknown_person_is_404()
    {
        var svc = new TimelineService(V2Fixtures.Env(V2Fixtures.Store()));
        await svc.EventsAsync(null, "2024-01-01", "2026-12-31", null, null, null, null, default);
        var ex = await Fails(() => svc.EventsAsync("ghost", null, null, null, null, null, null, default));
        Assert.Equal((404, "unknown_person"), (ex.Status, ex.Code));
        var bad = await Fails(() => svc.EventsAsync(null, null, null, "gossip", null, null, null, default));
        Assert.Equal("kind_invalid", bad.Code);
        Assert.Equal("invalid_field", (await Fails(() => svc.EventsAsync(null, null, null, null, null, 0, null, default))).Code);
        Assert.Equal("invalid_field", (await Fails(() => svc.EventsAsync(null, null, null, null, null, null, "sideways", default))).Code);
    }

    // ── transcripts: validation and limits (6.7 to 6.9, 8) ──────────────────────────────────────

    private static JsonElement Open(string text, string title = "Dec 1 at 09.31 Marta Paolo") =>
        J(new { title, mtime = "2026-12-02T08:00:00Z", text });

    [Fact]
    public async Task Open_accepts_exactly_786432_bytes_and_rejects_one_more()
    {
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.Store()));
        var ok = await svc.OpenAsync(Open(new string('a', 786432)), default);
        Assert.Equal(786432, ok["raw"]!["bytes"]!.GetValue<int>());
        var ex = await Fails(() => svc.OpenAsync(Open(new string('a', 786433)), default));
        Assert.Equal((400, "transcript_too_large"), (ex.Status, ex.Code));
        Assert.Equal(786432, ex.Details!["max_bytes"]!.GetValue<int>());
        Assert.Equal(786433, ex.Details["actual_bytes"]!.GetValue<int>());
    }

    [Fact]
    public async Task Size_is_counted_in_utf8_bytes_not_characters()
    {
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.Store()));
        // 393216 two-byte characters are exactly 786432 bytes: accepted; one more character is 786434 bytes: rejected
        var ok = await svc.OpenAsync(Open(new string('\u00e9', 393216)), default);
        Assert.Equal(786432, ok["raw"]!["bytes"]!.GetValue<int>());
        var ex = await Fails(() => svc.OpenAsync(Open(new string('\u00e9', 393217)), default));
        Assert.Equal("transcript_too_large", ex.Code);
        Assert.Equal(786434, ex.Details!["actual_bytes"]!.GetValue<int>());
    }

    [Fact]
    public async Task Open_rejects_more_than_5000_blocks_and_accepts_5000()
    {
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.Store()));
        var ok = await svc.OpenAsync(Open(string.Concat(Enumerable.Repeat("a\n\n", 5000))), default);
        Assert.Equal(5000, ok["raw"]!["blocks"]!.GetValue<int>());
        var ex = await Fails(() => svc.OpenAsync(Open(string.Concat(Enumerable.Repeat("a\n\n", 5001))), default));
        Assert.Equal((400, "transcript_too_many_blocks"), (ex.Status, ex.Code));
    }

    [Theory]
    [InlineData("""{ "text": "x" }""", "invalid_field")]
    [InlineData("""{ "title": "t", "text": "x" }""", "invalid_field")]
    [InlineData("""{ "title": "t", "mtime": "2026-12-02T08:00:00Z", "transcript_id": "2026-12-01_0931_marta-paolo", "text": "x" }""", "invalid_field")]
    [InlineData("""{ "title": "t", "mtime": "yesterday", "text": "x" }""", "invalid_field")]
    [InlineData("""{ "transcript_id": "bad id", "text": "x" }""", "invalid_field")]
    [InlineData("""{ "title": "t", "mtime": "2026-12-02T08:00:00Z" }""", "missing_field")]
    [InlineData("""{ "title": "t", "mtime": "2026-12-02T08:00:00Z", "text": "x", "junk": 1 }""", "invalid_field")]
    public async Task Open_validation(string body, string code)
    {
        var ex = await Fails(() => new TranscriptService(V2Fixtures.Env(V2Fixtures.Store())).OpenAsync(J(body), default));
        Assert.Equal((400, code), (ex.Status, ex.Code));
    }

    [Fact]
    public async Task Open_unknown_archived_transcript_is_404_unknown_transcript()
    {
        var ex = await Fails(() => new TranscriptService(V2Fixtures.Env(V2Fixtures.Store())).OpenAsync(J(new { transcript_id = "2026-12-01_0931_marta-paolo", text = "x" }), default));
        Assert.Equal((404, "not_found", "unknown_transcript"), (ex.Status, ex.Error, ex.Code));
    }

    [Fact]
    public async Task Open_warns_about_missing_labels_unparsed_titles_and_existing_copies()
    {
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.Store()));
        var res = await svc.OpenAsync(J(new { title = "Recording 23", mtime = "2026-11-03T13:20:10Z", text = "just text" }), default);
        Assert.Equal(["title_not_matched", "no_speaker_labels"], res["warnings"]!.AsArray().Select(w => w!.GetValue<string>()));
        Assert.False(res["title"]!["matched"]!.GetValue<bool>());

        var repo = V2Fixtures.Store();
        await new TranscriptService(V2Fixtures.Env(repo)).CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        var again = await new TranscriptService(V2Fixtures.Env(repo)).OpenAsync(V2Fixtures.Element("open.request.json"), default);
        Assert.Equal(["existing_attributed"], again["warnings"]!.AsArray().Select(w => w!.GetValue<string>()));
        Assert.True(again["existing"]!["raw_matches"]!.GetValue<bool>());
        var other = V2Fixtures.Json("open.request.json").AsObject();
        other["text"] = "[Speaker 1]\nDifferent text\n";
        var conflict = await new TranscriptService(V2Fixtures.Env(repo)).OpenAsync(J(other.ToJsonString()), default);
        Assert.Equal(["existing_attributed", "id_conflict"], conflict["warnings"]!.AsArray().Select(w => w!.GetValue<string>()));
        Assert.False(conflict["existing"]!["raw_matches"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_id_never_depends_on_the_people_store()
    {
        var empty = new InMemoryRepoFiles();
        var a = await new TranscriptService(V2Fixtures.Env(empty)).OpenAsync(V2Fixtures.Element("open.request.json"), default);
        var b = await new TranscriptService(V2Fixtures.Env(V2Fixtures.Store())).OpenAsync(V2Fixtures.Element("open.request.json"), default);
        Assert.Equal("2026-12-01_0931_marta-paolo", a["transcript_id"]!.GetValue<string>());
        Assert.Equal(a["transcript_id"]!.GetValue<string>(), b["transcript_id"]!.GetValue<string>());
        Assert.Equal(2, a["unresolved"]!.AsArray().Count); // nobody to resolve in an empty store
    }

    private static JsonObject RenderReq() => V2Fixtures.Json("render.request.json").AsObject();

    [Fact]
    public async Task Render_bad_decisions_lists_every_violation()
    {
        var req = RenderReq();
        var d = req["decisions"]!.AsObject();
        d["version"] = 2;
        d["participants"] = new JsonArray("ghost");
        d["block_overrides"] = new JsonArray(new JsonObject { ["block"] = 99, ["speaker"] = "1" });
        d["extra"] = true;
        var ex = await Fails(() => new TranscriptService(V2Fixtures.Env(V2Fixtures.Store())).RenderAsync(J(req.ToJsonString()), default));
        Assert.Equal((400, "bad_decisions"), (ex.Status, ex.Code));
        var paths = ex.Details!.AsArray().Select(n => n!["path"]!.GetValue<string>()).ToList();
        Assert.Contains("version", paths);
        Assert.Contains("participants[0]", paths);
        Assert.Contains("block_overrides[0].block", paths);
        Assert.Contains("extra", paths);
    }

    [Fact]
    public async Task Render_decisions_over_131072_bytes_is_bad_decisions()
    {
        var req = RenderReq();
        req["decisions"]!.AsObject()["summary"] = null;
        req["decisions"]!["events"] = new JsonArray(Enumerable.Range(0, 20).Select(i => (JsonNode)new JsonObject
        {
            ["kind"] = "note", ["title"] = "t" + i, ["text"] = new string('x', 2000), ["at"] = "2026-12-01T09:31", ["people"] = new JsonArray(),
        }).ToArray());
        req["decisions"]!["replacements"] = new JsonArray(Enumerable.Range(0, 200).Select(i => (JsonNode)new JsonObject { ["find"] = new string('f', 200), ["replace"] = new string('r', 200) }).ToArray());
        req["decisions"]!["aliases"] = new JsonArray(Enumerable.Range(0, 200).Select(i => (JsonNode)new JsonObject { ["slug"] = "marta-rinaldi", ["alias"] = new string('a', 120) }).ToArray());
        req["decisions"]!["participants_unresolved"] = new JsonArray(Enumerable.Range(0, 30).Select(i => (JsonNode)JsonValue.Create(new string('u', 120))!).ToArray());
        Assert.True(Encoding.UTF8.GetByteCount(req["decisions"]!.ToJsonString()) > 131072);
        var ex = await Fails(() => new TranscriptService(V2Fixtures.Env(V2Fixtures.Store())).RenderAsync(J(req.ToJsonString()), default));
        Assert.Equal("bad_decisions", ex.Code);
        Assert.Contains(ex.Details!.AsArray(), n => n!["problem"]!.GetValue<string>().Contains("131072"));
    }

    [Fact]
    public async Task Render_id_mismatch_and_id_conflict_and_unknown_transcript()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        var wrongDecisionsId = RenderReq();
        wrongDecisionsId["decisions"]!["transcript_id"] = "2026-12-01_0931_other";
        Assert.Equal("id_mismatch", (await Fails(() => svc.RenderAsync(J(wrongDecisionsId.ToJsonString()), default))).Code);

        var wrongGiven = RenderReq();
        wrongGiven["transcript_id"] = "2026-12-01_0931_other";
        Assert.Equal("id_mismatch", (await Fails(() => svc.RenderAsync(J(wrongGiven.ToJsonString()), default))).Code);

        Assert.Equal("unknown_transcript", (await Fails(() => svc.RenderAsync(J(new { transcript_id = "2026-12-01_0931_marta-paolo", text = "x", mode = "none" }), default))).Code);

        await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        var conflict = RenderReq();
        conflict["text"] = "[Speaker 1]\nsomething else\n";
        conflict["decisions"]!["speakers"] = new JsonArray(new JsonObject { ["speaker"] = "1", ["slug"] = "marta-rinaldi", ["name"] = "Marta Rinaldi" });
        conflict["decisions"]!["block_overrides"] = new JsonArray();
        Assert.Equal("id_conflict", (await Fails(() => svc.RenderAsync(J(conflict.ToJsonString()), default))).Code);
    }

    [Fact]
    public async Task Render_by_transcript_id_alone_uses_the_index_copy_title()
    {
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.StoreAfterNoneCommit()));
        var res = await svc.RenderAsync(J(new { transcript_id = "2026-12-01_0931_marta-paolo", text = V2Fixtures.Text("raw.txt"), mode = "none" }), default);
        Assert.Equal("Dec 1 at 09.31 Marta Paolo", res["title"]!.GetValue<string>());
        Assert.Equal("2026-12-01T09:31", res["recorded_at"]!.GetValue<string>());
        Assert.Equal(V2Fixtures.Text("attributed.none.md"), res["attributed_md"]!.GetValue<string>());
    }

    [Fact]
    public async Task Render_mode_and_audio_validation_and_the_audio_path()
    {
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.Store()));
        var bad = RenderReq();
        bad["mode"] = "magic";
        Assert.Equal("invalid_field", (await Fails(() => svc.RenderAsync(J(bad.ToJsonString()), default))).Code);
        var noDec = RenderReq();
        noDec.Remove("decisions");
        Assert.Equal("missing_field", (await Fails(() => svc.RenderAsync(J(noDec.ToJsonString()), default))).Code);
        var noClean = RenderReq();
        noClean["mode"] = "clean";
        Assert.Equal("missing_field", (await Fails(() => svc.RenderAsync(J(noClean.ToJsonString()), default))).Code);
        var audio = RenderReq();
        audio["audio_ext"] = "m4a";
        var ok = await svc.RenderAsync(J(audio.ToJsonString()), default);
        Assert.Equal("cervello/audio/2026/2026-12-01_0931_marta-paolo.m4a", ok["filing"]!["audio"]!.GetValue<string>());
        audio["audio_ext"] = "m4a/../x";
        Assert.Equal("invalid_field", (await Fails(() => svc.RenderAsync(J(audio.ToJsonString()), default))).Code);
    }

    [Fact]
    public async Task Render_clean_takes_participants_from_the_clean_frontmatter_and_inserts_a_heading_when_missing()
    {
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.Store()));
        var req = RenderReq();
        req["mode"] = "clean";
        req.Remove("decisions");
        req["clean_text"] = "---\nparticipants: [paolo-bianchi]\nparticipants_unresolved: [\"Kiara\"]\n---\n\n**Paolo Bianchi**\n\nHello.\n";
        var res = await svc.RenderAsync(J(req.ToJsonString()), default);
        Assert.Equal(["paolo-bianchi"], res["participants"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["Kiara"], res["participants_unresolved"]!.AsArray().Select(n => n!.GetValue<string>()));
        var md = res["attributed_md"]!.GetValue<string>();
        Assert.Contains("participants: [paolo-bianchi]\nparticipants_unresolved: [\"Kiara\"]\n", md);
        Assert.Contains("---\n\n# Dec 1 at 09.31 Marta Paolo\n\n**Paolo Bianchi**\n\nHello.\n", md);
        Assert.Equal(1, res["turns"]!.GetValue<int>());
        // unknown slugs in the clean frontmatter fall back to the title's auto resolutions
        req["clean_text"] = "---\nparticipants: [ghost]\n---\n\n# x\n";
        var fb = await svc.RenderAsync(J(req.ToJsonString()), default);
        Assert.Equal(["marta-rinaldi", "paolo-bianchi"], fb["participants"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task Render_attributed_too_large_when_corrections_expand_the_text()
    {
        var req = new JsonObject
        {
            ["title"] = "Dec 1 at 09.31 Marta", ["mtime"] = "2026-12-02T08:00:00Z",
            ["text"] = string.Concat(Enumerable.Repeat("xx\n\n", 5000)), ["mode"] = "decisions",
            ["decisions"] = new JsonObject
            {
                ["version"] = 1, ["transcript_id"] = "2026-12-01_0931_marta",
                ["replacements"] = new JsonArray(new JsonObject { ["find"] = "x", ["replace"] = new string('y', 200) }),
                ["participants"] = new JsonArray(),
            },
        };
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.Store()));
        var ex = await Fails(() => svc.RenderAsync(J(req.ToJsonString()), default));
        Assert.Equal((400, "attributed_too_large"), (ex.Status, ex.Code));
    }

    [Fact]
    public async Task Render_warnings_come_in_the_contract_order()
    {
        var req = new JsonObject
        {
            ["title"] = "Recording 23", ["mtime"] = "2026-11-03T13:20:10Z", ["text"] = "no labels here\n", ["mode"] = "none",
        };
        var res = await new TranscriptService(V2Fixtures.Env(V2Fixtures.Store())).RenderAsync(J(req.ToJsonString()), default);
        Assert.Equal(["title_not_matched", "no_speaker_labels", "unmapped_speaker", "empty_participants"], res["warnings"]!.AsArray().Select(w => w!.GetValue<string>()));
        Assert.Contains("**Unknown speaker**", res["attributed_md"]!.GetValue<string>());
    }

    // ── commit validation (6.9) ─────────────────────────────────────────────────────────────────

    private static JsonObject CommitReq() => V2Fixtures.Json("commit.request.json").AsObject();

    [Theory]
    [InlineData("recorded_at", "2026-12-01T10:00", "id_mismatch")]
    [InlineData("transcript_id", "not an id", "id_mismatch")]
    [InlineData("title", "Another title", "attributed_mismatch")]
    [InlineData("raw_sha256", "0000000000000000000000000000000000000000000000000000000000000000", "attributed_mismatch")]
    [InlineData("status", "needs_review", "attributed_mismatch")]
    [InlineData("status", "weird", "invalid_field")]
    [InlineData("tool", "cervello_other", "invalid_field")]
    [InlineData("logged_by", "robot", "invalid_field")]
    [InlineData("raw_sha256", "xyz", "invalid_field")]
    public async Task Commit_validation(string field, string value, string code)
    {
        var req = CommitReq();
        req[field] = value;
        var repo = V2Fixtures.Store();
        var ex = await Fails(() => new TranscriptService(V2Fixtures.Env(repo)).CommitAsync(J(req.ToJsonString()), default));
        Assert.Equal((400, code), (ex.Status, ex.Code));
        Assert.Empty(repo.Writes);
    }

    [Fact]
    public async Task Commit_participant_mismatch_unknown_people_and_bad_events()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        var mism = CommitReq();
        mism["participants"] = new JsonArray("marta-rinaldi");
        Assert.Equal("attributed_mismatch", (await Fails(() => svc.CommitAsync(J(mism.ToJsonString()), default))).Code);

        var ghostEvent = CommitReq();
        ghostEvent["events"]![0]!["people"] = new JsonArray("ghost");
        Assert.Equal("unknown_person", (await Fails(() => svc.CommitAsync(J(ghostEvent.ToJsonString()), default))).Code);

        var ghostAlias = CommitReq();
        ghostAlias["aliases"] = new JsonArray(new JsonObject { ["slug"] = "ghost", ["alias"] = "G" });
        Assert.Equal("unknown_person", (await Fails(() => svc.CommitAsync(J(ghostAlias.ToJsonString()), default))).Code);

        var kind = CommitReq();
        kind["events"]![0]!["kind"] = "transcript";
        Assert.Equal("kind_invalid", (await Fails(() => svc.CommitAsync(J(kind.ToJsonString()), default))).Code);

        var unknownKey = CommitReq();
        unknownKey["surprise"] = 1;
        Assert.Equal("invalid_field", (await Fails(() => svc.CommitAsync(J(unknownKey.ToJsonString()), default))).Code);

        var huge = CommitReq();
        huge["attributed_md"] = new string('a', 1048577);
        Assert.Equal("attributed_too_large", (await Fails(() => svc.CommitAsync(J(huge.ToJsonString()), default))).Code);
        Assert.Empty(repo.Writes);
    }

    [Fact]
    public async Task Commit_adds_aliases_once_and_reports_them()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        var req = CommitReq();
        req["aliases"] = new JsonArray(new JsonObject { ["slug"] = "marta-rinaldi", ["alias"] = "Marti" }, new JsonObject { ["slug"] = "paolo-bianchi", ["alias"] = "paolo bianchi" });
        var first = await svc.CommitAsync(J(req.ToJsonString()), default);
        Assert.Equal(["Marti"], first["people"]![0]!["aliases_added"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Empty(first["people"]![1]!["aliases_added"]!.AsArray()); // equal to the name after folding: skipped
        Assert.Contains("aliases: [Marti]", repo.Text("map/people/marta-rinaldi.md"));
        var second = await svc.CommitAsync(J(req.ToJsonString()), default);
        Assert.Equal("unchanged", second["status"]!.GetValue<string>());
        Assert.Empty(second["people"]![0]!["aliases_added"]!.AsArray());
    }

    [Fact]
    public async Task Commit_events_in_another_month_go_to_that_months_file_in_ascending_order()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        var req = CommitReq();
        req["events"]!.AsArray().Add(JsonNode.Parse("""{"kind":"commitment","title":"Follow up","text":"Send numbers","at":"2026-12-15","people":["paolo-bianchi"]}"""));
        req["events"]!.AsArray().Add(JsonNode.Parse("""{"kind":"note","title":"Earlier note","text":"x","at":"2026-11-30T18:00","people":[]}"""));
        var res = await svc.CommitAsync(J(req.ToJsonString()), default);
        Assert.Equal(["transcripts/2026/2026-12-01_0931_marta-paolo.md", "map/timeline/2026-11.md", "map/timeline/2026-12.md", "map/people/marta-rinaldi.md", "map/people/paolo-bianchi.md"],
            res["wrote"]!.AsArray().Select(w => w!["path"]!.GetValue<string>()));
        Assert.Equal(2, TimelineFile.Parse(repo.Text("map/timeline/2026-11.md")!).Count);
        Assert.Contains("2026-12-15T00:00 · commitment", repo.Text("map/timeline/2026-12.md"));
    }

    [Fact]
    public async Task Commit_never_logs_or_publishes_content()
    {
        // the engine library has no NATS reference at all; the commit message is content-free
        var repo = V2Fixtures.Store();
        await new TranscriptService(V2Fixtures.Env(repo)).CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        Assert.All(repo.Writes, w => Assert.DoesNotContain("Marta", w.Message));
        Assert.DoesNotContain(typeof(V2Env).Assembly.GetReferencedAssemblies(), a => a.Name!.Contains("Nats", StringComparison.OrdinalIgnoreCase));
    }

    // ── repository port ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task In_memory_repo_has_git_blob_shas_and_conditional_writes()
    {
        var repo = new InMemoryRepoFiles();
        Assert.Equal("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391", InMemoryRepoFiles.BlobSha([])); // the well-known empty blob
        await repo.WriteAsync("a/b.md", [1], null, "m", default);
        await Assert.ThrowsAsync<RepoConflictException>(() => repo.WriteAsync("a/b.md", [2], null, "m", default));
        await Assert.ThrowsAsync<RepoConflictException>(() => repo.WriteAsync("a/b.md", [2], "stale", "m", default));
        var cur = (await repo.ReadAsync("a/b.md", default))!;
        await repo.WriteAsync("a/b.md", [2], cur.Sha, "m", default);
        var list = await repo.ListAsync("a", default);
        Assert.Equal("b.md", Assert.Single(list).Name);
        Assert.Contains(await repo.ListAsync("", default), e => e.IsDirectory && e.Name == "a");
        Assert.Empty(await repo.ListAsync("nothing", default));
        Assert.Null(await repo.ReadAsync("a/none.md", default));
    }

    [Fact]
    public async Task Cache_serves_reads_by_sha_refreshes_after_ttl_and_after_own_writes()
    {
        var inner = new InMemoryRepoFiles();
        inner.Seed("d/x.md", "one");
        var now = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);
        var cache = new CachedRepoFiles(inner, TimeSpan.FromSeconds(30), () => now);

        Assert.Equal("one", Encoding.UTF8.GetString((await cache.ReadAsync("d/x.md", default))!.Bytes));
        Assert.Equal("one", Encoding.UTF8.GetString((await cache.ReadAsync("d/x.md", default))!.Bytes));
        Assert.Equal(1, inner.ListCalls);
        Assert.Equal(1, inner.ReadCalls); // the second read hit the per-sha cache and the cached listing

        // an external change is not seen inside the TTL, and is seen after it
        inner.Seed("d/x.md", "two");
        Assert.Equal("one", Encoding.UTF8.GetString((await cache.ReadAsync("d/x.md", default))!.Bytes));
        now = now.AddSeconds(31);
        Assert.Equal("two", Encoding.UTF8.GetString((await cache.ReadAsync("d/x.md", default))!.Bytes));

        // our own write invalidates the listing immediately
        var cur = (await cache.ReadAsync("d/x.md", default))!;
        await cache.WriteAsync("d/x.md", Encoding.UTF8.GetBytes("three"), cur.Sha, "m", default);
        Assert.Equal("three", Encoding.UTF8.GetString((await cache.ReadAsync("d/x.md", default))!.Bytes));
        await cache.WriteAsync("d/new.md", [1], null, "m", default);
        Assert.Contains(await cache.ListAsync("d", default), e => e.Name == "new.md");
        Assert.Null(await cache.ReadAsync("d/missing.md", default));
    }

    [Fact]
    public async Task Mutator_retries_three_times_then_gives_up_with_git_unavailable()
    {
        var repo = new InMemoryRepoFiles();
        repo.Seed("f.md", "v1");
        var calls = 0;
        repo.ConflictNextWrites = 2;
        var res = await RepoMutator.UpdateAsync(repo, "f.md", b => { calls++; return Encoding.UTF8.GetBytes("v2"); }, "m", default);
        Assert.Equal(("updated", 3), (res.Action, calls));
        repo.ConflictNextWrites = 3;
        var ex = await Assert.ThrowsAsync<V2Exception>(() => RepoMutator.UpdateAsync(repo, "f.md", b => Encoding.UTF8.GetBytes("v3"), "m", default));
        Assert.Equal("git_unavailable", ex.Code);
        Assert.Equal("v2", repo.Text("f.md"));
    }

    // ── the Forgejo contents adapter ────────────────────────────────────────────────────────────

    private static EnrichmentConfig Cfg() => EnrichmentConfig.From(new Dictionary<string, string?>
    {
        ["CERVELLO_FORGEJO_REPO"] = "owner/cervello-map",
        ["CERVELLO_FORGEJO_BASE_BRANCH"] = "main",
    });

    private static ForgejoRepoFiles Adapter(StubHttpMessageHandler h) =>
        new(new HttpClient(h) { BaseAddress = new Uri("https://forgejo.test") }, new StaticBearerProvider("fp"), Cfg());

    [Fact]
    public async Task Forgejo_adapter_lists_directories_and_treats_404_as_empty()
    {
        var h = StubHttpMessageHandler.Custom((req, _) => req.RequestUri!.AbsolutePath.EndsWith("/map/people", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"name":"a.md","path":"map/people/a.md","sha":"s1","type":"file"},{"name":"sub","path":"map/people/sub","sha":"s2","type":"dir"}]""", Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var a = Adapter(h);
        var list = await a.ListAsync("map/people", default);
        Assert.Equal([("a.md", false), ("sub", true)], list.Select(e => (e.Name, e.IsDirectory)));
        Assert.Empty(await a.ListAsync("map/missing", default));
        Assert.Equal("/api/v1/repos/owner/cervello-map/contents/map/people", h.Requests[0].Uri!.AbsolutePath);
        Assert.Contains("ref=main", h.Requests[0].Uri!.Query);
        Assert.All(h.Requests, r => Assert.Equal("fp", r.Bearer));
    }

    [Fact]
    public async Task Forgejo_adapter_reads_base64_content_and_returns_null_for_404()
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("héllo"));
        var h = StubHttpMessageHandler.Custom((req, _) => req.RequestUri!.AbsolutePath.EndsWith("a.md", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"sha":"s1","content":"{{b64[..4]}}\n{{b64[4..]}}","encoding":"base64","size":6}""", Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var a = Adapter(h);
        var f = (await a.ReadAsync("map/people/a.md", default))!;
        Assert.Equal(("s1", "héllo"), (f.Sha, Encoding.UTF8.GetString(f.Bytes)));
        Assert.Null(await a.ReadAsync("map/people/none.md", default));
    }

    [Fact]
    public async Task Forgejo_adapter_creates_with_post_and_updates_with_put_carrying_the_sha()
    {
        var h = StubHttpMessageHandler.Json(HttpStatusCode.Created, """{"content":{"sha":"new"},"commit":{"sha":"c0ffee"}}""");
        var a = Adapter(h);
        var created = await a.WriteAsync("map/people/x.md", Encoding.UTF8.GetBytes("body"), null, "cervello v2: test (claude)", default);
        Assert.Equal(("new", "c0ffee"), (created.Sha, created.Commit));
        Assert.Equal(HttpMethod.Post, h.Requests[0].Method);
        Assert.DoesNotContain("\"sha\"", h.Requests[0].Body);
        Assert.Contains("\"branch\":\"main\"", h.Requests[0].Body);
        Assert.Contains("\"message\":\"cervello v2: test (claude)\"", h.Requests[0].Body);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("body")), h.Requests[0].Body);

        await a.WriteAsync("map/people/x.md", [1], "oldsha", "m", default);
        Assert.Equal(HttpMethod.Put, h.Requests[1].Method);
        Assert.Contains("\"sha\":\"oldsha\"", h.Requests[1].Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task Forgejo_adapter_maps_a_stale_sha_to_a_conflict(HttpStatusCode status)
    {
        var a = Adapter(StubHttpMessageHandler.Status(status));
        await Assert.ThrowsAsync<RepoConflictException>(() => a.WriteAsync("p.md", [1], "stale", "m", default));
    }

    [Fact]
    public async Task Forgejo_adapter_failures_are_unavailable_and_never_carry_a_host_or_url()
    {
        var down = Adapter(StubHttpMessageHandler.Throwing(new HttpRequestException("connect to forgejo.test:443 refused")));
        var ex = await Assert.ThrowsAsync<RepoUnavailableException>(() => down.ReadAsync("x.md", default));
        Assert.DoesNotContain("forgejo", ex.Message);
        var boom = Adapter(StubHttpMessageHandler.Status(HttpStatusCode.InternalServerError, "secret body at https://forgejo.test/x"));
        var ex2 = await Assert.ThrowsAsync<RepoUnavailableException>(() => boom.ListAsync("map/people", default));
        Assert.DoesNotContain("forgejo", ex2.Message);
        Assert.DoesNotContain("secret", ex2.Message);
        var ex3 = await Assert.ThrowsAsync<RepoUnavailableException>(() => boom.WriteAsync("x.md", [1], null, "m", default));
        Assert.DoesNotContain("https", ex3.Message);
    }

    // ── fakes ───────────────────────────────────────────────────────────────────────────────────

    private sealed class ThrowingRepo : IRepoFiles
    {
        public Task<IReadOnlyList<RepoEntry>> ListAsync(string dir, CancellationToken ct) => throw new RepoUnavailableException("down");
        public Task<RepoFile?> ReadAsync(string path, CancellationToken ct) => throw new RepoUnavailableException("down");
        public Task<RepoWriteResult> WriteAsync(string path, byte[] bytes, string? expectedSha, string message, CancellationToken ct) => throw new RepoUnavailableException("down");
    }
}

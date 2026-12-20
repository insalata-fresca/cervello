using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Domain;
using Cervello.Enrichment.Host;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.Pipeline;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.Tests.Memory;
using Cervello.Enrichment.V2;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cervello.Enrichment.Host.Tests;

public sealed class LayerCaptureApiTests
{
    [Theory]
    [InlineData("/capture")]
    [InlineData("/goal?fixture=private")]
    [InlineData("/goal/fixture-private/evidence")]
    public void Capture_paths_are_protected_from_request_diagnostics(string path) =>
        Assert.True(V2GuardLogger.MentionsV2(path));

    [MemFact]
    public async Task Capture_preserves_the_fact_and_validates_every_relation_before_writing()
    {
        await using var layer = await TestLayer.CreateAsync();
        await using var app = await StartAsync(layer);
        using var client = Client(app);
        await AssertError(client, "/capture", new { fact = "Fixture fact", confirm = true },
            HttpStatusCode.BadRequest, "self_unavailable");
        Assert.Equal(0, await layer.Memory.HeadAsync(default));

        await SeedAsync(layer);
        var person = await layer.Memory.RefToEntityAsync("fixture-person", default);
        var thread = await layer.Memory.RefToEntityAsync("thread:fixture-thread", default);
        var before = await layer.Memory.HeadAsync(default);
        const string fact = "  Fixture observation.\nSecond line.  ";
        const string reference = "rec://fixture-capture#part";
        await AssertError(client, "/capture", new { fact, relates_to = new[] { person, "goal:fixture-thread" }, confirm = true },
            HttpStatusCode.BadRequest, "unknown_entity", "fixture-thread");
        var preview = await Post(client, "/capture", new { fact, source_hint = reference, relates_to = new[] { "fixture-person" } });
        Assert.Equal("preview", preview["status"]!.GetValue<string>());
        Assert.Equal(before, await layer.Memory.HeadAsync(default));

        var confirmed = await Post(client, "/capture", new
        {
            fact, source_hint = reference, relates_to = new[] { person, "fixture-person", "person:fixture-person", "thread:fixture-thread" },
            confirm = true, logged_by = "chatgpt",
        });
        Assert.Equal("deposited", confirmed["status"]!.GetValue<string>());
        Assert.Null(confirmed["commit"]);
        Assert.StartsWith("layer:change_set/", confirmed["path"]!.GetValue<string>());
        Assert.Equal(before + 1, await layer.Memory.HeadAsync(default));

        foreach (var entity in new[] { person, thread })
        {
            var claims = await Statements(layer, entity!);
            var note = Assert.Single(claims["note"]!.AsArray())!;
            Assert.Equal(fact, note["value"]!["text"]!.GetValue<string>());
            Assert.Equal("declared", note["basis"]!.GetValue<string>());
            Assert.Equal("accepted", note["review"]!.GetValue<string>());
            var explanation = await layer.Memory.ExplainAsync(new JsonObject { ["statement"] = note["id"]!.DeepClone() }, default);
            var evidence = explanation["statement"]!["evidence"]!.AsArray();
            Assert.Equal(2, evidence.Count);
            var statement = Assert.Single(evidence, e => e!["kind"]!.GetValue<string>() == "operator_statement");
            Assert.Equal(fact, statement!["wording"]!.GetValue<string>());
            Assert.Equal("chatgpt", statement["interface"]!.GetValue<string>());
            Assert.Equal("2026-12-02", statement["said_at"]!.GetValue<string>());
            var pointer = Assert.Single(evidence, e => e!["kind"]!.GetValue<string>() == "reference");
            Assert.Equal(reference, pointer!["ref"]!.GetValue<string>());
        }

        await Post(client, "/capture", new { fact = "Fixture observation about self.", confirm = true });
        var own = await Statements(layer, (await layer.Memory.RefToEntityAsync("fixture-self", default))!);
        Assert.Equal("Fixture observation about self.", own["note"]![0]!["value"]!["text"]!.GetValue<string>());
    }

    [MemFact]
    public async Task Capture_reasserts_retracted_notes_and_an_existing_note_spends_no_revision()
    {
        await using var layer = await TestLayer.CreateAsync();
        await SeedAsync(layer);
        await using var app = await StartAsync(layer);
        using var client = Client(app);
        var entity = (await layer.Memory.RefToEntityAsync("fixture-self", default))!;
        // A surrogate pair straddles the wording limit. The note itself retains the full fact.
        var fact = new string('x', 1999) + "🚀 fixture suffix";
        var body = new { fact, source_hint = "Fixture original hint", confirm = true };
        await Post(client, "/capture", body);
        var note = Assert.Single((await Statements(layer, entity))["note"]!.AsArray())!;
        var originalId = note["id"]!.GetValue<string>();
        var explanation = await layer.Memory.ExplainAsync(new JsonObject { ["statement"] = originalId }, default);
        Assert.Equal(fact, note["value"]!["text"]!.GetValue<string>());
        Assert.Equal(fact[..1999], explanation["statement"]!["evidence"]![0]!["wording"]!.GetValue<string>());

        var before = await layer.Memory.HeadAsync(default);
        var repeated = await Post(client, "/capture", body with { source_hint = "Fixture different hint" });
        Assert.Equal("unchanged", repeated["status"]!.GetValue<string>());
        Assert.Null(repeated["path"]);
        Assert.Equal(before, await layer.Memory.HeadAsync(default));
        await Retract(layer, originalId);
        var restored = await Post(client, "/capture", body);
        Assert.Equal("deposited", restored["status"]!.GetValue<string>());
        note = Assert.Single((await Statements(layer, entity))["note"]!.AsArray())!;
        Assert.NotEqual(originalId, note["id"]!.GetValue<string>());
        Assert.Equal(fact, note["value"]!["text"]!.GetValue<string>());
        Assert.Equal(before + 2, await layer.Memory.HeadAsync(default));
        Assert.Equal("unchanged", (await Post(client, "/capture", body))["status"]!.GetValue<string>());
        Assert.Equal(before + 2, await layer.Memory.HeadAsync(default));
    }

    [MemFact]
    public async Task Set_goal_preserves_omitted_status_and_reasserts_missing_claims()
    {
        await using var layer = await TestLayer.CreateAsync();
        await SeedAsync(layer);
        await using var app = await StartAsync(layer);
        using var client = Client(app);
        const string name = "Fixture portfolio goal";
        const string reference = "goal:fixture-portfolio-goal";
        var body = new
        {
            name, status = "active", objective = "Fixture objective.", horizon = "Fixture horizon.",
            next_steps = new[] { "Fixture step.", "Fixture objective." }, tags = new[] { "fixture-tag" },
            people = new[] { "fixture-person", "fixture-unknown" }, threads = new[] { "fixture-thread", "person:fixture-person" },
            confirm = true, logged_by = "claude",
        };
        var before = await layer.Memory.HeadAsync(default);
        var preview = await Post(client, "/goal", body with { confirm = false });
        Assert.Equal("preview", preview["status"]!.GetValue<string>());
        Assert.Equal(new[] { "fixture-unknown", "person:fixture-person" },
            preview["unresolved"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Equal(before, await layer.Memory.HeadAsync(default));
        Assert.Null(await layer.Memory.RefToEntityAsync(reference, default));

        var results = await Task.WhenAll(Post(client, "/goal", body), Post(client, "/goal", body));
        Assert.Equal(new[] { "created", "unchanged" }, results.Select(r => r["status"]!.GetValue<string>()).Order());
        var created = Assert.Single(results, r => r["status"]!.GetValue<string>() == "created");
        Assert.StartsWith("layer:goal/", created["path"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(preview["unresolved"], created["unresolved"]));
        Assert.Null(Assert.Single(results, r => r["status"]!.GetValue<string>() == "unchanged")["path"]);
        Assert.Equal(before + 1, await layer.Memory.HeadAsync(default));

        var id = await layer.Memory.RefToEntityAsync(reference, default);
        Assert.NotNull(id);
        var claims = await Statements(layer, id);
        Assert.Equal(new[] { "horizon", "next_step", "next_step", "objective" },
            claims["note"]!.AsArray().Select(n => n!["qualifiers"]!["section"]!.GetValue<string>()).Order());
        Assert.Equal(2, claims["goal.relates_to"]!.AsArray().Count);
        Assert.Single(claims["dossier.tag"]!.AsArray());
        var objective = Assert.Single(claims["note"]!.AsArray(), n => n!["qualifiers"]!["section"]!.GetValue<string>() == "objective")!;
        var original = objective["id"]!.GetValue<string>();
        var explanation = await layer.Memory.ExplainAsync(new JsonObject { ["statement"] = original }, default);
        Assert.Equal("claude", explanation["statement"]!["evidence"]![0]!["interface"]!.GetValue<string>());

        var pack = await Post(client, "/context-pack", new { intent = "portfolio" });
        var portfolio = Assert.Single(pack["sections"]!.AsArray(), s => s!["section"]!.GetValue<string>() == "portfolio");
        Assert.Contains(name, portfolio!.ToJsonString());

        var obj = await client.GetFromJsonAsync<JsonObject>($"/object?kind=goal&id={reference}");
        Assert.Equal(name, obj!["frontmatter"]!["name"]!.GetValue<string>());
        Assert.Equal("active", obj["frontmatter"]!["status"]!.GetValue<string>());
        Assert.Contains("Fixture objective.", obj["body_markdown"]!.GetValue<string>());

        layer.Clock.NowLocal = layer.Clock.NowLocal.AddDays(1);
        Assert.Equal("unchanged", (await Post(client, "/goal", body))["status"]!.GetValue<string>());
        Assert.Equal("unchanged", (await Post(client, "/goal", new { name, confirm = true }))["status"]!.GetValue<string>());
        Assert.Equal(before + 1, await layer.Memory.HeadAsync(default));
        await Post(client, "/goal", body with { status = "paused" });
        obj = await client.GetFromJsonAsync<JsonObject>($"/object?kind=goal&id={reference}");
        Assert.Equal("paused", obj!["frontmatter"]!["status"]!.GetValue<string>());
        await Post(client, "/goal", new { name, next_steps = new[] { "Fixture follow-up." }, confirm = true });
        obj = await client.GetFromJsonAsync<JsonObject>($"/object?kind=goal&id={reference}");
        Assert.Equal("paused", obj!["frontmatter"]!["status"]!.GetValue<string>());
        Assert.Contains("Fixture follow-up.", obj["body_markdown"]!.GetValue<string>());
        claims = await Statements(layer, id);
        Assert.Equal("paused", Assert.Single(claims["status"]!.AsArray())!["value"]!["text"]!.GetValue<string>());

        await Retract(layer, original);
        var restoredResponse = await Post(client, "/goal", body with { status = "paused" });
        Assert.Equal("updated", restoredResponse["status"]!.GetValue<string>());
        await Post(client, "/goal", body);

        obj = await client.GetFromJsonAsync<JsonObject>($"/object?kind=goal&id={reference}");
        Assert.Equal("active", obj!["frontmatter"]!["status"]!.GetValue<string>());
        claims = await Statements(layer, id);
        Assert.Equal("active", Assert.Single(claims["status"]!.AsArray())!["value"]!["text"]!.GetValue<string>());
        var restored = Assert.Single(claims["note"]!.AsArray(), n => n!["qualifiers"]!["section"]!.GetValue<string>() == "objective")!;
        Assert.NotEqual(original, restored["id"]!.GetValue<string>());
        Assert.Equal("Fixture objective.", restored["value"]!["text"]!.GetValue<string>());
        Assert.Equal("preview", (await Post(client, "/goal", body with { confirm = false }))["status"]!.GetValue<string>());
        Assert.Equal("unchanged", (await Post(client, "/goal", body))["status"]!.GetValue<string>());
        Assert.Equal(before + 6, await layer.Memory.HeadAsync(default));
    }

    [MemTheory]
    [InlineData(null, "note")]
    [InlineData("decision", "decision")]
    public async Task Goal_evidence_is_a_dated_event_linked_on_the_goal_timeline(string? kind, string expectedKind)
    {
        await using var layer = await TestLayer.CreateAsync();
        await using var app = await StartAsync(layer);
        using var client = Client(app);
        await Post(client, "/goal", new { name = "Fixture movement goal", confirm = true });

        const string endpoint = "/goal/fixture-movement-goal/evidence";
        const string source = "drive://fixture-source";
        const string fact = "Fixture milestone completed.";
        const string date = "2026-12-01";
        var before = await layer.Memory.HeadAsync(default);
        await AssertError(client, "/goal/fixture-unknown/evidence", new { evidence_ref = source, fact, date, confirm = true },
            HttpStatusCode.NotFound, "unknown_goal", "fixture");
        await AssertError(client, endpoint, new { evidence_ref = source, fact, confirm = true }, HttpStatusCode.BadRequest, "date_required");
        var body = new { evidence_ref = source, fact, date, kind, confirm = false, logged_by = "chatgpt" };
        Assert.Equal("preview", (await Post(client, endpoint, body))["status"]!.GetValue<string>());
        Assert.Equal(before, await layer.Memory.HeadAsync(default));

        var saved = await Post(client, endpoint, body with { confirm = true });
        Assert.Equal("linked", saved["status"]!.GetValue<string>());
        Assert.StartsWith("layer:event/", saved["path"]!.GetValue<string>());
        Assert.Null(saved["pr_branch"]);
        Assert.Equal(before + 2, await layer.Memory.HeadAsync(default)); // base event first, then about links
        await Post(client, endpoint, body with { confirm = true });
        Assert.Equal(before + 2, await layer.Memory.HeadAsync(default));

        var timeline = await client.GetFromJsonAsync<JsonObject>("/timeline?anchor=goal:fixture-movement-goal");
        var line = Assert.Single(timeline!["lines"]!.AsArray())!;
        Assert.Equal(date, line["date"]!.GetValue<string>());
        Assert.Equal(expectedKind, line["kind"]!.GetValue<string>());
        Assert.Equal(fact, line["fact"]!.GetValue<string>());
        Assert.Equal(fact, line["text"]!.GetValue<string>());
        Assert.Equal(source, line["source"]!.GetValue<string>());
        Assert.Contains(line["links"]!.AsArray(), link => link!.GetValue<string>() == "goal:fixture-movement-goal");
        var id = await layer.Memory.RefToEntityAsync("goal:fixture-movement-goal", default);
        var events = await layer.Memory.EventsAsync(id, new DateTime(2026, 12, 1), new DateTime(2026, 12, 2), null, null, 10, false, default);
        Assert.Equal("chatgpt", Assert.Single(events).LoggedBy);
    }

    [MemFact]
    public async Task Evidence_with_the_same_long_prefix_produces_two_events()
    {
        await using var layer = await TestLayer.CreateAsync();
        await using var app = await StartAsync(layer);
        using var client = Client(app);
        await Post(client, "/goal", new { name = "Fixture long movement", confirm = true });
        const string route = "/goal/fixture-long-movement/evidence";
        var prefix = new string('x', 120);
        var body = new { evidence_ref = "rec://fixture", date = "2026-12-01", fact = prefix + " first", confirm = true };
        var first = await Post(client, route, body);
        var second = await Post(client, route, body with { fact = prefix + " second" });
        Assert.NotEqual(first["path"]!.GetValue<string>(), second["path"]!.GetValue<string>());
        var timeline = await client.GetFromJsonAsync<JsonObject>("/timeline?anchor=goal:fixture-long-movement");
        Assert.Equal(new[] { prefix + " first", prefix + " second" },
            timeline!["lines"]!.AsArray().Select(line => line!["text"]!.GetValue<string>()).Order());
    }

    [MemFact]
    public async Task Goal_reasserts_identical_wording_in_separate_sections_after_date_ranged_retractions()
    {
        await using var layer = await TestLayer.CreateAsync();
        await using var app = await StartAsync(layer);
        using var client = Client(app);
        const string wording = "Fixture shared wording.";
        var body = new { name = "Fixture section goal", objective = wording, next_steps = new[] { wording }, confirm = true };
        await Post(client, "/goal", body);
        var id = (await layer.Memory.RefToEntityAsync("goal:fixture-section-goal", default))!;
        var notes = (await Statements(layer, id))["note"]!.AsArray();
        foreach (var note in notes)
            await Retract(layer, note!["id"]!.GetValue<string>(), new JsonObject { ["from"] = "2026-12-02", ["to"] = "2026-12-03" });

        Assert.Equal("updated", (await Post(client, "/goal", body))["status"]!.GetValue<string>());
        var effective = await layer.Memory.CaptureClaimsAsync(await layer.Memory.HeadAsync(default),
            new DateOnly(2026, 12, 2), [id], ["note"], default);
        Assert.Equal(new[] { "next_step", "objective" },
            effective.Where(n => !n.RetractedToday).Select(n => n.Section).Order());
    }

    private static Task<JsonObject> Retract(TestLayer layer, string statement, JsonNode? range = null) => layer.Remember(new JsonObject
    {
        ["idempotency_key"] = "fixture-retract:" + statement,
        ["operations"] = new JsonArray(new JsonObject { ["op"] = "retract", ["target"] = statement, ["range"] = range ?? JsonValue.Create("whole") }),
        ["evidence"] = new JsonArray(new JsonObject
        {
            ["kind"] = "operator_statement", ["wording"] = "Fixture retraction", ["said_at"] = "2026-12-02",
        }),
    });

    private static Task<JsonObject> SeedAsync(TestLayer layer) => layer.Remember(new JsonObject
    {
        ["idempotency_key"] = "capture-fixtures",
        ["evidence"] = new JsonArray(new JsonObject
        {
            ["kind"] = "operator_statement", ["wording"] = "Fixture evidence", ["said_at"] = "2026-12-02",
        }),
        ["operations"] = new JsonArray(
            NamedEntity("person", "fixture-person"), NamedEntity("thread", "thread:fixture-thread"),
            new JsonObject
            {
                ["op"] = "assert", ["subject"] = Key("person", "fixture-self"), ["predicate"] = "self",
                ["value"] = new JsonObject { ["none"] = true }, ["basis"] = "declared",
            }),
    });

    private static JsonObject NamedEntity(string kind, string reference) => new()
    {
        ["op"] = "assert", ["subject"] = Key(kind, reference), ["predicate"] = "name",
        ["value"] = new JsonObject { ["text"] = reference }, ["basis"] = "declared",
    };

    private static JsonObject Key(string kind, string reference) => new()
    {
        ["key"] = new JsonObject { ["ns"] = "slug", ["key"] = reference },
        ["create"] = new JsonObject { ["kind"] = kind },
    };

    private static async Task<JsonObject> Statements(TestLayer layer, string id)
    {
        var recall = await layer.Memory.RecallAsync(new JsonObject { ["entities"] = new JsonArray(id) }, default);
        return recall["entities"]![0]!["statements"]!.AsObject();
    }

    private static HttpClient Client(WebApplication app)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-bearer");
        return client;
    }

    private static async Task<JsonObject> Post(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        var result = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.True(response.IsSuccessStatusCode, result.ToJsonString());
        return result;
    }

    private static async Task AssertError(HttpClient client, string path, object body, HttpStatusCode status, string code,
        string? privateText = null)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        Assert.Equal(status, response.StatusCode);
        var error = await response.Content.ReadAsStringAsync();
        Assert.Contains(code, error);
        if (privateText is not null) Assert.DoesNotContain(privateText, error);
    }

    private static async Task<WebApplication> StartAsync(TestLayer layer)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new MemoryOptions { Enabled = true, Connection = layer.ConnectionString });
        builder.Services.AddSingleton<IMemory>(layer.Memory);
        builder.Services.AddSingleton<IV2Clock>(layer.Clock);
        builder.Services.AddSingleton<IIndexerSearch, EmptyIndex>();
        builder.Services.AddSingleton<IOpenPointStore, InMemoryOpenPointStore>();
        builder.Services.AddSingleton<IOpenPointsAuthGate>(new TokenOpenPointsAuthGate("fixture-bearer"));
        var cfg = EnrichmentConfig.From(new Dictionary<string, string?>());
        builder.Services.AddCervelloContextPack(cfg);
        builder.Services.AddCervelloV2(cfg, key => key is "CERVELLO_LAYER_WRITES" or "CERVELLO_MEM_ENABLED" ? "true" : null);
        builder.Services.AddSingleton<CaptureService>(_ => throw new InvalidOperationException("legacy capture was resolved"));
        builder.Services.AddSingleton<GoalService>(_ => throw new InvalidOperationException("legacy goal writer was resolved"));
        var app = builder.Build();
        app.MapCapture();
        app.MapContextPack(30_000);
        await app.StartAsync();
        return app;
    }

    private sealed class EmptyIndex : IIndexerSearch
    {
        public Task<IReadOnlyList<IndexerHit>> SearchAsync(string query, string? kind, int? limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IndexerHit>>([]);
    }
}

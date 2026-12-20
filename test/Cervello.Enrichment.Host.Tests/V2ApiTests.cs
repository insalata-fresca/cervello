using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cervello.Enrichment;
using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Host;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.Tests.V2;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cervello.Enrichment.Host.Tests;

/// <summary>
/// The nine /v2/ routes over a real in-process server (<see cref="V2Api"/>): bearer gate, wire shapes, status
/// codes, every machine error code of the contract, the size and time limits, idempotency and the content-free
/// posture. Everything runs against the in-memory repository with the fixture store of contract 9.1.
/// </summary>
public sealed class V2ApiTests
{
    private const string Token = "cervello-v2-token";

    private sealed class Harness : IDisposable
    {
        public TestServer Server { get; }
        public HttpClient Client { get; }
        public IRepoFiles Repo { get; }
        public InMemoryRepoFiles? Memory => Repo as InMemoryRepoFiles;
        public CapturingLoggerProvider Logs { get; } = new();

        public Harness(IRepoFiles? repo = null, string gateToken = Token, TimeSpan? budget = null)
        {
            Repo = repo ?? V2Fixtures.Store();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(Logs);
            builder.Services.AddSingleton<IOpenPointsAuthGate>(new TokenOpenPointsAuthGate(gateToken));
            builder.Services.AddSingleton(Repo);
            builder.Services.AddSingleton<IV2Clock>(new FixedV2Clock(V2Fixtures.Clock));
            if (budget is not null) builder.Services.AddSingleton(new V2Options { RequestBudget = budget.Value });
            builder.Services.AddCervelloV2(EnrichmentConfig.From(new Dictionary<string, string?>()));
            var app = builder.Build();
            app.MapV2();
            app.Start();
            Server = app.GetTestServer();
            Client = Server.CreateClient();
        }

        public Task<HttpResponseMessage> Send(HttpMethod method, string path, string? json = null, string? bearer = Token)
        {
            var req = new HttpRequestMessage(method, path);
            if (json is not null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            if (bearer is not null) req.Headers.Add("Authorization", $"Bearer {bearer}");
            return Client.SendAsync(req);
        }

        public Task<HttpResponseMessage> Post(string path, JsonNode body) => Send(HttpMethod.Post, path, body.ToJsonString());
        public Task<HttpResponseMessage> Post(string path, string json) => Send(HttpMethod.Post, path, json);
        public Task<HttpResponseMessage> Get(string path) => Send(HttpMethod.Get, path);

        public void Dispose() { Client.Dispose(); Server.Dispose(); }
    }

    private static async Task<JsonNode> Body(HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync())!;

    private static async Task Expect(HttpResponseMessage r, int status, string? error = null, string? code = null)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True((int)r.StatusCode == status, $"expected {status} but was {(int)r.StatusCode}: {text}");
        Assert.StartsWith("application/json", r.Content.Headers.ContentType?.MediaType ?? "");
        if (error is null) return;
        var b = JsonNode.Parse(text)!;
        Assert.Equal(error, b["error"]!.GetValue<string>());
        Assert.Equal(code, b["code"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(b["note"]!.GetValue<string>()));
    }

    // ── auth: same gate as the existing routes, fail closed ─────────────────────────────────────

    public static IEnumerable<object[]> AllRoutes() =>
    [
        ["GET", "/v2/guide/ingest"],
        ["POST", "/v2/people/resolve"],
        ["GET", "/v2/people/marta-rinaldi"],
        ["POST", "/v2/people/upsert"],
        ["POST", "/v2/timeline/log"],
        ["GET", "/v2/timeline/events"],
        ["POST", "/v2/transcripts/open"],
        ["POST", "/v2/transcripts/render"],
        ["POST", "/v2/transcripts/commit"],
    ];

    [Fact]
    public void There_are_nine_routes() => Assert.Equal(9, AllRoutes().Count());

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Every_route_without_a_bearer_is_401(string method, string path)
    {
        using var h = new Harness();
        var r = await h.Send(new HttpMethod(method), path, method == "POST" ? "{}" : null, bearer: null);
        await Expect(r, 401);
        var b = await Body(r);
        Assert.Equal("unauthorized", b["error"]!.GetValue<string>());
        Assert.Equal("missing_bearer", b["note"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Every_route_with_a_wrong_bearer_is_401(string method, string path)
    {
        using var h = new Harness();
        var r = await h.Send(new HttpMethod(method), path, method == "POST" ? "{}" : null, bearer: "nope");
        await Expect(r, 401);
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task An_empty_gate_token_fails_closed_on_every_route(string method, string path)
    {
        using var h = new Harness(gateToken: "");
        var r = await h.Send(new HttpMethod(method), path, method == "POST" ? "{}" : null, bearer: "anything");
        await Expect(r, 401);
        Assert.Equal("gate_not_configured", (await Body(r))["note"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_unauthorised_call_never_touches_the_repository()
    {
        var repo = new InMemoryRepoFiles();
        using var h = new Harness(repo);
        await h.Send(HttpMethod.Post, "/v2/transcripts/commit", V2Fixtures.Text("commit.request.json"), bearer: null);
        Assert.Equal(0, repo.ListCalls + repo.ReadCalls);
        Assert.Empty(repo.Writes);
    }

    // ── guide ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Guide_route_serves_the_builtin_text_and_404s_an_unknown_task()
    {
        using var h = new Harness();
        var ok = await h.Get("/v2/guide/people");
        await Expect(ok, 200);
        var b = await Body(ok);
        Assert.Equal(["task", "version", "source", "text"], b.AsObject().Select(p => p.Key));
        Assert.Equal("builtin", b["source"]!.GetValue<string>());
        await Expect(await h.Get("/v2/guide/zzz"), 404, "not_found", "unknown_task");
    }

    // ── resolve, get, upsert, timeline over the wire ────────────────────────────────────────────

    [Fact]
    public async Task Resolve_returns_the_contract_example()
    {
        using var h = new Harness();
        var r = await h.Post("/v2/people/resolve", """{ "names": ["Paolo", "Marta"], "context_slugs": [], "limit": 5 }""");
        await Expect(r, 200);
        JsonAssert.Equal(V2Fixtures.Json("resolve-cases.json")["cases"]![12]!["expected"], await Body(r));
    }

    [Fact]
    public async Task People_get_reads_the_query_parameters()
    {
        using var h = new Harness(V2Fixtures.StoreAfterNoneCommit());
        var r = await h.Get("/v2/people/marta-rinaldi?include_body=false&events=0");
        await Expect(r, 200);
        var b = await Body(r);
        Assert.Null(b["body"]);
        Assert.Empty(b["recent_events"]!.AsArray());
        Assert.Equal("Marta Rinaldi", b["person"]!["name"]!.GetValue<string>());
        await Expect(await h.Get("/v2/people/ghost"), 404, "not_found", "unknown_person");
        await Expect(await h.Get("/v2/people/marta-rinaldi?include_body=maybe"), 400, "bad_request", "invalid_field");
        await Expect(await h.Get("/v2/people/marta-rinaldi?events=99"), 400, "bad_request", "invalid_field");
        await Expect(await h.Get("/v2/people/marta-rinaldi?events=x"), 400, "bad_request", "invalid_field");
    }

    [Fact]
    public async Task Upsert_over_the_wire_is_created_then_unchanged()
    {
        using var h = new Harness();
        const string body = """{ "name": "Chiara Fontana", "org": "Acme Legal", "bio": "Counsel.", "source": "chat://claude/2026-12-02", "logged_by": "claude", "confirm": true }""";
        var first = await Body(await h.Post("/v2/people/upsert", body));
        Assert.Equal("created", first["status"]!.GetValue<string>());
        var second = await Body(await h.Post("/v2/people/upsert", body));
        Assert.Equal("unchanged", second["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Timeline_log_and_events_over_the_wire()
    {
        using var h = new Harness();
        var log = await Body(await h.Post("/v2/timeline/log",
            """{ "at": "2026-12-02T10:15", "kind": "decision", "title": "Marta approves", "text": "Signed.", "people": ["marta-rinaldi"], "source": "chat://claude/2026-12-02", "logged_by": "chatgpt", "confirm": true }"""));
        Assert.Equal("created", log["status"]!.GetValue<string>());
        var q = await Body(await h.Get("/v2/timeline/events?person=marta-rinaldi&kind=decision&q=APPROVES&limit=5&order=asc&from=2026-12-01&to=2026-12-31"));
        Assert.Equal(1, q["count"]!.GetValue<int>());
        Assert.Equal("chatgpt:cervello_timeline_log @ 2026-12-02T09:12", q["events"]![0]!["logged"]!.GetValue<string>());
        await Expect(await h.Get("/v2/timeline/events?limit=abc"), 400, "bad_request", "invalid_field");
        await Expect(await h.Get("/v2/timeline/events?person=ghost"), 404, "not_found", "unknown_person");
    }

    // ── the transcript flow over the wire, against the fixtures ─────────────────────────────────

    [Fact]
    public async Task Open_render_commit_over_the_wire_reproduce_the_fixtures_and_the_repository_state()
    {
        using var h = new Harness();
        var open = await h.Send(HttpMethod.Post, "/v2/transcripts/open", V2Fixtures.Text("open.request.json"));
        await Expect(open, 200);
        JsonAssert.Equal(V2Fixtures.Json("open.response.json"), await Body(open));

        var render = await h.Send(HttpMethod.Post, "/v2/transcripts/render", V2Fixtures.Text("render.request.json"));
        await Expect(render, 200);
        var rb = await Body(render);
        JsonAssert.Equal(V2Fixtures.Json("render.response.json"), rb);
        Assert.Equal(V2Fixtures.Text("attributed.md"), rb["attributed_md"]!.GetValue<string>());
        Assert.Equal(V2Fixtures.Text("decisions.json"), rb["decisions_json"]!.GetValue<string>());
        Assert.Empty(h.Memory!.Writes); // render writes nothing

        var commit = await h.Send(HttpMethod.Post, "/v2/transcripts/commit", V2Fixtures.Text("commit.request.json"));
        await Expect(commit, 200);
        JsonAssert.Equal(V2Fixtures.Json("commit.response.json"), await Body(commit));
        foreach (var path in new[] { "transcripts/2026/2026-12-01_0931_marta-paolo.md", "map/timeline/2026-12.md", "map/people/marta-rinaldi.md", "map/people/paolo-bianchi.md" })
            Assert.Equal(V2Fixtures.Text("expected/" + path), h.Memory.Text(path));
        Assert.Equal(4, h.Memory.Writes.Count);

        var again = await Body(await h.Send(HttpMethod.Post, "/v2/transcripts/commit", V2Fixtures.Text("commit.request.json")));
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(4, h.Memory.Writes.Count);
    }

    [Fact]
    public async Task Render_none_and_the_needs_review_commit_and_reopen_over_the_wire()
    {
        using var h = new Harness();
        var req = V2Fixtures.Json("render.request.json").AsObject();
        req["mode"] = "none";
        req.Remove("decisions");
        var none = await Body(await h.Post("/v2/transcripts/render", req));
        JsonAssert.Equal(V2Fixtures.Json("render.none.response.json"), none);

        await Expect(await h.Send(HttpMethod.Post, "/v2/transcripts/commit", V2Fixtures.Text("commit.none.request.json")), 200);
        Assert.Equal(V2Fixtures.Text("expected.none/map/timeline/2026-12.md"), h.Memory!.Text("map/timeline/2026-12.md"));

        var reopen = await h.Send(HttpMethod.Post, "/v2/transcripts/open", V2Fixtures.Text("reopen.request.json"));
        await Expect(reopen, 200);
        JsonAssert.Equal(V2Fixtures.Json("reopen.response.json"), await Body(reopen));
    }

    [Fact]
    public async Task Non_ascii_text_survives_the_wire_byte_for_byte()
    {
        using var h = new Harness();
        var json = V2Fixtures.Text("commit.request.json");
        Assert.Contains("é", V2Fixtures.Text("people/frederic-aubert.md"));
        var commit = await h.Send(HttpMethod.Post, "/v2/transcripts/commit", json);
        await Expect(commit, 200);
        var open = await Body(await h.Send(HttpMethod.Post, "/v2/transcripts/open",
            JsonSerializer.Serialize(new { title = "Dec 1 at 09:31 Frédéric", mtime = "2026-12-02T08:00:00Z", text = "[Speaker 1]\nCafé \u2014 李\n" })));
        Assert.Equal("Café \u2014 李", open["blocks"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("frederic-aubert", open["participants"]![0]!["slug"]!.GetValue<string>());
    }

    // ── every machine error code of the contract ────────────────────────────────────────────────

    private static string Req(string fixture, Action<JsonObject> edit)
    {
        var o = V2Fixtures.Json(fixture).AsObject();
        edit(o);
        return o.ToJsonString();
    }

    public static IEnumerable<object[]> ErrorCases()
    {
        yield return new object[] { "invalid_json", 400, "bad_request", "POST", "/v2/people/resolve", "{not json" };
        yield return new object[] { "invalid_json", 400, "bad_request", "POST", "/v2/timeline/log", "[1,2]" };
        yield return new object[] { "missing_field", 400, "bad_request", "POST", "/v2/people/resolve", "{}" };
        yield return new object[] { "invalid_field", 400, "bad_request", "POST", "/v2/people/resolve", """{"names":[]}""" };
        yield return new object[] { "invalid_field", 400, "bad_request", "POST", "/v2/people/resolve", """{"names":["x"],"unknown_key":1}""" };
        yield return new object[] { "unknown_person", 400, "bad_request", "POST", "/v2/people/resolve", """{"names":["x"],"context_slugs":["ghost"]}""" };
        yield return new object[] { "unknown_person", 404, "not_found", "GET", "/v2/people/ghost", null! };
        yield return new object[] { "unknown_task", 404, "not_found", "GET", "/v2/guide/zzz", null! };
        yield return new object[] { "unknown_transcript", 404, "not_found", "POST", "/v2/transcripts/open", """{"transcript_id":"2026-12-01_0931_marta-paolo","text":"x"}""" };
        yield return new object[] { "transcript_too_large", 400, "bad_request", "POST", "/v2/transcripts/open",
            JsonSerializer.Serialize(new { title = "t", mtime = "2026-12-02T08:00:00Z", text = new string('a', 786433) }) };
        yield return new object[] { "transcript_too_many_blocks", 400, "bad_request", "POST", "/v2/transcripts/open",
            JsonSerializer.Serialize(new { title = "t", mtime = "2026-12-02T08:00:00Z", text = string.Concat(Enumerable.Repeat("a\n\n", 5001)) }) };
        yield return new object[] { "bad_decisions", 400, "bad_request", "POST", "/v2/transcripts/render", Req("render.request.json", o => o["decisions"]!["version"] = 2) };
        yield return new object[] { "id_mismatch", 400, "bad_request", "POST", "/v2/transcripts/render", Req("render.request.json", o => o["decisions"]!["transcript_id"] = "2026-12-01_0931_zzz") };
        yield return new object[] { "id_mismatch", 400, "bad_request", "POST", "/v2/transcripts/commit", Req("commit.request.json", o => o["recorded_at"] = "2026-12-01T10:00") };
        yield return new object[] { "attributed_mismatch", 400, "bad_request", "POST", "/v2/transcripts/commit", Req("commit.request.json", o => o["title"] = "Other") };
        yield return new object[] { "attributed_too_large", 400, "bad_request", "POST", "/v2/transcripts/commit", Req("commit.request.json", o => o["attributed_md"] = new string('a', 1048577)) };
        yield return new object[] { "name_change_not_supported", 400, "bad_request", "POST", "/v2/people/upsert", """{"slug":"marta-rinaldi","name":"Someone Else"}""" };
        yield return new object[] { "bio_on_existing", 400, "bad_request", "POST", "/v2/people/upsert", """{"name":"Marta Rinaldi","bio":"new bio","source":"chat://claude/2026-12-02"}""" };
        yield return new object[] { "source_invalid", 400, "bad_request", "POST", "/v2/timeline/log",
            """{"kind":"note","title":"t","text":"x","source":"bogus://x"}""" };
        yield return new object[] { "kind_invalid", 400, "bad_request", "POST", "/v2/timeline/log",
            """{"kind":"transcript","title":"t","text":"x","source":"chat://claude/2026-12-02"}""" };
        yield return new object[] { "window_too_large", 400, "bad_request", "GET", "/v2/timeline/events?from=2020-01-01&to=2026-12-31", null! };
    }

    [Theory]
    [MemberData(nameof(ErrorCases))]
    public async Task Error_envelope_and_code(string code, int status, string error, string method, string path, string? body)
    {
        using var h = new Harness();
        var r = await h.Send(new HttpMethod(method), path, body);
        await Expect(r, status, error, code);
        var b = await Body(r);
        Assert.All(b.AsObject().Select(p => p.Key), k => Assert.Contains(k, new[] { "error", "code", "note", "details" }));
    }

    [Fact]
    public async Task Error_codes_that_need_state_id_conflict_slug_taken_attributed_too_large()
    {
        using var h = new Harness();
        await Expect(await h.Send(HttpMethod.Post, "/v2/transcripts/commit", V2Fixtures.Text("commit.request.json")), 200);
        var other = new string('b', 64);
        var conflicting = Req("commit.request.json", o =>
        {
            o["raw_sha256"] = other;
            o["attributed_md"] = V2Fixtures.Text("attributed.md").Replace("raw_sha256: 8b78bdd8e8eb8d9c388f5e500bc3b2526507c8d3f46afd95072b39adc68a7152", "raw_sha256: " + other);
        });
        await Expect(await h.Send(HttpMethod.Post, "/v2/transcripts/commit", conflicting), 400, "bad_request", "id_conflict");

        h.Memory!.Seed("map/people/anna-rossi.md", "---\ntype: person\nname: Anna Maria Rossi\naliases: []\nupdated: 2026-01-01\n---\n\n# Anna Maria Rossi\n");
        await Expect(await h.Post("/v2/people/upsert", """{"name":"Anna Rossi"}"""), 400, "bad_request", "slug_taken");

        var render = new JsonObject
        {
            ["title"] = "Dec 1 at 09.31 Marta", ["mtime"] = "2026-12-02T08:00:00Z", ["text"] = string.Concat(Enumerable.Repeat("xx\n\n", 5000)), ["mode"] = "decisions",
            ["decisions"] = new JsonObject
            {
                ["version"] = 1, ["transcript_id"] = "2026-12-01_0931_marta", ["participants"] = new JsonArray(),
                ["replacements"] = new JsonArray(new JsonObject { ["find"] = "x", ["replace"] = new string('y', 200) }),
            },
        };
        await Expect(await h.Post("/v2/transcripts/render", render), 400, "bad_request", "attributed_too_large");
    }

    [Fact]
    public async Task A_store_outage_is_502_upstream_git_unavailable()
    {
        var repo = V2Fixtures.Store();
        using var h = new Harness(repo);
        repo.FailWritesAfter = 0;
        var r = await h.Post("/v2/people/upsert", """{"name":"Chiara Fontana","confirm":true}""");
        await Expect(r, 502, "upstream", "git_unavailable");

        using var down = new Harness(new ThrowingRepo(new RepoUnavailableException("forge.example.com:443 refused")));
        var r2 = await down.Post("/v2/people/resolve", """{"names":["Marta"]}""");
        await Expect(r2, 502, "upstream", "git_unavailable");
        Assert.DoesNotContain("example.com", await r2.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_request_budget_is_enforced_with_504_timeout()
    {
        using var h = new Harness(new SlowRepo(V2Fixtures.Store(), TimeSpan.FromSeconds(10)), budget: TimeSpan.FromMilliseconds(150));
        var started = DateTime.UtcNow;
        var r = await h.Post("/v2/people/resolve", """{"names":["Marta"]}""");
        await Expect(r, 504, "upstream", "timeout");
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task The_default_budget_is_sixty_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), new V2Options().RequestBudget);
        Assert.Equal(TimeSpan.FromSeconds(30), new V2Options().ListingTtl);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task An_unexpected_fault_is_500_internal_without_leaking_its_message()
    {
        using var h = new Harness(new ThrowingRepo(new InvalidOperationException("boom at 192.0.2.146:8147 for Marta Rinaldi")));
        var r = await h.Post("/v2/people/resolve", """{"names":["Marta"]}""");
        await Expect(r, 500, "upstream", "internal");
        var text = await r.Content.ReadAsStringAsync();
        Assert.DoesNotContain("10.42", text);
        Assert.DoesNotContain("8147", text);
        Assert.DoesNotContain("Marta", text);
    }

    // ── A5: nothing out, content-free ───────────────────────────────────────────────────────────

    private static readonly Regex Topology = new(@"(\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b)|([A-Za-z]:\d{2,5}\b)|(example\.com)|(forgejo)|(https?://)|(\.local\b)|(\blocalhost\b)", RegexOptions.IgnoreCase);

    [Fact]
    public async Task No_error_body_carries_an_ip_port_or_host()
    {
        using var h = new Harness();
        var bodies = new List<string>();
        foreach (var c in ErrorCases())
        {
            var r = await h.Send(new HttpMethod((string)c[3]), (string)c[4], (string?)c[5]);
            bodies.Add(await r.Content.ReadAsStringAsync());
        }
        Assert.All(bodies, b => Assert.False(Topology.IsMatch(b), $"topology leak in: {b}"));
    }

    [Fact]
    public async Task Logs_carry_route_status_and_duration_only_never_content()
    {
        using var h = new Harness();
        await h.Send(HttpMethod.Post, "/v2/transcripts/open", V2Fixtures.Text("open.request.json"));
        await h.Send(HttpMethod.Post, "/v2/transcripts/commit", V2Fixtures.Text("commit.request.json"));
        await h.Post("/v2/people/upsert", """{"name":"Chiara Fontana","confirm":true}""");
        await h.Post("/v2/people/resolve", "{broken");
        var lines = h.Logs.Lines.Where(l => l.Contains("cervello v2", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(lines);
        foreach (var l in lines)
            foreach (var secret in new[] { "Marta", "Paolo", "Chiara", "Fontana", "supplier", "penalty", "marta-paolo", "Kiara", "Good morning" })
                Assert.DoesNotContain(secret, l);
        Assert.Contains(lines, l => Regex.IsMatch(l, @"cervello v2 transcripts\.commit: 200 in \d+ ms"));
        Assert.Contains(lines, l => Regex.IsMatch(l, @"cervello v2 people\.resolve: 400 in \d+ ms"));
    }

    [Fact]
    public void The_v2_surface_references_no_nats_client()
    {
        foreach (var asm in new[] { typeof(V2Api).Assembly, typeof(V2Env).Assembly })
            Assert.DoesNotContain(asm.GetReferencedAssemblies(), a => a.Name!.Contains("Nats", StringComparison.OrdinalIgnoreCase));
    }

    // ── composition ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Fake_mode_composition_resolves_every_v2_service_over_an_in_memory_repository()
    {
        var services = new ServiceCollection();
        services.AddCervelloV2(EnrichmentConfig.From(new Dictionary<string, string?>()));
        using var sp = services.BuildServiceProvider();
        Assert.IsType<InMemoryRepoFiles>(sp.GetRequiredService<IRepoFiles>());
        Assert.NotNull(sp.GetRequiredService<GuideService>());
        Assert.NotNull(sp.GetRequiredService<PeopleService>());
        Assert.NotNull(sp.GetRequiredService<TimelineService>());
        Assert.NotNull(sp.GetRequiredService<TranscriptService>());
        Assert.IsType<SystemV2Clock>(sp.GetRequiredService<IV2Clock>());
    }

    [Fact]
    public void Live_mode_composition_wires_the_cached_forgejo_adapter_with_the_existing_config()
    {
        var env = new Dictionary<string, string?>
        {
            ["CERVELLO_USE_LIVE_ADAPTERS"] = "true",
            ["CERVELLO_FORGEJO_BASE_URL"] = "https://forgejo.example.test",
            ["CERVELLO_FORGEJO_REPO"] = "owner/cervello-map",
            ["CERVELLO_FORGE_REPO_TOKEN"] = "t",
        };
        var cfg = EnrichmentConfig.From(env);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBearerProvider>(new StaticBearerProvider("t"));
        services.AddCervelloV2(cfg);
        using var sp = services.BuildServiceProvider();
        Assert.IsType<CachedRepoFiles>(sp.GetRequiredService<IRepoFiles>());
        Assert.NotNull(sp.GetRequiredService<TranscriptService>());
    }

    // ── fakes ───────────────────────────────────────────────────────────────────────────────────

    private sealed class ThrowingRepo(Exception ex) : IRepoFiles
    {
        public Task<IReadOnlyList<RepoEntry>> ListAsync(string dir, CancellationToken ct) => throw ex;
        public Task<RepoFile?> ReadAsync(string path, CancellationToken ct) => throw ex;
        public Task<RepoWriteResult> WriteAsync(string path, byte[] bytes, string? expectedSha, string message, CancellationToken ct) => throw ex;
    }

    // ── session notes (N1-note-save) ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("/v2/notes/render")]
    [InlineData("/v2/notes/commit")]
    public async Task Note_routes_are_bearer_gated(string path)
    {
        using var h = new Harness();
        await Expect(await h.Send(HttpMethod.Post, path, "{}", bearer: null), 401);
        await Expect(await h.Send(HttpMethod.Post, path, "{}", bearer: "wrong"), 401);
    }

    [Fact]
    public async Task Notes_render_commit_repeat_and_conflict_over_http()
    {
        using var h = new Harness();
        var body = new JsonObject
        {
            ["title"] = "Sintesi sessione", ["text"] = "Decisioni prese.\nPunti aperti.", ["people"] = new JsonArray("stig-keller"),
            ["at"] = "2026-12-02T10:00", ["logged_by"] = "chatgpt",
        };
        var render = await h.Post("/v2/notes/render", body);
        await Expect(render, 200);
        var r = await Body(render);
        Assert.Equal("2026-12-02_1000_sintesi-sessione", r["note_id"]!.GetValue<string>());
        Assert.Null(r["existing"]);
        Assert.Empty(h.Memory!.Writes);

        JsonObject Commit(JsonNode rr) => new()
        {
            ["note_id"] = rr["note_id"]!.GetValue<string>(), ["content"] = rr["content"]!.GetValue<string>(), ["title"] = "Sintesi sessione",
            ["kind"] = "session", ["people"] = new JsonArray("stig-keller"), ["at"] = rr["at"]!.GetValue<string>(),
            ["logged_by"] = "chatgpt", ["tool"] = "cervello_note_save",
        };
        var first = await h.Post("/v2/notes/commit", Commit(r));
        await Expect(first, 200);
        Assert.Equal("committed", (await Body(first))["status"]!.GetValue<string>());
        var writes = h.Memory!.Writes.Count;
        var again = await h.Post("/v2/notes/commit", Commit(r));
        await Expect(again, 200);
        Assert.Equal("unchanged", (await Body(again))["status"]!.GetValue<string>());
        Assert.Equal(writes, h.Memory!.Writes.Count);

        body["text"] = "Un testo diverso.";
        var r2 = await Body(await h.Post("/v2/notes/render", body));
        Assert.False(r2["existing"]!["same_content"]!.GetValue<bool>());
        await Expect(await h.Post("/v2/notes/commit", Commit(r2)), 409, "conflict", "id_conflict");
        Assert.Equal(writes, h.Memory!.Writes.Count);

        await Expect(await h.Post("/v2/notes/render", "{not json"), 400, "bad_request", "invalid_json");
        body["people"] = new JsonArray("nobody-here");
        await Expect(await h.Post("/v2/notes/render", body), 400, "bad_request", "unknown_person");
    }

    private sealed class SlowRepo(IRepoFiles inner, TimeSpan delay) : IRepoFiles
    {
        public async Task<IReadOnlyList<RepoEntry>> ListAsync(string dir, CancellationToken ct) { await Task.Delay(delay, ct); return await inner.ListAsync(dir, ct); }
        public async Task<RepoFile?> ReadAsync(string path, CancellationToken ct) { await Task.Delay(delay, ct); return await inner.ReadAsync(path, ct); }
        public Task<RepoWriteResult> WriteAsync(string path, byte[] bytes, string? expectedSha, string message, CancellationToken ct) => inner.WriteAsync(path, bytes, expectedSha, message, ct);
    }

    internal sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Capture(this);
        public void Dispose() { }

        private sealed class Capture(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Lines) owner.Lines.Add(formatter(state, exception) + (exception is null ? "" : " | " + exception));
            }
        }
    }
}

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment;
using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Host;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.Tests.Memory;
using Cervello.Enrichment.V2;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cervello.Enrichment.Host.Tests;

/// <summary>The /v3/ routes of the knowledge layer over a real in-process server: bearer gate, switch-off, head, export, import-history, remember envelope checks, content-free logs.</summary>
public sealed class V3ApiTests
{
    private const string Token = "cervello-v3-token";

    private sealed class Harness : IDisposable
    {
        public TestServer Server { get; }
        public HttpClient Client { get; }
        public V2ApiTests.CapturingLoggerProvider Logs { get; } = new();

        public Harness(bool enabled, string? connection = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.AddV2RequestLogGuard();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(Logs);
            builder.Services.AddSingleton<IOpenPointsAuthGate>(new TokenOpenPointsAuthGate(Token));
            builder.Services.AddSingleton(new MemoryOptions { Enabled = enabled, Connection = connection ?? "Host=127.0.0.1;Port=1;Database=none;Username=x;Password=x;Timeout=1" });
            builder.Services.AddSingleton<IV2Clock>(new FixedV2Clock(MemClock.Fixed));
            builder.Services.AddCervelloMemory(EnrichmentConfig.From(new Dictionary<string, string?>()));
            // without a database the start-up migration (which fails closed by design) is left out of the harness
            if (connection is null) foreach (var d in builder.Services.Where(d => d.ImplementationType?.Name == "MemoryStartup").ToList()) builder.Services.Remove(d);
            var app = builder.Build();
            app.MapV3();
            app.Start();
            Server = app.GetTestServer();
            Client = Server.CreateClient();
        }

        public Task<HttpResponseMessage> Send(HttpMethod m, string path, HttpContent? content = null, string? bearer = Token)
        {
            var req = new HttpRequestMessage(m, path) { Content = content };
            if (bearer is not null) req.Headers.Add("Authorization", $"Bearer {bearer}");
            return Client.SendAsync(req);
        }

        public Task<HttpResponseMessage> Post(string path, string json, string? bearer = Token) =>
            Send(HttpMethod.Post, path, new StringContent(json, Encoding.UTF8, "application/json"), bearer);

        public void Dispose() { Client.Dispose(); Server.Dispose(); }
    }

    private static async Task<JsonNode> Body(HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync())!;

    public static IEnumerable<object[]> Routes() =>
    [
        ["POST", "/v3/resolve"], ["POST", "/v3/recall"], ["POST", "/v3/explain"], ["POST", "/v3/remember"],
        ["GET", "/v3/head"], ["GET", "/v3/export"], ["POST", "/v3/import-history"],
    ];

    private static HttpMethod M(string m) => m == "GET" ? HttpMethod.Get : HttpMethod.Post;

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Every_route_is_closed_without_the_bearer_and_with_a_wrong_one(string method, string path)
    {
        using var h = new Harness(enabled: true);
        var content = method == "POST" ? new StringContent("{}", Encoding.UTF8, "application/json") : null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Send(M(method), path, content, bearer: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Send(M(method), path, method == "POST" ? new StringContent("{}") : null, bearer: "not-the-token")).StatusCode);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task With_the_layer_switched_off_every_route_answers_503_layer_disabled_after_the_gate(string method, string path)
    {
        using var h = new Harness(enabled: false);
        var r = await h.Send(M(method), path, method == "POST" ? new StringContent("{}", Encoding.UTF8, "application/json") : null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        var b = await Body(r);
        Assert.Equal("layer_disabled", b["error"]!.GetValue<string>());
        Assert.Equal("layer_disabled", b["code"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(b["note"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_database_that_cannot_be_reached_is_502_db_unavailable()
    {
        using var h = new Harness(enabled: true);
        var r = await h.Send(HttpMethod.Get, "/v3/head");
        Assert.Equal(HttpStatusCode.BadGateway, r.StatusCode);
        var b = await Body(r);
        Assert.Equal("upstream", b["error"]!.GetValue<string>());
        Assert.Equal("db_unavailable", b["code"]!.GetValue<string>());
        Assert.DoesNotContain("127.0.0.1", b.ToJsonString());
    }

    [Fact]
    public async Task Remember_refuses_the_import_envelope_a_bad_interface_and_oversize_or_malformed_bodies_before_touching_the_database()
    {
        using var h = new Harness(enabled: true);
        var ok = """{"idempotency_key":"zzmk-key-0001","logged_by":"claude","tool":"cervello_remember","operations":[]""";

        var r = await h.Post("/v3/remember", ok + ""","import":{"kind":"org_chart"}}""");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("import_forbidden", (await Body(r))["code"]!.GetValue<string>());

        r = await h.Post("/v3/remember", """{"logged_by":"import","tool":"t","operations":[]}""");
        Assert.Equal("invalid_field", (await Body(r))["code"]!.GetValue<string>());
        r = await h.Post("/v3/remember", """{"logged_by":"claude","operations":[]}""");
        Assert.Equal("invalid_field", (await Body(r))["code"]!.GetValue<string>());
        r = await h.Post("/v3/remember", """{"logged_by":"claude","tool":"t","logged_at":"2026-12-02","operations":[]}""");
        Assert.Equal("invalid_field", (await Body(r))["code"]!.GetValue<string>());

        r = await h.Post("/v3/remember", "{" + new string(' ', 1024 * 1024 + 1) + "}");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("too_large", (await Body(r))["code"]!.GetValue<string>());

        r = await h.Post("/v3/remember", "{not json");
        Assert.Equal("invalid_json", (await Body(r))["code"]!.GetValue<string>());
        r = await h.Post("/v3/remember", "[1]");
        Assert.Equal("invalid_json", (await Body(r))["code"]!.GetValue<string>());
    }

    [MemFact]
    public async Task Head_answers_the_fixture()
    {
        await using var layer = await TestLayer.CreateAsync();
        await layer.LoadSeedAsync();
        using var h = new Harness(true, layer.ConnectionString);
        var r = await h.Send(HttpMethod.Get, "/v3/head");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        FixtureMatch.AssertMatches(MemFixtures.Json("head.response.json"), await Body(r), label: "head");
    }

    [MemFact]
    public async Task Export_streams_ndjson_equal_to_the_history_export_and_rejects_a_bad_cutoff()
    {
        await using var layer = await TestLayer.CreateAsync();
        await layer.LoadSeedAsync();
        using var h = new Harness(true, layer.ConnectionString);
        var r = await h.Send(HttpMethod.Get, "/v3/export");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.StartsWith("application/x-ndjson", r.Content.Headers.ContentType!.MediaType);
        var bytes = await r.Content.ReadAsByteArrayAsync();
        using var ms = new MemoryStream();
        await layer.History.ExportAsync(null, ms, default);
        Assert.Equal(ms.ToArray(), bytes);

        r = await h.Send(HttpMethod.Get, "/v3/export?upto=abc");
        Assert.Equal("invalid_field", (await Body(r))["code"]!.GetValue<string>());
        r = await h.Send(HttpMethod.Get, "/v3/export?upto=9");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("unknown_revision", (await Body(r))["code"]!.GetValue<string>());
        Assert.StartsWith("application/json", r.Content.Headers.ContentType!.MediaType);
    }

    [MemFact]
    public async Task Import_history_restores_an_export_over_http_into_an_empty_layer_only()
    {
        await using var a = await TestLayer.CreateAsync();
        await a.LoadSeedAsync();
        await using var b = await TestLayer.CreateAsync();
        using var ha = new Harness(true, a.ConnectionString);
        using var hb = new Harness(true, b.ConnectionString);
        var export = await (await ha.Send(HttpMethod.Get, "/v3/export")).Content.ReadAsByteArrayAsync();

        var r = await hb.Send(HttpMethod.Post, "/v3/import-history", new ByteArrayContent(export));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = await Body(r);
        Assert.Equal(3, body["revision"]!.GetValue<long>());
        Assert.Equal(133, body["counts"]!["statement"]!.GetValue<long>());
        Assert.Equal(64, body["sha256"]!.GetValue<string>().Length);

        var again = await hb.Send(HttpMethod.Post, "/v3/import-history", new ByteArrayContent(export));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        var e = await Body(again);
        Assert.Equal("conflict", e["error"]!.GetValue<string>());
        Assert.Equal("not_empty", e["code"]!.GetValue<string>());

        Assert.Equal(export, await (await hb.Send(HttpMethod.Get, "/v3/export")).Content.ReadAsByteArrayAsync());
    }

    [MemFact]
    public async Task Logs_carry_no_body_no_id_and_no_path_for_any_route()
    {
        await using var layer = await TestLayer.CreateAsync();
        await layer.LoadSeedAsync();
        using var h = new Harness(true, layer.ConnectionString);
        await h.Send(HttpMethod.Get, "/v3/head");
        await h.Send(HttpMethod.Get, "/v3/export?upto=1");
        await h.Post("/v3/remember", """{"idempotency_key":"zzmk-secret-key","logged_by":"claude","tool":"t","import":{"x":"zzmk-name"}}""");
        await h.Post("/v3/remember", "{zzmk-broken");
        await h.Post("/v3/recall", """{"entities":["e_0000000000000000000000000000a002"],"zzmk":1}""");
        await h.Send(HttpMethod.Get, "/v3/head", bearer: "zzmk-wrong");
        string[] lines;
        lock (h.Logs.Lines) lines = h.Logs.Lines.ToArray();
        Assert.Contains(lines, l => l.Contains("cervello v3 head: 200"));
        var all = string.Join("\n", lines);
        Assert.DoesNotContain("zzmk", all);
        Assert.DoesNotContain("e_0000", all);
        Assert.DoesNotContain("/v3/", all);
        Assert.DoesNotContain(layer.DatabaseName, all);
    }
}

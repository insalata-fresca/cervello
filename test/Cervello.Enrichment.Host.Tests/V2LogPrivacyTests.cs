using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment;
using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Host;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.Tests.V2;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cervello.Enrichment.Host.Tests;

/// <summary>
/// Decision A5 (content-free logs): at Trace level, with the live Forgejo adapter running through the real
/// named HttpClient against a stub server, the nine /v2/ routes must leave no request URL, path with slug or id,
/// query string, host or body in ANY log line, scope or structured state. The existing routes keep logging as before.
/// </summary>
public sealed class V2LogPrivacyTests
{
    private const string Gate = "cervello-v2-gate";
    private const string StubHost = "forgejo-zzmk.test";

    /// <summary>Everything a provider is handed: category, level, message, structured state, exception and the scopes.</summary>
    private sealed class FullCapture : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();
        private readonly List<string> _entries = [];
        private readonly List<(string Category, LogLevel Level, string Message)> _plain = [];
        public string[] Entries { get { lock (_entries) return _entries.ToArray(); } }
        public (string Category, LogLevel Level, string Message)[] Plain { get { lock (_entries) return _plain.ToArray(); } }

        public void Clear()
        {
            lock (_entries)
            {
                _entries.Clear();
                _plain.Clear();
            }
        }
        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
        public ILogger CreateLogger(string categoryName) => new L(this, categoryName);
        public void Dispose() { }

        private static string Flat(object? state)
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> kv) return string.Join(";", kv.Select(p => $"{p.Key}={p.Value}"));
            return state?.ToString() ?? "";
        }

        private sealed class L(FullCapture o, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => o._scopes.Push(state);
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var msg = formatter(state, exception);
                var sb = new StringBuilder($"{category}|{logLevel}|{msg}|{Flat(state)}|{exception}");
                o._scopes.ForEachScope((s, b) => b.Append('|').Append(Flat(s)), sb);
                lock (o._entries) { o._entries.Add(sb.ToString()); o._plain.Add((category, logLevel, msg)); }
            }
        }
    }

    /// <summary>A stub Forgejo: the contents API over the in-memory repository, so the named HttpClient really runs.</summary>
    private sealed class StubForgejo(IRepoFiles repo) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            const string marker = "/contents";
            var i = path.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var rel = path[(i + marker.Length)..].Trim('/');
            if (request.Method == HttpMethod.Get)
            {
                var file = await repo.ReadAsync(rel, ct);
                if (file is not null)
                    return Json($$"""{"name":"x","path":"{{rel}}","sha":"{{file.Sha}}","type":"file","encoding":"base64","size":{{file.Bytes.Length}},"content":"{{Convert.ToBase64String(file.Bytes)}}"}""");
                var list = await repo.ListAsync(rel, ct);
                if (list.Count == 0) return new HttpResponseMessage(HttpStatusCode.NotFound);
                return Json("[" + string.Join(",", list.Select(e => $$"""{"name":"{{e.Name}}","path":"{{e.Path}}","sha":"{{e.Sha}}","type":"{{(e.IsDirectory ? "dir" : "file")}}"}""")) + "]");
            }
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            try
            {
                var res = await repo.WriteAsync(rel, Convert.FromBase64String(body["content"]!.GetValue<string>()), body["sha"]?.GetValue<string>(), "m", ct);
                return Json(new JsonObject { ["content"] = new JsonObject { ["sha"] = res.Sha }, ["commit"] = new JsonObject { ["sha"] = res.Commit } }.ToJsonString());
            }
            catch (RepoConflictException) { return new HttpResponseMessage(HttpStatusCode.Conflict); }
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private static async Task<(FullCapture log, StubForgejo forgejo)> RunAllNineRoutes(bool applyGuard = true)
    {
        var log = new FullCapture();
        var stub = new StubForgejo(V2Fixtures.Store());
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(log);
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Services.AddSingleton<IOpenPointsAuthGate>(new TokenOpenPointsAuthGate(Gate));
        builder.Services.AddSingleton<IBearerProvider>(new StaticBearerProvider("fp"));
        builder.Services.AddSingleton<IV2Clock>(new FixedV2Clock(V2Fixtures.Clock));
        var cfg = EnrichmentConfig.From(new Dictionary<string, string?>
        {
            ["CERVELLO_USE_LIVE_ADAPTERS"] = "true",
            ["CERVELLO_DB_PASSWORD"] = "unused",
            ["CERVELLO_LLM_BEARER_TOKEN"] = "unused",
            ["CERVELLO_FORGE_REPO_TOKEN"] = "unused",
            ["CERVELLO_FORGEJO_BASE_URL"] = "https://" + StubHost,
        });
        builder.Services.AddCervelloV2(cfg);
        // the SAME named client the composition registered, its primary handler swapped for the stub
        builder.Services.AddHttpClient("cervello-v2-forgejo").ConfigurePrimaryHttpMessageHandler(() => stub);
        if (applyGuard) builder.AddV2RequestLogGuard();
        await using var app = builder.Build();
        using var completion = new RequestLogCompletion(app.Services.GetRequiredService<DiagnosticListener>());
        app.MapV2();
        app.Start();
        using var server = app.GetTestServer();
        using var client = server.CreateClient();

        var statuses = new List<int>();
        async Task Step(HttpMethod m, string path, string? json = null)
        {
            using var req = new HttpRequestMessage(m, path);
            req.Headers.Add("Authorization", "Bearer " + Gate);
            if (json is not null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var res = await client.SendAsync(req);
            statuses.Add((int)res.StatusCode);
            await completion.WaitAsync();
        }

        // 1 guide
        await Step(HttpMethod.Get, "/v2/guide/ingest");
        await Step(HttpMethod.Get, "/v2/guide/zzmktask");
        // 2 resolve
        await Step(HttpMethod.Post, "/v2/people/resolve", """{"names":["Zzmkname Lastmk","Marta"]}""");
        // 3 get
        await Step(HttpMethod.Get, "/v2/people/marta-rinaldi?include_body=true&events=3");
        await Step(HttpMethod.Get, "/v2/people/zzmkslug?include_body=false&events=2");
        // 4 upsert
        await Step(HttpMethod.Post, "/v2/people/upsert", """{"name":"Zzmkname Lastmk","org":"Zzmkorg","aliases_add":["Zzmkalias"],"logged_by":"claude","confirm":true}""");
        await Step(HttpMethod.Post, "/v2/people/upsert", """{"slug":"marta-rinaldi","note":"zzmknote","source":"zzmksource","logged_by":"claude"}""");
        // 5 timeline log
        await Step(HttpMethod.Post, "/v2/timeline/log", """{"kind":"decision","title":"Zzmktitle","text":"zzmktext","people":["marta-rinaldi"],"source":"zzmksource","logged_by":"claude","confirm":true}""");
        // 6 timeline events
        await Step(HttpMethod.Get, "/v2/timeline/events?q=zzmkquery&person=zzmkslug&limit=5");
        await Step(HttpMethod.Get, "/v2/timeline/events?q=supplier&person=marta-rinaldi&from=2026-11-01&limit=5");
        // 7 open, 8 render, 9 commit
        await Step(HttpMethod.Post, "/v2/transcripts/open", """{"title":"Dec 1 at 09:31 Zzmkname","text":"[Speaker 1]\nzzmkspoken words\n"}""");
        await Step(HttpMethod.Post, "/v2/transcripts/open", V2Fixtures.Text("open.request.json"));
        await Step(HttpMethod.Post, "/v2/transcripts/render", """{"title":"Dec 1 at 09:31 Zzmkname","text":"[Speaker 1]\nzzmkspoken words\n","mode":"none"}""");
        await Step(HttpMethod.Post, "/v2/transcripts/render", V2Fixtures.Text("render.request.json"));
        var commit = V2Fixtures.Json("commit.request.json").ToJsonString()
            .Replace("marta-paolo", "zzmkid", StringComparison.Ordinal)
            .Replace("agree to move the supplier", "agree zzmksummary to move the supplier", StringComparison.Ordinal);
        await Step(HttpMethod.Post, "/v2/transcripts/commit", commit);
        await Step(HttpMethod.Post, "/v2/transcripts/commit", commit);
        await app.StopAsync();

        Assert.True(stub.Calls > 10, "the named HttpClient must really have run");
        Assert.DoesNotContain(500, statuses);
        Assert.Contains(200, statuses);
        return (log, stub);
    }

    /// <summary>The line without its logger category (a category name such as ForgejoRepoFiles is not request content).</summary>
    private static string Content(string entry) => entry[(entry.IndexOf('|') + 1)..];

    private static readonly string[] Forbidden =
        ["zzmk", StubHost, "/contents", "/api/v1", "forgejo", "marta-rinaldi", "paolo-bianchi", "/v2/", "?q=", "include_body", "ref=main", "Bearer", Gate];

    [Fact]
    public async Task No_log_line_of_the_nine_routes_carries_a_url_path_slug_id_query_host_or_body()
    {
        var (log, _) = await RunAllNineRoutes();
        var offending = log.Entries.Where(e => Forbidden.Any(f => Content(e).Contains(f, StringComparison.OrdinalIgnoreCase))).ToList();
        Assert.True(offending.Count == 0, "log lines leaked request content:\n" + string.Join("\n", offending.Take(15)));
        Assert.Contains(log.Plain, p => p.Category == "Cervello.V2" && p.Message.StartsWith("cervello v2 ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_route_writes_one_content_free_line_with_route_name_status_and_duration()
    {
        var (log, _) = await RunAllNineRoutes();
        var routeLines = log.Plain.Where(p => p.Category == "Cervello.V2" && p.Level == LogLevel.Information).Select(p => p.Message).ToList();
        foreach (var route in new[] { "guide", "people.resolve", "people.get", "people.upsert", "timeline.log", "timeline.events", "transcripts.open", "transcripts.render", "transcripts.commit" })
            Assert.Contains(routeLines, m => m.StartsWith($"cervello v2 {route}: ", StringComparison.Ordinal) && m.Contains(" ms", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_the_guard_the_same_run_does_leak_so_the_test_can_fail()
    {
        var (log, _) = await RunAllNineRoutes(applyGuard: false);
        Assert.Contains(log.Entries, e => Forbidden.Any(f => Content(e).Contains(f, StringComparison.OrdinalIgnoreCase)));
    }

    private static async Task<(string[] Entries, string[] Shape)[]> RunSmall(bool guard)
    {
        var log = new FullCapture();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(log);
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        if (guard) builder.AddV2RequestLogGuard();
        await using var app = builder.Build();
        using var completion = new RequestLogCompletion(app.Services.GetRequiredService<DiagnosticListener>());
        app.MapGet("/healthz", () => Results.Ok());
        app.MapGet("/open-points", () => Results.Ok());
        app.MapGet("/v2/people/{slug}", (string slug) => Results.Ok());
        await app.StartAsync();
        using var client = app.GetTestServer().CreateClient();

        var captures = new List<(string[], string[])>();
        foreach (var path in new[] { "/healthz", "/open-points?x=1", "/v2/people/zzmkslug?q=zzmkquery" })
        {
            log.Clear();
            using var response = await client.GetAsync(path);
            response.EnsureSuccessStatusCode();
            await completion.WaitAsync();
            var shape = log.Plain.Select(p => $"{p.Category}|{p.Level}|{System.Text.RegularExpressions.Regex.Replace(p.Message, @"\d+(\.\d+)?ms|\d+(\.\d+)? ms", "<t>")}")
                .Order(StringComparer.Ordinal).ToArray();
            captures.Add((log.Entries, shape));
        }

        await app.StopAsync();
        return captures.ToArray();
    }

    [Fact]
    public async Task Existing_routes_log_exactly_as_before_the_guard_only_silences_v2_paths()
    {
        static bool HasNoV2Content(string line) =>
            !line.Contains("/v2/", StringComparison.OrdinalIgnoreCase) && !line.Contains("zzmk", StringComparison.OrdinalIgnoreCase);

        var plain = await RunSmall(guard: false);
        var guarded = await RunSmall(guard: true);
        Assert.Equal(plain[0].Shape, guarded[0].Shape);
        Assert.Equal(plain[1].Shape, guarded[1].Shape);
        Assert.Contains(guarded[0].Shape, line => line.Contains("|Request starting", StringComparison.Ordinal) && line.Contains("/healthz", StringComparison.Ordinal));
        Assert.Contains(guarded[1].Shape, line => line.Contains("|Request finished", StringComparison.Ordinal) && line.Contains("/open-points?x=1", StringComparison.Ordinal));
        Assert.Equal(
            plain[2].Shape.Where(HasNoV2Content),
            guarded[2].Shape.Where(HasNoV2Content));
        Assert.Contains(plain[2].Entries, e => e.Contains("zzmkslug", StringComparison.Ordinal));
        Assert.DoesNotContain(guarded.SelectMany(capture => capture.Entries), e => e.Contains("zzmk", StringComparison.Ordinal));
        Assert.Contains(guarded[0].Entries, e => e.Contains("RequestPath=/healthz", StringComparison.Ordinal));
    }
}

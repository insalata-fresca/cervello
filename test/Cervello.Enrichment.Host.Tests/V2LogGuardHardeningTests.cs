using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Cervello.Enrichment;
using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Host.Drain;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.Tests.V2;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cervello.Enrichment.Host.Tests;

/// <summary>Hardening of the /v2/ request-log guard (second review of PR 211, item 4).</summary>
public sealed class V2LogGuardHardeningTests
{
    private sealed class Sink : ILogger
    {
        public int Calls;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Calls++;
    }

    [Fact]
    public void A_null_formatter_does_not_make_the_guard_throw()
    {
        var sink = new Sink();
        var guard = new V2GuardLogger(sink);
        guard.Log(LogLevel.Information, new EventId(1), "state without a path", null, null!);
        Assert.Equal(1, sink.Calls); // handed on: whatever the inner logger does with a null formatter is its own contract
        // a state that names a /v2 path is dropped even without a formatter
        guard.Log(LogLevel.Information, new EventId(1), "GET /v2/people/zzmkslug", null, null!);
        Assert.Equal(1, sink.Calls);
    }

    [Theory]
    [InlineData("/v2")]
    [InlineData("/v2?zzmk=1")]
    [InlineData("/v2/")]
    [InlineData("/V2/People/zzmk")]
    [InlineData("/v2#zzmk")]
    [InlineData("/%76%32/people/zzmk")]
    [InlineData("/%2Fv2/people/zzmk")]
    [InlineData("%2Fv2%2Fpeople%2Fzzmk")]
    [InlineData("/%252Fv2%252Fpeople")]
    [InlineData("GET http://localhost/v2 - -")]
    [InlineData("matched endpoint '/v2'")]
    [InlineData("/object?id=zzmk")]
    [InlineData("/%74imeline?anchor=person:zzmk")]
    [InlineData("POST /CONTEXT-PACK/")]
    public void The_guard_recognises_the_v2_prefix_in_every_spelling(string text) => Assert.True(V2GuardLogger.MentionsV2(text), text);

    [Theory]
    [InlineData("/healthz")]
    [InlineData("/open-points?x=1")]
    [InlineData("/v20/people")]
    [InlineData("/v2x")]
    [InlineData("/context-pack/v2things")]
    [InlineData("")]
    [InlineData("100% sure")]
    public void The_guard_leaves_other_paths_alone(string text) => Assert.False(V2GuardLogger.MentionsV2(text), text);

    [Theory]
    [InlineData("/v2")]
    [InlineData("/v2?zzmk=1")]
    [InlineData("/V2/People/zzmk")]
    [InlineData("/%76%32/people/zzmk")]
    [InlineData("/%2Fv2/people/zzmk")]
    [InlineData("/object?id=zzmk")]
    [InlineData("/timeline?anchor=person:zzmk")]
    [InlineData("/context-pack?fixture=zzmk")]
    public async Task Request_diagnostics_of_those_paths_never_reach_a_provider_but_without_the_guard_they_do(string path)
    {
        var guarded = await Run(path, guard: true);
        var plain = await Run(path, guard: false);
        Assert.DoesNotContain(guarded, e => e.Contains("zzmk", StringComparison.OrdinalIgnoreCase) || V2GuardLogger.MentionsV2(e));
        Assert.Contains(plain, e => e.Contains("zzmk", StringComparison.OrdinalIgnoreCase) || V2GuardLogger.MentionsV2(e));
    }

    private static async Task<string[]> Run(string path, bool guard)
    {
        var lines = new List<string>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new Capture(lines));
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        if (guard) builder.AddV2RequestLogGuard();
        await using (var app = builder.Build())
        {
            using var completion = new RequestLogCompletion(app.Services.GetRequiredService<DiagnosticListener>());
            app.MapFallback(() => Results.Ok());
            await app.StartAsync();
            using var client = app.GetTestServer().CreateClient();
            using var response = await client.GetAsync(path);
            await completion.WaitAsync();
            await app.StopAsync();
        }

        lock (lines) return lines.ToArray();
    }

    [Fact]
    public async Task Context_pack_indexer_queries_never_reach_the_log_provider()
    {
        const string query = "fixture-private-index-query";
        var lines = new List<string>();
        var handler = new IndexerFailure();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(new Capture(lines)));
        services.AddCervelloContextPack(EnrichmentConfig.From(new Dictionary<string, string?>
        {
            ["CERVELLO_USE_LIVE_ADAPTERS"] = "true",
            ["CERVELLO_INDEXER_BASE_URL"] = "http://fixture.invalid",
        }));
        services.AddHttpClient("cervello-indexer").ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ILoggerFactory>().CreateLogger("Fixture").LogInformation("provider active");
        await provider.GetRequiredService<IIndexerSearch>().SearchAsync(query, "recording", 1);
        Assert.Contains(query, handler.RequestUri);
        Assert.Contains(lines, line => line.Contains("provider active", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains(query, StringComparison.Ordinal));
    }

    private sealed class IndexerFailure : HttpMessageHandler
    {
        public string? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri?.ToString();
            throw new HttpRequestException(RequestUri);
        }
    }

    private sealed class Capture(List<string> sink) : ILoggerProvider, ISupportExternalScope
    {
        private readonly List<string> _lines = sink;
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();
        public void SetScopeProvider(IExternalScopeProvider p) => _scopes = p;
        public ILogger CreateLogger(string c) => new L(this, c);
        public void Dispose() { }

        private static string Flat(object? s) => s is IEnumerable<KeyValuePair<string, object?>> kv ? string.Join(";", kv.Select(p => $"{p.Key}={p.Value}")) : s?.ToString() ?? "";

        private sealed class L(Capture o, string c) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => o._scopes.Push(state);
            public bool IsEnabled(LogLevel l) => true;
            public void Log<TState>(LogLevel l, EventId e, TState s, Exception? x, Func<TState, Exception?, string> f)
            {
                var sb = new StringBuilder($"{c}|{l}|{f(s, x)}|{Flat(s)}|{x}");
                o._scopes.ForEachScope((sc, b) => b.Append("|SCOPE:").Append(Flat(sc)), sb);
                lock (o._lines) o._lines.Add(sb.ToString());
            }
        }
    }

    // ── fail closed ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Startup_fails_closed_when_the_logger_factory_registration_cannot_be_wrapped()
    {
        var odd = WebApplication.CreateBuilder();
        odd.Services.RemoveAll<ILoggerFactory>();
        odd.Services.AddSingleton<ILoggerFactory>(_ => new LoggerFactory()); // a factory lambda: not a plain type registration
        var ex = Assert.Throws<InvalidOperationException>(() => odd.AddV2RequestLogGuard());
        Assert.Contains("logger factory", ex.Message, StringComparison.OrdinalIgnoreCase);

        var none = WebApplication.CreateBuilder();
        none.Services.RemoveAll<ILoggerFactory>();
        var ex2 = Assert.Throws<InvalidOperationException>(() => none.AddV2RequestLogGuard());
        Assert.Contains("logging", ex2.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ── differential against the REAL host composition (Program) ───────────────────────────────────

    private const string Gate = "cervello-real-host-gate";

    private sealed class RealHost(bool guard, List<string> lines) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureLogging(l =>
            {
                l.AddProvider(new Capture(lines));
                l.SetMinimumLevel(LogLevel.Trace);
            });
            builder.ConfigureTestServices(s =>
            {
                // no database, no Drive: everything that would reach out is replaced; the HTTP pipeline and the routes are Program's own
                s.RemoveAll<ISchemaInitializer>();
                s.RemoveAll<INormalizedWorkQueue>();
                s.AddSingleton<INormalizedWorkQueue, InMemoryNormalizedWorkQueue>();
                s.RemoveAll<IHostedService>();
                s.AddHostedService(sp => sp.GetRequiredService<DrainWorker>());
                s.RemoveAll<IOpenPointsAuthGate>();
                s.AddSingleton<IOpenPointsAuthGate>(new TokenOpenPointsAuthGate(Gate));
                s.RemoveAll<IRepoFiles>();
                s.AddSingleton<IRepoFiles>(V2Fixtures.Store());
                if (!guard)
                {
                    // the very same host with the guard taken out again: ILoggerFactory resolves to the unwrapped LoggerFactory
                    s.RemoveAll<ILoggerFactory>();
                    s.AddSingleton<ILoggerFactory>(sp => sp.GetRequiredService<LoggerFactory>());
                }
            });
        }
    }

    private static readonly Dictionary<string, string> LiveEnv = new()
    {
        ["CERVELLO_USE_LIVE_ADAPTERS"] = "true",
        ["CERVELLO_DB_PASSWORD"] = "unused-at-construction",
        ["CERVELLO_LLM_BEARER_TOKEN"] = "llm-bearer-under-test",
        ["CERVELLO_FORGE_REPO_TOKEN"] = "forge-token-under-test",
        ["OIDC_ISSUER"] = "https://id.test",
        ["OIDC_AUDIENCE_PROJECT_ID"] = "proj-1",
    };

    private static async Task<(List<string> shape, int healthz, int openPoints)> Differential(bool guard)
    {
        var saved = LiveEnv.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        foreach (var (k, v) in LiveEnv) Environment.SetEnvironmentVariable(k, v);
        try
        {
            var lines = new List<string>();
            await using var factory = new RealHost(guard, lines);
            using var client = factory.CreateClient();
            using var completion = new RequestLogCompletion(factory.Services.GetRequiredService<DiagnosticListener>());
            var healthz = 0;
            for (var i = 0; i < 100 && healthz != 200; i++)
            {
                using var r = await client.GetAsync("/healthz");
                healthz = (int)r.StatusCode;
                await completion.WaitAsync();
                if (healthz != 200) await Task.Delay(50);
            }
            async Task<(int Status, List<string> Shape)> CaptureRequest(string path)
            {
                lock (lines) lines.Clear();
                using var response = await client.GetAsync(path);
                await completion.WaitAsync();
                lock (lines) return ((int)response.StatusCode, Shape(lines));
            }

            var ok = await CaptureRequest("/healthz");
            var denied = await CaptureRequest("/open-points");
            return ([.. ok.Shape, .. denied.Shape], ok.Status, denied.Status);
        }
        finally
        {
            foreach (var (k, v) in saved) Environment.SetEnvironmentVariable(k, v);
        }
    }

    /// <summary>category|level|message with durations and ids removed, plus the RequestPath of the scope; request diagnostics only.</summary>
    private static List<string> Shape(IEnumerable<string> entries) =>
        entries.Where(e => e.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal))
               .Select(e =>
               {
                   var parts = e.Split('|');
                   var msg = Regex.Replace(parts.Length > 2 ? parts[2] : "", @"\d+(\.\d+)?\s?ms", "<t>");
                   msg = Regex.Replace(msg, @"0H[A-Z0-9]{8,}", "<id>");
                   var rp = Regex.Match(e, @"RequestPath[=:]([^|; ]*)").Value;
                   return $"{parts[0]}|{parts[1]}|{msg}|{rp}";
               })
               .Order(StringComparer.Ordinal).ToList();

    [Fact]
    public async Task The_real_host_logs_an_ok_and_a_401_route_identically_with_and_without_the_guard()
    {
        var withGuard = await Differential(guard: true);
        var without = await Differential(guard: false);
        Assert.Equal(200, withGuard.healthz);
        Assert.Equal(200, without.healthz);
        Assert.Equal(401, withGuard.openPoints);
        Assert.Equal(401, without.openPoints);
        Assert.NotEmpty(withGuard.shape);
        Assert.Contains(withGuard.shape, l => l.Contains("/open-points", StringComparison.Ordinal) && l.Contains("Request finished", StringComparison.Ordinal));
        Assert.True(without.shape.SequenceEqual(withGuard.shape), "WITHOUT:\n" + string.Join("\n", without.shape) + "\nWITH:\n" + string.Join("\n", withGuard.shape));
    }
}

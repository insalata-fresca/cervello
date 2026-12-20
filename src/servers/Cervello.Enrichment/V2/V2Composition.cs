using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.V2.Repo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Cervello.Enrichment.V2;

/// <summary>Tunables of the V2 surface with the contract's values as defaults (no environment keys: the contract needs none).</summary>
public sealed record V2Options
{
    /// <summary>Per-request budget (contract 6.0 and 8): the handler cancels itself and answers 504 timeout.</summary>
    public TimeSpan RequestBudget { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Directory-listing cache TTL (decision A3, contract 5.2).</summary>
    public TimeSpan ListingTtl { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// DI composition for the Cervello v2 backend routes. Live: the Forgejo contents adapter over the SAME base
/// URL, repository, branch and bearer (<c>forgejo</c> audience) as <see cref="Adapters.ForgejoContentsPublisher"/>,
/// behind the per-sha read cache. Fake: the in-memory repository. A host or a test may pre-register its own
/// <see cref="IRepoFiles"/> or <see cref="IV2Clock"/>; those registrations win.
/// </summary>
public static class V2Composition
{
    /// <summary>Name of the HttpClient of the Forgejo contents adapter.</summary>
    public const string ForgejoClientName = "cervello-v2-forgejo";

    public static IServiceCollection AddCervelloV2(this IServiceCollection services, EnrichmentConfig cfg, Func<string, string?>? getEnv = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(cfg);

        // Contract 9: CERVELLO_LAYER_WRITES (default false) switches the V2 services wholesale to the layer. Fail closed:
        // it needs CERVELLO_MEM_ENABLED=true, otherwise the V2 services refuse to start.
        var layer = LayerWrites.FromEnvironment(getEnv ?? Environment.GetEnvironmentVariable);
        services.TryAddSingleton(layer);

        services.TryAddSingleton(new V2Options());
        services.TryAddSingleton<IV2Clock, SystemV2Clock>();

        if (cfg.UseLiveAdapters)
        {
            services.AddHttpClient(ForgejoClientName, c =>
            {
                c.BaseAddress = new Uri(cfg.ForgejoBaseUrl);
                c.Timeout = TimeSpan.FromSeconds(cfg.HttpTimeoutSeconds);
            });
            // Decision A5 (content-free logs): the default HttpClientFactory handlers log every call at Information
            // with the full URL (Forgejo host, person slug, transcript id) and, at Trace, the headers. This client logs
            // nothing at any level. (Microsoft.Extensions.Http 8 has no RemoveAllLoggers; a category rule does the same,
            // and it names this client only, so no other HttpClient of the host changes.)
            services.AddLogging(b => b.AddFilter("System.Net.Http.HttpClient." + ForgejoClientName, LogLevel.None));
            services.TryAddSingleton<IRepoFiles>(sp => new CachedRepoFiles(
                new ForgejoRepoFiles(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient(ForgejoClientName),
                    sp.GetRequiredService<IBearerProvider>(),
                    cfg,
                    sp.GetService<ILogger<ForgejoRepoFiles>>()),
                sp.GetRequiredService<V2Options>().ListingTtl));
        }
        else
        {
            services.TryAddSingleton<IRepoFiles, InMemoryRepoFiles>();
        }

        services.AddSingleton(sp => new V2Env(sp.GetRequiredService<IRepoFiles>(), sp.GetRequiredService<IV2Clock>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger("Cervello.V2.People"),
            layer.Enabled ? sp.GetRequiredService<IMemory>() : null));
        services.AddSingleton(sp => new GuideService(sp.GetRequiredService<IRepoFiles>()));
        services.AddSingleton(sp => new PeopleService(sp.GetRequiredService<V2Env>()));
        services.AddSingleton(sp => new TimelineService(sp.GetRequiredService<V2Env>()));
        services.AddSingleton(sp => new TranscriptService(sp.GetRequiredService<V2Env>()));
        services.AddSingleton(sp => new NoteService(sp.GetRequiredService<V2Env>()));

        // the knowledge-layer imports (factories only: IMemory is resolved when an import route is actually called)
        services.AddSingleton(sp => new MemoryImport.OrgChartImport(sp.GetRequiredService<IMemory>(), sp.GetRequiredService<IRepoFiles>(), sp.GetRequiredService<IV2Clock>()));
        services.AddSingleton(sp => new MemoryImport.DossierImport(sp.GetRequiredService<IMemory>(), sp.GetRequiredService<IRepoFiles>(), sp.GetRequiredService<IV2Clock>()));
        services.AddSingleton(sp => new MemoryImport.GitEventsImport(sp.GetRequiredService<IMemory>(), sp.GetRequiredService<IRepoFiles>(), sp.GetRequiredService<IV2Clock>()));
        services.AddSingleton(sp => new MemoryImport.CalendarImport(sp.GetRequiredService<IMemory>(), sp.GetRequiredService<IRepoFiles>(), sp.GetRequiredService<IV2Clock>()));
        return services;
    }
}

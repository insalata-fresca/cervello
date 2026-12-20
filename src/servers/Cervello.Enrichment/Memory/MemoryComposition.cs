using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

/// <summary>
/// DI composition of the knowledge layer (contract 12.1). Registers the options (<c>CERVELLO_MEM_ENABLED</c>, default off),
/// the database door over the existing <c>cervello</c> connection, <see cref="IMemory"/>, <see cref="IMemoryHistory"/> and a
/// start-up step that applies the idempotent migration when the layer is on. A host or a test may pre-register its own
/// <see cref="MemoryOptions"/> or <see cref="IV2Clock"/>; those registrations win.
/// </summary>
public static class MemoryComposition
{
    public static IServiceCollection AddCervelloMemory(this IServiceCollection services, EnrichmentConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(cfg);

        services.TryAddSingleton(_ => MemoryOptions.FromEnvironment());
        services.TryAddSingleton<IV2Clock, SystemV2Clock>();
        services.TryAddSingleton(sp => new MemoryDb(sp.GetRequiredService<MemoryOptions>().Connection ?? cfg.PostgresDsn));
        services.TryAddSingleton(sp => new MemoryMigrator(sp.GetRequiredService<MemoryDb>(), sp.GetService<ILogger<MemoryMigrator>>()));
        services.TryAddSingleton<MemoryService>(sp => new MemoryService(sp.GetRequiredService<MemoryDb>(), sp.GetRequiredService<IV2Clock>()));
        services.TryAddSingleton<IMemory>(sp => sp.GetRequiredService<MemoryService>());
        services.TryAddSingleton<IMemoryHistory>(sp => new MemoryHistory(sp.GetRequiredService<MemoryDb>()));
        services.AddHostedService<MemoryStartup>();
        return services;
    }
}

/// <summary>Applies the migration at host start when the layer is enabled; a failure (missing extension, no database) stops the host: fail closed.</summary>
internal sealed class MemoryStartup(MemoryOptions options, MemoryMigrator migrator) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled) return;
        await migrator.MigrateAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

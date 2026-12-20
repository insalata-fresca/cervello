using Cervello.Enrichment.V2;
using Xunit;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>One seeded layer (seed.history.jsonl, head 3) shared by the read-side tests of a class.</summary>
public sealed class SeededLayerFixture : IAsyncLifetime
{
    public TestLayer? Layer { get; private set; }
    public async Task InitializeAsync() { if (MemEnv.Connection is not null) Layer = await (await TestLayer.CreateAsync()).LoadSeedAsync(); }
    public async Task DisposeAsync() { if (Layer is not null) await Layer.DisposeAsync(); }
}

internal static class ReadAsserts
{
    public static async Task<V2Exception> Fails(Func<Task> act)
    {
        try { await act(); }
        catch (V2Exception e) { return e; }
        throw new Xunit.Sdk.XunitException("expected a V2Exception");
    }

    /// <summary>Appends a hand-made change-set row to a loaded layer (direct SQL, the read tests have no write side).</summary>
    public static Task AddChangeSet(TestLayer l, int revision, string key) => l.Exec(
        $"insert into mem.change_set (revision, id, recorded_at, actor, source, interface, tool, kind, idempotency_key, request_sha256, result) " +
        $"values ({revision}, gen_random_uuid(), now(), 'operator', '{{}}', 'other', 't', 'write', '{key}', repeat('a', 64), '{{}}')");
}

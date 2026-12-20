using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

/// <summary>
/// The knowledge layer behind <see cref="IMemory"/> (contract section 12.2): PostgreSQL schema <c>mem</c> used directly. Writes go through
/// <see cref="LedgerWriter"/> (the single write boundary, 4.4); reads through <see cref="Resolver"/>, <see cref="Recaller"/>,
/// <see cref="Explainer"/> and the small queries of <c>MemoryService.Reads.cs</c>. Connection failures surface as 502 db_unavailable.
/// </summary>
public sealed partial class MemoryService : IMemory
{
    private readonly MemoryDb _db;
    private readonly IV2Clock _clock;
    private readonly LedgerWriter _writer;
    private readonly Resolver _resolver;
    private readonly Recaller _recaller;
    private readonly Explainer _explainer;

    public MemoryService(MemoryDb db, IV2Clock clock)
    {
        _db = db;
        _clock = clock;
        _writer = new LedgerWriter(db, clock);
        _resolver = new Resolver(db, clock);
        _recaller = new Recaller(db, clock);
        _explainer = new Explainer(db, clock, _resolver);
    }

    public Task<JsonObject> RememberAsync(JsonObject request, WriteContext ctx, CancellationToken ct) =>
        MemoryDb.Guard(() => _writer.RememberAsync(request, ctx, ct));

    public Task<JsonObject> LinkAboutAsync(JsonObject request, WriteContext ctx, CancellationToken ct) =>
        MemoryDb.Guard(() => _writer.LinkAboutAsync(request, ctx, ct));

    public Task<JsonObject> ResolveAsync(JsonObject request, CancellationToken ct) => MemoryDb.Guard(() => _resolver.ResolveAsync(request, ct));
    public Task<JsonObject> RecallAsync(JsonObject request, CancellationToken ct) => MemoryDb.Guard(() => _recaller.RecallAsync(request, ct));
    public Task<JsonObject> ExplainAsync(JsonObject request, CancellationToken ct) => MemoryDb.Guard(() => _explainer.ExplainAsync(request, ct));
}

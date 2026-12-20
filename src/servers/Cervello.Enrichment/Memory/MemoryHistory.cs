using System.Text.Json.Nodes;

namespace Cervello.Enrichment.Memory;

/// <summary>History export and import (contract section 11), the exit door.</summary>
public sealed class MemoryHistory(MemoryDb db) : IMemoryHistory
{
    public Task ExportAsync(long? upto, Stream utf8, CancellationToken ct) => HistoryExport.RunAsync(db, upto, utf8, ct);
    public Task<JsonObject> ImportAsync(Stream utf8, CancellationToken ct) => HistoryImport.RunAsync(db, utf8, ct);
}

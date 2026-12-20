using System.Text.Json.Nodes;

namespace Cervello.Enrichment.Memory;

/// <summary>GET /v3/head: liveness and row counts per ledger table, nothing else (contract 7.1).</summary>
public static class MemoryHead
{
    public static async Task<JsonObject> GetAsync(MemoryDb db, CancellationToken ct)
    {
        await using var tx = await db.BeginReadAsync(null, ct).ConfigureAwait(false);
        var counts = new JsonObject();
        foreach (var t in HistoryImport.TableOrder.Order(StringComparer.Ordinal))
        {
            await using var c = tx.Cmd($"select count(*) from mem.{t}");
            counts[t] = (long)(await c.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }
        int version;
        await using (var c = tx.Cmd("select version from mem.semantics")) version = (int)(await c.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        return new JsonObject { ["revision"] = tx.Revision, ["schema_version"] = version, ["counts"] = counts };
    }
}

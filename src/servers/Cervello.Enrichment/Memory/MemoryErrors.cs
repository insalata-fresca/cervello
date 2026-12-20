using Npgsql;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

/// <summary>Public door to the connection-failure mapping of <see cref="MemoryDb"/> for the HTTP layer (502 db_unavailable).</summary>
public static class MemoryErrors
{
    /// <summary>The 502 contract error for a connection-level database failure, or null when the exception is not one.</summary>
    public static V2Exception? Unavailable(Exception ex) =>
        ex is NpgsqlException n && MemoryDb.IsUnavailable(n) ? MemoryDb.DbUnavailable(ex) : null;
}

using System.Net.Sockets;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Npgsql;

namespace Cervello.Enrichment.Memory;

/// <summary>
/// The one door to PostgreSQL for the knowledge layer: a pooled data source over the existing <c>cervello</c> database
/// (schema <c>mem</c>), consistent readers (4.4: one REPEATABLE READ READ ONLY transaction, one revision per call) and the
/// mapping of connection failures to the contract's 502 <c>db_unavailable</c>.
/// </summary>
public sealed class MemoryDb : IAsyncDisposable, IDisposable
{
    private readonly NpgsqlDataSource _ds;

    /// <summary>The loaded read bases (one per revision) and the per-date views derived from them. Everything in it is shared and read-only.</summary>
    internal ReadCaches Caches { get; } = new();

    public MemoryDb(string connectionString)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        if (b.CommandTimeout == 30) b.CommandTimeout = 65;       // the 60 s request budget (7.0) is enforced by the caller's token
        // The read functions are wide plans over small tables: PostgreSQL's JIT estimated them as expensive and spent five seconds compiling a
        // query that then ran in one (measured 2026-12-02 on 17,000 statements). The layer never benefits from JIT, so it is off per session.
        if (string.IsNullOrEmpty(b.Options) || !b.Options.Contains("jit=", StringComparison.Ordinal))
            b.Options = string.IsNullOrEmpty(b.Options) ? "-c jit=off" : b.Options + " -c jit=off";
        _ds = NpgsqlDataSource.Create(b.ConnectionString);
    }

    public ValueTask<NpgsqlConnection> OpenAsync(CancellationToken ct = default) => _ds.OpenConnectionAsync(ct);

    /// <summary>Open a consistent reader at <paramref name="revision"/> (default: the head). Above head: 400 unknown_revision.</summary>
    internal async Task<ReadTx> BeginReadAsync(long? revision, CancellationToken ct)
    {
        var conn = await _ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using (var begin = new NpgsqlCommand("begin isolation level repeatable read read only", conn))
                await begin.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            long head;
            await using (var h = new NpgsqlCommand("select revision from mem.ledger_head", conn))
                head = (long)(await h.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
            if (revision is { } r && (r > head || r < 0))
                throw V2Exception.BadRequest("unknown_revision", "the revision is above the head of the ledger", V2Exception.Problem("revision", "above head"));
            return new ReadTx(conn, revision ?? head, head) { Caches = Caches };
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Maps a connection-level database failure to 502 db_unavailable; contract errors and cancellations pass through.</summary>
    internal static async Task<T> Guard<T>(Func<Task<T>> body)
    {
        try { return await body().ConfigureAwait(false); }
        catch (NpgsqlException ex) when (IsUnavailable(ex)) { throw DbUnavailable(ex); }
        catch (SocketException ex) { throw DbUnavailable(ex); }
        catch (TimeoutException ex) { throw DbUnavailable(ex); }
    }

    internal static bool IsUnavailable(NpgsqlException ex) =>
        ex is not PostgresException pg || pg.SqlState.StartsWith("08", StringComparison.Ordinal) || pg.SqlState.StartsWith("57P", StringComparison.Ordinal)
            || pg.SqlState.StartsWith("53", StringComparison.Ordinal) || pg.SqlState == "3D000" || pg.SqlState.StartsWith("28", StringComparison.Ordinal);

    internal static V2Exception DbUnavailable(Exception inner) =>
        new(502, "upstream", "db_unavailable", "the knowledge layer database is unavailable", null, inner);

    public ValueTask DisposeAsync() => _ds.DisposeAsync();
    public void Dispose() => _ds.Dispose();
}

/// <summary>A consistent reader: one open connection inside a REPEATABLE READ READ ONLY transaction, fixed at one revision.</summary>
internal sealed class ReadTx : IAsyncDisposable
{
    public NpgsqlConnection Conn { get; }
    /// <summary>The read caches of the database this reader belongs to (null: no caching).</summary>
    public ReadCaches? Caches { get; init; }
    /// <summary>The revision every function of this reader answers for (the caller's, or the head).</summary>
    public long Revision { get; }
    public long Head { get; }

    public ReadTx(NpgsqlConnection conn, long revision, long head) { Conn = conn; Revision = revision; Head = head; }

    public NpgsqlCommand Cmd(string sql) => new(sql, Conn);

    public async ValueTask DisposeAsync()
    {
        try { await using var c = new NpgsqlCommand("rollback", Conn); await c.ExecuteNonQueryAsync().ConfigureAwait(false); }
        catch { /* the connection is discarded below */ }
        await Conn.DisposeAsync().ConfigureAwait(false);
    }
}

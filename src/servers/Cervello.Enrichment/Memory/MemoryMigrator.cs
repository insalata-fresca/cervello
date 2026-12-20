using System.Reflection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cervello.Enrichment.Memory;

/// <summary>
/// Applies migration 001 (the embedded copy of <c>docs/design/cervello-memoria/schema.sql</c>) at host start. Idempotent, safe on a
/// database that already holds other schemas and tables: the DDL only creates or replaces objects inside schema <c>mem</c>. The
/// extensions <c>pg_trgm</c>, <c>unaccent</c> and <c>btree_gist</c> must already exist; the migrator checks and fails with a clear
/// message, it never creates them itself.
/// </summary>
public sealed class MemoryMigrator
{
    public const int Version = 1;
    public const string Name = "001_schema";
    private static readonly string[] RequiredExtensions = ["pg_trgm", "unaccent", "btree_gist"];

    private readonly MemoryDb _db;
    private readonly ILogger? _log;

    public MemoryMigrator(MemoryDb db, ILogger<MemoryMigrator>? log = null) { _db = db; _log = log; }

    /// <summary>The embedded DDL (migration 001).</summary>
    public static string Ddl()
    {
        var asm = typeof(MemoryMigrator).Assembly;
        var name = asm.GetManifestResourceNames().Single(n => n.EndsWith("001_schema.sql", StringComparison.Ordinal));
        using var s = asm.GetManifestResourceStream(name)!;
        using var r = new StreamReader(s, System.Text.Encoding.UTF8);
        return r.ReadToEnd();
    }

    public static string DdlSha256() => Wire.Sha256(Ddl());

    /// <summary>Apply the migration when it is not recorded (or recorded under another hash). Returns true when the DDL was run.</summary>
    public async Task<bool> MigrateAsync(CancellationToken ct)
    {
        return await MemoryDb.Guard(async () =>
        {
            await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
            await Exec(conn, "select pg_advisory_lock(hashtext('cervello.mem.migrate'))", ct).ConfigureAwait(false);   // two hosts starting together serialise here
            try
            {
                await RequireExtensions(conn, ct).ConfigureAwait(false);
                var sha = DdlSha256();
                if (await IsRecorded(conn, sha, ct).ConfigureAwait(false)) return false;
                await using (var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false))
                {
                    await using (var ddl = new NpgsqlCommand(Ddl(), conn, tx)) await ddl.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    await using (var rec = new NpgsqlCommand(
                        "insert into mem.schema_migration (version, name, sha256) values (@v, @n, @s) " +
                        "on conflict (version) do update set name = excluded.name, sha256 = excluded.sha256, applied_at = now()", conn, tx))
                    {
                        rec.Parameters.AddWithValue("v", Version);
                        rec.Parameters.AddWithValue("n", Name);
                        rec.Parameters.AddWithValue("s", sha);
                        await rec.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
                _log?.LogInformation("knowledge layer migration {Name} applied", Name);
                return true;
            }
            finally
            {
                try { await Exec(conn, "select pg_advisory_unlock(hashtext('cervello.mem.migrate'))", CancellationToken.None).ConfigureAwait(false); } catch { /* connection is closing */ }
            }
        }).ConfigureAwait(false);
    }

    private static async Task RequireExtensions(NpgsqlConnection conn, CancellationToken ct)
    {
        var have = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = new NpgsqlCommand("select extname from pg_extension", conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await r.ReadAsync(ct).ConfigureAwait(false)) have.Add(r.GetString(0));
        var missing = RequiredExtensions.Where(e => !have.Contains(e)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"the knowledge layer needs the PostgreSQL extension(s) {string.Join(", ", missing)} in the cervello database; they are not installed. " +
                "Create them once as the database owner (create extension <name>); the migrator never creates extensions.");
    }

    private static async Task<bool> IsRecorded(NpgsqlConnection conn, string sha, CancellationToken ct)
    {
        await using var exists = new NpgsqlCommand("select to_regclass('mem.schema_migration') is not null", conn);
        if (!(bool)(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false))!) return false;
        await using var cmd = new NpgsqlCommand("select sha256 from mem.schema_migration where version = @v", conn);
        cmd.Parameters.AddWithValue("v", Version);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is string s && s == sha;
    }

    private static async Task Exec(NpgsqlConnection conn, string sql, CancellationToken ct)
    {
        await using var c = new NpgsqlCommand(sql, conn);
        await c.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

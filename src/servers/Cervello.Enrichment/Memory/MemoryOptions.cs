namespace Cervello.Enrichment.Memory;

/// <summary>
/// Configuration of the knowledge layer (contract section 13). Two keys, both optional:
/// <c>CERVELLO_MEM_ENABLED</c> (default <c>false</c>: every /v3/ route answers 503 layer_disabled and nothing touches the database)
/// and <c>CERVELLO_MEM_CONNECTION</c> (an Npgsql string; when absent the layer reuses the connection of the existing
/// <c>cervello</c> database, <see cref="EnrichmentConfig.PostgresDsn"/>). No other key.
/// </summary>
public sealed record MemoryOptions
{
    public bool Enabled { get; init; }
    public string? Connection { get; init; }

    public static MemoryOptions FromEnvironment() => From(Environment.GetEnvironmentVariable);

    public static MemoryOptions From(Func<string, string?> getEnv)
    {
        var raw = getEnv("CERVELLO_MEM_ENABLED");
        var enabled = false;
        if (!string.IsNullOrWhiteSpace(raw) && !bool.TryParse(raw.Trim(), out enabled))
            throw new InvalidOperationException("CERVELLO_MEM_ENABLED is invalid: expected true or false (default false).");
        var conn = getEnv("CERVELLO_MEM_CONNECTION");
        return new MemoryOptions { Enabled = enabled, Connection = string.IsNullOrWhiteSpace(conn) ? null : conn };
    }
}

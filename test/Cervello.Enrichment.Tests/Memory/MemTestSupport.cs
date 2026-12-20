using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.V2;
using Npgsql;
using Xunit;

namespace Cervello.Enrichment.Tests.Memory;

/// <summary>A fact that runs against a real PostgreSQL 17 (<c>CERVELLO_MEM_TEST_CONNECTION</c>) and is skipped, with a clear message, when it is absent.</summary>
public sealed class MemFactAttribute : FactAttribute
{
    public MemFactAttribute() { if (MemEnv.Connection is null) Skip = MemEnv.SkipMessage; }
}

/// <summary>Theory counterpart of <see cref="MemFactAttribute"/>.</summary>
public sealed class MemTheoryAttribute : TheoryAttribute
{
    public MemTheoryAttribute() { if (MemEnv.Connection is null) Skip = MemEnv.SkipMessage; }
}

public static class MemEnv
{
    public const string Variable = "CERVELLO_MEM_TEST_CONNECTION";
    public static string? Connection => Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } v ? v : null;
    public static string SkipMessage => $"{Variable} is not set: the knowledge layer tests need a real PostgreSQL 17 database (extensions pg_trgm, unaccent, btree_gist available); skipped.";
}

/// <summary>The fixed test clock of the contract (2026-12-02T09:12, Europe/Zurich).</summary>
public static class MemClock
{
    public static readonly DateTime Fixed = new(2026, 12, 2, 9, 12, 0, DateTimeKind.Unspecified);
}

/// <summary>
/// An isolated, migrated layer: its own throw-away database on the test server (created from <c>CERVELLO_MEM_TEST_CONNECTION</c>,
/// dropped on dispose), the real <see cref="MemoryService"/> and <see cref="MemoryHistory"/> over it, and the fixed clock.
/// </summary>
public sealed class TestLayer : IAsyncDisposable
{
    public MemoryDb Db { get; }
    public MemoryService Memory { get; }
    public MemoryHistory History { get; }
    public FixedV2Clock Clock { get; }
    public string ConnectionString { get; }
    public string DatabaseName { get; }
    private readonly string _admin;

    private TestLayer(string admin, string name, string conn, FixedV2Clock clock)
    {
        _admin = admin; DatabaseName = name; ConnectionString = conn; Clock = clock;
        Db = new MemoryDb(conn);
        Memory = new MemoryService(Db, clock);
        History = new MemoryHistory(Db);
    }

    public static async Task<TestLayer> CreateAsync(bool migrate = true, DateTime? now = null)
    {
        var admin = MemEnv.Connection ?? throw new InvalidOperationException(MemEnv.SkipMessage);
        var name = "cv2_ka_" + Guid.NewGuid().ToString("N")[..12];
        await using (var c = new NpgsqlConnection(admin))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand($"create database {name}", c);
            await cmd.ExecuteNonQueryAsync();
        }
        var b = new NpgsqlConnectionStringBuilder(admin) { Database = name, Pooling = true, MaxPoolSize = 20 };
        await using (var c = new NpgsqlConnection(b.ConnectionString))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("create extension pg_trgm; create extension unaccent; create extension btree_gist;", c);
            await cmd.ExecuteNonQueryAsync();
        }
        var layer = new TestLayer(admin, name, b.ConnectionString, new FixedV2Clock(now ?? MemClock.Fixed));
        if (migrate) await new MemoryMigrator(layer.Db).MigrateAsync(CancellationToken.None);
        return layer;
    }

    /// <summary>Loads <c>seed.history.jsonl</c> (head 3) into the empty layer through the history import.</summary>
    public async Task<TestLayer> LoadSeedAsync()
    {
        await using var s = new MemoryStream(MemFixtures.Bytes("seed.history.jsonl"));
        await History.ImportAsync(s, CancellationToken.None);
        return this;
    }

    public async Task<NpgsqlConnection> OpenAsync() => await Db.OpenAsync();

    public async Task<T?> Scalar<T>(string sql, params (string, object?)[] args)
    {
        await using var c = await OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        var o = await cmd.ExecuteScalarAsync();
        return o is null or DBNull ? default : (T)Convert.ChangeType(o, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    public async Task Exec(string sql)
    {
        await using var c = await OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        try
        {
            await using var c = new NpgsqlConnection(_admin);
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand($"drop database if exists {DatabaseName} with (force)", c);
            await cmd.ExecuteNonQueryAsync();
        }
        catch { /* a leftover throw-away database is harmless */ }
    }

    // ── one-call helpers over the service ───────────────────────────────────────────────────
    public Task<JsonObject> Remember(JsonObject request, string loggedBy = "claude", string tool = "cervello_remember") =>
        Memory.RememberAsync(request, new WriteContext(loggedBy, tool, request["logged_at"] is JsonValue v && v.TryGetValue<string>(out var s) ? DateTime.Parse(s) : null), CancellationToken.None);
}

public static class MemFixtures
{
    public static string Root => Path.Combine(AppContext.BaseDirectory, "MemoryFixtures");
    public static byte[] Bytes(string rel) => File.ReadAllBytes(Path.Combine(Root, rel));
    public static string Text(string rel) => Encoding.UTF8.GetString(Bytes(rel));
    public static JsonNode Json(string rel) => JsonNode.Parse(Text(rel))!;
    public static JsonObject Obj(string rel) => (JsonObject)Json(rel);

    /// <summary>The pairs <c>&lt;name&gt;.request.json</c> / <c>&lt;name&gt;.response.json</c> of the fixtures folder (names without extension).</summary>
    public static IEnumerable<string> Pairs(string folder = "") =>
        Directory.GetFiles(Path.Combine(Root, folder), "*.request.json").Select(f => Path.GetFileName(f)[..^".request.json".Length]).OrderBy(x => x, StringComparer.Ordinal);

    /// <summary>Replaces a string value <c>{{march-01.results[0].statement}}</c> by that value of an earlier response of the same folder.</summary>
    public static JsonNode Substitute(JsonNode node, IReadOnlyDictionary<string, JsonNode> responses) => node switch
    {
        JsonObject o => new JsonObject(o.Select(kv => KeyValuePair.Create(kv.Key, kv.Value is null ? null : Substitute(kv.Value, responses)))),
        JsonArray a => new JsonArray(a.Select(x => x is null ? null : Substitute(x, responses)).ToArray()),
        JsonValue v when v.TryGetValue<string>(out var s) && Regex.Match(s, @"^\{\{([^.]+)\.(.+)\}\}$") is { Success: true } m => Lookup(responses[m.Groups[1].Value], m.Groups[2].Value),
        _ => node.DeepClone(),
    };

    private static JsonNode Lookup(JsonNode root, string path)
    {
        var cur = root;
        foreach (Match m in Regex.Matches(path, @"([A-Za-z_]+)|\[(\d+)\]"))
            cur = m.Groups[1].Success ? cur[m.Groups[1].Value]! : cur[int.Parse(m.Groups[2].Value)]!;
        return cur.DeepClone();
    }
}

/// <summary>
/// Compares an answer with a fixture: JSON values, key order ignored; a string <c>"&lt;id:x&gt;"</c> in the expectation matches any id of prefix
/// <c>x_</c> (32 hex). <paramref name="allowExtra"/> names keys the answer may carry beyond the fixture; <paramref name="skip"/> names keys whose value is not compared.
/// </summary>
public static class FixtureMatch
{
    public static List<string> Diff(JsonNode? expected, JsonNode? actual, ISet<string>? allowExtra = null, ISet<string>? skip = null)
    {
        var d = new List<string>();
        expected = expected is null ? null : JsonNode.Parse(expected.ToJsonString());   // nodes built in code carry CLR numbers: normalise by a round trip
        actual = actual is null ? null : JsonNode.Parse(actual.ToJsonString());
        Walk(expected, actual, "$", allowExtra ?? new HashSet<string>(), skip ?? new HashSet<string>(), d);
        return d;
    }

    public static void AssertMatches(JsonNode? expected, JsonNode? actual, ISet<string>? allowExtra = null, ISet<string>? skip = null, string label = "")
    {
        var d = Diff(expected, actual, allowExtra, skip);
        Assert.True(d.Count == 0, $"{label} differs from the fixture:\n  " + string.Join("\n  ", d.Take(12)) + $"\nactual: {actual?.ToJsonString()}");
    }

    private static void Walk(JsonNode? e, JsonNode? a, string path, ISet<string> extra, ISet<string> skip, List<string> d)
    {
        if (e is null || a is null) { if (!(e is null && a is null)) d.Add($"{path}: expected {Short(e)} but was {Short(a)}"); return; }
        switch (e)
        {
            case JsonObject eo when a is JsonObject ao:
                foreach (var kv in eo)
                {
                    if (skip.Contains(kv.Key)) continue;
                    if (!ao.TryGetPropertyValue(kv.Key, out var av)) { d.Add($"{path}.{kv.Key}: missing"); continue; }
                    Walk(kv.Value, av, path + "." + kv.Key, extra, skip, d);
                }
                foreach (var kv in ao)
                    if (!eo.ContainsKey(kv.Key) && !extra.Contains(kv.Key) && !skip.Contains(kv.Key)) d.Add($"{path}.{kv.Key}: unexpected");
                break;
            case JsonArray ea when a is JsonArray aa:
                if (ea.Count != aa.Count) { d.Add($"{path}: expected {ea.Count} items but was {aa.Count}"); return; }
                for (var i = 0; i < ea.Count; i++) Walk(ea[i], aa[i], $"{path}[{i}]", extra, skip, d);
                break;
            case JsonValue ev when a is JsonValue av2:
                var ee = ev.GetValue<JsonElement>(); var ae = av2.GetValue<JsonElement>();
                if (ee.ValueKind == JsonValueKind.String && ae.ValueKind == JsonValueKind.String)
                {
                    var es = ee.GetString()!; var s = ae.GetString()!;
                    var m = Regex.Match(es, "^<id:([a-z])>$");
                    if (m.Success) { if (!Regex.IsMatch(s, "^" + m.Groups[1].Value + "_[0-9a-f]{32}$")) d.Add($"{path}: expected an id of prefix {m.Groups[1].Value}_ but was {s}"); }
                    else if (es != s) d.Add($"{path}: expected \"{es}\" but was \"{s}\"");
                }
                else if (ee.ValueKind != ae.ValueKind || ee.GetRawText() != ae.GetRawText())
                {
                    if (!(ee.ValueKind == JsonValueKind.Number && ae.ValueKind == JsonValueKind.Number && ee.GetDecimal() == ae.GetDecimal()))
                        d.Add($"{path}: expected {ee.GetRawText()} but was {ae.GetRawText()}");
                }
                break;
            default:
                d.Add($"{path}: expected {Short(e)} but was {Short(a)}");
                break;
        }
    }

    private static string Short(JsonNode? n) { var s = n?.ToJsonString() ?? "null"; return s.Length > 80 ? s[..80] + "..." : s; }
}

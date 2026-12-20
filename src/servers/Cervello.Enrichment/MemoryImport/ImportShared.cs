using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.MemoryImport;

/// <summary>An existing person-like entity whose <c>name</c> equals a queried name after <c>mem.norm</c>, with that name's statement id.</summary>
public sealed record ExistingNamed(string EntityId, string NameStatementId);

/// <summary>
/// Finds the existing entities that carry an equal normalised full name, through <see cref="IMemory.ResolveAsync"/> then
/// <see cref="IMemory.RecallAsync"/> (package B never calls SQL). Used only to PROPOSE identity links (contract 10.1, 10.3): never to merge.
/// </summary>
public static class NameIndex
{
    public static async Task<Dictionary<string, List<ExistingNamed>>> FindAsync(
        IMemory memory, IEnumerable<string> names, string kind, CancellationToken ct)
    {
        var found = new Dictionary<string, List<ExistingNamed>>(StringComparer.Ordinal);
        foreach (var norm in names.Select(n => MemNorm.Norm(n)).Where(n => n is not null).Select(n => n!).Distinct(StringComparer.Ordinal))
        {
            var matches = await memory.FindByNormNameAsync(norm, kind, ct).ConfigureAwait(false);
            var list = matches.Where(m => m.Predicate == "name").Select(m => new ExistingNamed(m.EntityId, m.StatementId))
                .OrderBy(m => m.EntityId, StringComparer.Ordinal).ToList();
            if (list.Count > 0) found[norm] = list;
        }
        return found;
    }
}

/// <summary>JSON builders shared by the three importers (contract 4.1, 4.2).</summary>
public static class ImportJson
{
    public static string? DecodeUtf8(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    public static void RequireOutcome(JsonObject answer, bool confirm)
    {
        // A preview can race with a committed request under the same key and receive its replay.
        if (!confirm && answer["status"]?.GetValue<string>() == "preview") return;
        LayerBatches.RequireCommitted(answer);
    }

    public static JsonObject SourceRecordEvidence(string recordKey) => new() { ["kind"] = "source_record", ["record_key"] = recordKey };

    public static JsonObject Operator(string wording, string saidAt) => new() { ["kind"] = "operator_statement", ["wording"] = wording, ["said_at"] = saidAt };

    public static JsonObject Inference(IEnumerable<string> premises, string rationale)
    {
        var p = new JsonArray();
        foreach (var x in premises.Distinct(StringComparer.Ordinal)) p.Add(x);
        return new JsonObject { ["kind"] = "agent_inference", ["premises"] = p, ["rationale"] = rationale };
    }

    public static string Date(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The wire form of 3.1: start unknown or an approx window, end <c>last_seen</c> on <paramref name="lastSeen"/>.</summary>
    public static JsonObject Valid(DateOnly lastSeen, (DateOnly lo, DateOnly hi)? window = null)
    {
        var from = window is { } w
            ? new JsonObject { ["precision"] = "approx", ["window"] = new JsonArray(Date(w.lo), Date(w.hi)) }
            : new JsonObject { ["precision"] = "unknown" };
        return new JsonObject { ["from"] = from, ["to"] = new JsonObject { ["precision"] = "last_seen", ["date"] = Date(lastSeen) } };
    }

    public static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    /// <summary>Canonical JSON: sorted keys, no whitespace (the form the digests and the identical-original tests compare).</summary>
    public static string Canonical(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(sb, node);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, JsonNode? n)
    {
        switch (n)
        {
            case null: sb.Append("null"); break;
            case JsonObject o:
                sb.Append('{');
                var first = true;
                foreach (var (k, v) in o.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(System.Text.Json.JsonSerializer.Serialize(k, V2Json.Options)).Append(':');
                    Write(sb, v);
                }
                sb.Append('}');
                break;
            case JsonArray a:
                sb.Append('[');
                for (var i = 0; i < a.Count; i++) { if (i > 0) sb.Append(','); Write(sb, a[i]); }
                sb.Append(']');
                break;
            default: sb.Append(n.ToJsonString(V2Json.Options)); break;
        }
    }

    /// <summary>The import envelope of 4.7.</summary>
    public static JsonObject Envelope(string kind, string scope, string fileSha, DateOnly observedOn, bool complete, string? previous, JsonObject meta, JsonArray records) => new()
    {
        ["kind"] = kind, ["scope"] = scope, ["file_sha256"] = fileSha, ["observed_on"] = Date(observedOn), ["complete"] = complete,
        ["previous_import"] = previous, ["meta"] = meta, ["records"] = records,
    };

    public static JsonObject Request(string idempotencyKey, string source, JsonObject import, JsonArray operations, DateTime logged, string tool, bool confirm = true) => new()
    {
        ["idempotency_key"] = idempotencyKey,
        ["confirm"] = confirm,
        ["source"] = source,
        ["import"] = import,
        ["operations"] = operations,
        ["logged_by"] = "import",
        ["tool"] = tool,
        ["logged_at"] = ZurichTime.Minute(logged),
    };

    /// <summary>A strictly validated date <c>YYYY-MM-DD</c>.</summary>
    public static bool TryDate(string? s, out DateOnly d)
    {
        d = default;
        return s is { Length: 10 } && DateOnly.TryParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out d);
    }

    public static async Task<RepoFile?> ReadAsync(IRepoFiles repo, string path, CancellationToken ct) =>
        await RepoMutator.Guard(() => repo.ReadAsync(path, ct)).ConfigureAwait(false);
}

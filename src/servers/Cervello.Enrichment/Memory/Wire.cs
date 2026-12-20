using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

/// <summary>Wire form of ids (prefix + 32 lowercase hex), canonical JSON and small JSON helpers (contract global rule 6, section 11).</summary>
internal static class Wire
{
    public const string Entity = "e_", Statement = "s_", Mention = "m_", Document = "d_", DocRevision = "v_", SourceRecord = "r_",
        Retraction = "x_", Review = "w_", Evidence = "n_", Import = "i_", ChangeSet = "c_", EventVersion = "e_";

    public static string Id(string prefix, Guid g) => prefix + g.ToString("N");
    public static string? IdOrNull(string prefix, Guid? g) => g is null ? null : prefix + g.Value.ToString("N");

    public static bool TryParse(string? s, string prefix, out Guid g)
    {
        g = default;
        if (s is null || s.Length != prefix.Length + 32 || !s.StartsWith(prefix, StringComparison.Ordinal)) return false;
        for (var i = prefix.Length; i < s.Length; i++)
        {
            var c = s[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        }
        return Guid.TryParseExact(s.AsSpan(prefix.Length), "N", out g);
    }

    public static Guid Parse(string s, string prefix) =>
        TryParse(s, prefix, out var g) ? g : throw V2Exception.BadRequest("invalid_field", "an id is malformed");

    public static string Date(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static string? DateOrNull(DateOnly? d) => d is null ? null : Date(d.Value);
    public static string Instant(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
    public static string Local(DateTime local) => local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
    public static string Minute(DateTime local) => local.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);

    // ── canonical JSON: keys sorted (ordinal), no whitespace, non-ASCII raw, the escapes of Python's json.dumps(ensure_ascii=False) ──
    public static string Canon(JsonNode? node) => CanonJson.Serialize(node);

    public static string Sha256(string text) => Sha256(Encoding.UTF8.GetBytes(text));
    public static string Sha256(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

    public static JsonNode? ParseJson(string? json) => json is null ? null : JsonNode.Parse(json);
}

using System.Globalization;
using System.Text.Json;

namespace Cervello.Enrichment.V2;

/// <summary>
/// Strict reader over a JSON request object: typed accessors that report <c>missing_field</c> /
/// <c>invalid_field</c>, and rejection of unknown keys (contract 6.0: "has an unknown key is 400").
/// </summary>
public sealed class V2Request
{
    private readonly JsonElement _obj;
    private readonly string _prefix;
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public V2Request(JsonElement obj, string prefix = "")
    {
        if (obj.ValueKind != JsonValueKind.Object)
            throw V2Exception.BadRequest("invalid_json", "the request body must be a JSON object");
        _obj = obj;
        _prefix = prefix;
    }

    public static V2Request Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return new V2Request(doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            throw V2Exception.BadRequest("invalid_json", "the request body is not valid JSON");
        }
    }

    public JsonElement Element => _obj;

    private string P(string key) => _prefix.Length == 0 ? key : _prefix + "." + key;

    public bool Has(string key) => _obj.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null;

    public JsonElement? Raw(string key)
    {
        _seen.Add(key);
        return _obj.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
    }

    public string? String(string key, bool required = false, int maxLen = int.MaxValue, bool singleLine = false, bool allowEmpty = false)
    {
        var v = Raw(key);
        if (v is null)
        {
            if (required) throw V2Exception.BadRequest("missing_field", $"{P(key)} is required", V2Exception.Problem(P(key), "required"));
            return null;
        }
        if (v.Value.ValueKind != JsonValueKind.String)
            throw V2Exception.BadRequest("invalid_field", $"{P(key)} must be a string", V2Exception.Problem(P(key), "must be a string"));
        var s = v.Value.GetString()!;
        if (singleLine)
        {
            s = s.Trim();
            if (s.Contains('\n', StringComparison.Ordinal) || s.Contains('\r', StringComparison.Ordinal))
                throw V2Exception.BadRequest("invalid_field", $"{P(key)} must be a single line", V2Exception.Problem(P(key), "must be a single line"));
        }
        if ((!allowEmpty && s.Trim().Length == 0) || s.Length > maxLen)
            throw V2Exception.BadRequest("invalid_field", $"{P(key)} is empty or too long", V2Exception.Problem(P(key), $"length must be 1..{maxLen}"));
        return s;
    }

    public bool Bool(string key, bool dflt = false)
    {
        var v = Raw(key);
        if (v is null) return dflt;
        if (v.Value.ValueKind is JsonValueKind.True) return true;
        if (v.Value.ValueKind is JsonValueKind.False) return false;
        throw V2Exception.BadRequest("invalid_field", $"{P(key)} must be a boolean", V2Exception.Problem(P(key), "must be a boolean"));
    }

    public int? Int(string key, int min, int max)
    {
        var v = Raw(key);
        if (v is null) return null;
        if (v.Value.ValueKind != JsonValueKind.Number || !v.Value.TryGetInt32(out var n) || n < min || n > max)
            throw V2Exception.BadRequest("invalid_field", $"{P(key)} must be an integer {min}..{max}", V2Exception.Problem(P(key), $"must be an integer {min}..{max}"));
        return n;
    }

    public List<string>? Strings(string key, int maxItems, int minLen = 1, int maxLen = 120, bool required = false)
    {
        var v = Raw(key);
        if (v is null)
        {
            if (required) throw V2Exception.BadRequest("missing_field", $"{P(key)} is required", V2Exception.Problem(P(key), "required"));
            return null;
        }
        if (v.Value.ValueKind != JsonValueKind.Array)
            throw V2Exception.BadRequest("invalid_field", $"{P(key)} must be an array", V2Exception.Problem(P(key), "must be an array"));
        var list = new List<string>();
        var i = 0;
        foreach (var e in v.Value.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.String)
                throw V2Exception.BadRequest("invalid_field", $"{P(key)}[{i}] must be a string", V2Exception.Problem($"{P(key)}[{i}]", "must be a string"));
            var s = e.GetString()!.Trim();
            if (s.Length < minLen || s.Length > maxLen || s.Contains('\n', StringComparison.Ordinal))
                throw V2Exception.BadRequest("invalid_field", $"{P(key)}[{i}] is invalid", V2Exception.Problem($"{P(key)}[{i}]", $"single line, length {minLen}..{maxLen}"));
            list.Add(s);
            i++;
        }
        if (list.Count > maxItems)
            throw V2Exception.BadRequest("invalid_field", $"{P(key)} has too many items", V2Exception.Problem(P(key), $"at most {maxItems} items"));
        return list;
    }

    /// <summary>Reject keys that were never read (unknown keys).</summary>
    public void RejectUnknown()
    {
        foreach (var p in _obj.EnumerateObject())
            if (!_seen.Contains(p.Name))
                throw V2Exception.BadRequest("invalid_field", $"unknown field {P(p.Name)}", V2Exception.Problem(P(p.Name), "unknown field"));
    }

    // ── value parsers ───────────────────────────────────────────────────────────────────────────

    public static bool TryMinute(string s, out DateTime value) =>
        DateTime.TryParseExact(s, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

    public static bool TryDate(string s, out DateTime value) =>
        DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
}

using System.Text;
using System.Text.Json;

namespace Cervello.Enrichment.Memory;

/// <summary>
/// The verdict of one statement for one question date, ported line by line from <c>mem.time_verdict</c> (contract 3.3; 001_schema.sql).
/// The SQL function stays the reference: <c>ReadModelEquivalenceTests</c> compares this port with it. Retractions and polarity are the caller's.
/// </summary>
internal static class TimeVerdict
{
    public const string Supported = "supported", Possible = "possible", Unknown = "unknown";

    public static (string Class, string Reason) Of(DateOnly x, Stmt s) =>
        Compute(x, s.VfPrec, s.VfLo, s.VfHi, s.VtPrec, s.VtLo, s.VtHi, s.Anchor, s.Obs);

    public static (string Class, string Reason) Compute(DateOnly x, string vfPrec, DateOnly? vfLo, DateOnly? vfHi, string vtPrec, DateOnly? vtLo, DateOnly? vtHi,
                                                        DateOnly anchor, DateOnly[] obs)
    {
        var startKnown = vfPrec is "day" or "month" or "year" || (vfPrec == "approx" && vfHi is not null);
        var seen = vtPrec == "last_seen";
        var sureFrom = startKnown ? vfHi : null;
        var sureTo = vtPrec is "day" or "month" or "year" || (vtPrec == "approx" && vtHi is not null) || seen ? vtLo : null;
        if (sureFrom is not null && sureTo is not null && sureFrom <= x && x <= sureTo) return (Supported, "in_range");
        // (seen and p_x = p_vt_lo) or p_x = any(p_obs): a NULL comparison is not true
        if ((seen && vtLo is not null && x == vtLo) || Array.IndexOf(obs, x) >= 0) return (Supported, "observed");

        // first_obs / last_sup: min and max over the observation dates and, for last_seen, its own date (NULLs ignored)
        DateOnly? firstObs = null, lastSup = null;
        foreach (var d in obs) { if (firstObs is null || d < firstObs) firstObs = d; if (lastSup is null || d > lastSup) lastSup = d; }
        if (seen && vtLo is { } l) { if (firstObs is null || l < firstObs) firstObs = l; if (lastSup is null || l > lastSup) lastSup = l; }

        var possFrom = startKnown ? vfLo : firstObs;
        DateOnly? possTo;
        bool bounded;
        if (vtPrec is "day" or "month" or "year" || (vtPrec == "approx" && vtHi is not null)) { possTo = vtHi; bounded = true; }
        else if (vtPrec is "last_seen" or "open") { possTo = null; bounded = false; }                 // carried: possible, never supported
        else { possTo = anchor.AddDays(-1); bounded = true; }                                          // ended at an unknown date, before the anchor

        if (possFrom is not null && possFrom <= x && (!bounded || (possTo is not null && x <= possTo)))
            return (Possible, bounded ? "in_window" : lastSup is null ? "open_ended" : x > lastSup ? "carried" : "in_window");

        string reason;
        if (possFrom is null || (!startKnown && x < possFrom)) reason = "dates_unknown";
        else if (x < possFrom) reason = "before_start";
        else if (bounded && possTo is not null && x > possTo) reason = "ended";
        else reason = "outside_range";
        return (Unknown, reason);
    }
}

/// <summary>
/// A canonical text of a JSON value such that two values have the same key exactly when PostgreSQL's <c>jsonb</c> calls them equal:
/// numbers by value (<c>1</c> equals <c>1.0</c>), object keys in any order, strings and the rest exactly.
/// </summary>
internal static class JsonKey
{
    public static string Of(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var sb = new StringBuilder(json.Length + 8);
        Write(doc.RootElement, sb);
        return sb.ToString();
    }

    private static void Write(JsonElement e, StringBuilder sb)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                var props = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var p in e.EnumerateObject()) props[p.Name] = p.Value;        // a repeated key: the last wins, as in jsonb
                sb.Append('{');
                foreach (var kv in props) { sb.Append(JsonSerializer.Serialize(kv.Key)).Append(':'); Write(kv.Value, sb); sb.Append(','); }
                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append('[');
                foreach (var v in e.EnumerateArray()) { Write(v, sb); sb.Append(','); }
                sb.Append(']');
                break;
            case JsonValueKind.String: sb.Append(JsonSerializer.Serialize(e.GetString())); break;
            case JsonValueKind.Number: sb.Append(Number(e.GetRawText())); break;
            case JsonValueKind.True: sb.Append("true"); break;
            case JsonValueKind.False: sb.Append("false"); break;
            default: sb.Append("null"); break;
        }
    }

    /// <summary>sign, significant digits and a power of ten: <c>1</c>, <c>1.0</c>, <c>10e-1</c> and <c>0.1e1</c> are one number.</summary>
    private static string Number(string raw)
    {
        var i = 0;
        var neg = raw[0] == '-'; if (neg) i++;
        var mant = new StringBuilder();
        var frac = 0;
        var seenDot = false;
        for (; i < raw.Length && raw[i] != 'e' && raw[i] != 'E'; i++)
        {
            if (raw[i] == '.') { seenDot = true; continue; }
            mant.Append(raw[i]);
            if (seenDot) frac++;
        }
        long exp = 0;
        if (i < raw.Length) exp = long.Parse(raw.AsSpan(i + 1), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture);
        var digits = mant.ToString().TrimStart('0');
        if (digits.Length == 0) return "0";
        exp -= frac;
        var trimmed = digits.TrimEnd('0');
        exp += digits.Length - trimmed.Length;
        return (neg ? "-" : "") + trimmed + "e" + exp.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}

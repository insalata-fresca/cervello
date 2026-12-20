using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

/// <summary>Syntax checks of a remember request (contract 4.3 steps 1 and 2). Every failure is a 400 with a machine code and a content-free path.</summary>
internal static class Check
{
    public static V2Exception Bad(string code, string path, string problem) => V2Exception.BadRequest(code, "the request is invalid: " + problem, V2Exception.Problem(path, problem));

    public static void OnlyKeys(JsonObject o, string path, params string[] allowed)
    {
        foreach (var kv in o)
            if (!allowed.Contains(kv.Key)) throw Bad("invalid_field", Join(path, kv.Key), "unknown key");
    }

    public static string Join(string path, string key) => path.Length == 0 ? key : path + "." + key;

    public static JsonNode? Get(JsonObject o, string key) => o.TryGetPropertyValue(key, out var n) ? n : null;

    public static string? Str(JsonObject o, string key, string path, bool required, int min = 1, int max = 20000, Regex? pattern = null)
    {
        var p = Join(path, key);
        var n = Get(o, key);
        if (n is null) { if (required) throw Bad("missing_field", p, "required"); return null; }
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.String) throw Bad("invalid_field", p, "must be a string");
        var s = v.GetValue<string>();
        if (s.Length < min || s.Length > max) throw Bad("invalid_field", p, $"length must be {min}..{max}");
        if (pattern is not null && !pattern.IsMatch(s)) throw Bad("invalid_field", p, "has an invalid form");
        return s;
    }

    public static bool? Bool(JsonObject o, string key, string path, bool required = false)
    {
        var p = Join(path, key);
        var n = Get(o, key);
        if (n is null) { if (required) throw Bad("missing_field", p, "required"); return null; }
        if (n is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False) return v.GetValue<bool>();
        throw Bad("invalid_field", p, "must be true or false");
    }

    public static long? Int(JsonObject o, string key, string path, bool required, long min, long max)
    {
        var p = Join(path, key);
        var n = Get(o, key);
        if (n is null) { if (required) throw Bad("missing_field", p, "required"); return null; }
        if (n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.GetValue<JsonElement>().TryGetInt64(out var l) && l >= min && l <= max) return l;
        throw Bad("invalid_field", p, $"must be an integer {min}..{max}");
    }

    public static JsonObject? Obj(JsonObject o, string key, string path, bool required = false)
    {
        var p = Join(path, key);
        var n = Get(o, key);
        if (n is null) { if (required) throw Bad("missing_field", p, "required"); return null; }
        return n as JsonObject ?? throw Bad("invalid_field", p, "must be an object");
    }

    public static JsonArray? Arr(JsonObject o, string key, string path, bool required, int min, int max)
    {
        var p = Join(path, key);
        var n = Get(o, key);
        if (n is null) { if (required) throw Bad("missing_field", p, "required"); return null; }
        if (n is not JsonArray a) throw Bad("invalid_field", p, "must be an array");
        if (a.Count < min || a.Count > max) throw Bad(a.Count > max ? "too_large" : "invalid_field", p, $"must hold {min}..{max} items");
        return a;
    }

    public static DateOnly? Date(JsonObject o, string key, string path, bool required)
    {
        var s = Str(o, key, path, required, 10, 10);
        if (s is null) return null;
        return TryDate(s, out var d) ? d : throw Bad("invalid_field", Join(path, key), "must be a date YYYY-MM-DD");
    }

    public static bool TryDate(string s, out DateOnly d) =>
        DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d);

    public static readonly Regex PredicateName = new("^[a-z][a-z0-9_]*(\\.[a-z][a-z0-9_]*)*$", RegexOptions.CultureInvariant);
    public static readonly Regex KindName = new("^[a-z][a-z0-9_]{0,39}$", RegexOptions.CultureInvariant);
    public static readonly Regex RefName = new("^\\$[A-Za-z][A-Za-z0-9_]{0,39}$", RegexOptions.CultureInvariant);
}

/// <summary>One side of a valid-time window (contract 3.1) as stored: precision and the interval of possible dates.</summary>
internal sealed record TimeSide(string Prec, DateOnly? Lo, DateOnly? Hi);

internal sealed record ValidTime(TimeSide From, TimeSide To, string? Wording, DateOnly? SaidAt)
{
    public static ValidTime Default => new(new("unknown", null, null), new("open", null, null), null, null);

    public static ValidTime Parse(JsonObject? valid, string path)
    {
        if (valid is null) return Default;
        Check.OnlyKeys(valid, path, "from", "to", "wording", "said_at");
        var from = Side(Check.Obj(valid, "from", path), Check.Join(path, "from"), false);
        var to = Side(Check.Obj(valid, "to", path), Check.Join(path, "to"), true);
        return new ValidTime(from, to, Check.Str(valid, "wording", path, false), Check.Date(valid, "said_at", path, false));
    }

    private static TimeSide Side(JsonObject? o, string path, bool isEnd)
    {
        if (o is null) return isEnd ? new("open", null, null) : new("unknown", null, null);
        Check.OnlyKeys(o, path, "precision", "date", "window");
        var allowed = isEnd ? new[] { "day", "month", "year", "approx", "unknown", "last_seen", "open" } : new[] { "day", "month", "year", "approx", "unknown" };
        var prec = Check.Str(o, "precision", path, true, 1, 20)!;
        if (!allowed.Contains(prec)) throw Check.Bad("invalid_field", Check.Join(path, "precision"), "unknown precision");
        var date = Check.Str(o, "date", path, false, 1, 10);
        switch (prec)
        {
            case "unknown": case "open":
                if (date is not null || o.ContainsKey("window")) throw Check.Bad("invalid_field", Check.Join(path, "date"), "not allowed with this precision");
                return new(prec, null, null);
            case "approx":
                if (date is not null) throw Check.Bad("invalid_field", Check.Join(path, "date"), "approx takes an optional window");
                var w = Check.Arr(o, "window", path, false, 2, 2);
                if (w is null) return new(prec, null, null);
                if (w[0] is not JsonValue a || w[1] is not JsonValue b || a.GetValueKind() != JsonValueKind.String || b.GetValueKind() != JsonValueKind.String
                    || !Check.TryDate(a.GetValue<string>(), out var lo) || !Check.TryDate(b.GetValue<string>(), out var hi) || lo > hi)
                    throw Check.Bad("invalid_field", Check.Join(path, "window"), "must be two dates, the first not after the second");
                return new(prec, lo, hi);
            default:
                if (o.ContainsKey("window")) throw Check.Bad("invalid_field", Check.Join(path, "window"), "only approx takes a window");
                if (date is null) throw Check.Bad("date_required", Check.Join(path, "date"), "the precision needs a date");
                return prec switch
                {
                    "day" or "last_seen" => Check.TryDate(date, out var d) ? new(prec, d, d) : throw Check.Bad("invalid_field", Check.Join(path, "date"), "must be YYYY-MM-DD"),
                    "month" => DateOnly.TryParseExact(date, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var m)
                        ? new(prec, m, m.AddMonths(1).AddDays(-1)) : throw Check.Bad("invalid_field", Check.Join(path, "date"), "must be YYYY-MM"),
                    _ => DateOnly.TryParseExact(date, "yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var y)
                        ? new(prec, y, y.AddYears(1).AddDays(-1)) : throw Check.Bad("invalid_field", Check.Join(path, "date"), "must be YYYY"),
                };
        }
    }
}

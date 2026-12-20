using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cervello.Enrichment.V2;

/// <summary>Result of parsing a recording title (contract section 3).</summary>
public sealed record ParsedTitle(
    bool Matched,
    DateTime RecordedAt,
    int Year,
    string YearSource,
    IReadOnlyList<string> Tokens,
    IReadOnlyList<string> IgnoredTokens);

/// <summary>
/// The title parser (contract section 3): datetime grammar (3.1), year inference (3.2), tokenisation of
/// participant hints (3.3), fallback (3.6). Pure: no I/O, no clock.
/// </summary>
public static class TitleParser
{
    private static readonly Regex DateTimeRx = new(
        @"\b(September|January|February|March|April|June|July|August|October|November|December|Sept|Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)\.?\s+([0-9]{1,2})\s+at\s+([0-9]{1,2})[:.-]([0-9]{2})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] MonthKeys =
        ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    private static readonly HashSet<string> Stopwords = new(StringComparer.Ordinal)
    {
        "after", "with", "and", "et", "e", "und", "con", "avec", "mit", "copy", "of", "call", "meeting", "recording", "rec", "w",
    };

    /// <summary>Parse a stem. <paramref name="mtime"/> is converted to Europe/Zurich wall clock.</summary>
    public static ParsedTitle Parse(string stem, DateTimeOffset mtime)
    {
        ArgumentNullException.ThrowIfNull(stem);
        var local = ZurichTime.FromOffset(mtime);
        var m = DateTimeRx.Match(stem);
        if (m.Success)
        {
            var month = Array.IndexOf(MonthKeys, m.Groups[1].Value[..3].ToLowerInvariant()) + 1;
            var day = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var hour = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            var minute = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
            if (hour <= 23 && minute <= 59 && day >= 1)
            {
                for (var step = 0; step < 8; step++)
                {
                    var year = local.Year - step;
                    if (year < 1 || day > DateTime.DaysInMonth(year, month)) continue;
                    var cand = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
                    if (cand > local) continue;
                    var pre = stem[..m.Index];
                    var post = stem[(m.Index + m.Length)..];
                    var (tokens, ignored) = Tokenise(pre + " " + post);
                    return new ParsedTitle(true, cand, year, "mtime", tokens, ignored);
                }
            }
        }
        // Fallback (3.6): mtime in Zurich truncated to the minute, tokens from the whole stem.
        var fb = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Unspecified);
        var (ft, fi) = Tokenise(stem);
        return new ParsedTitle(false, fb, fb.Year, "fallback", ft, fi);
    }

    /// <summary>
    /// Tokens of an archived title (re-open, 6.7): the datetime part is removed when present, otherwise the
    /// whole stem is tokenised. Returns whether the datetime part was found.
    /// </summary>
    public static (bool matched, IReadOnlyList<string> tokens, IReadOnlyList<string> ignored) TokensOfStoredTitle(string title)
    {
        var m = DateTimeRx.Match(title);
        if (!m.Success)
        {
            var (t0, i0) = Tokenise(title);
            return (false, t0, i0);
        }
        var (t, i) = Tokenise(title[..m.Index] + " " + title[(m.Index + m.Length)..]);
        return (true, t, i);
    }

    /// <summary>Section 3.3 tokenisation. Returns the kept tokens and the ignored spellings, in order.</summary>
    public static (IReadOnlyList<string> tokens, IReadOnlyList<string> ignored) Tokenise(string text)
    {
        var tokens = new List<string>();
        var ignored = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pieces = text.Split(
            [' ', '\t', '\r', '\n', ' ', ',', ';', '+', '&', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in pieces)
        {
            var piece = raw.Trim('.', '(', ')', '[', ']', '"', '\'', '-');
            if (piece.Length == 0) continue;
            if (IsNumericOnly(piece)) { ignored.Add(piece); continue; }
            var folded = Fold.Slug(piece);
            if (folded.Length < 2 || Stopwords.Contains(folded)) { ignored.Add(piece); continue; }
            if (!seen.Add(folded)) continue; // later duplicate: dropped silently
            tokens.Add(piece);
        }
        return (tokens, ignored);
    }

    private static bool IsNumericOnly(string s)
    {
        foreach (var c in s)
            if (!((c >= '0' && c <= '9') || c is ':' or '.' or ',' or '/' or '-')) return false;
        return true;
    }
}

/// <summary>Transcript id (contract 2.3): date-time plus the folded title tokens, never name resolution.</summary>
public static class TranscriptIds
{
    private static readonly Regex IdRx = new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}_[0-9]{4}_[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant);

    public static bool IsValid(string id) => id.Length <= 100 && IdRx.IsMatch(id);

    public static string Build(DateTime recordedAt, IReadOnlyList<string> tokens)
    {
        var prefix = recordedAt.ToString("yyyy-MM-dd'_'HHmm'_'", CultureInfo.InvariantCulture);
        var slugpart = tokens.Count == 0 ? "unknown" : string.Join('-', tokens.Select(Fold.Slug));
        var id = prefix + slugpart;
        if (id.Length <= 100) return id;
        var parts = slugpart.Split('-').ToList();
        while (parts.Count > 1 && prefix.Length + string.Join('-', parts).Length > 100)
            parts.RemoveAt(parts.Count - 1);
        var joined = string.Join('-', parts);
        if (prefix.Length + joined.Length > 100) joined = joined[..(100 - prefix.Length)].TrimEnd('-');
        return prefix + joined;
    }

    /// <summary>The recorded-at prefix of an id (<c>YYYY-MM-DDTHH:MM</c>), or null when the id is malformed.</summary>
    public static string? Prefix(string id)
    {
        if (!IsValid(id)) return null;
        return $"{id[..10]}T{id.Substring(11, 2)}:{id.Substring(13, 2)}";
    }
}

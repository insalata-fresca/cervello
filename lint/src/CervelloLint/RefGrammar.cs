using System.Text.RegularExpressions;

namespace CervelloLint;

/// <summary>
/// SCHEMAS.md §1 ref grammar: &lt;scheme&gt;://&lt;id&gt;[#&lt;fragment&gt;], plus the
/// repo-relative-path form (no scheme, e.g. "career/reference/foo.md#heading").
/// </summary>
public static partial class RefGrammar
{
    // scheme://id[#fragment] - id is any run of non-whitespace, non-# chars.
    [GeneratedRegex(@"^(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*)://(?<id>[^\s#]+)(#(?<fragment>\S+))?$")]
    private static partial Regex SchemedRefPattern();

    // A bare repo-relative path ref: no "scheme://", optionally "#heading".
    [GeneratedRegex(@"^(?<path>[^\s#:]+(?:/[^\s#:]+)*\.[a-zA-Z0-9]+)(#(?<fragment>\S+))?$")]
    private static partial Regex PathRefPattern();

    /// <summary>Extracts every `source: ref[ ref...]` token list following a
    /// "source:" marker in a timeline-style line. Refs are whitespace-separated.</summary>
    public static List<string> ExtractSourceRefs(string line)
    {
        var idx = line.LastIndexOf("source:", StringComparison.Ordinal);
        if (idx < 0)
        {
            return new List<string>();
        }

        var tail = line[(idx + "source:".Length)..].Trim();
        if (tail.Length == 0)
        {
            return new List<string>();
        }

        return tail.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    public sealed record ParsedRef(bool Parses, string? Scheme, string? Id, string? Fragment, bool IsPathForm);

    public static ParsedRef Parse(string refText)
    {
        var m = SchemedRefPattern().Match(refText);
        if (m.Success)
        {
            return new ParsedRef(true, m.Groups["scheme"].Value, m.Groups["id"].Value,
                m.Groups["fragment"].Success ? m.Groups["fragment"].Value : null, false);
        }

        var pm = PathRefPattern().Match(refText);
        if (pm.Success)
        {
            return new ParsedRef(true, null, pm.Groups["path"].Value,
                pm.Groups["fragment"].Success ? pm.Groups["fragment"].Value : null, true);
        }

        return new ParsedRef(false, null, null, null, false);
    }

    public static bool IsRegisteredScheme(string scheme, IReadOnlyList<string> registered)
        => registered.Contains(scheme, StringComparer.OrdinalIgnoreCase);
}

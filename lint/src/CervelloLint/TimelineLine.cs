using System.Text.RegularExpressions;

namespace CervelloLint;

/// <summary>
/// Detects timeline lines per SCHEMAS.md §4:
/// `- YYYY-MM-DD - &lt;fact&gt; - source: &lt;ref&gt;[ &lt;ref&gt;...]`
/// Timeline lines can appear in map/timeline.md, and inside a `## Timeline`
/// section of a person/thread dossier (SCHEMAS §2/§3).
/// </summary>
public static partial class TimelineLine
{
    [GeneratedRegex(@"^-\s+\d{4}-\d{2}-\d{2}\s+[\u2014-]\s+.+$")]
    private static partial Regex Pattern();

    public static bool IsTimelineLine(string line) => Pattern().IsMatch(line.TrimStart());

    /// <summary>[[wiki]] link targets referenced anywhere in a line.</summary>
    public static List<string> ExtractWikiLinks(string line)
    {
        var results = new List<string>();
        foreach (Match m in WikiLinkPattern().Matches(line))
        {
            results.Add(m.Groups["slug"].Value);
        }

        return results;
    }

    [GeneratedRegex(@"\[\[(?<slug>[^\]|#]+)(?:[|#][^\]]*)?\]\]")]
    private static partial Regex WikiLinkPattern();
}

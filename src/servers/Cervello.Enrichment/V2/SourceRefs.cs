using System.Globalization;
using System.Text.RegularExpressions;

namespace Cervello.Enrichment.V2;

/// <summary>Source reference validation (contract 2.7). Validates the grammar, never resolves a reference.</summary>
public static class SourceRefs
{
    private static readonly HashSet<string> Schemes = new(StringComparer.Ordinal)
    { "pin", "drive", "gmail", "rec", "bundle", "opencloud", "chat" };

    private static readonly Regex SchemeRx = new(@"^([a-z][a-z0-9+.-]*)://(.+)$", RegexOptions.CultureInvariant);
    private static readonly Regex RepoPathRx = new(@"^[A-Za-z0-9._][A-Za-z0-9._/@+=-]*$", RegexOptions.CultureInvariant);

    /// <summary>True when every space-separated ref of <paramref name="source"/> is valid (at least one).</summary>
    public static bool IsValid(string source)
    {
        if (source.Length == 0 || source != source.Trim() || source.Contains('\n', StringComparison.Ordinal)) return false;
        foreach (var r in source.Split(' '))
            if (!IsValidRef(r)) return false;
        return true;
    }

    public static bool IsValidRef(string r)
    {
        if (r.Length == 0) return false;
        var m = SchemeRx.Match(r);
        if (!m.Success)
            return !r.Contains("://", StringComparison.Ordinal) && RepoPathRx.IsMatch(r) && !r.Contains("..", StringComparison.Ordinal);
        var scheme = m.Groups[1].Value;
        if (!Schemes.Contains(scheme)) return false;
        var rest = m.Groups[2].Value;
        var hash = rest.IndexOf('#');
        var id = hash < 0 ? rest : rest[..hash];
        if (id.Length == 0 || (hash >= 0 && hash == rest.Length - 1)) return false;
        if (id.Any(char.IsWhiteSpace)) return false;
        switch (scheme)
        {
            case "opencloud":
                return !id.StartsWith('/') && !id.Split('/').Any(seg => seg == ".." || seg.Length == 0);
            case "chat":
                var parts = id.Split('/');
                return parts.Length == 2 && (parts[0] is "claude" or "chatgpt")
                       && DateTime.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
            default:
                return true;
        }
    }
}

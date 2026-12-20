using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cervello.Enrichment.MemoryRewire;

/// <summary>
/// <c>mem.norm/1</c> (schema.sql): unaccent, lower case, every run of non-alphanumerics becomes one space, trimmed; empty = null.
/// Used by the imports only to PROPOSE identity links and to group rows; names are stored as written.
/// </summary>
public static class MemNorm
{
    private static readonly Regex NonAlnum = new(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant);

    public static string? Norm(string? text)
    {
        if (text is null) return null;
        var d = text.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        var s = NonAlnum.Replace(sb.ToString().ToLowerInvariant(), " ").Trim();
        return s.Length == 0 ? null : s;
    }
}

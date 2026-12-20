namespace CervelloLint;

/// <summary>
/// Blanks out fenced code-block lines (```...```) so line-scanning rules (R1,
/// R2, R4, R11) don't mistake a documentation EXAMPLE of the line grammar
/// (e.g. LINT.md/SCHEMAS.md/timeline.md's own header prose, which shows the
/// format inside a fence) for real map content. Preserves line numbers/count
/// so Finding line numbers stay accurate.
/// </summary>
public static class MarkdownFences
{
    public static string[] SplitBlankingFences(string content)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var result = new string[lines.Length];
        var inFence = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            var isFenceMarker = trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal);

            if (isFenceMarker)
            {
                inFence = !inFence;
                result[i] = string.Empty; // the fence marker line itself is never content
                continue;
            }

            result[i] = inFence ? string.Empty : lines[i];
        }

        return result;
    }
}

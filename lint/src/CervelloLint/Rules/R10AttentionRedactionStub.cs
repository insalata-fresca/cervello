namespace CervelloLint.Rules;

/// <summary>
/// R10 (LINT.md): inbox/attention.md entries contain refs + one-line reasons
/// only - no subject lines, no bodies, no snippets. Phase-gated to **P7**
/// (attention engine). At P0b this is inert per the Card, but the mechanical
/// heuristic (an attention.md entry line that is suspiciously long, or that
/// contains an RFC-822-ish header token, i.e. looks like a leaked subject/body)
/// is surfaced as a warning per LINT.md's "still lint as warnings where
/// mechanically checkable" clause.
/// </summary>
public sealed class R10AttentionRedactionStub : IRule
{
    public string Id => "R10";

    private const int SuspiciouslyLongEntryChars = 300;

    public IEnumerable<Finding> Check(LintFile file, LintRunContext ctx)
    {
        if (!file.IsAttentionFile || file.TextContent is null)
        {
            yield break;
        }

        var lines = file.TextContent.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (!trimmed.StartsWith("- [ ]", StringComparison.Ordinal) && !trimmed.StartsWith("- [x]", StringComparison.Ordinal))
            {
                continue;
            }

            if (trimmed.Length > SuspiciouslyLongEntryChars)
            {
                yield return new Finding(Id, Severity.Warn, file.RepoRelativePath, i + 1,
                    $"attention entry is {trimmed.Length} chars \u2014 looks like more than a one-line reason (R10 not yet enforced until P7, but this is drift worth checking)");
            }

            if (trimmed.Contains("Subject:", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("Delivered-To:", StringComparison.Ordinal))
            {
                yield return new Finding(Id, Severity.Warn, file.RepoRelativePath, i + 1,
                    "attention entry looks like it embeds a mail subject/header \u2014 R10 forbids this from P7, flagging early");
            }
        }
    }
}

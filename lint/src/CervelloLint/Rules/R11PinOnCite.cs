namespace CervelloLint.Rules;

/// <summary>
/// R11 (LINT.md, Phase table): merged map/ lines citing external evidence
/// (drive://, gmail://) without an accompanying pin:// - external refs in
/// merged map are provenance-only (SCHEMAS §4). Phase-gated to **warn-only until
/// the first graph-add, then block** (P2). The Card explicitly instructs
/// implementing R11 as warn-only at P0b, so this rule never escalates past
/// warn regardless of config (enforced in LintConfig.NonBlockingRuleIds).
/// </summary>
public sealed class R11PinOnCite : IRule
{
    public string Id => "R11";

    public IEnumerable<Finding> Check(LintFile file, LintRunContext ctx)
    {
        if (!file.IsMarkdown || file.TextContent is null || !file.IsUnderMap)
        {
            yield break;
        }

        if (file.IsTimelineMonthFile)
        {
            yield break; // event blocks, not legacy timeline lines
        }

        var lines = MarkdownFences.SplitBlankingFences(file.TextContent);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!TimelineLine.IsTimelineLine(line))
            {
                continue;
            }

            var refs = RefGrammar.ExtractSourceRefs(line);
            var hasExternal = refs.Any(r => RefGrammar.Parse(r) is { Parses: true, Scheme: "drive" or "gmail" });
            var hasPin = refs.Any(r => RefGrammar.Parse(r) is { Parses: true, Scheme: "pin" });

            if (hasExternal && !hasPin)
            {
                yield return new Finding(Id, Severity.Warn, file.RepoRelativePath, i + 1,
                    "merged map line cites drive://|gmail:// without an accompanying pin:// (SCHEMAS §4 pin-on-cite; warn-only at P0b, blocks from P2)");
            }
        }
    }
}

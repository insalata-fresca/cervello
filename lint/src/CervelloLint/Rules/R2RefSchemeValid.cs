namespace CervelloLint.Rules;

/// <summary>
/// R2 (LINT.md): every ref uses a registered scheme (SCHEMAS §1) and parses.
/// Checks every `source:` ref on any timeline line, in any markdown file under
/// map/ (dossiers + timeline.md). Block.
/// </summary>
public sealed class R2RefSchemeValid : IRule
{
    public string Id => "R2";

    public IEnumerable<Finding> Check(LintFile file, LintRunContext ctx)
    {
        if (!file.IsMarkdown || file.TextContent is null || !file.IsUnderMap)
        {
            yield break;
        }

        if (file.IsTimelineMonthFile)
        {
            foreach (var ev in TimelineEvents.Parse(file.TextContent))
            {
                foreach (var f in CheckRefs(file, ctx, ev.SourceLine ?? ev.HeadingLine, ev.Refs))
                {
                    yield return f;
                }
            }

            yield break;
        }

        var lines = MarkdownFences.SplitBlankingFences(file.TextContent);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!TimelineLine.IsTimelineLine(line))
            {
                continue;
            }

            foreach (var f in CheckRefs(file, ctx, i + 1, RefGrammar.ExtractSourceRefs(line)))
            {
                yield return f;
            }
        }
    }

    private static IEnumerable<Finding> CheckRefs(LintFile file, LintRunContext ctx, int line, IEnumerable<string> refs)
    {
        foreach (var refText in refs)
        {
            var parsed = RefGrammar.Parse(refText);
            if (!parsed.Parses)
            {
                yield return new Finding("R2", Severity.Block, file.RepoRelativePath, line,
                    $"ref `{refText}` does not parse against the SCHEMAS §1 grammar");
                continue;
            }

            // Path-form refs (repo-relative, no scheme://) are always allowed
            // per SCHEMAS §1 last row ("(path) repo-relative path").
            if (parsed.IsPathForm)
            {
                continue;
            }

            if (parsed.Scheme is null || !RefGrammar.IsRegisteredScheme(parsed.Scheme, ctx.Config.RegisteredSchemes))
            {
                yield return new Finding("R2", Severity.Block, file.RepoRelativePath, line,
                    $"ref `{refText}` uses unregistered scheme `{parsed.Scheme}` (SCHEMAS §1: {string.Join(", ", ctx.Config.RegisteredSchemes)})");
            }
        }
    }
}

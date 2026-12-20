namespace CervelloLint.Rules;

/// <summary>
/// R1 (LINT.md): every added/modified timeline line carries ≥1 `source:` ref.
/// Applies to map/timeline.md and any `## Timeline` section in a dossier
/// (SCHEMAS §2/§3/§4). Block.
/// </summary>
public sealed class R1SourceRequired : IRule
{
    public string Id => "R1";

    public IEnumerable<Finding> Check(LintFile file, LintRunContext ctx)
    {
        if (!file.IsMarkdown || file.TextContent is null)
        {
            yield break;
        }

        if (!IsTimelineBearing(file))
        {
            yield break;
        }

        if (file.IsTimelineMonthFile)
        {
            var result = TimelineEvents.ParseStrict(file.TextContent);
            foreach (var v in result.Violations)
            {
                yield return new Finding(Id, Severity.Block, file.RepoRelativePath, v.Line, v.Message);
            }

            var fileMonth = file.TimelineFileMonth;
            foreach (var ev in result.Blocks)
            {
                if (fileMonth is not null && !ev.Date.StartsWith(fileMonth + "-", StringComparison.Ordinal))
                {
                    yield return new Finding(Id, Severity.Block, file.RepoRelativePath, ev.HeadingLine,
                        $"event date {ev.Date} is not in the file's month {fileMonth}");
                }

                if (ev.SourceLine is null)
                {
                    yield return new Finding(Id, Severity.Block, file.RepoRelativePath, ev.HeadingLine,
                        "timeline event has no `- source:` line");
                }
                else if (ev.Refs.Count == 0)
                {
                    yield return new Finding(Id, Severity.Block, file.RepoRelativePath, ev.SourceLine,
                        "timeline event `- source:` line has no ref");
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

            var refs = RefGrammar.ExtractSourceRefs(line);
            if (refs.Count == 0)
            {
                yield return new Finding(Id, Severity.Block, file.RepoRelativePath, i + 1,
                    "timeline line has no `source:` ref");
            }
        }
    }

    private static bool IsTimelineBearing(LintFile file)
        => file.IsTimelineFile || file.IsTimelineMonthFile || file.IsPersonDossier || file.IsThreadDossier;
}

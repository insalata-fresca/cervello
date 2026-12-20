namespace CervelloLint.Rules;

/// <summary>
/// R8 (LINT.md): frontmatter valid per SCHEMAS §2/§3 (required fields, `updated`
/// fresh in the same PR); `voice: deleted` persons have no attribution entries
/// added afterwards. Block.
///
/// Only person/thread dossiers are checked here - index/timeline/attention
/// carry their own fixed frontmatter shape and are not the P0b concern (LINT.md:
/// "Prose sections of dossiers are deliberately NOT linted - enforce
/// frontmatter and source lines").
/// </summary>
public sealed class R8FrontmatterValid : IRule
{
    public string Id => "R8";

    public IEnumerable<Finding> Check(LintFile file, LintRunContext ctx)
    {
        if (!file.IsMarkdown && file.RepoRelativePath.StartsWith("map/timeline/", StringComparison.Ordinal))
        {
            yield return new Finding(Id, Severity.Block, file.RepoRelativePath, null,
                "only month files (`<YYYY-MM>.md`) live under map/timeline/; this file is not markdown");
            yield break;
        }

        if (!file.IsMarkdown || file.TextContent is null)
        {
            yield break;
        }

        if (!file.IsPersonDossier && !file.IsThreadDossier && !file.IsTimelineMonthFile)
        {
            yield break;
        }

        var parsed = file.Markdown ?? ParsedMarkdown.Parse(file.TextContent);
        if (!parsed.HasFrontmatter || parsed.RawFrontmatter is null)
        {
            yield return new Finding(Id, Severity.Block, file.RepoRelativePath, 1,
                "no YAML frontmatter block found (SCHEMAS §2/§3 require one)");
            yield break;
        }

        var fm = file.Frontmatter ?? FrontmatterFields.TryParse(parsed.RawFrontmatter);
        if (fm is null)
        {
            yield return new Finding(Id, Severity.Block, file.RepoRelativePath, 1,
                "frontmatter YAML failed to parse");
            yield break;
        }

        if (file.IsTimelineMonthFile)
        {
            foreach (var f in CheckTimelineMonth(file, fm))
            {
                yield return f;
            }

            yield break;
        }

        if (file.IsPersonDossier)
        {
            foreach (var f in CheckPerson(file, fm))
            {
                yield return f;
            }
        }
        else
        {
            foreach (var f in CheckThread(file, fm))
            {
                yield return f;
            }
        }

        // voice: deleted persons must have no NEW attribution entries added
        // afterwards. Attribution entries in a dossier body show up as
        // "candidate speaker" / attribution lines per DESIGN §10; heuristically
        // we look for the literal marker used by the pipeline (DESIGN §10.2 /
        // SCHEMAS §6 `attribution`) inside the body.
        if (file.IsPersonDossier && fm.Voice is not null && fm.Voice.StartsWith("deleted", StringComparison.OrdinalIgnoreCase))
        {
            if (parsed.Body.Contains("needs_confirmation", StringComparison.OrdinalIgnoreCase)
                || parsed.Body.Contains("candidate speaker", StringComparison.OrdinalIgnoreCase))
            {
                yield return new Finding(Id, Severity.Block, file.RepoRelativePath, null,
                    "voice: deleted person has an attribution entry in the body (DESIGN §10.3 forbids new biometric attributions post-deletion)");
            }
        }
    }

    private static IEnumerable<Finding> CheckPerson(LintFile file, FrontmatterFields fm)
    {
        if (string.IsNullOrWhiteSpace(fm.Type) || fm.Type != "person")
        {
            yield return new Finding("R8", Severity.Block, file.RepoRelativePath, 1,
                "`type: person` is required (SCHEMAS §2)");
        }

        if (string.IsNullOrWhiteSpace(fm.Name))
        {
            yield return new Finding("R8", Severity.Block, file.RepoRelativePath, 1,
                "`name:` is required (SCHEMAS §2)");
        }

        foreach (var f in CheckUpdated(file, fm))
        {
            yield return f;
        }
    }

    private static IEnumerable<Finding> CheckTimelineMonth(LintFile file, FrontmatterFields fm)
    {
        if (fm.Type != "timeline")
        {
            yield return new Finding("R8", Severity.Block, file.RepoRelativePath, 1,
                "`type: timeline` is required (contracts §2.2)");
        }

        if (string.IsNullOrWhiteSpace(fm.Month)
            || !System.Text.RegularExpressions.Regex.IsMatch(fm.Month, @"^\d{4}-(0[1-9]|1[0-2])$"))
        {
            yield return new Finding("R8", Severity.Block, file.RepoRelativePath, 1,
                "`month: YYYY-MM` is required (contracts §2.2)");
        }

        var fileMonth = file.TimelineFileMonth;
        if (fileMonth is null)
        {
            yield return new Finding("R8", Severity.Block, file.RepoRelativePath, 1,
                "month file name must be `<YYYY-MM>.md` (contracts §2.2)");
        }
        else if (!string.IsNullOrWhiteSpace(fm.Month) && fm.Month != fileMonth)
        {
            yield return new Finding("R8", Severity.Block, file.RepoRelativePath, 1,
                $"`month: {fm.Month}` does not equal the month of the file name ({fileMonth})");
        }

        var h1Month = file.TextContent is null ? null : TimelineEvents.ParseStrict(file.TextContent).H1Month;
        if (h1Month is null)
        {
            yield return new Finding("R8", Severity.Block, file.RepoRelativePath, 1,
                $"H1 `# Timeline {fileMonth ?? "<YYYY-MM>"}` is required before the first event");
        }
        else if (fileMonth is not null && h1Month != fileMonth)
        {
            yield return new Finding("R8", Severity.Block, file.RepoRelativePath, 1,
                $"H1 `# Timeline {h1Month}` does not match the file name month {fileMonth}");
        }

        foreach (var f in CheckUpdated(file, fm))
        {
            yield return f;
        }
    }

    private static IEnumerable<Finding> CheckThread(LintFile file, FrontmatterFields fm)
    {
        if (string.IsNullOrWhiteSpace(fm.Type) || fm.Type != "thread")
        {
            yield return new Finding("R8", Severity.Block, file.RepoRelativePath, 1,
                "`type: thread` is required (SCHEMAS §3)");
        }

        if (string.IsNullOrWhiteSpace(fm.Name))
        {
            yield return new Finding("R8", Severity.Block, file.RepoRelativePath, 1,
                "`name:` is required (SCHEMAS §3)");
        }

        foreach (var f in CheckUpdated(file, fm))
        {
            yield return f;
        }
    }

    private static IEnumerable<Finding> CheckUpdated(LintFile file, FrontmatterFields fm)
    {
        if (string.IsNullOrWhiteSpace(fm.Updated))
        {
            yield return new Finding("R8", Severity.Block, file.RepoRelativePath, 1,
                "`updated:` is required (SCHEMAS §2/§3)");
            yield break;
        }

        if (!DateOnly.TryParse(fm.Updated, out _))
        {
            yield return new Finding("R8", Severity.Block, file.RepoRelativePath, 1,
                $"`updated: {fm.Updated}` is not a valid YYYY-MM-DD date");
        }
    }
}

namespace CervelloLint.Rules;

/// <summary>
/// R4 (LINT.md): every `[[link]]` resolves to an existing dossier OR the target
/// is declared as a stub in the same PR (`type: person|thread` file with
/// `stub: true`). Block.
///
/// Resolution: a `[[slug]]` must match either `map/people/&lt;slug&gt;.md` or
/// `map/threads/&lt;slug&gt;.md` existing on disk (repo HEAD, including files added
/// in this change), and if that file is new/changed in this run it must carry
/// `stub: true` in frontmatter OR be a valid full dossier (passes R8 for its type);
/// it blocks only when it is neither. Existing dossiers are always fine.
/// </summary>
public sealed class R4WikiLinkResolves : IRule
{
    public string Id => "R4";

    public IEnumerable<Finding> Check(LintFile file, LintRunContext ctx)
    {
        if (!file.IsMarkdown || file.TextContent is null)
        {
            yield break;
        }

        // [[links]] are only meaningful inside map/ content (timeline + dossiers).
        if (!file.IsUnderMap)
        {
            yield break;
        }

        // Month files: every line inside an event block (heading, `- people:` bullet,
        // body) is checked like any dossier line; nothing outside event blocks is
        // allowed at all (R1).
        if (file.IsTimelineMonthFile)
        {
            foreach (var (lineNo, text) in TimelineEvents.ParseStrict(file.TextContent).EventLines)
            {
                foreach (var f in CheckLine(file, ctx, lineNo, text))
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

            // Only lint [[links]] on genuine content-bearing lines: real
            // timeline lines (SCHEMAS §4) or a `- ` bullet inside one of the
            // dossier's fixed link/edge sections (SCHEMAS §2/§3:
            // `## Collegamenti`, `## Persone`). Prose elsewhere in the file
            // (design notes, doc headers explaining the [[link]] syntax
            // itself, e.g. "Global map/timeline.md lines ... carry ≥1
            // [[link]]") is documentation, not a map fact, and must not be
            // linted as a dangling reference.
            var isContentBearing = TimelineLine.IsTimelineLine(line)
                || (line.TrimStart().StartsWith("-", StringComparison.Ordinal) && IsInsideLinkSection(lines, i));
            if (!isContentBearing)
            {
                continue;
            }

            foreach (var f in CheckLine(file, ctx, i + 1, line))
            {
                yield return f;
            }
        }
    }

    private static IEnumerable<Finding> CheckLine(LintFile file, LintRunContext ctx, int lineNo, string line)
    {
        foreach (var slug in TimelineLine.ExtractWikiLinks(line))
        {
            var resolution = Resolve(slug, ctx);
            if (resolution == LinkResolution.Missing)
            {
                yield return new Finding("R4", Severity.Block, file.RepoRelativePath, lineNo,
                    $"[[{slug}]] does not resolve to an existing dossier and is not declared as a stub in this change");
            }
            else if (resolution == LinkResolution.NewWithoutStub)
            {
                yield return new Finding("R4", Severity.Block, file.RepoRelativePath, lineNo,
                    $"[[{slug}]] targets a file added in this change that is neither a valid dossier (R8) nor a declared stub (`stub: true`)");
            }
        }
    }

    private static readonly string[] LinkSectionHeadings = { "## Collegamenti", "## Persone" };

    /// <summary>True if line index `i` falls under the nearest preceding `##`
    /// heading that is one of SCHEMAS §2/§3's fixed link/edge sections.</summary>
    private static bool IsInsideLinkSection(string[] lines, int i)
    {
        for (var j = i; j >= 0; j--)
        {
            var trimmed = lines[j].TrimEnd();
            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                return LinkSectionHeadings.Any(h => trimmed.StartsWith(h, StringComparison.Ordinal));
            }
        }

        return false;
    }

    private enum LinkResolution
    {
        ResolvesToExisting,
        ResolvesToDeclaredStub,
        NewWithoutStub,
        Missing,
    }

    private static LinkResolution Resolve(string slug, LintRunContext ctx)
    {
        var personPath = $"map/people/{slug}.md";
        var threadPath = $"map/threads/{slug}.md";

        var personAbs = Path.Combine(ctx.RepoRoot, personPath);
        var threadAbs = Path.Combine(ctx.RepoRoot, threadPath);

        string? matchedRelPath = null;
        string? matchedAbsPath = null;
        if (File.Exists(personAbs))
        {
            matchedRelPath = personPath;
            matchedAbsPath = personAbs;
        }
        else if (File.Exists(threadAbs))
        {
            matchedRelPath = threadPath;
            matchedAbsPath = threadAbs;
        }

        if (matchedRelPath is null || matchedAbsPath is null)
        {
            return LinkResolution.Missing;
        }

        // The stub requirement only applies to a dossier NEWLY ADDED alongside
        // this link (Card: "declared as a stub in the same PR"). In diff-range
        // mode we know exactly which files are additions (AddedFiles). In
        // glob/default-roots mode there is no add-vs-modify distinction (every
        // file in scope "looks changed"), so we can't safely demand `stub:
        // true` on every existing dossier without false-positiving on the
        // entire pre-existing map - existence on disk is the correct signal
        // there, and the stub check is skipped.
        if (ctx.AddedFiles is null || !ctx.AddedFiles.Contains(matchedRelPath))
        {
            return LinkResolution.ResolvesToExisting;
        }

        var content = File.ReadAllText(matchedAbsPath);
        var parsed = ParsedMarkdown.Parse(content);
        if (!parsed.HasFrontmatter || parsed.RawFrontmatter is null)
        {
            return LinkResolution.NewWithoutStub;
        }

        var fm = FrontmatterFields.TryParse(parsed.RawFrontmatter);
        if (fm is { Stub: true } && (fm.Type == "person" || fm.Type == "thread"))
        {
            return LinkResolution.ResolvesToDeclaredStub;
        }

        // LINT.md R4: "an existing dossier OR a stub declared in the same PR". A complete,
        // schema-valid dossier added in this change IS an existing dossier at the head,
        // so it resolves when it passes R8 for its type.
        var target = LintFileLoader.Load(ctx.RepoRoot, matchedRelPath);
        if (!new R8FrontmatterValid().Check(target, ctx).Any(f => f.Severity == Severity.Block))
        {
            return LinkResolution.ResolvesToExisting;
        }

        return LinkResolution.NewWithoutStub;
    }
}

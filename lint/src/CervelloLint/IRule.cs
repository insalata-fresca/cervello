namespace CervelloLint;

/// <summary>One file under lint, pre-loaded so rules don't each re-read/re-parse it.</summary>
public sealed class LintFile
{
    public required string RepoRelativePath { get; init; }
    public required string AbsolutePath { get; init; }
    public required byte[] RawBytes { get; init; }
    public bool IsBinaryOrUnreadableAsText { get; init; }
    public string? TextContent { get; init; }
    public ParsedMarkdown? Markdown { get; init; }
    public FrontmatterFields? Frontmatter { get; init; }

    public bool IsMarkdown => RepoRelativePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase);

    /// <summary>`_TEMPLATE.md` files (map/people/_TEMPLATE.md, map/threads/_TEMPLATE.md)
    /// are documentation scaffolding, not map content - every rule skips them
    /// (LINT.md: "Prose sections of dossiers are deliberately NOT linted";
    /// templates are the extreme case of "not yet real content").</summary>
    public bool IsTemplateFile => Path.GetFileName(RepoRelativePath) == "_TEMPLATE.md";

    public bool IsUnderMap => RepoRelativePath.StartsWith("map/", StringComparison.Ordinal);
    public bool IsUnderInbox => RepoRelativePath.StartsWith("inbox/", StringComparison.Ordinal);
    public bool IsUnderCatalog => RepoRelativePath.StartsWith("catalog/", StringComparison.Ordinal);
    public bool IsTimelineFile => RepoRelativePath == "map/timeline.md";
    /// <summary>Timeline month file: `map/timeline/&lt;name&gt;.md` (contracts §2.2), one
    /// file per month of event blocks. Line-level `- YYYY-MM-DD - ...` heuristics do
    /// not apply to it; event-block checks do.</summary>
    public bool IsTimelineMonthFile => IsMarkdown
        && RepoRelativePath.StartsWith("map/timeline/", StringComparison.Ordinal)
        && !IsTemplateFile;
    /// <summary>The `YYYY-MM` of a month file's name (`map/timeline/2026-12.md`), or null
    /// when the file name is not of that form.</summary>
    public string? TimelineFileMonth
    {
        get
        {
            var name = Path.GetFileNameWithoutExtension(RepoRelativePath);
            return System.Text.RegularExpressions.Regex.IsMatch(name, @"^\d{4}-(0[1-9]|1[0-2])$") ? name : null;
        }
    }

    public bool IsAttentionFile => RepoRelativePath == "inbox/attention.md";
    public bool IsPersonDossier => RepoRelativePath.StartsWith("map/people/", StringComparison.Ordinal) && !IsTemplateFile;
    public bool IsThreadDossier => RepoRelativePath.StartsWith("map/threads/", StringComparison.Ordinal) && !IsTemplateFile;
}

/// <summary>
/// A single lint rule (LINT.md). Implementations are pure functions over a
/// resolved file set + config - no I/O beyond what's already loaded in LintFile,
/// so rules are independently unit-testable.
/// </summary>
public interface IRule
{
    /// <summary>Rule id as in LINT.md, e.g. "R1".</summary>
    string Id { get; }

    IEnumerable<Finding> Check(LintFile file, LintRunContext ctx);
}

/// <summary>Cross-file context a rule may need (e.g. R4's dossier-existence check,
/// R8's cross-referencing of stubs declared in the same change).</summary>
public sealed class LintRunContext
{
    public required string RepoRoot { get; init; }
    public required LintConfig Config { get; init; }

    /// <summary>Repo-relative paths of every file in THIS lint run (the changed
    /// set).</summary>
    public required IReadOnlySet<string> ChangedFiles { get; init; }

    /// <summary>
    /// Repo-relative paths of files newly ADDED (not modified) in this run, when
    /// known (diff-range mode). Null when running in glob/default-roots mode,
    /// where "added vs modified" can't be distinguished from a git diff - R4
    /// then falls back to disk-existence only for its stub check (see
    /// R4WikiLinkResolves), since every file "looks changed" in a full scan.
    /// </summary>
    public IReadOnlySet<string>? AddedFiles { get; init; }
}

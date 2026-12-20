using CervelloLint.Rules;

namespace CervelloLint;

public sealed class LintRunner
{
    private readonly IReadOnlyList<IRule> _rules;

    public LintRunner(IEnumerable<IRule>? rules = null)
    {
        _rules = (rules ?? DefaultRules()).ToList();
    }

    public static IEnumerable<IRule> DefaultRules() => new IRule[]
    {
        new R1SourceRequired(),
        new R2RefSchemeValid(),
        new R3ResolverExistenceStub(),
        new R4WikiLinkResolves(),
        new R6NoRawMailBodies(),
        new R7NoBinaries(),
        new R8FrontmatterValid(),
        new R9AttributionProvenanceStub(),
        new R10AttentionRedactionStub(),
        new R11PinOnCite(),
    };

    public List<Finding> Run(string repoRoot, IReadOnlyList<string> files, LintConfig config, IReadOnlySet<string>? addedFiles = null)
    {
        var changedSet = files.ToHashSet(StringComparer.Ordinal);
        var ctx = new LintRunContext { RepoRoot = repoRoot, Config = config, ChangedFiles = changedSet, AddedFiles = addedFiles };

        var findings = new List<Finding>();
        foreach (var relPath in files)
        {
            var abs = Path.Combine(repoRoot, relPath);
            if (!File.Exists(abs))
            {
                // Deleted files show up in some diff filters; nothing to lint.
                continue;
            }

            var lintFile = LintFileLoader.Load(repoRoot, relPath);
            if (lintFile.IsTemplateFile)
            {
                // _TEMPLATE.md is documentation scaffolding, not map content -
                // no rule scans it (see LintFile.IsTemplateFile).
                continue;
            }

            foreach (var rule in _rules)
            {
                if (!config.IsEnabled(rule.Id))
                {
                    continue;
                }

                var isBlocking = config.IsBlocking(rule.Id);
                foreach (var finding in rule.Check(lintFile, ctx))
                {
                    // A rule's own Check() may already downgrade an individual
                    // finding to Warn (e.g. R11, R9/R10 stubs); only escalate
                    // Block findings, never invent Warn->Block.
                    var effective = finding.Severity == Severity.Block && !isBlocking
                        ? finding with { Severity = Severity.Warn }
                        : finding;
                    if (effective.Severity == Severity.Block
                        && (effective.RuleId is "R1" or "R2")
                        && config.IsLegacyPath(relPath))
                    {
                        effective = effective with
                        {
                            Severity = Severity.Warn,
                            Message = effective.Message + " (legacy provenance, grandfathered)",
                        };
                    }

                    findings.Add(effective);
                }
            }
        }

        // A grandfathered path that no longer exists is a stale entry: warn so the
        // list cannot rot silently.
        foreach (var legacy in config.LegacyPaths)
        {
            if (!LintConfig.IsValidLegacyEntry(legacy))
            {
                findings.Add(new Finding("legacy_paths", Severity.Warn, ".cervello-lint.yaml", null,
                    $"legacy_paths entry `{legacy}` is invalid (absolute path or `..` segment; ignored, grants nothing)"));
                continue;
            }

            if (!File.Exists(Path.Combine(repoRoot, LintConfig.NormalizePath(legacy))))
            {
                findings.Add(new Finding("legacy_paths", Severity.Warn, ".cervello-lint.yaml", null,
                    $"legacy_paths entry `{legacy}` does not exist in the repo (stale entry; remove it)"));
            }
        }

        return findings;
    }

    public static int ExitCode(IReadOnlyList<Finding> findings)
    {
        if (findings.Any(f => f.Severity == Severity.Block))
        {
            return 2;
        }

        if (findings.Any(f => f.Severity == Severity.Warn))
        {
            return 1;
        }

        return 0;
    }
}

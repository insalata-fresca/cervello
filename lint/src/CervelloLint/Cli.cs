using CervelloLint;

namespace CervelloLint;

/// <summary>Command-line entry point, kept out of Program.cs so exit codes are testable.
/// Exit codes: 0 clean, 1 warnings only, 2 blocking or unusable config (LINT.md).</summary>
public static class Cli
{
    public static int Run(string[] args, TextWriter stdout, TextWriter err)
    {
        string repoRoot = Directory.GetCurrentDirectory();
        string? configPath = null;
        string? pathGlob = null;
        string? diffRange = null;
        var explicitConfig = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--repo":
                    if (!TryValue(args, ref i, err, out var repoArg)) { return 2; }
                    repoRoot = Path.GetFullPath(repoArg!);
                    break;
                case "--config":
                    if (!TryValue(args, ref i, err, out configPath)) { return 2; }
                    explicitConfig = true;
                    break;
                case "--path":
                    if (!TryValue(args, ref i, err, out pathGlob)) { return 2; }
                    break;
                case "--diff":
                    if (!TryValue(args, ref i, err, out diffRange)) { return 2; }
                    break;
                case "--help":
                case "-h":
                    PrintUsage(err);
                    return 0;
                default:
                    err.WriteLine($"cervello-lint: unknown argument '{args[i]}'");
                    PrintUsage(err);
                    return 2;
            }
        }

        if (explicitConfig && !File.Exists(configPath))
        {
            // An explicitly named config that is missing must fail closed; only the
            // implicit default path being absent means "defaults".
            err.WriteLine($"cervello-lint: unusable config {configPath}: file does not exist");
            return 2;
        }

        configPath ??= Path.Combine(repoRoot, ".cervello-lint.yaml");
        LintConfig config;
        try
        {
            config = LintConfig.Load(configPath);
        }
        catch (LintConfigException ex)
        {
            err.WriteLine($"cervello-lint: unusable config {ex.Message}");
            return 2;
        }

        List<string> files;
        HashSet<string>? addedFiles;
        try
        {
            files = FileSet.Resolve(repoRoot, pathGlob, diffRange, config);
            addedFiles = FileSet.ResolveAddedOnly(repoRoot, diffRange);
        }
        catch (Exception ex)
        {
            err.WriteLine($"cervello-lint: failed to resolve file set: {ex.Message}");
            return 2;
        }

        // Only lint files under the domains LINT.md governs, even when an explicit
        // glob/diff-range widens the raw candidate set.
        files = files
            .Where(f => f.StartsWith("map/", StringComparison.Ordinal)
                || f.StartsWith("inbox/", StringComparison.Ordinal)
                || f.StartsWith("catalog/", StringComparison.Ordinal))
            .ToList();

        var runner = new LintRunner();
        var findings = runner.Run(repoRoot, files, config, addedFiles);

        foreach (var finding in findings.OrderBy(f => f.FilePath, StringComparer.Ordinal).ThenBy(f => f.Line ?? 0))
        {
            stdout.WriteLine(finding.ToString());
        }

        var exitCode = LintRunner.ExitCode(findings);
        stdout.WriteLine();
        stdout.WriteLine($"cervello-lint: {files.Count} file(s) checked, {findings.Count(f => f.Severity == Severity.Block)} blocking, {findings.Count(f => f.Severity == Severity.Warn)} warning(s). exit={exitCode}");

        return exitCode;
    }

    private static bool TryValue(string[] args, ref int i, TextWriter err, out string? value)
    {
        var opt = args[i];
        if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
        {
            err.WriteLine($"cervello-lint: option '{opt}' requires a value");
            PrintUsage(err);
            value = null;
            return false;
        }

        value = args[++i];
        return true;
    }

    private static void PrintUsage(TextWriter err)
    {
        err.WriteLine($$"""
            cervello-lint {{"\u2014"}} LINT.md rule engine

            Usage:
              cervello-lint [--repo <path>] [--config <path>] [--path <glob>] [--diff <range>]

            --repo    repo root (default: cwd)
            --config  path to .cervello-lint.yaml (default: <repo>/.cervello-lint.yaml)
            --path    glob to lint (default: config default_scan_roots: map/, inbox/, catalog/)
            --diff    git diff range, e.g. "origin/main...HEAD" {{"\u2014"}} lints only added/modified files

            Exit codes: 0 clean, 1 warnings only, 2 blocking or unusable config.
            """);
    }
}

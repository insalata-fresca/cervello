using System.Diagnostics;

namespace CervelloLint;

/// <summary>
/// Resolves the set of files the linter operates on: an explicit path glob, a git
/// diff range (added/modified files only), or the default roots from config
/// (Card §2: "default = scan map/, inbox/, catalog/").
/// </summary>
public static class FileSet
{
    public static List<string> Resolve(string repoRoot, string? pathGlob, string? diffRange, LintConfig config)
    {
        if (!string.IsNullOrWhiteSpace(diffRange))
        {
            return ResolveFromDiff(repoRoot, diffRange, addedOnly: false);
        }

        if (!string.IsNullOrWhiteSpace(pathGlob))
        {
            return ResolveFromGlob(repoRoot, pathGlob);
        }

        return ResolveFromRoots(repoRoot, config.DefaultScanRoots);
    }

    /// <summary>
    /// Files that are newly ADDED (not modified) in the given diff range - used
    /// by R4 to tell "a brand-new dossier introduced alongside this link" apart
    /// from "an existing dossier that happens to also be touched in this PR".
    /// Returns null when there is no diff range (glob/default-roots modes have
    /// no "added vs modified" concept - R4 falls back to disk-existence only,
    /// see R4WikiLinkResolves).
    /// </summary>
    public static HashSet<string>? ResolveAddedOnly(string repoRoot, string? diffRange)
    {
        if (string.IsNullOrWhiteSpace(diffRange))
        {
            return null;
        }

        return ResolveFromDiff(repoRoot, diffRange, addedOnly: true).ToHashSet(StringComparer.Ordinal);
    }

    private static List<string> ResolveFromRoots(string repoRoot, IReadOnlyList<string> roots)
    {
        var results = new List<string>();
        foreach (var root in roots)
        {
            var full = Path.Combine(repoRoot, root);
            if (!Directory.Exists(full))
            {
                continue;
            }

            results.AddRange(Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(repoRoot, f).Replace('\\', '/'))
                .Where(f => !f.Contains("/.git/")));
        }

        return results.Distinct().OrderBy(f => f, StringComparer.Ordinal).ToList();
    }

    private static List<string> ResolveFromGlob(string repoRoot, string pathGlob)
    {
        // Simple glob support: a directory prefix, or an exact file, or a "*"
        // wildcard segment. Kept deliberately simple - the primary entry points
        // are default-roots and diff-range; the glob is an escape hatch.
        var matcher = new Microsoft.Extensions.FileSystemGlobbing.Matcher();
        matcher.AddInclude(pathGlob);
        var result = matcher.Execute(
            new Microsoft.Extensions.FileSystemGlobbing.Abstractions.DirectoryInfoWrapper(new DirectoryInfo(repoRoot)));

        return result.Files
            .Select(f => f.Path.Replace('\\', '/'))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
    }

    private static List<string> ResolveFromDiff(string repoRoot, string diffRange, bool addedOnly)
    {
        var filter = addedOnly ? "A" : "ACMR";
        // -c safe.directory=* - the tool's primary deployment shape (Containerfile)
        // runs as a non-root container user against a bind-mounted repo owned by
        // a different (host) uid; git refuses to operate on such a directory by
        // default ("detected dubious ownership") unless told otherwise. This is
        // scoped to this one invocation (a -c flag, not global config mutation),
        // and is safe here: the tool only ever reads (git diff --name-only), never
        // writes to the mounted repo.
        var psi = new ProcessStartInfo("git",
            $"-c safe.directory=* diff --name-only --diff-filter={filter} {diffRange}")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("failed to start git");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git diff failed ({proc.ExitCode}): {stderr}");
        }

        return stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
    }
}

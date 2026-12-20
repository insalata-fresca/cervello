using System.Diagnostics;
using Xunit;

namespace CervelloLint.Tests;

/// <summary>
/// End-to-end proof that --diff mode (how the Forgejo Actions workflow invokes
/// the tool on a real PR) resolves the changed-file set from git correctly,
/// including the added-vs-modified distinction R4 depends on.
/// </summary>
public class DiffRangeIntegrationTests
{
    [Fact]
    public void DiffRange_NewStubDossier_Passes_ModifiedDossier_DoesNotNeedStub()
    {
        var root = InitGitRepo();
        try
        {
            // Base commit: existing, non-stub dossier + timeline (no link to it yet).
            WriteFile(root, "map/people/marco-rossi.md", """
                ---
                type: person
                name: Marco Rossi
                updated: 2026-06-01
                ---
                # Marco Rossi
                """);
            WriteFile(root, "map/timeline.md", """
                ---
                type: timeline
                title: "t"
                updated: 2026-06-01
                ---
                *(empty)*
                """);
            Commit(root, "base");

            // Change: new timeline line linking to (a) the pre-existing dossier
            // and (b) a brand-new stub dossier - neither should fire R4.
            WriteFile(root, "map/timeline.md", $$"""
                ---
                type: timeline
                title: "t"
                updated: 2026-07-04
                ---
                - 2026-07-04 {{"\u2014"}} Talked to Marco, met Nuova {{"\u2014"}} [[marco-rossi]] [[nuova-persona]] {{"\u2014"}} source: pin://abc123
                """);
            WriteFile(root, "map/people/nuova-persona.md", """
                ---
                type: person
                name: Nuova Persona
                stub: true
                updated: 2026-07-04
                ---
                # Nuova Persona
                """);
            Commit(root, "add nuova-persona + link");

            var config = LintConfig.Load(null);
            var files = FileSet.Resolve(root, null, "HEAD~1...HEAD", config)
                .Where(f => f.StartsWith("map/", StringComparison.Ordinal)).ToList();
            var added = FileSet.ResolveAddedOnly(root, "HEAD~1...HEAD");

            Assert.Contains("map/people/nuova-persona.md", added!);
            Assert.DoesNotContain("map/people/marco-rossi.md", added!);

            var runner = new LintRunner();
            var findings = runner.Run(root, files, config, added);

            Assert.DoesNotContain(findings, f => f.RuleId == "R4");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DiffRange_NewDossierWithoutStub_FailsR4()
    {
        var root = InitGitRepo();
        try
        {
            WriteFile(root, "map/timeline.md", """
                ---
                type: timeline
                title: "t"
                updated: 2026-06-01
                ---
                *(empty)*
                """);
            Commit(root, "base");

            WriteFile(root, "map/timeline.md", $$"""
                ---
                type: timeline
                title: "t"
                updated: 2026-07-04
                ---
                - 2026-07-04 {{"\u2014"}} Met Nuova {{"\u2014"}} [[nuova-persona]] {{"\u2014"}} source: pin://abc123
                """);
            WriteFile(root, "map/people/nuova-persona.md", """
                ---
                type: person
                updated: 2026-07-04
                ---
                # Nuova Persona
                """);
            Commit(root, "add nuova-persona without stub");

            var config = LintConfig.Load(null);
            var files = FileSet.Resolve(root, null, "HEAD~1...HEAD", config)
                .Where(f => f.StartsWith("map/", StringComparison.Ordinal)).ToList();
            var added = FileSet.ResolveAddedOnly(root, "HEAD~1...HEAD");

            var runner = new LintRunner();
            var findings = runner.Run(root, files, config, added);

            Assert.Contains(findings, f => f.RuleId == "R4" && f.Severity == Severity.Block);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string InitGitRepo()
    {
        var root = Path.Combine(Path.GetTempPath(), "cervello-lint-diff-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        RunGit(root, "init -q -b main");
        RunGit(root, "config user.email test@example.com");
        RunGit(root, "config user.name test");
        return root;
    }

    private static void Commit(string root, string message)
    {
        RunGit(root, "add -A");
        RunGit(root, $"commit -q -m \"{message}\"");
    }

    private static void RunGit(string root, string args)
    {
        var psi = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)!;
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {args} failed: {stderr}");
        }
    }

    private static void WriteFile(string root, string relPath, string content)
    {
        var full = Path.Combine(root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, string.Join('\n',
            content.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimStart())));
    }
}

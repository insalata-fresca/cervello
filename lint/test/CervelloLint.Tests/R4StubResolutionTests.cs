using CervelloLint.Rules;
using Xunit;

namespace CervelloLint.Tests;

public class R4StubResolutionTests
{
    [Fact]
    public void LinkToNewStubDossier_DeclaredInSameChange_Passes()
    {
        var root = MakeTempRepo();
        try
        {
            WriteFile(root, "map/timeline.md", $$"""
                ---
                type: timeline
                title: "t"
                updated: 2026-07-04
                ---
                - 2026-07-04 {{"\u2014"}} Met a new contact {{"\u2014"}} [[nuova-persona]] {{"\u2014"}} source: pin://abc123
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

            var config = LintConfig.Load(null);
            var files = new List<string> { "map/timeline.md", "map/people/nuova-persona.md" };
            var addedFiles = new HashSet<string> { "map/timeline.md", "map/people/nuova-persona.md" };
            var runner = new LintRunner();
            var findings = runner.Run(root, files, config, addedFiles);

            Assert.DoesNotContain(findings, f => f.RuleId == "R4");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LinkToNewDossier_MissingStubFlag_FailsR4()
    {
        var root = MakeTempRepo();
        try
        {
            WriteFile(root, "map/timeline.md", $$"""
                ---
                type: timeline
                title: "t"
                updated: 2026-07-04
                ---
                - 2026-07-04 {{"\u2014"}} Met a new contact {{"\u2014"}} [[nuova-persona]] {{"\u2014"}} source: pin://abc123
                """);
            // Same-change target that is neither a stub nor a valid dossier (no name).
            WriteFile(root, "map/people/nuova-persona.md", """
                ---
                type: person
                updated: 2026-07-04
                ---
                # Nuova Persona
                """);

            var config = LintConfig.Load(null);
            var files = new List<string> { "map/timeline.md", "map/people/nuova-persona.md" };
            var addedFiles = new HashSet<string> { "map/timeline.md", "map/people/nuova-persona.md" };
            var runner = new LintRunner();
            var findings = runner.Run(root, files, config, addedFiles);

            Assert.Contains(findings, f => f.RuleId == "R4" && f.Severity == Severity.Block);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LinkToPreExistingUnchangedDossier_Passes()
    {
        var root = MakeTempRepo();
        try
        {
            // The target dossier already exists on disk but is NOT part of this
            // lint run's changed-file set - only the timeline line is new/changed.
            WriteFile(root, "map/people/marco-rossi.md", """
                ---
                type: person
                name: Marco Rossi
                updated: 2026-06-01
                ---
                # Marco Rossi
                """);
            WriteFile(root, "map/timeline.md", $$"""
                ---
                type: timeline
                title: "t"
                updated: 2026-07-04
                ---
                - 2026-07-04 {{"\u2014"}} Talked to Marco {{"\u2014"}} [[marco-rossi]] {{"\u2014"}} source: pin://abc123
                """);

            var config = LintConfig.Load(null);
            // Only the timeline file is "changed" in this run.
            var files = new List<string> { "map/timeline.md" };
            var runner = new LintRunner();
            var findings = runner.Run(root, files, config);

            Assert.DoesNotContain(findings, f => f.RuleId == "R4");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string MakeTempRepo()
    {
        var root = Path.Combine(Path.GetTempPath(), "cervello-lint-r4-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void WriteFile(string root, string relPath, string content)
    {
        var full = Path.Combine(root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, Dedent(content));
    }

    private static string Dedent(string s) => string.Join('\n',
        s.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimStart()));
}

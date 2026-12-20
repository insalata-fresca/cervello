using Xunit;

namespace CervelloLint.Tests;

/// <summary>
/// Regression coverage for a real false-positive found by running the tool
/// against the actual owner/cervello-map map/ tree during development: prose that
/// documents the timeline-line / [[link]] grammar (inside a fenced example, or
/// as a plain-English mention) must not be treated as a real map fact, and
/// _TEMPLATE.md scaffolding must not be linted at all.
/// </summary>
public class DocProseNotContentTests
{
    [Fact]
    public void FencedGrammarExample_DoesNotFireR1OrR4()
    {
        var root = Path.Combine(Path.GetTempPath(), "cervello-lint-doc-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "map"));
        try
        {
            File.WriteAllText(Path.Combine(root, "map", "timeline.md"),
                "---\ntype: timeline\ntitle: \"t\"\nupdated: 2026-07-04\n---\n\n" +
                "**Line format:**\n\n```\n- YYYY-MM-DD \u2014 <event> \u2014 [[person]] [[thread]] \u2014 source: <ref>[ <ref>...]\n```\n\n" +
                "*(empty \u2014 no real entries yet)*\n");

            var config = LintConfig.Load(null);
            var files = new List<string> { "map/timeline.md" };
            var runner = new LintRunner();
            var findings = runner.Run(root, files, config);

            Assert.Empty(findings);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ProseMentioningLinkSyntax_OutsideLinkSection_DoesNotFireR4()
    {
        var root = Path.Combine(Path.GetTempPath(), "cervello-lint-doc-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "map"));
        try
        {
            File.WriteAllText(Path.Combine(root, "map", "timeline.md"),
                "---\ntype: timeline\ntitle: \"t\"\nupdated: 2026-07-04\n---\n\n" +
                "- Global `map/timeline.md` lines additionally carry ≥1 `[[link]]` to a person or\n" +
                "  thread dossier.\n\n*(empty)*\n");

            var config = LintConfig.Load(null);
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

    [Fact]
    public void TemplateFile_NeverLinted()
    {
        var root = Path.Combine(Path.GetTempPath(), "cervello-lint-doc-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "map", "people"));
        try
        {
            // A template with placeholder [[<slug>]] links and no frontmatter
            // `updated:` - would fire R4 + R8 if scanned like a real dossier.
            File.WriteAllText(Path.Combine(root, "map", "people", "_TEMPLATE.md"),
                "---\ntype: person\nname: <full name>\nupdated: YYYY-MM-DD\n---\n\n" +
                "## Collegamenti\n- people:: [[<slug>]] (<relation>)\n");

            var config = LintConfig.Load(null);
            var files = new List<string> { "map/people/_TEMPLATE.md" };
            var runner = new LintRunner();
            var findings = runner.Run(root, files, config);

            Assert.Empty(findings);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RealLinkInCollegamentiSection_StillFiresR4WhenDangling()
    {
        var root = Path.Combine(Path.GetTempPath(), "cervello-lint-doc-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "map", "people"));
        try
        {
            File.WriteAllText(Path.Combine(root, "map", "people", "marco-rossi.md"),
                "---\ntype: person\nname: Marco Rossi\nupdated: 2026-07-04\n---\n\n" +
                "## Collegamenti\n- thread:: [[nonexistent-thread]] (co-lead)\n\n" +
                "## Timeline\n- 2026-06-15 \u2014 fact \u2014 source: pin://abc\n");

            var config = LintConfig.Load(null);
            var files = new List<string> { "map/people/marco-rossi.md" };
            var runner = new LintRunner();
            var findings = runner.Run(root, files, config);

            Assert.Contains(findings, f => f.RuleId == "R4" && f.Severity == Severity.Block);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

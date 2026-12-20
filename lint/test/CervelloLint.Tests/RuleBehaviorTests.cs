using Xunit;

namespace CervelloLint.Tests;

public class RuleBehaviorTests
{
    [Fact]
    public void R11_UnpinnedExternalCitation_WarnsButNeverBlocks()
    {
        var root = Path.Combine(Path.GetTempPath(), "cervello-lint-r11-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "map"));
        try
        {
            File.WriteAllText(Path.Combine(root, "map", "timeline.md"), $$"""
                ---
                type: timeline
                title: "t"
                updated: 2026-07-04
                ---
                - 2026-07-04 {{"\u2014"}} Got an email {{"\u2014"}} [[marco-rossi]] {{"\u2014"}} source: gmail://msg-1
                """.Replace("\r\n", "\n"));

            var config = LintConfig.Load(null);
            var files = new List<string> { "map/timeline.md" };
            var runner = new LintRunner();
            var findings = runner.Run(root, files, config);

            var r11 = Assert.Single(findings, f => f.RuleId == "R11");
            Assert.Equal(Severity.Warn, r11.Severity);
            // R11 findings must never escalate the overall exit code past 1
            // (warn-only at P0b per the Card, even though R4 will also fire
            // here on the dangling [[marco-rossi]] link - so isolate R11's
            // contribution directly rather than asserting on ExitCode).
            Assert.DoesNotContain(findings, f => f.RuleId == "R11" && f.Severity == Severity.Block);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ExitCode_CleanRun_IsZero()
    {
        Assert.Equal(0, LintRunner.ExitCode(new List<Finding>()));
    }

    [Fact]
    public void ExitCode_WarnOnly_IsOne()
    {
        var findings = new List<Finding> { new("R11", Severity.Warn, "map/timeline.md", 1, "warn") };
        Assert.Equal(1, LintRunner.ExitCode(findings));
    }

    [Fact]
    public void ExitCode_AnyBlock_IsTwo()
    {
        var findings = new List<Finding>
        {
            new("R11", Severity.Warn, "map/timeline.md", 1, "warn"),
            new("R1", Severity.Block, "map/timeline.md", 2, "block"),
        };
        Assert.Equal(2, LintRunner.ExitCode(findings));
    }

    [Fact]
    public void Config_DisabledRule_NeverFires()
    {
        var root = Path.Combine(Path.GetTempPath(), "cervello-lint-cfg-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "map"));
        try
        {
            File.WriteAllText(Path.Combine(root, "map", "timeline.md"), $$"""
                ---
                type: timeline
                title: "t"
                updated: 2026-07-04
                ---
                - 2026-07-04 {{"\u2014"}} Fact with no source
                """.Replace("\r\n", "\n"));

            var configPath = Path.Combine(root, ".cervello-lint.yaml");
            File.WriteAllText(configPath, "rules:\n  R1: false\n");

            var config = LintConfig.Load(configPath);
            var files = new List<string> { "map/timeline.md" };
            var runner = new LintRunner();
            var findings = runner.Run(root, files, config);

            Assert.DoesNotContain(findings, f => f.RuleId == "R1");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Config_MissingFile_FallsBackToP0bDefaults()
    {
        var config = LintConfig.Load(Path.Combine(Path.GetTempPath(), "does-not-exist.yaml"));

        Assert.True(config.IsEnabled("R1"));
        Assert.True(config.IsEnabled("R2"));
        Assert.True(config.IsEnabled("R4"));
        Assert.True(config.IsEnabled("R6"));
        Assert.True(config.IsEnabled("R7"));
        Assert.True(config.IsEnabled("R8"));
        Assert.False(config.IsEnabled("R3"));
        Assert.False(config.IsEnabled("R9"));
        Assert.False(config.IsEnabled("R10"));
        Assert.True(config.IsEnabled("R11"));
        Assert.False(config.IsBlocking("R11"));
    }

    [Fact]
    public void RefGrammar_ParsesSchemedAndPathRefs()
    {
        var schemed = RefGrammar.Parse("pin://deadbeef");
        Assert.True(schemed.Parses);
        Assert.Equal("pin", schemed.Scheme);

        var withFragment = RefGrammar.Parse("rec://rec123#s2");
        Assert.True(withFragment.Parses);
        Assert.Equal("rec", withFragment.Scheme);
        Assert.Equal("s2", withFragment.Fragment);

        var path = RefGrammar.Parse("career/reference/foo.md#heading");
        Assert.True(path.Parses);
        Assert.True(path.IsPathForm);

        var garbage = RefGrammar.Parse("not a ref at all with spaces");
        Assert.False(garbage.Parses);
    }
}

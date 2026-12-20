using Xunit;

namespace CervelloLint.Tests;

public class FailFixtureTests
{
    [Fact]
    public void UnsourcedTimelineLine_FiresR1_ExitTwo()
    {
        var (findings, exitCode) = TestHelpers.RunOnFixture("fail_r1");

        Assert.Contains(findings, f => f.RuleId == "R1" && f.Severity == Severity.Block);
        Assert.Equal(2, exitCode);
    }

    [Fact]
    public void UnregisteredScheme_FiresR2_ExitTwo()
    {
        var (findings, exitCode) = TestHelpers.RunOnFixture("fail_r2");

        Assert.Contains(findings, f => f.RuleId == "R2" && f.Severity == Severity.Block);
        Assert.Equal(2, exitCode);
    }

    [Fact]
    public void DanglingWikiLink_FiresR4_ExitTwo()
    {
        var (findings, exitCode) = TestHelpers.RunOnFixture("fail_r4");

        Assert.Contains(findings, f => f.RuleId == "R4" && f.Severity == Severity.Block);
        Assert.Equal(2, exitCode);
    }

    [Fact]
    public void Rfc822Body_FiresR6_ExitTwo()
    {
        var (findings, exitCode) = TestHelpers.RunOnFixture("fail_r6");

        Assert.Contains(findings, f => f.RuleId == "R6" && f.Severity == Severity.Block);
        Assert.Equal(2, exitCode);
    }

    [Fact]
    public void AudioExtension_FiresR7_ExitTwo()
    {
        var (findings, exitCode) = TestHelpers.RunOnFixture("fail_r7");

        Assert.Contains(findings, f => f.RuleId == "R7" && f.Severity == Severity.Block
            && f.Message.Contains("audio", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, exitCode);
    }

    [Fact]
    public void OversizedFile_FiresR7_ExitTwo()
    {
        // Generated at test time rather than committed: a >1 MiB text file
        // under a throwaway copy of the fail_r7 fixture root.
        var root = Path.Combine(Path.GetTempPath(), "cervello-lint-tests", Guid.NewGuid().ToString("N"));
        var mapDir = Path.Combine(root, "map");
        Directory.CreateDirectory(mapDir);
        File.WriteAllText(Path.Combine(mapDir, "huge.md"), new string('a', 2 * 1024 * 1024));

        try
        {
            var config = LintConfig.Load(null);
            var files = FileSet.Resolve(root, null, null, config);
            var runner = new LintRunner();
            var findings = runner.Run(root, files, config);

            Assert.Contains(findings, f => f.RuleId == "R7" && f.Severity == Severity.Block
                && f.Message.Contains("1 MiB", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(2, LintRunner.ExitCode(findings));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MissingUpdatedField_FiresR8_ExitTwo()
    {
        var (findings, exitCode) = TestHelpers.RunOnFixture("fail_r8");

        Assert.Contains(findings, f => f.RuleId == "R8" && f.Severity == Severity.Block
            && f.Message.Contains("updated", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, exitCode);
    }
}

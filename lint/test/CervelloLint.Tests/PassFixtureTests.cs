using Xunit;

namespace CervelloLint.Tests;

public class PassFixtureTests
{
    [Fact]
    public void CleanMapFiles_ExitZero_NoFindings()
    {
        var (findings, exitCode) = TestHelpers.RunOnFixture("pass");

        Assert.Empty(findings);
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void NewStubDeclaredInSameChange_PassesR4()
    {
        // pass_stub only contains the new stub dossier itself (no referencing
        // timeline line in this fixture set) - asserts a `stub: true` person
        // file is valid frontmatter and introduces no findings on its own.
        var (findings, exitCode) = TestHelpers.RunOnFixture("pass_stub");

        Assert.Empty(findings);
        Assert.Equal(0, exitCode);
    }
}

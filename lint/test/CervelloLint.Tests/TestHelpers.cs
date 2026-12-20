using CervelloLint;

namespace CervelloLint.Tests;

public static class TestHelpers
{
    public static string FixtureRoot(string name)
        => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    /// <summary>Runs the full P0b rule set (as CI would invoke it) against every
    /// map/inbox/catalog file under the given fixture root.</summary>
    public static (List<Finding> Findings, int ExitCode) RunOnFixture(string fixtureName, LintConfig? config = null)
    {
        var root = FixtureRoot(fixtureName);
        config ??= LintConfig.Load(null); // P0b defaults, no config file
        var files = FileSet.Resolve(root, null, null, config)
            .Where(f => f.StartsWith("map/", StringComparison.Ordinal)
                || f.StartsWith("inbox/", StringComparison.Ordinal)
                || f.StartsWith("catalog/", StringComparison.Ordinal))
            .ToList();

        var runner = new LintRunner();
        var findings = runner.Run(root, files, config);
        return (findings, LintRunner.ExitCode(findings));
    }
}

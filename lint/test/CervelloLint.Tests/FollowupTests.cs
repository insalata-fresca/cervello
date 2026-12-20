using Xunit;

namespace CervelloLint.Tests;

/// <summary>M5d follow-ups: R4 diff-mode resolution of full dossiers, month-file source
/// bullets, non-.md under map/timeline/, config strictness, CLI argument handling.</summary>
public sealed class FollowupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cervello-lint-m5d", Guid.NewGuid().ToString("N"));

    public FollowupTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string rel, string content)
    {
        var abs = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        File.WriteAllText(abs, content.Replace("\r\n", "\n"));
    }

    private static (int Code, string Out, string Err) RunCli(params string[] args)
    {
        var so = new StringWriter();
        var se = new StringWriter();
        var code = Cli.Run(args, so, se);
        return (code, so.ToString(), se.ToString());
    }

    // ---- item 1: R4 in diff mode ----

    private static string Person(string slug, string other, string extraFm = "")
        => $"---\ntype: person\nname: {slug}\nupdated: 2026-12-01\n{extraFm}---\n# {slug}\n\n## Collegamenti\n- [[{other}]]\n";

    private List<Finding> RunAdded(params string[] files)
        => new LintRunner().Run(_root, files, LintConfig.Load(null), new HashSet<string>(files));

    [Fact]
    public void R4_TwoFullDossiersAddedTogether_LinkingEachOther_NoBlock()
    {
        Write("map/people/aaa.md", Person("aaa", "bbb"));
        Write("map/people/bbb.md", Person("bbb", "aaa"));
        var findings = RunAdded("map/people/aaa.md", "map/people/bbb.md");
        Assert.DoesNotContain(findings, f => f.Severity == Severity.Block);
    }

    [Fact]
    public void R4_AddedTargetThatIsNeitherValidDossierNorStub_Blocks()
    {
        Write("map/people/aaa.md", Person("aaa", "bbb"));
        Write("map/people/bbb.md", "---\ntype: person\nupdated: 2026-12-01\n---\n"); // no name
        var findings = RunAdded("map/people/aaa.md", "map/people/bbb.md");
        Assert.Contains(findings, f => f.RuleId == "R4" && f.Severity == Severity.Block && f.FilePath == "map/people/aaa.md");
    }

    [Fact]
    public void R4_AddedTargetWithWrongType_Blocks()
    {
        Write("map/people/aaa.md", Person("aaa", "bbb"));
        Write("map/people/bbb.md", "---\ntype: thread\nname: bbb\nupdated: 2026-12-01\n---\n");
        var findings = RunAdded("map/people/aaa.md", "map/people/bbb.md");
        Assert.Contains(findings, f => f.RuleId == "R4" && f.Severity == Severity.Block);
    }

    [Fact]
    public void R4_AddedTargetMissingOnDisk_StillBlocks()
    {
        Write("map/people/aaa.md", Person("aaa", "ghost"));
        var findings = RunAdded("map/people/aaa.md");
        Assert.Contains(findings, f => f.RuleId == "R4" && f.Severity == Severity.Block);
    }

    // ---- item 2: month-file source bullets ----

    private const string Head = "---\ntype: timeline\nmonth: 2026-12\nupdated: 2026-12-02\n---\n# Timeline 2026-12\n\n### 2026-12-01T10:00 · note · T\n- id: ev_x\n- people: none\n";

    private List<Finding> RunMonth(string body)
    {
        const string p = "map/timeline/2026-12.md";
        Write(p, Head + body);
        return new LintRunner().Run(_root, new[] { p }, LintConfig.Load(null));
    }

    [Theory]
    [InlineData("```\n- source: pin://abc\n```\n")]
    [InlineData("~~~\n- source: pin://abc\n~~~\n")]
    [InlineData("<!--\n- source: pin://abc\n-->\n")]
    [InlineData("<!-- - source: pin://abc -->\n")]
    [InlineData("<!-- x\n- source: pin://abc -->\n")]
    [InlineData("  - source: pin://abc\n")]
    public void MonthFile_SourceInsideFenceCommentOrIndented_DoesNotCount(string header)
    {
        var findings = RunMonth(header + "- logged: x\n\nBody.\n");
        Assert.Contains(findings, f => f.RuleId == "R1" && f.Severity == Severity.Block && f.Message.Contains("no `- source:`"));
    }

    [Fact]
    public void MonthFile_RealSourceAfterFenceAndComment_Counts()
    {
        var findings = RunMonth("```\n- source: bogus\n```\n<!-- note -->\n- source: pin://abc\n- logged: x\n\nBody.\n");
        Assert.DoesNotContain(findings, f => f.Severity == Severity.Block);
    }

    [Fact]
    public void MonthFile_CommentInsideSourceLine_IsNotARef()
    {
        var findings = RunMonth("- source: <!-- pin://abc -->\n- logged: x\n\nBody.\n");
        Assert.Contains(findings, f => f.RuleId == "R1" && f.Severity == Severity.Block);
    }

    // ---- item 3: non-.md under map/timeline/ ----

    [Theory]
    [InlineData("map/timeline/2026-12.txt")]
    [InlineData("map/timeline/.gitkeep")]
    [InlineData("map/timeline/2026/notes.json")]
    public void NonMarkdownUnderTimeline_Blocks(string path)
    {
        Write(path, "x\n");
        var findings = new LintRunner().Run(_root, new[] { path }, LintConfig.Load(null));
        Assert.Contains(findings, f => f.RuleId == "R8" && f.Severity == Severity.Block && f.FilePath == path);
    }

    // ---- item 4: config strictness ----

    [Theory]
    [InlineData("rules:\n  R1: true\nrules:\n  R2: true\n")]
    [InlineData("rules:\n  R1: true\n  R1: false\n")]
    [InlineData("legacy_paths:\n  - a.md\nlegacy_paths:\n  - b.md\n")]
    [InlineData("legacy_paths:\n  -\n")]
    [InlineData("legacy_paths:\n  - ~\n")]
    [InlineData("legacy_paths:\n  - null\n")]
    [InlineData("legacy_paths:\n  - 5\n")]
    [InlineData("legacy_paths:\n  - true\n")]
    [InlineData("legacy_paths:\n  - {a: b}\n")]
    [InlineData("legacy_paths:\n  - [a]\n")]
    [InlineData("registered_schemes:\n  -\n")]
    [InlineData("registered_schemes:\n  - pin\n  - 7\n")]
    public void StrictConfig_ExitsTwoWithOneLine(string yaml)
    {
        Write(".cervello-lint.yaml", yaml);
        var (code, so, se) = RunCli("--repo", _root);
        Assert.Equal(2, code);
        Assert.Equal(string.Empty, so);
        Assert.Single(se.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("cervello-lint: unusable config", se);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n\n")]
    [InlineData("# only a comment\n")]
    [InlineData("---\n# comment in a document\n")]
    public void EmptyOrCommentOnlyConfig_MeansDefaults(string yaml)
    {
        Write(".cervello-lint.yaml", yaml);
        Assert.Equal(0, RunCli("--repo", _root).Code);
    }

    [Fact]
    public void QuotedScalarItems_AreStrings()
    {
        Write(".cervello-lint.yaml", "legacy_paths:\n  - \"5\"\n  - 'null'\n");
        var (code, _, se) = RunCli("--repo", _root);
        Assert.Equal(1, code); // stale-entry warnings only, config accepted
        Assert.DoesNotContain("unusable config", se);
    }

    // ---- item 5: CLI ----

    [Theory]
    [InlineData("--config")]
    [InlineData("--repo")]
    [InlineData("--path")]
    [InlineData("--diff")]
    public void OptionWithoutValue_PrintsUsageAndExitsTwo(string opt)
    {
        var (code, _, se) = RunCli(opt);
        Assert.Equal(2, code);
        Assert.Contains("Usage:", se);
        Assert.Contains(opt, se);
    }

    [Fact]
    public void ConfigFollowedByAnotherOption_IsMissingValue()
    {
        var (code, _, se) = RunCli("--config", "--repo", _root);
        Assert.Equal(2, code);
        Assert.Contains("Usage:", se);
    }

    [Fact]
    public void ExplicitConfigThatDoesNotExist_ExitsTwoWithOneLine()
    {
        var (code, so, se) = RunCli("--repo", _root, "--config", Path.Combine(_root, "nope.yaml"));
        Assert.Equal(2, code);
        Assert.Equal(string.Empty, so);
        Assert.Single(se.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("cervello-lint: unusable config", se);
    }

    [Fact]
    public void AbsentImplicitConfig_MeansDefaults()
    {
        Assert.Equal(0, RunCli("--repo", _root).Code);
    }
}

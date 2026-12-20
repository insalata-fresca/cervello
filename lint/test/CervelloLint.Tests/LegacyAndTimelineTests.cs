using Xunit;

namespace CervelloLint.Tests;

public sealed class LegacyAndTimelineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cervello-lint-m5b", Guid.NewGuid().ToString("N"));

    public LegacyAndTimelineTests()
    {
        Directory.CreateDirectory(_root);
        foreach (var slug in new[] { "marta-rinaldi", "paolo-bianchi" })
        {
            Write($"map/people/{slug}.md", $"---\ntype: person\nname: {slug}\nupdated: 2026-12-01\n---\n");
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string rel, string content)
    {
        var abs = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        File.WriteAllText(abs, content.Replace("\r\n", "\n"));
    }

    private (List<Finding> Findings, int Exit) Run(string? yaml, params string[] files)
    {
        LintConfig config;
        if (yaml is null)
        {
            config = LintConfig.Load(null);
        }
        else
        {
            Write(".cervello-lint.yaml", yaml);
            config = LintConfig.Load(Path.Combine(_root, ".cervello-lint.yaml"));
        }

        var findings = new LintRunner().Run(_root, files, config);
        return (findings, LintRunner.ExitCode(findings));
    }

    private const string LegacyDossier = $$"""
        ---
        type: person
        name: Old Person
        updated: 2026-07-04
        title: Head of X
        team: Platform
        reports_to: someone
        linkedin: https://example.org/in/x
        tier: 2
        last_seen: 2025-11-02
        migrated_from: owner/sinapsi-career
        stub: false
        ---
        ## Timeline
        - 2025-01-10 {{"\u2014"}} Met at offsite {{"\u2014"}} source: same
        - 2025-02-11 {{"\u2014"}} Mail exchange {{"\u2014"}} source: gmail
        - 2025-03-12 {{"\u2014"}} No source at all
        """;

    private const string Month = $$"""
        ---
        type: timeline
        month: 2026-12
        updated: 2026-12-02
        ---
        # Timeline 2026-12

        ### 2026-12-01T09:31 · transcript · Marta Rinaldi, Paolo Bianchi
        - id: ev_2026-12-01_0931_marta-rinaldi-paolo-bianchi
        - people: [[marta-rinaldi]] [[paolo-bianchi]]
        - source: opencloud://cervello/transcripts/2026/x/attributed.md chat://thread-1
        - logged: bridge:cervello_transcript_save @ 2026-12-02T09:12

        Agreed to move the signing.
        - 2026-12-01 {{"\u2014"}} a dated bullet inside a body must not be read as a legacy line

        ### 2026-12-01T10:00 · note · Second
        - id: ev_20261201T1000_aaaaaaaa
        - people: none
        - source: pin://abc career/reference/foo.md#h
        - logged: bridge:cervello_timeline_log @ 2026-12-02T09:12

        Body.
        """;

    [Fact]
    public void LegacyFile_OnList_R1R2AreWarningsWithSuffix_ExitOne()
    {
        Write("map/people/old-person.md", LegacyDossier);
        var (findings, exit) = Run("legacy_paths:\n  - map/people/old-person.md\n", "map/people/old-person.md");

        var r12 = findings.Where(f => f.RuleId is "R1" or "R2").ToList();
        Assert.Equal(3, r12.Count); // R2 `same`, R2 `gmail`, R1 missing
        Assert.All(r12, f =>
        {
            Assert.Equal(Severity.Warn, f.Severity);
            Assert.EndsWith("(legacy provenance, grandfathered)", f.Message);
        });
        Assert.DoesNotContain(findings, f => f.Severity == Severity.Block);
        Assert.Equal(1, exit);
    }

    [Fact]
    public void LegacyFile_NotOnList_StillBlocks_ExitTwo()
    {
        Write("map/people/old-person.md", LegacyDossier);
        var (findings, exit) = Run("legacy_paths:\n  - map/people/other.md\n", "map/people/old-person.md");

        Assert.Contains(findings, f => f.RuleId == "R1" && f.Severity == Severity.Block);
        Assert.Contains(findings, f => f.RuleId == "R2" && f.Severity == Severity.Block);
        Assert.Equal(2, exit);
    }

    [Fact]
    public void LegacyFile_MissingKey_BehavesAsToday()
    {
        Write("map/people/old-person.md", LegacyDossier);
        var (_, exit) = Run("rules:\n  R1: true\n", "map/people/old-person.md");
        Assert.Equal(2, exit);
    }

    [Fact]
    public void LegacyFile_OtherRulesKeepSeverity()
    {
        // Broken frontmatter (R8) and a dangling link (R4) on a grandfathered file still block.
        Write("map/people/old-person.md", $$"""
            ---
            type: person
            updated: 2026-07-04
            ---
            ## Timeline
            - 2025-01-10 {{"\u2014"}} Met [[nobody-here]] {{"\u2014"}} source: same
            """);
        var (findings, exit) = Run("legacy_paths:\n  - map/people/old-person.md\n", "map/people/old-person.md");

        Assert.Contains(findings, f => f.RuleId == "R8" && f.Severity == Severity.Block);
        Assert.Contains(findings, f => f.RuleId == "R4" && f.Severity == Severity.Block);
        Assert.Contains(findings, f => f.RuleId == "R2" && f.Severity == Severity.Warn);
        Assert.Equal(2, exit);
    }

    [Fact]
    public void StaleLegacyEntry_Warns()
    {
        Write("map/people/ok.md", """
            ---
            type: person
            name: Ok
            updated: 2026-07-04
            ---
            """);
        var (findings, exit) = Run("legacy_paths:\n  - map/people/gone.md\n", "map/people/ok.md");

        var stale = Assert.Single(findings);
        Assert.Equal(Severity.Warn, stale.Severity);
        Assert.Contains("map/people/gone.md", stale.Message);
        Assert.Equal(1, exit);
    }

    [Fact]
    public void ValidMonthFile_IsClean()
    {
        Write("map/timeline/2026-12.md", Month);
        var (findings, exit) = Run(null, "map/timeline/2026-12.md");
        Assert.Empty(findings);
        Assert.Equal(0, exit);
    }

    [Fact]
    public void MonthFile_EventWithoutSource_Blocks()
    {
        Write("map/timeline/2026-12.md", Month.Replace(
            "- source: pin://abc career/reference/foo.md#h\n", string.Empty));
        var (findings, exit) = Run(null, "map/timeline/2026-12.md");

        var f = Assert.Single(findings);
        Assert.Equal("R1", f.RuleId);
        Assert.Equal(Severity.Block, f.Severity);
        Assert.Equal(2, exit);
    }

    [Fact]
    public void MonthFile_EmptySourceLine_Blocks()
    {
        Write("map/timeline/2026-12.md", Month.Replace(
            "- source: pin://abc career/reference/foo.md#h", "- source:"));
        var (findings, _) = Run(null, "map/timeline/2026-12.md");
        Assert.Contains(findings, f => f.RuleId == "R1" && f.Severity == Severity.Block);
    }

    [Fact]
    public void MonthFile_BadRef_BlocksUnderR2()
    {
        Write("map/timeline/2026-12.md", Month.Replace("chat://thread-1", "same"));
        var (findings, exit) = Run(null, "map/timeline/2026-12.md");

        Assert.Contains(findings, f => f.RuleId == "R2" && f.Severity == Severity.Block);
        Assert.Equal(2, exit);
    }

    [Fact]
    public void MonthFile_UnregisteredScheme_BlocksUnderR2()
    {
        Write("map/timeline/2026-12.md", Month.Replace("chat://thread-1", "slack://x"));
        var (findings, _) = Run(null, "map/timeline/2026-12.md");
        Assert.Contains(findings, f => f.RuleId == "R2" && f.Message.Contains("slack"));
    }

    [Fact]
    public void MonthFile_BadFrontmatter_BlocksUnderR8()
    {
        Write("map/timeline/2026-12.md", Month.Replace("month: 2026-12\n", string.Empty));
        var (findings, _) = Run(null, "map/timeline/2026-12.md");
        Assert.Contains(findings, f => f.RuleId == "R8" && f.Severity == Severity.Block);

        Write("map/timeline/2026-11.md", Month.Replace("type: timeline", "type: person"));
        (findings, _) = Run(null, "map/timeline/2026-11.md");
        Assert.Contains(findings, f => f.RuleId == "R8" && f.Message.Contains("type: timeline"));
    }

    [Fact]
    public void MonthFile_LegacyList_DoesNotApplyUnlessListed_ButWorksIfListed()
    {
        Write("map/timeline/2026-12.md", Month.Replace("chat://thread-1", "same"));
        var (findings, exit) = Run("legacy_paths:\n  - map/timeline/2026-12.md\n", "map/timeline/2026-12.md");
        Assert.Contains(findings, f => f.RuleId == "R2" && f.Severity == Severity.Warn);
        Assert.Equal(1, exit);
    }

    [Fact]
    public void PersonOptionalKeys_DoNotTripR8()
    {
        Write("map/people/old-person.md", LegacyDossier.Replace("source: same", "source: pin://a")
            .Replace("source: gmail", "source: pin://b").Replace("No source at all", "x \u2014 source: pin://c"));
        var (findings, _) = Run(null, "map/people/old-person.md");
        Assert.DoesNotContain(findings, f => f.RuleId == "R8");
    }

    [Fact]
    public void LegacyPaths_ParsedFromYaml()
    {
        Write(".cervello-lint.yaml", "legacy_paths:\n  - map/people/a.md\n  - ./map/people/b.md\n");
        var cfg = LintConfig.Load(Path.Combine(_root, ".cervello-lint.yaml"));
        Assert.True(cfg.IsLegacyPath("map/people/a.md"));
        Assert.True(cfg.IsLegacyPath("map/people/b.md"));
        Assert.False(cfg.IsLegacyPath("map/people/c.md"));
        Assert.Empty(LintConfig.Load(null).LegacyPaths);
    }

    // ---- M5b-fix finding 1: strict month-file grammar (R1) ----

    private const string Path12 = "map/timeline/2026-12.md";

    private List<Finding> RunMonth(string content, string path = Path12, string? yaml = null)
    {
        Write(path, content);
        return Run(yaml, path).Findings;
    }

    [Theory]
    [InlineData("## 2026-12-01T10:00 · note · x\n- source: pin://abc\n", "##")]
    [InlineData("#### 2026-12-01T10:00 · note · x\n- source: pin://abc\n", "####")]
    [InlineData("### 2026-12-01 · note · x\n- source: pin://abc\n", "no time")]
    [InlineData(" ### 2026-12-01T10:00 · note · x\n- source: pin://abc\n", "leading space")]
    [InlineData("### 2026-12-01T10:00 - note - x\n- source: pin://abc\n", "wrong separator")]
    [InlineData("### 2026-12-01T10:00 · note ·\n- source: pin://abc\n", "empty title")]
    [InlineData("### 2026-12-01T25:00 · note · x\n- source: pin://abc\n", "bad hour")]
    [InlineData("### 2026-12-01T10:00 · gossip · x\n- source: pin://abc\n", "bad kind")]
    [InlineData("# Timeline 2026-12\n", "second H1")]
    [InlineData("## Notes\n", "any other heading")]
    public void MonthFile_BadHeading_BlocksUnderR1(string extra, string why)
    {
        var findings = RunMonth(Month + "\n" + extra);
        Assert.True(findings.Any(f => f.RuleId == "R1" && f.Severity == Severity.Block), why);
    }

    [Theory]
    [InlineData("stray text\n")]
    [InlineData("- 2026-12-01 \u2014 legacy line no source\n")]
    [InlineData("```\n### 2026-12-01T10:00 · note · x\n```\n")]
    [InlineData("<!-- hidden -->\n")]
    public void MonthFile_ContentBeforeFirstEvent_BlocksUnderR1(string junk)
    {
        var findings = RunMonth(Month.Replace("# Timeline 2026-12\n\n", "# Timeline 2026-12\n\n" + junk + "\n"));
        Assert.Contains(findings, f => f.RuleId == "R1" && f.Severity == Severity.Block);
    }

    [Fact]
    public void MonthFile_LegacyLineOnly_NoFrontmatter_Blocks()
    {
        var findings = RunMonth("- 2026-12-01 \u2014 fact no source\n");
        Assert.Contains(findings, f => f.RuleId == "R1" && f.Severity == Severity.Block);
    }

    [Fact]
    public void MonthFile_AllKindsAccepted()
    {
        foreach (var kind in new[] { "transcript", "decision", "commitment", "note", "event", "session" })
        {
            var findings = RunMonth(Month.Replace("· note · Second", $"· {kind} · Second"));
            Assert.Empty(findings);
        }
    }

    [Fact]
    public void MonthFile_CrlfIsFine()
    {
        Write(Path12, Month);
        File.WriteAllText(Path.Combine(_root, Path12), Month.Replace("\n", "\r\n"));
        Assert.Empty(Run(null, Path12).Findings);
    }

    // ---- finding 2: month consistency ----

    [Fact]
    public void MonthFile_FrontmatterMonthDiffersFromFileName_BlocksUnderR8()
    {
        var findings = RunMonth(Month.Replace("month: 2026-12", "month: 2026-11"));
        Assert.Contains(findings, f => f.RuleId == "R8" && f.Severity == Severity.Block && f.Message.Contains("file name"));
    }

    [Fact]
    public void MonthFile_H1Mismatch_BlocksUnderR8()
    {
        var findings = RunMonth(Month.Replace("# Timeline 2026-12", "# Timeline 2026-11"));
        Assert.Contains(findings, f => f.RuleId == "R8" && f.Severity == Severity.Block && f.Message.Contains("H1"));
    }

    [Fact]
    public void MonthFile_H1Missing_BlocksUnderR8()
    {
        var findings = RunMonth(Month.Replace("# Timeline 2026-12\n", string.Empty));
        Assert.Contains(findings, f => f.RuleId == "R8" && f.Severity == Severity.Block && f.Message.Contains("H1"));
    }

    [Fact]
    public void MonthFile_FileNameNotYearMonth_BlocksUnderR8()
    {
        var findings = RunMonth(Month, "map/timeline/december.md");
        Assert.Contains(findings, f => f.RuleId == "R8" && f.Severity == Severity.Block && f.Message.Contains("file name"));
    }

    [Fact]
    public void MonthFile_EventOutsideMonth_BlocksUnderR1()
    {
        var findings = RunMonth(Month.Replace("### 2026-12-01T10:00", "### 2026-11-30T23:59"));
        Assert.Contains(findings, f => f.RuleId == "R1" && f.Severity == Severity.Block && f.Message.Contains("month"));
    }

    // ---- finding 3: R4 in month files ----

    [Fact]
    public void MonthFile_UnresolvedLinkOnPeopleLine_BlocksUnderR4()
    {
        var findings = RunMonth(Month.Replace("[[paolo-bianchi]]", "[[nobody-here]]"));
        var f = Assert.Single(findings);
        Assert.Equal("R4", f.RuleId);
        Assert.Equal(Severity.Block, f.Severity);
    }

    [Fact]
    public void MonthFile_UnresolvedLinkInBody_BlocksUnderR4()
    {
        var findings = RunMonth(Month.Replace("Agreed to move the signing.", "Agreed with [[ghost]]."));
        Assert.Contains(findings, f => f.RuleId == "R4" && f.Severity == Severity.Block);
    }

    [Fact]
    public void MonthFile_PeopleNone_IsValid()
    {
        Assert.Empty(RunMonth(Month));
    }

    [Fact]
    public void MonthFile_LinkToNewDossierWithoutStub_Blocks_WithStub_Passes()
    {
        Write("map/people/new-one.md", "---\ntype: person\nupdated: 2026-12-01\n---\n");
        Write(Path12, Month.Replace("[[paolo-bianchi]]", "[[new-one]]"));
        var added = new HashSet<string> { "map/people/new-one.md" };
        var cfg = LintConfig.Load(null);
        var findings = new LintRunner().Run(_root, new[] { Path12 }, cfg, added);
        Assert.Contains(findings, f => f.RuleId == "R4" && f.Severity == Severity.Block);

        Write("map/people/new-one.md", "---\ntype: person\nname: New\nupdated: 2026-12-01\nstub: true\n---\n");
        findings = new LintRunner().Run(_root, new[] { Path12 }, cfg, added);
        Assert.DoesNotContain(findings, f => f.RuleId == "R4");
    }

    // ---- finding 4: fail closed on bad config ----

    [Theory]
    [InlineData("legacy_paths: map/people/a.md\n")]
    [InlineData("legacy_paths: [unclosed\n")]
    [InlineData("rules: nope\n")]
    [InlineData("registered_schemes: pin\n")]
    [InlineData("max_file_size_bytes: lots\n")]
    [InlineData("- just\n- a list\n")]
    [InlineData("rules:\n  R1: maybe\n")]
    public void BadConfig_PrintsOneLineAndExitsTwo(string yaml)
    {
        Write(".cervello-lint.yaml", yaml);
        Write("map/people/ok.md", "---\ntype: person\nname: Ok\nupdated: 2026-07-04\n---\n");
        var (code, so, se) = RunCli("--repo", _root);
        Assert.Equal(2, code);
        Assert.Equal(string.Empty, so);
        Assert.Single(se.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("cervello-lint: ", se);
    }

    [Fact]
    public void GoodConfig_StillRuns_ExitZero()
    {
        Write(".cervello-lint.yaml", "legacy_paths:\n  - map/people/ok.md\n");
        Write("map/people/ok.md", "---\ntype: person\nname: Ok\nupdated: 2026-07-04\n---\n");
        Assert.Equal(0, RunCli("--repo", _root).Code);
    }

    private static (int Code, string Out, string Err) RunCli(params string[] args)
    {
        var so = new StringWriter();
        var se = new StringWriter();
        var code = Cli.Run(args, so, se);
        return (code, so.ToString(), se.ToString());
    }

    // ---- finding 5: invalid legacy_paths entries ----

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("C:/x/y.md")]
    [InlineData("../outside.md")]
    [InlineData("map/people/../people/old-person.md")]
    [InlineData("map/people/..")]
    public void LegacyPaths_AbsoluteOrDotDot_WarnAndAreIgnored(string entry)
    {
        Write("map/people/old-person.md", LegacyDossier);
        var (findings, exit) = Run($"legacy_paths:\n  - {entry}\n", "map/people/old-person.md");

        Assert.Contains(findings, f => f.RuleId == "legacy_paths" && f.Severity == Severity.Warn
            && f.Message.Contains("invalid") && f.Message.Contains(entry));
        // the entry grants nothing: the file's R1/R2 findings are still blocks
        Assert.Contains(findings, f => f.RuleId == "R1" && f.Severity == Severity.Block);
        Assert.Equal(2, exit);
    }

    [Fact]
    public void LegacyPaths_InvalidEntry_NotAlsoReportedStale()
    {
        Write("map/people/ok.md", "---\ntype: person\nname: Ok\nupdated: 2026-07-04\n---\n");
        var (findings, exit) = Run("legacy_paths:\n  - ../x.md\n", "map/people/ok.md");
        var w = Assert.Single(findings);
        Assert.Contains("invalid", w.Message);
        Assert.Equal(1, exit);
    }
}

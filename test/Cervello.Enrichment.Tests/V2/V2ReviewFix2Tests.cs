using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Microsoft.Extensions.Logging;
using Xunit;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Core;

namespace Cervello.Enrichment.Tests.V2;

/// <summary>
/// Second review of PR 211: values written into list keys must read back exactly under an independent YAML parser
/// (YamlDotNet, test project only); keys are matched the way a YAML parser sees them; a commit plans every write
/// before performing any.
/// </summary>
public sealed class V2ReviewFix2Tests
{
    // ── the oracle: YamlDotNet, strict about plain scalars that YAML would read as non-strings ──────────

    private static readonly Regex NonString = new(
        @"^(~|null|true|false|yes|no|on|off|y|n|[-+]?(\d[\d_]*)(\.\d*)?([eE][-+]?\d+)?|[-+]?\.\d+([eE][-+]?\d+)?|[-+]?\.(inf|nan)|0x[0-9a-f_]+|0o?[0-7_]+|0b[01_]+|\d{4}-\d\d?-\d\d?([Tt ].*)?|\d+(:\d+)+(\.\d*)?|<<|=)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string FrontmatterOf(string text)
    {
        var fm = FrontMatter.ParseLenient(text) ?? throw new InvalidOperationException("no frontmatter");
        return string.Join("\n", fm.Lines);
    }

    /// <summary>The items of a list key as a standard YAML parser reads them; fails on invalid YAML, duplicate keys, or a plain scalar YAML would not read as a string.</summary>
    private static List<string> OracleList(string text, string key)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(FrontmatterOf(text)));
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var node = root.Children.FirstOrDefault(c => ((YamlScalarNode)c.Key).Value == key).Value;
        if (node is null) return [];
        if (node is YamlScalarNode { Value: null or "" }) return [];
        var seq = Assert.IsType<YamlSequenceNode>(node);
        var items = new List<string>();
        foreach (var n in seq.Children)
        {
            var s = Assert.IsType<YamlScalarNode>(n);
            Assert.False(s.Style == YamlDotNet.Core.ScalarStyle.Plain && NonString.IsMatch(s.Value ?? ""), $"a plain scalar YAML reads as a non-string: [{s.Value}]");
            Assert.NotNull(s.Value);
            items.Add(s.Value!);
        }
        return items;
    }

    // ── item 1: positive definition of a safe plain scalar ──────────────────────────────────────────────

    private static string Person(string key, string form) =>
        "---\ntype: person\nname: Qux Name\n" + (key == "aliases" ? form : "aliases: [Old One]\n") + "org: ACME\n" + (key == "tags" ? form : "tags: [t1]\n")
        + "voice: none\nlast_seen: 2026-11-01\nupdated: 2026-11-02\n---\n\n# Qux\n\n## Da ricordare\n- x *(source: y)*\n";

    private static readonly (string form, string[] old)[] Forms =
    [
        ("{K}: [Old One, \"Two, 2\"]\n", ["Old One", "Two, 2"]),
        ("{K}: [] # a comment\n", []),
        ("{K}: [Old One] # a comment\n", ["Old One"]),
        ("{K}:\n  - Old One\n  - \"Two: 2\"\n", ["Old One", "Two: 2"]),
        ("{K}:\n- Old One\n", ["Old One"]),
        ("{K}:\n", []),
        ("", []),
    ];

    private static IEnumerable<string> Values()
    {
        const string punct = "!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~";
        foreach (var p in punct)
            foreach (var v in new[] { $"{p}", $"a{p}", $"{p}a", $"a{p}b", $"a {p}", $"{p} a", $"a {p} b" }) yield return v;
        foreach (var v in new[]
        {
            "- a", "? a", ": a", "a: b", "a :b", "a #b", "a# b", "# a", "&a", "*a", "!a", "!!str a", "|", ">", "'a", "\"a", "%a", "@a", "`a",
            "{a}", "[a]", "a}b", "a{b", "a]b", "a[b", "a, b", "a ,b", "[]", "{}", "---", "...", "- - a", "a\\", "\\", "a\"b", "it's", "O'Neil", "a:b", "http://x.y/z?q=1#f",
            " a", "a ", "  ", " ", "a  b", " a ",
            "null", "Null", "NULL", "~", "true", "True", "false", "yes", "No", "on", "off", "y", "n", "0", "12", "-3", "+4", "1.5", "1e3", ".inf", "-.inf", ".nan", "0x1F",
            "0o17", "0b101", "1_000", "2026-12-01", "2026-12-01T09:31:00Z", "12:30", "1:20:30", "=", "<<", "inf", "nan",
            "\u2028", "\u2029", "\u0085", "\ufeff", "\t", "a\tb", "a\u2028b", "a\u2029b", "a\u0085b", "a\ufeffb", "\u00a0", "a\u200bb", "\u0001", "a\u007fb", "\u001b[0m",
            "é", "Zoë", "É", "日本語", "😀", "a😀b", "Müller-Lüdenscheid", "Anna R.", "A. Rossi", "Dr. (Anna) Rossi", "x́",
            new string('a', 5000), string.Join(' ', Enumerable.Repeat("ab", 2500)), "a" + new string('}', 300),
        }) yield return v;
    }

    [Fact]
    public void Item1_the_value_set_is_big_enough() => Assert.True(Values().Count() >= 300, Values().Count().ToString());

    [Theory]
    [InlineData("aliases")]
    [InlineData("tags")]
    public void Item1_every_generated_value_reads_back_exactly_under_an_independent_yaml_parser(string key)
    {
        var failures = new List<string>();
        foreach (var (formTemplate, old) in Forms)
            foreach (var value in Values())
            {
                var text = Person(key, formTemplate.Replace("{K}", key, StringComparison.Ordinal));
                var patch = new PersonPatch();
                (key == "aliases" ? patch.AliasesAdd : patch.TagsAdd).Add(value);
                string next;
                try { next = PersonFiles.Patch(text, patch, "2026-12-02").text; }
                catch (V2Exception) { failures.Add($"refused [{Show(value)}] in {Show(formTemplate)}"); continue; }
                try
                {
                    var oracle = OracleList(next, key);
                    var expected = old.Append(value).ToList();
                    if (!expected.SequenceEqual(oracle)) { failures.Add($"[{Show(value)}] in {Show(formTemplate)} read as {Show(string.Join("|", oracle))}"); continue; }
                    // the service's own reader agrees, and a later edit of the same key is not refused
                    var own = key == "aliases" ? PersonFiles.Parse("qux", next)!.Aliases : PersonFiles.Parse("qux", next)!.Tags!;
                    if (!expected.SequenceEqual(own)) { failures.Add($"own reader: [{Show(value)}] in {Show(formTemplate)}"); continue; }
                    var again = new PersonPatch();
                    (key == "aliases" ? again.AliasesAdd : again.TagsAdd).Add("Zed Zed");
                    var after2 = PersonFiles.Patch(next, again, "2026-12-03").text;
                    if (!expected.Append("Zed Zed").SequenceEqual(OracleList(after2, key))) failures.Add($"second edit: [{Show(value)}] in {Show(formTemplate)}");
                    // every other frontmatter line is untouched
                    var a = FrontMatter.ParseLenient(text)!.Lines.Where(l => !KeyLine(l, key, formTemplate)).Where(l => !l.StartsWith("updated:", StringComparison.Ordinal));
                    var b = FrontMatter.ParseLenient(next)!.Lines.Where(l => !KeyLine(l, key, formTemplate, value)).Where(l => !l.StartsWith("updated:", StringComparison.Ordinal));
                    if (!a.SequenceEqual(b)) failures.Add($"other lines changed: [{Show(value)}] in {Show(formTemplate)}");
                }
                catch (Exception e) when (e is YamlException or Xunit.Sdk.XunitException or InvalidOperationException or ArgumentException or V2Exception)
                {
                    failures.Add($"[{Show(value)}] in {Show(formTemplate)} is not valid YAML or reads wrongly: {e.Message.Split('\n')[0]}");
                }
            }
        Assert.True(failures.Count == 0, $"{failures.Count} failures, first:\n" + string.Join("\n", failures.Take(12)));
    }

    private static bool KeyLine(string line, string key, string formTemplate, string? added = null)
    {
        if (line.StartsWith(key + ":", StringComparison.Ordinal)) return true;
        var own = formTemplate.Replace("{K}", key, StringComparison.Ordinal).Split('\n');
        return own.Contains(line) || (added is not null && line.StartsWith("  - ", StringComparison.Ordinal)) || (added is not null && line.StartsWith("- ", StringComparison.Ordinal));
    }

    private static string Show(string s) => s.Length > 40 ? s[..40] + "...(" + s.Length + ")" : JsonSerializer.Serialize(s);

    [Theory]
    [InlineData("a}b")]
    [InlineData("a{b")]
    [InlineData("a\u2028b")]
    public void Item1_minimal_reviewer_inputs_for_aliases_and_tags(string value)
    {
        foreach (var form in new[] { "aliases: [Old One]\n", "aliases: []\n", "", "aliases:\n  - Old One\n", "aliases:\n" })
        {
            var patch = new PersonPatch();
            patch.AliasesAdd.Add(value);
            patch.TagsAdd.Add(value);
            var next = PersonFiles.Patch(Person("aliases", form), patch, "2026-12-02").text;
            Assert.Contains(value, OracleList(next, "aliases"));
            Assert.Contains(value, OracleList(next, "tags"));
        }
    }

    [Fact]
    public void Item1_the_safe_plain_set_is_positive_and_context_aware()
    {
        Assert.True(FrontMatter.IsSafePlain("Anna R.", flow: true));
        Assert.True(FrontMatter.IsSafePlain("O'Neil", flow: true));
        Assert.True(FrontMatter.IsSafePlain("https://x.y/z", flow: false));
        Assert.False(FrontMatter.IsSafePlain("https://x.y/z", flow: true)); // ':' is inert only in block context
        Assert.False(FrontMatter.IsSafePlain("a}b", flow: false));
        Assert.False(FrontMatter.IsSafePlain("a}b", flow: true));
        Assert.False(FrontMatter.IsSafePlain("2026-12-01", flow: false));
        Assert.False(FrontMatter.IsSafePlain("null", flow: true));
        Assert.False(FrontMatter.IsSafePlain("a\u2028b", flow: false));
        Assert.False(FrontMatter.IsSafePlain("a ", flow: false));
    }

    [Fact]
    public void Item1_a_value_that_cannot_be_written_is_refused_with_400_naming_the_key_and_writes_nothing()
    {
        var text = Person("aliases", "aliases: [Old One]\n");
        var patch = new PersonPatch();
        patch.AliasesAdd.Add("bad\ud800value");
        var ex = Assert.Throws<V2Exception>(() => PersonFiles.Patch(text, patch, "2026-12-02"));
        Assert.Equal(400, ex.Status);
        Assert.Equal("invalid_field", ex.Code);
        Assert.Equal("aliases", ex.Details![0]!["path"]!.GetValue<string>());
        Assert.Contains("\"Dec", FrontMatter.FormatScalar("Dec: 1"));
    }

    [Fact]
    public async Task Item1_through_the_upsert_route_the_reviewer_input_keeps_the_file_valid_yaml()
    {
        var repo = V2Fixtures.Store();
        var svc = new PeopleService(V2Fixtures.Env(repo));
        var body = JsonDocument.Parse(new JsonObject { ["slug"] = "marta-rinaldi", ["aliases_add"] = new JsonArray("a}b", "x{y"), ["tags_add"] = new JsonArray("t}1"), ["logged_by"] = "claude", ["confirm"] = true }.ToJsonString()).RootElement;
        await svc.UpsertAsync(body, default);
        var text = repo.Text("map/people/marta-rinaldi.md")!;
        Assert.Contains("a}b", OracleList(text, "aliases"));
        Assert.Contains("x{y", OracleList(text, "aliases"));
        Assert.Contains("t}1", OracleList(text, "tags"));
        // and the file is still editable
        await svc.UpsertAsync(JsonDocument.Parse("""{"slug":"marta-rinaldi","aliases_add":["Third"],"logged_by":"claude","confirm":true}""").RootElement, default);
        Assert.Contains("Third", OracleList(repo.Text("map/people/marta-rinaldi.md")!, "aliases"));
    }

    // ── item 2: keys as a YAML parser sees them ─────────────────────────────────────────────────────────

    private static string PersonWith(string extraFrontmatter) =>
        "---\ntype: person\nname: Qux Name\n" + extraFrontmatter + "org: ACME\nlast_seen: 2026-11-01\nupdated: 2026-11-02\n---\n\n# Qux\n";

    public static IEnumerable<object[]> OddKeyFiles() =>
    [
        ["aliases : [a]\n", "aliases"],
        ["\"aliases\": [a]\n", "aliases"],
        ["'aliases': [a]\n", "aliases"],
        ["aliases:[a]\n", "aliases"],
        ["aliases: [a]\naliases: [b]\n", "aliases"],
        ["aliases:\n  - a\naliases: [b]\n", "aliases"],
        ["aliases: [a]\n\ttags: x\n", "aliases"],
        ["aliases:\n\t- a\n", "aliases"],
        ["? aliases\n: [a]\n", "aliases"],
    ];

    [Theory]
    [MemberData(nameof(OddKeyFiles))]
    public void Item2_a_patch_of_a_key_a_yaml_parser_reads_differently_is_refused_with_the_key_named(string frontmatter, string key)
    {
        var text = PersonWith(frontmatter);
        var patch = new PersonPatch();
        patch.AliasesAdd.Add("Annie");
        var ex = Assert.Throws<V2Exception>(() => PersonFiles.Patch(text, patch, "2026-12-02"));
        Assert.Equal(400, ex.Status);
        Assert.Equal("invalid_field", ex.Code);
        Assert.Equal(key, ex.Details![0]!["path"]!.GetValue<string>());
        // reads do not return a partial list: the file is unreadable (counted), not half-read
        Assert.Null(PersonFiles.Parse("qux", text));
    }

    [Fact]
    public void Item2_a_duplicate_of_a_patched_scalar_key_and_tab_indentation_elsewhere_are_refused_too()
    {
        var dup = PersonWith("aliases: [a]\n").Replace("org: ACME\n", "org: ACME\norg: Other\n", StringComparison.Ordinal);
        var p1 = new PersonPatch { Org = "NewCo" };
        Assert.Equal("org", Assert.Throws<V2Exception>(() => PersonFiles.Patch(dup, p1, "2026-12-02")).Details![0]!["path"]!.GetValue<string>());
        // patching a key that is not duplicated is still fine, but the file is not readable as a person
        var p2 = new PersonPatch();
        p2.AliasesAdd.Add("Annie");
        var ok = PersonFiles.Patch(dup, p2, "2026-12-02").text;
        Assert.Contains("aliases: [a, Annie]", ok);
        Assert.Null(PersonFiles.Parse("qux", dup));
        // updated twice: any patch that writes `updated` is refused
        var dupUpdated = PersonWith("aliases: [a]\n").Replace("updated: 2026-11-02\n", "updated: 2026-11-02\nupdated: 2026-11-03\n", StringComparison.Ordinal);
        Assert.Equal("updated", Assert.Throws<V2Exception>(() => PersonFiles.Patch(dupUpdated, p2, "2026-12-02")).Details![0]!["path"]!.GetValue<string>());
        // tab indentation anywhere in the frontmatter
        var tab = PersonWith("aliases: [a]\n").Replace("org: ACME\n", "org: ACME\n\tnote: x\n", StringComparison.Ordinal);
        Assert.Throws<V2Exception>(() => PersonFiles.Patch(tab, p2, "2026-12-02"));
        Assert.Null(PersonFiles.Parse("qux", tab));
    }

    [Fact]
    public void Item2_a_plain_unrefused_file_is_unaffected_and_a_noop_patch_never_refuses()
    {
        var text = PersonWith("aliases : [a]\n");
        Assert.Equal(text, PersonFiles.Patch(text, new PersonPatch(), "2026-12-02").text);
        Assert.NotNull(PersonFiles.Parse("qux", PersonWith("aliases: [a]\n")));
    }

    [Fact]
    public async Task Item2_such_files_are_counted_as_unreadable_with_one_content_free_warning()
    {
        var repo = V2Fixtures.Store();
        repo.Seed("map/people/odd-one.md", PersonWith("aliases : [a]\n"));
        repo.Seed("map/people/odd-two.md", PersonWith("aliases: [a]\naliases: [b]\n"));
        var log = new List<(LogLevel, string)>();
        var env = new V2Env(repo, new FixedV2Clock(V2Fixtures.Clock), new ListLogger(log));
        var snap = await env.People.LoadAsync(default);
        Assert.Equal(2, snap.Unreadable);
        Assert.False(snap.Exists("odd-one"));
        var warn = Assert.Single(log);
        Assert.Equal(LogLevel.Warning, warn.Item1);
        Assert.DoesNotContain("odd", warn.Item2);
    }

    private sealed class ListLogger(List<(LogLevel, string)> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            sink.Add((logLevel, formatter(state, exception)));
    }

    // ── item 3: a commit plans every write before it performs one ───────────────────────────────────────

    private static string Mixed(string text) => text.Replace("name: ", "name: ", StringComparison.Ordinal).Replace("\ntype: person\n", "\r\ntype: person\n", StringComparison.Ordinal);

    [Fact]
    public async Task Item3_a_participant_file_that_cannot_be_patched_refuses_the_whole_commit_before_any_write()
    {
        var repo = V2Fixtures.Store();
        var paolo = repo.Text("map/people/paolo-bianchi.md")!;
        var broken = Mixed(paolo);
        Assert.NotEqual(paolo, broken);
        repo.Seed("map/people/paolo-bianchi.md", broken);
        var before = repo.Paths().ToDictionary(p => p, p => repo.Text(p), StringComparer.Ordinal);

        var ex = await Assert.ThrowsAsync<V2Exception>(() => new TranscriptService(V2Fixtures.Env(repo)).CommitAsync(V2Fixtures.Element("commit.request.json"), default));

        Assert.Equal(400, ex.Status);
        Assert.Equal("invalid_field", ex.Code);
        Assert.Equal("participants[1]", ex.Details![0]!["path"]!.GetValue<string>());
        Assert.Contains("paolo-bianchi", ex.Details![0]!["problem"]!.GetValue<string>());
        Assert.Empty(repo.Writes);
        Assert.Equal(before.Keys.OrderBy(k => k), repo.Paths().OrderBy(k => k));
        foreach (var (k, v) in before) Assert.Equal(v, repo.Text(k));

        // the operator fixes the file by hand; the very same request then commits completely
        repo.Seed("map/people/paolo-bianchi.md", paolo);
        var ok = await new TranscriptService(V2Fixtures.Env(repo)).CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        Assert.Equal("committed", ok["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Item3_a_refused_alias_target_also_refuses_before_any_write_and_the_first_participant_is_untouched()
    {
        var repo = V2Fixtures.Store();
        repo.Seed("map/people/marta-rinaldi.md", repo.Text("map/people/marta-rinaldi.md")!.Replace("last_seen:", "last_seen :", StringComparison.Ordinal));
        var req = V2Fixtures.Json("commit.request.json").AsObject();
        var ex = await Assert.ThrowsAsync<V2Exception>(() => new TranscriptService(V2Fixtures.Env(repo)).CommitAsync(JsonDocument.Parse(req.ToJsonString()).RootElement, default));
        Assert.Equal("participants[0]", ex.Details![0]!["path"]!.GetValue<string>());
        Assert.Empty(repo.Writes);
    }
}

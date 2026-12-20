using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net;
using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cervello.Enrichment.Tests.V2;

/// <summary>Regression tests for the review findings of PR 211 (B1 downgrade, B3 list keys, F1 unreadable files, F2 listing, F3 cold cache).</summary>
public sealed class V2ReviewFixTests
{
    private static JsonElement J(JsonNode n) => JsonDocument.Parse(n.ToJsonString()).RootElement;
    private static TranscriptService Svc(InMemoryRepoFiles repo) => new(V2Fixtures.Env(repo));

    private static Dictionary<string, string> Snapshot(InMemoryRepoFiles repo) =>
        repo.Paths().ToDictionary(p => p, p => repo.Text(p)!, StringComparer.Ordinal);

    /// <summary>The needs_review request of the review repro: same id and raw_sha256, participants empty.</summary>
    private static JsonElement NoneEmpty()
    {
        var o = V2Fixtures.Json("commit.none.request.json").AsObject();
        o["participants"] = new JsonArray();
        o["attributed_md"] = o["attributed_md"]!.GetValue<string>().Replace("participants: [marta-rinaldi, paolo-bianchi]", "participants: []", StringComparison.Ordinal);
        return J(o);
    }

    // ── B1: needs_review never touches attributed state ─────────────────────────────────────────

    [Fact]
    public async Task B1_needs_review_after_attributed_changes_nothing_at_all()
    {
        var repo = V2Fixtures.Store();
        var svc = Svc(repo);
        await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        var before = Snapshot(repo);
        var writes = repo.Writes.Count;

        var res = await svc.CommitAsync(NoneEmpty(), default);

        Assert.Equal("unchanged", res["status"]!.GetValue<string>());
        Assert.Equal("attributed", res["kept"]!.GetValue<string>());
        Assert.All(res["wrote"]!.AsArray(), w => Assert.Equal("unchanged", w!["action"]!.GetValue<string>()));
        Assert.All(res["events"]!.AsArray(), w => Assert.Equal("unchanged", w!["action"]!.GetValue<string>()));
        Assert.Equal(writes, repo.Writes.Count);
        var after = Snapshot(repo);
        Assert.Equal(before.Keys.OrderBy(k => k), after.Keys.OrderBy(k => k));
        foreach (var (k, v) in before) Assert.True(v == after[k], $"{k} changed");
        // the transcript event still carries the people and the title of the attributed commit
        var tl = after["map/timeline/2026-12.md"];
        Assert.Contains("marta-rinaldi", tl);
        Assert.DoesNotContain("speaker attribution still to do", tl);
        Assert.DoesNotContain("people: none", tl);
    }

    [Fact]
    public async Task B1_needs_review_then_attributed_upgrades_in_place_with_one_event()
    {
        var repo = V2Fixtures.Store();
        var svc = Svc(repo);
        await svc.CommitAsync(NoneEmpty(), default);
        var res = await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        Assert.Equal("committed", res["status"]!.GetValue<string>());
        Assert.Null(res["kept"]);
        var tl = TimelineFile.Parse(repo.Text("map/timeline/2026-12.md")!);
        Assert.Equal(1, tl.Count(e => e.Id == "ev_2026-12-01_0931_marta-paolo"));
        Assert.Equal(2, tl.Count);
        Assert.Contains("status: attributed", repo.Text("transcripts/2026/2026-12-01_0931_marta-paolo.md")!);
    }

    [Fact]
    public async Task B1_attributed_twice_is_unchanged_with_zero_writes()
    {
        var repo = V2Fixtures.Store();
        var svc = Svc(repo);
        await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        var writes = repo.Writes.Count;
        var res = await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        Assert.Equal("unchanged", res["status"]!.GetValue<string>());
        Assert.Null(res["kept"]);
        Assert.Equal(writes, repo.Writes.Count);
    }

    // ── B3: list keys are patched without damage, or refused ────────────────────────────────────

    private const string Body = "\n# Anna Rossi\n\n## Chi è\nAn old friend.\n\n## Da ricordare\n- one thing *(source: x)*\n";

    private static string Person(string aliasesBlock, string? tagsBlock = null, string eol = "\n") =>
        ("---\ntype: person\nname: Anna Rossi\n" + aliasesBlock + "org: ACME\n" + (tagsBlock ?? "tags: []\n") + "voice: none\nlast_seen: 2026-11-01\nupdated: 2026-11-02\n---\n" + Body)
        .Replace("\n", eol, StringComparison.Ordinal);

    /// <summary>(aliases text, the lines that make up the key, the aliases it reads as).</summary>
    public static IEnumerable<object[]> SafeAliasForms() =>
    [
        ["aliases: [Anna R., A. Rossi]\n", new[] { "Anna R.", "A. Rossi" }],
        ["aliases: [\"Anna R.\", 'A. Rossi']\n", new[] { "Anna R.", "A. Rossi" }],
        ["aliases: [Anna R.] # inline comment\n", new[] { "Anna R." }],
        ["aliases: [] # inline comment\n", Array.Empty<string>()],
        ["aliases: []\n", Array.Empty<string>()],
        ["aliases: [ ]\n", Array.Empty<string>()],
        ["aliases: [Anna R.,]\n", new[] { "Anna R." }],
        ["aliases:\n  - Anna R.\n  - A. Rossi\n", new[] { "Anna R.", "A. Rossi" }],
        ["aliases:\n- Anna R.\n- A. Rossi\n", new[] { "Anna R.", "A. Rossi" }],
        ["aliases: # the list\n    - \"Anna R.\" # nickname\n    # a comment line\n    - A. Rossi\n", new[] { "Anna R.", "A. Rossi" }],
        ["aliases:\n", Array.Empty<string>()],
        ["aliases: # none yet\n", Array.Empty<string>()],
        ["", Array.Empty<string>()],
    ];

    private static List<string> Rest(string text, Func<string, bool> isKeyLine)
    {
        var fm = FrontMatter.ParseLenient(text)!;
        return fm.Lines.Where(l => !isKeyLine(l) && !l.StartsWith("updated:", StringComparison.Ordinal)).ToList();
    }

    [Theory]
    [MemberData(nameof(SafeAliasForms))]
    public void B3_adding_an_alias_keeps_every_other_byte_and_every_existing_alias(string aliasesBlock, string[] expectedOld)
    {
        var text = Person(aliasesBlock);
        Assert.Equal(expectedOld, PersonFiles.Parse("anna-rossi", text)!.Aliases);

        var patch = new PersonPatch();
        patch.AliasesAdd.Add("Annie");
        var (next, changes) = PersonFiles.Patch(text, patch, "2026-12-02");

        Assert.Contains(changes, c => c.Field == "aliases");
        var after = PersonFiles.Parse("anna-rossi", next)!;
        Assert.Equal(expectedOld.Append("Annie").OrderBy(x => x, StringComparer.Ordinal), after.Aliases.OrderBy(x => x, StringComparer.Ordinal));
        // every frontmatter line that is not part of the aliases key (its line and its dash / comment lines) is identical
        var keyLines = new HashSet<string>(aliasesBlock.Split('\n').Where(l => l.Length > 0), StringComparer.Ordinal);
        Assert.Equal(Rest(text, keyLines.Contains), Rest(next, l => keyLines.Contains(l) || l.StartsWith("aliases:", StringComparison.Ordinal) || l.Contains("Annie", StringComparison.Ordinal)));
        Assert.Equal(FrontMatter.ParseLenient(text)!.Rest, FrontMatter.ParseLenient(next)!.Rest);
        // and the existing items are still textually there
        foreach (var line in aliasesBlock.Split('\n').Where(l => l.TrimStart().StartsWith("-", StringComparison.Ordinal))) Assert.Contains(line + "\n", next);
    }

    [Fact]
    public void B3_repro_a_block_list_gains_a_dash_line_and_loses_nothing()
    {
        var text = Person("aliases:\n  - Anna R.\n  - A. Rossi\n");
        var patch = new PersonPatch();
        patch.AliasesAdd.Add("Annie");
        var (next, _) = PersonFiles.Patch(text, patch, "2026-12-02");
        Assert.Contains("aliases:\n  - Anna R.\n  - A. Rossi\n  - Annie\norg: ACME\n", next);
    }

    [Fact]
    public void B3_repro_b_an_inline_comment_stays_a_comment()
    {
        var text = Person("aliases: [] # inline comment\n");
        var patch = new PersonPatch();
        patch.AliasesAdd.Add("Annie");
        var (next, _) = PersonFiles.Patch(text, patch, "2026-12-02");
        Assert.Contains("aliases: [Annie] # inline comment\n", next);
        Assert.DoesNotContain("\"[] # inline\"", next);
    }

    [Theory]
    [InlineData("aliases: [Anna R.,\n  A. Rossi]\n")]
    [InlineData("aliases: &al [Anna R.]\n")]
    [InlineData("aliases: *al\n")]
    [InlineData("aliases: Anna R.\n")]
    [InlineData("aliases: |\n  Anna R.\n")]
    [InlineData("aliases:\n  - [Anna R., x]\n")]
    [InlineData("aliases:\n  - nick: Annie\n")]
    [InlineData("aliases:\n  - Anna R.\n    continued\n")]
    [InlineData("aliases: [[Anna], b]\n")]
    [InlineData("aliases: [{a: b}]\n")]
    public void B3_any_other_form_is_refused_with_400_invalid_field_naming_the_key(string aliasesBlock)
    {
        var text = Person(aliasesBlock);
        var patch = new PersonPatch();
        patch.AliasesAdd.Add("Annie");
        var ex = Assert.Throws<V2Exception>(() => PersonFiles.Patch(text, patch, "2026-12-02"));
        Assert.Equal(400, ex.Status);
        Assert.Equal("invalid_field", ex.Code);
        Assert.Equal("aliases", ex.Details![0]!["path"]!.GetValue<string>());
        Assert.DoesNotContain("Annie", ex.Note);
    }

    [Fact]
    public void B3_a_refused_patch_through_the_service_writes_nothing()
    {
        var repo = V2Fixtures.Store();
        var original = Person("aliases: [Anna R.,\n  A. Rossi]\n");
        repo.Seed("map/people/anna-rossi.md", original);
        var writes = repo.Writes.Count;
        var svc = new PeopleService(V2Fixtures.Env(repo));
        var body = J(new JsonObject { ["slug"] = "anna-rossi", ["aliases_add"] = new JsonArray("Annie"), ["logged_by"] = "claude" });
        var ex = Assert.ThrowsAsync<V2Exception>(() => svc.UpsertAsync(body, default)).GetAwaiter().GetResult();
        Assert.Equal("invalid_field", ex.Code);
        Assert.Equal(writes, repo.Writes.Count);
        Assert.Equal(original, repo.Text("map/people/anna-rossi.md"));
    }

    [Fact]
    public void B3_reading_a_multi_line_flow_list_returns_every_item()
    {
        var text = Person("aliases: [Anna R.,\n  A. Rossi] # all of them\n");
        Assert.Equal(["Anna R.", "A. Rossi"], PersonFiles.Parse("anna-rossi", text)!.Aliases);
    }

    [Theory]
    [InlineData("tags:\n  - friend\n  - client\n", new[] { "friend", "client", "vip" })]
    [InlineData("tags: [friend] # who\n", new[] { "friend", "vip" })]
    [InlineData("tags: []\n", new[] { "vip" })]
    public void B3_tags_follow_the_same_rules(string tagsBlock, string[] expected)
    {
        var text = Person("aliases: []\n", tagsBlock);
        var patch = new PersonPatch();
        patch.TagsAdd.Add("vip");
        var (next, _) = PersonFiles.Patch(text, patch, "2026-12-02");
        Assert.Equal(expected, PersonFiles.Parse("anna-rossi", next)!.Tags);
        Assert.Equal(FrontMatter.ParseLenient(text)!.Rest, FrontMatter.ParseLenient(next)!.Rest);
    }

    [Fact]
    public void B3_tags_in_an_unsupported_form_are_refused()
    {
        var text = Person("aliases: []\n", "tags: &t [a]\n");
        var patch = new PersonPatch();
        patch.TagsAdd.Add("vip");
        var ex = Assert.Throws<V2Exception>(() => PersonFiles.Patch(text, patch, "2026-12-02"));
        Assert.Equal("tags", ex.Details![0]!["path"]!.GetValue<string>());
    }

    [Fact]
    public async Task B3_a_commit_whose_alias_cannot_be_written_fails_before_writing_anything()
    {
        var repo = V2Fixtures.Store();
        var marta = repo.Text("map/people/marta-rinaldi.md")!;
        var broken = marta.Replace("aliases:", "aliases: &a", StringComparison.Ordinal);
        Assert.NotEqual(marta, broken);
        repo.Seed("map/people/marta-rinaldi.md", broken);
        var req = V2Fixtures.Json("commit.request.json").AsObject();
        req["aliases"] = new JsonArray(new JsonObject { ["slug"] = "marta-rinaldi", ["alias"] = "Martina" });
        var ex = await Assert.ThrowsAsync<V2Exception>(() => Svc(repo).CommitAsync(J(req), default));
        Assert.Equal("invalid_field", ex.Code);
        Assert.Empty(repo.Writes);
    }

    // ── F1: person files that are not plain LF are read, kept in style when patched, never silently dropped ──

    [Fact]
    public void F1_crlf_bom_and_fence_blanks_are_read()
    {
        var plain = Person("aliases: [Anna R.]\n");
        foreach (var variant in new[]
        {
            plain.Replace("\n", "\r\n", StringComparison.Ordinal),
            "\uFEFF" + plain,
            "\uFEFF" + plain.Replace("\n", "\r\n", StringComparison.Ordinal),
            plain.Replace("\n---\n", "\n---   \n", StringComparison.Ordinal),
        })
        {
            var rec = PersonFiles.Parse("anna-rossi", variant);
            Assert.NotNull(rec);
            Assert.Equal("Anna Rossi", rec!.Name);
            Assert.Equal(["Anna R."], rec.Aliases);
            Assert.Equal("2026-11-01", rec.LastSeen);
        }
    }

    [Fact]
    public void F1_a_patch_of_a_crlf_bom_file_keeps_the_line_endings_the_bom_and_the_body()
    {
        var crlf = "\uFEFF" + Person("aliases:\n  - Anna R.\n", eol: "\r\n");
        var patch = new PersonPatch { LastSeen = "2026-12-01", Note = "likes tea", NoteSource = "transcript x" };
        patch.AliasesAdd.Add("Annie");
        var (next, changes) = PersonFiles.Patch(crlf, patch, "2026-12-02");
        Assert.NotEmpty(changes);
        Assert.StartsWith("\uFEFF---\r\n", next);
        Assert.DoesNotContain("\n", next.Replace("\r\n", "", StringComparison.Ordinal));   // no bare LF anywhere
        Assert.Contains("  - Annie\r\n", next);
        Assert.Contains("- likes tea *(source: transcript x)*\r\n", next);
        Assert.Contains("An old friend.\r\n", next);
    }

    [Fact]
    public void F1_a_file_with_mixed_line_endings_is_refused_for_a_patch_and_untouched()
    {
        var mixed = Person("aliases: []\n").Replace("name: Anna Rossi\n", "name: Anna Rossi\r\n", StringComparison.Ordinal);
        var patch = new PersonPatch { LastSeen = "2026-12-01" };
        var ex = Assert.Throws<V2Exception>(() => PersonFiles.Patch(mixed, patch, "2026-12-02"));
        Assert.Equal("invalid_field", ex.Code);
        // reading still works, and a no-op patch returns the very same text
        Assert.NotNull(PersonFiles.Parse("anna-rossi", mixed));
        Assert.Equal(mixed, PersonFiles.Patch(mixed, new PersonPatch(), "2026-12-02").text);
    }

    [Fact]
    public async Task F1_resolve_reads_a_crlf_person_and_the_unreadable_ones_are_counted_in_one_content_free_warning()
    {
        var repo = V2Fixtures.Store();
        repo.Seed("map/people/crlf-person.md", Person("aliases: [Crlf Alias]\n", eol: "\r\n").Replace("Anna Rossi", "Carla Crlf", StringComparison.Ordinal));
        repo.Seed("map/people/broken-one.md", "no frontmatter at all, SECRETNAME");
        repo.Seed("map/people/broken-two.md", "---\nname:\n---\n");
        var log = new ListLogger();
        var env = new V2Env(repo, new FixedV2Clock(V2Fixtures.Clock), log);
        var snap = await env.People.LoadAsync(default);
        Assert.True(snap.Exists("crlf-person"));
        Assert.False(snap.Exists("broken-one"));
        Assert.Equal(2, snap.Unreadable);
        var warn = Assert.Single(log.Messages);
        Assert.Equal(LogLevel.Warning, warn.level);
        Assert.Contains("2", warn.text);
        Assert.DoesNotContain("broken", warn.text);
        Assert.DoesNotContain("SECRETNAME", warn.text);
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel level, string text)> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add((logLevel, formatter(state, exception)));
    }

    // ── F2: the directory listing is complete or fails loudly ───────────────────────────────────

    private static EnrichmentConfig Cfg() => EnrichmentConfig.From(new Dictionary<string, string?>
    {
        ["CERVELLO_FORGEJO_REPO"] = "owner/cervello-map",
        ["CERVELLO_FORGEJO_BASE_BRANCH"] = "main",
    });

    private static ForgejoRepoFiles Adapter(StubHttpMessageHandler h) =>
        new(new HttpClient(h) { BaseAddress = new Uri("https://forgejo.test") }, new StaticBearerProvider("fp"), Cfg());

    private static HttpResponseMessage PageOf(int total, int pageSize, int page, bool announceTotal = true, bool announceNext = true)
    {
        var from = (page - 1) * pageSize;
        var to = System.Math.Min(total, from + pageSize);
        var items = string.Join(",", Enumerable.Range(from, System.Math.Max(0, to - from))
            .Select(i => $$"""{"name":"p{{i:D4}}.md","path":"map/people/p{{i:D4}}.md","sha":"s{{i}}","type":"file"}"""));
        var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[" + items + "]", Encoding.UTF8, "application/json") };
        if (announceTotal) res.Headers.TryAddWithoutValidation("X-Total-Count", total.ToString());
        if (announceNext && to < total) res.Headers.TryAddWithoutValidation("Link", "<https://forgejo.test/x?page=" + (page + 1) + ">; rel=\"next\"");
        return res;
    }

    private static int PageNo(HttpRequestMessage r)
    {
        var q = System.Web.HttpUtility.ParseQueryString(r.RequestUri!.Query);
        return q["page"] is { } p ? int.Parse(p) : 1;
    }

    [Fact]
    public async Task F2_a_paged_listing_of_2000_people_is_read_completely_in_order()
    {
        var h = StubHttpMessageHandler.Custom((r, _) => PageOf(2000, 50, PageNo(r)));
        var list = await Adapter(h).ListAsync("map/people", default);
        Assert.Equal(2000, list.Count);
        Assert.Equal(Enumerable.Range(0, 2000).Select(i => $"p{i:D4}.md"), list.Select(e => e.Name));
        Assert.Equal(40, h.Requests.Count);
        Assert.Equal("2", System.Web.HttpUtility.ParseQueryString(h.Requests[1].Uri!.Query)["page"]);
        Assert.Null(System.Web.HttpUtility.ParseQueryString(h.Requests[0].Uri!.Query)["page"]);
    }

    [Fact]
    public async Task F2_an_announced_total_larger_than_what_arrived_fails_loudly()
    {
        // 1000 of 2000 entries and no Link header: a silent partial listing would be wrong
        var h = StubHttpMessageHandler.Custom((r, _) => PageOf(2000, 1000, 1, announceNext: false));
        var svc = new PeopleStore(Adapter(h));
        var ex = await Assert.ThrowsAsync<V2Exception>(() => svc.LoadAsync(default));
        Assert.Equal(502, ex.Status);
        Assert.Equal("git_unavailable", ex.Code);
    }

    [Fact]
    public async Task F2_a_server_that_ignores_page_cannot_loop_forever()
    {
        var h = StubHttpMessageHandler.Custom((r, _) => PageOf(100, 50, 1)); // always page 1, always "next"
        await Assert.ThrowsAsync<RepoUnavailableException>(() => Adapter(h).ListAsync("map/people", default));
        Assert.True(h.Requests.Count <= 3);
    }

    [Fact]
    public async Task F2_an_unpaged_listing_without_signals_is_taken_as_it_is()
    {
        var h = StubHttpMessageHandler.Custom((r, _) => PageOf(766, 766, 1, announceTotal: false, announceNext: false));
        Assert.Equal(766, (await Adapter(h).ListAsync("map/people", default)).Count);
        Assert.Single(h.Requests);
    }

    // ── F3: the cold cache is read with bounded parallelism ─────────────────────────────────────

    private sealed class GateRepo(IRepoFiles inner) : IRepoFiles
    {
        private int _now;
        public int Max { get; private set; }
        public int Reads { get; private set; }
        public Task<IReadOnlyList<RepoEntry>> ListAsync(string dir, CancellationToken ct) => inner.ListAsync(dir, ct);
        public async Task<RepoFile?> ReadAsync(string path, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref _now);
            lock (this) { Reads++; if (n > Max) Max = n; }
            try { await Task.Delay(15, ct); return await inner.ReadAsync(path, ct); }
            finally { Interlocked.Decrement(ref _now); }
        }
        public Task<RepoWriteResult> WriteAsync(string path, byte[] bytes, string? expectedSha, string message, CancellationToken ct) => inner.WriteAsync(path, bytes, expectedSha, message, ct);
    }

    [Fact]
    public async Task F3_reading_many_person_files_is_parallel_but_bounded_and_deterministic()
    {
        var mem = new InMemoryRepoFiles();
        for (var i = 0; i < 60; i++)
            mem.Seed($"map/people/p{i:D3}.md", $"---\ntype: person\nname: Person {i:D3}\naliases: []\nupdated: 2026-11-02\n---\n\n# x\n");
        var gate = new GateRepo(mem);
        var snap = await new PeopleStore(gate).LoadAsync(default);
        Assert.Equal(60, gate.Reads);
        Assert.InRange(gate.Max, 2, PeopleStore.MaxParallelReads);
        Assert.Equal(8, PeopleStore.MaxParallelReads);
        Assert.Equal(Enumerable.Range(0, 60).Select(i => $"p{i:D3}"), snap.People.Select(p => p.Slug));
        // NamesAsync shares the bound
        var gate2 = new GateRepo(mem);
        var names = await new PeopleStore(gate2).NamesAsync(Enumerable.Range(0, 60).Select(i => $"p{i:D3}"), default);
        Assert.Equal(60, names.Count);
        Assert.InRange(gate2.Max, 2, PeopleStore.MaxParallelReads);
    }
}

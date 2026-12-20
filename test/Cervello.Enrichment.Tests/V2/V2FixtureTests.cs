using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Xunit;

namespace Cervello.Enrichment.Tests.V2;

/// <summary>
/// The normative fixtures of the Cervello v2 contract (section 9), asserted against the services over the
/// in-memory repository: 22 title-parser cases, 20 resolve cases, open / reopen / render (both modes) /
/// commit responses and the repository states <c>expected/</c> and <c>expected.none/</c>, byte for byte.
/// </summary>
public sealed class V2FixtureTests
{
    // ── integrity of the copied fixtures ────────────────────────────────────────────────────────

    public static IEnumerable<object[]> FixtureFiles() =>
        V2Fixtures.Text("SHA256SUMS").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => new object[] { l[66..].Trim(), l[..64] });

    [Theory]
    [MemberData(nameof(FixtureFiles))]
    public void Fixture_file_matches_the_checksum_of_the_contract(string rel, string sha)
    {
        var actual = Convert.ToHexString(SHA256.HashData(V2Fixtures.Bytes(rel))).ToLowerInvariant();
        Assert.Equal(sha, actual);
    }

    [Fact]
    public void Every_fixture_file_is_listed_in_the_checksum_file()
    {
        var listed = FixtureFiles().Select(o => (string)o[0]).Append("SHA256SUMS").OrderBy(x => x, StringComparer.Ordinal).ToList();
        var onDisk = Directory.GetFiles(V2Fixtures.Dir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(V2Fixtures.Dir, f).Replace('\\', '/')).OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(onDisk, listed);
    }

    // ── 22 title-parser cases (3.7) ─────────────────────────────────────────────────────────────

    public static IEnumerable<object[]> TitleCases() =>
        Enumerable.Range(0, V2Fixtures.Json("title-parser-cases.json")["cases"]!.AsArray().Count).Select(i => new object[] { i });

    [Fact]
    public void There_are_22_title_parser_cases() =>
        Assert.Equal(22, V2Fixtures.Json("title-parser-cases.json")["cases"]!.AsArray().Count);

    [Theory]
    [MemberData(nameof(TitleCases))]
    public async Task Title_parser_case(int index)
    {
        var c = V2Fixtures.Json("title-parser-cases.json")["cases"]![index]!;
        var stem = c["stem"]!.GetValue<string>();
        var mtime = c["mtime"]!.GetValue<string>();
        var exp = c["expected"]!;

        // the pure parser: recorded_at, matched, year source, tokens, ignored tokens
        var parsed = TitleParser.Parse(stem, DateTimeOffset.Parse(mtime, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(exp["matched"]!.GetValue<bool>(), parsed.Matched);
        Assert.Equal(exp["recorded_at"]!.GetValue<string>(), ZurichTime.Minute(parsed.RecordedAt));
        Assert.Equal(exp["year_source"]!.GetValue<string>(), parsed.YearSource);
        Assert.Equal(exp["tokens"]!.AsArray().Select(n => n!.GetValue<string>()), parsed.Tokens);
        Assert.Equal(exp["ignored_tokens"]!.AsArray().Select(n => n!.GetValue<string>()), parsed.IgnoredTokens);
        Assert.Equal(exp["transcript_id"]!.GetValue<string>(), TranscriptIds.Build(parsed.RecordedAt, parsed.Tokens));

        // participants and unresolved units, through the open route logic against the fixture store
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.Store()));
        var req = new JsonObject { ["title"] = stem, ["mtime"] = mtime, ["text"] = "" };
        var res = await svc.OpenAsync(JsonDocument.Parse(req.ToJsonString()).RootElement, default);
        Assert.Equal(exp["transcript_id"]!.GetValue<string>(), res["transcript_id"]!.GetValue<string>());

        var parts = res["participants"]!.AsArray();
        var expParts = exp["participants"]!.AsArray();
        Assert.Equal(expParts.Count, parts.Count);
        for (var i = 0; i < parts.Count; i++)
        {
            Assert.Equal(expParts[i]!["token"]!.GetValue<string>(), parts[i]!["token"]!.GetValue<string>());
            Assert.Equal(expParts[i]!["slug"]!.GetValue<string>(), parts[i]!["slug"]!.GetValue<string>());
            Assert.Equal(decimal.Parse(expParts[i]!["confidence"]!.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture), decimal.Parse(parts[i]!["confidence"]!.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture));
        }
        var unres = res["unresolved"]!.AsArray();
        var expUnres = exp["unresolved"]!.AsArray();
        Assert.Equal(expUnres.Count, unres.Count);
        for (var i = 0; i < unres.Count; i++)
        {
            Assert.Equal(expUnres[i]!["token"]!.GetValue<string>(), unres[i]!["token"]!.GetValue<string>());
            Assert.Equal(expUnres[i]!["resolution"]!.GetValue<string>(), unres[i]!["resolution"]!.GetValue<string>());
            Assert.Equal(expUnres[i]!["candidates"]!.AsArray().Select(n => n!.GetValue<string>()),
                unres[i]!["candidates"]!.AsArray().Select(n => n!["slug"]!.GetValue<string>()));
        }
    }

    // ── 20 resolve cases (5.8) ──────────────────────────────────────────────────────────────────

    public static IEnumerable<object[]> ResolveCases() =>
        Enumerable.Range(0, V2Fixtures.Json("resolve-cases.json")["cases"]!.AsArray().Count).Select(i => new object[] { i });

    [Fact]
    public void There_are_20_resolve_cases() =>
        Assert.Equal(20, V2Fixtures.Json("resolve-cases.json")["cases"]!.AsArray().Count);

    [Theory]
    [MemberData(nameof(ResolveCases))]
    public async Task Resolve_case(int index)
    {
        var c = V2Fixtures.Json("resolve-cases.json")["cases"]![index]!;
        var svc = new PeopleService(V2Fixtures.Env(V2Fixtures.Store()));
        var actual = await svc.ResolveAsync(JsonDocument.Parse(c["request"]!.ToJsonString()).RootElement, default);
        JsonAssert.Equal(c["expected"], actual);
    }

    // ── open / reopen ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Open_response_is_the_fixture()
    {
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.Store()));
        var actual = await svc.OpenAsync(V2Fixtures.Element("open.request.json"), default);
        JsonAssert.Equal(V2Fixtures.Json("open.response.json"), actual);
    }

    [Fact]
    public void The_open_request_carries_the_fixture_title_and_raw_text()
    {
        var req = V2Fixtures.Json("open.request.json");
        Assert.Equal(V2Fixtures.Text("title.txt"), req["title"]!.GetValue<string>());
        Assert.Equal(V2Fixtures.Text("raw.txt"), req["text"]!.GetValue<string>());
        Assert.Equal(730, Encoding.UTF8.GetByteCount(V2Fixtures.Text("raw.txt")));
    }

    [Fact]
    public async Task Reopen_after_a_needs_review_commit_is_the_fixture()
    {
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.StoreAfterNoneCommit()));
        var actual = await svc.OpenAsync(V2Fixtures.Element("reopen.request.json"), default);
        JsonAssert.Equal(V2Fixtures.Json("reopen.response.json"), actual);
    }

    // ── render ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Render_decisions_response_attributed_text_and_sidecar_are_byte_exact()
    {
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.Store()));
        var actual = await svc.RenderAsync(V2Fixtures.Element("render.request.json"), default);
        var expected = V2Fixtures.Json("render.response.json");
        JsonAssert.Equal(expected, actual);
        Assert.Equal(V2Fixtures.Text("attributed.md"), actual["attributed_md"]!.GetValue<string>());
        Assert.Equal(V2Fixtures.Text("decisions.json"), actual["decisions_json"]!.GetValue<string>());
        Assert.Equal("6cc86d2adb23d338a6edd65a693aa23ec697d7029e87147ff887009abff06214", actual["attributed_sha256"]!.GetValue<string>());
    }

    [Fact]
    public async Task Render_none_response_and_attributed_text_are_byte_exact()
    {
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.Store()));
        var req = V2Fixtures.Json("render.request.json").AsObject();
        req["mode"] = "none";
        req.Remove("decisions");
        var actual = await svc.RenderAsync(JsonDocument.Parse(req.ToJsonString()).RootElement, default);
        JsonAssert.Equal(V2Fixtures.Json("render.none.response.json"), actual);
        Assert.Equal(V2Fixtures.Text("attributed.none.md"), actual["attributed_md"]!.GetValue<string>());
        Assert.Null(actual["decisions_json"]);
    }

    [Fact]
    public async Task Render_clean_of_a_written_attributed_file_is_byte_identical()
    {
        var svc = new TranscriptService(V2Fixtures.Env(V2Fixtures.Store()));
        var req = V2Fixtures.Json("render.request.json").AsObject();
        req["mode"] = "clean";
        req.Remove("decisions");
        req["clean_text"] = V2Fixtures.Text("attributed.md");
        var actual = await svc.RenderAsync(JsonDocument.Parse(req.ToJsonString()).RootElement, default);
        Assert.Equal(V2Fixtures.Text("attributed.md"), actual["attributed_md"]!.GetValue<string>());
        Assert.Equal("attributed", actual["transcript_status"]!.GetValue<string>());
        Assert.Null(actual["decisions_json"]);
    }

    [Fact]
    public async Task Render_is_pure_and_repeatable()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        var a = await svc.RenderAsync(V2Fixtures.Element("render.request.json"), default);
        var b = await svc.RenderAsync(V2Fixtures.Element("render.request.json"), default);
        Assert.Equal(a.ToJsonString(), b.ToJsonString());
        Assert.Empty(repo.Writes);
    }

    // ── commit ──────────────────────────────────────────────────────────────────────────────────

    private static readonly string[] ExpectedPaths =
    [
        "transcripts/2026/2026-12-01_0931_marta-paolo.md",
        "map/timeline/2026-12.md",
        "map/people/marta-rinaldi.md",
        "map/people/paolo-bianchi.md",
    ];

    [Fact]
    public async Task Commit_writes_exactly_the_expected_repository_state_in_order()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        var actual = await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);

        JsonAssert.Equal(V2Fixtures.Json("commit.response.json"), actual);
        Assert.Equal(ExpectedPaths, repo.Writes.Select(w => w.Path));
        foreach (var path in ExpectedPaths)
            Assert.Equal(V2Fixtures.Text("expected/" + path), repo.Text(path));
        Assert.Equal(V2Fixtures.Text("attributed.md"), repo.Text(ExpectedPaths[0]));
        // nothing else was touched
        Assert.Equal(V2Fixtures.Store().Paths().Concat([ExpectedPaths[0], ExpectedPaths[1]]).OrderBy(p => p, StringComparer.Ordinal),
            repo.Paths().OrderBy(p => p, StringComparer.Ordinal));
        Assert.All(repo.Writes, w => Assert.Equal("cervello v2: transcripts/commit 2026-12-01_0931_marta-paolo (claude)", w.Message));
    }

    [Fact]
    public async Task Commit_twice_is_unchanged_and_writes_nothing()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        var writes = repo.Writes.Count;
        var second = await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);

        Assert.Equal(writes, repo.Writes.Count);
        Assert.Equal("unchanged", second["status"]!.GetValue<string>());
        Assert.All(second["wrote"]!.AsArray(), w =>
        {
            Assert.Equal("unchanged", w!["action"]!.GetValue<string>());
            Assert.Null(w["commit"]);
        });
        Assert.All(second["events"]!.AsArray(), e => Assert.Equal("unchanged", e!["action"]!.GetValue<string>()));
        Assert.Null(second["kept"]);
    }

    [Fact]
    public async Task A_retry_with_a_later_clock_changes_nothing()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        var req = V2Fixtures.Json("commit.request.json").AsObject();
        req["logged_at"] = "2026-12-03T10:00";
        var again = await svc.CommitAsync(JsonDocument.Parse(req.ToJsonString()).RootElement, default);
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(V2Fixtures.Text("expected/map/timeline/2026-12.md"), repo.Text("map/timeline/2026-12.md"));
    }

    [Fact]
    public async Task Same_id_with_another_raw_hash_is_id_conflict_and_writes_nothing()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        var writes = repo.Writes.Count;

        var req = V2Fixtures.Json("commit.request.json").AsObject();
        var other = new string('a', 64);
        req["raw_sha256"] = other;
        req["attributed_md"] = V2Fixtures.Text("attributed.md").Replace("raw_sha256: 8b78bdd8e8eb8d9c388f5e500bc3b2526507c8d3f46afd95072b39adc68a7152", "raw_sha256: " + other);
        var ex = await Assert.ThrowsAsync<V2Exception>(() => svc.CommitAsync(JsonDocument.Parse(req.ToJsonString()).RootElement, default));
        Assert.Equal(400, ex.Status);
        Assert.Equal("id_conflict", ex.Code);
        Assert.Equal(writes, repo.Writes.Count);
    }

    [Fact]
    public async Task A_needs_review_commit_after_an_attributed_one_is_unchanged_and_kept()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        var writes = repo.Writes.Count;
        var res = await svc.CommitAsync(V2Fixtures.Element("commit.none.request.json"), default);
        Assert.Equal("unchanged", res["status"]!.GetValue<string>());
        Assert.Equal("attributed", res["kept"]!.GetValue<string>());
        Assert.Equal(writes, repo.Writes.Count);
        Assert.Equal(V2Fixtures.Text("attributed.md"), repo.Text(ExpectedPaths[0]));
    }

    [Fact]
    public async Task Commit_none_writes_the_expected_none_state()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        var res = await svc.CommitAsync(V2Fixtures.Element("commit.none.request.json"), default);
        Assert.Equal("committed", res["status"]!.GetValue<string>());
        Assert.Equal(V2Fixtures.Text("expected.none/transcripts/2026/2026-12-01_0931_marta-paolo.md"), repo.Text(ExpectedPaths[0]));
        Assert.Equal(V2Fixtures.Text("expected.none/map/timeline/2026-12.md"), repo.Text("map/timeline/2026-12.md"));
        Assert.Equal(V2Fixtures.Text("expected/map/people/marta-rinaldi.md"), repo.Text("map/people/marta-rinaldi.md"));
        Assert.Equal(V2Fixtures.Text("expected/map/people/paolo-bianchi.md"), repo.Text("map/people/paolo-bianchi.md"));
    }

    [Fact]
    public async Task Needs_review_then_attributed_upgrades_the_index_copy_and_the_placeholder()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        await svc.CommitAsync(V2Fixtures.Element("commit.none.request.json"), default);
        var up = await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        Assert.Equal("committed", up["status"]!.GetValue<string>());
        Assert.Equal(V2Fixtures.Text("attributed.md"), repo.Text(ExpectedPaths[0]));
        // the transcript event now carries the real summary; the decision event was added once
        var events = TimelineFile.Parse(repo.Text("map/timeline/2026-12.md")!);
        Assert.Equal(2, events.Count);
        Assert.Contains("move the supplier contract signing", events.Single(e => e.Kind == "transcript").Text);
    }

    [Fact]
    public async Task A_summaryless_attributed_resave_never_overwrites_a_real_summary_with_a_placeholder()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        var req = V2Fixtures.Json("commit.request.json").AsObject();
        req["summary"] = null;
        var res = await svc.CommitAsync(JsonDocument.Parse(req.ToJsonString()).RootElement, default);
        Assert.Equal("unchanged", res["events"]![0]!["action"]!.GetValue<string>());
        Assert.Contains("travel budget line", repo.Text("map/timeline/2026-12.md"));
    }

    [Fact]
    public async Task Commit_partial_failure_is_git_unavailable_with_the_paths_written_and_a_resend_completes()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        repo.FailWritesAfter = 2; // the index copy and the timeline succeed, the first people write fails
        var ex = await Assert.ThrowsAsync<V2Exception>(() => svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default));
        Assert.Equal(502, ex.Status);
        Assert.Equal("git_unavailable", ex.Code);
        var written = ex.Details!["written"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal(ExpectedPaths[..2], written);

        repo.FailWritesAfter = -1;
        var done = await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        Assert.Equal("committed", done["status"]!.GetValue<string>());
        foreach (var path in ExpectedPaths)
            Assert.Equal(V2Fixtures.Text("expected/" + path), repo.Text(path));
    }

    [Fact]
    public async Task Commit_retries_a_sha_conflict_and_gives_up_after_three_attempts()
    {
        var repo = V2Fixtures.Store();
        var svc = new TranscriptService(V2Fixtures.Env(repo));
        repo.ConflictNextWrites = 2; // two conflicts then success
        var ok = await svc.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        Assert.Equal("committed", ok["status"]!.GetValue<string>());

        var repo2 = V2Fixtures.Store();
        var svc2 = new TranscriptService(V2Fixtures.Env(repo2));
        repo2.ConflictNextWrites = 3;
        var ex = await Assert.ThrowsAsync<V2Exception>(() => svc2.CommitAsync(V2Fixtures.Element("commit.request.json"), default));
        Assert.Equal("git_unavailable", ex.Code);
        Assert.Empty(repo2.Writes);
    }

    // ── coverage of the fixture list: every file the backend consumes or produces ───────────────

    [Fact]
    public void Bridge_side_fixtures_are_listed_but_not_produced_by_the_backend()
    {
        // bridge.open.result.json, bridge.save.result.json, commit.effects.md and inbox-grouping-cases.json belong to the
        // bridge builder; the backend only guarantees (above) the bodies they are made of. Their bytes are pinned by the
        // checksum theory, which covers every file of the folder.
        foreach (var f in new[] { "bridge.open.result.json", "bridge.save.result.json", "commit.effects.md", "inbox-grouping-cases.json" })
            Assert.True(File.Exists(Path.Combine(V2Fixtures.Dir, f)));
    }
}

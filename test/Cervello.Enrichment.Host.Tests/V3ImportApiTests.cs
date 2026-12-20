using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment;
using Cervello.Enrichment.Host;
using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.Tests.Memory;
using Cervello.Enrichment.Tests.Rewire;
using Cervello.Enrichment.Tests.V2;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cervello.Enrichment.Host.Tests;

/// <summary>Import routes over an in-process server, with PostgreSQL for the timeline amendment.</summary>
public sealed class V3ImportApiTests
{
    private const string Token = "cervello-v3-token";

    private static (TestServer Server, FakeMemory? Mem) Start(bool layer, InMemoryRepoFiles? files = null, IMemory? memory = null, bool readRoutes = false)
    {
        var repo = files ?? new InMemoryRepoFiles();
        if (files is null)
            repo.Seed("map/people/ada-test.md", "---\ntype: person\nname: Ada Test\nupdated: 2026-10-05\n---\n## Chi è\nInvented sentence.\n");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IOpenPointsAuthGate>(new TokenOpenPointsAuthGate(Token));
        builder.Services.AddSingleton<IRepoFiles>(repo);
        builder.Services.AddSingleton<IV2Clock>(new FixedV2Clock(V2Fixtures.Clock));
        var mem = layer && memory is null ? new FakeMemory() : null;
        if ((memory ?? mem) is { } enabled) builder.Services.AddSingleton<IMemory>(enabled);
        var config = EnrichmentConfig.From(new Dictionary<string, string?>());
        builder.Services.AddCervelloV2(config, key => readRoutes && (key is LayerWrites.Key or LayerWrites.MemKey) ? "true" : null);
        if (readRoutes)
        {
            builder.Services.AddSingleton(new MemoryOptions { Enabled = true });
            builder.Services.AddCervelloContextPack(config);
        }
        var app = builder.Build();
        app.MapV3Imports();
        if (readRoutes)
        {
            app.MapV2();
            app.MapContextPack(30_000);
        }
        app.Start();
        return (app.GetTestServer(), mem);
    }

    private static async Task<(HttpStatusCode Status, JsonNode Body)> Post(TestServer s, string path, string json, string? bearer = Token)
    {
        using var client = s.CreateClient();
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (bearer is not null) req.Headers.Add("Authorization", "Bearer " + bearer);
        var res = await client.SendAsync(req);
        return (res.StatusCode, JsonNode.Parse(await res.Content.ReadAsStringAsync())!);
    }

    [Theory]
    [InlineData("/v3/import/org-chart")]
    [InlineData("/v3/import/dossiers")]
    [InlineData("/v3/import/dossier-timeline")]
    [InlineData("/v3/import/git-events")]
    [InlineData("/v3/import/calendar")]
    public async Task Without_the_bearer_every_import_route_is_401(string route)
    {
        var (server, _) = Start(layer: true);
        using var _s = server;
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(server, route, "{}", bearer: null)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(server, route, "{}", bearer: "wrong")).Status);
    }

    [Fact]
    public async Task While_the_layer_is_off_the_routes_answer_503_layer_disabled()
    {
        var (server, _) = Start(layer: false);
        using var _s = server;
        var (status, body) = await Post(server, "/v3/import/dossiers", """{"import_key":"dossiers-1","repo_dir":"map/people"}""");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("layer_disabled", body["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Post(server, "/v3/import/dossier-timeline", "{}")).Status);
    }

    [Fact]
    public async Task A_dossier_import_runs_end_to_end_and_errors_are_content_free()
    {
        var (server, mem) = Start(layer: true);
        using var _s = server;
        var (status, body) = await Post(server, "/v3/import/dossiers", """{"import_key":"dossiers-1","observed_on":"2026-12-02","complete":false,"repo_dir":"map/people"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("committed", body["status"]!.GetValue<string>());
        Assert.Equal(1, body["files"]!.GetValue<int>());
        Assert.Equal(2, body["statements"]!.GetValue<int>());                     // the name and one note
        Assert.Single(mem!.Batches);

        var (badStatus, bad) = await Post(server, "/v3/import/dossiers", """{"import_key":"dossiers-2","repo_dir":"map/people","surprise":1}""");
        Assert.Equal(HttpStatusCode.BadRequest, badStatus);
        Assert.DoesNotContain("Ada", bad.ToJsonString());
        var (nf, _) = await Post(server, "/v3/import/org-chart", """{"import_key":"org-1","repo_path":"org/none.json"}""");
        Assert.Equal(HttpStatusCode.NotFound, nf);
    }

    [Fact]
    public async Task The_calendar_route_is_loopback_only_content_free_and_off_with_the_layer()
    {
        var (off, _) = Start(layer: false);
        using (off)
        {
            var (status, body) = await Post(off, "/v3/import/calendar", """{"import_key":"calendar-1","repo_path":"calendar/x.json"}""");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
            Assert.Equal("layer_disabled", body["code"]!.GetValue<string>());
        }
        var (server, _) = Start(layer: true);
        using var _s = server;
        var (nf, _n) = await Post(server, "/v3/import/calendar", """{"import_key":"calendar-1","repo_path":"calendar/none.json"}""");
        Assert.Equal(HttpStatusCode.NotFound, nf);
        var (bad, body2) = await Post(server, "/v3/import/calendar", """{"import_key":"calendar-1","repo_path":"calendar/none.json","surprise":"SECRETVALUE"}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        Assert.DoesNotContain("SECRETVALUE", body2.ToJsonString());
    }

    [MemFact]
    public async Task Thread_dossiers_preserve_sections_and_get_a_distinct_legacy_anchor()
    {
        await using var layer = await TestLayer.CreateAsync();
        var repo = new InMemoryRepoFiles();
        repo.Seed("map/people/kestrel.md", "---\nname: Fixture Pilot\n---\n");
        const string note = "First line.\r\n  [[keep-literal]]  ";
        repo.Seed("map/threads/kestrel.md", $"---\r\nname: Fixture Thread\r\nstatus: active\r\n---\r\n## Timeline\r\n{note}\r\n");
        repo.Seed("map/threads/bad-fixture.md", "missing frontmatter");
        repo.Seed("map/threads/bad-encoding.md", [.. Encoding.UTF8.GetBytes("---\nname: Invalid UTF-8 fixture\n---\n"), 0xff]);
        repo.Seed("map/threads/bad anchor.md", "---\nname: Invalid anchor fixture\n---\n");
        var (server, _) = Start(true, repo, layer.Memory);
        using var _s = server;
        const string route = "/v3/import/dossiers";
        const string threads = """{"import_key":"dossiers-synthetic","repo_dir":"map/threads","entity_kind":"thread"}""";
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(server, route, """{"import_key":"dossiers-synthetic","repo_dir":"map/threads"}""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(server, route, """{"import_key":"dossiers-synthetic","repo_dir":"map/people"}""")).Status);

        var (previewStatus, preview) = await Post(server, route, threads.Insert(1, "\"confirm\":false,"));
        Assert.Equal(HttpStatusCode.OK, previewStatus);
        Assert.Equal("preview", preview["status"]!.GetValue<string>());
        Assert.Equal(1L, await layer.Memory.HeadAsync(default));
        Assert.Null(await layer.Memory.RefToEntityAsync("thread:kestrel", default));
        var (status, body) = await Post(server, route, threads);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("committed", body["status"]!.GetValue<string>());
        Assert.Equal(1, body["entities"]!.GetValue<int>());
        Assert.Equal(3, body["skipped"]!.GetValue<int>());
        FixtureMatch.AssertMatches(body, preview, skip: new HashSet<string> { "status", "revision" });
        Assert.DoesNotContain("bad-", body.ToJsonString());
        var person = await layer.Memory.RefToEntityAsync("kestrel", default);
        var thread = await layer.Memory.RefToEntityAsync("thread:kestrel", default);
        Assert.NotNull(person);
        Assert.NotNull(thread);
        Assert.NotEqual(person, thread);
        Assert.Equal("thread", await layer.Scalar<string>("select kind from mem.entity where 'e_' || replace(id::text, '-', '') = @id", ("id", thread)));
        Assert.Equal(note.Trim(), await layer.Scalar<string>("select value_text from mem.statement where predicate = 'note' and qualifiers->>'section' = 'timeline'"));
        Assert.Equal(0, await layer.Scalar<int>("select count(*) from mem.event_version"));

        var (statusAgain, again) = await Post(server, route, threads);
        Assert.Equal(HttpStatusCode.OK, statusAgain);
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(0, again["entities"]!.GetValue<int>());
        Assert.Equal(2L, await layer.Memory.HeadAsync(default));
    }

    [MemFact]
    public async Task Dossier_timeline_imports_exact_lines_with_evidence_and_retries_without_writes()
    {
        await using var layer = await TestLayer.CreateAsync();
        var repo = new InMemoryRepoFiles();
        const string fact = "Tested [[pilot-b|Fixture Beta]], [[pilot-a]], [[unknown-link|Unresolved]], [[rotor]] and [[rotor#section]]";
        const string line = "- 2024-02-29 \u2014 " + fact + " \u2014 source: rec://synthetic-a pin://synthetic-b (drive://synthetic-provenance)";
        const string invalid = "- 2024-02-30 \u2014 Fixture has an invalid day \u2014 source: rec://synthetic-a";
        const string noSource = "- 2024-03-03 \u2014 Fixture has no source";
        const string invalidSource = "- 2024-03-03 \u2014 Fixture has an invalid source \u2014 source: unknown://synthetic";
        const string proseFact = "Fixture  has a prose source ";
        const string sourceAsWritten = " chat with Fixture  ";
        const string proseSource = "- 2024-03-03 \u2014 " + proseFact + " \u2014 source: " + sourceAsWritten;
        const string punctuatedSource = "- 2024-03-03 \u2014 Fixture has a punctuated source \u2014 source: pin://a, drive://b";
        const string excluded = "- 2024-03-04 \u2014 Outside Timeline \u2014 source: rec://synthetic-c";
        const string month = "- 2024-03 \u2014 Month-only fixture";
        string[] rejected =
        [
            "- Undated fixture", "    - 2024-03-04 \u2014 Indented bullet", "Continuation text",
            "- 2024-03-04x \u2014 Glued day", "- 2024-03x \u2014 Glued month", "- 2024-13 \u2014 Invalid month",
            "- 2024-03-04 \u2014 \u2014 source: empty-fact.md",
            "- 2024-03-04 \u2014 " + new string('x', 501),
            "- 2024-03-04 \u2014 [[" + new string('x', 201) + "]]",
            "- 2024-03-04 \u2014 [[ ]]",
            "- 2024-03-04 \u2014 Too many source refs \u2014 source: " + string.Join(' ', Enumerable.Range(0, 10).Select(i => $"notes/{i}.md")),
        ];
        var dossier = $"---\nname: Fixture Alpha\n---\n## Timeline\n{line}\n{line}\n\n{invalid}\n{noSource}\n{invalidSource}\n{proseSource}\n{punctuatedSource}\n{month}\n"
            + string.Join('\n', rejected) + "\n"
            + $"~~~md\n{excluded}\n## Hidden fence\n~~~\n<!--\n{excluded}\n## Hidden comment\n-->\n## Timeline (2025)\n{excluded}\n## Notes\n{excluded}\n";
        repo.Seed("map/people/pilot-a.md", dossier);
        repo.Seed("map/people/pilot-b.md", "---\nname: Fixture Beta\n---\n");
        repo.Seed("map/threads/rotor.md", "---\nname: Fixture Rotor\n---\n");
        repo.Seed("map/threads/pilot-a.md", "---\nname: Fixture Ambiguous Thread\n---\n");
        var (server, _) = Start(true, repo, layer.Memory);
        using var _s = server;
        const string route = "/v3/import/dossier-timeline";
        var (blockedStatus, blocked) = await Post(server, route, """{"confirm":false}""");
        Assert.Equal(HttpStatusCode.Conflict, blockedStatus);
        Assert.Equal("thread_dossiers_required", blocked["code"]!.GetValue<string>());
        var (_, beforeDossiers) = await Post(server, route, """{"allow_without_threads":true}""");
        Assert.Equal(6, beforeDossiers["counts"]!["missing_dossier_lines"]!.GetValue<int>());
        Assert.Equal(0L, await layer.Memory.HeadAsync(default));

        Assert.Equal(HttpStatusCode.OK, (await Post(server, "/v3/import/dossiers", """{"import_key":"dossiers-people-test","repo_dir":"map/people"}""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(server, "/v3/import/dossiers", """{"import_key":"dossiers-thread-test","repo_dir":"map/threads","entity_kind":"thread"}""")).Status);
        var (previewStatus, preview) = await Post(server, route, """{"observed_on":"2026-12-02","confirm":false}""");
        Assert.Equal(HttpStatusCode.OK, previewStatus);
        Assert.Equal("preview", preview["status"]!.GetValue<string>());
        Assert.Equal(2L, await layer.Memory.HeadAsync(default));
        Assert.Equal(0, await layer.Scalar<int>("select count(*) from mem.event_version"));
        var (status, body) = await Post(server, route, """{"observed_on":"2026-12-02"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("committed", body["status"]!.GetValue<string>());
        FixtureMatch.AssertMatches(JsonNode.Parse("""
            {
              "events":6,"events_with_refs":1,"events_dossier_only":5,"events_month_precision":1,"exists":0,
              "participants":7,"about":1,"mentions":2,"parsed_lines":7,"unparsed_lines":17,
              "fenced_lines":2,"comment_lines":2,"unsupported_heading_lines":1,"continuation_lines":2,"undated_bullet_lines":1,
              "wrapped_bullet_lines":0,"ambiguous_source_marker_lines":0,"hyphen_separator_lines":0,
              "invalid_date_lines":4,"invalid_fact_lines":1,"title_limit_lines":1,"participant_limit_lines":1,
              "invalid_link_lines":1,"source_limit_lines":1,"invalid_dossier_source_lines":0,
              "duplicate_lines":1,"unsupported_timeline_headings":1,"people_links":1,"other_links":2,"ambiguous_links":1,
              "link_limit_lines":0,"missing_dossier_lines":0,"skipped_files":0,"unmatched_event_keys_lower_bound":0
            }
            """), body["counts"]);
        FixtureMatch.AssertMatches(body["counts"], preview["counts"]);
        Assert.DoesNotContain("synthetic-a", body.ToJsonString());

        var key = "pilot-a:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line))).ToLowerInvariant()[..16];
        Assert.Equal(key, await layer.Scalar<string>("select key from mem.entity_key where namespace = 'legacy_dossier_line' and key = @key", ("key", key)));
        Assert.Equal("event:day:2024-02-29", await layer.Scalar<string>("select kind || ':' || occurred_prec || ':' || occurred_on from mem.event_version where occurred_on = date '2024-02-29'"));
        Assert.Equal(fact, await layer.Scalar<string>("select title from mem.event_version where occurred_on = date '2024-02-29'"));
        Assert.Equal("pilot-a,pilot-b", await layer.Scalar<string>("""
            select string_agg(distinct k.key, ',' order by k.key) from mem.statement s
            join mem.entity_key k on k.entity = s.subject_entity and k.namespace = 'slug' where s.predicate = 'participated_in'
            """));
        Assert.Equal("thread:rotor", await layer.Scalar<string>("""
            select k.key from mem.statement s
            join mem.entity_key k on k.entity = s.value_entity and k.namespace = 'slug' where s.predicate = 'about'
            """));
        Assert.Equal("pilot-a,unknown-link|Unresolved", await layer.Scalar<string>("select string_agg(surface, ',' order by surface) from mem.mention"));
        Assert.Equal(line, await layer.Scalar<string>("select original->>'line' from mem.source_record where record_key = @key", ("key", key)));
        Assert.Equal("dossiers:false", await layer.Scalar<string>("select kind || ':' || complete from mem.import where scope = 'git:map/people#timeline'"));
        Assert.Equal("pin://synthetic-b,rec://synthetic-a", await layer.Scalar<string>("select string_agg(distinct ref, ',' order by ref) from mem.evidence where kind = 'reference'"));
        Assert.Equal(5, await layer.Scalar<int>("""
            select count(*) from mem.evidence e join mem.source_record sr on sr.id = e.source_record where sr.record_key = @key
            """, ("key", key)));
        Assert.Equal(5, await layer.Scalar<int>("""
            select count(*) from mem.evidence e join mem.source_record sr on sr.id = e.source_record
            join mem.import i on i.id = sr.import
            where i.scope = 'git:map/people#timeline' and e.kind = 'source_record' and sr.record_key <> @key
            """, ("key", key)));
        Assert.Equal(sourceAsWritten, await layer.Scalar<string>("select locator->>'source_as_written' from mem.event_version where title = @title", ("title", proseFact)));
        Assert.Equal("map/people/pilot-a.md", (await layer.Memory.EventsAsync(null, new DateTime(2024, 3, 1), new DateTime(2024, 3, 31),
            "event", "Month-only fixture", 10, true, default)).Single().Source);
        Assert.Contains(invalid, await layer.Scalar<string>("select value_text from mem.statement where predicate = 'note' and qualifiers->>'section' = 'timeline'"));

        var revision = await layer.Memory.HeadAsync(default);
        var (statusAgain, again) = await Post(server, route, """{"observed_on":"2026-12-03"}""");
        Assert.Equal(HttpStatusCode.OK, statusAgain);
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(6, again["counts"]!["exists"]!.GetValue<int>());
        Assert.Equal(revision, await layer.Memory.HeadAsync(default));

        repo.Seed("map/people/pilot-a.md", dossier.Replace(month, "- 2024-03 \u2014 Edited month-only fixture", StringComparison.Ordinal));
        var (_, editedPreview) = await Post(server, route, """{"observed_on":"2026-12-01","confirm":false}""");
        Assert.Equal(1, editedPreview["counts"]!["unmatched_event_keys_lower_bound"]!.GetValue<int>());
        Assert.Equal(revision, await layer.Memory.HeadAsync(default));
        var (_, incremental) = await Post(server, route, """{"observed_on":"2026-12-01"}""");
        Assert.Equal(1, incremental["counts"]!["events"]!.GetValue<int>());
        Assert.Equal(5, incremental["counts"]!["exists"]!.GetValue<int>());
        FixtureMatch.AssertMatches(editedPreview["counts"], incremental["counts"]);
        Assert.Equal(7, await layer.Scalar<int>("select count(*) from mem.event_version"));
        Assert.Equal(2, await layer.Scalar<int>("select count(*) from mem.mention"));
    }

    [MemFact]
    public async Task Dossier_timeline_refuses_wrapped_and_ambiguous_bullets_but_preserves_legacy_lines()
    {
        await using var layer = await TestLayer.CreateAsync();
        var repo = new InMemoryRepoFiles();
        const string path = "map/people/fixture-owner.md";
        const string prefix = "---\nname: Fixture Owner\n---\n## Timeline\n";
        const string legacy = "- 2024-03-03 \u2014 Fixture legacy \u2014 source: rec://fixture-legacy";
        const string written = "rec://fixture-one  rec://fixture-two ";
        const string wrappedRef = "rec://fixture-wrapped ";
        repo.Seed(path, prefix + legacy + "\n");
        var (server, _) = Start(true, repo, layer.Memory);
        using var _s = server;
        const string route = "/v3/import/dossier-timeline";
        const string preview = """{"allow_without_threads":true,"confirm":false}""";
        const string commit = """{"allow_without_threads":true}""";
        Assert.Equal(HttpStatusCode.OK, (await Post(server, "/v3/import/dossiers",
            """{"import_key":"fixture-dossiers","repo_dir":"map/people"}""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(server, route, commit)).Status);

        repo.Seed(path, prefix + legacy + "\n  Legacy continuation\n" + $$"""
            - 2024-03-04 {{"\u2014"}} Wrapped before its source
              continued {{"\u2014"}} source: rec://fixture-hidden
              continued again
            - 2024-03-05 {{"\u2014"}} Wrapped with whitespace-padded refs {{"\u2014"}} source: {{wrappedRef}}
            lazy continuation
            - 2024-03 {{"\u2014"}} Wrapped month with refs {{"\u2014"}} source: rec://fixture-month

              continuation after one blank
            - 2024-03-07 {{"\u2014"}} Ambiguous {{"\u2014"}}source: rec://fixture-hidden
            - 2024-03-07 {{"\u2014"}} Ambiguous - source: rec://fixture-hidden
            - 2024-03-07 {{"\u2014"}} Ambiguous {{"\u2014"}} Source: rec://fixture-hidden
            - 2024-03-07 {{"\u2014"}} Ambiguous (source: rec://fixture-hidden)
            - 2024-03-08 - Hyphen separator
            - 2024-03-09 {{"\u2014"}} Padded refs {{"\u2014"}} source: {{written}}
            - 2024-03-10 {{"\u2014"}} Complete bullet

            Separate paragraph
            - 2024-03-11 {{"\u2014"}} Complete before heading
            ### Fixture subheading
            - 2024-03-12 {{"\u2014"}} Complete before another list marker
            * Separate list item
              ## Notes
            - 2024-03-13 {{"\u2014"}} Outside the Timeline
            """);
        var head = await layer.Memory.HeadAsync(default);
        var (previewStatus, planned) = await Post(server, route, preview);
        Assert.Equal(HttpStatusCode.OK, previewStatus);
        Assert.Equal(head, await layer.Memory.HeadAsync(default));
        var (commitStatus, imported) = await Post(server, route, commit);
        Assert.Equal(HttpStatusCode.OK, commitStatus);
        FixtureMatch.AssertMatches(planned["counts"], imported["counts"]);
        var counts = imported["counts"]!;
        Assert.Equal(3, counts["wrapped_bullet_lines"]!.GetValue<int>());
        Assert.Equal(4, counts["ambiguous_source_marker_lines"]!.GetValue<int>());
        Assert.Equal(1, counts["hyphen_separator_lines"]!.GetValue<int>());
        Assert.Equal(0, counts["invalid_date_lines"]!.GetValue<int>());
        Assert.Equal(3, counts["continuation_lines"]!.GetValue<int>());
        Assert.Equal(11, counts["unparsed_lines"]!.GetValue<int>());
        Assert.Equal(1, counts["exists"]!.GetValue<int>());
        Assert.Equal(1, counts["events_with_refs"]!.GetValue<int>());
        Assert.Equal(3, counts["events_dossier_only"]!.GetValue<int>());
        Assert.Equal(written, await layer.Scalar<string>("select locator->>'source_as_written' from mem.event_version where title = 'Padded refs'"));
        Assert.Equal("rec://fixture-legacy,rec://fixture-one,rec://fixture-two",
            await layer.Scalar<string>("select string_agg(distinct ref, ',' order by ref) from mem.evidence where kind = 'reference'"));

        repo.Seed(path, "Fixture with missing frontmatter");
        var (skippedStatus, skipped) = await Post(server, route, preview);
        Assert.Equal(HttpStatusCode.OK, skippedStatus);
        Assert.Equal(1, skipped["counts"]!["skipped_files"]!.GetValue<int>());
        Assert.True(skipped["counts"]!.AsObject().ContainsKey("unmatched_event_keys_lower_bound"));
        Assert.Null(skipped["counts"]!["unmatched_event_keys_lower_bound"]);
    }

    [MemFact]
    public async Task Imported_thread_anchors_and_day_and_month_precision_links_work_in_both_timeline_reads()
    {
        await using var layer = await TestLayer.CreateAsync();
        var repo = new InMemoryRepoFiles();
        repo.Seed("map/threads/fixture-thread.md", "---\nname: Fixture thread\n---\n");
        repo.Seed("map/threads/fixture-alias.md", "---\nname: Fixture alias thread\n---\n");
        const string fact = "Imported [[fixture-thread]] and [[fixture-alias]]";
        const string monthFact = "Month fixture for [[fixture-thread]]";
        repo.Seed("map/people/fixture-owner.md", $"---\nname: Fixture owner\n---\n## Timeline\n- 2026-11-01 \u2014 {fact} \u2014 source: fixture.md\n- 2026-11 \u2014 {monthFact}\n");
        var (server, _) = Start(true, repo, layer.Memory, readRoutes: true);
        using var _s = server;
        const string dossiers = "/v3/import/dossiers";
        Assert.Equal(HttpStatusCode.OK, (await Post(server, dossiers, """{"import_key":"read-fixture-threads","repo_dir":"map/threads","entity_kind":"thread"}""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(server, dossiers, """{"import_key":"read-fixture-people","repo_dir":"map/people"}""")).Status);
        var thread = await layer.Memory.RefToEntityAsync("thread:fixture-thread", default);
        var alias = await layer.Memory.RefToEntityAsync("thread:fixture-alias", default);
        Assert.NotNull(thread);
        Assert.NotNull(alias);

        var merge = await layer.Remember(new JsonObject
        {
            ["idempotency_key"] = "link-fixture-identities",
            ["operations"] = new JsonArray(new JsonObject { ["op"] = "merge", ["a"] = thread, ["b"] = alias, ["reason"] = "Fixture identity" }),
            ["evidence"] = JsonNode.Parse("""[{"kind":"operator_statement","wording":"These fixture threads are identical.","said_at":"2026-11-01"}]"""),
        });
        Assert.Equal("committed", merge["status"]!.GetValue<string>());

        var (status, imported) = await Post(server, "/v3/import/dossier-timeline", "{}");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(3, imported["counts"]!["other_links"]!.GetValue<int>());
        Assert.Equal(2, imported["counts"]!["about"]!.GetValue<int>());
        Assert.Equal("2026-11-01:2026-11-01", await layer.Scalar<string>("""
            select s.vf_lo || ':' || s.vt_lo from mem.statement s join mem.event_version ev on ev.event = s.subject_entity
            join mem.review r on r.statement = s.id and r.state = 'accepted'
            join mem.evidence e on e.statement = s.id and e.kind = 'source_record'
            where s.predicate = 'about' and s.vf_prec = 'day' and s.vt_prec = 'day' and ev.occurred_prec = 'day'
            """));
        Assert.Equal("month:2026-11-01:2026-11-30", await layer.Scalar<string>("""
            select s.vf_prec || ':' || s.vf_lo || ':' || s.vt_hi from mem.statement s
            join mem.event_version ev on ev.event = s.subject_entity
            where s.predicate = 'about' and ev.occurred_prec = 'month'
            """));

        var monthEvent = Assert.Single(await layer.Memory.EventsAsync(thread, new DateTime(2026, 11, 1),
            new DateTime(2026, 11, 30), "event", monthFact, 10, true, default));
        Assert.Equal("month", monthEvent.OccurredPrec);
        var link = await layer.Memory.LinkAboutAsync(new JsonObject
        {
            ["confirm"] = false, ["source"] = "fixture.md",
            ["links"] = new JsonArray(new JsonObject { ["event"] = monthEvent.EventId, ["about"] = new JsonArray(thread) }),
        }, new WriteContext("claude", "fixture.link"), default);
        Assert.Single(link["in_force"]!.AsArray());

        const string title = "Logged through the imported anchor";
        var (loggedStatus, logged) = await Post(server, "/v2/timeline/log", $$"""
            {"at":"2026-11-02","kind":"event","title":"{{title}}","text":"Invented event body",
             "about":["thread:fixture-thread"],"source":"fixture.md","logged_by":"claude","confirm":true}
            """);
        Assert.Equal(HttpStatusCode.OK, loggedStatus);
        Assert.Equal("created", logged["status"]!.GetValue<string>());

        using var client = server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var events = await client.GetFromJsonAsync<JsonObject>("/v2/timeline/events?about=thread:fixture-thread");
        var eventRows = events!["events"]!.AsArray();
        Assert.Equal(3, eventRows.Count);
        Assert.Contains(eventRows, row => row!["title"]!.GetValue<string>() == title && row["id"]!.GetValue<string>() == logged["id"]!.GetValue<string>());
        var importedRow = Assert.Single(eventRows, row => row!["title"]!.GetValue<string>() == fact)!;
        Assert.Equal("2026-11-01T00:00", importedRow["at"]!.GetValue<string>());
        Assert.Equal("thread:fixture-thread", Assert.Single(importedRow["about"]!.AsArray())!.GetValue<string>());
        var monthRow = Assert.Single(eventRows, row => row!["title"]!.GetValue<string>() == monthFact)!;
        Assert.Equal("map/people/fixture-owner.md", monthRow["source"]!.GetValue<string>());
        Assert.Equal("2026-11-01T00:00", monthRow["at"]!.GetValue<string>());

        var walk = await client.GetFromJsonAsync<JsonObject>("/timeline?anchor=thread:fixture-thread");
        var lines = walk!["lines"]!.AsArray();
        Assert.Equal(3, lines.Count);
        Assert.Contains(lines, row => row!["fact"]!.GetValue<string>() == title);
        Assert.Contains(lines, row => row!["fact"]!.GetValue<string>() == fact && row["date"]!.GetValue<string>() == "2026-11-01");
        var monthLine = Assert.Single(lines, row => row!["fact"]!.GetValue<string>() == monthFact)!;
        Assert.Equal("2026-11", monthLine["date"]!.GetValue<string>());
        Assert.Equal("map/people/fixture-owner.md", monthLine["source"]!.GetValue<string>());
        var lateWindow = await client.GetFromJsonAsync<JsonObject>("/timeline?anchor=thread:fixture-thread&from=2026-11-03&to=2026-11-30");
        Assert.Empty(lateWindow!["lines"]!.AsArray());
    }

    [MemTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_uses_persisted_event_keys_after_retraction_or_void(bool voidEvent)
    {
        await using var layer = await TestLayer.CreateAsync();
        var repo = new InMemoryRepoFiles();
        const string path = "map/people/fixture-owner.md";
        const string prefix = "---\nname: Fixture Owner\n---\n## Timeline\n";
        const string line = "- 2024-02-29 \u2014 First fixture event \u2014 source: synthetic.md\n";
        repo.Seed(path, prefix + line + "- 2024-03-01 \u2014 Second fixture event \u2014 source: synthetic.md\n");
        var (server, _) = Start(true, repo, layer.Memory);
        using var _s = server;
        const string route = "/v3/import/dossier-timeline";
        const string request = """{"allow_without_threads":true}""";
        Assert.Equal(HttpStatusCode.OK, (await Post(server, "/v3/import/dossiers", """{"import_key":"fixture-dossiers","repo_dir":"map/people"}""")).Status);
        var (status, import) = await Post(server, route, request);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, import["counts"]!["events"]!.GetValue<int>());

        var eventId = await layer.Scalar<string>("select 'e_' || replace(event::text, '-', '') from mem.event_version where occurred_on = date '2024-02-29'");
        var statement = await layer.Scalar<string>("""
            select 's_' || replace(s.id::text, '-', '') from mem.statement s join mem.event_version ev on ev.event = s.value_entity
            where s.predicate = 'participated_in' and ev.occurred_on = date '2024-02-29'
            """);
        var operation = voidEvent
            ? new JsonObject { ["op"] = "event", ["id"] = eventId, ["void"] = true }
            : new JsonObject { ["op"] = "retract", ["target"] = statement, ["range"] = "whole", ["reason"] = "fixture retraction" };
        var change = await layer.Remember(new JsonObject
        {
            ["idempotency_key"] = "fixture-event-retirement",
            ["operations"] = new JsonArray(operation),
            ["evidence"] = JsonNode.Parse("""[{"kind":"operator_statement","wording":"Fixture retired.","said_at":"2026-12-02"}]"""),
        });
        Assert.Equal("committed", change["status"]!.GetValue<string>());

        // A different set of line keys prevents a replay of the original batch from masking a regression.
        repo.Seed(path, prefix + line);
        var head = await layer.Memory.HeadAsync(default);
        var (retryStatus, retry) = await Post(server, route, request);
        Assert.Equal(HttpStatusCode.OK, retryStatus);
        Assert.Equal("unchanged", retry["status"]!.GetValue<string>());
        Assert.Equal(1, retry["counts"]!["exists"]!.GetValue<int>());
        Assert.Equal(head, await layer.Memory.HeadAsync(default));
    }
}

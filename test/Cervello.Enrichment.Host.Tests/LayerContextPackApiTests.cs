using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Domain;
using Cervello.Enrichment.Host;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.Tests.Memory;
using Cervello.Enrichment.V2;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Cervello.Enrichment.Host.Tests;

public sealed class LayerContextPackApiTests
{
    [MemTheory]
    [InlineData("Aster Quillon")]
    [InlineData("Aster")]
    [InlineData("Quillon")]
    public async Task Recall_by_name_includes_the_entity_and_its_interactions(string name)
    {
        await using var layer = await TestLayer.CreateAsync();
        await layer.Remember(Change("recall-name-fixture", [
            NamedEntity("person", "fixture-aster", "Aster Quillon"),
            Event("ev_name_fixture", "2026-12-01", "Fixture interaction", "fixture-aster"),
        ]));
        await using var app = await StartAsync(layer);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-bearer");
        using var response = await client.PostAsJsonAsync("/context-pack", new { intent = "recall", focus = name });
        response.EnsureSuccessStatusCode();
        var pack = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        var sections = pack["sections"]!.AsArray();
        var entity = Assert.Single(sections, section => section!["section"]!.GetValue<string>() == "entity");
        var interactions = Assert.Single(sections, section => section!["section"]!.GetValue<string>() == "interactions");
        Assert.Contains("Aster Quillon", entity!.ToJsonString());
        Assert.Contains("Fixture interaction", interactions!.ToJsonString());
    }

    [MemTheory]
    [InlineData("recall", "person")]
    [InlineData("person_prep", "person")]
    [InlineData("thread", "thread")]
    [InlineData("goal_reasoning", "goal")]
    public async Task Shared_names_offer_disambiguation_and_only_recall_keeps_index_hits(string intent, string kind)
    {
        await using var layer = await TestLayer.CreateAsync();
        await layer.Remember(Change("shared-name-fixture", [
            NamedEntity(kind, "fixture-first", "Fixture Shared"),
            NamedEntity(kind, "fixture-second", "Fixture Shared"),
        ]));
        await using var app = await StartAsync(layer);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-bearer");
        using var response = await client.PostAsJsonAsync("/context-pack", new { intent, focus = "Fixture Shared" });
        response.EnsureSuccessStatusCode();
        var pack = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        var candidates = pack["disambiguation"]!.AsArray();
        Assert.Equal(2, candidates.Count);
        Assert.All(candidates, candidate =>
        {
            Assert.StartsWith($"{kind}:e_", candidate!["candidate"]!.GetValue<string>());
            Assert.Equal("Fixture Shared", candidate["descriptor"]!.GetValue<string>());
        });
        Assert.Equal(2, candidates.Select(candidate => candidate!["candidate"]!.GetValue<string>()).Distinct().Count());
        var sections = pack["sections"]!.AsArray();
        if (intent == "recall")
        {
            Assert.Equal("recall", Assert.Single(sections)!["section"]!.GetValue<string>());
            Assert.Contains("Fixture search result", sections.ToJsonString());
            Assert.Contains("index:all", pack["coverage"]!["looked_at"]!.ToJsonString());
        }
        else
            Assert.Empty(sections);
        Assert.Empty(pack["open_points"]!.AsArray());
        Assert.Null(pack["delta"]);
    }

    [MemFact]
    public async Task Person_prep_resolves_only_people_and_preserves_exact_keys()
    {
        await using var layer = await TestLayer.CreateAsync();
        await layer.Remember(Change("name-kind-fixture", [
            NamedEntity("person", "fixture-person", "Fixture Shared"),
            NamedEntity("goal", "fixture-other", "Fixture Shared"),
            NamedEntity("person", "fixture-different", "fixture-other"),
        ]));
        await using var app = await StartAsync(layer);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-bearer");
        using var matched = await client.PostAsJsonAsync("/context-pack", new { intent = "person_prep", focus = "Fixture Shared" });
        matched.EnsureSuccessStatusCode();
        var match = (await matched.Content.ReadFromJsonAsync<JsonObject>())!;
        var person = Assert.Single(match["sections"]!.AsArray());
        Assert.Equal("person", person!["section"]!.GetValue<string>());
        Assert.Contains("Fixture Shared", person.ToJsonString());
        Assert.Null(match["disambiguation"]);
        foreach (var focus in new[] { "fixture-other", "goal:fixture-other", "What did Fixture Shared say?" })
        {
            using var missing = await client.PostAsJsonAsync("/context-pack", new { intent = "person_prep", focus });
            missing.EnsureSuccessStatusCode();
            var gap = (await missing.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Empty(gap["sections"]!.AsArray());
            Assert.Contains("person not found in the layer", gap["coverage"]!["gaps"]!.ToJsonString());
        }
    }

    [MemFact]
    public async Task Person_prep_requires_a_whole_name_or_alias_for_automatic_selection()
    {
        await using var layer = await TestLayer.CreateAsync();
        await layer.Remember(Change("typed-focus-quality", [
            NamedEntity("person", "fixture-aster", "Aster Quillon"),
            new JsonObject
            {
                ["op"] = "assert", ["subject"] = "fixture-aster", ["predicate"] = "alias", ["basis"] = "declared",
                ["value"] = new JsonObject { ["text"] = "Starling" },
            },
        ]));
        await using var app = await StartAsync(layer);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-bearer");
        foreach (var focus in new[] { "Aster Quillonn", "Aster-Quillonn", "Aster" })
        {
            using var response = await client.PostAsJsonAsync("/context-pack", new { intent = "person_prep", focus });
            response.EnsureSuccessStatusCode();
            var pack = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Empty(pack["sections"]!.AsArray());
            var candidate = Assert.Single(pack["disambiguation"]!.AsArray());
            Assert.Equal("Aster Quillon", candidate!["descriptor"]!.GetValue<string>());
        }
        using var partial = await client.PostAsJsonAsync("/context-pack", new { intent = "person_prep", focus = "Aster-Fixture" });
        partial.EnsureSuccessStatusCode();
        var partialPack = (await partial.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Empty(partialPack["sections"]!.AsArray());
        Assert.Contains("person not found in the layer", partialPack["coverage"]!["gaps"]!.ToJsonString());

        using var alias = await client.PostAsJsonAsync("/context-pack", new { intent = "person_prep", focus = "Starling" });
        alias.EnsureSuccessStatusCode();
        var aliasPack = (await alias.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Null(aliasPack["disambiguation"]);
        Assert.Equal("person", Assert.Single(aliasPack["sections"]!.AsArray())!["section"]!.GetValue<string>());
        Assert.Contains(aliasPack["coverage"]!["gaps"]!.AsArray(),
            gap => gap!.GetValue<string>() == "no timeline interactions mention 'Starling'");
    }

    [MemTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disambiguation_reports_additional_candidates(bool sharedFullName)
    {
        await using var layer = await TestLayer.CreateAsync();
        await layer.Remember(Change("focus-candidate-cap", Enumerable.Range(0, 11)
            .Select(i => NamedEntity("person", $"fixture-option-{i}", sharedFullName ? "Fixture Shared" : $"Fixture Option{i}"))));
        await using var app = await StartAsync(layer);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-bearer");
        var focus = sharedFullName ? "Fixture Shared" : "Fixture";
        using var response = await client.PostAsJsonAsync("/context-pack", new { intent = "person_prep", focus });
        response.EnsureSuccessStatusCode();
        var pack = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(8, pack["disambiguation"]!.AsArray().Count);
        Assert.Contains("additional focus candidates omitted", pack["coverage"]!["gaps"]!.ToJsonString());
        Assert.Empty(pack["sections"]!.AsArray());
    }

    [MemFact]
    public async Task Object_sources_keep_link_and_path_shapes_in_ordinal_order()
    {
        await using var layer = await TestLayer.CreateAsync();
        string[] refs =
        [
            "human://fixture-answer", "deposit://fixture", "auto://fixture", "pin://sha256:0123",
            "opencloud:///archive/Fixture [draft].md", "notes/fixture:[draft].md", "fixture.md",
        ];
        var notes = refs.Append("events[155]").Chunk(4).Select((batch, i) => new JsonObject
        {
            ["op"] = "assert", ["subject"] = "fixture-person", ["predicate"] = "note", ["basis"] = "declared",
            ["value"] = new JsonObject { ["text"] = $"Fixture note {i}" },
            ["evidence"] = new JsonArray(batch.Select(reference => (JsonNode)new JsonObject
            {
                ["kind"] = "reference", ["ref"] = reference, ["limitation"] = "Fixture source",
            }).ToArray()),
        });
        await layer.Remember(Change("object-source-shapes-fixture",
            new[] { NamedEntity("person", "fixture-person", "Fixture person") }.Concat(notes)));
        await using var app = await StartAsync(layer);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-bearer");
        var obj = await client.GetFromJsonAsync<JsonObject>("/object?kind=person&id=fixture-person");
        var sources = obj!["sources"]!.AsArray().Select(source => source!.GetValue<string>());
        Assert.Equal(refs.Append("chat://claude/2026-12-02").Order(StringComparer.Ordinal), sources);
    }

    [MemFact]
    public async Task Legacy_routes_use_the_layer_for_objects_events_and_packs()
    {
        await using var layer = await (await TestLayer.CreateAsync()).LoadSeedAsync();
        const string personSlug = "fixture-person";
        var written = await layer.Remember(Change("legacy-routes-fixture", [
            NamedEntity("person", personSlug, "Fixture person"),
            NamedEntity("thread", "thread:fixture-thread", "Fixture thread"),
            NamedEntity("goal", "fixture-goal", "Fixture goal"),
            NamedEntity("project", "fixture-project", "Fixture project"),
            new JsonObject { ["op"] = "assert", ["subject"] = personSlug, ["predicate"] = "note", ["basis"] = "declared",
                ["value"] = new JsonObject { ["text"] = "Fixture note.\n\nSecond paragraph." },
                ["evidence"] = new JsonArray(
                    new JsonObject { ["kind"] = "reference", ["ref"] = "chat://fixture/conversation", ["limitation"] = "Fixture pointer" },
                    new JsonObject { ["kind"] = "reference", ["ref"] = "events[155]", ["limitation"] = "Fixture row locator" },
                    new JsonObject { ["kind"] = "reference", ["ref"] = "notes/fixture.md", ["limitation"] = "Fixture document" }) },
            Event("ev_fixture_recent", "2026-12-01", "Fixture recent event", personSlug),
            Event("ev_fixture_old", "2025-12-31", "Fixture old event", personSlug),
        ]));
        var eventId = written["results"]![5]!["event"]!.GetValue<string>();
        var person = await layer.Memory.RefToEntityAsync(personSlug, default);
        Assert.NotNull(person);

        var threadId = await layer.Memory.RefToEntityAsync("thread:fixture-thread", default);
        Assert.NotNull(threadId);
        var links = await layer.Remember(Change("legacy-routes-fixture-links", new[] { threadId, "fixture-goal", "fixture-project" }
            .Select(reference => new JsonObject { ["op"] = "relate", ["subject"] = eventId, ["predicate"] = "about",
                ["object"] = reference, ["basis"] = "declared" })));
        var revision = links["revision"]!.GetValue<long>();
        var goal = await layer.Memory.RefToEntityAsync("fixture-goal", default);

        await using var app = await StartAsync(layer);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-bearer");

        var obj = await client.GetFromJsonAsync<JsonObject>($"/object?kind=person&id={person}");
        Assert.NotNull(obj);
        Assert.Equal(person, obj["id"]!.GetValue<string>());
        Assert.Contains("Fixture note.\n\nSecond paragraph.", obj["body_markdown"]!.GetValue<string>());
        Assert.Contains("Fixture recent event", obj["body_markdown"]!.GetValue<string>());
        Assert.NotEmpty(obj["sources"]!.AsArray());
        Assert.Contains(obj["sources"]!.AsArray(), source => source!.GetValue<string>() == "chat://fixture/conversation");
        Assert.Contains(obj["sources"]!.AsArray(), source => source!.GetValue<string>() == "notes/fixture.md");
        Assert.DoesNotContain(obj["sources"]!.AsArray(), source => source!.GetValue<string>() == "events[155]");
        Assert.Contains(obj["sources"]!.AsArray(), source => source!.GetValue<string>() == "chat://claude/2026-12-02");
        Assert.True(JsonNode.DeepEquals(obj, await client.GetFromJsonAsync<JsonObject>($"/object?kind=person&id={person}")));
        var project = await client.GetFromJsonAsync<JsonObject>("/object?kind=project&id=fixture-project");
        Assert.Equal("Fixture project", project!["frontmatter"]!["name"]!.GetValue<string>());
        var thread = await client.GetFromJsonAsync<JsonObject>("/object?kind=thread&id=fixture-thread");
        Assert.Equal("Fixture thread", thread!["frontmatter"]!["name"]!.GetValue<string>());
        var scopedThread = await client.GetFromJsonAsync<JsonObject>("/object?kind=thread&id=thread:fixture-thread");
        Assert.Equal("Fixture thread", scopedThread!["frontmatter"]!["name"]!.GetValue<string>());
        var eventObject = await client.GetFromJsonAsync<JsonObject>($"/object?kind=event&id={eventId}");
        var projectId = await layer.Memory.RefToEntityAsync("fixture-project", default);
        Assert.Contains($"Fixture project ({projectId})", eventObject!["body_markdown"]!.GetValue<string>());
        var recent = await client.GetFromJsonAsync<JsonObject>("/object?kind=timeline&id=global");
        Assert.Contains("Fixture recent event", recent!["body_markdown"]!.GetValue<string>());

        var global = await client.GetFromJsonAsync<JsonObject>("/timeline?anchor=global");
        Assert.NotNull(global);
        Assert.Equal(revision, global["revision"]!.GetValue<long>());
        var empty = await client.GetFromJsonAsync<JsonObject>("/timeline?anchor=global&from=2026-06-01&to=2026-06-01");
        Assert.Equal(revision, empty!["revision"]!.GetValue<long>());
        Assert.Empty(empty["lines"]!.AsArray());
        Assert.False(global["truncated"]!.GetValue<bool>());
        Assert.DoesNotContain(global["lines"]!.AsArray(), line => line!["id"]!.GetValue<string>() == "ev_fixture_old");
        var entry = FindLine(global, "ev_fixture_recent");
        Assert.Equal("2026-12-01", entry["date"]!.GetValue<string>());
        Assert.Equal("Fixture recent event", entry["fact"]!.GetValue<string>());
        Assert.Equal("session", entry["kind"]!.GetValue<string>());
        Assert.Equal("Fixture event summary", entry["text"]!.GetValue<string>());
        Assert.Equal("rec://fixture", entry["source"]!.GetValue<string>());
        Assert.Contains(entry["links"]!.AsArray(), link => link!.GetValue<string>() == personSlug);

        var typed = await client.GetFromJsonAsync<JsonObject>($"/timeline?anchor=person:{personSlug}");
        var bare = await client.GetFromJsonAsync<JsonObject>($"/timeline?anchor={person}");
        Assert.True(JsonNode.DeepEquals(typed!["lines"], bare!["lines"]));
        var explicitWindow = await client.GetFromJsonAsync<JsonObject>($"/timeline?anchor={person}&from=2025-12-31&to=2025-12-31");
        Assert.NotNull(FindLine(explicitWindow!, "ev_fixture_old"));
        Assert.NotNull(await client.GetFromJsonAsync<JsonObject>("/timeline?anchor=thread:fixture-thread"));

        foreach (var since in new[] { "2026-11", "2026-11-01T08:15:00.123Z" })
        {
            using var response = await client.PostAsJsonAsync("/context-pack", new { intent = "person_prep", focus = personSlug, since });
            response.EnsureSuccessStatusCode();
            var pack = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Contains("Fixture recent event", pack["sections"]!.ToJsonString());
        }

        using (var response = await client.PostAsJsonAsync("/context-pack",
            new { intent = "recall", focus = "Question: what did the fixture say about the rollout?" }))
        {
            response.EnsureSuccessStatusCode();
            var pack = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Contains("Fixture search result", pack["sections"]!.ToJsonString());
            Assert.Contains("no layer entity resolved", pack["coverage"]!["gaps"]!.ToJsonString());
        }

        foreach (var path in new[] { $"/timeline?anchor=thread:{person}", "/timeline?anchor=project:fixture-unknown",
                    "/object?kind=person&id=fixture-unknown", "/object?kind=thread&id=fixture-project" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("not_found", error!["error"]!.GetValue<string>());
            Assert.DoesNotContain("fixture-", error.ToJsonString());
        }

        foreach (var (intent, focus, section) in new[]
        {
            ("recall", person, "entity"), ("person_prep", personSlug, "person"),
            ("thread", "fixture-thread", "thread"), ("goal_reasoning", "fixture-goal", "goal"),
            ("person_prep", "Fixture person", "person"), ("thread", "Fixture thread", "thread"),
            ("goal_reasoning", "Fixture goal", "goal"),
            ("portfolio", null, "portfolio"),
        })
        {
            // Run twice so the second goal/portfolio request exercises the server-owned ISO delta cursor.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var response = await client.PostAsJsonAsync("/context-pack", new { intent, focus });
                response.EnsureSuccessStatusCode();
                var pack = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
                var coverage = pack["coverage"]!["looked_at"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
                Assert.Contains($"layer@{revision}", coverage);
                Assert.DoesNotContain(coverage, v => v.StartsWith("map/", StringComparison.Ordinal));
                Assert.Contains(pack["sections"]!.AsArray(), s => s!["section"]!.GetValue<string>() == section);
                if (intent is "recall" or "person_prep")
                    Assert.Contains(pack["sections"]!.AsArray(), s => s!["section"]!.GetValue<string>() == "interactions"
                        && s.ToJsonString().Contains("Fixture recent event", StringComparison.Ordinal));
                if (intent == "portfolio")
                {
                    Assert.Contains("Fixture goal", pack["sections"]!.ToJsonString());
                    Assert.DoesNotContain("Fixture thread", pack["sections"]!.ToJsonString());
                }
                if (intent is "thread" or "goal_reasoning")
                    Assert.Contains("Fixture recent event", pack["sections"]!.ToJsonString());
                if (intent != "portfolio")
                {
                    var involved = Assert.Single(pack["sections"]!.AsArray(), s => s!["section"]!.GetValue<string>() == "involved");
                    var items = involved!["items"]!.AsArray().Select(item => item!["content"]!.GetValue<string>()).ToArray();
                    Assert.Equal(3, items.Length);
                    Assert.Contains(items, item => item.StartsWith("Fixture project (project)", StringComparison.Ordinal));
                    if (intent is "thread" or "goal_reasoning")
                        Assert.Contains(items, item => item.StartsWith("Fixture person (person)", StringComparison.Ordinal));
                    if (intent != "thread")
                        Assert.Contains(items, item => item.StartsWith("Fixture thread (thread)", StringComparison.Ordinal));
                    if (intent != "goal_reasoning")
                        Assert.Contains(items, item => item.StartsWith("Fixture goal (goal)", StringComparison.Ordinal));
                }
            }
        }

        foreach (var anchor in new[] { $"goal:{goal}", "thread:fixture-thread", "project:fixture-project" })
        {
            var walk = await client.GetFromJsonAsync<JsonObject>($"/timeline?anchor={anchor}");
            var linked = FindLine(walk!, "ev_fixture_recent");
            Assert.Contains(linked["links"]!.AsArray(), link => link!.GetValue<string>() == "fixture-project");
            Assert.Contains(linked["links"]!.AsArray(), link => link!.GetValue<string>() == personSlug);
        }
    }

    [MemFact]
    public async Task Portfolio_sweeps_named_canonical_goals_and_uses_the_latest_accepted_status()
    {
        await using var layer = await TestLayer.CreateAsync();
        var seed = await layer.Remember(Change("portfolio-goals-fixture", [
            NamedEntity("goal", "goal-a", "Fixture active"),
            NamedEntity("goal", "goal-b", "Fixture duplicate"),
            NamedEntity("goal", "goal-off", "Fixture dropped"),
            NamedEntity("goal", "goal-reject", "Fixture rejected"),
            NamedEntity("goal", "goal-retract", "Fixture retracted"),
            GoalStatus("goal-off", "active", "accepted"),
            GoalStatus("goal-off", "dropped", "accepted"),
            GoalStatus("goal-off", "paused", "proposed"),
        ]));
        await layer.Remember(Change("portfolio-review-fixture", [
            new JsonObject { ["op"] = "merge", ["a"] = "goal-a", ["b"] = "goal-b" },
            new JsonObject { ["op"] = "review", ["target"] = seed["results"]![3]!["statement"]!.DeepClone(), ["state"] = "rejected" },
            new JsonObject { ["op"] = "retract", ["target"] = seed["results"]![4]!["statement"]!.DeepClone() },
        ]));
        var id = await layer.Memory.RefToEntityAsync("goal-a", default);
        var recall = await layer.Memory.RecallAsync(new JsonObject { ["entities"] = new JsonArray(id) }, default);
        var canonical = recall["entities"]![0]!["canonical"]!.GetValue<string>();
        var dropped = await layer.Memory.RefToEntityAsync("goal-off", default);
        Assert.Equal(new[] { canonical, dropped }.Order(StringComparer.Ordinal), await layer.Memory.ListEntityIdsAsync("goal", default));

        await using var app = await StartAsync(layer);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-bearer");
        var obj = await client.GetFromJsonAsync<JsonObject>("/object?kind=goal&id=goal-off");
        Assert.Equal("dropped", obj!["frontmatter"]!["status"]!.GetValue<string>());
        using var response = await client.PostAsJsonAsync("/context-pack", new { intent = "portfolio" });
        response.EnsureSuccessStatusCode();
        var pack = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        var section = Assert.Single(pack["sections"]!.AsArray());
        Assert.Equal("portfolio", section!["section"]!.GetValue<string>());
        Assert.Single(section["items"]!.AsArray());
        Assert.DoesNotContain("Fixture dropped", section.ToJsonString());
    }

    [MemFact]
    public async Task Pack_points_match_only_recordings_linked_to_the_focus()
    {
        await using var layer = await TestLayer.CreateAsync();
        await layer.Remember(Change("pack-open-points-fixture", [
            NamedEntity("person", "fixture-person", "Fixture person"),
            NamedEntity("person", "fixture-unlinked", "Unlinked Fixture"),
            Event("ev_open_point_fixture", "2026-12-01", "Fixture recording", "fixture-person"),
        ]));
        var store = new PgOpenPointStore(EnrichmentConfig.From(new Dictionary<string, string?>()) with
        {
            PostgresDsn = layer.ConnectionString,
        });
        await store.EnsureSchemaAsync();
        await using var app = await StartAsync(layer, pointStore: store);
        await store.EnqueueAsync(Point("op_unrelated", "unrelated"));
        for (var i = 0; i < 7; i++)
            await store.EnqueueAsync(Point($"op_related_{i}", "fixture"));

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-bearer");
        foreach (var (intent, focus, count) in new[]
        {
            ("person_prep", "fixture-person", 5), ("person_prep", "Fixture person", 5), ("recall", "fixture-person", 5),
            ("person_prep", "fixture-unlinked", 0), ("recall", "Absent", 0), ("portfolio", null, 0),
        })
        {
            using var response = await client.PostAsJsonAsync("/context-pack", new { intent, focus });
            response.EnsureSuccessStatusCode();
            var pack = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
            var points = pack["open_points"]!.AsArray();
            Assert.Equal(count, points.Count);
            Assert.All(points, point => Assert.StartsWith("op_related_", point!["point_id"]!.GetValue<string>()));
            Assert.Contains($"{8 - count} more pending", pack["coverage"]!["deferred"]!.ToJsonString());
            if (count == 0 && intent != "portfolio")
                Assert.Contains("open points cannot be associated with the focus", pack["coverage"]!["gaps"]!.ToJsonString());
        }

        static OpenPoint Point(string id, string recording) =>
            new(id, OpenPointKind.Speaker, recording, "fixture-bundle", "Fixture question", Array.Empty<ScoredCandidate>());
    }

    [MemTheory]
    [InlineData("chat://fixture/conversation")]
    [InlineData("opencloud://fixture/document")]
    [InlineData("https://fixture.invalid/event")]
    public async Task All_pack_intents_can_cite_layer_events_with_private_sources(string source)
    {
        await using var layer = await TestLayer.CreateAsync();
        var ev = Event("ev_source_fixture", "2026-12-01", "Fixture movement", "fixture-person");
        ev["locator"] = new JsonObject { ["sources"] = new JsonArray(source) };
        var written = await layer.Remember(Change("pack-source-fixture", [
            NamedEntity("person", "fixture-person", "Fixture person"),
            NamedEntity("goal", "fixture-goal", "Fixture goal"),
            NamedEntity("thread", "thread:fixture", "Fixture thread"),
            ev,
        ]));
        var id = written["results"]![3]!["event"]!.GetValue<string>();

        var threadId = (await layer.Memory.RefToEntityAsync("thread:fixture", default))!;
        await layer.Remember(Change("pack-source-fixture-links", new[] { "fixture-goal", threadId }
            .Select(reference => new JsonObject
            {
                ["op"] = "relate", ["subject"] = id, ["predicate"] = "about", ["object"] = reference, ["basis"] = "declared",
            })));

        await using var app = await StartAsync(layer);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-bearer");
        foreach (var (intent, focus, section) in new[]
        {
            ("person_prep", "fixture-person", "interactions"), ("recall", "fixture-person", "interactions"),
            ("thread", "thread:fixture", "timeline_tail"), ("goal_reasoning", "fixture-goal", "evidence_timeline"),
            ("portfolio", null, "portfolio"),
        })
        {
            using var response = await client.PostAsJsonAsync("/context-pack", new { intent, focus });
            response.EnsureSuccessStatusCode();
            var pack = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
            var result = Assert.Single(pack["sections"]!.AsArray(), item => item!["section"]!.GetValue<string>() == section);
            var item = Assert.Single(result!["items"]!.AsArray());
            Assert.Contains("Fixture movement", item!["content"]!.GetValue<string>());
            Assert.Equal($"layer:event/{id}", item["source"]!.GetValue<string>());
        }
        var walk = await client.GetFromJsonAsync<JsonObject>("/timeline?anchor=global");
        Assert.Equal(source, FindLine(walk!, "ev_source_fixture")["source"]!.GetValue<string>());
    }

    [MemTheory]
    [InlineData(false, HttpStatusCode.BadGateway, "db_read_failed")]
    [InlineData(true, HttpStatusCode.GatewayTimeout, "timeout")]
    public async Task Layer_reads_return_content_free_database_errors(bool holdLock, HttpStatusCode status, string code)
    {
        await using var layer = await TestLayer.CreateAsync(migrate: holdLock);
        if (holdLock)
            await layer.Remember(Change("timeout-fixture", [NamedEntity("person", "fixture-person", "Fixture person")]));
        await using var conn = await layer.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        if (holdLock)
        {
            await using var statement = new NpgsqlCommand("lock table mem.ledger_head in access exclusive mode", conn, tx);
            await statement.ExecuteNonQueryAsync();
        }

        await using var app = await StartAsync(layer, holdLock ? TimeSpan.FromMilliseconds(500) : null);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-bearer");
        foreach (var path in new[] { "/object?kind=person&id=fixture-person", "/timeline?anchor=global", "/context-pack" })
        {
            using var response = path == "/context-pack"
                ? await client.PostAsJsonAsync(path, new { intent = "person_prep", focus = "fixture-person" })
                : await client.GetAsync(path);
            Assert.Equal(status, response.StatusCode);
            var error = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal(code, error["code"]!.GetValue<string>());
            Assert.DoesNotContain("fixture-person", error.ToJsonString());
            Assert.DoesNotContain("mem.", error.ToJsonString());
        }
    }

    private static JsonObject GoalStatus(string goal, string status, string review) => new()
    {
        ["op"] = "assert", ["subject"] = goal, ["predicate"] = "status", ["basis"] = "declared",
        ["value"] = new JsonObject { ["text"] = status }, ["review"] = review,
    };

    private static JsonNode FindLine(JsonObject result, string id) =>
        Assert.Single(result["lines"]!.AsArray(), line => line!["id"]!.GetValue<string>() == id)!;

    private static JsonObject Change(string key, IEnumerable<JsonObject> operations) => new()
    {
        ["idempotency_key"] = key,
        ["confirm"] = true,
        ["evidence"] = new JsonArray(new JsonObject
        {
            ["kind"] = "operator_statement", ["wording"] = "Fixture evidence", ["said_at"] = "2026-12-01",
        }),
        ["operations"] = new JsonArray(operations.Cast<JsonNode>().ToArray()),
    };

    private static JsonObject NamedEntity(string kind, string slug, string name) => new()
    {
        ["op"] = "assert", ["predicate"] = "name", ["basis"] = "declared",
        ["subject"] = new JsonObject
        {
            ["key"] = new JsonObject { ["ns"] = "slug", ["key"] = slug },
            ["create"] = new JsonObject { ["kind"] = kind },
        },
        ["value"] = new JsonObject { ["text"] = name },
    };

    private static JsonObject Event(string id, string date, string title, string person) => new()
    {
        ["op"] = "event", ["kind"] = "session", ["title"] = title, ["summary"] = "Fixture event summary",
        ["occurred"] = new JsonObject { ["at"] = date, ["precision"] = "day" },
        ["key"] = new JsonObject { ["ns"] = "legacy_event", ["key"] = id },
        ["participants"] = new JsonArray(person),
        ["locator"] = new JsonObject { ["sources"] = new JsonArray("rec://fixture") },
    };

    private static async Task<WebApplication> StartAsync(TestLayer layer, TimeSpan? readBudget = null, IOpenPointStore? pointStore = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new MemoryOptions { Enabled = true, Connection = layer.ConnectionString });
        builder.Services.AddSingleton<IMemory>(layer.Memory);
        builder.Services.AddSingleton<IV2Clock>(layer.Clock);
        builder.Services.AddSingleton<IIndexerSearch, FixtureIndex>();
        builder.Services.AddSingleton<IOpenPointStore>(pointStore ?? new InMemoryOpenPointStore());
        builder.Services.AddSingleton<IOpenPointsAuthGate>(new TokenOpenPointsAuthGate("fixture-bearer"));
        builder.Services.AddCervelloContextPack(EnrichmentConfig.From(new Dictionary<string, string?>()));
        var app = builder.Build();
        app.MapContextPack(30_000, readBudget);
        await app.StartAsync();
        return app;
    }

    private sealed class FixtureIndex : IIndexerSearch
    {
        public Task<IReadOnlyList<IndexerHit>> SearchAsync(string query, string? kind, int? limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IndexerHit>>((query == "Fixture Shared" || query.StartsWith("Question: ", StringComparison.Ordinal))
                ? [new IndexerHit("Fixture search result", "notes/fixture.md", "", 0.9, "rec://fixture", "document")] : []);
    }
}

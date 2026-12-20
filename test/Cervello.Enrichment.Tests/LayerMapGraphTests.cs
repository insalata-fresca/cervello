using System.Text.Json.Nodes;
using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Domain;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.Tests.Rewire;
using Cervello.Enrichment.V2;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cervello.Enrichment.Tests;

public sealed class LayerMapGraphTests
{
    [Theory]
    [InlineData(false, typeof(RepoMapGraph))]
    [InlineData(true, typeof(LayerMapGraph))]
    public void Composition_uses_the_memory_switch(bool enabled, Type adapter)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMemory>(new FakeMemory());
        services.AddSingleton(MemoryOptions.From(key => key == "CERVELLO_MEM_ENABLED" ? enabled.ToString() : null));
        services.AddCervelloContextPack(EnrichmentConfig.From(new Dictionary<string, string?>()));
        using var provider = services.BuildServiceProvider();
        Assert.IsType(adapter, provider.GetRequiredService<IMapGraph>());
    }

    [Fact]
    public async Task Timeline_caps_results_and_keeps_precision_source_and_legacy_id()
    {
        var row = new EventRow("e_test", new DateTime(2026, 11, 1), "month", "decision", "Fixture decision",
            "Fixture summary", "ev_fixture", ["m_fixture", "m_fixture"], 1, "", "other", "fixture",
            "rec://document", new JsonObject { ["sources"] = new JsonArray("rec://cited") })
            { AboutRefs = ["fixture-about"] };
        var memory = new FakeMemory { EventRowsOverride = Enumerable.Repeat(row, 201).ToList() };
        var graph = new LayerMapGraph(memory, new FixedV2Clock(new DateTime(2026, 12, 2)));

        var result = await graph.ReadTimelineAsync("global", null, null, default);
        Assert.NotNull(result);
        Assert.True(result.Truncated);
        Assert.Equal(200, result.Entries.Count);
        Assert.Equal(await memory.HeadAsync(default), result.Revision);
        var entry = result.Entries[0];
        Assert.Equal("2026-11", entry.Line.Date);
        Assert.Equal("Fixture decision", entry.Line.Fact);
        Assert.Equal("rec://cited", entry.Line.Source);
        Assert.Equal(["fixture-about", "m_fixture"], entry.Line.Links);
        Assert.Equal("ev_fixture", entry.Id);
        Assert.Equal("decision", entry.Kind);
        Assert.Equal("Fixture summary", entry.Text);
    }

    [Fact]
    public async Task Typed_timeline_anchors_check_kind_without_recalling_the_entity()
    {
        var memory = new FakeMemory
        {
            RecallOverride = _ => throw new InvalidOperationException("Timeline must not use recall"),
        };
        var reference = memory.Entity("project");
        var graph = new LayerMapGraph(memory, new FixedV2Clock(new DateTime(2026, 12, 2)));

        Assert.NotNull(await graph.ReadTimelineAsync($"project:{reference}", null, null, default));
        Assert.Null(await graph.ReadTimelineAsync($"person:{reference}", null, null, default));
    }

    [Fact]
    public async Task Declared_neighbours_precede_event_neighbours_and_merged_ids_share_the_cap()
    {
        var memory = new FakeMemory();
        var focus = memory.Entity("thread");
        var goals = Enumerable.Range(0, 25).Select(_ => memory.Entity("goal")).Order(StringComparer.Ordinal).ToArray();
        var declared = goals[^1];
        var merged = goals[0];
        var row = new EventRow("e_test", new DateTime(2026, 12, 1), "day", "decision", "Fixture decision",
            null, null, [], 1, "", "other", "fixture") { AboutRefs = goals.Reverse().Append(focus).ToArray() };
        memory.EventRowsOverride = [row, row];
        memory.RecallOverride = request => NeighbourRecall(memory, request,
            new JsonArray(new JsonObject
            {
                ["kind"] = "goal", ["entity"] = declared, ["via"] = new JsonObject { ["predicate"] = "part_of" },
            }), id => id == merged ? declared : id);
        var graph = new LayerMapGraph(memory, new FixedV2Clock(new DateTime(2026, 12, 2)));

        var neighbours = await graph.NeighboursAsync(MapObjectKind.Thread, focus);
        Assert.Equal(goals.Skip(1).Take(19).Prepend(declared), neighbours.Select(n => n.Slug));
    }

    [Fact]
    public async Task Candidate_identity_links_are_not_involved_neighbours()
    {
        var memory = new FakeMemory();
        var focus = memory.Entity("person");
        var manager = memory.Entity("person");
        var duplicate = memory.Entity("person");
        var related = new JsonArray(
            new JsonObject { ["kind"] = "person", ["entity"] = duplicate, ["via"] = new JsonObject { ["predicate"] = "same_as" } },
            new JsonObject { ["kind"] = "person", ["entity"] = manager, ["via"] = new JsonObject { ["predicate"] = "reports_to" } });
        memory.RecallOverride = request => NeighbourRecall(memory, request, related, id => id);
        var graph = new LayerMapGraph(memory, new FixedV2Clock(new DateTime(2026, 12, 2)));
        Assert.Equal([new GraphNeighbour(MapObjectKind.Person, manager)],
            await graph.NeighboursAsync(MapObjectKind.Person, focus));
    }

    private static JsonObject NeighbourRecall(FakeMemory memory, JsonObject request, JsonArray related, Func<string, string> canonical) =>
        new()
        {
            ["entities"] = new JsonArray(request["entities"]!.AsArray().Select(node =>
            {
                var id = node!.GetValue<string>();
                return (JsonNode)new JsonObject { ["entity"] = id, ["canonical"] = canonical(id), ["kind"] = memory.Kinds[id] };
            }).ToArray()),
            ["related"] = request["depth"]!.GetValue<int>() == 1 ? related.DeepClone() : new JsonArray(),
        };

    [Fact]
    public void Render_keeps_notes_verbatim_and_deduplicates_evidence()
    {
        var recall = JsonNode.Parse("""
            {"kind":"project","display_name":"Fixture project","resolved":{
              "alias":[{"value":{"text":"Fixture alias"}}],"self":[{"value":{"none":true}}]},
             "statements":{
              "note":[{"value":{"text":"First line\n\n  second line"},
                       "basis":"declared","certainty":"firm","review":"accepted","time":{"class":"unknown"},"evidence":[{"id":"n_fixture"}]}],
              "hypothesis":[{"polarity":"negated","value":{"literal":false},
                       "basis":"inferred","certainty":"tentative","review":"accepted","time":{"class":"possible"},"evidence":[{"id":"n_fixture"}]}],
              "same_as":[{"value":{"entity":"e_candidate"},"review":"proposed",
                       "retracted":[{"from":"2026-11-10","to":"2026-11-12"},{"from":"2026-12-01","to":null}],
                       "basis":"declared","certainty":"firm","time":{"class":"unknown"}}]},
             "events":{"recent":[{"occurred_at":"2026-12-01T09:15","title":"Fixture event"}]}}
            """)!.AsObject();

        var rendered = LayerObjectRender.Entity("fixture-project", recall);
        Assert.Equal("project", rendered.Kind);
        Assert.Equal("fixture-project", rendered.Id);
        Assert.Equal("Fixture project", rendered.Frontmatter["name"]);
        Assert.Equal("Fixture alias", rendered.Frontmatter["aliases"]);
        Assert.Equal("none", rendered.Frontmatter["self"]);
        Assert.DoesNotContain("hypothesis", rendered.Frontmatter.Keys);
        Assert.Contains("First line\n\n  second line", rendered.BodyMarkdown);
        Assert.Contains("hypothesis: not false (inferred, tentative, possible)", rendered.BodyMarkdown);
        Assert.Contains("candidate identity link [proposed] [retracted: 2026-11-10 to 2026-11-12, 2026-12-01 to open]",
            rendered.BodyMarkdown);
        Assert.DoesNotContain("same_as:", rendered.BodyMarkdown);
        Assert.Contains("2026-12-01T09:15 \u2014 Fixture event", rendered.BodyMarkdown);
        Assert.Equal(["layer:evidence/n_fixture"], rendered.Sources);
    }
}

using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Domain;
using Cervello.Enrichment.Pipeline;
using Cervello.Enrichment.Ports;
using Xunit;

namespace Cervello.Enrichment.Tests;

/// <summary>
/// The blocks of a context pack that sit OUTSIDE the char budget.
///
/// <para><b>The measured failure.</b> <c>cervello_context_pack</c> documents a default budget of
/// 30,000 characters and promises to stop at a section boundary rather than overrun it. A live call
/// returned 426,499 characters - fourteen times the stated bound - and the bounding loop was not at
/// fault. <c>sections</c> was budgeted correctly all along; <c>open_points</c> folded in the ENTIRE
/// pending queue and <c>delta.new_evidence</c> walked every goal's whole timeline since the
/// caller's last look, and neither was counted or capped.</para>
///
/// <para>Counting them against the budget would have been the wrong fix: they are mandatory
/// metadata, so charging them would silently evict the retrieved context the caller actually asked
/// for. Each takes its own cap and declares the remainder in <c>coverage.deferred</c> - the design's
/// existing channel for "this exists and was not pulled" - so the elision is visible rather than
/// merely absent.</para>
/// </summary>
public sealed class ContextPackBoundsTests
{
    private const string Caller = "bearer:test";
    private const string Bundle = "2026-07-01-standup";
    private const string Rec = "rec-2026-07-01-standup";

    private sealed class FakeGraph : IMapGraph
    {
        public Dictionary<string, MapObject> Objects { get; } = new();
        public Dictionary<string, List<TimelineLine>> Timelines { get; } = new();
        public List<string> Goals { get; } = new();

        public Task<MapObject?> GetObjectAsync(MapObjectKind kind, string slug, CancellationToken ct = default) =>
            Task.FromResult(Objects.TryGetValue($"{kind}:{slug}", out var o) ? o : null);

        public Task<IReadOnlyList<TimelineLine>> WalkTimelineAsync(string anchor, string? from, string? to, CancellationToken ct = default)
        {
            var lines = Timelines.TryGetValue(anchor, out var l) ? l : new List<TimelineLine>();
            IEnumerable<TimelineLine> f = lines;
            if (!string.IsNullOrEmpty(from)) f = f.Where(x => string.CompareOrdinal(x.Date, from) >= 0);
            return Task.FromResult<IReadOnlyList<TimelineLine>>(f.OrderByDescending(x => x.Date, StringComparer.Ordinal).ToList());
        }

        public Task<IReadOnlyList<GraphNeighbour>> NeighboursAsync(MapObjectKind kind, string slug, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GraphNeighbour>>(new List<GraphNeighbour>());

        public Task<IReadOnlyList<string>> ListGoalSlugsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(Goals);
    }

    private sealed class FakeIndex : IIndexerSearch
    {
        public Task<IReadOnlyList<IndexerHit>> SearchAsync(string query, string? kind, int? limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<IndexerHit>>(new List<IndexerHit>());
    }

    private static MapObject Goal(string slug) => new(
        MapObjectKind.Goal, slug,
        new Dictionary<string, string> { ["type"] = "goal", ["name"] = slug, ["status"] = "active" },
        $"# {slug}\n\n## Stato\non track\n\n## Movimento\n",
        new[] { $"map/goals/{slug}.md" });

    private static OpenPoint Point(string id) =>
        new(id, OpenPointKind.Speaker, Rec, Bundle, $"which enrolled person is {id}?",
            new[] { new ScoredCandidate("gaspard", 0.5, "voice") }, mergedSpeaker: "s1");

    // ── open-points piggyback ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_large_pending_queue_does_not_flood_the_pack()
    {
        var ops = new InMemoryOpenPointStore();
        for (var i = 1; i <= 400; i++) await ops.EnqueueAsync(Point($"op_{i:D4}"));
        var assembler = new ContextPackAssembler(new FakeIndex(), new FakeGraph(), ops, new InMemoryDeltaCursorStore());

        var pack = await assembler.AssembleAsync(new PackRequest(PackIntent.Recall, $"rec://{Rec}", 30_000, null, Caller));

        Assert.Equal(5, pack.OpenPoints.Count);
        Assert.Contains(pack.Coverage.Deferred, d => d.StartsWith("open_points (", StringComparison.Ordinal));
        Assert.Contains(pack.Coverage.Deferred, d => d.Contains("395 more pending", StringComparison.Ordinal));
        Assert.Contains(pack.Coverage.Deferred, d => d.Contains("cervello_open_points_list", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_queue_within_the_cap_is_carried_whole_and_nothing_is_deferred()
    {
        var ops = new InMemoryOpenPointStore();
        for (var i = 1; i <= 4; i++) await ops.EnqueueAsync(Point($"op_{i:D4}"));
        var assembler = new ContextPackAssembler(new FakeIndex(), new FakeGraph(), ops, new InMemoryDeltaCursorStore());

        var pack = await assembler.AssembleAsync(new PackRequest(PackIntent.Recall, $"rec://{Rec}", 30_000, null, Caller));

        Assert.Equal(4, pack.OpenPoints.Count);
        Assert.DoesNotContain(pack.Coverage.Deferred, d => d.StartsWith("open_points (", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_whole_pack_stays_small_even_against_a_huge_queue()
    {
        // The end-to-end property the 426,499-char response violated.
        var ops = new InMemoryOpenPointStore();
        for (var i = 1; i <= 800; i++) await ops.EnqueueAsync(Point($"op_{i:D4}"));
        var assembler = new ContextPackAssembler(new FakeIndex(), new FakeGraph(), ops, new InMemoryDeltaCursorStore());

        var pack = await assembler.AssembleAsync(new PackRequest(PackIntent.Recall, "anything", 30_000, null, Caller));
        var wire = System.Text.Json.JsonSerializer.Serialize(pack);

        Assert.True(wire.Length < 30_000, $"serialized pack was {wire.Length} chars against a 30,000 budget");
    }

    // ── delta evidence ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_long_absence_does_not_replay_every_timeline_line()
    {
        var graph = new FakeGraph();
        graph.Goals.Add("g1");
        graph.Objects["Goal:g1"] = Goal("g1");
        graph.Timelines["goal:g1"] = Enumerable.Range(1, 300)
            .Select(i => new TimelineLine($"2026-01-{(i % 28) + 1:D2}", $"movement line {i}", Array.Empty<string>(), "map/goals/g1.md"))
            .ToList();

        var cursor = new InMemoryDeltaCursorStore();
        await cursor.AdvanceAsync(Caller, PackIntent.GoalReasoning.ToString(), "2020-01-01", default);
        var assembler = new ContextPackAssembler(new FakeIndex(), graph, new InMemoryOpenPointStore(), cursor);

        var pack = await assembler.AssembleAsync(new PackRequest(PackIntent.GoalReasoning, "g1", 30_000, null, Caller));

        Assert.NotNull(pack.Delta);
        Assert.Equal(50, pack.Delta!.NewEvidence.Count);
        Assert.Contains(pack.Coverage.Deferred, d => d.StartsWith("delta.new_evidence (", StringComparison.Ordinal));
        Assert.Contains(pack.Coverage.Deferred, d => d.Contains("250 older line(s) omitted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_delta_keeps_the_most_recent_lines()
    {
        // A delta answers "what moved lately", so dropping the newest lines would invert its point.
        var graph = new FakeGraph();
        graph.Goals.Add("g1");
        graph.Objects["Goal:g1"] = Goal("g1");
        graph.Timelines["goal:g1"] = Enumerable.Range(1, 120)
            .Select(i => new TimelineLine($"2026-{(i % 12) + 1:D2}-{(i % 28) + 1:D2}", $"line {i}", Array.Empty<string>(), "map/goals/g1.md"))
            .ToList();

        var cursor = new InMemoryDeltaCursorStore();
        await cursor.AdvanceAsync(Caller, PackIntent.GoalReasoning.ToString(), "2020-01-01", default);
        var assembler = new ContextPackAssembler(new FakeIndex(), graph, new InMemoryOpenPointStore(), cursor);

        var pack = await assembler.AssembleAsync(new PackRequest(PackIntent.GoalReasoning, "g1", 30_000, null, Caller));

        var kept = pack.Delta!.NewEvidence.Select(e => e.Date).ToList();
        var newestDropped = graph.Timelines["goal:g1"]
            .Select(l => l.Date)
            .OrderByDescending(d => d, StringComparer.Ordinal)
            .Skip(50)
            .First();
        Assert.All(kept, d => Assert.True(string.CompareOrdinal(d, newestDropped) >= 0,
            $"kept a line dated {d}, older than a dropped one dated {newestDropped}"));
    }
}

using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Domain;
using Cervello.Enrichment.Pipeline;
using Cervello.Enrichment.Ports;
using Xunit;

namespace Cervello.Enrichment.Tests;

/// <summary>
/// Paging on the pending open-points queue.
///
/// <para><b>What these guard.</b> <c>cervello_open_points_list</c> had no bound of any kind - not a
/// default limit, no parameter - against a queue that grows monotonically as the pipeline escalates
/// questions. One live call returned 806,028 characters. These tests pin the three properties that
/// make the bounded version trustworthy rather than merely smaller: a page never exceeds its limit,
/// walking the cursor visits every point exactly once, and <c>Total</c> always describes the whole
/// filtered queue so a caller can tell a page from the lot.</para>
/// </summary>
public sealed class OpenPointsPagingTests
{
    private const string Token = "test-open-points-token";
    private const string Bundle = "2026-07-01-standup";
    private const string Rec = "rec-2026-07-01-standup";

    private static OpenPoint Point(string id, int ageMinutes, OpenPointKind kind = OpenPointKind.Speaker, string rec = Rec) =>
        new OpenPoint(id, kind, rec, Bundle, $"question for {id}",
            new[] { new ScoredCandidate("gaspard", 0.5, "voice") }, mergedSpeaker: "s1")
        {
            // Explicit, distinct timestamps: the queue's sort key is (CreatedAt, PointId), and a
            // test that let them all default to "now" would silently be testing the id tie-break.
            CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(ageMinutes),
        };

    private static async Task<InMemoryOpenPointStore> SeedAsync(int count)
    {
        var store = new InMemoryOpenPointStore();
        // Enqueued newest-first on purpose, so a passing test cannot be explained by insertion order.
        for (var i = count; i >= 1; i--)
            await store.EnqueueAsync(Point($"op_{i:D3}", i));
        return store;
    }

    private static OpenPointsService Service(InMemoryOpenPointStore store)
    {
        var writer = new CervelloGraphWriter(new FakeMapPrWriter(), new FakeLinkResolver("gaspard"), new FakePinStore());
        var allowlist = new EnrollmentAllowlist(Array.Empty<string>());
        return new OpenPointsService(
            new TokenOpenPointsAuthGate(Token), store, new FakeAccessLog(), writer,
            new InMemoryCorrectionMapStore(), new VoiceprintEnrollment(new InMemoryVoiceprintStore(allowlist)),
            allowlist, new FakeEnrollmentSourceProvider());
    }

    // ── store-level paging ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Page_is_bounded_by_limit_and_reports_the_full_total()
    {
        var store = await SeedAsync(50);

        var page = await store.ListPendingPageAsync(null, null, limit: 20, after: null);

        Assert.Equal(20, page.Items.Count);
        // The distinction the unbounded version could not express: 20 shown, 50 pending.
        Assert.Equal(50, page.Total);
        Assert.NotNull(page.NextCursor);
    }

    [Fact]
    public async Task Page_is_ordered_oldest_first_regardless_of_insertion_order()
    {
        var store = await SeedAsync(5);

        var page = await store.ListPendingPageAsync(null, null, limit: 5, after: null);

        Assert.Equal(new[] { "op_001", "op_002", "op_003", "op_004", "op_005" },
            page.Items.Select(p => p.PointId).ToArray());
    }

    [Fact]
    public async Task Walking_the_cursor_visits_every_point_exactly_once()
    {
        var store = await SeedAsync(47);

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await store.ListPendingPageAsync(null, null, limit: 10, after: cursor);
            seen.AddRange(page.Items.Select(p => p.PointId));
            cursor = page.NextCursor;
            Assert.Equal(47, page.Total); // total is stable across the walk, not a per-page count
            pages++;
            Assert.True(pages <= 10, "cursor walk failed to terminate");
        } while (cursor is not null);

        Assert.Equal(47, seen.Count);
        Assert.Equal(47, seen.Distinct(StringComparer.Ordinal).Count()); // no repeats
        Assert.Equal(Enumerable.Range(1, 47).Select(i => $"op_{i:D3}"), seen); // no gaps
    }

    [Fact]
    public async Task Last_page_has_no_next_cursor()
    {
        var store = await SeedAsync(10);

        var page = await store.ListPendingPageAsync(null, null, limit: 10, after: null);

        // Absence of a cursor is the end-of-collection signal; a cursor here would loop a caller.
        Assert.Null(page.NextCursor);
        Assert.Equal(10, page.Items.Count);
    }

    [Fact]
    public async Task Points_enqueued_behind_the_cursor_do_not_displace_the_page_boundary()
    {
        var store = await SeedAsync(10);
        var first = await store.ListPendingPageAsync(null, null, limit: 5, after: null);

        // A new point lands at the HEAD of the queue (older than everything) mid-walk. An offset
        // cursor would shift by one here and re-serve op_005; a keyset cursor cannot.
        await store.EnqueueAsync(Point("op_000", 0));

        var second = await store.ListPendingPageAsync(null, null, limit: 5, after: first.NextCursor);

        Assert.DoesNotContain("op_000", second.Items.Select(p => p.PointId));
        Assert.Equal(new[] { "op_006", "op_007", "op_008", "op_009", "op_010" },
            second.Items.Select(p => p.PointId).ToArray());
        Assert.Equal(11, second.Total); // the newcomer IS counted
    }

    [Fact]
    public async Task Total_reflects_the_filters_not_the_whole_queue()
    {
        var store = new InMemoryOpenPointStore();
        for (var i = 1; i <= 6; i++)
            await store.EnqueueAsync(Point($"op_s{i}", i, OpenPointKind.Speaker));
        for (var i = 1; i <= 4; i++)
            await store.EnqueueAsync(Point($"op_c{i}", 100 + i, OpenPointKind.Correction));

        var page = await store.ListPendingPageAsync(null, OpenPointKind.Correction, limit: 2, after: null);

        Assert.Equal(2, page.Items.Count);
        Assert.Equal(4, page.Total); // 4 corrections, not 10 points
        Assert.All(page.Items, p => Assert.Equal(OpenPointKind.Correction, p.Kind));
    }

    [Fact]
    public async Task Resolved_points_leave_the_queue_and_the_total()
    {
        var store = await SeedAsync(5);
        await store.ResolveAsync("op_002", OpenPointResolution.DismissedBy("ans_1"));

        var page = await store.ListPendingPageAsync(null, null, limit: 10, after: null);

        Assert.Equal(4, page.Total);
        Assert.DoesNotContain("op_002", page.Items.Select(p => p.PointId));
    }

    [Fact]
    public async Task A_garbled_cursor_is_rejected_rather_than_restarting_the_queue()
    {
        var store = await SeedAsync(5);

        // Silently restarting would look like a successful page and re-serve rows the caller has.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.ListPendingPageAsync(null, null, limit: 5, after: "not-a-cursor!!"));
        Assert.Equal("invalid_cursor", ex.Message);
    }

    // ── cursor encoding ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Cursor_round_trips_its_position()
    {
        var point = Point("op_042", 42);

        Assert.True(OpenPointCursor.TryDecode(OpenPointCursor.Encode(point), out var ts, out var id));

        Assert.Equal("op_042", id);
        Assert.Equal(point.CreatedAt!.Value.ToUnixTimeMilliseconds(), ts.ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!!!")]
    [InlineData("bm90LWEtY3Vyc29y")]  // base64 of "not-a-cursor" - decodes, but has no separator
    [InlineData("fG9wXzE=")]          // "|op_1" - empty timestamp
    [InlineData("MTIzfA==")]          // "123|" - empty point id
    [InlineData("LTF8b3BfMQ==")]      // "-1|op_1" - negative timestamp
    public void Malformed_cursors_are_refused(string cursor)
    {
        Assert.False(OpenPointCursor.TryDecode(cursor, out _, out _));
    }

    [Fact]
    public void A_point_id_containing_the_separator_still_round_trips()
    {
        // The id is everything after the FIRST separator, so an id with a pipe is not corrupted.
        var point = Point("op_a|b", 7);

        Assert.True(OpenPointCursor.TryDecode(OpenPointCursor.Encode(point), out _, out var id));

        Assert.Equal("op_a|b", id);
    }

    // ── service-level clamping ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Service_defaults_to_twenty_per_page()
    {
        var store = await SeedAsync(40);

        var page = await Service(store).ListPageAsync(Token);

        Assert.Equal(OpenPointsService.DefaultPageLimit, page.OpenPoints.Count);
        Assert.Equal(20, page.OpenPoints.Count);
        Assert.Equal(40, page.Total);
    }

    [Fact]
    public async Task Service_clamps_an_oversized_limit_to_the_ceiling()
    {
        var store = await SeedAsync(250);

        // Clamped, not refused: the cap exists so no single call can return the whole queue, and an
        // error would only send the caller back at exactly the maximum anyway.
        var page = await Service(store).ListPageAsync(Token, limit: 100_000);

        Assert.Equal(OpenPointsService.MaxPageLimit, page.OpenPoints.Count);
        Assert.Equal(250, page.Total);
        Assert.NotNull(page.NextCursor);
    }

    [Fact]
    public async Task Service_requires_a_valid_bearer_before_touching_the_store()
    {
        var store = await SeedAsync(3);

        await Assert.ThrowsAsync<OpenPointsUnauthorizedException>(
            () => Service(store).ListPageAsync("wrong-token"));
    }
}

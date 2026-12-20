using Cervello.Enrichment.Domain;
using Cervello.Enrichment.Ports;

namespace Cervello.Enrichment.Adapters;

/// <summary>
/// In-memory <see cref="IOpenPointStore"/> for tests (mirrors the engine host <c>open_points</c> table's
/// contract). Idempotent on point id so a re-run of apply is a no-op; resolution is single-shot so
/// an answered point cannot be double-applied. Never git.
/// </summary>
public sealed class InMemoryOpenPointStore : IOpenPointStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, OpenPoint> _points = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OpenPointResolution> _resolved = new(StringComparer.Ordinal);

    public Task<bool> EnqueueAsync(OpenPoint point, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(point);
        lock (_lock)
        {
            if (_points.ContainsKey(point.PointId)) return Task.FromResult(false);
            // Stamp the queue sort key if the caller did not carry one, mirroring the Postgres
            // `created_at DEFAULT now()`. Without it this double would order differently from the
            // real adapter and every paging test would prove nothing about production.
            _points[point.PointId] = point.CreatedAt is null
                ? point with { CreatedAt = DateTimeOffset.UtcNow }
                : point;
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<OpenPoint>> ListPendingAsync(string? recordingId = null, CancellationToken ct = default)
    {
        lock (_lock)
        {
            IReadOnlyList<OpenPoint> result = PendingOrdered(recordingId, kind: null).ToList();
            return Task.FromResult(result);
        }
    }

    public Task<OpenPointPage> ListPendingPageAsync(
        string? recordingId,
        OpenPointKind? kind,
        int limit,
        string? after,
        CancellationToken ct = default)
    {
        if (limit < 1) limit = 1;

        DateTimeOffset afterTs = default;
        var afterId = "";
        if (after is not null && !OpenPointCursor.TryDecode(after, out afterTs, out afterId))
            throw new InvalidOperationException("invalid_cursor");

        lock (_lock)
        {
            var matching = PendingOrdered(recordingId, kind).ToList();
            var total = matching.Count;

            IEnumerable<OpenPoint> window = matching;
            if (after is not null)
            {
                // Strictly after (createdAt, pointId) - the same total order the Postgres row-value
                // comparison applies.
                window = matching.Where(p =>
                {
                    var ts = p.CreatedAt ?? DateTimeOffset.UnixEpoch;
                    if (ts > afterTs) return true;
                    if (ts < afterTs) return false;
                    return string.CompareOrdinal(p.PointId, afterId) > 0;
                });
            }

            var page = window.Take(limit + 1).ToList();
            var hasMore = page.Count > limit;
            if (hasMore) page.RemoveAt(page.Count - 1);
            var next = hasMore && page.Count > 0 ? OpenPointCursor.Encode(page[^1]) : null;
            return Task.FromResult(new OpenPointPage(page, next, total));
        }
    }

    /// <summary>Pending points matching the filters, in the queue's total order (oldest first).</summary>
    private IEnumerable<OpenPoint> PendingOrdered(string? recordingId, OpenPointKind? kind) =>
        _points.Values
            .Where(p => !_resolved.ContainsKey(p.PointId))
            .Where(p => recordingId is null || MatchesRecording(p, recordingId))
            .Where(p => kind is null || p.Kind == kind)
            .OrderBy(p => p.CreatedAt ?? DateTimeOffset.UnixEpoch)
            .ThenBy(p => p.PointId, StringComparer.Ordinal);

    public Task<OpenPoint?> GetAsync(string pointId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _points.TryGetValue(pointId, out var p);
            return Task.FromResult(p);
        }
    }

    public Task<bool> ResolveAsync(string pointId, OpenPointResolution resolution, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        lock (_lock)
        {
            if (!_points.ContainsKey(pointId)) return Task.FromResult(false);
            if (_resolved.ContainsKey(pointId)) return Task.FromResult(false); // already resolved - double-apply guard
            _resolved[pointId] = resolution;
            return Task.FromResult(true);
        }
    }

    public Task<bool> IsResolvedAsync(string pointId, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(_resolved.ContainsKey(pointId));
    }

    private static bool MatchesRecording(OpenPoint p, string recordingId)
    {
        // Accept either the bare id or a rec:// form on either side.
        var a = p.RecordingId.StartsWith("rec://", StringComparison.Ordinal) ? p.RecordingId["rec://".Length..] : p.RecordingId;
        var b = recordingId.StartsWith("rec://", StringComparison.Ordinal) ? recordingId["rec://".Length..] : recordingId;
        return string.Equals(a, b, StringComparison.Ordinal);
    }
}

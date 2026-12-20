using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cervello.Enrichment.Domain;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Adapters;

/// <summary>The legacy map read surface backed by the knowledge layer.</summary>
public sealed class LayerMapGraph(IMemory memory, IV2Clock clock) : IMapGraph
{
    private const int TimelineLimit = 200;
    private const int RecentLimit = 10;
    private const int NeighbourLimit = 20;
    private static readonly Regex TypedRef = new(@"\A([a-z_]+):(\S+)\z", RegexOptions.CultureInvariant);

    public Task<long> HeadAsync(CancellationToken ct) => memory.HeadAsync(ct);

    public async Task<MapObject?> GetObjectAsync(MapObjectKind kind, string slug, CancellationToken ct = default)
    {
        var obj = await ReadObjectAsync(KindName(kind), slug, ct, includeDetails: false);
        return obj is null ? null : new MapObject(kind, obj.Id, obj.Frontmatter, obj.BodyMarkdown, obj.Sources);
    }

    public async Task<LayerObject?> ReadObjectAsync(string kind, string reference, CancellationToken ct, bool includeDetails = true)
    {
        if (kind == "timeline" && reference == "global")
        {
            var rows = await memory.EventsAsync(null, DateTime.MinValue, clock.NowLocal, null, null, RecentLimit, true, ct);
            if (rows.Count == 0) return null;
            return new LayerObject(kind, reference, new Dictionary<string, string> { ["name"] = "Timeline" },
                LayerObjectRender.EventMarkdown(rows.Select(row => (EventDate(row), row.Title, row.Summary))),
                rows.SelectMany(EventSources).Where(IsObjectSource).Distinct(StringComparer.Ordinal).ToArray());
        }

        var id = await ResolveRefAsync(kind, reference, ct);
        if (id is null) return null;
        var recall = await RecallAsync(id, 0, ct);
        var entity = Entity(recall);
        if (!includeDetails) return LayerObjectRender.Entity(reference, entity);

        var revision = recall["revision"]!.GetValue<long>();
        var names = await ReadValueNamesAsync(entity, revision, ct);
        var sources = await ReadEvidenceRefsAsync(entity, revision, ct);
        return LayerObjectRender.Entity(reference, entity, names, sources) with
        {
            Sources = sources.Values.Where(IsObjectSource).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
        };
    }

    public async Task<IReadOnlyList<TimelineLine>> WalkTimelineAsync(string anchor, string? from, string? to, CancellationToken ct = default)
    {
        var range = Window(from, to);
        var target = await ResolveAnchorAsync(anchor, ct);
        if (!target.Found) return [];
        var rows = await ReadEventsAsync(target.EntityId, range, TimelineLimit, ct);
        var lines = new List<TimelineLine>(rows.Count);
        var references = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
            lines.Add((await ToLineAsync(row, references, ct)) with { Source = PackEventSource(row) });
        return lines;
    }

    public async Task<LayerTimeline?> ReadTimelineAsync(string anchor, string? from, string? to, CancellationToken ct)
    {
        var range = Window(from, to);
        var target = await ResolveAnchorAsync(anchor, ct);
        if (!target.Found) return null;
        var rows = await ReadEventsAsync(target.EntityId, range, TimelineLimit + 1, ct);
        if (rows is not EventSnapshotRows snapshot)
            throw new V2Exception(502, "upstream", "event_revision_missing", "event read revision unavailable");
        var entries = new List<LayerTimelineEntry>(System.Math.Min(rows.Count, TimelineLimit));
        var references = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows.Take(TimelineLimit))
        {
            var line = await ToLineAsync(row, references, ct);
            entries.Add(new LayerTimelineEntry(line, row.LegacyKey ?? row.EventId, row.Kind, row.Summary ?? ""));
        }
        return new LayerTimeline(entries, rows.Count > TimelineLimit, snapshot.Revision);
    }

    public async Task<IReadOnlyList<GraphNeighbour>> NeighboursAsync(MapObjectKind kind, string slug, CancellationToken ct = default)
    {
        var neighbours = await ReadNeighboursAsync(KindName(kind), slug, ct);
        return neighbours.Where(n => n.Kind is "person" or "thread" or "goal")
            .Select(n => new GraphNeighbour(Enum.Parse<MapObjectKind>(n.Kind, ignoreCase: true), n.Id)).ToArray();
    }

    internal async Task<IReadOnlyList<LayerObject>> ReadNeighboursAsync(string kind, string reference, CancellationToken ct)
    {
        var id = await ResolveRefAsync(kind, reference, ct);
        if (id is null) return [];

        var recall = await RecallAsync(id, 1, ct);
        var focus = Entity(recall);
        var canonical = ReadString(focus, "canonical") ?? id;
        var focusIds = (focus["identity"]?["merged_from"] as JsonArray ?? []).Select(n => n!.GetValue<string>())
            .Append(canonical).Append(id).ToHashSet(StringComparer.Ordinal);
        var declared = Objects(recall["related"])
            .Where(r => r["via"]?["predicate"]?.GetValue<string>() != "same_as" &&
                ReadString(r, "kind") is "person" or "thread" or "goal")
            .Select(r => (Id: ReadString(r, "entity")!, Participant: (bool?)null));

        var neighbours = new List<LayerObject>();
        var seen = new HashSet<string>(focusIds, StringComparer.Ordinal);
        var now = clock.NowLocal;
        var events = await ReadEventsAsync(id, (now.AddDays(-90), now), RecentLimit, ct);
        var targets = declared.Concat(EventNeighbourRefs(events, kind, focusIds)).Distinct();
        foreach (var batch in targets.Where(t => !seen.Contains(t.Id)).Chunk(10))
        {
            var entities = await RecallAsync(batch.Select(t => t.Id).Distinct(StringComparer.Ordinal), 0, ct);
            var blocks = Objects(entities["entities"]).ToDictionary(e => ReadString(e, "entity")!, StringComparer.Ordinal);
            foreach (var (target, participant) in batch)
            {
                if (!blocks.TryGetValue(target, out var entity)) continue;
                var targetKind = ReadString(entity, "kind");
                var targetId = ReadString(entity, "canonical") ?? target;
                if (targetKind is null or "event" || (participant is bool person && person != (targetKind == "person")) ||
                    !seen.Add(targetId)) continue;
                neighbours.Add(LayerObjectRender.Entity(targetId, entity));
                if (neighbours.Count == NeighbourLimit) return neighbours;
            }
        }
        return neighbours;
    }

    private static IEnumerable<(string Id, bool? Participant)> EventNeighbourRefs(
        IReadOnlyList<EventRow> events, string kind, HashSet<string> focusIds)
    {
        foreach (var row in events)
        {
            foreach (var target in row.AboutRefs.Order(StringComparer.Ordinal))
                yield return (target, false);
            if (kind is ("thread" or "goal") && row.AboutRefs.Any(focusIds.Contains))
                foreach (var participant in row.PeopleRefs.Where(p => p.StartsWith("e_", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
                    yield return (participant, true);
        }
    }

    public Task<IReadOnlyList<string>> ListGoalSlugsAsync(CancellationToken ct = default) =>
        memory.ListEntityIdsAsync("goal", ct);

    // The caller gets the id from ListGoalSlugsAsync, so the movement needs neither ref resolution nor a recall.
    internal async Task<TimelineLine?> LatestGoalMovementAsync(string id, CancellationToken ct)
    {
        var rows = await ReadEventsAsync(id, Window(null, null), 1, ct);
        return rows.FirstOrDefault() is { } row
            ? new TimelineLine(EventDate(row), row.Title, [], PackEventSource(row))
            : null;
    }

    internal async Task<LayerFocus> ResolveFocusAsync(string focus, string? expectedKind, CancellationToken ct)
    {
        var (prefix, _) = SplitAnchor(focus);
        if (await ResolveRefAsync(expectedKind ?? prefix, focus, ct) is { } id)
        {
            var entity = Entity(await RecallAsync(id, 0, ct));
            return new LayerFocus([LayerObjectRender.Entity(id, entity)]);
        }

        // Typed refs, entity ids and registered legacy keys are exact lookups.
        if (prefix is not null || focus.StartsWith("e_", StringComparison.Ordinal) || focus.Length > 200 ||
            (expectedKind is not null && await memory.RefToEntityAsync(focus, ct) is not null))
            return new LayerFocus([]);
        const int candidateLimit = 8;
        var resolved = await memory.ResolveAsync(new JsonObject
        {
            ["texts"] = new JsonArray(focus), ["kind"] = expectedKind ?? "any", ["limit"] = candidateLimit + 1,
        }, ct);
        var multiWord = expectedKind is null ? focus.Any(char.IsWhiteSpace) : MemNorm.Norm(focus)?.Contains(' ') == true;
        var minimumNameQuality = multiWord ? 80 : 70;
        // Whole names score 100, aliases 95, and the same name tokens in another order 90.
        var automaticQuality = expectedKind is null ? minimumNameQuality : multiWord ? 90 : 95;
        // A resolver candidate group can contain several identities pending review.
        // Offer the distinct accepted identities in such a group rather than picking the representative.
        var groups = Objects(Objects(resolved["results"]).FirstOrDefault()?["candidates"])
            .Where(c => c["signals"]?["name_quality"]?.GetValue<int>() >= minimumNameQuality).ToArray();
        var candidates = groups.SelectMany(c => c["identity"]?["status"]?.GetValue<string>() == "candidate_group"
                ? Objects(c["members"]).Select(m => ReadString(m, "entity"))
                : [ReadString(c, "entity")])
            .OfType<string>().Distinct(StringComparer.Ordinal);
        var matches = new Dictionary<string, LayerObject>(StringComparer.Ordinal);
        foreach (var batch in candidates.Chunk(10))
        {
            var recall = await RecallAsync(batch, 0, ct);
            foreach (var entity in Objects(recall["entities"]))
            {
                if (expectedKind is not null && ReadString(entity, "kind") != expectedKind) continue;
                var entityId = ReadString(entity, "entity")!;
                var canonical = ReadString(entity, "canonical") ?? entityId;
                matches.TryAdd(canonical, LayerObjectRender.Entity(entityId, entity));
            }
            if (matches.Count > candidateLimit) break;
        }
        var needsChoice = matches.Count > 1 || (matches.Count == 1 &&
            groups.All(group => group["signals"]?["name_quality"]?.GetValue<int>() < automaticQuality));
        return new LayerFocus(matches.Values.Take(candidateLimit).ToArray(), needsChoice, matches.Count > candidateLimit);
    }

    internal async Task<IReadOnlyList<string>> FocusRecordingIdsAsync(string id, CancellationToken ct)
    {
        var now = clock.NowLocal;
        var rows = await ReadEventsAsync(id, (now.AddDays(-90), now), RecentLimit, ct);
        return rows.SelectMany(row => EventSources(row).Append(row.Source ?? "")).Select(RecordingId).OfType<string>()
            .Distinct(StringComparer.Ordinal).Take(RecentLimit).ToArray();
    }

    internal static string? RecordingId(string source)
    {
        const string prefix = "rec://";
        if (!source.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var id = source[prefix.Length..].Split('#', 2)[0];
        return id.Length > 0 && !id.Any(c => char.IsWhiteSpace(c) || c is '/' or '?') ? id : null;
    }

    private Task<JsonObject> RecallAsync(string id, int depth, CancellationToken ct) =>
        RecallAsync([id], depth, ct);

    private Task<JsonObject> RecallAsync(IEnumerable<string> ids, int depth, CancellationToken ct) =>
        memory.RecallAsync(new JsonObject
        {
            ["entities"] = new JsonArray(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
            ["depth"] = depth,
        }, ct);

    private static JsonObject Entity(JsonObject recall) => Objects(recall["entities"]).Single();

    private async Task<Dictionary<string, string>> ReadValueNamesAsync(JsonObject entity, long revision, CancellationToken ct)
    {
        var ids = Claims(entity["statements"]).Concat(Claims(entity["resolved"]))
            .Select(claim => (claim["value"] as JsonObject)?["entity"]?.GetValue<string>())
            .OfType<string>().Distinct(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var batch in ids.Chunk(10))
        {
            var related = await memory.RecallAsync(new JsonObject
            {
                ["entities"] = new JsonArray(batch.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
                ["predicates"] = new JsonArray("name"),
                ["revision"] = revision,
            }, ct);
            foreach (var item in Objects(related["entities"]))
                if (ReadString(item, "entity") is { } id && ReadString(item, "display_name") is { } name)
                    names[id] = name;
        }
        return names;
    }

    private Task<IReadOnlyDictionary<string, string>> ReadEvidenceRefsAsync(JsonObject entity, long revision, CancellationToken ct) =>
        memory.EvidenceRefsAsync(Claims(entity["statements"]).SelectMany(claim => Objects(claim["evidence"]))
            .Select(evidence => ReadString(evidence, "id")).OfType<string>().Distinct(StringComparer.Ordinal).ToArray(), revision, ct);

    private static IEnumerable<JsonObject> Claims(JsonNode? properties) =>
        properties is JsonObject obj ? obj.SelectMany(property => Objects(property.Value)) : [];

    private async Task<(bool Found, string? EntityId)> ResolveAnchorAsync(string anchor, CancellationToken ct)
    {
        if (anchor == "global") return (true, null);
        var (kind, reference) = SplitAnchor(anchor);
        if (kind is null && !reference.StartsWith("e_", StringComparison.Ordinal)) return (false, null);
        var id = await ResolveRefAsync(kind, anchor, ct);
        return (id is not null, id);
    }

    private async Task<string?> ResolveRefAsync(string? kind, string reference, CancellationToken ct)
    {
        var (prefix, stem) = SplitAnchor(reference);
        if (kind is not null && prefix is not null && kind != prefix) return null;
        var candidates = kind switch
        {
            null => new[] { reference },
            _ when prefix == kind => new[] { reference, stem },
            _ when prefix is null && !reference.StartsWith("e_", StringComparison.Ordinal) =>
                new[] { $"{kind}:{reference}", reference },
            _ => new[] { reference },
        };
        foreach (var candidate in candidates)
        {
            if (await memory.RefToEntityAsync(candidate, ct) is not { } id) continue;
            if (kind is null || await memory.EntityKindAsync(id, ct) == kind) return id;
        }
        return null;
    }

    private static (string? Kind, string Reference) SplitAnchor(string value)
    {
        var match = TypedRef.Match(value);
        return match.Success ? (match.Groups[1].Value, match.Groups[2].Value) : (null, value);
    }

    private (DateTime From, DateTime To) Window(string? from, string? to)
    {
        var now = clock.NowLocal;
        var month = new DateTime(now.Year, now.Month, 1);
        return (from is null ? month.AddMonths(-11) : Bound(from, "from", TimeOnly.MinValue),
            to is null ? month.AddMonths(2).AddMinutes(-1) : Bound(to, "to", new TimeOnly(23, 59)));
    }

    private static DateTime Bound(string value, string name, TimeOnly dayBoundary)
    {
        if (V2Request.TryMinute(value, out var minute)) return minute;
        if (V2Request.TryDate(value, out var date)) return date.Date.Add(dayBoundary.ToTimeSpan());
        if (DateTime.TryParseExact(value, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month))
            return dayBoundary == TimeOnly.MinValue ? month : month.AddDays(DateTime.DaysInMonth(month.Year, month.Month) - 1)
                .Add(dayBoundary.ToTimeSpan());
        // The context pack also passes the ISO timestamp stored in its delta cursor.
        if (DateTimeOffset.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var timestamp))
            return ZurichTime.FromOffset(timestamp);
        throw new ArgumentException($"{name} must be a date or timestamp");
    }

    private Task<IReadOnlyList<EventRow>> ReadEventsAsync(string? id, (DateTime From, DateTime To) range, int limit, CancellationToken ct) =>
        memory.EventsAsync(id, range.From, range.To, kind: null, q: null, limit, descending: true, ct);

    private async Task<TimelineLine> ToLineAsync(EventRow row, Dictionary<string, string> references, CancellationToken ct)
    {
        var links = new List<string>();
        foreach (var id in row.PeopleRefs.Concat(row.AboutRefs).Distinct(StringComparer.Ordinal))
        {
            if (!references.TryGetValue(id, out var reference))
            {
                reference = id.StartsWith("e_", StringComparison.Ordinal) ? await memory.EntityRefForOutputAsync(id, ct) : id;
                references.Add(id, reference);
            }
            links.Add(reference);
        }
        return new TimelineLine(EventDate(row), row.Title, links.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            EventSource(row));
    }

    private static string EventDate(EventRow row) => row.OccurredAt?.ToString(row.OccurredPrec switch
    {
        "year" => "yyyy",
        "month" => "yyyy-MM",
        "day" => "yyyy-MM-dd",
        _ => "yyyy-MM-dd'T'HH:mm",
    }, CultureInfo.InvariantCulture) ?? "";

    private static string PackEventSource(EventRow row)
    {
        var source = EventSource(row);
        return !source.Any(char.IsWhiteSpace) && SourceRef.IsResolvableScheme(source)
            ? source : $"layer:event/{row.EventId}";
    }

    private static string EventSource(EventRow row)
    {
        var sources = EventSources(row);
        return sources.Count > 0 ? string.Join(' ', sources) : $"layer:change_set/{row.Revision}";
    }

    private static IReadOnlyList<string> EventSources(EventRow row)
    {
        var sources = (row.Locator?["sources"] as JsonArray)?.OfType<JsonValue>()
            .Select(source => source.TryGetValue<string>(out var value) ? value : null)
            .OfType<string>().Where(source => !string.IsNullOrWhiteSpace(source)).ToArray();
        if (sources is { Length: > 0 }) return sources;
        return string.IsNullOrWhiteSpace(row.Source) ? [] : [row.Source];
    }

    private static bool IsObjectSource(string source) =>
        source.Contains("://", StringComparison.Ordinal) || source.Contains('/') ||
        source.EndsWith(".md", StringComparison.OrdinalIgnoreCase);

    private static string KindName(MapObjectKind kind) => kind.ToString().ToLowerInvariant();

    internal static IEnumerable<JsonObject> Objects(JsonNode? node) => node is JsonArray array ? array.OfType<JsonObject>() : [];

    internal static string? ReadString(JsonObject obj, string field) => obj[field]?.GetValue<string>();
}

public sealed record LayerObject(string Kind, string Id, IReadOnlyDictionary<string, string> Frontmatter,
    string BodyMarkdown, IReadOnlyList<string> Sources);

public sealed record LayerTimelineEntry(TimelineLine Line, string Id, string Kind, string Text);

public sealed record LayerTimeline(IReadOnlyList<LayerTimelineEntry> Entries, bool Truncated, long Revision);

internal sealed record LayerFocus(IReadOnlyList<LayerObject> Matches, bool NeedsChoice = false, bool Truncated = false);

using System.Text.Json.Nodes;

namespace Cervello.Enrichment.Memory;

// Interfaces package A offers (contract cervello-memoria section 12.2). The JSON bodies are the interface:
// callers build `remember` requests as JsonObject from the shapes of 4.1 and 4.2 and read the answer of 4.7.

public sealed record WriteContext(string LoggedBy, string Tool, DateTime? LoggedAt = null);          // LoggedBy: claude | chatgpt | other | import
/// <summary>One source row of the scope with still-carried support. <c>NextObservedOn</c>: the first observation of the same row by a LATER snapshot already imported (bounds a late arrival), else null.</summary>
public sealed record BaselineRecord(string EntityId, IReadOnlyList<string> RecordKeys, string LastOriginalSha256, JsonObject LastOriginal, DateOnly LastObservedOn,
                                    IReadOnlyList<ClaimRef> Claims, DateOnly? NextObservedOn = null);
/// <summary>
/// One claim of a baseline row. <c>ValueKey</c> is deterministic per value kind: <c>text:&lt;the text&gt;</c>, <c>entity:&lt;e_ id&gt;</c>, <c>literal:&lt;canonical JSON&gt;</c>
/// (sorted keys, no whitespace), <c>unknown</c>, <c>none</c>. <c>Scope</c> is <c>qualifiers.scope</c> (empty when absent).
/// </summary>
public sealed record ClaimRef(string StatementId, string Predicate, string Scope, string ValueKey, DateOnly LastObservedOn, bool RetractedAtD);
public sealed record ImportBaseline(IReadOnlyList<string> ImportIds, bool PreviousComplete, DateOnly? PreviousObservedOn, IReadOnlyList<BaselineRecord> Records);
public sealed record EventRow(string EventId, DateTime? OccurredAt, string OccurredPrec, string Kind, string Title, string? Summary,
                              string? LegacyKey, IReadOnlyList<string> PeopleRefs, long Revision, string RecordedAtMinute, string LoggedBy, string Tool,
                              string? Source = null, JsonObject? Locator = null)    // Source: the document revision archive_path, else the change-set source ref; Locator: the event version locator
{
    /// <summary>The entities the event is <c>about</c> (contract 15.2): effective, accepted, not retracted on the event's date; raw <c>e_</c> ids, sorted. Empty by default.</summary>
    public IReadOnlyList<string> AboutRefs { get; init; } = [];
}

public sealed record NameMatch(string EntityId, string StatementId, string Predicate);

public sealed record CaptureClaim(string Id, string Entity, string Predicate, string? Text, string? Target, string? Section,
                                  string Basis, string Review, bool RetractedToday);

public interface IMemory
{
    // body of POST /v3/remember (section 4); internal callers may include the "import" envelope (4.7). Throws V2Exception for 400/404/409.
    Task<JsonObject> RememberAsync(JsonObject request, WriteContext ctx, CancellationToken ct);
    Task<JsonObject> ResolveAsync(JsonObject request, CancellationToken ct);      // body of POST /v3/resolve, answer 5.6
    Task<JsonObject> RecallAsync(JsonObject request, CancellationToken ct);       // 6.2
    Task<JsonObject> ExplainAsync(JsonObject request, CancellationToken ct);      // 6.3
    Task<string?> RefToEntityAsync(string reference, CancellationToken ct);       // "e_..." or legacy slug -> "e_..." ; null if unknown
    Task<string> EntityRefForOutputAsync(string entityId, CancellationToken ct);  // legacy slug if registered, else the e_ id
    Task<DateOnly?> LastSeenAsync(string entityId, CancellationToken ct);         // 9.1: max occurred_on at head
    /// <summary>
    /// Current events in [from, to]. With <paramref name="entityId"/>: only the events the entity takes part in OR that carry an effective <c>about</c> to it,
    /// both through the identity closure (contract 15.2).
    /// </summary>
    Task<IReadOnlyList<EventRow>> EventsAsync(string? entityId, DateTime from, DateTime to, string? kind, string? q, int limit, bool descending, CancellationToken ct);
    /// <summary>
    /// <see cref="EventsAsync"/> with two filters that may be combined: <paramref name="participant"/> keeps only the events the entity takes part in
    /// (the old meaning of <c>person</c>), <paramref name="involving"/> the events it takes part in or that are about it (15.2, the <c>about=</c> filter).
    /// </summary>
    Task<IReadOnlyList<EventRow>> EventsFilteredAsync(string? participant, string? involving, DateTime from, DateTime to, string? kind, string? q, int limit, bool descending, CancellationToken ct) =>
        DefaultEventsFiltered(this, participant, involving, from, to, kind, q, limit, descending, ct);
    /// <summary>The kind of an existing entity (<c>"e_..."</c>), or null when it does not exist.</summary>
    Task<string?> EntityKindAsync(string entityId, CancellationToken ct) => throw new NotSupportedException("entity kind lookup");
    /// <summary>
    /// The link step of the <c>/v2/</c> routes (15.1 as amended), stateless: <c>{confirm, source, links: [{event: {ns, key} | e_..., about: [e_...],
    /// document?}], logged_by, tool, logged_at}</c>. Under the writer lock it inserts the links not in force and skips the others; it reports exactly
    /// the pairs inserted (<c>inserted</c>), skipped (<c>in_force</c>) or, in a preview, planned (<c>would_insert</c>), and spends no revision when it
    /// inserts none. 409 <c>event_withdrawn</c> for a missing or void event. Default: not supported by implementations written before it.
    /// </summary>
    Task<JsonObject> LinkAboutAsync(JsonObject request, WriteContext ctx, CancellationToken ct) => throw new NotSupportedException("about links");

    /// <summary>
    /// What an implementation written before 15.3 can answer: its <see cref="EventsAsync"/> is participation only, so a participant filter delegates to
    /// it, and a second filter is applied to the participants of the rows it returns.
    /// </summary>
    private static async Task<IReadOnlyList<EventRow>> DefaultEventsFiltered(IMemory m, string? participant, string? involving, DateTime from, DateTime to,
                                                                              string? kind, string? q, int limit, bool descending, CancellationToken ct)
    {
        if (participant is null || involving is null) return await m.EventsAsync(participant ?? involving, from, to, kind, q, limit, descending, ct).ConfigureAwait(false);
        var rows = await m.EventsAsync(participant, from, to, kind, q, 10000, descending, ct).ConfigureAwait(false);
        return rows.Where(r => r.PeopleRefs.Contains(involving, StringComparer.Ordinal)).Take(limit).ToList();
    }
    Task<ImportBaseline> BaselineAsync(string scope, DateOnly observedOn, CancellationToken ct);   // 10.2: ALL carried support in the scope as of observedOn
    Task<long> HeadAsync(CancellationToken ct);
    /// <summary>The stored answer of a committed idempotency key (replayed = true), or null when the key was never committed.</summary>
    Task<JsonObject?> TryReplayAsync(string idempotencyKey, CancellationToken ct);
    /// <summary>Entities of <paramref name="kind"/> that carry a name or alias statement (accepted or proposed, not wholly retracted) whose <c>mem.norm</c> equals the normalised <paramref name="normName"/>.</summary>
    Task<IReadOnlyList<NameMatch>> FindByNormNameAsync(string normName, string kind, CancellationToken ct);
    Task<IReadOnlyList<string>> ListEntityIdsAsync(string kind, CancellationToken ct);
    /// <summary>Resolvable provenance for the evidence IDs from a recall result, at that result's revision.</summary>
    Task<IReadOnlyDictionary<string, string>> EvidenceRefsAsync(IReadOnlyList<string> evidenceIds, long revision, CancellationToken ct);
    /// <summary>Visible affirmed claims at a revision, including temporary retraction state. An empty entity list searches all subjects.</summary>
    Task<IReadOnlyList<CaptureClaim>> CaptureClaimsAsync(long revision, DateOnly today, string[] entities, string[] predicates, CancellationToken ct) =>
        throw new NotSupportedException("capture claim lookup");
}

public interface IMemoryHistory                                                    // used by the two V3 routes of package A only
{
    Task ExportAsync(long? upto, Stream utf8, CancellationToken ct);
    Task<JsonObject> ImportAsync(Stream utf8, CancellationToken ct);
}

/// <summary>Event rows annotated with the read transaction's revision, even when the result is empty.</summary>
internal sealed class EventSnapshotRows(long revision) : List<EventRow>
{
    public long Revision { get; } = revision;
}

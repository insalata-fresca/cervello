using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.MemoryRewire;

/// <summary>One participant of an event: a resolved entity id, or an unresolved mention (contract 4.2 <c>event</c>).</summary>
public sealed record ParticipantRef(string? EntityId, string? MentionText)
{
    public static ParticipantRef Entity(string id) => new(id, null);
    public static ParticipantRef Mention(string text) => new(null, text);
    public JsonNode ToJson() => EntityId is not null ? JsonValue.Create(EntityId)! : new JsonObject { ["text"] = MentionText };
}

/// <summary>An event decision of a transcript commit, people already resolved to entity ids.</summary>
public sealed record EventPlan(string LegacyKey, string Kind, string At, string Title, string Text, IReadOnlyList<string> PersonEntities)
{
    /// <summary>Entity ids the event is about (contract 15.1). Never part of the base batch: written by <see cref="LayerLinks"/> afterwards.</summary>
    public IReadOnlyList<string> About { get; init; } = [];
}

public sealed record AliasPlan(string EntityId, string Alias);

public sealed record TranscriptPlan(
    string TranscriptId, string RecordedAt, string Title, string Status, string Tool, LoggedInfo Logged,
    string AttributedMd, string? Summary, IReadOnlyList<string> ParticipantEntities, IReadOnlyList<string> Unresolved,
    IReadOnlyList<AliasPlan> Aliases, IReadOnlyList<EventPlan> Events)
{
    /// <summary>Entity ids the transcript event is about (15.3). Never part of the base batch.</summary>
    public IReadOnlyList<string> About { get; init; } = [];
}

public sealed record NotePlan(
    string NoteId, string Kind, string At, string Title, string Summary, string Content, string Tool, LoggedInfo Logged,
    IReadOnlyList<string> PersonEntities)
{
    /// <summary>Never part of the base batch.</summary>
    public IReadOnlyList<string> About { get; init; } = [];
}

public sealed record TimelineLogPlan(
    string LegacyKey, string Kind, string At, bool DayOnly, string Title, string Text, string Source, LoggedInfo Logged,
    IReadOnlyList<string> PersonEntities)
{
    /// <summary>Never part of the base batch.</summary>
    public IReadOnlyList<string> About { get; init; } = [];
}

/// <summary>
/// The <c>remember</c> batches of contract 9.1 as pure functions: given what the service resolved, the exact request.
/// No I/O here, so a test can compare the batch byte for byte. Idempotency keys are stable across retries by construction.
/// </summary>
public static class LayerBatches
{
    public const string LegacyEventNs = "legacy_event";
    private const string UnverifiedLimitation = "unverified pointer, content not established";

    public static string Sha256Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    public static string Sha16(string text) => Sha256Hex(text)[..16];

    public static string TranscriptArchivePath(string id) => $"opencloud://cervello/transcripts/{id[..4]}/{id}/attributed.md";
    public static string NoteArchivePath(string id) => $"opencloud://cervello/notes/{id[..4]}/{id}.md";

    // ── evidence ────────────────────────────────────────────────────────────────────────────────

    public static JsonObject DocumentSpan(string archivePath, string sha256, string part) => new()
    {
        ["kind"] = "document_span",
        ["document"] = new JsonObject { ["archive_path"] = archivePath, ["sha256"] = sha256 },
        ["locator"] = new JsonObject { ["part"] = part },
    };

    public static JsonObject OperatorStatement(string wording, string saidAt) => new()
    {
        ["kind"] = "operator_statement", ["wording"] = wording, ["said_at"] = saidAt,
    };

    private static JsonObject Doc(string archivePath, string sha256) => new() { ["archive_path"] = archivePath, ["sha256"] = sha256 };

    internal static JsonObject Envelope(string key, string source, LoggedInfo logged, string tool, JsonArray ops) => new()
    {
        ["idempotency_key"] = key,
        ["confirm"] = true,
        ["source"] = source,
        ["operations"] = ops,
        ["logged_by"] = logged.By,
        ["tool"] = tool,
        ["logged_at"] = logged.Minute,
    };

    private static JsonObject Occurred(string at, bool dayOnly) => dayOnly
        ? new JsonObject { ["at"] = at[..10], ["precision"] = "day" }
        : new JsonObject { ["at"] = at, ["precision"] = "minute" };

    private static JsonArray Participants(IReadOnlyList<string> entities, IReadOnlyList<string> unresolved)
    {
        var a = new JsonArray();
        foreach (var e in entities.Distinct(StringComparer.Ordinal)) a.Add(e);
        foreach (var u in unresolved.Distinct(StringComparer.Ordinal)) a.Add(new JsonObject { ["text"] = u });
        return a;
    }

    // ── transcripts (9.1 row 2) ─────────────────────────────────────────────────────────────────

    public static string TranscriptKey(string id, string attributedMd) => $"transcript:{id}:{Sha16(attributedMd)}";

    public static JsonObject Transcript(TranscriptPlan p)
    {
        var path = TranscriptArchivePath(p.TranscriptId);
        var sha = Sha256Hex(p.AttributedMd);
        var recordedDate = p.RecordedAt[..10];
        var placeholder = p.Status == "needs_review" ? TranscriptService.PlaceholderNeedsReview : TranscriptService.PlaceholderAttributed;
        var ops = new JsonArray();

        ops.Add(new JsonObject
        {
            ["op"] = "event", ["ref"] = "$ev0",
            ["key"] = new JsonObject { ["ns"] = LegacyEventNs, ["key"] = TimelineFile.TranscriptEventId(p.TranscriptId) },
            ["kind"] = "transcript",
            ["occurred"] = Occurred(p.RecordedAt, false),
            ["title"] = TimelineFile.NormaliseTitle(p.Title),
            ["summary"] = p.Summary is null ? placeholder : TimelineFile.NormaliseBody(p.Summary),
            ["document"] = Doc(path, sha),
            ["participants"] = Participants(p.ParticipantEntities, p.Unresolved),
            ["participants_complete"] = true,                 // a re-attribution that drops a participant retracts that participation
            ["locator"] = new JsonObject(),
            ["evidence"] = new JsonArray(
                DocumentSpan(path, sha, "participants"),
                OperatorStatement($"speakers confirmed in {p.Tool}", recordedDate)),
        });

        var i = 1;
        foreach (var e in p.Events)
        {
            ops.Add(new JsonObject
            {
                ["op"] = "event", ["ref"] = "$ev" + i++,
                ["key"] = new JsonObject { ["ns"] = LegacyEventNs, ["key"] = e.LegacyKey },
                ["kind"] = e.Kind,
                ["occurred"] = Occurred(e.At, false),
                ["title"] = TimelineFile.NormaliseTitle(e.Title),
                ["summary"] = TimelineFile.NormaliseBody(e.Text),
                ["document"] = Doc(path, sha),
                ["participants"] = Participants(e.PersonEntities, []),
                ["locator"] = new JsonObject(),
                ["evidence"] = new JsonArray(
                    DocumentSpan(path, sha, "events"),
                    OperatorStatement($"event confirmed in {p.Tool}", recordedDate)),
            });
        }

        foreach (var a in p.Aliases)
        {
            ops.Add(new JsonObject
            {
                ["op"] = "assert", ["ref"] = "$al" + i++,
                ["subject"] = a.EntityId, ["predicate"] = "alias", ["value"] = new JsonObject { ["text"] = a.Alias },
                ["basis"] = "declared", ["certainty"] = "firm",
                ["evidence"] = new JsonArray(OperatorStatement($"alias confirmed in {p.Tool}", p.Logged.Today)),
            });
        }
        return Envelope(TranscriptKey(p.TranscriptId, p.AttributedMd), path, p.Logged, p.Tool, ops);
    }

    // ── notes (9.1 row 3) ───────────────────────────────────────────────────────────────────────

    public static string NoteKey(string id, string content) => $"note:{id}:{Sha16(content)}";

    public static JsonObject Note(NotePlan p)
    {
        var path = NoteArchivePath(p.NoteId);
        var sha = Sha256Hex(p.Content);
        var ops = new JsonArray(new JsonObject
        {
            ["op"] = "event", ["ref"] = "$ev0",
            ["key"] = new JsonObject { ["ns"] = LegacyEventNs, ["key"] = "ev_" + p.NoteId },
            ["kind"] = p.Kind,
            ["occurred"] = Occurred(p.At, false),
            ["title"] = TimelineFile.NormaliseTitle(p.Title),
            ["summary"] = p.Summary,
            ["document"] = Doc(path, sha),
            ["participants"] = Participants(p.PersonEntities, []),
            ["participants_complete"] = true,
            ["locator"] = new JsonObject(),
            ["evidence"] = new JsonArray(
                DocumentSpan(path, sha, "people"),
                OperatorStatement($"people confirmed in {p.Tool}", p.At[..10])),
        });
        return Envelope(NoteKey(p.NoteId, p.Content), path, p.Logged, p.Tool, ops);
    }

    // ── timeline log (9.1 row 4) ────────────────────────────────────────────────────────────────

    public static string TimelineKey(string legacyKey, string text) => $"timeline:{legacyKey}:{Sha16(text)}";

    public static JsonObject TimelineLog(TimelineLogPlan p)
    {
        var refs = p.Source.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var evidence = new JsonArray();
        foreach (var r in refs.Distinct(StringComparer.Ordinal).Take(10))
        {
            if (r.StartsWith("chat://", StringComparison.Ordinal))
                evidence.Add(OperatorStatement(TimelineFile.NormaliseTitle(p.Title), ChatDate(r)));
            else
                evidence.Add(new JsonObject { ["kind"] = "reference", ["ref"] = r, ["limitation"] = UnverifiedLimitation });
        }
        // The people passed to the tool are the operator's confirmed list whatever the source is (the note path says the same);
        // the date is the event's own day, never the wall clock: the evidence is part of the idempotency digest.
        if (!refs.Any(r => r.StartsWith("chat://", StringComparison.Ordinal)))
            evidence.Add(OperatorStatement("people confirmed in cervello_timeline_log", p.At[..10]));
        var sources = new JsonArray();
        foreach (var r in refs) sources.Add(r);
        var ops = new JsonArray(new JsonObject
        {
            ["op"] = "event", ["ref"] = "$ev0",
            ["key"] = new JsonObject { ["ns"] = LegacyEventNs, ["key"] = p.LegacyKey },
            ["kind"] = p.Kind,
            ["occurred"] = Occurred(p.At, p.DayOnly),
            ["title"] = TimelineFile.NormaliseTitle(p.Title),
            ["summary"] = TimelineFile.NormaliseBody(p.Text),
            ["participants"] = Participants(p.PersonEntities, []),
            ["locator"] = new JsonObject { ["sources"] = sources },
            ["evidence"] = evidence,
        });
        return Envelope(TimelineKey(p.LegacyKey, p.Text), refs.Length > 0 ? refs[0] : p.Source, p.Logged, "cervello_timeline_log", ops);
    }

    /// <summary><c>chat://claude/2026-12-02</c> to its date.</summary>
    public static string ChatDate(string chatRef) => chatRef[(chatRef.LastIndexOf('/') + 1)..];

    // ── reading the answer ──────────────────────────────────────────────────────────────────────

    /// <summary>The answer of <c>remember</c>; anything but <c>committed</c> is a 409 here (internal callers cannot be asked to confirm).</summary>
    public static JsonObject RequireCommitted(JsonObject answer)
    {
        var status = answer["status"]?.GetValue<string>();
        if (status != "committed")
            throw new V2Exception(409, "conflict", "layer_not_committed", "the knowledge layer did not commit the change");
        return answer;
    }

    public static bool Replayed(JsonObject answer) => answer["replayed"]?.GetValue<bool>() == true;

    public static long Revision(JsonObject answer) => answer["revision"]?.GetValue<long>() ?? 0;

    /// <summary>Old three-state action of an event: replayed or <c>exists</c> = unchanged, <c>created</c> = created, anything else = updated.</summary>
    public static string EventAction(JsonObject answer, int opIndex)
    {
        if (Replayed(answer)) return "unchanged";
        var results = answer["results"] as JsonArray;
        var a = results is not null && opIndex < results.Count ? results[opIndex]?["action"]?.GetValue<string>() : null;
        return a switch { "exists" => "unchanged", "created" or null => "created", _ => "updated" };
    }

    public static string ChangeSetAction(JsonObject answer)
    {
        if (Replayed(answer)) return "unchanged";
        var results = answer["results"] as JsonArray;
        if (results is not null && results.Count > 0 && results.All(r => r?["action"]?.GetValue<string>() == "exists")) return "unchanged";
        return "created";
    }

    public static JsonObject LayerWrote(JsonObject answer) => new()
    {
        ["path"] = "layer:change_set/" + Revision(answer), ["action"] = ChangeSetAction(answer), ["commit"] = null,
    };
}

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Domain;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.Pipeline;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.MemoryRewire;

/// <summary>The capture routes when the knowledge layer owns writes.</summary>
public sealed class LayerCaptureService(IMemory memory, IV2Clock clock, TimelineService timeline)
{
    private const string CaptureTool = "cervello_capture_fact";
    private const string GoalTool = "cervello_set_goal";

    public async Task<CaptureResult> CaptureAsync(
        string fact, string? sourceHint, IReadOnlyList<string> relatesTo, bool confirm, string? loggedBy, CancellationToken ct)
    {
        var logged = LogAs(loggedBy);
        var today = DateOnly.FromDateTime(logged.At);
        var targets = new List<string>();
        foreach (var reference in relatesTo.Distinct(StringComparer.Ordinal))
        {
            var entity = await ResolveAsync(reference, ct);
            if (entity is null) throw V2Exception.BadRequest("unknown_entity", "a relation does not name a known entity");
            targets.Add(entity);
        }
        var referenceHint = ReferenceHint(sourceHint);
        var source = Source(referenceHint, logged);
        var evidence = Evidence(fact, logged, referenceHint);
        var id = "cap-" + LayerBatches.Sha256Hex(JsonSerializer.Serialize(new { fact, targets = AboutRefs.Canonical(targets) }));

        for (var attempt = 0; ; attempt++)
        {
            var head = await memory.HeadAsync(ct);
            var subjects = AboutRefs.Canonical(targets);
            if (subjects.Count == 0)
            {
                var claims = await memory.CaptureClaimsAsync(head, today, [], ["self"], ct);
                var owners = claims.Where(c => c.Review == "accepted" && !c.RetractedToday).Select(c => c.Entity).Distinct().ToArray();
                if (owners.Length != 1) throw V2Exception.BadRequest("self_unavailable", "a unique operator entity is required");
                subjects.Add(owners[0]);
            }

            var notes = await memory.CaptureClaimsAsync(head, today, subjects.ToArray(), ["note"], ct);
            var ops = new JsonArray();
            foreach (var entity in subjects)
            {
                var matches = notes.Where(c => c.Entity == entity && c.Text == fact && c.Basis == "declared" && c.Section is null);
                var qualifiers = referenceHint is null && !string.IsNullOrWhiteSpace(sourceHint)
                    ? new JsonObject { ["source_hint"] = sourceHint }
                    : new JsonObject();
                AddMissing(ops, Assert(JsonValue.Create(entity)!, "note", Text(fact), qualifiers), matches, head);
            }

            if (ops.Count == 0) return Result(confirm ? "unchanged" : "preview", null);
            try
            {
                var answer = await WriteAsync("capture", head, source, logged, CaptureTool, ops, evidence, confirm, ct);
                if (!confirm) return Result("preview", "layer:change_set/preview");
                return Wrote(answer) ? Result("deposited", $"layer:change_set/{LayerBatches.Revision(answer)}") : Result("unchanged", null);
            }
            catch (V2Exception ex) when (attempt < 3 && CanRetry(ex)) { }
        }

        CaptureResult Result(string status, string? path) =>
            new(status, id, path, null, "knowledge layer", "declared", source, confirm ? null : fact);
    }

    public async Task<GoalResult> SetGoalAsync(SetGoalRequest request, string? loggedBy, CancellationToken ct)
    {
        var slug = GoalService.Slugify(request.Name);
        var reference = "goal:" + slug;
        if (!AboutRefs.HasGrammar(reference)) throw V2Exception.BadRequest("invalid_goal", "goal key is too long");

        var name = request.Name.Trim();
        var requestedStatus = string.IsNullOrWhiteSpace(request.Status) ? null : request.Status;
        if (requestedStatus is not null && requestedStatus != "paused" && !GoalDossier.Statuses.Contains(requestedStatus, StringComparer.Ordinal))
            throw V2Exception.BadRequest("invalid_status", "goal status is invalid");

        var logged = LogAs(loggedBy);
        var today = DateOnly.FromDateTime(logged.At);
        var referenceHint = ReferenceHint(request.SourceHint);
        var source = Source(referenceHint, logged);
        var path = "layer:goal/" + slug;
        var subject = new JsonObject
        {
            ["key"] = new JsonObject { ["ns"] = "slug", ["key"] = reference },
            ["create"] = new JsonObject { ["kind"] = "goal" },
        };
        var fields = new JsonArray(Assert(subject, "name", Text(name)));
        AddNotes("objective", [request.Objective]);
        AddNotes("horizon", [request.Horizon]);
        AddNotes("next_step", request.NextSteps ?? []);
        foreach (var tag in Values(request.Tags ?? []))
            fields.Add(Assert(subject, "dossier.tag", Text(tag)));

        var linked = new HashSet<string>(StringComparer.Ordinal);
        var unresolved = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (kind, refs) in new[] { ("person", request.People), ("thread", request.Threads) })
        foreach (var given in Values(refs ?? []))
        {
            var candidate = given.Contains(':') || PersonRefs.EntityIdRx.IsMatch(given) ? given : $"{kind}:{given}";
            if (await ResolveAsync(candidate, ct) is { } entity &&
                await memory.EntityKindAsync(entity, ct) == kind)
                linked.Add(entity);
            else unresolved.Add(given);
        }
        foreach (var entity in linked.Order(StringComparer.Ordinal))
            fields.Add(Assert(subject, "goal.relates_to", new JsonObject { ["entity"] = entity }));

        for (var attempt = 0; ; attempt++)
        {
            var head = await memory.HeadAsync(ct);
            var entity = await memory.RefToEntityAsync(reference, ct);
            // The key lookup reads at head, while claim lookup is pinned to a revision.
            if (await memory.HeadAsync(ct) != head)
            {
                if (attempt < 3) continue;
                throw new V2Exception(409, "conflict", "stale_revision", "the memory changed during the goal lookup");
            }
            if (entity is not null && await memory.EntityKindAsync(entity, ct) != "goal")
                throw new V2Exception(409, "conflict", "goal_key_in_use", "the goal key is already in use");

            var claims = entity is null ? [] : await memory.CaptureClaimsAsync(head, today, [entity],
                ["name", "status", "note", "dossier.tag", "goal.relates_to"], ct);
            var statuses = claims.Where(c => c.Predicate == "status" && c.Review == "accepted" && c.Text is not null).ToArray();
            var current = statuses.LastOrDefault(c => !c.RetractedToday);
            var status = requestedStatus ?? current?.Text ?? "active";

            var ops = new JsonArray();
            foreach (var field in fields.OfType<JsonObject>())
            {
                var value = field["value"]!;
                var matches = claims.Where(c => c.Predicate == field["predicate"]!.GetValue<string>() && c.Basis == "declared" &&
                    c.Text == value["text"]?.GetValue<string>() && c.Target == value["entity"]?.GetValue<string>() &&
                    c.Section == field["qualifiers"]?["section"]?.GetValue<string>());
                AddMissing(ops, (JsonObject)field.DeepClone(), matches, head);
            }
            if (current?.Text != status)
            {
                foreach (var old in statuses)
                    ops.Add(new JsonObject { ["op"] = "retract", ["target"] = old.Id, ["range"] = "whole" });
                AddMissing(ops, Assert(subject, "status", Text(status)),
                    claims.Where(c => c.Predicate == "status" && c.Text == status && c.Review == "proposed"), head);
            }

            var preview = request.Confirm ? null : JsonSerializer.Serialize(new
            {
                name, status, request.Objective, request.Horizon, request.NextSteps, request.Tags, links = linked.Order(StringComparer.Ordinal),
            });
            GoalResult Result(string outcome, string? resultPath) =>
                new(outcome, slug, null, resultPath, "declared", preview, null, null) { Unresolved = unresolved.ToArray() };

            if (ops.Count == 0) return Result(request.Confirm ? "unchanged" : "preview", null);
            try
            {
                var answer = await WriteAsync("goal", head, source, logged, GoalTool, ops, Evidence(name, logged, referenceHint), request.Confirm, ct);
                if (!request.Confirm) return Result("preview", path);
                return Wrote(answer) ? Result(entity is null ? "created" : "updated", path) : Result("unchanged", null);
            }
            catch (V2Exception ex) when (attempt < 3 && CanRetry(ex)) { }
        }

        void AddNotes(string section, IEnumerable<string?> texts)
        {
            foreach (var text in Values(texts))
                fields.Add(Assert(subject, "note", Text(text), new JsonObject { ["section"] = section, ["scope"] = section }));
        }
    }

    public async Task<GoalResult> LinkEvidenceAsync(LinkEvidenceRequest request, string? kind, string? loggedBy, CancellationToken ct)
    {
        var slug = request.GoalSlug.Trim();
        var reference = "goal:" + slug;
        if (await AboutRefs.EntityAsync(memory, reference, ct) is not { } entity)
            return new GoalResult("unknown_goal", slug, null, "", null, null, null, null);
        if (!V2Request.TryDate(request.Date ?? "", out _))
            throw V2Exception.BadRequest("date_required", "date must be supplied as YYYY-MM-DD");
        if (request.EvidenceRef.Any(char.IsWhiteSpace) || !SourceRefs.IsValidRef(request.EvidenceRef))
            throw V2Exception.BadRequest("source_invalid", "evidence_ref must be a source reference");

        var logged = LogAs(loggedBy);
        var title = TimelineFile.NormaliseTitle(request.Fact);
        if (request.Fact.Length > 120)
        {
            var suffix = " [" + LayerBatches.Sha16(request.Fact) + "]";
            title = Prefix(title, 120 - suffix.Length).TrimEnd() + suffix;
        }
        var result = await timeline.LogAsync(JsonSerializer.SerializeToElement(new
        {
            at = request.Date,
            kind = kind ?? "note",
            title,
            text = request.Fact,
            source = request.EvidenceRef,
            about = new[] { entity },
            confirm = request.Confirm,
            logged_by = logged.By,
        }), ct);
        var line = GoalDossier.RenderMovimentoLine(new TimelineLine(
            request.Date!, request.Fact.Trim(), [slug], request.EvidenceRef));
        return new GoalResult(request.Confirm ? "linked" : "preview", slug, null, result["path"]!.GetValue<string>(),
            "declared", request.Confirm ? null : line, line, request.EvidenceRef);
    }

    private async Task<string?> ResolveAsync(string? reference, CancellationToken ct)
    {
        if (reference is null || !AboutRefs.HasGrammar(reference)) return null;
        var found = await AboutRefs.EntityAsync(memory, reference, ct);
        if (found is not null) return found;
        var colon = reference.IndexOf(':');
        if (colon < 0) return null;
        var legacy = await memory.RefToEntityAsync(reference[(colon + 1)..], ct);
        return legacy is not null && await memory.EntityKindAsync(legacy, ct) == reference[..colon] ? legacy : null;
    }

    private LoggedInfo LogAs(string? by)
    {
        by ??= "other";
        if (!LoggedInfo.Interfaces.Contains(by, StringComparer.Ordinal))
            throw V2Exception.BadRequest("invalid_interface", "logged_by is invalid");
        return new LoggedInfo(by, clock.NowLocal);
    }

    private static void AddMissing(JsonArray ops, JsonObject field, IEnumerable<CaptureClaim> matches, long head)
    {
        var existing = matches.ToArray();
        if (existing.Any(c => !c.RetractedToday && c.Review == "accepted")) return;
        var proposed = existing.LastOrDefault(c => !c.RetractedToday && c.Review == "proposed");
        if (proposed is not null)
        {
            ops.Add(new JsonObject { ["op"] = "review", ["target"] = proposed.Id, ["state"] = "accepted" });
            return;
        }
        if (existing.Any(c => c.RetractedToday))
        {
            // A whole retraction frees the original claim slot. A date-range retraction
            // leaves that claim in the ledger, so use a distinct scope for the new claim.
            var qualifiers = field["qualifiers"]?.AsObject();
            if (qualifiers is null) field["qualifiers"] = qualifiers = new JsonObject();
            var scope = qualifiers["scope"]?.GetValue<string>() ?? "";
            qualifiers["scope"] = scope + "/reassert:" + head.ToString(CultureInfo.InvariantCulture);
        }
        ops.Add(field);
    }

    private static bool CanRetry(V2Exception ex) => ex.Code is "stale_revision" or "idempotency_conflict";

    private static bool Wrote(JsonObject answer) => !LayerBatches.Replayed(answer) &&
        !(answer["warnings"]?.AsArray().Any(w => w?.GetValue<string>() == "nothing_to_write") ?? false);

    private async Task<JsonObject> WriteAsync(string prefix, long head, string source, LoggedInfo logged, string tool,
        JsonArray ops, JsonArray evidence, bool confirm, CancellationToken ct)
    {
        var hash = LayerBatches.Sha256Hex(ops.ToJsonString() + evidence.ToJsonString());
        var key = $"{prefix}:{head}:{hash}";
        var batch = LayerBatches.Envelope(key, source, logged, tool, ops);
        batch["expected_revision"] = head;
        batch["evidence"] = evidence;
        batch["confirm"] = confirm;
        var answer = await memory.RememberAsync(batch, logged.Context(tool), ct);
        return !confirm && answer["status"]?.GetValue<string>() == "preview" ? answer : LayerBatches.RequireCommitted(answer);
    }

    private static string Prefix(string text, int max) =>
        text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

    private static IEnumerable<string> Values(IEnumerable<string?> values) =>
        values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).Distinct(StringComparer.Ordinal);

    private static JsonObject Text(string text) => new() { ["text"] = text };

    private static JsonObject Assert(JsonNode subject, string predicate, JsonObject value, JsonObject? qualifiers = null) => new()
    {
        ["op"] = "assert", ["subject"] = subject.DeepClone(), ["predicate"] = predicate,
        ["value"] = value, ["qualifiers"] = qualifiers, ["basis"] = "declared", ["certainty"] = "firm",
    };

    private static string Source(string? reference, LoggedInfo logged) =>
        reference is { Length: <= 500 } ? reference : $"chat://{logged.By}/{logged.Today}";

    private static string? ReferenceHint(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint)) return null;
        var value = hint.Trim();
        if (value.Any(char.IsWhiteSpace)) return null;
        if (SourceRefs.IsValidRef(value) && (value.Contains('/') || Path.HasExtension(value))) return value;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" &&
            !string.IsNullOrEmpty(uri.Host)) return value;
        return null;
    }

    private static JsonArray Evidence(string wording, LoggedInfo logged, string? reference)
    {
        var evidence = new JsonArray(LayerBatches.OperatorStatement(Prefix(wording, 2000), logged.Today));
        if (reference is not null)
            evidence.Add(new JsonObject
            {
                ["kind"] = "reference", ["ref"] = reference, ["limitation"] = "unverified pointer, content not established",
            });
        return evidence;
    }
}

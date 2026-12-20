using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.MemoryImport;

/// <summary>
/// <c>POST /v3/import/calendar</c>: a converted calendar (<c>cervello-calendar/1</c>) is read from <c>repo_path</c> of the data repo through
/// <see cref="IRepoFiles"/>; its meetings become events of kind <c>meeting</c>, its invitees persons linked to them, in ONE change-set
/// per import (scope <c>calendar:&lt;source&gt;</c>). The mapping is <see cref="CalendarPlanner"/>. Nothing here logs or returns a title,
/// a name or an address: counts, ids and codes only.
/// </summary>
public sealed class CalendarImport
{
    public const string Tool = "import.calendar";
    public const int DefaultMaxAttendees = 30;
    private static readonly Regex EntityId = new("^e_[0-9a-f]{32}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly IMemory _memory;
    private readonly IRepoFiles _repo;
    private readonly IV2Clock _clock;

    public CalendarImport(IMemory memory, IRepoFiles repo, IV2Clock clock) { _memory = memory; _repo = repo; _clock = clock; }

    public async Task<JsonObject> RunAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var importKey = rq.String("import_key", required: true, singleLine: true, maxLen: 150)!;
        var dryRun = rq.Bool("dry_run");
        var repoPath = rq.String("repo_path", required: true, singleLine: true, maxLen: 300)!;
        var expected = rq.String("expected_sha256", singleLine: true, maxLen: 64);
        var complete = rq.Bool("complete");
        var untilText = rq.String("until", singleLine: true, maxLen: 10);
        var maxAttendees = rq.Int("max_attendees", 0, 5000) ?? DefaultMaxAttendees;
        var operatorEl = rq.Raw("operator");
        rq.String("logged_by", singleLine: true, maxLen: 20);       // accepted for the fixtures; the layer is always written as `import`
        var loggedAtText = rq.String("logged_at", singleLine: true, maxLen: 16);
        rq.RejectUnknown();

        if (importKey.Length < 8) throw V2Exception.BadRequest("invalid_field", "import_key is too short", V2Exception.Problem("import_key", "at least 8 characters"));
        if (repoPath.StartsWith('/') || repoPath.Contains("..", StringComparison.Ordinal))
            throw V2Exception.BadRequest("invalid_field", "repo_path is not a repository path", V2Exception.Problem("repo_path", "must be a relative repository path"));
        if (expected is not null && (expected.Length != 64 || !expected.All(char.IsAsciiHexDigitLower)))
            throw V2Exception.BadRequest("invalid_field", "expected_sha256 must be 64 lower-case hex characters", V2Exception.Problem("expected_sha256", "64 lower-case hex characters"));
        var logged = _clock.NowLocal;
        if (loggedAtText is not null && !V2Request.TryMinute(loggedAtText, out logged))
            throw V2Exception.BadRequest("invalid_field", "logged_at must be YYYY-MM-DDTHH:MM", V2Exception.Problem("logged_at", "must be YYYY-MM-DDTHH:MM"));
        DateOnly? until = null;
        if (untilText is not null)
        {
            if (!ImportJson.TryDate(untilText, out var u)) throw V2Exception.BadRequest("invalid_field", "until must be YYYY-MM-DD", V2Exception.Problem("until", "must be YYYY-MM-DD"));
            until = u;
        }
        (string Email, string Entity)? op = null;
        if (operatorEl is { } opEl)
        {
            string? Field(string k) => opEl.ValueKind == JsonValueKind.Object && opEl.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var email = Field("email")?.Trim().ToLowerInvariant(); var entity = Field("entity");
            if (string.IsNullOrEmpty(email) || !email.Contains('@', StringComparison.Ordinal) || entity is null || !EntityId.IsMatch(entity))
                throw V2Exception.BadRequest("invalid_field", "operator needs an email and an entity id", V2Exception.Problem("operator", "needs email and entity (e_ and 32 hex characters)"));
            op = (email, entity);
        }

        var file = await ImportJson.ReadAsync(_repo, repoPath, ct).ConfigureAwait(false)
                   ?? throw V2Exception.NotFound("not_found", "no file at repo_path");
        var sha = ImportJson.Sha256Hex(file.Bytes);
        if (expected is not null && expected != sha)
            throw V2Exception.BadRequest("sha_mismatch", "the file differs from expected_sha256", V2Exception.Problem("expected_sha256", "does not match the file"));
        JsonNode? root;
        try { root = JsonNode.Parse(file.Bytes); }
        catch (JsonException) { throw CalendarDoc.Bad("$", "not valid JSON"); }
        var doc = CalendarDoc.Parse(root);
        if (op is { } o && await _memory.RefToEntityAsync(o.Entity, ct).ConfigureAwait(false) is null)
            throw V2Exception.BadRequest("operator_not_found", "the operator entity does not exist", V2Exception.Problem("operator.entity", "no such entity"));

        var cutoff = until ?? doc.GeneratedOn;
        var cancelled = doc.Events.Count(e => e.Cancelled);
        var future = doc.Events.Count(e => !e.Cancelled && e.StartDay > cutoff);
        var events = doc.Events.Where(e => !e.Cancelled && e.StartDay <= cutoff)
            .OrderBy(e => e.Start, StringComparer.Ordinal).ThenBy(e => e.Key, StringComparer.Ordinal).ToList();
        var scope = "calendar:" + doc.Source;
        JsonObject Answer(string status, long revision, string? importId, JsonObject diff, JsonObject resolved, int created, int existing, int links, int withoutList) => new()
        {
            ["status"] = status, ["revision"] = revision,
            ["import"] = new JsonObject
            {
                ["scope"] = scope, ["import"] = importId, ["observed_on"] = ImportJson.Date(doc.GeneratedOn), ["complete"] = complete,
                ["source_diff"] = diff, ["resolved_diff"] = resolved,
            },
            ["events"] = new JsonObject { ["imported"] = events.Count, ["skipped_cancelled"] = cancelled, ["skipped_future"] = future, ["without_attendee_list"] = withoutList },
            ["people"] = new JsonObject { ["created"] = created, ["existing"] = existing },
            ["candidate_links"] = links,
        };
        static JsonObject Diff(int a, int r, int c, int u) => new() { ["added"] = a, ["removed"] = r, ["changed"] = c, ["unchanged"] = u };
        static JsonObject Resolved(int s, int e, int r, int l) => new() { ["statements_added"] = s, ["evidence_added"] = e, ["retractions_added"] = r, ["candidate_links_added"] = l };

        if (await _memory.TryReplayAsync(importKey, ct).ConfigureAwait(false) is { } stored)
            return Answer("unchanged", stored["revision"]?.GetValue<long>() ?? 0, stored["import"]?.GetValue<string>(), Diff(0, 0, 0, 0), Resolved(0, 0, 0, 0), 0, 0, 0, 0);

        var baseline = await _memory.BaselineAsync(scope, doc.GeneratedOn, ct).ConfigureAwait(false);
        var planner = new CalendarPlanner(doc, events, baseline, complete, maxAttendees, op, sha, repoPath, importKey, logged);
        var names = await NameIndex.FindAsync(_memory, planner.PeopleNeeded().Select(p => p.Name!), "person", ct).ConfigureAwait(false);
        var emailsOf = await EmailsOfAsync(names.Values.SelectMany(l => l).Select(c => c.EntityId).Concat(planner.OldRelationPeople()), ct).ConfigureAwait(false);
        var plan = planner.Plan(names, emailsOf);

        if (!plan.HasOperations)
            return Answer(dryRun ? "dry_run" : "unchanged", await _memory.HeadAsync(ct).ConfigureAwait(false), null,
                Diff(plan.Added, plan.Removed, plan.Changed, plan.Unchanged), Resolved(0, 0, 0, 0), 0, 0, 0, plan.WithoutAttendeeList);

        if (dryRun) plan.Request["confirm"] = false;
        var answer = await _memory.RememberAsync(plan.Request, new WriteContext("import", Tool, logged), ct).ConfigureAwait(false);
        if (!dryRun) LayerBatches.RequireCommitted(answer);
        var results = answer["results"] as JsonArray;
        var createdPeople = plan.PersonOp.Values.Count(at => results is not null && at < results.Count && results[at]?["entities"] is JsonArray { Count: > 0 });
        return Answer(dryRun ? "dry_run" : "committed", answer["revision"]?.GetValue<long>() ?? 0, answer["import"]?.GetValue<string>(),
            Diff(plan.Added, plan.Removed, plan.Changed, plan.Unchanged), Resolved(plan.StatementsAdded, plan.EvidenceAdded, plan.RetractionsAdded, plan.CandidateLinks),
            createdPeople, plan.PersonOp.Count - createdPeople, plan.CandidateLinks, plan.WithoutAttendeeList);
    }

    /// <summary>The <c>email</c> statements of the given entities (not retracted), lower case, by <see cref="IMemory.RecallAsync"/>.</summary>
    private async Task<Dictionary<string, HashSet<string>>> EmailsOfAsync(IEnumerable<string> entities, CancellationToken ct)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var ids = entities.Distinct(StringComparer.Ordinal).ToList();
        for (var at = 0; at < ids.Count; at += 10)
        {
            var chunk = ids.Skip(at).Take(10).ToList();
            var answer = await _memory.RecallAsync(new JsonObject
            {
                ["entities"] = V2Json.Strings(chunk), ["predicates"] = new JsonArray("email"), ["depth"] = 0,
            }, ct).ConfigureAwait(false);
            foreach (var ent in (answer["entities"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (ent["entity"]?.GetValue<string>() is not { } id) continue;
                var set = map.TryGetValue(id, out var s) ? s : map[id] = new HashSet<string>(StringComparer.Ordinal);
                foreach (var st in (ent["statements"]?["email"] as JsonArray ?? []).OfType<JsonObject>())
                    if (st["retracted"] is null && st["value"]?["text"]?.GetValue<string>() is { } t) set.Add(t.ToLowerInvariant());
            }
        }
        return map;
    }
}

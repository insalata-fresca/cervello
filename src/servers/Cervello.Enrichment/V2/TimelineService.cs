using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.V2;

/// <summary>Timeline routes (contract 6.5 and 6.6): log one event, query events.</summary>
public sealed class TimelineService
{
    public const string ToolName = "cervello_timeline_log";
    private static readonly string[] LoggableKinds = ["decision", "commitment", "note", "event", "session"];
    private readonly V2Env _env;

    public TimelineService(V2Env env) => _env = env;

    // ── POST /v2/timeline/log ───────────────────────────────────────────────────────────────────

    public async Task<JsonObject> LogAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var atText = rq.String("at", singleLine: true, maxLen: 16);
        var kind = rq.String("kind", required: true, singleLine: true, maxLen: 20)!;
        var title = rq.String("title", required: true, singleLine: true, maxLen: 120)!;
        var text = rq.String("text", required: true, maxLen: 4000)!;
        var people = rq.Strings("people", 30, 1, 60) ?? [];
        var source = rq.String("source", required: true, singleLine: true, maxLen: 2000)!;
        var aboutGiven = rq.Strings("about", AboutRefs.MaxItems, 1, AboutRefs.MaxLength) ?? [];
        var logged = LoggedInfo.Read(rq, _env.Clock);
        var confirm = rq.Bool("confirm");
        rq.RejectUnknown();
        // the event id is derived from at; without it a retry a minute later would be another event, left without its links
        if (aboutGiven.Count > 0 && atText is null)
            throw V2Exception.BadRequest("at_required_with_about", "at is required when about is given", V2Exception.Problem("at", "required with about"));

        if (!LoggableKinds.Contains(kind, StringComparer.Ordinal))
            throw V2Exception.BadRequest("kind_invalid", "kind must be decision, commitment, note, event or session", V2Exception.Problem("kind", "not allowed here"));
        string at;
        if (atText is null) at = logged.Minute;
        else if (V2Request.TryMinute(atText, out _)) at = atText;
        else if (V2Request.TryDate(atText, out _)) at = atText + "T00:00";
        else throw V2Exception.BadRequest("invalid_field", "at must be YYYY-MM-DDTHH:MM or YYYY-MM-DD", V2Exception.Problem("at", "must be YYYY-MM-DDTHH:MM or YYYY-MM-DD"));
        if (!SourceRefs.IsValid(source))
            throw V2Exception.BadRequest("source_invalid", "source is not a valid reference", V2Exception.Problem("source", "invalid reference"));

        if (_env.Memory is not null)
            return await LogLayerAsync(_env.Memory, atText, at, kind, title, text, people, aboutGiven, source, logged, confirm, ct).ConfigureAwait(false);
        // without the layer there is no entity an event could be about (15.3): every given ref is unknown
        if (aboutGiven.Count > 0) await AboutRefs.ResolveAsync(null, new Dictionary<string, List<string>> { ["about"] = aboutGiven }, ct).ConfigureAwait(false);

        var known = await _env.People.SlugsAsync(ct).ConfigureAwait(false);
        var unknown = people.Where(p => !known.Contains(p)).ToList();
        if (unknown.Count > 0)
            throw V2Exception.BadRequest("unknown_person", "some people do not exist",
                new JsonArray(unknown.Select(s => (JsonNode)new JsonObject { ["path"] = "people", ["problem"] = "unknown person: " + s }).ToArray()));

        var normTitle = TimelineFile.NormaliseTitle(title);
        var slugs = people.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
        var id = TimelineFile.HashedEventId(kind, at, normTitle, slugs, source);
        var ev = new TimelineEvent(id, at, kind, normTitle, slugs, source,
            $"{logged.By}:{ToolName} @ {logged.Minute}", TimelineFile.NormaliseBody(text));
        var month = at[..7];
        var path = TimelineFile.PathOf(month);

        string status = "preview";
        string? commit = null;
        if (confirm)
        {
            var action = "created";
            var res = await RepoMutator.UpdateAsync(_env.Repo, path, bytes =>
            {
                var (next, a) = TimelineFile.Upsert(bytes is null ? null : Encoding.UTF8.GetString(bytes), month, ev, logged.Today);
                action = a;
                return a == "unchanged" ? null : Encoding.UTF8.GetBytes(next);
            }, V2Env.Commit("timeline/log", id, logged.By), ct).ConfigureAwait(false);
            status = res.Action == "unchanged" ? "unchanged" : action;
            commit = res.Commit;
        }
        return new JsonObject
        {
            ["status"] = status, ["id"] = id, ["path"] = path, ["block"] = TimelineFile.RenderBlock(ev), ["commit"] = commit,
        };
    }

    // ── GET /v2/timeline/events ─────────────────────────────────────────────────────────────────

    public async Task<JsonObject> EventsAsync(
        string? person, string? from, string? to, string? kind, string? q, int? limit, string? order, CancellationToken ct, string? about = null)
    {
        var now = _env.Clock.NowLocal;
        var defaultFrom = new DateTime(now.Year, now.Month, 1).AddMonths(-11);
        var defaultTo = new DateTime(now.Year, now.Month, 1).AddMonths(2).AddMinutes(-1);
        var fromText = from is null ? ZurichTime.Minute(defaultFrom) : Bound(from, "from", "T00:00");
        var toText = to is null ? ZurichTime.Minute(defaultTo) : Bound(to, "to", "T23:59");
        if (kind is not null && !TimelineFile.Kinds.Contains(kind, StringComparer.Ordinal))
            throw V2Exception.BadRequest("kind_invalid", "unknown kind", V2Exception.Problem("kind", "must be one of the six kinds"));
        var lim = limit ?? 20;
        if (lim is < 1 or > 100)
            throw V2Exception.BadRequest("invalid_field", "limit must be 1..100", V2Exception.Problem("limit", "must be 1..100"));
        var ord = order ?? "desc";
        if (ord is not ("asc" or "desc"))
            throw V2Exception.BadRequest("invalid_field", "order must be asc or desc", V2Exception.Problem("order", "must be asc or desc"));

        V2Request.TryMinute(fromText, out var f);
        V2Request.TryMinute(toText, out var t);
        var months = t >= f ? TimelineFile.MonthsBetween(f, t) : [];
        if (months.Count > 36)
            throw V2Exception.BadRequest("window_too_large", "the window touches more than 36 month files", V2Exception.Problem("from", "window too large"));

        if (_env.Memory is not null) return await EventsLayerAsync(_env.Memory, person, about, fromText, toText, f, t, kind, q, lim, ord, ct).ConfigureAwait(false);
        // without the layer no entity is known, so nothing can be about one (15.3)
        if (about is not null) throw V2Exception.NotFound("unknown_entity", "no entity with this reference");

        if (person is not null)
        {
            var exists = PersonFiles.IsValidSlug(person)
                && await RepoMutator.Guard(() => _env.Repo.ReadAsync(PeopleStore.PathOf(person), ct)).ConfigureAwait(false) is not null;
            if (!exists) throw V2Exception.NotFound("unknown_person", "no person with this slug");
        }

        var all = await _env.Timeline.EventsAsync(months, ct).ConfigureAwait(false);
        var matched = all.Where(e =>
                string.CompareOrdinal(e.At, fromText) >= 0 && string.CompareOrdinal(e.At, toText) <= 0
                && (person is null || e.People.Contains(person, StringComparer.Ordinal))
                && (kind is null || e.Kind == kind)
                && (q is null || e.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || e.Text.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var sorted = (ord == "asc"
            ? matched.OrderBy(e => e.At, StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal)
            : matched.OrderByDescending(e => e.At, StringComparer.Ordinal).ThenByDescending(e => e.Id, StringComparer.Ordinal)).ToList();

        var arr = new JsonArray();
        foreach (var e in sorted.Take(lim))
            arr.Add(new JsonObject
            {
                ["id"] = e.Id, ["at"] = e.At, ["kind"] = e.Kind, ["title"] = e.Title, ["people"] = V2Json.Strings(e.People),
                ["source"] = e.Source, ["logged"] = e.Logged, ["text"] = e.Text, ["about"] = new JsonArray(),
            });
        return new JsonObject
        {
            ["window"] = new JsonObject { ["from"] = fromText, ["to"] = toText },
            ["count"] = arr.Count,
            ["truncated"] = sorted.Count > lim,
            ["events"] = arr,
        };
    }

    // ── the layer (contract 9.1, switch on) ─────────────────────────────────────────────────────

    private async Task<JsonObject> LogLayerAsync(
        IMemory memory, string? atText, string at, string kind, string title, string text, List<string> people, List<string> aboutGiven, string source,
        LoggedInfo logged, bool confirm, CancellationToken ct)
    {
        var refs = new PersonRefs(memory);
        var entities = new List<string>();
        var outRefs = new List<string>();
        var unknown = new List<string>();
        var warnings = new List<string>();
        foreach (var given in people.Distinct(StringComparer.Ordinal))
        {
            var ent = await refs.EntityAsync(given, ct).ConfigureAwait(false);
            if (ent is null) { unknown.Add(given); continue; }
            if (PersonRefs.IsSlug(given) && !warnings.Contains("slug_deprecated")) warnings.Add("slug_deprecated");
            entities.Add(ent);
            outRefs.Add(await refs.OutAsync(ent, ct).ConfigureAwait(false));
        }
        if (unknown.Count > 0) throw PersonRefs.UnknownPeople(unknown);
        // about is checked in a preview too; it is not part of the event id (15.3)
        var about = (await AboutRefs.ResolveAsync(memory, new Dictionary<string, List<string>> { ["about"] = aboutGiven }, ct).ConfigureAwait(false))["about"];

        var normTitle = TimelineFile.NormaliseTitle(title);
        var slugs = outRefs.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
        var id = TimelineFile.HashedEventId(kind, at, normTitle, slugs, source);
        var ev = new TimelineEvent(id, at, kind, normTitle, slugs, source,
            $"{logged.By}:{ToolName} @ {logged.Minute}", TimelineFile.NormaliseBody(text));

        var status = "preview";
        JsonObject? aboutPlan = null;
        var dayOnly = atText is not null && !V2Request.TryMinute(atText, out _);
        // step 1: the base save, exactly the batch it was before 15.3 (about never takes part in it)
        var batch = LayerBatches.TimelineLog(new TimelineLogPlan(id, kind, at, dayOnly, normTitle, text, source, logged, entities));
        if (confirm)
        {
            var answer = LayerBatches.RequireCommitted(
                await memory.RememberAsync(batch, logged.Context(ToolName), ct).ConfigureAwait(false));
            // step 2: the links, in their own change-set, only when about was sent
            var links = await LayerLinks.WriteAsync(memory, LayerLinks.Request(batch, [new EventLinks(id, about)], true),
                logged.Context(ToolName), ct).ConfigureAwait(false);
            status = LayerLinks.ActionFor(answer, 0, links);
        }
        else if (about.Count > 0)
        {
            // a preview with about runs the base preview (a request that would 409 on confirm says so now) and returns the link plan
            var preview = (JsonObject)batch.DeepClone();
            preview["confirm"] = false;
            var p = await memory.RememberAsync(preview, logged.Context(ToolName), ct).ConfigureAwait(false);
            if (p["status"]?.GetValue<string>() is not ("preview" or "committed")) LayerBatches.RequireCommitted(p);
            var planned = await LayerLinks.WriteAsync(memory, LayerLinks.Request(batch, [new EventLinks(id, about)], false),
                logged.Context(ToolName), ct).ConfigureAwait(false);
            aboutPlan = new JsonObject { ["write"] = new JsonArray(), ["in_force"] = new JsonArray() };
            foreach (var (part, from) in new[] { ("write", "would_insert"), ("in_force", "in_force") })
                foreach (var x in planned.Answer?[from]?.AsArray() ?? [])
                    ((JsonArray)aboutPlan[part]!).Add(await refs.OutAsync(x!["target"]!.GetValue<string>(), ct).ConfigureAwait(false));
        }
        var result = new JsonObject
        {
            ["status"] = status, ["id"] = id, ["path"] = "layer:event/" + id, ["block"] = TimelineFile.RenderBlock(ev), ["commit"] = null,
        };
        if (aboutPlan is not null) result["about_plan"] = aboutPlan;
        if (warnings.Count > 0) result["warnings"] = V2Json.Strings(warnings);
        return result;
    }

    private async Task<JsonObject> EventsLayerAsync(
        IMemory memory, string? person, string? about, string fromText, string toText, DateTime from, DateTime to, string? kind, string? q,
        int lim, string ord, CancellationToken ct)
    {
        var refs = new PersonRefs(memory);
        string? entity = null;
        if (person is not null)
        {
            entity = await refs.EntityAsync(person, ct).ConfigureAwait(false);
            if (entity is null) throw V2Exception.NotFound("unknown_person", "no person with this slug");
        }
        // about=: the events that involve the entity or are about it (15.2); person keeps its meaning (took part)
        string? involving = null;
        if (about is not null)
        {
            involving = await AboutRefs.EntityAsync(memory, about, ct).ConfigureAwait(false);
            if (involving is null || await memory.EntityKindAsync(involving, ct).ConfigureAwait(false) is not { } k)
                throw V2Exception.NotFound("unknown_entity", "no entity with this reference");
            if (k == "event") throw V2Exception.BadRequest("about_event", "an event is never the target of about", V2Exception.Problem("about", "names an event"));
        }
        // one more than asked, to know whether the answer was cut
        var rows = entity is null
            ? await memory.EventsAsync(involving, from, to, kind, q, lim + 1, ord == "desc", ct).ConfigureAwait(false)
            : await memory.EventsFilteredAsync(entity, involving, from, to, kind, q, lim + 1, ord == "desc", ct).ConfigureAwait(false);
        var arr = new JsonArray();
        foreach (var r in rows.Take(lim))
        {
            var people = new List<string>();
            foreach (var pr in r.PeopleRefs)
                people.Add(PersonRefs.EntityIdRx.IsMatch(pr) ? await refs.OutAsync(pr, ct).ConfigureAwait(false) : pr);
            var aboutOut = new List<string>();
            foreach (var ar in r.AboutRefs) aboutOut.Add(await refs.OutAsync(ar, ct).ConfigureAwait(false));
            arr.Add(new JsonObject
            {
                ["id"] = r.LegacyKey ?? r.EventId,
                ["at"] = ZurichTime.Minute(r.OccurredAt ?? from),
                ["kind"] = r.Kind,
                ["title"] = r.Title,
                ["people"] = V2Json.Strings(people),
                // the source refs the event was logged with (locator.sources), else its document or change-set source; never empty
                ["source"] = SourceOf(r),
                ["logged"] = $"{r.LoggedBy}:{r.Tool} @ {r.RecordedAtMinute}",
                ["text"] = r.Summary ?? "",
                ["about"] = V2Json.Strings(aboutOut),
            });
        }
        return new JsonObject
        {
            ["window"] = new JsonObject { ["from"] = fromText, ["to"] = toText },
            ["count"] = arr.Count,
            ["truncated"] = rows.Count > lim,
            ["events"] = arr,
        };
    }

    private static string SourceOf(EventRow r)
    {
        if (r.Locator?["sources"] is JsonArray { Count: > 0 } sources)
            return string.Join(' ', sources.Select(x => x?.GetValue<string>()).Where(x => !string.IsNullOrEmpty(x)));
        return string.IsNullOrEmpty(r.Source) ? "layer:change_set/" + r.Revision : r.Source;
    }

    private static string Bound(string value, string name, string timeOfDay)
    {
        if (V2Request.TryMinute(value, out _)) return value;
        if (V2Request.TryDate(value, out _)) return value + timeOfDay;
        throw V2Exception.BadRequest("invalid_field", $"{name} must be YYYY-MM-DD or YYYY-MM-DDTHH:MM", V2Exception.Problem(name, "invalid date"));
    }
}

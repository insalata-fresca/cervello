using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.MemoryRewire;

public sealed record TranscriptCommitInput(
    string Id, string RecordedAt, string Title, string Status, string RawSha, string Attributed,
    IReadOnlyList<string> Participants, IReadOnlyList<string> Unresolved, IReadOnlyList<AliasDecision> Aliases,
    string? Summary, IReadOnlyList<EventDecision> Events, string Tool, LoggedInfo Logged)
{
    /// <summary>Entity ids the transcript event is about (resolved; each <see cref="EventDecision.About"/> holds resolved ids here too).</summary>
    public IReadOnlyList<string> About { get; init; } = [];
}

/// <summary>
/// <c>POST /v2/transcripts/commit</c> with the layer switch on (contract 9.1). The git index copy is still written (D4);
/// the timeline and the people files are not (D5). Everything else goes in ONE <c>remember</c> change-set.
/// </summary>
internal static class TranscriptLayer
{
    public static async Task<JsonObject> CommitAsync(V2Env env, PersonRefs refs, TranscriptCommitInput c, CancellationToken ct)
    {
        var memory = env.Memory!;
        var id = c.Id;
        var written = new List<string>();
        var wrote = new List<JsonObject>();
        string? kept = null;
        var message = V2Env.Commit("transcripts/commit", id, c.Logged.By);

        // step 1: the index copy (same rules as before, including "a downgrade never happens")
        var indexPath = $"transcripts/{id[..4]}/{id}.md";
        var indexBytes = Encoding.UTF8.GetBytes(c.Attributed);
        var idx = await RepoMutator.UpdateAsync(env.Repo, indexPath, current =>
        {
            kept = null;
            if (current is null) return indexBytes;
            var sfm = FrontMatter.Parse(Encoding.UTF8.GetString(current));
            if (sfm?.Scalar("raw_sha256") != c.RawSha)
                throw V2Exception.BadRequest("id_conflict", "an archived transcript with this id has a different raw text");
            if (current.AsSpan().SequenceEqual(indexBytes)) return null;
            if (c.Status == "needs_review" && sfm?.Scalar("status") == "attributed") { kept = "attributed"; return null; }
            return indexBytes;
        }, message, ct, written).ConfigureAwait(false);
        wrote.Add(Entry(indexPath, idx, written));

        // step 2: resolve every reference once
        var warnings = new List<string>();
        async Task<string> EntityOf(string given)
        {
            if (PersonRefs.IsSlug(given) && !warnings.Contains("slug_deprecated")) warnings.Add("slug_deprecated");
            return (await refs.EntityAsync(given, ct).ConfigureAwait(false)) ?? throw V2Exception.Internal();
        }
        var participantEntities = new List<string>();
        foreach (var p in c.Participants) participantEntities.Add(await EntityOf(p).ConfigureAwait(false));
        var aliasPlans = new List<AliasPlan>();
        foreach (var a in c.Aliases) aliasPlans.Add(new AliasPlan(await EntityOf(a.Slug).ConfigureAwait(false), a.Alias));

        var source = LayerBatches.TranscriptArchivePath(id);
        var eventPlans = new List<EventPlan>();
        foreach (var e in c.Events)
        {
            var title = TimelineFile.NormaliseTitle(e.Title);
            var entities = new List<string>();
            var outRefs = new List<string>();
            foreach (var p in e.People.Distinct(StringComparer.Ordinal))
            {
                var ent = await EntityOf(p).ConfigureAwait(false);
                entities.Add(ent);
                outRefs.Add(await refs.OutAsync(ent, ct).ConfigureAwait(false));
            }
            eventPlans.Add(new EventPlan(TimelineFile.HashedEventId(e.Kind, e.At, title, outRefs, source), e.Kind, e.At, e.Title, e.Text, entities) { About = e.About });
        }
        var allEventIds = new List<string> { TimelineFile.TranscriptEventId(id) };
        allEventIds.AddRange(eventPlans.Select(e => e.LegacyKey));

        // a kept attributed save writes nothing to the layer: links sent with it cannot be honoured, so the request fails closed (nothing was written)
        if (kept == "attributed" && (c.About.Count > 0 || c.Events.Any(e => e.About.Count > 0)))
            throw new V2Exception(409, "conflict", "about_on_kept_transcript", "an attributed copy is kept; about links cannot be added by this save");

        JsonObject? answer = null;
        var links = LinksWritten.None;
        if (kept != "attributed")
        {
            var plan = new TranscriptPlan(id, c.RecordedAt, c.Title, c.Status, c.Tool, c.Logged, c.Attributed, c.Summary,
                participantEntities, c.Unresolved, aliasPlans, eventPlans);
            // step 1: the base save, exactly the batch it was before 15.3 (about never takes part in it)
            var batch = LayerBatches.Transcript(plan);
            answer = LayerBatches.RequireCommitted(
                await memory.RememberAsync(batch, c.Logged.Context(c.Tool), ct).ConfigureAwait(false));
            wrote.Add(LayerBatches.LayerWrote(answer));
            // step 2: the about links of the transcript event and of each decision, merged per event key, in one change-set of their own
            var wanted = new List<EventLinks> { new(allEventIds[0], c.About) };
            wanted.AddRange(eventPlans.Select(e => new EventLinks(e.LegacyKey, e.About)));
            links = await LayerLinks.WriteAsync(memory, LayerLinks.Request(batch, wanted, true), c.Logged.Context(c.Tool), ct).ConfigureAwait(false);
            if (links.Wrote) wrote.Add(LayerLinks.Wrote(links));
        }
        else
        {
            wrote.Add(new JsonObject { ["path"] = "layer:change_set/" + await memory.HeadAsync(ct).ConfigureAwait(false), ["action"] = "unchanged", ["commit"] = null });
        }

        var eventsOut = new JsonArray();
        for (var i = 0; i < allEventIds.Count; i++)
            eventsOut.Add(new JsonObject
            {
                ["id"] = allEventIds[i],
                ["action"] = answer is null ? "unchanged" : LayerLinks.ActionFor(answer, i, links),
            });

        // people: last_seen is computed, never stored (9.1)
        var addedBy = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (var j = 0; j < aliasPlans.Count; j++)
        {
            var op = 1 + eventPlans.Count + j;
            if (answer is not null && LayerBatches.EventAction(answer, op) == "created")
            {
                if (!addedBy.TryGetValue(aliasPlans[j].EntityId, out var l)) addedBy[aliasPlans[j].EntityId] = l = [];
                l.Add(aliasPlans[j].Alias);
            }
        }
        var rows = new List<(string Out, JsonObject Row)>();
        foreach (var ent in participantEntities.Concat(aliasPlans.Select(a => a.EntityId)).Distinct(StringComparer.Ordinal))
        {
            var last = await memory.LastSeenAsync(ent, ct).ConfigureAwait(false);
            var outRef = await refs.OutAsync(ent, ct).ConfigureAwait(false);
            rows.Add((outRef, new JsonObject
            {
                ["slug"] = outRef,
                ["last_seen"] = last?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["aliases_added"] = V2Json.Strings(addedBy.GetValueOrDefault(ent) ?? []),
            }));
        }
        var peopleOut = new JsonArray();
        foreach (var (_, row) in rows.OrderBy(r => r.Out, StringComparer.Ordinal)) peopleOut.Add(row);

        var any = wrote.Any(w => w["action"]!.GetValue<string>() != "unchanged");
        var result = new JsonObject
        {
            ["status"] = any ? "committed" : "unchanged",
            ["kept"] = kept,
            ["transcript_id"] = id,
            ["wrote"] = new JsonArray(wrote.ToArray<JsonNode?>()),
            ["events"] = eventsOut,
            ["people"] = peopleOut,
        };
        if (warnings.Count > 0) result["warnings"] = V2Json.Strings(warnings);
        return result;
    }

    private static JsonObject Entry(string path, MutateResult r, List<string> written)
    {
        var o = new JsonObject { ["path"] = path, ["action"] = r.Action };
        if (r.Action != "unchanged") { o["commit"] = r.Commit; written.Add(path); }
        return o;
    }
}

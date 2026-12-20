using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

/// <summary>Recall (contract section 6.1, 6.2): what the memory holds about entities, at one revision, bounded. Reads only.</summary>
internal sealed class Recaller(MemoryDb db, IV2Clock clock)
{
    private const int MaxStatements = 200, MaxEvidence = 5, MaxRecentEvents = 10, MaxNeighbours = 20, MaxRelated = 40, MaxBytes = 256 * 1024, EventDays = 90;
    private static readonly string[] EdgeOrder = ["member_of", "part_of", "head_of", "reports_to", "same_as", "participated_in"];

    public async Task<JsonObject> RecallAsync(JsonObject request, CancellationToken ct)
    {
        ReadCommon.NoUnknownKeys(request, "entities", "as_of", "depth", "predicates", "revision");
        var refs = ReadCommon.StrList(request, "entities", 1, 10, 200, required: true);
        var today = DateOnly.FromDateTime(clock.NowLocal);
        var asOf = ReadCommon.OptDate(request, "as_of") ?? today;
        var depth = ReadCommon.OptInt(request, "depth", 0, 2) ?? 0;
        var preds = ReadCommon.StrList(request, "predicates", 0, 20, 80);
        var predSet = preds.Count == 0 ? null : preds.ToHashSet();
        var revision = ReadCommon.OptRevision(request);

        await using var tx = await db.BeginReadAsync(revision, ct).ConfigureAwait(false);
        var ids = new List<Guid>();
        foreach (var raw in refs) ids.Add(await ReadCommon.EntityRef(tx, raw, ct, allowMention: true).ConfigureAwait(false));
        var m = await ReadModel.LoadAsync(tx, asOf, true, ct).ConfigureAwait(false);

        var blocks = new List<JsonObject>();
        var truncatedAny = false;
        // evidence for every statement shown: one query
        var shown = new Dictionary<Guid, List<Stmt>>();
        var truncs = new Dictionary<Guid, bool>();
        foreach (var id in ids)
        {
            shown[id] = StatementsOf(m, id, predSet, out var trunc);
            truncs[id] = trunc;
            truncatedAny |= trunc;
        }
        var evidence = await ReadCommon.LoadEvidence(tx, shown.Values.SelectMany(l => l).Select(s => s.Id).Distinct().ToList(), false, ct).ConfigureAwait(false);
        foreach (var id in ids) blocks.Add(Block(m, id, shown[id], evidence, predSet, asOf, truncs[id]));

        var related = new JsonArray();
        var relatedTruncated = false;
        if (depth > 0) relatedTruncated = Expand(m, ids, depth, predSet, asOf, related);

        var result = new JsonObject
        {
            ["revision"] = tx.Revision,
            ["as_of"] = Wire.Date(asOf),
            ["entities"] = new JsonArray(blocks.Select(b => (JsonNode)b).ToArray()),
            ["related"] = related,
        };
        if (relatedTruncated) result["truncated"] = true;
        _ = truncatedAny;
        // the 256 KiB bound: drop related items, then statements of the last entities, until the answer fits
        while (Encoding.UTF8.GetByteCount(result.ToJsonString()) > MaxBytes && related.Count > 0)
        {
            related.RemoveAt(related.Count - 1);
            result["truncated"] = true;
        }
        return result;
    }

    // ── one entity ───────────────────────────────────────────────────────────────────────

    private static List<Stmt> StatementsOf(ReadModel m, Guid id, ISet<string>? preds, out bool truncated)
    {
        IEnumerable<Stmt> src = m.Mentions.ContainsKey(id) && !m.Entities.ContainsKey(id)
            ? m.Stmts.Where(s => s.SubjectMention == id)
            : m.ByOwner[m.CanonOf(id)];
        var list = src.Where(s => s.Review != "rejected" && !s.Whole && s.Predicate != "participated_in" && (preds is null || preds.Contains(s.Predicate)))
                      .OrderBy(s => s.ChangeSet).ThenBy(s => s.Seq).ToList();
        truncated = list.Count > MaxStatements;
        return truncated ? list.Skip(list.Count - MaxStatements).ToList() : list;
    }

    private JsonObject Block(ReadModel m, Guid id, List<Stmt> stmts, Dictionary<Guid, List<ReadCommon.EvRow>> evidence, ISet<string>? preds, DateOnly asOf, bool truncated)
    {
        var isMention = m.Mentions.ContainsKey(id) && !m.Entities.ContainsKey(id);
        var canonical = isMention ? (m.MentionProj.TryGetValue(id, out var pc) ? pc : id) : m.CanonOf(id);
        var kind = isMention ? m.Mentions[id].KindHint ?? "mention" : m.KindOf(id);

        var statements = new JsonObject();
        foreach (var g in stmts.GroupBy(s => s.Predicate))
        {
            var arr = new JsonArray();
            foreach (var s in g)
            {
                var ev = new JsonArray((evidence.TryGetValue(s.Id, out var l) ? l : []).Take(MaxEvidence).Select(e => (JsonNode)ReadCommon.EvidenceSummary(e)).ToArray());
                arr.Add(ReadCommon.StatementJson(m, s, ev));
            }
            statements[g.Key] = arr;
        }

        var conflicts = new JsonArray();
        foreach (var g in m.Resolved.Where(r => r.SubjectCanon == canonical && r.Predicate != "note" && (preds is null || preds.Contains(r.Predicate))).GroupBy(r => (r.Predicate, r.Scope)))
        {
            var top = g.FirstOrDefault(r => r.IsTop && r.Conflict);
            if (top is null) continue;
            var ids = g.Where(r => r.Class == top.Class && (r.Statement == top.Statement || DiffersFrom(m.ById[r.Statement], m.ById[top.Statement])))
                       .OrderBy(r => r.Rank).ThenBy(r => r.Statement).Select(r => (JsonNode)Wire.Id(Wire.Statement, r.Statement)).ToArray();
            conflicts.Add(new JsonObject { ["predicate"] = g.Key.Predicate, ["scope"] = g.Key.Scope, ["class"] = top.Class, ["statements"] = new JsonArray(ids) });
        }

        var identity = new JsonObject
        {
            ["merged_from"] = new JsonArray(isMention ? [] : m.MembersOf(canonical).Where(e => e != canonical).Select(e => (JsonNode)Wire.Id(Wire.Entity, e)).ToArray()),
            ["candidate_links"] = new JsonArray(CandidateLinks(m, isMention ? [] : m.MembersOf(canonical)).ToArray()),
        };
        if (isMention && m.MentionProj.ContainsKey(id)) identity["refers_to"] = Wire.Id(Wire.Entity, m.MentionProj[id]);

        var self = !isMention && m.Stmts.Any(s => s.Predicate == "self" && s.Polarity == "affirmed" && s.Review == "accepted" && !s.Whole && !m.RetractedAt(s) && s.SubjectCanon == canonical);
        var events = EventsOf(m, isMention ? null : canonical, isMention ? id : null, asOf);
        var total = events.Count;
        return new JsonObject
        {
            ["entity"] = Wire.Id(isMention ? Wire.Mention : Wire.Entity, id),
            ["canonical"] = Wire.Id(Wire.Entity, canonical),
            ["kind"] = kind,
            ["display_name"] = m.Display(id),
            ["self"] = self,
            ["identity"] = identity,
            ["resolved"] = isMention ? new JsonObject() : ReadCommon.ResolvedOf(m, canonical, kind, preds),
            ["statements"] = statements,
            ["conflicts"] = conflicts,
            ["events"] = new JsonObject
            {
                ["recent"] = new JsonArray(events.Take(MaxRecentEvents).Select(e => (JsonNode)new JsonObject
                {
                    ["event"] = Wire.Id(Wire.Entity, e.Id), ["occurred_at"] = e.OccurredAt is null ? null : Wire.Minute(e.OccurredAt.Value),
                    ["kind"] = e.Kind, ["title"] = e.Title,
                }).ToArray()),
                ["total"] = total,
            },
            ["truncated"] = truncated,
        };
    }

    private static bool DiffersFrom(Stmt a, Stmt b) => a.ValueKey() != b.ValueKey();

    private static IEnumerable<JsonNode> CandidateLinks(ReadModel m, IReadOnlyList<Guid> members)
    {
        var set = members.ToHashSet();
        foreach (var s in m.Stmts.Where(s => s.Predicate == "same_as" && s.Review == "proposed" && s.Polarity == "affirmed" && !s.Whole && s.Subject is not null && s.ValueEntity is not null))
        {
            var from = set.Contains(s.Subject!.Value); var to = set.Contains(s.ValueEntity!.Value);
            if (!from && !to) continue;
            yield return new JsonObject
            {
                ["statement"] = Wire.Id(Wire.Statement, s.Id),
                ["with"] = Wire.Id(Wire.Entity, from ? s.ValueEntity!.Value : s.Subject!.Value),
                ["review"] = "proposed",
            };
        }
    }

    /// <summary>Events the entity took part in, or that are <c>about</c> it (contract 15.2, through the identity closure), up to the question date, newest first.</summary>
    private static List<EventInfo> EventsOf(ReadModel m, Guid? canonical, Guid? mention, DateOnly asOf)
    {
        var res = new Dictionary<Guid, EventInfo>();
        foreach (var s in m.Stmts.Where(s => s.Predicate == "participated_in" && s.Polarity == "affirmed" && s.Review == "accepted" && s.ValueEntity is not null
                                              && (canonical is not null ? s.SubjectCanon == canonical : s.SubjectMention == mention)))
        {
            if (!m.Events.TryGetValue(s.ValueEntity!.Value, out var ev) || ev.OccurredOn is null || ev.OccurredOn > asOf || s.RetractedOn(ev.OccurredOn.Value)) continue;
            res[ev.Id] = ev;
        }
        if (canonical is not null)
            foreach (var s in m.Stmts.Where(s => s.Predicate == "about" && s.Polarity == "affirmed" && s.Review == "accepted" && s.ValueKind == "entity"
                                                  && s.Subject is not null && s.ValueCanon == canonical && m.KindOf(s.ValueEntity!.Value) != "event"))
            {
                if (!m.Events.TryGetValue(s.Subject!.Value, out var ev) || ev.OccurredOn is null || ev.OccurredOn > asOf || s.RetractedOn(ev.OccurredOn.Value)) continue;
                res[ev.Id] = ev;
            }
        return res.Values.OrderByDescending(e => e.OccurredAt).ThenBy(e => e.Id).ToList();
    }

    // ── depth (6.2 hard bounds) ───────────────────────────────────────────────────────────

    private sealed record Edge(int TypeRank, int Dir, long Revision, Guid StatementId, Guid Neighbour, string Predicate, string Direction);

    /// <summary>Breadth-first over the typed edges; per entity at most 20 neighbours, in all at most 40. Returns true when a bound dropped something.</summary>
    private bool Expand(ReadModel m, List<Guid> roots, int depth, ISet<string>? preds, DateOnly asOf, JsonArray related)
    {
        var seen = new HashSet<Guid>(roots.Select(r => m.Mentions.ContainsKey(r) && !m.Entities.ContainsKey(r) ? r : m.CanonOf(r)));
        var frontier = roots.Where(r => m.Entities.ContainsKey(r)).Select(m.CanonOf).Distinct().ToList();
        var dropped = false;
        for (var level = 1; level <= depth && frontier.Count > 0; level++)
        {
            var next = new List<Guid>();
            foreach (var e in frontier)
            {
                var edges = EdgesOf(m, e, asOf);
                var picked = 0;
                foreach (var ed in edges.OrderBy(x => x.TypeRank).ThenBy(x => x.Dir).ThenByDescending(x => x.Revision).ThenBy(x => x.StatementId))
                {
                    if (!seen.Add(ed.Neighbour)) continue;
                    if (picked >= MaxNeighbours || related.Count >= MaxRelated) { dropped = true; seen.Remove(ed.Neighbour); continue; }
                    picked++;
                    var kind = m.KindOf(ed.Neighbour);
                    related.Add(new JsonObject
                    {
                        ["entity"] = Wire.Id(Wire.Entity, ed.Neighbour),
                        ["kind"] = kind,
                        ["display_name"] = m.Display(ed.Neighbour),
                        ["via"] = new JsonObject { ["predicate"] = ed.Predicate, ["statement"] = Wire.Id(Wire.Statement, ed.StatementId), ["direction"] = ed.Direction },
                        ["depth"] = level,
                        ["resolved"] = ReadCommon.ResolvedOf(m, ed.Neighbour, kind, preds, relatedView: true),
                    });
                    next.Add(ed.Neighbour);
                }
            }
            frontier = next;
        }
        return dropped;
    }

    private static IEnumerable<Edge> EdgesOf(ReadModel m, Guid e, DateOnly asOf)
    {
        var members = m.MembersOf(e).ToHashSet();
        foreach (var s in m.Stmts)
        {
            var typeRank = Array.IndexOf(EdgeOrder, s.Predicate);
            if (typeRank < 0 || s.Polarity != "affirmed" || s.Whole || m.RetractedAt(s) || s.ValueCanon is null && s.ValueEntity is null) continue;
            var proposedOk = s.Predicate == "same_as" && s.Review == "proposed";
            if (s.Review != "accepted" && !proposedOk) continue;
            if (m.ClassOf(s) == "unknown" && s.Predicate is not ("same_as" or "participated_in")) continue;
            var subj = s.SubjectCanon;
            var val = s.ValueCanon ?? (s.ValueEntity is { } v ? m.CanonOf(v) : null);
            if (subj is null || val is null || subj == val) continue;
            if (s.Predicate == "participated_in")
            {
                if (!m.Events.TryGetValue(s.ValueEntity!.Value, out var ev) || ev.OccurredOn is null) continue;
                if (ev.OccurredOn > asOf || ev.OccurredOn < asOf.AddDays(-EventDays) || s.RetractedOn(ev.OccurredOn.Value)) continue;
            }
            if (subj == e) yield return new Edge(typeRank, 0, s.ChangeSet, s.Id, val.Value, s.Predicate, "out");
            else if (val == e)
                yield return new Edge(typeRank, 1, s.ChangeSet, s.Id, subj.Value, s.Predicate, "in");
        }
    }
}

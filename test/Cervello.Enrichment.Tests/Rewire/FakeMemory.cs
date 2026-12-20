using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryImport;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Tests.Rewire;

/// <summary>
/// An in-memory <see cref="IMemory"/> that RECORDS every <c>remember</c> batch and applies the small part of the contract that package B relies on:
/// idempotency keys, key-form entity creation, idempotent <c>assert</c> (evidence added to a matching claim), range retractions, events and
/// participants, import envelopes and the carried baseline. It is a test double, not the real ledger.
/// </summary>
public sealed class FakeMemory : IMemory
{
    public sealed class Stmt
    {
        public string Id = "", Subject = "", Predicate = "", Scope = "", Basis = "", Certainty = "", Value = "", ValueText = "";
        public string? SubjectMention;
        public JsonObject Qualifiers = new();
        public string Vf = "unknown";
        public DateOnly? Vt;
        public DateOnly? ObservedOn;         // observation date of the import that created it (null: not an import)
        public long Revision;
        public string Review = "accepted";
        public List<(JsonObject Ev, DateOnly? Observed)> Evidence = [];
        public List<(DateOnly? From, DateOnly? To, DateOnly? ObservedOn)> Retractions = [];
        public bool RetractedAt(DateOnly d, DateOnly limit) => Retractions.Any(r => (r.ObservedOn is null || r.ObservedOn <= limit) && (r.From is null || r.From <= d) && (r.To is null || d < r.To));
    }

    private sealed record Imp(string Id, string Scope, DateOnly ObservedOn, bool Complete, long Revision, int Order);
    private sealed record Rec(string ImportId, string Key, string Path, JsonObject Original);
    private sealed class Ev { public string Id = "", Kind = "", Title = "", Summary = "", Legacy = "", At = "", Prec = "minute", By = "", Tool = ""; public long Revision; public string Recorded = ""; public JsonObject Locator = new(); }

    private readonly object _gate = new();
    private long _head;
    private int _ids;
    public List<(JsonObject Request, WriteContext Ctx)> Batches { get; } = [];
    public List<JsonObject> ResolveRequests { get; } = [];
    public int Calls { get; private set; }
    public Func<JsonObject, JsonObject?>? ResolveOverride { get; set; }
    public Func<JsonObject, JsonObject?>? RecallOverride { get; set; }
    public List<EventRow>? EventRowsOverride { get; set; }
    public Dictionary<string, string> Kinds { get; } = new(StringComparer.Ordinal);
    public Dictionary<(string Ns, string Key), string> Keys { get; } = [];
    public List<Stmt> Statements { get; } = [];
    private readonly List<Imp> _imports = [];
    private readonly List<Rec> _records = [];
    private readonly List<Ev> _events = [];
    private readonly Dictionary<string, (string Digest, JsonObject Result)> _idem = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _mentions = new(StringComparer.Ordinal);

    public string NewId(string prefix) => prefix + (++_ids).ToString("x32", CultureInfo.InvariantCulture);

    public string Entity(string kind, string? ns = null, string? key = null)
    {
        var id = NewId("e_");
        Kinds[id] = kind;
        if (ns is not null && key is not null) Keys[(ns, key)] = id;
        return id;
    }

    public void Name(string entity, string name)
    {
        Statements.Add(new Stmt { Id = NewId("s_"), Subject = entity, Predicate = "name", Value = "text:" + name, ValueText = name, Scope = "", Basis = "declared", Certainty = "firm", Revision = _head });
    }

    public IEnumerable<Stmt> Of(string entity, string predicate) => Statements.Where(s => s.Subject == entity && s.Predicate == predicate);

    // ── IMemory ─────────────────────────────────────────────────────────────────────────────────

    public Task<JsonObject> RememberAsync(JsonObject request, WriteContext ctx, CancellationToken ct)
    {
        lock (_gate)
        {
            Calls++;
            Batches.Add(((JsonObject)request.DeepClone(), ctx));
            var key = request["idempotency_key"]!.GetValue<string>();
            var digest = ImportJson.Sha256Hex(ImportJson.Canonical(request["operations"]) + ImportJson.Canonical(request["evidence"]));
            if (_idem.TryGetValue(key, out var prior))
            {
                if (prior.Digest != digest && request["import"] is null) throw new V2Exception(409, "conflict", "idempotency_conflict", "same key, different request");
                var again = (JsonObject)prior.Result.DeepClone();
                again["replayed"] = true;
                return Task.FromResult(again);
            }
            if (request["confirm"]?.GetValue<bool>() == false)
                return Task.FromResult(new JsonObject { ["status"] = "preview", ["revision"] = _head, ["ids_final"] = false });

            var revision = ++_head;
            var refs = new Dictionary<string, string>(StringComparer.Ordinal);
            string? importId = null;
            DateOnly? observed = null;
            var importNode = request["import"] as JsonObject;
            if (importNode is not null)
            {
                importId = NewId("i_");
                observed = DateOnly.ParseExact(importNode["observed_on"]!.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                _imports.Add(new Imp(importId, importNode["scope"]!.GetValue<string>(), observed.Value, importNode["complete"]!.GetValue<bool>(), revision, _imports.Count));
                foreach (var r in importNode["records"]!.AsArray())
                    _records.Add(new Rec(importId, r!["key"]!.GetValue<string>(), r["path"]!.GetValue<string>(), (JsonObject)r["original"]!.DeepClone()));
            }

            var results = new JsonArray();
            var ops = request["operations"]!.AsArray();
            for (var i = 0; i < ops.Count; i++)
            {
                var op = (JsonObject)ops[i]!;
                var kind = op["op"]!.GetValue<string>();
                var res = new JsonObject { ["index"] = i, ["op"] = kind };
                var created = new JsonArray();
                switch (kind)
                {
                    case "assert":
                    case "relate":
                        Assert(op, revision, observed, importId, refs, created, res, ctx);
                        break;
                    case "retract":
                        var target = Statements.First(s => s.Id == Target(op["target"]!.GetValue<string>(), refs));
                        var range = op["range"];
                        DateOnly? from = null, to = null;
                        if (range is JsonObject ro)
                        {
                            from = ro["from"] is JsonValue fv ? DateOnly.ParseExact(fv.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
                            to = ro["to"] is JsonValue tv ? DateOnly.ParseExact(tv.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
                        }
                        target.Retractions.Add((from, to, observed));
                        res["action"] = "created";
                        break;
                    case "add_evidence":
                        var tgt = Statements.First(x => x.Id == Target(op["target"]!.GetValue<string>(), refs));
                        var evs = (op["evidence"] as JsonArray ?? []).OfType<JsonObject>().Select(e => ((JsonObject)e.DeepClone(), ObservedOf(e, importId))).ToList();
                        tgt.Evidence.AddRange(evs);
                        res["action"] = "created"; res["statement"] = tgt.Id;
                        if (op["ref"] is JsonValue ar) refs[ar.GetValue<string>()] = tgt.Id;
                        break;
                    case "event":
                        Event(op, revision, ctx, request, created, res, importId, observed, refs);
                        break;
                    default:
                        res["action"] = "created";
                        break;
                }
                res["entities"] = created;
                results.Add(res);
            }
            var answer = new JsonObject
            {
                ["status"] = "committed", ["revision"] = revision, ["replayed"] = false, ["ids_final"] = true,
                ["results"] = results, ["conflicts"] = new JsonArray(), ["skipped"] = new JsonArray(), ["warnings"] = new JsonArray(),
            };
            if (importId is not null) answer["import"] = importId;
            _idem[key] = (digest, (JsonObject)answer.DeepClone());
            return Task.FromResult(answer);
        }
    }

    private static string Target(string t, Dictionary<string, string> refs) => t.StartsWith('$') ? refs[t] : t;

    private string Subject(JsonNode? node, JsonArray created, Dictionary<string, string> refs)
    {
        switch (node)
        {
            case JsonValue v when v.TryGetValue<string>(out var s):
                if (s.StartsWith("e_", StringComparison.Ordinal))
                    return Kinds.ContainsKey(s) ? s : throw V2Exception.BadRequest("unknown_entity", "unknown entity");
                if (s.StartsWith('$')) return refs[s];
                return Keys.TryGetValue(("slug", s), out var slug) ? slug : throw V2Exception.BadRequest("unknown_reference", "unknown reference");
            case JsonObject o when o["key"] is JsonObject k:
                var ns = k["ns"]!.GetValue<string>(); var key = k["key"]!.GetValue<string>();
                if (Keys.TryGetValue((ns, key), out var existing)) return existing;
                var create = o["create"] as JsonObject ?? throw V2Exception.BadRequest("unknown_reference", "unknown reference");
                var id = Entity(create["kind"]!.GetValue<string>(), ns, key);
                if (o["keys"] is JsonArray extra)
                    foreach (var e in extra.OfType<JsonObject>()) Keys[(e["ns"]!.GetValue<string>(), e["key"]!.GetValue<string>())] = id;
                created.Add(id);
                return id;
            default:
                throw V2Exception.BadRequest("unknown_reference", "unknown reference");
        }
    }

    private static string ValueKey(JsonObject v, Func<JsonNode?, string> entity)
    {
        if (v["text"] is JsonValue t) return "text:" + t.GetValue<string>();
        if (v["entity"] is { } e) return "entity:" + entity(e);
        if (v["literal"] is { } l) return "literal:" + ImportJson.Canonical(l);
        if (v["none"] is not null) return "none";
        return "unknown";
    }

    private void Assert(JsonObject op, long revision, DateOnly? observed, string? importId, Dictionary<string, string> refs, JsonArray created, JsonObject res, WriteContext ctx)
    {
        var subject = Subject(op["subject"], created, refs);
        var predicate = op["predicate"]!.GetValue<string>();
        var valueNode = op["value"] as JsonObject ?? new JsonObject { ["entity"] = op["object"]!.DeepClone() };
        var value = ValueKey(valueNode, n => Subject(n, created, refs));
        var scope = (op["qualifiers"] as JsonObject)?["scope"]?.GetValue<string>() ?? "";
        var valid = op["valid"] as JsonObject;
        var vt = valid?["to"]?["date"] is JsonValue dv ? DateOnly.ParseExact(dv.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture) : (DateOnly?)null;
        var vf = valid?["from"] is JsonObject fo && fo["window"] is JsonArray w ? $"{w[0]}..{w[1]}" : "unknown";
        var basis = op["basis"]?.GetValue<string>() ?? "declared";
        var cert = op["certainty"]?.GetValue<string>() ?? "firm";
        var evidence = (op["evidence"] as JsonArray ?? []).OfType<JsonObject>().Select(e => ((JsonObject)e.DeepClone(), ObservedOf(e, importId))).ToList();

        var match = Statements.FirstOrDefault(s => s.Subject == subject && s.Predicate == predicate && s.Value == value && s.Scope == scope
            && s.Vt == vt && s.Vf == vf && s.Basis == basis && s.Certainty == cert && s.Retractions.Count == 0 && s.Review != "rejected");
        if (match is not null)
        {
            match.Evidence.AddRange(evidence);
            res["action"] = "exists"; res["statement"] = match.Id;
            if (op["ref"] is JsonValue r0) refs[r0.GetValue<string>()] = match.Id;
            return;
        }
        var st = new Stmt
        {
            Id = NewId("s_"), Subject = subject, Predicate = predicate, Value = value, ValueText = valueNode["text"]?.GetValue<string>() ?? "", Scope = scope,
            Qualifiers = (JsonObject?)(op["qualifiers"]?.DeepClone()) ?? new JsonObject(), Basis = basis, Certainty = cert, Vf = vf, Vt = vt, ObservedOn = observed,
            Revision = revision, Review = op["review"]?.GetValue<string>() ?? "accepted", Evidence = evidence,
        };
        Statements.Add(st);
        res["action"] = "created"; res["statement"] = st.Id;
        if (op["ref"] is JsonValue r) refs[r.GetValue<string>()] = st.Id;
    }

    private DateOnly? ObservedOf(JsonObject evidence, string? importId)
    {
        if (evidence["kind"]?.GetValue<string>() != "source_record" || importId is null) return null;
        return _imports.First(i => i.Id == importId).ObservedOn;
    }

    private void Event(JsonObject op, long revision, WriteContext ctx, JsonObject request, JsonArray created, JsonObject res, string? importId, DateOnly? observed, Dictionary<string, string> refs)
    {
        var k = (JsonObject)op["key"]!;
        var legacy = k["key"]!.GetValue<string>();
        Ev? ev = _events.LastOrDefault(e => e.Legacy == legacy);
        string id;
        var existed = Keys.TryGetValue((k["ns"]!.GetValue<string>(), legacy), out var existing);
        if (existed) id = existing!;
        else { id = Entity("event", k["ns"]!.GetValue<string>(), legacy); created.Add(id); }
        var occ = (JsonObject)op["occurred"]!;
        var next = new Ev
        {
            Id = id, Legacy = legacy, Kind = op["kind"]!.GetValue<string>(), Title = op["title"]?.GetValue<string>() ?? "", Summary = op["summary"]?.GetValue<string>() ?? "",
            At = occ["at"]!.GetValue<string>(), Prec = occ["precision"]!.GetValue<string>(), By = ctx.LoggedBy, Tool = ctx.Tool, Revision = revision,
            Recorded = ctx.LoggedAt is { } la ? ZurichTime.Minute(la) : "", Locator = (JsonObject?)op["locator"]?.DeepClone() ?? new JsonObject(),
        };
        var same = ev is not null && ev.Title == next.Title && ev.Summary == next.Summary && ev.At == next.At && ev.Kind == next.Kind;
        if (!same) _events.Add(next);
        res["action"] = existed ? (same ? "exists" : "created") : "created";
        res["event"] = id;
        var evidence = (op["evidence"] as JsonArray ?? []).OfType<JsonObject>().Select(e => ((JsonObject)e.DeepClone(), ObservedOf(e, importId))).ToList();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in op["participants"] as JsonArray ?? [])
        {
            string? subjectEntity = null; string? mention = null;
            if (p is JsonObject po && po["text"] is JsonValue tx)
            {
                mention = tx.GetValue<string>();
                if (!_mentions.TryGetValue(mention, out var mid)) _mentions[mention] = mid = NewId("m_");
            }
            else subjectEntity = Subject(p, created, refs);
            var subjectKey = subjectEntity ?? "mention:" + mention;
            listed.Add(subjectKey);
            if (Statements.Any(s => s.Predicate == "participated_in" && s.Subject == subjectKey && s.Value == "entity:" + id && s.Retractions.Count == 0)) continue;
            Statements.Add(new Stmt
            {
                Id = NewId("s_"), Subject = subjectKey, SubjectMention = mention, Predicate = "participated_in", Value = "entity:" + id, Scope = "",
                Basis = "observed", Certainty = "firm", Revision = revision, ObservedOn = observed, Evidence = evidence.ToList(),
            });
        }
        if (op["participants_complete"]?.GetValue<bool>() == true)
            foreach (var st in Statements.Where(x => x.Predicate == "participated_in" && x.Value == "entity:" + id && x.Retractions.Count == 0 && !listed.Contains(x.Subject)))
                st.Retractions.Add((null, null, observed));
    }

    // ── reads ───────────────────────────────────────────────────────────────────────────────────

    public Task<JsonObject> ResolveAsync(JsonObject request, CancellationToken ct)
    {
        lock (_gate)
        {
            Calls++;
            ResolveRequests.Add((JsonObject)request.DeepClone());
            if (ResolveOverride?.Invoke(request) is { } o) return Task.FromResult(o);
            var kind = request["kind"]?.GetValue<string>() ?? "person";
            var results = new JsonArray();
            foreach (var t in request["texts"]!.AsArray())
            {
                var norm = MemNormOf(t!.GetValue<string>());
                var members = Statements.Where(s => s.Predicate == "name" && Kinds.GetValueOrDefault(s.Subject) == kind && MemNormOf(s.ValueText) == norm && !s.Retractions.Any(r => r.From is null && r.To is null))
                    .Select(s => s.Subject).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList();
                var cands = new JsonArray();
                if (members.Count > 0)
                    cands.Add(new JsonObject
                    {
                        ["rank"] = 1, ["entity"] = members[0], ["label"] = members.Count == 1 ? "high" : "medium", ["display_name"] = Of(members[0], "name").First().ValueText,
                        ["members"] = new JsonArray(members.Select(m => (JsonNode)new JsonObject { ["entity"] = m }).ToArray()),
                        ["signals"] = new JsonObject { ["name_quality"] = 100 }, ["reasons"] = new JsonArray(),
                    });
                results.Add(new JsonObject { ["text"] = t.GetValue<string>(), ["candidates"] = cands });
            }
            return Task.FromResult(new JsonObject { ["revision"] = _head, ["results"] = results });
        }
    }

    private static string? MemNormOf(string s) => Cervello.Enrichment.MemoryRewire.MemNorm.Norm(s);

    public Task<JsonObject> RecallAsync(JsonObject request, CancellationToken ct)
    {
        lock (_gate)
        {
            Calls++;
            if (RecallOverride?.Invoke(request) is { } o) return Task.FromResult(o);
            var entities = new JsonArray();
            foreach (var e in request["entities"]!.AsArray())
            {
                var id = e!.GetValue<string>();
                var names = new JsonArray();
                foreach (var s in Of(id, "name")) names.Add(new JsonObject { ["id"] = s.Id, ["value"] = new JsonObject { ["text"] = s.ValueText } });
                entities.Add(new JsonObject { ["entity"] = id, ["statements"] = new JsonObject { ["name"] = names } });
            }
            return Task.FromResult(new JsonObject { ["revision"] = _head, ["entities"] = entities });
        }
    }

    public Task<JsonObject> ExplainAsync(JsonObject request, CancellationToken ct) { Calls++; return Task.FromResult(new JsonObject()); }

    public Task<string?> RefToEntityAsync(string reference, CancellationToken ct)
    {
        lock (_gate)
        {
            Calls++;
            if (reference.StartsWith("e_", StringComparison.Ordinal)) return Task.FromResult(Kinds.ContainsKey(reference) ? reference : null);
            return Task.FromResult(Keys.TryGetValue(("slug", reference), out var id) ? id : null);
        }
    }

    public Task<string> EntityRefForOutputAsync(string entityId, CancellationToken ct)
    {
        lock (_gate)
        {
            Calls++;
            var slug = Keys.FirstOrDefault(k => k.Key.Ns == "slug" && k.Value == entityId);
            return Task.FromResult(slug.Value is null ? entityId : slug.Key.Key);
        }
    }

    public Task<DateOnly?> LastSeenAsync(string entityId, CancellationToken ct)
    {
        lock (_gate)
        {
            Calls++;
            DateOnly? best = null;
            foreach (var s in Statements.Where(s => s.Predicate == "participated_in" && s.Subject == entityId && s.Retractions.Count == 0))
            {
                var ev = _events.LastOrDefault(e => "entity:" + e.Id == s.Value);
                if (ev is null) continue;
                var d = DateOnly.ParseExact(ev.At[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (best is null || d > best) best = d;
            }
            return Task.FromResult(best);
        }
    }

    public Task<IReadOnlyList<EventRow>> EventsAsync(string? entityId, DateTime from, DateTime to, string? kind, string? q, int limit, bool descending, CancellationToken ct)
    {
        lock (_gate)
        {
            Calls++;
            var snapshot = new EventSnapshotRows(_head);
            if (EventRowsOverride is not null)
            {
                snapshot.AddRange(EventRowsOverride.Take(limit));
                return Task.FromResult<IReadOnlyList<EventRow>>(snapshot);
            }
            var current = _events.GroupBy(e => e.Id).Select(g => g.Last()).ToList();
            var rows = current.Where(e => (kind is null || e.Kind == kind)).Select(e =>
            {
                var people = Statements.Where(s => s.Predicate == "participated_in" && s.Value == "entity:" + e.Id && s.Subject.StartsWith("e_", StringComparison.Ordinal)).Select(s => s.Subject).Distinct().ToList();
                var at = DateTime.ParseExact(e.At.Length == 10 ? e.At + "T00:00" : e.At, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);
                return new EventRow(e.Id, at, e.Prec, e.Kind, e.Title, e.Summary, e.Legacy, people, e.Revision, e.Recorded, e.By, e.Tool, null, e.Locator);
            }).Where(r => r.OccurredAt >= from && r.OccurredAt <= to && (entityId is null || r.PeopleRefs.Contains(entityId))
                          && (q is null || r.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || (r.Summary ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
            var ordered = descending ? rows.OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.LegacyKey, StringComparer.Ordinal) : rows.OrderBy(r => r.OccurredAt).ThenBy(r => r.LegacyKey, StringComparer.Ordinal);
            snapshot.AddRange(ordered.Take(limit));
            return Task.FromResult<IReadOnlyList<EventRow>>(snapshot);
        }
    }

    public Task<long> HeadAsync(CancellationToken ct) => Task.FromResult(_head);

    public Task<IReadOnlyDictionary<string, string>> EvidenceRefsAsync(IReadOnlyList<string> evidenceIds, long revision, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

    public Task<IReadOnlyList<string>> ListEntityIdsAsync(string kind, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<string>>(Kinds.Where(e => e.Value == kind)
                .Select(e => e.Key).Order(StringComparer.Ordinal).ToArray());
    }

    public Task<JsonObject?> TryReplayAsync(string idempotencyKey, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_idem.TryGetValue(idempotencyKey, out var prior)) return Task.FromResult<JsonObject?>(null);
            var again = (JsonObject)prior.Result.DeepClone();
            again["replayed"] = true;
            return Task.FromResult<JsonObject?>(again);
        }
    }

    public Task<IReadOnlyList<NameMatch>> FindByNormNameAsync(string normName, string kind, CancellationToken ct)
    {
        lock (_gate)
        {
            Calls++;
            var list = Statements.Where(s => s.Predicate is "name" or "alias" && Kinds.GetValueOrDefault(s.Subject) == kind && MemNormOf(s.ValueText) == normName && s.Retractions.Count == 0)
                .Select(s => new NameMatch(s.Subject, s.Id, s.Predicate)).ToList();
            return Task.FromResult<IReadOnlyList<NameMatch>>(list);
        }
    }

    public Task<ImportBaseline> BaselineAsync(string scope, DateOnly observedOn, CancellationToken ct)
    {
        lock (_gate)
        {
            Calls++;
            var imps = _imports.Where(i => i.Scope == scope && i.ObservedOn <= observedOn).OrderBy(i => i.ObservedOn).ThenBy(i => i.Order).ToList();
            var records = new List<BaselineRecord>();
            var bySubject = Statements.Where(s => s.ObservedOn is not null && s.ObservedOn <= observedOn && (s.Scope == scope || s.Scope.StartsWith(scope + "/", StringComparison.Ordinal)))
                .GroupBy(s => s.Subject);
            foreach (var g in bySubject)
            {
                var keys = new List<string>();
                var lastObs = DateOnly.MinValue;
                Rec? last = null;
                foreach (var imp in imps)
                    foreach (var rk in g.SelectMany(s => s.Evidence).Where(e => e.Ev["kind"]?.GetValue<string>() == "source_record" && e.Observed == imp.ObservedOn)
                                 .Select(e => e.Ev["record_key"]!.GetValue<string>()).Distinct())
                    {
                        var rec = _records.FirstOrDefault(r => r.ImportId == imp.Id && r.Key == rk);
                        if (rec is null) continue;
                        if (!keys.Contains(rk)) keys.Add(rk);
                        last = rec; lastObs = imp.ObservedOn;
                    }
                if (last is null) continue;
                var claims = g.Where(s => s.Predicate != "participated_in").Select(s => new ClaimRef(s.Id, s.Predicate, s.Scope, s.Value, s.Vt ?? lastObs, s.RetractedAt(observedOn, observedOn))).ToList();
                var later = _imports.Where(i => i.Scope == scope && i.ObservedOn > observedOn).OrderBy(i => i.ObservedOn)
                    .FirstOrDefault(i => g.SelectMany(s => s.Evidence).Any(e => e.Ev["kind"]?.GetValue<string>() == "source_record" && e.Observed == i.ObservedOn));
                records.Add(new BaselineRecord(g.Key, keys, ImportJson.Sha256Hex(ImportJson.Canonical(last.Original)), last.Original, lastObs, claims, later?.ObservedOn));
            }
            var prev = imps.LastOrDefault();
            return Task.FromResult(new ImportBaseline(imps.Select(i => i.Id).ToList(), prev?.Complete ?? false, prev?.ObservedOn, records));
        }
    }

    /// <summary>The fake has no <c>about</c> links: a participant filter is the person filter of <see cref="EventsAsync"/>, combined with <paramref name="involving"/> as participation too.</summary>
    public async Task<IReadOnlyList<EventRow>> EventsFilteredAsync(string? participant, string? involving, DateTime from, DateTime to, string? kind, string? q, int limit, bool descending, CancellationToken ct)
    {
        var rows = await EventsAsync(participant ?? involving, from, to, kind, q, int.MaxValue, descending, ct);
        return rows.Where(r => participant is null || involving is null || r.PeopleRefs.Contains(involving)).Take(limit).ToList();
    }

    public Task<string?> EntityKindAsync(string entityId, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(Kinds.GetValueOrDefault(entityId));
    }
}

using System.Globalization;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Npgsql;

namespace Cervello.Enrichment.Memory;

/// <summary>Resolve (contract section 5): clues to ranked candidates, grouped without merging. Reads only, at one revision.</summary>
internal sealed class Resolver(MemoryDb db, IV2Clock clock)
{
    public async Task<JsonObject> ResolveAsync(JsonObject request, CancellationToken ct)
    {
        var p = ResolveParams.Parse(request, DateOnly.FromDateTime(clock.NowLocal));
        await using var tx = await db.BeginReadAsync(p.Revision, ct).ConfigureAwait(false);
        var model = await ReadModel.LoadAsync(tx, p.MeetingDate, true, ct).ConfigureAwait(false);
        var engine = await ResolveEngine.CreateAsync(tx, model, p, ct).ConfigureAwait(false);
        var results = new JsonArray();
        foreach (var text in p.Texts)
        {
            var groups = await engine.RunAsync(text, null, ct).ConfigureAwait(false);
            var top = groups.Where(g => g.Matched).Take(p.Limit).ToList();
            results.Add(new JsonObject
            {
                ["text"] = text,
                ["kind"] = p.Kind,
                ["suggested_action"] = top.Count > 0 && top[0].Label == "high" ? "use" : "ask_operator",
                ["new_entity_hint"] = top.Count == 0,
                ["candidates"] = new JsonArray(top.Select((g, i) => (JsonNode)engine.CandidateJson(g, i + 1)).ToArray()),
            });
        }
        return new JsonObject { ["revision"] = tx.Revision, ["results"] = results };
    }
}

internal sealed record ResolveParams(List<string> Texts, string Kind, List<string> Context, DateOnly MeetingDate, string? MeetingEvent, int Limit, long? Revision)
{
    public static ResolveParams Parse(JsonObject req, DateOnly today)
    {
        ReadCommon.NoUnknownKeys(req, "texts", "kind", "context_entities", "meeting_date", "meeting_event", "limit", "revision");
        var texts = ReadCommon.StrList(req, "texts", 1, 10, 200, required: true);
        var kind = ReadCommon.OptStr(req, "kind", 1, 40) ?? "person";
        if (kind != "any" && !System.Text.RegularExpressions.Regex.IsMatch(kind, "^[a-z][a-z0-9_]*$"))
            throw V2Exception.BadRequest("invalid_field", "kind is invalid", V2Exception.Problem("kind", "invalid"));
        var ctxs = ReadCommon.StrList(req, "context_entities", 0, 20);
        return new ResolveParams(texts, kind, ctxs, ReadCommon.OptDate(req, "meeting_date") ?? today, ReadCommon.OptStr(req, "meeting_event", 1, 200),
            ReadCommon.OptInt(req, "limit", 1, 10) ?? 5, ReadCommon.OptRevision(req));
    }
}

/// <summary>One output candidate: a group of entities (one entity, one accepted identity, or several joined only by proposals or equal names).</summary>
internal sealed class Group
{
    public List<Guid> Classes = new();           // canonical ids
    public List<Guid> Members = new();           // every raw entity, ordered (change_set, id)
    public List<Guid> Links = new();             // same_as statements (proposed or accepted) inside the group
    public List<Guid> AcceptedLinks = new();
    public List<Guid> ProposedLinks = new();
    public string Status = "single";
    public Guid Rep;
    public int A, O, Q = 0, P = int.MaxValue;
    public JsonArray Reasons = new();
    public string Label = "medium";
    public bool Matched = true;
}

/// <summary>The scoring of section 5 over one loaded model. Built once per call; <see cref="RunAsync"/> per text.</summary>
internal sealed class ResolveEngine
{
    private const int Window = 90;
    private readonly ReadTx _tx;
    private readonly ReadModel _m;
    private readonly ResolveParams _p;
    private readonly List<Guid> _c = new();                      // C: context canonicals then self canonicals
    private Guid? _meetingEvent;
    private readonly HashSet<Guid> _opEvidence = new();          // statements with operator_statement evidence in force
    private readonly Dictionary<Guid, string> _rationale = new();
    private readonly Dictionary<Guid, List<(Guid Event, Stmt S)>> _part = new();
    private readonly Dictionary<Guid, List<(Guid To, Guid Stmt)>> _reports = new();
    private readonly Dictionary<Guid, List<(Guid Unit, Guid Stmt)>> _units = new();
    private readonly Dictionary<Guid, List<Guid>> _parents = new();

    private ResolveEngine(ReadTx tx, ReadModel m, ResolveParams p) { _tx = tx; _m = m; _p = p; }

    public static async Task<ResolveEngine> CreateAsync(ReadTx tx, ReadModel m, ResolveParams p, CancellationToken ct)
    {
        var e = new ResolveEngine(tx, m, p);
        foreach (var raw in p.Context)
        {
            var id = await ReadCommon.EntityRef(tx, raw, ct).ConfigureAwait(false);
            var c = m.CanonOf(id);
            if (!e._c.Contains(c)) e._c.Add(c);
        }
        if (p.MeetingEvent is not null) e._meetingEvent = await ReadCommon.EntityRef(tx, p.MeetingEvent, ct).ConfigureAwait(false);
        foreach (var s in m.Stmts.Where(s => s.Predicate == "self" && s.Polarity == "affirmed" && s.Review == "accepted" && !m.RetractedAt(s) && s.SubjectCanon is not null))
            if (!e._c.Contains(s.SubjectCanon!.Value)) e._c.Add(s.SubjectCanon.Value);

        // operator evidence and rationales of the statements the signals read
        await using (var c = tx.Cmd("""
            select e.statement, e.kind, e.rationale from mem.evidence_effective(@r) e
              join mem.statement s on s.id = e.statement
             where s.predicate in ('refers_to', 'alias', 'same_as') and e.kind in ('operator_statement', 'agent_inference')
             order by e.change_set, e.id
            """))
        {
            c.Parameters.AddWithValue("r", tx.Revision);
            await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var sid = r.GetGuid(0);
                if (r.GetString(1) == "operator_statement") e._opEvidence.Add(sid);
                else if (!r.IsDBNull(2) && !e._rationale.ContainsKey(sid)) e._rationale[sid] = r.GetString(2);
            }
        }

        foreach (var s in m.Stmts.Where(s => s.Predicate == "participated_in" && s.Polarity == "affirmed" && s.Review == "accepted" && s.SubjectCanon is not null && s.ValueEntity is not null))
        {
            if (!m.Events.TryGetValue(s.ValueEntity!.Value, out var ev) || ev.OccurredOn is null || s.RetractedOn(ev.OccurredOn.Value)) continue;
            if (!e._part.TryGetValue(s.SubjectCanon!.Value, out var l)) e._part[s.SubjectCanon.Value] = l = new();
            l.Add((ev.Id, s));
        }
        foreach (var r in m.Resolved.Where(r => r.IsTop && r.Certainty is "firm" or "likely" && r.ValueCanon is not null))
        {
            switch (r.Predicate)
            {
                case "reports_to": Add(e._reports, r.SubjectCanon, (r.ValueCanon!.Value, r.Statement)); break;
                case "member_of": Add(e._units, r.SubjectCanon, (r.ValueCanon!.Value, r.Statement)); break;
                case "part_of": Add(e._parents, r.SubjectCanon, r.ValueCanon!.Value); break;
            }
        }
        return e;
    }

    private static void Add<T>(Dictionary<Guid, List<T>> d, Guid k, T v) { if (!d.TryGetValue(k, out var l)) d[k] = l = new(); l.Add(v); }

    // ── candidate generation (5.2) ────────────────────────────────────────────────────────

    private sealed record NameHit(Stmt S, int Q, string Rule);

    private static string[] Tokens(string norm) => norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private async Task<Dictionary<Guid, (int Q, string Rule, Stmt S)>> Hits(string text, string qn, CancellationToken ct)
    {
        var qt = Tokens(qn);
        var best = new Dictionary<Guid, (int Q, string Rule, Stmt S)>();
        await using var c = _tx.Cmd("""
            select s.id, s.subject_entity, s.value_norm, similarity(s.value_norm, @qn), word_similarity(@qn, s.value_norm)
              from mem.statement s join mem.entity e on e.id = s.subject_entity
             where s.change_set <= @r and s.predicate in ('name', 'alias') and s.value_norm is not null and s.polarity = 'affirmed'
               and (@any or e.kind = @kind)
               and (s.value_norm = @qn or s.value_norm % @qn or (@single and word_similarity(@qn, s.value_norm) >= 0.7) or s.value_norm like any (@likes))
            """);
        c.Parameters.AddWithValue("qn", qn);
        c.Parameters.AddWithValue("r", _tx.Revision);
        c.Parameters.AddWithValue("any", _p.Kind == "any");
        c.Parameters.AddWithValue("kind", _p.Kind);
        c.Parameters.AddWithValue("single", qt.Length == 1);
        c.Parameters.AddWithValue("likes", qt.Select(t => "%" + t + "%").ToArray());
        await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!_m.ById.TryGetValue(r.GetGuid(0), out var s) || s.Review == "rejected" || s.Whole || s.Subject is null) continue;
            var vn = r.GetString(2);
            var hit = ScoreNorm(s, vn, qn, qt, r.GetDouble(3), r.GetDouble(4));
            if (hit is null) continue;
            var e = s.Subject.Value;
            if (!best.TryGetValue(e, out var cur) || hit.Value.Q > cur.Q || (hit.Value.Q == cur.Q && s.Id.CompareTo(cur.S.Id) < 0)) best[e] = (hit.Value.Q, hit.Value.Rule, s);
        }
        return best;
    }

    private static (int Q, string Rule)? ScoreNorm(Stmt s, string vn, string qn, string[] qt, double sim, double wsim)
    {
        var nt = Tokens(vn);
        var alias = s.Predicate == "alias";
        if (vn == qn) return (alias ? 95 : 100, alias ? "alias" : "full_name");
        if (nt.Length == qt.Length && nt.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(qt.OrderBy(x => x, StringComparer.Ordinal))) return (90, "any_order");
        if (nt.Length >= 2 && qt.Length >= 2)
        {
            var first = nt[0]; var sur = nt[^1]; var qf = qt[0]; var qs = qt[^1];
            static bool Pre(string a, string b) => a.Length >= 3 && b.Length >= 3 && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal));
            if ((qf == first && Pre(qs, sur)) || (qs == first && Pre(qf, sur)) || (qf == sur && Pre(qs, first)) || (qs == sur && Pre(qf, first)))
                return (80, "name_prefix");
        }
        if (nt.Length >= 1 && qt.Any(t => t == nt[0])) return (70, "first_name");
        if (nt.Length >= 2 && qt.Any(t => t == nt[^1])) return (70, "surname");
        if (sim >= 0.5) return ((int)System.Math.Round(60 * sim, MidpointRounding.AwayFromZero), "similar");
        if (qt.Length == 1 && wsim >= 0.7) return ((int)System.Math.Round(60 * wsim, MidpointRounding.AwayFromZero), "similar");
        return null;
    }

    private async Task<string?> NormAsync(string text, CancellationToken ct)
    {
        await using var c = _tx.Cmd("select mem.norm(@t)");
        c.Parameters.AddWithValue("t", text);
        return await c.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    // ── the pipeline for one text ─────────────────────────────────────────────────────────

    /// <summary>Ranked groups for one text. <paramref name="forced"/> adds an entity even when it does not match (explain).</summary>
    public async Task<List<Group>> RunAsync(string text, Guid? forced, CancellationToken ct)
    {
        var qn = await NormAsync(text, ct).ConfigureAwait(false) ?? "";
        var qt = Tokens(qn);
        var hits = qn.Length == 0 ? new() : await Hits(text, qn, ct).ConfigureAwait(false);
        var matched = hits.OrderByDescending(h => h.Value.Q).ThenBy(h => h.Key).Take(200).ToDictionary(h => h.Key, h => h.Value);
        if (forced is { } f && !matched.ContainsKey(f) && _m.Entities.ContainsKey(f)) matched[f] = (0, "none", null!);
        var naturally = new HashSet<Guid>(hits.Keys);

        // classes through the accepted closure
        var classes = new Dictionary<Guid, int>();   // canonical -> Q (max over matched members)
        foreach (var kv in matched) { var c = _m.CanonOf(kv.Key); classes[c] = System.Math.Max(classes.GetValueOrDefault(c, -1), kv.Value.Q); }

        // grouping without merging (5.3): proposed or accepted links, or equal full names, unless a rejected same_as joins the pair
        var uf = classes.Keys.ToDictionary(k => k, k => k);
        Guid Find(Guid x) { while (uf[x] != x) { uf[x] = uf[uf[x]]; x = uf[x]; } return x; }
        var sameAs = _m.Stmts.Where(s => s.Predicate == "same_as" && s.Polarity == "affirmed" && s.ValueEntity is not null && s.Subject is not null && !s.Whole).ToList();
        var rejected = new HashSet<(Guid, Guid)>();
        foreach (var s in sameAs.Where(s => s.Review == "rejected"))
        {
            var a = _m.CanonOf(s.Subject!.Value); var b = _m.CanonOf(s.ValueEntity!.Value);
            rejected.Add((a, b)); rejected.Add((b, a));
        }
        void Union(Guid a, Guid b)
        {
            if (a == b || rejected.Contains((a, b)) || !classes.ContainsKey(a) || !classes.ContainsKey(b)) return;
            uf[Find(a)] = Find(b);
        }
        foreach (var s in sameAs.Where(s => s.Review is "proposed" or "accepted"))
            Union(_m.CanonOf(s.Subject!.Value), _m.CanonOf(s.ValueEntity!.Value));
        var normNames = new Dictionary<string, List<Guid>>();
        await WarmNormsAsync(classes.Keys.SelectMany(c => _m.MembersOf(c)).SelectMany(e => _m.NamesOf(e)).Where(n => !n.Whole && n.Review != "rejected" && n.ValueText is not null)
                                      .Select(n => n.ValueText!), ct).ConfigureAwait(false);
        foreach (var c in classes.Keys)
            foreach (var mem in _m.MembersOf(c))
                foreach (var ns in _m.NamesOf(mem).Where(n => !n.Whole && n.Review != "rejected" && n.ValueText is not null))
                {
                    var key = NormCache(ns.ValueText!);
                    if (!normNames.TryGetValue(key, out var l)) normNames[key] = l = new();
                    if (!l.Contains(c)) l.Add(c);
                }
        foreach (var l in normNames.Values) for (var i = 1; i < l.Count; i++) Union(l[0], l[i]);

        var groups = new List<Group>();
        foreach (var g in classes.Keys.GroupBy(Find))
        {
            var grp = new Group { Classes = g.OrderBy(c => c).ToList() };
            grp.Members = grp.Classes.SelectMany(c => _m.MembersOf(c)).Distinct().OrderBy(e => _m.Entities[e].ChangeSet).ThenBy(e => e).ToList();
            grp.Rep = grp.Members[0];
            var set = grp.Members.ToHashSet();
            foreach (var s in sameAs.Where(s => s.Review is "proposed" or "accepted" && set.Contains(s.Subject!.Value) && set.Contains(s.ValueEntity!.Value)).OrderBy(s => s.ChangeSet).ThenBy(s => s.Seq))
            {
                grp.Links.Add(s.Id);
                (s.Review == "accepted" ? grp.AcceptedLinks : grp.ProposedLinks).Add(s.Id);
            }
            grp.Status = grp.Classes.Count > 1 ? "candidate_group" : grp.Members.Count > 1 ? "accepted_group" : "single";
            grp.Matched = grp.Members.Any(naturally.Contains);
            groups.Add(grp);
        }
        foreach (var g in groups) Score(g, qn, matched);
        groups = groups.Where(g => g.Matched || forced is not null && g.Members.Contains(forced.Value))
                       // 5.4 step 0: a whole name as written (Q >= 90) outranks every partial match; the context signals order each tier
                       .OrderByDescending(g => g.Q >= 90)
                       .ThenByDescending(g => g.A).ThenByDescending(g => g.O).ThenBy(g => g.P).ThenByDescending(g => g.Q).ThenBy(g => g.Rep).ToList();
        Label(groups.Where(g => g.Matched).ToList());
        return groups;
    }

    private void Score(Group g, string qn, Dictionary<Guid, (int Q, string Rule, Stmt S)> matched)
    {
        // per class values; the group takes the maximum (A, O, Q) or the minimum (P); reasons cite the class that reached it
        (int Q, List<Stmt> Stmts, string Rule) bestQ = (-1, new(), "");
        (int A, List<Guid> Ev) bestA = (0, new());
        (int O, List<(Guid Ev, EventInfo Info)> Events, List<Guid> With) bestO = (0, new(), new());
        (int P, string Via, List<Guid> Stmts) bestP = (int.MaxValue, "", new());
        var weak = new List<JsonObject>();
        foreach (var c in g.Classes)
        {
            var members = _m.MembersOf(c);
            // name quality: each member that reached the class maximum contributes its statement
            var qm = members.Where(matched.ContainsKey).Select(e => matched[e]).Where(h => h.S is not null).ToList();
            if (qm.Count > 0)
            {
                var max = qm.Max(h => h.Q);
                var stmts = members.Where(e => matched.TryGetValue(e, out var h) && h.S is not null && h.Q == max).Select(e => matched[e].S).ToList();
                if (max > bestQ.Q) bestQ = (max, stmts, qm.First(h => h.Q == max).Rule);
                else if (max == bestQ.Q) bestQ.Stmts.AddRange(stmts);      // every class that reached the group's maximum cites its own statement
            }
            // attribution
            var aEv = new List<Guid>();
            foreach (var s in OperatorStatements())
            {
                if (s.Predicate == "refers_to" && s.SubjectMention is { } mn && s.ValueEntity is { } ve && members.Contains(ve) && _m.Mentions.TryGetValue(mn, out var mi)
                    && NormCache(mi.Surface) == qn) aEv.Add(s.Id);
                else if (s.Predicate == "alias" && s.Subject is { } se && members.Contains(se) && s.ValueText is not null && NormCache(s.ValueText) == qn) aEv.Add(s.Id);
            }
            if (aEv.Count > bestA.A) bestA = (aEv.Count, aEv);
            // co-participation
            var cs = _c.Where(x => !members.Contains(x) && !g.Members.Contains(x)).ToList();
            if (_part.TryGetValue(c, out var classPart) && cs.Count > 0)
            {
                // the signal is the maximum over the members (the fixture counts one occurrence at a time, never the union of a merged class)
                foreach (var member in members)
                {
                    var mine = classPart.Where(p => p.S.Subject == member || p.S.Subject is null).ToList();
                    var lo = _p.MeetingDate.AddDays(-Window);
                    var evs = new Dictionary<Guid, EventInfo>();
                    var with = new List<Guid>();
                    foreach (var (evId, _) in mine)
                    {
                        if (evId == _meetingEvent) continue;
                        var ev = _m.Events[evId];
                        if (ev.WinFrom is null || ev.WinTo is null || ev.WinFrom < lo || ev.WinTo > _p.MeetingDate) continue;
                        foreach (var other in cs)
                            if (_part.TryGetValue(other, out var theirs) && theirs.Any(t => t.Event == evId)) { evs[evId] = ev; if (!with.Contains(other)) with.Add(other); }
                    }
                    if (evs.Count > bestO.O)
                        bestO = (evs.Count, evs.Values.OrderBy(e => e.OccurredAt).ThenBy(e => e.Id).Select(e => (e.Id, e)).ToList(), cs.Where(with.Contains).ToList());
                }
            }
            // organisational proximity
            foreach (var cx in cs)
            {
                var d = Distance(c, cx, out var via, out var stm);
                if (d is { } dd && dd < bestP.P) bestP = (dd, via, stm);
            }
        }
        g.Q = System.Math.Max(bestQ.Q, 0);
        g.A = bestA.A; g.O = bestO.O; g.P = bestP.P;

        var reasons = new List<JsonObject>();
        if (bestA.A > 0)
            reasons.Add(Reason("confirmed_attribution", new JsonObject { ["count"] = bestA.A }, "declared", bestA.Ev.Select(id => StmtEv(id))));
        if (bestQ.Q >= 0 && bestQ.Stmts.Count > 0)
        {
            var name = Reason("name_match", new JsonObject { ["quality"] = bestQ.Q, ["rule"] = bestQ.Rule }, bestQ.Stmts[0].Basis, bestQ.Stmts.Select(s => StmtEv(s.Id)));
            if (bestQ.Q >= 90) reasons.Add(name);
            else deferredName = name;
        }
        if (g.ProposedLinks.Count > 0)
            reasons.Add(Reason("candidate_link", new JsonObject
            {
                ["review"] = "proposed",
                ["rule"] = g.ProposedLinks.Select(l => _rationale.GetValueOrDefault(l)).FirstOrDefault(r => r is not null) ?? "proposed identity link",
            }, "inferred", g.ProposedLinks.Select(id => StmtEv(id))));
        if (bestO.O > 0)
            reasons.Add(Reason("co_participation", new JsonObject
            {
                ["events"] = bestO.O, ["window_days"] = Window,
                ["with"] = new JsonArray(bestO.With.Select(w => (JsonNode)Wire.Id(Wire.Entity, w)).ToArray()),
            }, "observed", bestO.Events.Select(e => (JsonNode)new JsonObject
            {
                ["type"] = "event", ["id"] = Wire.Id(Wire.Entity, e.Ev), ["occurred_at"] = Wire.Minute(e.Info.OccurredAt!.Value),
            })));
        if (bestP.P != int.MaxValue)
        {
            var basis = bestP.Stmts.Select(id => _m.ById[id].Basis).Distinct().Count() == 1 ? _m.ById[bestP.Stmts[0]].Basis : "inferred";
            reasons.Add(Reason("org_proximity", new JsonObject { ["distance"] = bestP.P, ["via"] = bestP.Via }, basis, bestP.Stmts.Select(id => StmtEv(id))));
        }
        if (deferredName is not null) { reasons.Add(deferredName); deferredName = null; }
        if (g.AcceptedLinks.Count > 0)
            reasons.Add(Reason("accepted_identity", new JsonObject { ["review"] = "accepted" }, "declared", g.AcceptedLinks.Select(id => StmtEv(id))));
        foreach (var w in WeakHints(g)) reasons.Add(w);
        g.Reasons = new JsonArray(reasons.Select(r => (JsonNode)r).ToArray());
    }

    private List<Stmt>? _operatorStatements;
    private List<ResolvedRow>? _weakRows;

    /// <summary>The accepted affirmed statements with operator evidence in force, in ledger order: a few, so a group does not walk the whole ledger for them.</summary>
    private List<Stmt> OperatorStatements() =>
        _operatorStatements ??= _m.Stmts.Where(s => s.Review == "accepted" && s.Polarity == "affirmed" && !s.Whole && _opEvidence.Contains(s.Id)).ToList();

    /// <summary>The resolved reports_to / member_of rows of tentative or doubtful certainty, in resolved order.</summary>
    private List<ResolvedRow> WeakRows() =>
        _weakRows ??= _m.Resolved.Where(r => r.Certainty is "tentative" or "doubtful" && r.Predicate is "reports_to" or "member_of").ToList();

    private JsonObject? deferredName;
    private readonly Dictionary<string, string> _normCache = new();

    /// <summary>mem.norm of every text in one round trip (the cache would otherwise ask the database once per distinct name).</summary>
    private async Task WarmNormsAsync(IEnumerable<string> texts, CancellationToken ct)
    {
        var todo = texts.Where(t => !_normCache.ContainsKey(t)).Distinct(StringComparer.Ordinal).ToArray();
        if (todo.Length == 0) return;
        await using var c = _tx.Cmd("select t, coalesce(mem.norm(t), '') from unnest(@t::text[]) as t");
        c.Parameters.AddWithValue("t", todo);
        await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) _normCache[r.GetString(0)] = r.GetString(1);
    }

    private string NormCache(string t)
    {
        if (_normCache.TryGetValue(t, out var v)) return v;
        // same rule as mem.norm for the texts that matter here: lower, accents folded by the database elsewhere; fall back to the database once per text
        using var c = _tx.Cmd("select coalesce(mem.norm(@t), '')");
        c.Parameters.AddWithValue("t", t);
        return _normCache[t] = (string)c.ExecuteScalar()!;
    }

    private static JsonObject StmtEv(Guid id) => new() { ["type"] = "statement", ["id"] = Wire.Id(Wire.Statement, id) };

    private static JsonObject Reason(string signal, JsonObject detail, string basis, IEnumerable<JsonNode> evidence) =>
        new() { ["signal"] = signal, ["detail"] = detail, ["basis"] = basis, ["evidence"] = new JsonArray(evidence.Select(e => e.DeepClone()).ToArray()) };

    private IEnumerable<JsonObject> WeakHints(Group g)
    {
        var members = g.Classes;
        var list = new List<JsonObject>();
        foreach (var r in WeakRows().Where(r => members.Contains(r.SubjectCanon)))
            list.Add(Reason("weak_hint", new JsonObject { ["predicate"] = r.Predicate, ["certainty"] = r.Certainty }, _m.ById[r.Statement].Basis, [StmtEv(r.Statement)]));
        return list.Take(3);
    }

    // ── organisational proximity (5.4 step 3) ────────────────────────────────────────────

    private Dictionary<Guid, int> Ancestors(Guid unit)
    {
        var d = new Dictionary<Guid, int> { [unit] = 0 };
        var q = new Queue<Guid>(); q.Enqueue(unit);
        while (q.Count > 0)
        {
            var u = q.Dequeue();
            if (_parents.TryGetValue(u, out var ps))
                foreach (var p in ps) if (!d.ContainsKey(p)) { d[p] = d[u] + 1; q.Enqueue(p); }
        }
        return d;
    }

    private int? TreeDistance(Guid a, Guid b)
    {
        var x = Ancestors(a); var y = Ancestors(b);
        int? best = null;
        foreach (var kv in x) if (y.TryGetValue(kv.Key, out var dy)) best = System.Math.Min(best ?? int.MaxValue, kv.Value + dy);
        return best;
    }

    private int? Distance(Guid member, Guid other, out string via, out List<Guid> stmts)
    {
        via = ""; stmts = new();
        if (_reports.TryGetValue(member, out var up) && up.FirstOrDefault(x => x.To == other) is { Stmt: var s1 } && s1 != Guid.Empty) { via = "reports_to"; stmts = [s1]; return 0; }
        if (_reports.TryGetValue(other, out var down) && down.FirstOrDefault(x => x.To == member) is { Stmt: var s2 } && s2 != Guid.Empty) { via = "reports_to"; stmts = [s2]; return 0; }
        if (!_units.TryGetValue(member, out var mine)) return null;
        if (_m.Entities.TryGetValue(other, out var oi) && oi.Kind == "org_unit")
        {
            if (mine.FirstOrDefault(u => u.Unit == other) is { Stmt: var sm } && sm != Guid.Empty) { via = "shared_unit"; stmts = [sm]; return 1; }
            int? bestU = null; List<Guid> ss = new();
            foreach (var u in mine) if (TreeDistance(u.Unit, other) is { } t && (bestU is null || 1 + t < bestU)) { bestU = 1 + t; ss = [u.Stmt]; }
            if (bestU is null) return null;
            via = "unit_tree"; stmts = ss; return bestU;
        }
        if (!_units.TryGetValue(other, out var theirs)) return null;
        foreach (var a in mine) foreach (var b in theirs)
            if (a.Unit == b.Unit) { via = "shared_unit"; stmts = [a.Stmt, b.Stmt]; return 1; }
        int? best = null; var bs = new List<Guid>();
        foreach (var a in mine) foreach (var b in theirs)
            if (TreeDistance(a.Unit, b.Unit) is { } t && (best is null || 1 + t < best)) { best = 1 + t; bs = [a.Stmt, b.Stmt]; }
        if (best is null) return null;
        via = "unit_tree"; stmts = bs; return best;
    }

    // ── confidence (5.5) ────────────────────────────────────────────────────────────────

    private static void Label(List<Group> ranked)
    {
        for (var i = 0; i < ranked.Count; i++)
        {
            var g = ranked[i]; var g1 = ranked[0]; var g2 = ranked.Count > 1 ? ranked[1] : null;
            string label;
            var pOther = g2?.P ?? int.MaxValue;
            if (i == 0 && g.Status != "candidate_group" && g.Q >= 70 &&
                ((g.Q >= 90 && ranked.Count(x => x.Q >= 90) == 1) ||
                 (g.A >= 1 && (g2?.A ?? 0) == 0) ||
                 (g.O >= 3 && g.O >= 2 * (g2?.O ?? 0) && g.P <= pOther) ||
                 (g.P <= 1 && (pOther == int.MaxValue || pOther >= g.P + 2) && g.O >= (g2?.O ?? 0))))
                label = "high";
            else if (g.Q < 60 && g.A == 0 && g.O == 0) label = "low";
            else if (i == 0 && g2 is not null && g.A == g2.A && g.O == g2.O && g.P == g2.P && System.Math.Abs(g.Q - g2.Q) < 10) label = "low";
            else if (i == 1 && g.A == g1.A && g.O == g1.O && g.P == g1.P && System.Math.Abs(g.Q - g1.Q) < 10) label = "low";
            else label = "medium";
            g.Label = label;
        }
    }

    // ── output (5.6) ───────────────────────────────────────────────────────────────────

    public JsonObject CandidateJson(Group g, int rank)
    {
        var o = new JsonObject
        {
            ["rank"] = rank,
            ["entity"] = Wire.Id(Wire.Entity, g.Rep),
            ["label"] = g.Label,
            ["display_name"] = _m.Display(g.Rep),
            ["kind"] = _m.KindOf(g.Rep),
            ["identity"] = IdentityJson(g),
            ["members"] = new JsonArray(g.Members.Select(e => (JsonNode)MemberJson(e)).ToArray()),
            ["signals"] = new JsonObject
            {
                ["attribution"] = g.A, ["co_participation"] = g.O,
                ["org_distance"] = g.P == int.MaxValue ? null : g.P, ["name_quality"] = g.Q,
            },
            ["reasons"] = g.Reasons.DeepClone(),
        };
        return o;
    }

    public JsonObject IdentityJson(Group g) => new()
    {
        ["status"] = g.Status,
        ["links"] = new JsonArray(g.Links.Select(l => (JsonNode)Wire.Id(Wire.Statement, l)).ToArray()),
    };

    private JsonObject MemberJson(Guid e)
    {
        var name = _m.NamesOf(e).Where(n => !n.Whole && n.Review != "rejected").OrderBy(n => n.ChangeSet).ThenBy(n => n.Seq).FirstOrDefault();
        var o = new JsonObject { ["entity"] = Wire.Id(Wire.Entity, e), ["scope"] = name?.Scope ?? "" };
        var live = _m.Stmts.Where(s => s.Subject == e && s.Polarity == "affirmed" && s.Review == "accepted" && _m.ClassOf(s) is "supported" or "possible" && !_m.RetractedAt(s)).ToList();
        IEnumerable<Stmt> Top(string pred) => live.Where(s => s.Predicate == pred)
            .OrderBy(s => _m.ClassOf(s) == "possible").ThenBy(s => s.Certainty switch { "firm" => 0, "likely" => 1, "tentative" => 2, _ => 3 })
            .ThenByDescending(s => s.VfHi ?? DateOnly.MinValue).ThenByDescending(s => s.ChangeSet).ThenBy(s => s.Id);
        var summary = new JsonObject();
        var units = Top("member_of").Where(s => s.ValueCanon is not null).Select(s => _m.Display(s.ValueCanon!.Value)).Distinct().ToArray();
        summary["units"] = new JsonArray(units.Select(u => (JsonNode)u).ToArray());
        if (Top("job_title").FirstOrDefault()?.ValueText is { } jt) summary["job_title"] = jt;
        if (Top("site").FirstOrDefault()?.ValueText is { } site) summary["site"] = site;
        o["summary"] = summary;
        return o;
    }
}

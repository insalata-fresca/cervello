using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

internal sealed partial class LedgerWriter
{
    private static JsonObject RangeJson(RangeSet set, int i) =>
        new() { ["from"] = Wire.DateOrNull(RangeSet.ToDate(set.Ranges[i].Lo)), ["to"] = Wire.DateOrNull(RangeSet.ToDate(set.Ranges[i].Hi)) };

    private static JsonObject RangeJson(long lo, long hi) =>
        new() { ["from"] = Wire.DateOrNull(RangeSet.ToDate(lo)), ["to"] = Wire.DateOrNull(RangeSet.ToDate(hi)) };

    // ── retraction rows ──────────────────────────────────────────────────────────────────
    /// <summary>Writes a retraction of <paramref name="range"/> unless it is already in force; returns its id or null.</summary>
    private async Task<Guid?> Retract(WriteState st, SInfo target, RangeSpec range, string? reason, List<EvSpec> ev)
    {
        if (target.Predicate == "same_as" && !range.Whole) throw Check.Bad("same_as_range", "operations", "an identity link is retracted whole");
        var effect = await st.RetractionEffect(target.Id);
        if (effect.Covers(range.Set)) return null;
        var row = new RetractionRow(Guid.NewGuid(), target.Id, range.Whole, range.From, range.To, null, reason);
        st.Plan.Retractions.Add(row);
        st.AddEvidence(ev.Where(e => e.Kind != "source_record"), null, null, row.Id);
        return row.Id;
    }

    private async Task<JsonObject> ApplyRetract(WriteState st, RetractSpec spec, List<EvSpec> ev)
    {
        var target = await ResolveStatement(st, spec.Target, spec.Path + ".target");
        if (target.Predicate == "same_as" && !spec.Range.Whole) throw Check.Bad("same_as_range", spec.Path + ".range", "an identity link is retracted whole");
        await GateConfirmed(st, spec, target, ev, "retracted");
        var id = await Retract(st, target, spec.Range, spec.Reason, ev);
        var res = new JsonObject { ["index"] = spec.Index, ["op"] = "retract", ["action"] = id is null ? "exists" : "created" };
        if (id is not null) res["retraction"] = Wire.Id(Wire.Retraction, id.Value);
        if (spec.RefName is not null) st.Refs[spec.RefName] = new Ref(RefType.Statement, target.Id);
        return res;
    }

    /// <summary>confirmed_statement (4.5): a correct or retract of a confirmed statement on agent inference alone asks for the operator or a document.</summary>
    private async Task GateConfirmed(WriteState st, OpSpec spec, SInfo target, List<EvSpec> ev, string what)
    {
        if (await st.LatestReview(target.Id) != "accepted" || target.Basis is not ("declared" or "observed") || Strong(ev)) return;
        var subject = target.SubjectEntity is { } e ? Wire.Id(Wire.Entity, e) : Wire.Id(Wire.Mention, target.SubjectMention!.Value);
        var pred = target.Predicate.Replace('_', ' ');
        string question;
        if (spec is CorrectSpec c && c.Replacement.ValueKind == "text")
            question = $"Is the {pred} of {subject} really {c.Replacement.ValueNode!.GetValue<string>()} now?";
        else
            question = $"Should the {pred} of {subject} really be {what}?";
        st.Ask(spec.Index, "confirmed_statement", "operator_statement_or_document", question, [subject]);
    }

    private async Task<JsonObject> ApplyCorrect(WriteState st, CorrectSpec spec, List<EvSpec> ev)
    {
        var target = await ResolveStatement(st, spec.Target, spec.Path + ".target");
        if (target.Predicate == "same_as" && !spec.Range.Whole) throw Check.Bad("same_as_range", spec.Path + ".range", "an identity link is retracted whole");
        if (ev.Count == 0) throw Check.Bad("evidence_required", spec.Path + ".evidence", "a correction needs evidence");
        await GateConfirmed(st, spec, target, ev, "corrected");
        var created = new Created();
        var rep = spec.Replacement;
        Ref? subj = rep.Subject is null
            ? new Ref(target.SubjectMention is not null ? RefType.Mention : RefType.Entity, (target.SubjectMention ?? target.SubjectEntity)!.Value, target.SubjectEntity is { } se ? await st.EntityKind(se) : null)
            : null;
        var retraction = await Retract(st, target, spec.Range, "corrected", ev);
        // the replacement is a new statement even when an equal one exists elsewhere: it corrects THIS target
        var (id, isNew) = await BuildStatement(st, rep, ev, created, spec.Path + ".replacement", subj, rep.Predicate.Length == 0 ? target.Predicate : null);
        if (isNew) st.Plan.Statements.First(s => s.Id == id).Corrects = target.Id;
        var res = new JsonObject { ["index"] = spec.Index, ["op"] = "correct", ["action"] = "created" };
        if (spec.RefName is not null) { res["ref"] = spec.RefName; st.Refs[spec.RefName] = new Ref(RefType.Statement, id); }
        if (retraction is not null) res["retraction"] = Wire.Id(Wire.Retraction, retraction.Value);
        res["statement"] = Wire.Id(Wire.Statement, id);
        res["entities"] = Arr(created.Entities);
        res["mentions"] = Arr(created.Mentions);
        return res;
    }

    // ── identity: merge and split (4.2) ──────────────────────────────────────────────────
    private async Task<(Ref A, Ref B)> TwoEntities(WriteState st, JsonNode a, JsonNode b, string path, List<EvSpec> ev)
    {
        var c = new Created();
        var ra = await ResolveRef(st, a, path + ".a", false, c, ev);
        var rb = await ResolveRef(st, b, path + ".b", false, c, ev);
        if (ra.Id == rb.Id) throw Check.Bad("predicate_rule", path, "an entity is not linked to itself");
        if (ra.Kind != rb.Kind) throw Check.Bad("kind_mismatch", path, "an identity link joins entities of the same kind");
        return (ra, rb);
    }

    private async Task<List<SInfo>> LinksBetween(WriteState st, Guid a, Guid b)
    {
        var db = await st.Query("select " + WriteState.StatementColumns + " from mem.statement where predicate = 'same_as' and ((subject_entity = @a and value_entity = @b) or (subject_entity = @b and value_entity = @a)) order by change_set, id",
            WriteState.ReadStatement, ("a", a), ("b", b)).ConfigureAwait(false);
        foreach (var p in st.Plan.Statements.Where(s => s.Predicate == "same_as" && ((s.SubjectEntity == a && s.ValueEntity == b) || (s.SubjectEntity == b && s.ValueEntity == a))))
            db.Add((await st.Statement(p.Id))!);
        return db;
    }

    private async Task<JsonObject> ApplyMerge(WriteState st, MergeSpec spec, List<EvSpec> ev)
    {
        var (a, b) = await TwoEntities(st, spec.A, spec.B, spec.Path, ev);
        if (!Operator(ev))
            st.Ask(spec.Index, "identity_change", "operator_statement", $"Are {await st.Describe(a.Id)} and {await st.Describe(b.Id)} the same {(a.Kind == "person" ? "person" : a.Kind)}?", [Wire.Id(Wire.Entity, a.Id), Wire.Id(Wire.Entity, b.Id)]);
        var links = await LinksBetween(st, a.Id, b.Id);
        var live = new List<(SInfo Link, string State)>();
        foreach (var l in links) if (!(await st.RetractionEffect(l.Id)).IsWhole) live.Add((l, await st.LatestReview(l.Id)));
        var res = new JsonObject { ["index"] = spec.Index, ["op"] = "merge" };
        if (live.Any(x => x.State == "accepted"))
        {
            res["action"] = "exists"; res["statement"] = Wire.Id(Wire.Statement, live.First(x => x.State == "accepted").Link.Id);
            return res;
        }
        if (live.Count > 0)
        {
            var link = live[0].Link;
            var rv = st.AddReview(link.Id, "accepted", spec.Reason);
            st.AddEvidence(ev.Where(e => e.Kind != "source_record"), null, rv.Id, null);
            res["action"] = "created"; res["review"] = Wire.Id(Wire.Review, rv.Id); res["statement"] = Wire.Id(Wire.Statement, link.Id);
            return res;
        }
        if (ev.Count == 0) { res["action"] = "created"; return res; }          // nothing is written: the gate above has asked for the operator's words
        var row = st.AddStatement(new StatementRow { SubjectEntity = a.Id, Predicate = "same_as", ValueKind = "entity", ValueEntity = b.Id, Basis = "declared", Certainty = "firm", Anchor = st.Today });
        var review = st.AddReview(row.Id, "accepted", spec.Reason);
        st.AddEvidence(ev, row.Id, null, null);
        res["action"] = "created"; res["review"] = Wire.Id(Wire.Review, review.Id); res["statement"] = Wire.Id(Wire.Statement, row.Id);
        return res;
    }

    private async Task<JsonObject> ApplySplit(WriteState st, SplitSpec spec, List<EvSpec> ev)
    {
        Guid a, b;
        if (spec.Link is not null)
        {
            var link = await ResolveStatement(st, spec.Link, spec.Path + ".link");
            if (link.Predicate != "same_as" || link.SubjectEntity is null || link.ValueEntity is null) throw Check.Bad("predicate_rule", spec.Path + ".link", "the statement is not an identity link");
            (a, b) = (link.SubjectEntity.Value, link.ValueEntity.Value);
        }
        else
        {
            var (ra, rb) = await TwoEntities(st, spec.A!, spec.B!, spec.Path, ev);
            (a, b) = (ra.Id, rb.Id);
        }
        if (!Operator(ev))
            st.Ask(spec.Index, "identity_change", "operator_statement", $"Are {await st.Describe(a)} and {await st.Describe(b)} really two different people?", [Wire.Id(Wire.Entity, a), Wire.Id(Wire.Entity, b)]);
        var retracted = new List<string>();
        var cut = new HashSet<Guid>();
        foreach (var l in await LinksBetween(st, a, b))
        {
            if (await st.LatestReview(l.Id) != "accepted") continue;
            var id = await Retract(st, l, new RangeSpec(true, null, null), "split", ev);
            if (id is not null) { retracted.Add(Wire.Id(Wire.Retraction, id.Value)); cut.Add(l.Id); }
        }
        var res = new JsonObject { ["index"] = spec.Index, ["op"] = "split", ["action"] = retracted.Count > 0 ? "created" : "exists", ["retractions"] = Arr(retracted) };
        res["still_connected"] = await StillConnected(st, a, b);
        return res;
    }

    private async Task<bool> StillConnected(WriteState st, Guid a, Guid b)
    {
        var edges = new Dictionary<Guid, List<Guid>>();
        void Add(Guid x, Guid y) { foreach (var (p, q) in new[] { (x, y), (y, x) }) { if (!edges.TryGetValue(p, out var l)) edges[p] = l = new(); l.Add(q); } }
        var rows = await st.Query("select id, subject_entity, value_entity from mem.statement where predicate = 'same_as' and value_kind = 'entity' and polarity = 'affirmed' and subject_entity is not null",
            r => (r.GetGuid(0), r.GetGuid(1), r.GetGuid(2))).ConfigureAwait(false);
        foreach (var (id, x, y) in rows)
            if (await st.LatestReview(id) == "accepted" && !(await st.RetractionEffect(id)).IsWhole) Add(x, y);
        foreach (var s in st.Plan.Statements.Where(s => s.Predicate == "same_as" && s.ValueEntity is not null && s.SubjectEntity is not null))
            if (await st.LatestReview(s.Id) == "accepted" && !(await st.RetractionEffect(s.Id)).IsWhole) Add(s.SubjectEntity!.Value, s.ValueEntity!.Value);
        var seen = new HashSet<Guid>(); var q = new Queue<Guid>(); q.Enqueue(a);
        while (q.Count > 0)
        {
            var n = q.Dequeue();
            if (n == b) return true;
            if (!seen.Add(n)) continue;
            if (edges.TryGetValue(n, out var l)) foreach (var m in l) q.Enqueue(m);
        }
        return false;
    }

    // ── add_evidence: a later observation of a claim already in force ─────────────────────
    private async Task<JsonObject> ApplyAddEvidence(WriteState st, AddEvidenceSpec spec, List<EvSpec> ev)
    {
        var target = await ResolveStatement(st, spec.Target, spec.Path + ".target");
        var before = st.Plan.Evidence.Count;
        await AddMissingEvidence(st, target.Id, ev);
        var added = st.Plan.Evidence.Count - before;
        if (spec.RefName is not null) st.Refs[spec.RefName] = new Ref(RefType.Statement, target.Id);
        return new JsonObject { ["index"] = spec.Index, ["op"] = "add_evidence", ["action"] = added > 0 ? "created" : "exists", ["statement"] = Wire.Id(Wire.Statement, target.Id), ["evidence_added"] = added };
    }

    // ── review ───────────────────────────────────────────────────────────────────────────
    private async Task<JsonObject> ApplyReview(WriteState st, ReviewSpec spec, List<EvSpec> ev)
    {
        if (!Operator(ev))
            st.Ask(spec.Index, "review_needs_operator", "operator_statement", "A review is the operator's decision. Does the operator confirm this review?", []);
        var ids = new List<string>();
        for (var i = 0; i < spec.Targets.Count; i++)
        {
            var t = await ResolveStatement(st, spec.Targets[i], $"{spec.Path}.target{(spec.Targets.Count > 1 ? "s" : "")}");
            if (await st.LatestReview(t.Id) == spec.State) continue;
            var rv = st.AddReview(t.Id, spec.State, spec.Reason);
            st.AddEvidence(ev.Where(e => e.Kind != "source_record"), null, rv.Id, null);
            ids.Add(Wire.Id(Wire.Review, rv.Id));
        }
        var res = new JsonObject { ["index"] = spec.Index, ["op"] = "review", ["action"] = ids.Count > 0 ? "created" : "exists" };
        if (ids.Count == 1) res["review"] = ids[0];
        res["reviews"] = Arr(ids);
        return res;
    }
}

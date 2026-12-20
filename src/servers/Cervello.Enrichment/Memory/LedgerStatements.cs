using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Npgsql;
using NpgsqlTypes;

namespace Cervello.Enrichment.Memory;

internal sealed partial class LedgerWriter
{
    // ── assert / relate ──────────────────────────────────────────────────────────────────
    private async Task<JsonObject> ApplyAssert(WriteState st, AssertSpec spec, List<EvSpec> ev)
    {
        var created = new Created();
        var (id, isNew) = await BuildStatement(st, spec, ev, created, spec.Path, null, null);
        var res = new JsonObject { ["index"] = spec.Index, ["op"] = spec.Name, ["action"] = isNew ? "created" : "exists" };
        if (spec.RefName is not null) { res["ref"] = spec.RefName; st.Refs[spec.RefName] = new Ref(RefType.Statement, id); }
        res["statement"] = Wire.Id(Wire.Statement, id);
        if (!isNew) res["id"] = Wire.Id(Wire.Statement, id);
        res["entities"] = Arr(created.Entities);
        res["mentions"] = Arr(created.Mentions);
        if (spec.PredicateNormalised is not null) res["predicate_normalised"] = spec.PredicateNormalised;
        return res;
    }

    private static JsonArray Arr(IEnumerable<string> items) => new(items.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

    /// <summary>Builds (or finds, when the same claim is already in force) the statement of an assert body: references, typed-core rules, time, review, evidence.</summary>
    private async Task<(Guid Id, bool IsNew)> BuildStatement(WriteState st, AssertSpec spec, List<EvSpec> ev, Created created, string path, Ref? subjectOverride, string? predicateOverride)
    {
        if (ev.Count == 0) throw Check.Bad("evidence_required", path + ".evidence", "every statement needs at least one evidence entry");
        var subject = subjectOverride ?? await ResolveRef(st, spec.Subject, path + ".subject", true, created, ev);
        var predicate = predicateOverride ?? spec.Predicate;
        st.Defs.TryGetValue(predicate, out var def);

        var row = new StatementRow
        {
            Predicate = predicate, Polarity = spec.Polarity, ValueKind = spec.ValueKind, Qualifiers = (JsonObject)spec.Qualifiers.DeepClone(),
            Basis = spec.Basis, Certainty = spec.Certainty, Valid = spec.Valid, Anchor = spec.Valid.SaidAt ?? st.ImportObservedOn ?? st.Today,
        };
        if (subject.Type == RefType.Mention) row.SubjectMention = subject.Id; else row.SubjectEntity = subject.Id;

        Ref? valueRef = null;
        switch (spec.ValueKind)
        {
            case "entity":
                valueRef = await ResolveRef(st, spec.ValueNode!, path + (spec.Name == "relate" ? ".object" : ".value.entity"), false, created, ev);
                row.ValueEntity = valueRef.Id;
                break;
            case "literal": row.ValueLiteral = spec.ValueNode!.DeepClone(); break;
            case "text": row.ValueText = spec.ValueNode!.GetValue<string>(); break;
        }

        await CheckRules(st, def, predicate, spec, subject, valueRef, path);
        // about (contract 15.1) stays an open predicate; the one rule it carries: an event is never about an event
        if (predicate == "about" && valueRef is not null && subject.Type == RefType.Entity
            && (subject.Kind ?? await st.EntityKind(subject.Id)) == "event" && (valueRef.Kind ?? await st.EntityKind(valueRef.Id)) == "event")
            throw Check.Bad("about_event", path + (spec.Name == "relate" ? ".object" : ".value.entity"), "an event cannot be about an event");

        var existing = await FindExisting(st, row);
        if (existing is { } ex)
        {
            await AddMissingEvidence(st, ex, ev);
            return (ex, false);
        }
        st.AddStatement(row);
        var review = DefaultReview(spec.ReviewOverride, spec.Basis, ev);
        if (predicate == "same_as" && review == "accepted" && !Operator(ev) && valueRef is not null)
        {
            // an identity link merges people: same gate as the merge operation (4.2, 4.5), whoever writes it
            var (a, b) = (Wire.Id(Wire.Entity, subject.Id), Wire.Id(Wire.Entity, valueRef.Id));
            st.Ask(spec.Index, "identity_change", "operator_statement", $"Are {await st.Describe(subject.Id)} and {await st.Describe(valueRef.Id)} the same person?", [a, b]);
        }
        st.AddReview(row.Id, review);
        st.AddEvidence(ev, row.Id, null, null);
        if (predicate == "self" && spec.Polarity == "affirmed" && subject.Type == RefType.Entity)
            st.Deferred.Add(() => CheckSecondSelf(st, spec.Index, subject.Id, row.Id, ev));
        return (row.Id, true);
    }

    private async Task CheckRules(WriteState st, PredDef? def, string predicate, AssertSpec spec, Ref subject, Ref? value, string path)
    {
        if (spec.Qualifiers.Count > 0 && Wire.Canon(spec.Qualifiers).Length > 4096) throw Check.Bad("too_large", path + ".qualifiers", "qualifiers exceed 4 KiB");
        if (def is null) return;
        string Rule(string problem) => problem;
        if (!def.ValueKinds.Contains(spec.ValueKind)) throw Check.Bad("predicate_rule", path + ".value", Rule($"{predicate} does not take a {spec.ValueKind} value"));
        if (def.SubjectKinds is { } sk)
        {
            if (subject.Type == RefType.Mention) { if (predicate != "participated_in") throw Check.Bad("predicate_rule", path + ".subject", $"{predicate} needs an entity subject"); }
            else if (!sk.Contains(subject.Kind ?? "")) throw Check.Bad("predicate_rule", path + ".subject", $"{predicate} does not apply to this kind of entity");
        }
        if (predicate == "refers_to" && subject.Type != RefType.Mention) throw Check.Bad("predicate_rule", path + ".subject", "refers_to needs a mention as subject");
        if (predicate == "same_as")
        {
            if (subject.Type != RefType.Entity) throw Check.Bad("predicate_rule", path + ".subject", "same_as links entities");
            if (value is null || value.Id == subject.Id) throw Check.Bad("predicate_rule", path + ".value", "an entity is not linked to itself");
            if (subject.Kind != value.Kind) throw Check.Bad("kind_mismatch", path + ".value", "an identity link joins entities of the same kind");
        }
        if (value is not null && def.ValueEKinds is { } vk && !vk.Contains(value.Kind ?? "")) throw Check.Bad("predicate_rule", path + ".value", $"{predicate} does not take this kind of entity");
        if (predicate == "reports_to" && value is not null && value.Id == subject.Id) throw Check.Bad("predicate_rule", path + ".value", "an entity does not report to itself");
        if (predicate == "part_of" && value is not null && subject.Type == RefType.Entity && await WouldCycle(st, subject.Id, value.Id)) throw Check.Bad("cycle", path + ".value", "the unit tree would have a cycle");
    }

    private async Task<bool> WouldCycle(WriteState st, Guid child, Guid parent)
    {
        if (child == parent) return true;
        var edges = new Dictionary<Guid, List<Guid>>();
        void Add(Guid a, Guid b) { if (!edges.TryGetValue(a, out var l)) edges[a] = l = new(); l.Add(b); }
        foreach (var (a, b) in await st.Query("select subject, value_entity from mem.statement_state(@r) where predicate = 'part_of' and polarity = 'affirmed' and value_kind = 'entity' and review <> 'rejected' and not whole_retracted and subject is not null",
                     r => (r.GetGuid(0), r.GetGuid(1)), ("r", st.Revision - 1)).ConfigureAwait(false)) Add(a, b);
        foreach (var s in st.Plan.Statements.Where(s => s.Predicate == "part_of" && s.SubjectEntity is not null && s.ValueEntity is not null)) Add(s.SubjectEntity!.Value, s.ValueEntity!.Value);
        var seen = new HashSet<Guid>(); var stack = new Stack<Guid>(); stack.Push(parent);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (n == child) return true;
            if (!seen.Add(n)) continue;
            if (edges.TryGetValue(n, out var ups)) foreach (var u in ups) stack.Push(u);
        }
        return false;
    }

    private async Task CheckSecondSelf(WriteState st, int opIndex, Guid entity, Guid newStatement, List<EvSpec> ev)
    {
        var others = await st.Query("select id, subject from mem.statement_state(@r) where predicate = 'self' and polarity = 'affirmed' and review = 'accepted' and not whole_retracted and subject is not null and subject <> @e",
            r => (r.GetGuid(0), r.GetGuid(1)), ("r", st.Revision - 1), ("e", entity)).ConfigureAwait(false);
        var live = new List<(Guid Id, Guid Subject)>();
        foreach (var o in others) if (!(await st.RetractionEffect(o.Item1)).IsWhole) live.Add(o);
        if (live.Count == 0) return;
        // satisfied by the operator's words on the operation AND the old self retracted whole in the same batch
        var retiredHere = live.All(o => st.Plan.Retractions.Any(r => r.Target == o.Id && r.Whole && r.Restores is null));
        if (Operator(ev) && retiredHere) return;
        // (a live self that is retracted whole later in the batch is already covered above: the plan holds the retraction when this runs)
        st.Ask(opIndex, "second_self", "operator_statement_and_retract_old_self",
            $"Another entity ({Wire.Id(Wire.Entity, live[0].Subject)}) is already the operator. Make {Wire.Id(Wire.Entity, entity)} the operator instead?",
            [Wire.Id(Wire.Entity, live[0].Subject), Wire.Id(Wire.Entity, entity)]);
    }

    // ── "the same claim is already in force" (4.2 assert) ────────────────────────────────
    private async Task<Guid?> FindExisting(WriteState st, StatementRow c)
    {
        foreach (var p in st.PlanFor(c.SubjectEntity, c.SubjectMention, c.Predicate))
            if (Same(p, c) && await IsLive(st, p.Id)) return p.Id;
        if (c.SubjectEntity is { } se0 && st.NewEntityIds.Contains(se0)) return null;        // an entity born in this batch has nothing in the ledger yet
        var ids = await st.Query("""
            select id from mem.statement
             where subject_entity is not distinct from @se::uuid and subject_mention is not distinct from @sm::uuid and predicate = @p and polarity = @pol and value_kind = @vk
               and value_entity is not distinct from @ve::uuid and value_literal is not distinct from @vl::jsonb and value_text is not distinct from @vt::text
               and scope_key = @sc and vf_prec = @fp and vf_lo is not distinct from @fl::date and vf_hi is not distinct from @fh::date
               and vt_prec = @tp and vt_lo is not distinct from @tl::date and vt_hi is not distinct from @th::date and basis = @b and certainty = @c
             order by change_set, id
            """, r => r.GetGuid(0),
            ("se", c.SubjectEntity), ("sm", c.SubjectMention), ("p", c.Predicate), ("pol", c.Polarity), ("vk", c.ValueKind), ("ve", c.ValueEntity),
            ("vl", c.ValueLiteral?.ToJsonString()), ("vt", c.ValueText), ("sc", c.Scope), ("fp", c.Valid.From.Prec), ("fl", c.Valid.From.Lo), ("fh", c.Valid.From.Hi),
            ("tp", c.Valid.To.Prec), ("tl", c.Valid.To.Lo), ("th", c.Valid.To.Hi), ("b", c.Basis), ("c", c.Certainty)).ConfigureAwait(false);
        foreach (var id in ids) if (await IsLive(st, id)) return id;
        return null;
    }

    private static bool Same(StatementRow a, StatementRow b) =>
        a.SubjectEntity == b.SubjectEntity && a.SubjectMention == b.SubjectMention && a.Predicate == b.Predicate && a.Polarity == b.Polarity && a.ValueKind == b.ValueKind
        && a.ValueEntity == b.ValueEntity && a.ValueText == b.ValueText && Wire.Canon(a.ValueLiteral) == Wire.Canon(b.ValueLiteral) && a.Scope == b.Scope
        && a.Valid.From == b.Valid.From && a.Valid.To == b.Valid.To && a.Basis == b.Basis && a.Certainty == b.Certainty;

    /// <summary>Visible, accepted or proposed, and not wholly retracted.</summary>
    private static async Task<bool> IsLive(WriteState st, Guid id) =>
        await st.LatestReview(id) is "accepted" or "proposed" && !(await st.RetractionEffect(id)).IsWhole;

    private async Task AddMissingEvidence(WriteState st, Guid statement, List<EvSpec> ev)
    {
        var have = new List<string>();
        foreach (var e in st.Plan.Evidence.Where(x => x.Statement == statement)) have.Add(Key(e.Kind, e.SourceRecord, e.DocRev, e.Locator, e.Wording, e.SaidAt, e.Premises, e.Rationale, e.Ref, e.Limitation));
        var rows = await st.Query("select kind, source_record, document_revision, locator::text, wording, said_at, premises, rationale, ref, limitation from mem.evidence where statement = @s",
            r => Key(r.GetString(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.IsDBNull(3) ? null : JsonNode.Parse(r.GetString(3)), r.IsDBNull(4) ? null : r.GetString(4),
                r.IsDBNull(5) ? null : r.GetFieldValue<DateOnly>(5), r.IsDBNull(6) ? null : r.GetFieldValue<Guid[]>(6), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9)),
            ("s", statement)).ConfigureAwait(false);
        have.AddRange(rows);
        var add = new List<EvSpec>();
        foreach (var e in ev)
        {
            var k = Key(e.Kind, e.SourceRecord, e.DocRev, e.Locator, e.Wording, e.SaidAt, e.Premises, e.Rationale, e.Ref, e.Limitation);
            if (!have.Contains(k)) { have.Add(k); add.Add(e); }
        }
        st.AddEvidence(add, statement, null, null);
    }

    private static string Key(string kind, Guid? sr, Guid? dr, JsonNode? loc, string? w, DateOnly? sa, Guid[]? prem, string? ra, string? rf, string? li) =>
        string.Join("|", kind, sr, dr, Wire.Canon(loc), w, sa, prem is null ? "" : string.Join(",", prem), ra, rf, li);

    // ── conflicts the write created or touched, never an error ─────────────────────
    private async Task ComputeConflicts(WriteState st)
    {
        foreach (var s in st.Plan.Statements.Where(s => s.Polarity == "affirmed" && st.Defs.TryGetValue(s.Predicate, out var d) && d.Cardinality == "single"))
        {
            if (await st.LatestReview(s.Id) != "accepted") continue;
            var mine = Window(s.Valid, s.Anchor).Subtract(await st.RetractionEffect(s.Id));
            if (mine.IsEmpty) continue;
            var born = s.SubjectEntity is { } se1 && st.NewEntityIds.Contains(se1);
            var cands = born ? new List<SInfo>() : await st.Query("select " + WriteState.StatementColumns + " from mem.statement where subject_entity is not distinct from @se::uuid and subject_mention is not distinct from @sm::uuid and predicate = @p and scope_key = @sc and polarity = 'affirmed' and id <> @id",
                WriteState.ReadStatement, ("se", s.SubjectEntity), ("sm", s.SubjectMention), ("p", s.Predicate), ("sc", s.Scope), ("id", s.Id)).ConfigureAwait(false);
            var with = new List<string>();
            foreach (var c in cands.Concat(st.PlanFor(s.SubjectEntity, s.SubjectMention, s.Predicate).Where(o => o.Id != s.Id && o.Scope == s.Scope && o.Polarity == "affirmed")
                         .Select(o => new SInfo(o.Id, o.SubjectEntity, o.SubjectMention, o.Predicate, o.Polarity, o.ValueKind, o.ValueEntity, o.ValueText, o.ValueLiteral?.ToJsonString(), o.Scope, o.Basis, o.Certainty, st.Revision, o.Valid, o.Anchor, o.Corrects))))
            {
                if (c.ValueKind == s.ValueKind && c.ValueEntity == s.ValueEntity && c.ValueText == s.ValueText && Wire.Canon(Wire.ParseJson(c.ValueLiteral)) == Wire.Canon(s.ValueLiteral)) continue;
                if (await st.LatestReview(c.Id) != "accepted") continue;
                var theirs = Window(c.Valid, c.Anchor).Subtract(await st.RetractionEffect(c.Id));
                if (mine.Overlaps(theirs)) with.Add(Wire.Id(Wire.Statement, c.Id));
            }
            if (with.Count > 0)
                st.Conflicts.Add(new JsonObject { ["statement"] = Wire.Id(Wire.Statement, s.Id), ["with"] = Arr(with), ["predicate"] = s.Predicate, ["scope"] = s.Scope });
        }
    }

    /// <summary>The days a statement can apply on: its possible start up to its end, carried when open or last seen (3.3).</summary>
    internal static RangeSet Window(ValidTime v, DateOnly anchor)
    {
        long start;
        if (v.From.Prec is "day" or "month" or "year" || (v.From.Prec == "approx" && v.From.Hi is not null)) start = RangeSet.Lo(v.From.Lo);
        else if (v.To.Prec == "last_seen") start = RangeSet.Lo(v.To.Lo);
        else return new RangeSet();
        long end = v.To.Prec switch
        {
            "day" or "month" or "year" => v.To.Hi!.Value.DayNumber + 1L,
            "approx" when v.To.Hi is not null => v.To.Hi.Value.DayNumber + 1L,
            "last_seen" or "open" => RangeSet.PosInf,
            _ => anchor.DayNumber,
        };
        return new RangeSet().Add(start, end);
    }
}

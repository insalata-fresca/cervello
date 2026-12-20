using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

internal sealed partial class LedgerWriter
{
    private sealed record Version(Guid Id, long ChangeSet, bool Void, string? Kind, DateTime? At, string? Prec, string? Title, string? Summary, Guid? DocRev, string? Locator);

    private static async Task<Version?> CurrentVersion(WriteState st, Guid ev, long? before = null)
    {
        var rows = await st.Query("select id, change_set, void, kind, occurred_at, occurred_prec, title, summary, document_revision, locator::text from mem.event_version where event = @e and (@b::bigint is null or change_set < @b::bigint) order by change_set desc limit 1",
            r => new Version(r.GetGuid(0), r.GetInt64(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetDateTime(4), r.IsDBNull(5) ? null : r.GetString(5),
                r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetGuid(8), r.IsDBNull(9) ? null : r.GetString(9)),
            ("e", ev), ("b", before)).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    private async Task<JsonObject> ApplyEvent(WriteState st, EventSpec spec, List<EvSpec> ev)
    {
        var created = new Created();
        Guid eventId; Version? current = null; var isNewEntity = false;
        if (spec.Id is not null)
        {
            eventId = Wire.TryParse(spec.Id, Wire.Entity, out var g) ? g : throw Check.Bad("invalid_field", spec.Path + ".id", "must be an entity id");
            var kind = await st.EntityKind(eventId) ?? throw Check.Bad("unknown_entity", spec.Path + ".id", "no such entity");
            if (kind != "event") throw Check.Bad("kind_mismatch", spec.Path + ".id", "the entity is not an event");
        }
        else if (spec.Key is { } k && await st.EntityByKey(k.Ns, k.Key) is { } found) eventId = found;
        else
        {
            eventId = st.NewEntity("event", false);
            isNewEntity = true;
            created.Entities.Add(Wire.Id(Wire.Entity, eventId));
            if (spec.Key is { } nk) st.Plan.EntityKeys.Add(new EntityKeyRow(nk.Ns, nk.Key, eventId));
        }
        if (!isNewEntity) current = await CurrentVersion(st, eventId);
        if (st.Plan.EventVersions.Any(v => v.Event == eventId)) throw Check.Bad("invalid_field", spec.Path, "an event is versioned once per batch");

        Guid? docRev = null;
        if (spec.Document is { } doc) { var (p, sha) = Specs.DocParts(doc, spec.Path + ".document"); docRev = await UpsertDocument(st, p, sha); }

        EventVersionRow? row = null;
        if (spec.Void)
        {
            if (current is { Void: true }) row = null;
            else if (isNewEntity) throw Check.Bad("invalid_field", spec.Path + ".void", "an event that does not exist cannot be withdrawn");
            else row = new EventVersionRow(Guid.NewGuid(), eventId, true, null, null, null, null, null, null, null);
        }
        else
        {
            var kind = spec.HasKind ? spec.Kind : current?.Kind;
            var title = spec.HasTitle ? spec.Title : current?.Title;
            var summary = spec.HasSummary ? spec.Summary : current?.Summary;
            var at = spec.HasOccurred ? spec.At : current?.At;
            var prec = spec.HasOccurred ? spec.Prec : current?.Prec;
            var dr = docRev ?? current?.DocRev;
            JsonNode? loc = spec.HasLocator ? spec.Locator?.DeepClone() : (current?.Locator is { } l ? JsonNode.Parse(l) : null);
            if (kind is null) throw Check.Bad("missing_field", spec.Path + ".kind", "required for a new event version");
            if (title is null) throw Check.Bad("missing_field", spec.Path + ".title", "required for a new event version");
            if (prec is null) throw Check.Bad("missing_field", spec.Path + ".occurred", "required for a new event version");
            var same = current is { Void: false } c && c.Kind == kind && c.Title == title && c.Summary == summary && c.At == at && c.Prec == prec && c.DocRev == dr
                       && Wire.Canon(c.Locator is null ? null : JsonNode.Parse(c.Locator)) == Wire.Canon(loc);
            if (!same) row = new EventVersionRow(Guid.NewGuid(), eventId, false, kind, at, prec, title, summary, dr, loc);
        }
        if (row is not null) st.Plan.EventVersions.Add(row);
        var effective = row ?? (current is null ? null : new EventVersionRow(current.Id, eventId, current.Void, current.Kind, current.At, current.Prec, current.Title, current.Summary, current.DocRev, null));

        var participantIds = new List<string>();
        var listed = new HashSet<Guid>();
        if (spec.Participants.Count > 0)
        {
            if (ev.Count == 0) throw Check.Bad("evidence_required", spec.Path + ".evidence", "participants need evidence");
            if (effective is null or { Void: true }) throw Check.Bad("invalid_field", spec.Path + ".participants", "a withdrawn event has no participants");
            var valid = ParticipationTime(effective.OccurredAt, effective.Prec!);
            for (var i = 0; i < spec.Participants.Count; i++)
            {
                var p = spec.Participants[i];
                var path = $"{spec.Path}.participants[{i}]";
                Ref subject;
                if (p is JsonObject po && po.ContainsKey("text") && !po.ContainsKey("key") && !po.ContainsKey("new") && !po.ContainsKey("mention"))
                {
                    Check.OnlyKeys(po, path, "text", "ref");
                    subject = NewMention(st, Check.Str(po, "text", path, true, 1, 200)!, "person", new JsonObject { ["event"] = Wire.Id(Wire.Entity, eventId) }, created);
                    if (Check.Str(po, "ref", path, false, 2, 41, Check.RefName) is { } rn) st.Refs[rn] = subject;
                }
                else subject = await ResolveRef(st, p, path, true, created, ev);
                var a = new AssertSpec { Index = spec.Index, Name = "event", Predicate = "participated_in", ValueKind = "entity", Basis = "observed", Certainty = "firm", Valid = valid };
                var (sid, isNew) = await BuildParticipation(st, a, subject, eventId, ev, path);
                listed.Add(sid);
                if (isNew) participantIds.Add(Wire.Id(Wire.Statement, sid));
            }
        }
        // about (contract 15.1): the event concerns an entity that did not take part in it; additive, removed only by a retraction
        var aboutIds = new List<string>();
        if (spec.About.Count > 0)
        {
            if (ev.Count == 0) throw Check.Bad("evidence_required", spec.Path + ".evidence", "about links need evidence");
            if (effective is null or { Void: true }) throw Check.Bad("invalid_field", spec.Path + ".about", "a withdrawn event has no about links");
            var valid = ParticipationTime(effective.OccurredAt, effective.Prec!);
            for (var i = 0; i < spec.About.Count; i++)
            {
                var path = $"{spec.Path}.about[{i}]";
                var target = await ResolveRef(st, spec.About[i], path, false, created, ev);
                if ((target.Kind ?? await st.EntityKind(target.Id)) == "event") throw Check.Bad("about_event", path, "an event cannot be about an event");
                var (sid, isNew) = await BuildAbout(st, eventId, target.Id, valid, ev);
                if (isNew) aboutIds.Add(Wire.Id(Wire.Statement, sid));
            }
        }
        var retired = new List<string>();
        if (spec.ParticipantsComplete && !isNewEntity)
        {
            // "these are all the participants": the ones the event has now and the list leaves out are retracted whole in this change-set
            var now = await st.Query("select id from mem.statement where predicate = 'participated_in' and value_entity = @e and polarity = 'affirmed'", r => r.GetGuid(0), ("e", eventId)).ConfigureAwait(false);
            foreach (var id in now.Where(x => !listed.Contains(x)))
            {
                if (!await IsLive(st, id)) continue;
                var target = (await st.Statement(id))!;
                if (await Retract(st, target, new RangeSpec(true, null, null), "not in the complete participant list", ev) is { } rid) retired.Add(Wire.Id(Wire.Retraction, rid));
            }
        }
        var res = new JsonObject { ["index"] = spec.Index, ["op"] = "event", ["action"] = row is null && retired.Count == 0 && participantIds.Count == 0 && aboutIds.Count == 0 && !isNewEntity ? "exists" : "created" };
        if (spec.RefName is not null) { res["ref"] = spec.RefName; st.Refs[spec.RefName] = new Ref(RefType.Entity, eventId, "event"); }
        res["event"] = Wire.Id(Wire.Entity, eventId);
        if (row is not null) res["version"] = Wire.Id(Wire.EventVersion, row.Id);
        res["participants"] = Arr(participantIds);
        if (spec.ParticipantsComplete) res["retracted_participants"] = Arr(retired);
        var nowList = new List<string>();
        foreach (var id in (await st.Query("select id from mem.statement where predicate = 'participated_in' and value_entity = @e and polarity = 'affirmed' order by change_set, seq", r => r.GetGuid(0), ("e", eventId)).ConfigureAwait(false)).Concat(st.Plan.Statements.Where(s => s.Predicate == "participated_in" && s.ValueEntity == eventId).Select(s => s.Id)))
            if (await IsLive(st, id)) nowList.Add(Wire.Id(Wire.Statement, id));
        res["participations"] = Arr(nowList);
        if (spec.About.Count > 0)
        {
            res["about"] = Arr(aboutIds);
            var live = new List<string>();
            foreach (var id in (await st.Query("select id from mem.statement where predicate = 'about' and subject_entity = @e and polarity = 'affirmed' and value_kind = 'entity' order by change_set, seq", r => r.GetGuid(0), ("e", eventId)).ConfigureAwait(false)).Concat(st.Plan.Statements.Where(s => s.Predicate == "about" && s.SubjectEntity == eventId).Select(s => s.Id)))
                if (await IsLive(st, id)) live.Add(Wire.Id(Wire.Statement, id));
            res["abouts"] = Arr(live);
        }
        res["entities"] = Arr(created.Entities);
        res["mentions"] = Arr(created.Mentions);
        return res;
    }

    /// <summary>One <c>about</c> statement (15.1): subject the event, value the entity, basis declared, certainty firm, valid on the event's own date like a participation.</summary>
    private async Task<(Guid, bool)> BuildAbout(WriteState st, Guid eventId, Guid target, ValidTime valid, List<EvSpec> ev)
    {
        var row = new StatementRow
        {
            SubjectEntity = eventId, Predicate = "about", ValueKind = "entity", ValueEntity = target, Basis = "declared", Certainty = "firm", Valid = valid,
            Anchor = valid.From.Lo ?? st.Today,
        };
        if (await FindExisting(st, row) is { } ex) { await AddMissingEvidence(st, ex, ev); return (ex, false); }
        st.AddStatement(row);
        st.AddReview(row.Id, DefaultReview(null, "declared", ev));
        st.AddEvidence(ev, row.Id, null, null);
        return (row.Id, true);
    }

    private static ValidTime ParticipationTime(DateTime? at, string prec)
    {
        if (at is null) return new ValidTime(new("unknown", null, null), new("unknown", null, null), null, null);
        var d = DateOnly.FromDateTime(at.Value);
        return prec switch
        {
            "month" => new ValidTime(new("month", new DateOnly(d.Year, d.Month, 1), new DateOnly(d.Year, d.Month, 1).AddMonths(1).AddDays(-1)),
                                     new("month", new DateOnly(d.Year, d.Month, 1), new DateOnly(d.Year, d.Month, 1).AddMonths(1).AddDays(-1)), null, null),
            "year" => new ValidTime(new("year", new DateOnly(d.Year, 1, 1), new DateOnly(d.Year, 12, 31)), new("year", new DateOnly(d.Year, 1, 1), new DateOnly(d.Year, 12, 31)), null, null),
            _ => new ValidTime(new("day", d, d), new("day", d, d), null, null),
        };
    }

    private async Task<(Guid, bool)> BuildParticipation(WriteState st, AssertSpec a, Ref subject, Guid eventId, List<EvSpec> ev, string path)
    {
        var row = new StatementRow
        {
            Predicate = "participated_in", ValueKind = "entity", ValueEntity = eventId, Basis = "observed", Certainty = "firm", Valid = a.Valid,
            Anchor = a.Valid.From.Lo ?? st.Today,
        };
        if (subject.Type == RefType.Mention) row.SubjectMention = subject.Id; else row.SubjectEntity = subject.Id;
        if (subject.Type == RefType.Entity && subject.Kind is not "person") throw Check.Bad("predicate_rule", path, "participated_in applies to a person or a mention");
        if (await FindExisting(st, row) is { } ex) { await AddMissingEvidence(st, ex, ev); return (ex, false); }
        st.AddStatement(row);
        st.AddReview(row.Id, DefaultReview(null, "observed", ev));
        st.AddEvidence(ev, row.Id, null, null);
        return (row.Id, true);
    }
}

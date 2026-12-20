using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

internal sealed partial class LedgerWriter
{
    private sealed record Overlap(Guid Retraction, Guid Statement, long LaterRevision, long Lo, long Hi);

    /// <summary>
    /// Undo (4.6): a compensating change-set that writes only what revision N did and only where nothing later has taken its place.
    /// Dependents and overlaps are never resolved by guessing: they come back as a confirmation request.
    /// </summary>
    private async Task<JsonObject> ApplyUndo(WriteState st, UndoSpec spec, List<EvSpec> ev, WriteMeta meta, JsonArray acknowledged)
    {
        var n = spec.ChangeSet;
        var kind = await st.One("select kind from mem.change_set where revision = @n", r => r.GetString(0), ("n", n)).ConfigureAwait(false)
                   ?? throw Check.Bad("unknown_change_set", spec.Path + ".change_set", "no such revision");
        if (kind is "import" or "history_import") throw Check.Bad("undo_import_unsupported", spec.Path + ".change_set", "imports are corrected by a later import");
        if ((await st.Query("select 1 from mem.change_set where undo_of = @n", r => r.GetInt32(0), ("n", n)).ConfigureAwait(false)).Count > 0)
            throw new V2Exception(409, "conflict", "already_undone", "the change-set has already been undone", V2Exception.Problem(spec.Path + ".change_set", "already undone"));
        meta.UndoOf = n;
        meta.Kind = "undo";

        var stmts = await st.Query("select id from mem.statement where change_set = @n", r => r.GetGuid(0), ("n", n)).ConfigureAwait(false);
        var rets = await st.Query("select id, target, whole, eff_from, eff_to, restores from mem.retraction where change_set = @n",
            r => new RetractionRow(r.GetGuid(0), r.GetGuid(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetFieldValue<DateOnly>(3), r.IsDBNull(4) ? null : r.GetFieldValue<DateOnly>(4), r.IsDBNull(5) ? null : r.GetGuid(5), null), ("n", n)).ConfigureAwait(false);
        var reviews = await st.Query("select id, statement, change_set from mem.review where change_set = @n", r => (Id: r.GetGuid(0), Statement: r.GetGuid(1)), ("n", n)).ConfigureAwait(false);
        var versions = await st.Query("select id, event from mem.event_version where change_set = @n", r => (Id: r.GetGuid(0), Event: r.GetGuid(1)), ("n", n)).ConfigureAwait(false);
        var evidence = await st.Query("select e.id from mem.evidence e where e.change_set = @n and coalesce((select s.state from mem.evidence_state s where s.evidence = e.id order by s.change_set desc limit 1), 'effective') = 'effective'",
            r => r.GetGuid(0), ("n", n)).ConfigureAwait(false);

        var originals = rets.Where(x => x.Restores is null).ToList();
        foreach (var lim in spec.Limits)
            if (!Wire.TryParse(lim.Retraction, Wire.Retraction, out var lid) || originals.All(o => o.Id != lid))
                throw Check.Bad("unknown_reference", spec.Path + ".restore_limits", "a limit names a retraction the change-set did not write");

        // ── dependents and overlaps ──
        var dependents = await Dependents(st, n, stmts, reviews.Select(x => x.Statement).ToList(), versions.Select(x => x.Event).ToList());
        var overlaps = new List<Overlap>();
        foreach (var o in originals) overlaps.AddRange(await OverlapsOf(st, n, o));
        var ack = acknowledged.Select(x => x!.GetValue<long>()).ToHashSet();
        var unacked = dependents.Where(d => !ack.Contains(d.Revision)).ToList();
        var limited = spec.Limits.Select(l => Wire.Parse(l.Retraction, Wire.Retraction)).ToHashSet();
        var open = overlaps.Where(o => !limited.Contains(o.Retraction)).ToList();
        if (unacked.Count > 0 || open.Count > 0)
        {
            var extra = new JsonObject
            {
                ["dependents"] = new JsonArray(dependents.Select(d => (JsonNode?)new JsonObject { ["revision"] = d.Revision, ["reason"] = d.Reason }).ToArray()),
                ["overlaps"] = new JsonArray(overlaps.Select(o => (JsonNode?)new JsonObject
                {
                    ["retraction"] = Wire.Id(Wire.Retraction, o.Retraction), ["statement"] = Wire.Id(Wire.Statement, o.Statement), ["later_revision"] = o.LaterRevision, ["range"] = RangeJson(o.Lo, o.Hi),
                }).ToArray()),
            };
            var revs = string.Join(", ", dependents.Select(d => d.Revision).Distinct());
            st.Ask(spec.Index, "dependents", "acknowledge_dependents_and_restore_limits",
                $"Later revisions ({revs}) build on revision {n}" + (overlaps.Count > 0 ? " and some of what it retracted has since been taken over; list them in acknowledge_dependents and give restore_limits for the overlapping retractions." : "; list them in acknowledge_dependents."),
                null, extra);
            return new JsonObject { ["index"] = spec.Index, ["op"] = "undo", ["action"] = "created", ["undo_of"] = n };
        }

        // ── compensating rows ──
        var restored = new JsonArray(); var skipped = new JsonArray();
        var reason = $"undo of {n}";
        var asserted = stmts.ToHashSet();
        foreach (var s in stmts)
        {
            var effect = await st.RetractionEffect(s);
            if (effect.IsWhole) continue;
            var row = new RetractionRow(Guid.NewGuid(), s, true, null, null, null, reason);
            st.Plan.Retractions.Add(row);
            st.AddEvidence(ev.Where(e => e.Kind != "source_record"), null, null, row.Id);
        }
        foreach (var o in originals)
        {
            var original = o.Whole ? RangeSet.Whole() : RangeSet.Of(o.From, o.To);
            RangeSet allowed;
            var lims = spec.Limits.Where(l => Wire.Parse(l.Retraction, Wire.Retraction) == o.Id).ToList();
            if (lims.Count > 0)
            {
                allowed = new RangeSet();
                foreach (var l in lims) allowed.AddAll(l.Range.Set);
                allowed = allowed.Intersect(original);                          // limits narrow, never widen
            }
            else
            {
                allowed = original.Clone();
                foreach (var ov in overlaps.Where(x => x.Retraction == o.Id)) allowed = allowed.Subtract(new RangeSet().Add(ov.Lo, ov.Hi));
            }
            if (allowed.IsEmpty) { skipped.Add(new JsonObject { ["retraction"] = Wire.Id(Wire.Retraction, o.Id), ["reason"] = "overlap" }); continue; }
            foreach (var (lo, hi) in allowed.Ranges)
            {
                var whole = lo == RangeSet.NegInf && hi == RangeSet.PosInf;
                var row = new RetractionRow(Guid.NewGuid(), o.Target, whole, RangeSet.ToDate(lo), RangeSet.ToDate(hi), o.Id, reason);
                st.Plan.Retractions.Add(row);
                st.AddEvidence(ev.Where(e => e.Kind != "source_record"), null, null, row.Id);
                restored.Add(new JsonObject { ["retraction"] = Wire.Id(Wire.Retraction, row.Id), ["range"] = RangeJson(lo, hi) });
            }
        }
        foreach (var r in rets.Where(x => x.Restores is not null))
        {
            var row = new RetractionRow(Guid.NewGuid(), r.Target, r.Whole, r.From, r.To, null, reason);
            st.Plan.Retractions.Add(row);
            st.AddEvidence(ev.Where(e => e.Kind != "source_record"), null, null, row.Id);
        }
        foreach (var rv in reviews.Where(x => !asserted.Contains(x.Statement)))
        {
            var latest = await st.One("select change_set from mem.review where statement = @s order by change_set desc limit 1", r => r.GetInt64(0), ("s", rv.Statement)).ConfigureAwait(false);
            if (latest != n) { skipped.Add(new JsonObject { ["review"] = Wire.Id(Wire.Review, rv.Id), ["reason"] = "superseded" }); continue; }
            var prev = await st.One("select state from mem.review where statement = @s and change_set < @n order by change_set desc limit 1", r => r.GetString(0), ("s", rv.Statement), ("n", n)).ConfigureAwait(false) ?? "proposed";
            var row = st.AddReview(rv.Statement, prev, reason);
            st.AddEvidence(ev.Where(e => e.Kind != "source_record"), null, row.Id, null);
        }
        foreach (var v in versions)
        {
            var latest = await CurrentVersion(st, v.Event);
            if (latest is null || latest.ChangeSet != n) { skipped.Add(new JsonObject { ["event_version"] = Wire.Id(Wire.EventVersion, v.Id), ["reason"] = "superseded" }); continue; }
            var prev = await CurrentVersion(st, v.Event, n);
            st.Plan.EventVersions.Add(prev is null || prev.Void
                ? new EventVersionRow(Guid.NewGuid(), v.Event, true, null, null, null, null, null, null, null)
                : new EventVersionRow(Guid.NewGuid(), v.Event, false, prev.Kind, prev.At, prev.Prec, prev.Title, prev.Summary, prev.DocRev, prev.Locator is null ? null : JsonNode.Parse(prev.Locator)));
        }
        foreach (var e in evidence) st.Plan.EvidenceStates.Add(new EvidenceStateRow(Guid.NewGuid(), e, "void", reason));

        var res = new JsonObject { ["index"] = spec.Index, ["op"] = "undo", ["action"] = "created", ["undo_of"] = n };
        if (restored.Count > 0) res["restored"] = restored;
        if (evidence.Count > 0) res["voided_evidence"] = evidence.Count;
        if (skipped.Count > 0) res["skipped"] = skipped;
        return res;
    }

    private static async Task<List<(long Revision, string Reason)>> Dependents(WriteState st, long n, List<Guid> stmts, List<Guid> reviewed, List<Guid> versionedEvents)
    {
        var entities = await st.Query("select id from mem.entity where change_set = @n", r => r.GetGuid(0), ("n", n)).ConfigureAwait(false);
        var mentions = await st.Query("select id from mem.mention where change_set = @n", r => r.GetGuid(0), ("n", n)).ConfigureAwait(false);
        var live = "change_set > @n and change_set not in (select undo_of from mem.change_set where undo_of is not null)";
        var found = new HashSet<(long, string)>();
        async Task Add(string reason, string sql, params (string, object?)[] args)
        {
            foreach (var rev in await st.Query(sql, r => r.GetInt64(0), args).ConfigureAwait(false)) found.Add((rev, reason));
        }
        var sarr = stmts.ToArray(); var rarr = stmts.Concat(reviewed).Distinct().ToArray();
        await Add("retracts_statement", $"select change_set from mem.retraction where {live} and restores is null and target = any(@s)", ("n", n), ("s", sarr));
        await Add("retracts_statement", $"select change_set from mem.statement where {live} and corrects = any(@s)", ("n", n), ("s", sarr));
        await Add("reviews_statement", $"select change_set from mem.review where {live} and statement = any(@s)", ("n", n), ("s", rarr));
        await Add("edits_event", $"select change_set from mem.event_version where {live} and event = any(@e)", ("n", n), ("e", versionedEvents.ToArray()));
        await Add("uses_entity", $"select change_set from mem.statement where {live} and (subject_entity = any(@e) or value_entity = any(@e) or subject_mention = any(@m))", ("n", n), ("e", entities.ToArray()), ("m", mentions.ToArray()));
        await Add("premise", $"select change_set from mem.evidence where {live} and premises && @s", ("n", n), ("s", sarr));
        return found.OrderBy(x => x.Item1).ThenBy(x => x.Item2, StringComparer.Ordinal).Select(x => (x.Item1, x.Item2)).ToList();
    }

    /// <summary>The part of a restoration that a later effective write has taken over (4.6): a later single-valued statement from its start on, and later retractions of the same target.</summary>
    private async Task<List<Overlap>> OverlapsOf(WriteState st, long n, RetractionRow o)
    {
        var list = new List<Overlap>();
        var original = o.Whole ? RangeSet.Whole() : RangeSet.Of(o.From, o.To);
        var t = await st.Statement(o.Target);
        if (t is null) return list;
        var live = "change_set > @n and change_set not in (select undo_of from mem.change_set where undo_of is not null)";
        if (st.Defs.TryGetValue(t.Predicate, out var def) && def.Cardinality == "single")
        {
            var later = await st.Query($"select {WriteState.StatementColumns} from mem.statement where {live} and subject_entity is not distinct from @se::uuid and subject_mention is not distinct from @sm::uuid and predicate = @p and scope_key = @sc and polarity = 'affirmed' and id <> @t",
                WriteState.ReadStatement, ("n", n), ("se", t.SubjectEntity), ("sm", t.SubjectMention), ("p", t.Predicate), ("sc", t.Scope), ("t", t.Id)).ConfigureAwait(false);
            foreach (var l in later)
            {
                if (await st.LatestReview(l.Id) == "rejected" || (await st.RetractionEffect(l.Id)).IsWhole) continue;
                var start = l.Valid.From.Prec is "day" or "month" or "year" || (l.Valid.From.Prec == "approx" && l.Valid.From.Lo is not null) ? l.Valid.From.Lo : l.Anchor;
                var range = new RangeSet().Add(RangeSet.Lo(start), RangeSet.PosInf).Intersect(original);
                if (!range.IsEmpty) foreach (var (lo, hi) in range.Ranges) list.Add(new Overlap(o.Id, o.Target, l.ChangeSet, lo, hi));
            }
        }
        var laterRets = await st.Query($"select change_set, whole, eff_from, eff_to, id from mem.retraction where {live} and target = @t and restores is null and id <> @o",
            r => (Cs: r.GetInt64(0), Row: new RetractionRow(r.GetGuid(4), o.Target, r.GetBoolean(1), r.IsDBNull(2) ? null : r.GetFieldValue<DateOnly>(2), r.IsDBNull(3) ? null : r.GetFieldValue<DateOnly>(3), null, null)),
            ("n", n), ("t", o.Target), ("o", o.Id)).ConfigureAwait(false);
        foreach (var (cs, row) in laterRets)
        {
            var range = (row.Whole ? RangeSet.Whole() : RangeSet.Of(row.From, row.To)).Intersect(original);
            foreach (var (lo, hi) in range.Ranges) list.Add(new Overlap(o.Id, o.Target, cs, lo, hi));
        }
        return list;
    }
}

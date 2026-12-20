using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Npgsql;
using NpgsqlTypes;

namespace Cervello.Enrichment.Memory;

/// <summary>
/// The link step of the <c>/v2/</c> routes (contract 15.1 as amended: <c>about</c> never takes part in the base save): "make sure these links exist".
/// Stateless and state-based, under the writer lock, in one transaction. Everything is resolved first and collapsed into ONE set of pairs keyed by
/// (event id, canonical target through the identity closure). A pair whose <c>about</c> is in force as the reads decide (affirmed, latest review
/// accepted, not retracted on the event's date) is skipped: nothing is written for it. Evidence (the operator statement <c>about confirmed in
/// &lt;tool&gt;</c> dated the event's day, plus the event's document when the base save registered one) is built and staged only for the pairs
/// inserted; with none, nothing is written and no revision is spent. The only refusal of state is 409 <c>event_withdrawn</c> (no event, or a void
/// current version). No receipt, no replay: the change-set key is unique per write and never looked up. A retracted or undone link is inserted
/// again by any later request that asserts it.
/// </summary>
internal sealed partial class LedgerWriter
{
    private static readonly string[] LinkEnvelopeKeys = ["confirm", "source", "links", "logged_by", "tool", "logged_at"];

    private sealed record EventNow(Guid Id, string Wire, bool Void, DateTime? At, string? Prec, DateOnly? On, string Path);

    public async Task<JsonObject> LinkAboutAsync(JsonObject request, WriteContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = (JsonObject)JsonNode.Parse(request.ToJsonString())!;
        Check.OnlyKeys(request, "", LinkEnvelopeKeys);
        var confirm = Check.Bool(request, "confirm", "") ?? true;
        var source = Check.Str(request, "source", "", false, 1, 500);
        var loggedBy = string.IsNullOrEmpty(ctx.LoggedBy) ? Check.Str(request, "logged_by", "", false, 1, 20) : ctx.LoggedBy;
        var tool = string.IsNullOrEmpty(ctx.Tool) ? Check.Str(request, "tool", "", false, 1, 80) : ctx.Tool;
        if (loggedBy is null || !Interfaces.Contains(loggedBy) || loggedBy == "import") throw Check.Bad("invalid_field", "logged_by", "must be claude, chatgpt or other");
        if (tool is null || tool.Length is < 1 or > 80) throw Check.Bad("invalid_field", "tool", "must be 1..80 characters");
        var nowLocal = ctx.LoggedAt ?? (Check.Str(request, "logged_at", "", false, 16, 19) is { } la
            && DateTime.TryParseExact(la, new[] { "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss" }, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t)
            ? t : clock.NowLocal);

        // syntax of every entry before the lock
        var entries = new List<(JsonNode Event, List<Guid> Targets, JsonObject? Document, string Path)>();
        var linksArr = Check.Arr(request, "links", "", true, 1, 100)!;
        for (var i = 0; i < linksArr.Count; i++)
        {
            var p = $"links[{i}]";
            if (linksArr[i] is not JsonObject l) throw Check.Bad("invalid_field", p, "must be an object");
            Check.OnlyKeys(l, p, "event", "about", "document");
            var ev = Check.Get(l, "event") ?? throw Check.Bad("missing_field", p + ".event", "required");
            var targets = new List<Guid>();
            var about = Check.Arr(l, "about", p, true, 1, 50)!;
            for (var k = 0; k < about.Count; k++)
                targets.Add(about[k] is JsonValue v && v.TryGetValue<string>(out var s) && Wire.TryParse(s, Wire.Entity, out var g) ? g
                    : throw Check.Bad("invalid_field", $"{p}.about[{k}]", "must be an entity id"));
            var doc = Check.Obj(l, "document", p);
            if (doc is not null) { Check.OnlyKeys(doc, p + ".document", "archive_path", "sha256"); Specs.DocParts(doc, p + ".document"); }
            entries.Add((ev, targets, doc, p));
        }

        await using var conn = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        long head;
        await using (var h = new NpgsqlCommand("select revision from mem.ledger_head for update", conn, tx))
            head = (long)(await h.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        var st = new WriteState { C = conn, Tx = tx, Ct = ct, Revision = head + 1, LoggedBy = loggedBy, Today = DateOnly.FromDateTime(nowLocal) };

        // I1: resolve everything, then ONE set of pairs (event, canonical target); duplicates collapse here
        var pairs = new SortedDictionary<(Guid Event, Guid Canon), (EventNow Ev, Guid Target)>();
        var newPairs = new SortedDictionary<(string EventRef, Guid Canon), Guid>();       // a preview of an event that does not exist yet
        var events = new Dictionary<Guid, EventNow?>();
        var order = new List<(EventNow? Ev, JsonNode Ref, string Path)>();
        var docs = new Dictionary<Guid, JsonObject>();
        foreach (var (evNode, targets, doc, path) in entries)
        {
            var now = await ResolveEvent(st, evNode, path + ".event").ConfigureAwait(false);
            // I4: the only refusal of state; a preview may name an event the base save has not created yet
            if (now is null ? confirm : now.Void) throw new V2Exception(409, "conflict", "event_withdrawn", "the event is withdrawn or not there");
            // the in-force test and the evidence date need the event's day; the reads leave undated events out altogether
            if (now is { On: null }) throw new V2Exception(409, "conflict", "event_undated", "the event has no date");
            order.Add((now, evNode, path));
            foreach (var target in targets)
            {
                var kind = await st.EntityKind(target).ConfigureAwait(false) ?? throw Check.Bad("unknown_entity", path + ".about", "no such entity");
                if (kind == "event") throw Check.Bad("about_event", path + ".about", "an event cannot be about an event");
                var canon = await CanonicalOf(st, target).ConfigureAwait(false);
                if (now is null) newPairs.TryAdd((evNode.ToJsonString(), canon), target);
                else pairs.TryAdd((now.Id, canon), (now, target));
            }
            if (now is not null && doc is not null) docs.TryAdd(now.Id, doc);
        }

        // I2: skip every pair in force; what remains is inserted
        var inForceByEvent = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var e in order.Where(o => o.Ev is not null).Select(o => o.Ev!).DistinctBy(e => e.Id))
            inForceByEvent[e.Id] = await CanonicalTargetsInForce(st, e).ConfigureAwait(false);
        var toInsert = pairs.Where(kv => !inForceByEvent[kv.Key.Event].Contains(kv.Key.Canon)).ToList();
        var skipped = pairs.Where(kv => inForceByEvent[kv.Key.Event].Contains(kv.Key.Canon)).ToList();

        var report = new JsonObject { ["inserted"] = new JsonArray(), ["in_force"] = new JsonArray(), ["would_insert"] = new JsonArray() };
        foreach (var kv in skipped)
            ((JsonArray)report["in_force"]!).Add(new JsonObject { ["event"] = kv.Value.Ev.Wire, ["target"] = Wire.Id(Wire.Entity, kv.Value.Target) });
        // a preview of an event that does not exist yet: every canonical target of it would be inserted, once
        foreach (var kv in newPairs)
            ((JsonArray)report["would_insert"]!).Add(new JsonObject { ["event"] = null, ["target"] = Wire.Id(Wire.Entity, kv.Value) });

        if (!confirm)
        {
            foreach (var kv in toInsert)
                ((JsonArray)report["would_insert"]!).Add(new JsonObject { ["event"] = kv.Value.Ev.Wire, ["target"] = Wire.Id(Wire.Entity, kv.Value.Target) });
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return Answer("preview", head, false, report);
        }
        if (toInsert.Count == 0)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return Answer("committed", head, false, report);
        }

        // I3 and I5: evidence is built and staged only for the pairs inserted, one set per event
        st.Defs = await LoadDefs(st).ConfigureAwait(false);
        var evidenceOf = new Dictionary<Guid, List<EvSpec>>();
        foreach (var e in toInsert.Select(kv => kv.Value.Ev).DistinctBy(e => e.Id))
        {
            var raw = new List<JsonObject> { new() { ["kind"] = "operator_statement", ["wording"] = $"about confirmed in {tool}", ["said_at"] = Wire.Date(e.On!.Value) } };
            if (docs.TryGetValue(e.Id, out var doc) && await DocumentRegistered(st, doc).ConfigureAwait(false))
                raw.Add(new JsonObject { ["kind"] = "document_span", ["document"] = doc.DeepClone(), ["locator"] = new JsonObject { ["part"] = "about" } });
            evidenceOf[e.Id] = await ResolveEvidence(st, raw, "links").ConfigureAwait(false);
        }
        var inserted = new List<string>();
        foreach (var kv in toInsert)
        {
            var e = kv.Value.Ev;
            var row = new StatementRow
            {
                SubjectEntity = e.Id, Predicate = "about", ValueKind = "entity", ValueEntity = kv.Value.Target, Basis = "declared", Certainty = "firm",
                Valid = ParticipationTime(e.At, e.Prec ?? "unknown"),
            };
            row.Anchor = row.Valid.From.Lo ?? st.Today;
            st.AddStatement(row);
            st.AddReview(row.Id, "accepted");
            st.AddEvidence(evidenceOf[e.Id], row.Id, null, null);
            ((JsonArray)report["inserted"]!).Add(new JsonObject
            {
                ["event"] = e.Wire, ["target"] = Wire.Id(Wire.Entity, kv.Value.Target), ["statement"] = Wire.Id(Wire.Statement, row.Id),
            });
            inserted.Add(e.Wire + ">" + Wire.Id(Wire.Entity, kv.Value.Target));
        }

        // I6: a key that only satisfies the schema: unique per write (the pairs inserted and the revision written), never looked up
        var rev = head + 1;
        var key = "about:" + Wire.Sha256(rev + "|" + string.Join(",", inserted))[..40];
        var response = Answer("committed", rev, true, report);
        await using (var cs = new NpgsqlCommand("""
            insert into mem.change_set (revision, id, recorded_at, actor, source, interface, tool, kind, idempotency_key, request_sha256, expected_revision, undo_of, summary, result)
            values (@r, @id, @at, 'operator', @src, @if, @tool, 'write', @key, @sha, null, null, @sum, @res)
            """, conn, tx))
        {
            cs.Parameters.AddWithValue("r", rev);
            cs.Parameters.AddWithValue("id", Guid.NewGuid());
            cs.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = ToUtc(nowLocal) });
            cs.Parameters.Add(new NpgsqlParameter("src", NpgsqlDbType.Jsonb) { Value = new JsonObject { ["type"] = "chat", ["ref"] = source ?? $"chat://{loggedBy}/{Wire.Date(st.Today)}" }.ToJsonString() });
            cs.Parameters.AddWithValue("if", loggedBy);
            cs.Parameters.AddWithValue("tool", tool);
            cs.Parameters.AddWithValue("key", key);
            cs.Parameters.AddWithValue("sha", Wire.Sha256(Wire.Canon(request)));
            cs.Parameters.Add(new NpgsqlParameter("sum", NpgsqlDbType.Jsonb) { Value = st.Plan.Counts().ToJsonString() });
            cs.Parameters.Add(new NpgsqlParameter("res", NpgsqlDbType.Jsonb) { Value = response.ToJsonString() });
            await cs.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await PlanWriter.InsertAsync(conn, tx, st.Plan, rev, ct).ConfigureAwait(false);
        await using (var up = new NpgsqlCommand("update mem.ledger_head set revision = @r", conn, tx))
        {
            up.Parameters.AddWithValue("r", rev);
            await up.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return response;
    }

    private static JsonObject Answer(string status, long revision, bool written, JsonObject report) => new()
    {
        ["status"] = status, ["revision"] = revision, ["written"] = written,
        ["inserted"] = report["inserted"]!.DeepClone(), ["in_force"] = report["in_force"]!.DeepClone(), ["would_insert"] = report["would_insert"]!.DeepClone(),
    };

    /// <summary>An event named by <c>{"ns","key"}</c> or by its <c>e_</c> id, with its current version; null when there is no such event.</summary>
    private static async Task<EventNow?> ResolveEvent(WriteState st, JsonNode node, string path)
    {
        Guid? id;
        if (node is JsonValue v && v.TryGetValue<string>(out var s))
            id = Wire.TryParse(s, Wire.Entity, out var g) ? g : throw Check.Bad("invalid_field", path, "must be an event id or a key");
        else if (node is JsonObject o)
        {
            Check.OnlyKeys(o, path, "ns", "key");
            id = await st.EntityByKey(Check.Str(o, "ns", path, true, 1, 80)!, Check.Str(o, "key", path, true, 1, 400)!).ConfigureAwait(false);
        }
        else throw Check.Bad("invalid_field", path, "must be an event id or a key");
        if (id is not { } eid || await st.EntityKind(eid).ConfigureAwait(false) != "event") return null;
        var rows = await st.Query("select void, occurred_at, occurred_prec, occurred_on from mem.event_version where event = @e order by change_set desc limit 1",
            r => new EventNow(eid, Wire.Id(Wire.Entity, eid), r.GetBoolean(0), r.IsDBNull(1) ? null : r.GetDateTime(1), r.IsDBNull(2) ? null : r.GetString(2),
                              r.IsDBNull(3) ? null : r.GetFieldValue<DateOnly>(3), path), ("e", eid)).ConfigureAwait(false);
        return rows.Count == 0 ? new EventNow(eid, Wire.Id(Wire.Entity, eid), true, null, null, null, path) : rows[0];
    }

    private static async Task<bool> DocumentRegistered(WriteState st, JsonObject doc) =>
        (await st.Query("select 1 from mem.document d join mem.document_revision r on r.document = d.id where d.archive_path = @p and r.sha256 = @s",
            r => r.GetInt32(0), ("p", doc["archive_path"]!.GetValue<string>()), ("s", doc["sha256"]!.GetValue<string>())).ConfigureAwait(false)).Count > 0;

    private const string LiveLink = """
        coalesce((select rv.state from mem.review rv where rv.statement = s.id order by rv.change_set desc limit 1), 'proposed') = 'accepted'
        and not exists (select 1 from mem.retraction x
                         where x.target = s.id and x.restores is null and daterange(x.eff_from, x.eff_to, '[)') @> @d::date
                           and not exists (select 1 from mem.retraction q where q.restores = x.id and daterange(q.eff_from, q.eff_to, '[)') @> @d::date))
        """;

    /// <summary>The canonical ids of every target an <c>about</c> of the event is in force for (the reads' test).</summary>
    private static async Task<HashSet<Guid>> CanonicalTargetsInForce(WriteState st, EventNow ev)
    {
        var rows = await st.Query($"""
            select coalesce(ic.canonical, s.value_entity) from mem.statement s
              left join mem.identity_closure(@h) ic on ic.entity = s.value_entity
             where s.predicate = 'about' and s.subject_entity = @e and s.polarity = 'affirmed' and s.value_kind = 'entity' and {LiveLink}
            """, r => r.GetGuid(0), ("h", st.Revision - 1), ("e", ev.Id), ("d", ev.On)).ConfigureAwait(false);
        return rows.ToHashSet();
    }

    private static async Task<Guid> CanonicalOf(WriteState st, Guid entity)
    {
        var rows = await st.Query("select canonical from mem.identity_closure(@h) where entity = @e", r => r.GetGuid(0), ("h", st.Revision - 1), ("e", entity)).ConfigureAwait(false);
        return rows.Count == 0 ? entity : rows[0];
    }
}

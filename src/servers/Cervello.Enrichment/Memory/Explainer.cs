using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

/// <summary>Explain (contract section 6.3): a statement, a change-set or a resolve candidate, with sources, premises and history. Reads only.</summary>
internal sealed class Explainer(MemoryDb db, IV2Clock clock, Resolver resolver)
{
    private const int MaxItems = 200;

    public async Task<JsonObject> ExplainAsync(JsonObject request, CancellationToken ct)
    {
        ReadCommon.NoUnknownKeys(request, "statement", "change_set", "candidate", "text", "context_entities", "meeting_date", "as_of", "revision");
        var statement = ReadCommon.OptStr(request, "statement", 1, 200);
        var candidate = ReadCommon.OptStr(request, "candidate", 1, 200);
        var hasCs = request.TryGetPropertyValue("change_set", out var csNode) && csNode is not null;
        if ((statement is not null ? 1 : 0) + (candidate is not null ? 1 : 0) + (hasCs ? 1 : 0) != 1)
            throw V2Exception.BadRequest("invalid_field", "give exactly one of statement, change_set, candidate", V2Exception.Problem("statement", "exactly one of statement, change_set, candidate"));
        var today = DateOnly.FromDateTime(clock.NowLocal);
        var asOf = ReadCommon.OptDate(request, "as_of") ?? today;
        var revision = ReadCommon.OptRevision(request);
        var text = ReadCommon.OptStr(request, "text", 1, 200);
        var ctx = ReadCommon.StrList(request, "context_entities", 0, 20);
        var meeting = ReadCommon.OptDate(request, "meeting_date") ?? today;
        if (candidate is null && (text is not null || ctx.Count > 0 || request.ContainsKey("meeting_date")))
            throw V2Exception.BadRequest("invalid_field", "text, context_entities and meeting_date go with candidate", V2Exception.Problem("text", "only with candidate"));
        long csRev = 0;
        if (hasCs)
        {
            if (!ReadCommon.TryLong(csNode, out csRev) || csRev < 1)
                throw V2Exception.BadRequest("invalid_field", "change_set must be a revision >= 1", V2Exception.Problem("change_set", "must be an integer >= 1"));
        }

        await using var tx = await db.BeginReadAsync(revision, ct).ConfigureAwait(false);
        if (statement is not null) return await ExplainStatement(tx, statement, asOf, ct).ConfigureAwait(false);
        if (hasCs) return await ExplainChangeSet(tx, csRev, ct).ConfigureAwait(false);
        return await ExplainCandidate(tx, candidate!, text, ctx, meeting, ct).ConfigureAwait(false);
    }

    // ── statement ───────────────────────────────────────────────────────────────────────

    private async Task<JsonObject> ExplainStatement(ReadTx tx, string raw, DateOnly asOf, CancellationToken ct)
    {
        if (!Wire.TryParse(raw, Wire.Statement, out var sid))
            throw V2Exception.BadRequest("invalid_field", "statement must be an s_ id", V2Exception.Problem("statement", "malformed id"));
        var m = await ReadModel.LoadAsync(tx, asOf, false, ct).ConfigureAwait(false);
        if (!m.ById.TryGetValue(sid, out var s)) throw V2Exception.NotFound("not_found", "the statement does not exist at this revision");

        var ev = await ReadCommon.LoadEvidence(tx, [sid], true, ct).ConfigureAwait(false);
        var rows = ev.TryGetValue(sid, out var l) ? l : [];
        var summary = ReadCommon.StatementJson(m, s, new JsonArray(rows.Select(e => (JsonNode)ReadCommon.EvidenceFull(e)).ToArray()));

        var history = new JsonArray();
        await using (var c = tx.Cmd("select revision, recorded_at, action, detail::text from mem.statement_history(@s) where revision <= @r"))
        {
            c.Parameters.AddWithValue("s", sid); c.Parameters.AddWithValue("r", tx.Revision);
            await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var action = r.GetString(2);
                var detail = (JsonObject)JsonNode.Parse(r.GetString(3))!;
                foreach (var key in new[] { "id", "restores", "evidence" })
                    if (detail[key] is JsonValue jv && jv.TryGetValue<string>(out var g) && Guid.TryParse(g, out var gg))
                        detail[key] = Wire.Id(KeyPrefix(action, key), gg);
                if (detail["on"] is JsonValue on && on.TryGetValue<string>(out var o) && o == "statement") detail.Remove("on");
                history.Add(new JsonObject
                {
                    ["revision"] = r.GetInt64(0),
                    ["recorded_at"] = Wire.Instant(r.GetDateTime(1).ToUniversalTime()),
                    ["action"] = action,
                    ["detail"] = detail,
                });
            }
        }

        var reviewEvidence = new Dictionary<long, JsonArray>();
        var reviews = new JsonArray();
        var reviewIds = new List<(Guid Id, long Cs, string State, string? Reason)>();
        await using (var c = tx.Cmd("select id, change_set, state, reason from mem.review where statement = @s and change_set <= @r order by change_set"))
        {
            c.Parameters.AddWithValue("s", sid); c.Parameters.AddWithValue("r", tx.Revision);
            await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) reviewIds.Add((r.GetGuid(0), r.GetInt64(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
        }
        var retr = new List<(Guid Id, long Cs, bool Whole, DateOnly? From, DateOnly? To, Guid? Restores, string? Reason)>();
        await using (var c = tx.Cmd("select id, change_set, whole, eff_from, eff_to, restores, reason from mem.retraction where target = @s and change_set <= @r order by change_set, restores is not null, id"))
        {
            c.Parameters.AddWithValue("s", sid); c.Parameters.AddWithValue("r", tx.Revision);
            await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                retr.Add((r.GetGuid(0), r.GetInt64(1), r.GetBoolean(2), ReadModel.D(r, 3), ReadModel.D(r, 4), ReadModel.G(r, 5), ReadModel.S(r, 6)));
        }
        var actionEvidence = await LoadActionEvidence(tx, reviewIds.Select(x => x.Id).ToList(), retr.Select(x => x.Id).ToList(), ct).ConfigureAwait(false);

        foreach (var rv in reviewIds)
        {
            var o = new JsonObject { ["revision"] = rv.Cs, ["state"] = rv.State };
            if (rv.Reason is not null) o["reason"] = rv.Reason;
            if (actionEvidence.TryGetValue(rv.Id, out var evs)) o["evidence"] = new JsonArray(evs.Select(e => (JsonNode)ReadCommon.EvidenceFull(e)).ToArray());
            reviews.Add(o);
        }
        var retractions = new JsonArray();
        foreach (var x in retr.Where(x => x.Restores is null))
        {
            var lifted = retr.Where(y => y.Restores == x.Id).ToList();
            var o = new JsonObject
            {
                ["id"] = Wire.Id(Wire.Retraction, x.Id), ["whole"] = x.Whole, ["from"] = Wire.DateOrNull(x.From), ["to"] = Wire.DateOrNull(x.To),
                ["reason"] = x.Reason, ["revision"] = x.Cs, ["lifted"] = lifted.Count > 0,
            };
            if (lifted.Count > 0)
                o["lifted_ranges"] = new JsonArray(lifted.Select(y => (JsonNode)new JsonObject
                    { ["id"] = Wire.Id(Wire.Retraction, y.Id), ["from"] = Wire.DateOrNull(y.From), ["to"] = Wire.DateOrNull(y.To), ["revision"] = y.Cs }).ToArray());
            if (actionEvidence.TryGetValue(x.Id, out var evs)) o["evidence"] = new JsonArray(evs.Select(e => (JsonNode)ReadCommon.EvidenceFull(e)).ToArray());
            retractions.Add(o);
        }

        var corrected = m.Stmts.Where(x => x.Corrects == sid).Select(x => (JsonNode)Wire.Id(Wire.Statement, x.Id)).ToArray();
        var cs = await ChangeSetHeader(tx, s.ChangeSet, ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["revision"] = tx.Revision,
            ["statement"] = summary,
            ["history"] = history,
            ["corrected_by"] = new JsonArray(corrected),
            ["corrects"] = Wire.IdOrNull(Wire.Statement, s.Corrects),
            ["review_history"] = reviews,
            ["retractions"] = retractions,
            ["change_set"] = new JsonObject
            {
                ["revision"] = s.ChangeSet, ["interface"] = cs.Interface, ["tool"] = cs.Tool, ["kind"] = cs.Kind, ["undo_of"] = cs.UndoOf,
            },
        };
    }

    private static string KeyPrefix(string action, string key) => key switch
    {
        "restores" => Wire.Retraction,
        "evidence" => Wire.Evidence,
        _ => action switch
        {
            "asserted" or "corrected_by" => Wire.Statement,
            "evidence_added" => Wire.Evidence,
            "retracted" or "retraction_lifted" => Wire.Retraction,
            _ => Wire.Review,
        },
    };

    private static async Task<Dictionary<Guid, List<ReadCommon.EvRow>>> LoadActionEvidence(ReadTx tx, List<Guid> reviews, List<Guid> retractions, CancellationToken ct)
    {
        var res = new Dictionary<Guid, List<ReadCommon.EvRow>>();
        if (reviews.Count + retractions.Count == 0) return res;
        await using var c = tx.Cmd("""
            select e.id, coalesce(e.review, e.retraction), e.change_set, e.kind,
                   coalesce((select st.state from mem.evidence_state st where st.evidence = e.id and st.change_set <= @r order by st.change_set desc limit 1), 'effective') = 'effective',
                   e.interface, e.wording, e.said_at, e.premises, e.rationale, e.ref, e.limitation, e.locator::text, d.archive_path, dr.sha256
              from mem.evidence e
              left join mem.document_revision dr on dr.id = e.document_revision
              left join mem.document d on d.id = dr.document
             where (e.review = any(@a) or e.retraction = any(@b)) and e.change_set <= @r
             order by e.change_set, e.id
            """);
        c.Parameters.AddWithValue("r", tx.Revision); c.Parameters.AddWithValue("a", reviews.ToArray()); c.Parameters.AddWithValue("b", retractions.ToArray());
        await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = r.GetGuid(1);
            var row = new ReadCommon.EvRow(r.GetGuid(0), key, r.GetInt64(2), r.GetString(3), r.GetBoolean(4), null, null, ReadModel.S(r, 12), ReadModel.S(r, 5), ReadModel.S(r, 6),
                ReadModel.D(r, 7), r.IsDBNull(8) ? null : r.GetFieldValue<Guid[]>(8), ReadModel.S(r, 9), ReadModel.S(r, 10), ReadModel.S(r, 11), null, null, null, null, null,
                ReadModel.S(r, 13), ReadModel.S(r, 14));
            if (!res.TryGetValue(key, out var l)) res[key] = l = new();
            l.Add(row);
        }
        return res;
    }

    private sealed record Header(long Revision, string Interface, string Tool, string Kind, long? UndoOf, string Actor, DateTime RecordedAt);

    private static async Task<Header> ChangeSetHeader(ReadTx tx, long revision, CancellationToken ct)
    {
        await using var c = tx.Cmd("select revision, interface, tool, kind, undo_of, actor, recorded_at from mem.change_set where revision = @v and revision <= @r");
        c.Parameters.AddWithValue("v", revision); c.Parameters.AddWithValue("r", tx.Revision);
        await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw V2Exception.NotFound("not_found", "the change-set does not exist at this revision");
        return new Header(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetInt64(4), r.GetString(5), r.GetDateTime(6).ToUniversalTime());
    }

    // ── change-set ──────────────────────────────────────────────────────────────────────

    private async Task<JsonObject> ExplainChangeSet(ReadTx tx, long revision, CancellationToken ct)
    {
        var h = await ChangeSetHeader(tx, revision, ct).ConfigureAwait(false);
        long? undoneBy = null;
        await using (var c = tx.Cmd("select min(revision) from mem.change_set where undo_of = @v and revision <= @r"))
        {
            c.Parameters.AddWithValue("v", revision); c.Parameters.AddWithValue("r", tx.Revision);
            if (await c.ExecuteScalarAsync(ct).ConfigureAwait(false) is long u) undoneBy = u;
        }
        var counts = new JsonObject();
        foreach (var t in new[] { "entity", "entity_key", "mention", "event_version", "statement", "evidence", "review", "retraction" })
        {
            await using var c = tx.Cmd($"select count(*) from mem.{t} where change_set = @v");
            c.Parameters.AddWithValue("v", revision);
            counts[t] = (long)(await c.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }
        var items = new JsonArray();
        var truncated = false;
        foreach (var (table, type, prefix, order) in new[]
        {
            ("event_version", "event_version", Wire.EventVersion, "id"), ("statement", "statement", Wire.Statement, "seq"), ("retraction", "retraction", Wire.Retraction, "id"),
            ("review", "review", Wire.Review, "id"), ("entity", "entity", Wire.Entity, "id"), ("evidence", "evidence", Wire.Evidence, "id"),
        })
        {
            if (items.Count > MaxItems) break;
            await using var c = tx.Cmd($"select id from mem.{table} where change_set = @v order by {order}, id limit {MaxItems + 1}");
            c.Parameters.AddWithValue("v", revision);
            await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                if (items.Count >= MaxItems) { truncated = true; break; }
                items.Add(new JsonObject { ["type"] = type, ["id"] = Wire.Id(prefix, r.GetGuid(0)) });
            }
        }
        return new JsonObject
        {
            ["revision"] = tx.Revision,
            ["change_set"] = new JsonObject
            {
                ["revision"] = h.Revision, ["recorded_at"] = Wire.Instant(h.RecordedAt), ["actor"] = h.Actor, ["interface"] = h.Interface, ["tool"] = h.Tool,
                ["kind"] = h.Kind, ["undo_of"] = h.UndoOf, ["undone_by"] = undoneBy, ["counts"] = counts, ["truncated"] = truncated, ["items"] = items,
            },
        };
    }

    // ── candidate ───────────────────────────────────────────────────────────────────────

    private async Task<JsonObject> ExplainCandidate(ReadTx tx, string raw, string? text, List<string> ctx, DateOnly meeting, CancellationToken ct)
    {
        var id = await ReadCommon.EntityRef(tx, raw, ct).ConfigureAwait(false);
        var m = await ReadModel.LoadAsync(tx, meeting, true, ct).ConfigureAwait(false);
        text ??= m.Display(id);
        var p = new ResolveParams([text], "any", ctx, meeting, null, 10, null);
        var engine = await ResolveEngine.CreateAsync(tx, m, p, ct).ConfigureAwait(false);
        var groups = await engine.RunAsync(text, id, ct).ConfigureAwait(false);
        var g = groups.FirstOrDefault(x => x.Members.Contains(id)) ?? throw V2Exception.NotFound("not_found", "the entity is not a candidate");
        var ranked = groups.Where(x => x.Matched).ToList();
        var rank = ranked.IndexOf(g);

        var linkEvidence = await ReadCommon.LoadEvidence(tx, g.Links, false, ct).ConfigureAwait(false);
        var links = new JsonArray();
        foreach (var l in g.Links)
            links.Add(new JsonObject
            {
                ["statement"] = Wire.Id(Wire.Statement, l),
                ["review"] = m.ById[l].Review,
                ["evidence"] = new JsonArray((linkEvidence.TryGetValue(l, out var rows) ? rows : []).Select(e => (JsonNode)ReadCommon.EvidenceFull(e, withId: false)).ToArray()),
            });
        return new JsonObject
        {
            ["revision"] = tx.Revision,
            ["candidate"] = raw,
            ["text"] = text,
            ["rank_among"] = rank < 0 ? null : rank + 1,
            ["identity"] = new JsonObject { ["status"] = g.Status, ["links"] = links },
            ["reasons"] = g.Reasons.DeepClone(),
        };
    }
}

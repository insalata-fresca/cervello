using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Npgsql;
using NpgsqlTypes;

namespace Cervello.Enrichment.Memory;

internal sealed class WriteMeta { public string Kind = "write"; public long? UndoOf; }

/// <summary>
/// The single write boundary (contract 4.4): one change-set per call, committed in one transaction. The head row is locked first
/// (revisions are gapless and writers queue), everything is computed in memory (ids, references, validation, gates, the full result),
/// then the change-set is inserted before its children, and the head moves. Nothing here updates or deletes a ledger row.
/// </summary>
internal sealed partial class LedgerWriter(MemoryDb db, IV2Clock clock)
{
    private static readonly string[] EnvelopeKeys = ["idempotency_key", "confirm", "expected_revision", "evidence", "acknowledge_dependents", "source", "operations", "logged_by", "tool", "logged_at", "import"];
    private static readonly string[] Interfaces = ["claude", "chatgpt", "other", "import", "system"];

    public async Task<JsonObject> RememberAsync(JsonObject request, WriteContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = (JsonObject)JsonNode.Parse(request.ToJsonString())!;     // one canonical node shape (nodes built in code carry CLR numbers)
        // ── 4.3 step 1: envelope ──
        Check.OnlyKeys(request, "", EnvelopeKeys);
        var key = Check.Str(request, "idempotency_key", "", true, 8, 200)!;
        var confirm = Check.Bool(request, "confirm", "") ?? true;
        var expected = Check.Int(request, "expected_revision", "", false, 0, long.MaxValue);
        var ack = Check.Arr(request, "acknowledge_dependents", "", false, 0, 1000) ?? new JsonArray();
        foreach (var a in ack) if (!(a is JsonValue av && av.GetValueKind() == System.Text.Json.JsonValueKind.Number && av.GetValue<System.Text.Json.JsonElement>().TryGetInt64(out _))) throw Check.Bad("invalid_field", "acknowledge_dependents", "must be revision numbers");
        var source = Check.Str(request, "source", "", false, 1, 500);
        var defaultEvidence = Check.Arr(request, "evidence", "", false, 0, 10) is { } de ? Specs.ParseEvidence(de, "evidence") : new List<JsonObject>();
        var ops = Check.Arr(request, "operations", "", true, 1, request["import"] is null ? 100 : 200000)!;     // 4.1 caps a chat batch; an internal import is one atomic change-set of any size
        var loggedBy = string.IsNullOrEmpty(ctx.LoggedBy) ? Check.Str(request, "logged_by", "", false, 1, 20) : ctx.LoggedBy;
        var tool = string.IsNullOrEmpty(ctx.Tool) ? Check.Str(request, "tool", "", false, 1, 80) : ctx.Tool;
        if (loggedBy is null || !Interfaces.Contains(loggedBy)) throw Check.Bad("invalid_field", "logged_by", "must be claude, chatgpt, other or import");
        if (tool is null || tool.Length is < 1 or > 80) throw Check.Bad("invalid_field", "tool", "must be 1..80 characters");
        DateTime? loggedAt = ctx.LoggedAt;
        if (loggedAt is null && Check.Str(request, "logged_at", "", false, 16, 19) is { } la)
            loggedAt = DateTime.TryParseExact(la, new[] { "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss" }, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t)
                ? t : throw Check.Bad("invalid_field", "logged_at", "must be YYYY-MM-DDTHH:MM");
        var importEnv = Check.Obj(request, "import", "");
        if (importEnv is not null) { loggedBy = "import"; ImportEnvelope.Validate(importEnv); }
        // ── step 2: per-operation syntax ──
        var specs = Specs.ParseOperations(ops);
        // ── step 3: the digest ──
        var digestBody = new JsonObject
        {
            ["operations"] = ops.DeepClone(), ["evidence"] = request["evidence"]?.DeepClone(), ["expected_revision"] = expected,
            ["acknowledge_dependents"] = request["acknowledge_dependents"]?.DeepClone(), ["import"] = importEnv?.DeepClone(),
        };
        var digest = Wire.Sha256(Wire.Canon(digestBody));
        var nowLocal = loggedAt ?? clock.NowLocal;

        await using var conn = await db.OpenAsync(ct).ConfigureAwait(false);
        if (await Lookup(conn, null, key, ct).ConfigureAwait(false) is { } hit0) return Replay(hit0, digest, importEnv is not null);

        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        // ── step 4: the lock (the only one), then the lookup again ──
        long head;
        await using (var h = new NpgsqlCommand("select revision from mem.ledger_head for update", conn, tx))
            head = (long)(await h.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        if (await Lookup(conn, tx, key, ct).ConfigureAwait(false) is { } hit1) { await tx.RollbackAsync(ct).ConfigureAwait(false); return Replay(hit1, digest, importEnv is not null); }
        if (expected is { } exp && exp != head)
            throw new V2Exception(409, "conflict", "stale_revision", "the memory has moved on since the expected revision",
                new JsonObject { ["head"] = head, ["expected_revision"] = exp });

        var st = new WriteState { C = conn, Tx = tx, Ct = ct, Revision = head + 1, LoggedBy = loggedBy, Today = DateOnly.FromDateTime(nowLocal) };
        st.Defs = await LoadDefs(st).ConfigureAwait(false);
        var meta = new WriteMeta { Kind = importEnv is not null ? "import" : "write" };
        Guid? importId = null;
        if (importEnv is not null) importId = await ImportEnvelope.Prepare(st, importEnv).ConfigureAwait(false);

        // ── steps 6 and 7: references, rules, gates (collected), in order ──
        var results = new JsonArray();
        foreach (var spec in specs)
        {
            var raw = spec.Evidence ?? defaultEvidence;
            var ev = await ResolveEvidence(st, raw, spec.Evidence is null ? "evidence" : spec.Path + ".evidence").ConfigureAwait(false);
            results.Add(spec switch
            {
                AssertSpec a => await ApplyAssert(st, a, ev).ConfigureAwait(false),
                CorrectSpec c => await ApplyCorrect(st, c, ev).ConfigureAwait(false),
                RetractSpec r => await ApplyRetract(st, r, ev).ConfigureAwait(false),
                MergeSpec m => await ApplyMerge(st, m, ev).ConfigureAwait(false),
                SplitSpec s => await ApplySplit(st, s, ev).ConfigureAwait(false),
                ReviewSpec rv => await ApplyReview(st, rv, ev).ConfigureAwait(false),
                AddEvidenceSpec ae => await ApplyAddEvidence(st, ae, ev).ConfigureAwait(false),
                UndoSpec u => await ApplyUndo(st, u, ev, meta, ack).ConfigureAwait(false),
                EventSpec e => await ApplyEvent(st, e, ev).ConfigureAwait(false),
                _ => throw new InvalidOperationException("unknown operation"),
            });
        }
        foreach (var d in st.Deferred) await d().ConfigureAwait(false);
        if (st.Requests.Count > 0)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return new JsonObject { ["status"] = "confirmation_required", ["revision"] = head, ["requests"] = new JsonArray(st.Requests.Select(r => (JsonNode?)r).ToArray()) };
        }
        await ComputeConflicts(st).ConfigureAwait(false);

        var response = new JsonObject
        {
            ["status"] = confirm ? "committed" : "preview", ["revision"] = confirm ? head + 1 : head, ["replayed"] = false, ["ids_final"] = confirm,
            ["results"] = results, ["conflicts"] = new JsonArray(st.Conflicts.Select(c => (JsonNode?)c).ToArray()), ["warnings"] = new JsonArray(),
        };
        if (confirm && st.Plan.IsEmpty)
        {
            // every operation found its claim already in force and no evidence was new: there is nothing to record, so no revision is spent
            response["revision"] = head;
            ((JsonArray)response["warnings"]!).Add("nothing_to_write");
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return response;
        }
        if (importId is { } iid) response["import"] = Wire.Id(Wire.Import, iid);
        if (!confirm) { await tx.RollbackAsync(ct).ConfigureAwait(false); return response; }

        // ── 4.4 step 3: the change-set first, then its children, then the head ──
        var recordedUtc = ToUtc(nowLocal);
        var sourceJson = importId is { } id2
            ? new JsonObject { ["type"] = "import", ["ref"] = "import:" + Wire.Id(Wire.Import, id2) }
            : new JsonObject { ["type"] = "chat", ["ref"] = source ?? $"chat://{loggedBy}/{Wire.Date(st.Today)}" };
        var rev = head + 1;
        await using (var cs = new NpgsqlCommand("""
            insert into mem.change_set (revision, id, recorded_at, actor, source, interface, tool, kind, idempotency_key, request_sha256, expected_revision, undo_of, summary, result)
            values (@r, @id, @at, @actor, @src, @if, @tool, @kind, @key, @sha, @exp, @undo, @sum, @res)
            """, conn, tx))
        {
            cs.Parameters.AddWithValue("r", rev);
            cs.Parameters.AddWithValue("id", Guid.NewGuid());
            cs.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = recordedUtc });
            cs.Parameters.AddWithValue("actor", importId is not null ? "import:" + tool : "operator");
            cs.Parameters.Add(new NpgsqlParameter("src", NpgsqlDbType.Jsonb) { Value = sourceJson.ToJsonString() });
            cs.Parameters.AddWithValue("if", importId is not null ? "import" : loggedBy);
            cs.Parameters.AddWithValue("tool", tool);
            cs.Parameters.AddWithValue("kind", meta.Kind);
            cs.Parameters.AddWithValue("key", key);
            cs.Parameters.AddWithValue("sha", digest);
            cs.Parameters.Add(new NpgsqlParameter("exp", NpgsqlDbType.Bigint) { Value = (object?)expected ?? DBNull.Value });
            cs.Parameters.Add(new NpgsqlParameter("undo", NpgsqlDbType.Bigint) { Value = (object?)meta.UndoOf ?? DBNull.Value });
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
        // A bulk change-set (an import) leaves the planner with the statistics of the tables as they were before it: the read functions then
        // run for tens of seconds until autovacuum catches up. Refresh them right away; a failure here never fails the committed write.
        if (ops.Count >= BulkAnalyzeThreshold)
        {
            try
            {
                await using var an = new NpgsqlCommand(
                    "analyze mem.statement, mem.review, mem.evidence, mem.evidence_state, mem.retraction, mem.entity, mem.entity_key, mem.mention, mem.source_record, mem.import, mem.event_version",
                    conn) { CommandTimeout = 120 };
                await an.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) { /* statistics only */ }
        }
        return response;
    }

    private const int BulkAnalyzeThreshold = 500;

    /// <summary>The stored answer of a committed idempotency key (marked replayed), or null when the key was never committed.</summary>
    public async Task<JsonObject?> TryReplayAsync(string key, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct).ConfigureAwait(false);
        if (await Lookup(conn, null, key, ct).ConfigureAwait(false) is not { } hit) return null;
        hit.Result["replayed"] = true;
        return hit.Result;
    }

    private static async Task<(string Sha, JsonObject Result)?> Lookup(NpgsqlConnection conn, NpgsqlTransaction? tx, string key, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("select request_sha256, result::text from mem.change_set where idempotency_key = @k", conn, tx);
        cmd.Parameters.AddWithValue("k", key);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return null;
        return (r.GetString(0), (JsonObject)JsonNode.Parse(r.GetString(1))!);
    }

    private static JsonObject Replay((string Sha, JsonObject Result) hit, string digest, bool anyBody = false)
    {
        // an import re-planned against a newer baseline is a different body under the same key: its stored answer is still the answer
        if (hit.Sha != digest && !anyBody)
            throw new V2Exception(409, "conflict", "idempotency_conflict", "the idempotency key was used for a different request");
        hit.Result["replayed"] = true;
        return hit.Result;
    }

    private static async Task<Dictionary<string, PredDef>> LoadDefs(WriteState st)
    {
        var rows = await st.Query("select name, subject_kinds, value_kinds, value_ekinds, cardinality from mem.predicate_def",
            r => new PredDef(r.GetString(0), r.IsDBNull(1) ? null : r.GetFieldValue<string[]>(1), r.GetFieldValue<string[]>(2), r.IsDBNull(3) ? null : r.GetFieldValue<string[]>(3), r.GetString(4))).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Name, StringComparer.Ordinal);
    }

    /// <summary>Europe/Zurich wall clock to UTC (the inverse of <see cref="ZurichTime.FromUtc"/>; in the repeated hour of the autumn change the summer reading wins).</summary>
    internal static DateTime ToUtc(DateTime local)
    {
        foreach (var hours in new[] { 2, 1 })
        {
            var utc = DateTime.SpecifyKind(local.AddHours(-hours), DateTimeKind.Unspecified);
            if (ZurichTime.FromUtc(utc) == local) return DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        }
        return DateTime.SpecifyKind(local.AddHours(-1), DateTimeKind.Utc);
    }
}

/// <summary>The internal import envelope (4.7), accepted only through <see cref="IMemory"/>: the import row and its source records.</summary>
internal static class ImportEnvelope
{
    private static readonly string[] Kinds = ["org_chart", "dossiers", "git_events", "calendar"];

    public static void Validate(JsonObject imp)
    {
        const string p = "import";
        Check.OnlyKeys(imp, p, "kind", "scope", "file_sha256", "observed_on", "complete", "previous_import", "meta", "records");
        var kind = Check.Str(imp, "kind", p, true, 1, 30)!;
        if (!Kinds.Contains(kind)) throw Check.Bad("invalid_field", "import.kind", "must be org_chart, dossiers, git_events or calendar");
        Check.Str(imp, "scope", p, true, 1, 400);
        Check.Str(imp, "file_sha256", p, true, 64, 64, new System.Text.RegularExpressions.Regex("^[0-9a-f]{64}$"));
        Check.Date(imp, "observed_on", p, true);
        Check.Bool(imp, "complete", p, true);
        if (imp["previous_import"] is JsonValue pv) { if (!(pv.TryGetValue<string>(out var s) && Wire.TryParse(s, Wire.Import, out _))) throw Check.Bad("invalid_field", "import.previous_import", "must be an import id or null"); }
        else if (imp["previous_import"] is not null) throw Check.Bad("invalid_field", "import.previous_import", "must be an import id or null");
        Check.Obj(imp, "meta", p);
        var recs = Check.Arr(imp, "records", p, false, 0, 200000);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (recs is not null)
            for (var i = 0; i < recs.Count; i++)
            {
                var rp = $"import.records[{i}]";
                if (recs[i] is not JsonObject r) throw Check.Bad("invalid_field", rp, "must be an object");
                Check.OnlyKeys(r, rp, "key", "path", "original");
                var k = Check.Str(r, "key", rp, true, 1, 1000)!;
                Check.Str(r, "path", rp, true, 1, 1000);
                Check.Obj(r, "original", rp, true);
                if (!seen.Add(k)) throw Check.Bad("invalid_field", rp + ".key", "a record key is used twice");
            }
    }

    public static async Task<Guid> Prepare(WriteState st, JsonObject imp)
    {
        Guid? previous = imp["previous_import"] is JsonValue pv ? Wire.Parse(pv.GetValue<string>(), Wire.Import) : null;
        if (previous is { } pid && (await st.Query("select 1 from mem.import where id = @i", r => r.GetInt32(0), ("i", pid)).ConfigureAwait(false)).Count == 0)
            throw Check.Bad("unknown_reference", "import.previous_import", "no such import");
        var observed = DateOnly.ParseExact(imp["observed_on"]!.GetValue<string>(), "yyyy-MM-dd");
        var id = Guid.NewGuid();
        st.Plan.Import = new ImportRow(id, imp["kind"]!.GetValue<string>(), imp["scope"]!.GetValue<string>(), imp["file_sha256"]!.GetValue<string>(), observed,
                                       imp["complete"]!.GetValue<bool>(), previous, (JsonObject?)imp["meta"]?.DeepClone() ?? new JsonObject());
        st.ImportObservedOn = observed;
        if (imp["records"] is JsonArray recs)
            foreach (var n in recs)
            {
                var r = (JsonObject)n!;
                var rid = Guid.NewGuid();
                var key = r["key"]!.GetValue<string>();
                st.RecordKeys[key] = rid;
                st.Plan.SourceRecords.Add(new SourceRecordRow(rid, id, key, r["path"]!.GetValue<string>(), r["original"]!.DeepClone(), Wire.Sha256(Wire.Canon(r["original"]))));
            }
        return id;
    }
}

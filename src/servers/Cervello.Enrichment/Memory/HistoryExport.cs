using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Npgsql;

namespace Cervello.Enrichment.Memory;

/// <summary>
/// History export (contract section 11): JSON Lines, one canonical object per line, in the order that loads with immediate foreign keys,
/// ending in a footer that carries the row count and the sha256 of every preceding line. One REPEATABLE READ READ ONLY transaction,
/// streamed: memory use does not grow with the history. Deterministic bytes.
/// </summary>
internal static class HistoryExport
{
    private static readonly string[][] NormVectors =
        [["Iris Valdéz", "iris valdez"], ["O'Neil-Smith", "o neil smith"], ["  Jo   MAREK ", "jo marek"]];

    // table -> (select with @r the cutoff, ordered per section 11)
    private static readonly (string Table, string Sql)[] Tables =
    [
        ("change_set", "select revision, id, recorded_at, actor, source::text, interface, tool, kind, idempotency_key, request_sha256, expected_revision, undo_of, summary::text, result::text from mem.change_set where revision <= @r order by revision"),
        ("entity", "select id, kind, created_provisional, change_set from mem.entity where change_set <= @r order by change_set, id"),
        ("entity_key", "select namespace, key, entity, change_set from mem.entity_key where change_set <= @r order by change_set, namespace collate \"C\", key collate \"C\""),
        ("mention", "select id, surface, kind_hint, context::text, change_set from mem.mention where change_set <= @r order by change_set, id"),
        ("document", "select id, kind, archive_path, change_set from mem.document where change_set <= @r order by change_set, id"),
        ("document_revision", "select id, document, sha256, bytes, change_set from mem.document_revision where change_set <= @r order by change_set, id"),
        ("import", "select id, change_set, kind, scope, file_sha256, observed_on, complete, previous_import, meta::text from mem.import where change_set <= @r order by change_set, id"),
        ("source_record", "select s.id, s.import, s.record_key, s.path, s.original::text, s.original_sha256 from mem.source_record s join mem.import i on i.id = s.import where i.change_set <= @r order by i.change_set, s.import, s.record_key collate \"C\""),
        ("event_version", "select id, event, change_set, void, kind, occurred_at, occurred_prec, title, summary, document_revision, locator::text from mem.event_version where change_set <= @r order by change_set, event"),
        ("statement", "select id, change_set, seq, subject_entity, subject_mention, predicate, polarity, value_kind, value_entity, value_literal::text, value_text, qualifiers::text, basis, certainty, corrects, vf_prec, vf_lo, vf_hi, vt_prec, vt_lo, vt_hi, wording, said_at, anchor from mem.statement where change_set <= @r order by change_set, seq"),
        ("review", "select id, statement, state, change_set, reason from mem.review where change_set <= @r order by change_set, statement"),
        ("retraction", "select id, change_set, target, whole, eff_from, eff_to, restores, reason from mem.retraction where change_set <= @r order by change_set, (restores is not null), id"),
        ("evidence", "select id, statement, review, retraction, change_set, kind, source_record, document_revision, locator::text, interface, wording, said_at, premises, rationale, ref, limitation from mem.evidence where change_set <= @r order by change_set, id"),
        ("evidence_state", "select id, evidence, state, change_set, reason from mem.evidence_state where change_set <= @r order by change_set, evidence"),
    ];

    public static async Task RunAsync(MemoryDb db, long? upto, Stream output, CancellationToken ct)
    {
        await using var tx = await db.BeginReadAsync(upto, ct).ConfigureAwait(false);
        var r = tx.Revision;
        var counts = new JsonObject();
        foreach (var (table, sql) in Tables)
        {
            var from = sql[sql.IndexOf(" from ", StringComparison.Ordinal)..];
            var where = from[..from.IndexOf(" order by", StringComparison.Ordinal)];
            await using var c = tx.Cmd("select count(*)" + where);
            c.Parameters.AddWithValue("r", r);
            counts[table] = (long)(await c.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }
        var writer = new LineWriter(output);
        var vectors = new JsonArray(NormVectors.Select(p => (JsonNode)new JsonArray(p[0], p[1])).ToArray());
        await writer.Header(CanonJson.Serialize(new JsonObject
        {
            ["t"] = "header", ["format"] = "cervello-mem-export/2", ["semantic_version"] = await SemanticVersion(tx, ct).ConfigureAwait(false),
            ["norm_rule"] = "mem.norm/1", ["norm_vectors"] = vectors, ["head"] = r, ["counts"] = counts,
        }), ct).ConfigureAwait(false);

        await using (var c = tx.Cmd("select name, subject_kinds, value_kinds, value_ekinds, cardinality from mem.predicate_def order by name collate \"C\""))
        await using (var rd = await c.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await rd.ReadAsync(ct).ConfigureAwait(false))
                await writer.Line(CanonJson.Serialize(new JsonObject
                {
                    ["t"] = "predicate_def", ["name"] = rd.GetString(0), ["subject_kinds"] = Arr(rd, 1), ["value_kinds"] = Arr(rd, 2),
                    ["value_ekinds"] = Arr(rd, 3), ["cardinality"] = rd.GetString(4),
                }), ct).ConfigureAwait(false);

        foreach (var (table, sql) in Tables)
        {
            await using var c = tx.Cmd(sql);
            c.Parameters.AddWithValue("r", r);
            await using var rd = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await rd.ReadAsync(ct).ConfigureAwait(false))
                await writer.Line(CanonJson.Serialize(Map(table, rd)), ct).ConfigureAwait(false);
        }
        await writer.Footer(ct).ConfigureAwait(false);
    }

    private static async Task<int> SemanticVersion(ReadTx tx, CancellationToken ct)
    {
        await using var c = tx.Cmd("select version from mem.semantics");
        return (int)(await c.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private static JsonNode? Arr(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : new JsonArray(((string[])r.GetValue(i)).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());

    // ── row mapping (shapes of the seed lines) ──
    private static JsonNode? S(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : JsonValue.Create(r.GetString(i));
    private static JsonNode? N(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : JsonValue.Create(Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture));
    private static JsonNode? B(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : JsonValue.Create(r.GetBoolean(i));
    private static JsonNode? Id(NpgsqlDataReader r, int i, string prefix) => r.IsDBNull(i) ? null : JsonValue.Create(Wire.Id(prefix, r.GetGuid(i)));
    private static JsonNode? D(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : JsonValue.Create(Wire.Date(r.GetFieldValue<DateOnly>(i)));
    private static JsonNode? J(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : JsonNode.Parse(r.GetString(i));

    private static JsonObject Map(string t, NpgsqlDataReader r)
    {
        var o = new JsonObject { ["t"] = t };
        switch (t)
        {
            case "change_set":
                o["revision"] = N(r, 0); o["id"] = Id(r, 1, Wire.ChangeSet);
                o["recorded_at"] = Wire.Instant(r.GetDateTime(2).ToUniversalTime()); o["actor"] = S(r, 3); o["source"] = J(r, 4); o["interface"] = S(r, 5);
                o["tool"] = S(r, 6); o["kind"] = S(r, 7); o["idempotency_key"] = S(r, 8); o["request_sha256"] = S(r, 9); o["expected_revision"] = N(r, 10);
                o["undo_of"] = N(r, 11); o["summary"] = J(r, 12); o["result"] = J(r, 13); break;
            case "entity": o["id"] = Id(r, 0, Wire.Entity); o["kind"] = S(r, 1); o["created_provisional"] = B(r, 2); o["change_set"] = N(r, 3); break;
            case "entity_key": o["namespace"] = S(r, 0); o["key"] = S(r, 1); o["entity"] = Id(r, 2, Wire.Entity); o["change_set"] = N(r, 3); break;
            case "mention": o["id"] = Id(r, 0, Wire.Mention); o["surface"] = S(r, 1); o["kind_hint"] = S(r, 2); o["context"] = J(r, 3); o["change_set"] = N(r, 4); break;
            case "document": o["id"] = Id(r, 0, Wire.Document); o["kind"] = S(r, 1); o["archive_path"] = S(r, 2); o["change_set"] = N(r, 3); break;
            case "document_revision":
                o["id"] = Id(r, 0, Wire.DocRevision); o["document"] = Id(r, 1, Wire.Document); o["sha256"] = S(r, 2); o["bytes"] = N(r, 3); o["change_set"] = N(r, 4); break;
            case "import":
                o["id"] = Id(r, 0, Wire.Import); o["change_set"] = N(r, 1); o["kind"] = S(r, 2); o["scope"] = S(r, 3); o["file_sha256"] = S(r, 4); o["observed_on"] = D(r, 5);
                o["complete"] = B(r, 6); o["previous_import"] = Id(r, 7, Wire.Import); o["meta"] = J(r, 8); break;
            case "source_record":
                o["id"] = Id(r, 0, Wire.SourceRecord); o["import"] = Id(r, 1, Wire.Import); o["record_key"] = S(r, 2); o["path"] = S(r, 3); o["original"] = J(r, 4); o["original_sha256"] = S(r, 5); break;
            case "event_version":
                o["id"] = Id(r, 0, Wire.EventVersion); o["event"] = Id(r, 1, Wire.Entity); o["change_set"] = N(r, 2); o["void"] = B(r, 3); o["kind"] = S(r, 4);
                o["occurred_local"] = r.IsDBNull(5) ? null : Wire.Local(r.GetDateTime(5)); o["occurred_prec"] = S(r, 6); o["title"] = S(r, 7); o["summary"] = S(r, 8);
                o["document_revision"] = Id(r, 9, Wire.DocRevision); o["locator"] = J(r, 10); break;
            case "statement":
                o["id"] = Id(r, 0, Wire.Statement); o["change_set"] = N(r, 1); o["seq"] = N(r, 2); o["subject_entity"] = Id(r, 3, Wire.Entity); o["subject_mention"] = Id(r, 4, Wire.Mention);
                o["predicate"] = S(r, 5); o["polarity"] = S(r, 6); o["value_kind"] = S(r, 7); o["value_entity"] = Id(r, 8, Wire.Entity); o["value_literal"] = J(r, 9); o["value_text"] = S(r, 10);
                o["qualifiers"] = J(r, 11); o["basis"] = S(r, 12); o["certainty"] = S(r, 13); o["corrects"] = Id(r, 14, Wire.Statement);
                o["vf_prec"] = S(r, 15); o["vf_lo"] = D(r, 16); o["vf_hi"] = D(r, 17); o["vt_prec"] = S(r, 18); o["vt_lo"] = D(r, 19); o["vt_hi"] = D(r, 20);
                o["wording"] = S(r, 21); o["said_at"] = D(r, 22); o["anchor"] = D(r, 23); break;
            case "review": o["id"] = Id(r, 0, Wire.Review); o["statement"] = Id(r, 1, Wire.Statement); o["state"] = S(r, 2); o["change_set"] = N(r, 3); o["reason"] = S(r, 4); break;
            case "retraction":
                o["id"] = Id(r, 0, Wire.Retraction); o["change_set"] = N(r, 1); o["target"] = Id(r, 2, Wire.Statement); o["whole"] = B(r, 3); o["eff_from"] = D(r, 4); o["eff_to"] = D(r, 5);
                o["restores"] = Id(r, 6, Wire.Retraction); o["reason"] = S(r, 7); break;
            case "evidence":
                o["id"] = Id(r, 0, Wire.Evidence); o["statement"] = Id(r, 1, Wire.Statement); o["review"] = Id(r, 2, Wire.Review); o["retraction"] = Id(r, 3, Wire.Retraction);
                o["change_set"] = N(r, 4); o["kind"] = S(r, 5); o["source_record"] = Id(r, 6, Wire.SourceRecord); o["document_revision"] = Id(r, 7, Wire.DocRevision); o["locator"] = J(r, 8);
                o["interface"] = S(r, 9); o["wording"] = S(r, 10); o["said_at"] = D(r, 11);
                o["premises"] = r.IsDBNull(12) ? null : new JsonArray(r.GetFieldValue<Guid[]>(12).Select(g => (JsonNode)JsonValue.Create(Wire.Id(Wire.Statement, g))!).ToArray());
                o["rationale"] = S(r, 13); o["ref"] = S(r, 14); o["limitation"] = S(r, 15); break;
            case "evidence_state":
                o["id"] = Id(r, 0, Wire.Evidence); o["evidence"] = Id(r, 1, Wire.Evidence); o["state"] = S(r, 2); o["change_set"] = N(r, 3); o["reason"] = S(r, 4); break;
        }
        return o;
    }

    private sealed class LineWriter(Stream output)
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _rows;

        public async Task Header(string line, CancellationToken ct) => await Emit(line, ct).ConfigureAwait(false);

        public async Task Line(string line, CancellationToken ct) { _rows++; await Emit(line, ct).ConfigureAwait(false); }

        private async Task Emit(string line, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            _hash.AppendData(bytes);
            await output.WriteAsync(bytes, ct).ConfigureAwait(false);
        }

        public async Task Footer(CancellationToken ct)
        {
            var sha = Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();
            var bytes = Encoding.UTF8.GetBytes(CanonJson.Serialize(new JsonObject { ["t"] = "footer", ["rows"] = _rows, ["sha256"] = sha }) + "\n");
            await output.WriteAsync(bytes, ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
    }
}

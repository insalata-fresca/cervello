using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Npgsql;

namespace Cervello.Enrichment.Memory;

/// <summary>
/// History import (contract section 11): loads an export stream into an EMPTY layer in one transaction, inserting in file order
/// (immediate foreign keys). Validates the footer hash and row count, gapless revisions from 1, that every reference resolves,
/// and that the pinned semantics (version, vocabulary, normalisation vectors) equal the layer's own.
/// </summary>
internal static class HistoryImport
{
    internal static readonly string[] TableOrder =
        ["change_set", "entity", "entity_key", "mention", "document", "document_revision", "import", "source_record",
         "event_version", "statement", "review", "retraction", "evidence", "evidence_state"];

    private const int MaxLine = 16 * 1024 * 1024;

    private static V2Exception BadRow(string note = "a row of the export is malformed") => V2Exception.BadRequest("bad_row", note);
    private static V2Exception BadRef() => V2Exception.BadRequest("bad_reference", "a row refers to a row that is not in the export");
    private static V2Exception BadFooter(string note = "the footer does not match the lines") => V2Exception.BadRequest("bad_footer", note);
    private static V2Exception Mismatch(string note) => new(409, "conflict", "semantics_mismatch", note);

    public static async Task<JsonObject> RunAsync(MemoryDb db, Stream input, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        var st = new State(conn, tx);
        try
        {
            long head;
            await using (var h = new NpgsqlCommand("select revision from mem.ledger_head for update", conn, tx))
                head = (long)(await h.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
            long csCount;
            await using (var h = new NpgsqlCommand("select count(*) from mem.change_set", conn, tx))
                csCount = (long)(await h.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
            if (head != 0 || csCount != 0) throw new V2Exception(409, "conflict", "not_empty", "the layer is not empty");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var lines = 0L;           // lines between header and footer
            var first = true;
            JsonObject? footer = null;
            await foreach (var raw in ReadLines(input, ct).ConfigureAwait(false))
            {
                if (footer is not null) throw BadFooter("data follows the footer");
                JsonObject row;
                try { row = (JsonNode.Parse(raw.AsSpan(0, raw.Length - 1)) as JsonObject) ?? throw BadRow(); }
                catch (System.Text.Json.JsonException) { throw BadRow(); }
                var t = Str(row, "t") ?? throw BadRow();
                if (first)
                {
                    if (t != "header") throw BadRow("the export does not start with a header");
                    await st.Header(row, ct).ConfigureAwait(false);
                    first = false;
                    hash.AppendData(raw);
                    continue;
                }
                if (t == "footer") { footer = row; continue; }
                hash.AppendData(raw);
                lines++;
                if (t == "predicate_def") st.PredicateDef(row);
                else await st.Row(t, row, ct).ConfigureAwait(false);
            }
            if (first) throw BadRow("the export is empty");
            if (footer is null) throw BadFooter("the export has no footer (truncated)");
            var sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (Num(footer, "rows") != lines || Str(footer, "sha256") != sha) throw BadFooter();
            await st.Finish(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            var counts = new JsonObject();
            foreach (var t in TableOrder) counts[t] = st.Counts.GetValueOrDefault(t);
            return new JsonObject { ["revision"] = st.LastRevision, ["counts"] = counts, ["sha256"] = sha };
        }
        catch (PostgresException ex) when (ex.SqlState == "23503") { throw BadRef(); }
        catch (PostgresException ex) when (ex.SqlState.StartsWith("23", StringComparison.Ordinal)) { throw BadRow("a row of the export violates a constraint"); }
        catch (PostgresException ex) when (ex.SqlState is "22P02" or "22007" or "22008" or "22003" or "22023" or "22001") { throw BadRow(); }
        catch (FormatException) { throw BadRow(); }
        catch (InvalidCastException) { throw BadRow(); }
    }

    // ── line reader: byte-exact lines, each INCLUDING its terminating \n; a trailing partial line is a truncated stream ──
    private static async IAsyncEnumerable<byte[]> ReadLines(Stream s, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var buf = new byte[81920];
        var acc = new MemoryStream();
        while (true)
        {
            var n = await s.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0) break;
            var start = 0;
            for (var i = 0; i < n; i++)
            {
                if (buf[i] != (byte)'\n') continue;
                acc.Write(buf, start, i - start + 1);
                start = i + 1;
                yield return acc.ToArray();
                acc.SetLength(0);
            }
            acc.Write(buf, start, n - start);
            if (acc.Length > MaxLine) throw BadRow("a line of the export is too long");
        }
        if (acc.Length > 0) throw BadFooter("the export ends in the middle of a line (truncated)");
    }

    // ── value helpers ──
    private static string? Str(JsonObject o, string k) => o.TryGetPropertyValue(k, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;
    private static string ReqStr(JsonObject o, string k) => Str(o, k) ?? throw BadRow();
    private static long Num(JsonObject o, string k) => o.TryGetPropertyValue(k, out var v) && v is JsonValue jv && jv.TryGetValue<long>(out var n) ? n : throw BadRow();
    private static long? NumOrNull(JsonObject o, string k) => o[k] is null ? null : Num(o, k);
    private static bool Bool(JsonObject o, string k) => o.TryGetPropertyValue(k, out var v) && v is JsonValue jv && jv.TryGetValue<bool>(out var b) ? b : throw BadRow();
    private static object? Json(JsonObject o, string k) => o[k] is null ? null : CanonJson.Serialize(o[k]);
    private static object JsonReq(JsonObject o, string k) => o[k] is null ? throw BadRow() : CanonJson.Serialize(o[k]);
    private static object? Date(JsonObject o, string k) => Str(o, k) is { } s ? DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
    private static object Val(object? v) => v ?? DBNull.Value;

    private sealed class State(NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        public Dictionary<string, long> Counts { get; } = [];
        public long LastRevision;
        private long _head;
        private JsonObject? _counts;
        private int _rank = -1;
        private readonly Dictionary<string, long> _lastCs = [];
        private readonly List<JsonObject> _defs = [];
        private bool _defsChecked;
        private readonly Dictionary<string, HashSet<Guid>> _ids = TableOrder.Concat(["event_version_row", "evidence_state_row"]).ToDictionary(t => t, _ => new HashSet<Guid>());

        public async Task Header(JsonObject h, CancellationToken ct)
        {
            if (Str(h, "format") != "cervello-mem-export/2") throw Mismatch("the export format is not supported");
            _head = Num(h, "head");
            _counts = h["counts"] as JsonObject ?? throw BadRow();
            int version; string normRule;
            await using (var c = new NpgsqlCommand("select version, norm_rule from mem.semantics", conn, tx))
            await using (var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                await r.ReadAsync(ct).ConfigureAwait(false);
                version = r.GetInt32(0); normRule = r.GetString(1);
            }
            if (Num(h, "semantic_version") != version) throw Mismatch("the export was written under another semantic version");
            if (Str(h, "norm_rule") is not { } nr || !normRule.StartsWith(nr, StringComparison.Ordinal)) throw Mismatch("the normalisation rule differs");
            if (h["norm_vectors"] is not JsonArray vectors) throw BadRow();
            foreach (var v in vectors)
            {
                if (v is not JsonArray pair || pair.Count != 2) throw BadRow();
                await using var c = new NpgsqlCommand("select mem.norm(@t)", conn, tx);
                c.Parameters.AddWithValue("t", pair[0]!.GetValue<string>());
                var got = await c.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
                if (got != pair[1]!.GetValue<string>()) throw Mismatch("the normalisation of names differs");
            }
        }

        public void PredicateDef(JsonObject row)
        {
            if (_rank >= 0) throw BadRow("a vocabulary row comes after data rows");
            _defs.Add(row);
        }

        private async Task CheckDefs(CancellationToken ct)
        {
            _defsChecked = true;
            var mine = new List<string>();
            await using (var c = new NpgsqlCommand("select name, subject_kinds, value_kinds, value_ekinds, cardinality from mem.predicate_def", conn, tx))
            await using (var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false))
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    mine.Add(DefKey(r.GetString(0), r.IsDBNull(1) ? null : (string[])r.GetValue(1), (string[])r.GetValue(2), r.IsDBNull(3) ? null : (string[])r.GetValue(3), r.GetString(4)));
            var theirs = _defs.Select(d => DefKey(ReqStr(d, "name"), Arr(d, "subject_kinds"), Arr(d, "value_kinds") ?? throw BadRow(), Arr(d, "value_ekinds"), ReqStr(d, "cardinality"))).ToList();
            if (!mine.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(theirs.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal))
                throw Mismatch("the predicate vocabulary differs");
        }

        private static string[]? Arr(JsonObject o, string k) => o[k] is JsonArray a ? a.Select(x => x!.GetValue<string>()).ToArray() : null;
        private static string DefKey(string n, string[]? sk, string[] vk, string[]? ve, string card) =>
            n + "|" + (sk is null ? "~" : string.Join(",", sk)) + "|" + string.Join(",", vk) + "|" + (ve is null ? "~" : string.Join(",", ve)) + "|" + card;

        public async Task Row(string t, JsonObject r, CancellationToken ct)
        {
            if (!_defsChecked) await CheckDefs(ct).ConfigureAwait(false);
            var rank = Array.IndexOf(TableOrder, t);
            if (rank < 0) throw BadRow("an unknown row type");
            if (rank < _rank) throw BadRow("rows are not in the order of the contract");
            _rank = rank;
            var cs = t == "source_record" ? (long?)null : t == "change_set" ? Num(r, "revision") : Num(r, "change_set");
            if (cs is { } c)
            {
                if (_lastCs.TryGetValue(t, out var prev) && c < prev) throw BadRow("rows are not in revision order");
                _lastCs[t] = c;
                if (t != "change_set" && (c < 1 || c > LastRevision)) throw BadRef();
            }
            Counts[t] = Counts.GetValueOrDefault(t) + 1;
            switch (t)
            {
                case "change_set": await ChangeSet(r, ct).ConfigureAwait(false); break;
                case "entity":
                    await Ins("insert into mem.entity (id, kind, created_provisional, change_set) values (@0,@1,@2,@3)", ct,
                        Id(r, "id", Wire.Entity, t), ReqStr(r, "kind"), Bool(r, "created_provisional"), Num(r, "change_set")); break;
                case "entity_key":
                    await Ins("insert into mem.entity_key (namespace, key, entity, change_set) values (@0,@1,@2,@3)", ct,
                        ReqStr(r, "namespace"), ReqStr(r, "key"), Ref(r, "entity", Wire.Entity, "entity"), Num(r, "change_set")); break;
                case "mention":
                    await Ins("insert into mem.mention (id, surface, kind_hint, context, change_set) values (@0,@1,@2,@3::jsonb,@4)", ct,
                        Id(r, "id", Wire.Mention, t), ReqStr(r, "surface"), Val(Str(r, "kind_hint")), Json(r, "context") ?? "{}", Num(r, "change_set")); break;
                case "document":
                    await Ins("insert into mem.document (id, kind, archive_path, change_set) values (@0,@1,@2,@3)", ct,
                        Id(r, "id", Wire.Document, t), ReqStr(r, "kind"), ReqStr(r, "archive_path"), Num(r, "change_set")); break;
                case "document_revision":
                    await Ins("insert into mem.document_revision (id, document, sha256, bytes, change_set) values (@0,@1,@2,@3,@4)", ct,
                        Id(r, "id", Wire.DocRevision, t), Ref(r, "document", Wire.Document, "document"), ReqStr(r, "sha256"), Val(NumOrNull(r, "bytes")), Num(r, "change_set")); break;
                case "import":
                    await Ins("insert into mem.import (id, change_set, kind, scope, file_sha256, observed_on, complete, previous_import, meta) values (@0,@1,@2,@3,@4,@5,@6,@7,@8::jsonb)", ct,
                        Id(r, "id", Wire.Import, t), Num(r, "change_set"), ReqStr(r, "kind"), ReqStr(r, "scope"), ReqStr(r, "file_sha256"), Date(r, "observed_on") ?? throw BadRow(),
                        Bool(r, "complete"), RefOpt(r, "previous_import", Wire.Import, "import"), Json(r, "meta") ?? "{}"); break;
                case "source_record":
                    await Ins("insert into mem.source_record (id, import, record_key, path, original, original_sha256) values (@0,@1,@2,@3,@4::jsonb,@5)", ct,
                        Id(r, "id", Wire.SourceRecord, t), Ref(r, "import", Wire.Import, "import"), ReqStr(r, "record_key"), ReqStr(r, "path"), JsonReq(r, "original"), ReqStr(r, "original_sha256")); break;
                case "event_version":
                    await Ins("insert into mem.event_version (id, event, change_set, void, kind, occurred_at, occurred_prec, title, summary, document_revision, locator) values (@0,@1,@2,@3,@4,@5,@6,@7,@8,@9,@10::jsonb)", ct,
                        Id(r, "id", Wire.EventVersion, "event_version_row"), Ref(r, "event", Wire.Entity, "entity"), Num(r, "change_set"), Bool(r, "void"), Val(Str(r, "kind")),
                        Val(Str(r, "occurred_local") is { } ol ? DateTime.ParseExact(ol, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) : null),
                        Val(Str(r, "occurred_prec")), Val(Str(r, "title")), Val(Str(r, "summary")), RefOpt(r, "document_revision", Wire.DocRevision, "document_revision"), Json(r, "locator")); break;
                case "statement": await Statement(r, ct).ConfigureAwait(false); break;
                case "review":
                    await Ins("insert into mem.review (id, statement, state, change_set, reason) values (@0,@1,@2,@3,@4)", ct,
                        Id(r, "id", Wire.Review, t), Ref(r, "statement", Wire.Statement, "statement"), ReqStr(r, "state"), Num(r, "change_set"), Val(Str(r, "reason"))); break;
                case "retraction":
                    await Ins("insert into mem.retraction (id, change_set, target, whole, eff_from, eff_to, restores, reason) values (@0,@1,@2,@3,@4,@5,@6,@7)", ct,
                        Id(r, "id", Wire.Retraction, t), Num(r, "change_set"), Ref(r, "target", Wire.Statement, "statement"), Bool(r, "whole"), Val(Date(r, "eff_from")), Val(Date(r, "eff_to")),
                        RefOpt(r, "restores", Wire.Retraction, "retraction"), Val(Str(r, "reason"))); break;
                case "evidence": await Evidence(r, ct).ConfigureAwait(false); break;
                case "evidence_state":
                    await Ins("insert into mem.evidence_state (id, evidence, state, change_set, reason) values (@0,@1,@2,@3,@4)", ct,
                        Id(r, "id", Wire.Evidence, "evidence_state_row"), Ref(r, "evidence", Wire.Evidence, "evidence"), ReqStr(r, "state"), Num(r, "change_set"), Val(Str(r, "reason"))); break;
            }
        }

        private async Task ChangeSet(JsonObject r, CancellationToken ct)
        {
            var rev = Num(r, "revision");
            if (rev != LastRevision + 1) throw BadRow("revisions are not gapless from 1");
            LastRevision = rev;
            var id = Wire.TryParse(Str(r, "id"), Wire.ChangeSet, out var g) ? g : throw BadRow();
            _ids["change_set"].Add(g);
            var at = DateTime.Parse(ReqStr(r, "recorded_at"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            var undo = NumOrNull(r, "undo_of");
            if (undo is { } u && (u < 1 || u >= rev)) throw BadRef();
            await Ins("insert into mem.change_set (revision, id, recorded_at, actor, source, interface, tool, kind, idempotency_key, request_sha256, expected_revision, undo_of, summary, result) " +
                      "values (@0,@1,@2,@3,@4::jsonb,@5,@6,@7,@8,@9,@10,@11,@12::jsonb,@13::jsonb)", ct,
                rev, id, at, ReqStr(r, "actor"), JsonReq(r, "source"), ReqStr(r, "interface"), ReqStr(r, "tool"), ReqStr(r, "kind"), ReqStr(r, "idempotency_key"),
                ReqStr(r, "request_sha256"), Val(NumOrNull(r, "expected_revision")), Val(undo), Json(r, "summary") ?? "{}", JsonReq(r, "result"));
        }

        private async Task Statement(JsonObject r, CancellationToken ct)
        {
            var kind = ReqStr(r, "value_kind");
            await Ins("insert into mem.statement (id, change_set, seq, subject_entity, subject_mention, predicate, polarity, value_kind, value_entity, value_literal, value_text, qualifiers, basis, certainty, corrects, " +
                      "vf_prec, vf_lo, vf_hi, vt_prec, vt_lo, vt_hi, wording, said_at, anchor) values " +
                      "(@0,@1,@2,@3,@4,@5,@6,@7,@8,@9::jsonb,@10,@11::jsonb,@12,@13,@14,@15,@16,@17,@18,@19,@20,@21,@22,@23)", ct,
                Id(r, "id", Wire.Statement, "statement"), Num(r, "change_set"), (int)Num(r, "seq"),
                RefOpt(r, "subject_entity", Wire.Entity, "entity"), RefOpt(r, "subject_mention", Wire.Mention, "mention"), ReqStr(r, "predicate"), ReqStr(r, "polarity"), kind,
                RefOpt(r, "value_entity", Wire.Entity, "entity"), r["value_literal"] is null ? null : CanonJson.Serialize(r["value_literal"]), Val(Str(r, "value_text")),
                Json(r, "qualifiers") ?? "{}", ReqStr(r, "basis"), ReqStr(r, "certainty"), RefOpt(r, "corrects", Wire.Statement, "statement"),
                ReqStr(r, "vf_prec"), Val(Date(r, "vf_lo")), Val(Date(r, "vf_hi")), ReqStr(r, "vt_prec"), Val(Date(r, "vt_lo")), Val(Date(r, "vt_hi")),
                Val(Str(r, "wording")), Val(Date(r, "said_at")), Date(r, "anchor") ?? throw BadRow());
        }

        private async Task Evidence(JsonObject r, CancellationToken ct)
        {
            Guid[]? premises = null;
            if (r["premises"] is JsonArray pa)
                premises = pa.Select(x => Wire.TryParse(x?.GetValue<string>(), Wire.Statement, out var g) && _ids["statement"].Contains(g) ? g : throw BadRef()).ToArray();
            await Ins("insert into mem.evidence (id, statement, review, retraction, change_set, kind, source_record, document_revision, locator, interface, wording, said_at, premises, rationale, ref, limitation) " +
                      "values (@0,@1,@2,@3,@4,@5,@6,@7,@8::jsonb,@9,@10,@11,@12,@13,@14,@15)", ct,
                Id(r, "id", Wire.Evidence, "evidence"), RefOpt(r, "statement", Wire.Statement, "statement"), RefOpt(r, "review", Wire.Review, "review"),
                RefOpt(r, "retraction", Wire.Retraction, "retraction"), Num(r, "change_set"), ReqStr(r, "kind"), RefOpt(r, "source_record", Wire.SourceRecord, "source_record"),
                RefOpt(r, "document_revision", Wire.DocRevision, "document_revision"), Json(r, "locator"), Val(Str(r, "interface")), Val(Str(r, "wording")), Val(Date(r, "said_at")),
                premises is null ? null : premises, Val(Str(r, "rationale")), Val(Str(r, "ref")), Val(Str(r, "limitation")));
        }

        public async Task Finish(CancellationToken ct)
        {
            if (LastRevision != _head) throw BadFooter("the header head does not match the last revision");
            if (_counts is not null)
                foreach (var t in TableOrder)
                    if ((_counts[t] is JsonValue v ? v.GetValue<long>() : 0) != Counts.GetValueOrDefault(t)) throw BadFooter("the header counts do not match the rows");
            await using var c = new NpgsqlCommand("update mem.ledger_head set revision = @r", conn, tx);
            c.Parameters.AddWithValue("r", LastRevision);
            await c.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // ── ids and references ──
        private Guid Id(JsonObject r, string key, string prefix, string table)
        {
            var g = Wire.TryParse(Str(r, key), prefix, out var x) ? x : throw BadRow();
            var set = _ids[table];
            if (!set.Add(g)) throw BadRow("a duplicate id");
            return g;
        }

        private Guid Ref(JsonObject r, string key, string prefix, string table) =>
            RefOpt(r, key, prefix, table) as Guid? ?? throw BadRow();

        private object? RefOpt(JsonObject r, string key, string prefix, string table)
        {
            var s = Str(r, key);
            if (s is null) return null;
            if (!Wire.TryParse(s, prefix, out var g)) throw BadRow();
            if (!_ids[table].Contains(g)) throw BadRef();
            return g;
        }

        private async Task Ins(string sql, CancellationToken ct, params object?[] args)
        {
            await using var c = new NpgsqlCommand(sql, conn, tx);
            for (var i = 0; i < args.Length; i++) c.Parameters.Add(new NpgsqlParameter("p" + i, args[i] ?? DBNull.Value));
            c.CommandText = System.Text.RegularExpressions.Regex.Replace(sql, @"@(\d+)", "@p$1");
            await c.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }
}

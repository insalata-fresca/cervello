using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace Cervello.Enrichment.Memory;

internal sealed record EntityRow(Guid Id, string Kind, bool Provisional);
internal sealed record EntityKeyRow(string Ns, string Key, Guid Entity);
internal sealed record MentionRow(Guid Id, string Surface, string? KindHint, JsonObject Context);
internal sealed record DocumentRow(Guid Id, string Kind, string ArchivePath);
internal sealed record DocRevRow(Guid Id, Guid Document, string Sha256);
internal sealed record ImportRow(Guid Id, string Kind, string Scope, string FileSha256, DateOnly ObservedOn, bool Complete, Guid? Previous, JsonObject Meta);
internal sealed record SourceRecordRow(Guid Id, Guid Import, string RecordKey, string Path, JsonNode Original, string OriginalSha256);
internal sealed record EventVersionRow(Guid Id, Guid Event, bool Void, string? Kind, DateTime? OccurredAt, string? Prec, string? Title, string? Summary, Guid? DocRev, JsonNode? Locator);
internal sealed record ReviewRow(Guid Id, Guid Statement, string State, string? Reason);
internal sealed record RetractionRow(Guid Id, Guid Target, bool Whole, DateOnly? From, DateOnly? To, Guid? Restores, string? Reason);
internal sealed record EvidenceRow(Guid Id, Guid? Statement, Guid? Review, Guid? Retraction, string Kind, Guid? SourceRecord, Guid? DocRev, JsonNode? Locator,
                                   string? Interface, string? Wording, DateOnly? SaidAt, Guid[]? Premises, string? Rationale, string? Ref, string? Limitation);
internal sealed record EvidenceStateRow(Guid Id, Guid Evidence, string State, string? Reason);

internal sealed class StatementRow
{
    public Guid Id; public int Seq;
    public Guid? SubjectEntity, SubjectMention;
    public string Predicate = "", Polarity = "affirmed", ValueKind = "none";
    public Guid? ValueEntity; public JsonNode? ValueLiteral; public string? ValueText;
    public JsonObject Qualifiers = new();
    public string Basis = "declared", Certainty = "firm";
    public Guid? Corrects;
    public ValidTime Valid = ValidTime.Default;
    public DateOnly Anchor;
    public string Scope => Qualifiers["scope"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
}

/// <summary>Everything one change-set writes, in memory, in insertion (dependency) order (contract 4.4 step 3).</summary>
internal sealed class Plan
{
    public List<EntityRow> Entities = new();
    public List<EntityKeyRow> EntityKeys = new();
    public List<MentionRow> Mentions = new();
    public List<DocumentRow> Documents = new();
    public List<DocRevRow> DocRevs = new();
    public ImportRow? Import;
    public List<SourceRecordRow> SourceRecords = new();
    public List<EventVersionRow> EventVersions = new();
    public List<StatementRow> Statements = new();
    public List<ReviewRow> Reviews = new();
    public List<RetractionRow> Retractions = new();
    public List<EvidenceRow> Evidence = new();
    public List<EvidenceStateRow> EvidenceStates = new();

    public bool IsEmpty => Entities.Count + EntityKeys.Count + Mentions.Count + Documents.Count + DocRevs.Count + SourceRecords.Count + EventVersions.Count + Statements.Count
                           + Reviews.Count + Retractions.Count + Evidence.Count + EvidenceStates.Count == 0 && Import is null;

    public JsonObject Counts() => new()
    {
        ["entity"] = Entities.Count, ["entity_key"] = EntityKeys.Count, ["mention"] = Mentions.Count, ["document"] = Documents.Count,
        ["document_revision"] = DocRevs.Count, ["import"] = Import is null ? 0 : 1, ["source_record"] = SourceRecords.Count,
        ["event_version"] = EventVersions.Count, ["statement"] = Statements.Count, ["review"] = Reviews.Count,
        ["retraction"] = Retractions.Count, ["evidence"] = Evidence.Count, ["evidence_state"] = EvidenceStates.Count,
    };
}

/// <summary>Inserts a <see cref="Plan"/> in dependency order inside the writer's transaction.</summary>
internal static class PlanWriter
{
    public static async Task InsertAsync(NpgsqlConnection c, NpgsqlTransaction tx, Plan p, long rev, CancellationToken ct)
    {
        var batch = new Batcher(c, tx);
        foreach (var e in p.Entities)
            await batch.AddAsync("insert into mem.entity (id, kind, created_provisional, change_set) values (@id, @k, @p, @cs)",
                ("id", e.Id), ("k", e.Kind), ("p", e.Provisional), ("cs", rev));
        foreach (var k in p.EntityKeys)
            await batch.AddAsync("insert into mem.entity_key (namespace, key, entity, change_set) values (@n, @k, @e, @cs)",
                ("n", k.Ns), ("k", k.Key), ("e", k.Entity), ("cs", rev));
        foreach (var m in p.Mentions)
            await batch.AddAsync("insert into mem.mention (id, surface, kind_hint, context, change_set) values (@id, @s, @h, @c, @cs)",
                ("id", m.Id), ("s", m.Surface), ("h", m.KindHint), ("c", Json(m.Context)), ("cs", rev));
        foreach (var d in p.Documents)
            await batch.AddAsync("insert into mem.document (id, kind, archive_path, change_set) values (@id, @k, @a, @cs)",
                ("id", d.Id), ("k", d.Kind), ("a", d.ArchivePath), ("cs", rev));
        foreach (var d in p.DocRevs)
            await batch.AddAsync("insert into mem.document_revision (id, document, sha256, change_set) values (@id, @d, @s, @cs)",
                ("id", d.Id), ("d", d.Document), ("s", d.Sha256), ("cs", rev));
        if (p.Import is { } i)
            await batch.AddAsync("insert into mem.import (id, change_set, kind, scope, file_sha256, observed_on, complete, previous_import, meta) values (@id, @cs, @k, @s, @f, @o, @c, @p, @m)",
                ("id", i.Id), ("cs", rev), ("k", i.Kind), ("s", i.Scope), ("f", i.FileSha256), ("o", i.ObservedOn), ("c", i.Complete), ("p", i.Previous), ("m", Json(i.Meta)));
        foreach (var r in p.SourceRecords)
            await batch.AddAsync("insert into mem.source_record (id, import, record_key, path, original, original_sha256) values (@id, @i, @k, @p, @o, @h)",
                ("id", r.Id), ("i", r.Import), ("k", r.RecordKey), ("p", r.Path), ("o", Json(r.Original)), ("h", r.OriginalSha256));
        foreach (var v in p.EventVersions)
            await batch.AddAsync("insert into mem.event_version (id, event, change_set, void, kind, occurred_at, occurred_prec, title, summary, document_revision, locator) values (@id, @e, @cs, @v, @k, @a, @pr, @t, @s, @d, @l)",
                ("id", v.Id), ("e", v.Event), ("cs", rev), ("v", v.Void), ("k", v.Kind), ("a", v.OccurredAt), ("pr", v.Prec), ("t", v.Title), ("s", v.Summary), ("d", v.DocRev), ("l", Json(v.Locator)));
        foreach (var s in p.Statements)
            await batch.AddAsync("""
                insert into mem.statement (id, change_set, seq, subject_entity, subject_mention, predicate, polarity, value_kind, value_entity, value_literal, value_text,
                  qualifiers, basis, certainty, corrects, vf_prec, vf_lo, vf_hi, vt_prec, vt_lo, vt_hi, wording, said_at, anchor)
                values (@id, @cs, @seq, @se, @sm, @p, @pol, @vk, @ve, @vl, @vt, @q, @b, @c, @co, @fp, @fl, @fh, @tp, @tl, @th, @w, @sa, @an)
                """,
                ("id", s.Id), ("cs", rev), ("seq", s.Seq), ("se", s.SubjectEntity), ("sm", s.SubjectMention), ("p", s.Predicate), ("pol", s.Polarity), ("vk", s.ValueKind),
                ("ve", s.ValueEntity), ("vl", Json(s.ValueLiteral)), ("vt", s.ValueText), ("q", Json(s.Qualifiers)), ("b", s.Basis), ("c", s.Certainty), ("co", s.Corrects),
                ("fp", s.Valid.From.Prec), ("fl", s.Valid.From.Lo), ("fh", s.Valid.From.Hi), ("tp", s.Valid.To.Prec), ("tl", s.Valid.To.Lo), ("th", s.Valid.To.Hi),
                ("w", s.Valid.Wording), ("sa", s.Valid.SaidAt), ("an", s.Anchor));
        foreach (var r in p.Reviews)
            await batch.AddAsync("insert into mem.review (id, statement, state, change_set, reason) values (@id, @s, @st, @cs, @r)",
                ("id", r.Id), ("s", r.Statement), ("st", r.State), ("cs", rev), ("r", r.Reason));
        foreach (var r in p.Retractions.OrderBy(x => x.Restores is not null))
            await batch.AddAsync("insert into mem.retraction (id, change_set, target, whole, eff_from, eff_to, restores, reason) values (@id, @cs, @t, @w, @f, @e, @r, @re)",
                ("id", r.Id), ("cs", rev), ("t", r.Target), ("w", r.Whole), ("f", r.From), ("e", r.To), ("r", r.Restores), ("re", r.Reason));
        foreach (var e in p.Evidence)
            await batch.AddAsync("""
                insert into mem.evidence (id, statement, review, retraction, change_set, kind, source_record, document_revision, locator, interface, wording, said_at, premises, rationale, ref, limitation)
                values (@id, @s, @rv, @rt, @cs, @k, @sr, @dr, @l, @i, @w, @sa, @pr, @ra, @rf, @li)
                """,
                ("id", e.Id), ("s", e.Statement), ("rv", e.Review), ("rt", e.Retraction), ("cs", rev), ("k", e.Kind), ("sr", e.SourceRecord), ("dr", e.DocRev), ("l", Json(e.Locator)),
                ("i", e.Interface), ("w", e.Wording), ("sa", e.SaidAt), ("pr", e.Premises), ("ra", e.Rationale), ("rf", e.Ref), ("li", e.Limitation));
        foreach (var e in p.EvidenceStates)
            await batch.AddAsync("insert into mem.evidence_state (id, evidence, state, change_set, reason) values (@id, @e, @s, @cs, @r)",
                ("id", e.Id), ("e", e.Evidence), ("s", e.State), ("cs", rev), ("r", e.Reason));
        await batch.FlushAsync(ct).ConfigureAwait(false);
    }

    private static JsonJsonb? Json(JsonNode? n) => n is null ? null : new JsonJsonb(n.ToJsonString());

    private sealed record JsonJsonb(string Text);

    /// <summary>Rows are sent in pipelined batches (one round trip per ~1000 rows) in the order they were added, inside the writer's transaction.</summary>
    private sealed class Batcher(NpgsqlConnection c, NpgsqlTransaction tx)
    {
        private NpgsqlBatch _b = new(c, tx);

        public async Task AddAsync(string sql, params (string, object?)[] args)
        {
            var cmd = new NpgsqlBatchCommand(sql);
            foreach (var (k, v) in args)
            {
                switch (v)
                {
                    case null: cmd.Parameters.Add(new NpgsqlParameter(k, DBNull.Value)); break;
                    case JsonJsonb j: cmd.Parameters.Add(new NpgsqlParameter(k, NpgsqlDbType.Jsonb) { Value = j.Text }); break;
                    default: cmd.Parameters.AddWithValue(k, v); break;
                }
            }
            _b.BatchCommands.Add(cmd);
            if (_b.BatchCommands.Count >= 1000) await FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }

        public async Task FlushAsync(CancellationToken ct)
        {
            if (_b.BatchCommands.Count == 0) return;
            await _b.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            _b = new NpgsqlBatch(c, tx);
        }
    }
}

using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Npgsql;
using NpgsqlTypes;

namespace Cervello.Enrichment.Memory;

internal sealed record PredDef(string Name, string[]? SubjectKinds, string[] ValueKinds, string[]? ValueEKinds, string Cardinality);
internal enum RefType { Entity, Mention, Statement }
internal sealed record Ref(RefType Type, Guid Id, string? Kind = null);
internal sealed record SInfo(Guid Id, Guid? SubjectEntity, Guid? SubjectMention, string Predicate, string Polarity, string ValueKind, Guid? ValueEntity,
                             string? ValueText, string? ValueLiteral, string Scope, string Basis, string Certainty, long ChangeSet, ValidTime Valid, DateOnly Anchor, Guid? Corrects);

/// <summary>
/// The state of ONE remember call inside the writer's transaction: the plan being built, the lookups against the ledger (the plan
/// first, then the database, which the head lock keeps stable) and the confirmation requests collected so far (contract 4.4, 4.5).
/// </summary>
internal sealed class WriteState
{
    public required NpgsqlConnection C { get; init; }
    public required NpgsqlTransaction Tx { get; init; }
    public required CancellationToken Ct { get; init; }
    public required long Revision { get; init; }
    public required string LoggedBy { get; init; }
    public required DateOnly Today { get; init; }
    public Plan Plan { get; } = new();
    public Dictionary<string, PredDef> Defs { get; set; } = new();
    public Dictionary<string, Ref> Refs { get; } = new();
    public Dictionary<string, Guid> RecordKeys { get; } = new();
    public List<JsonObject> Requests { get; } = new();
    public DateOnly? ImportObservedOn { get; set; }
    public bool HasImport => Plan.Import is not null;
    public int NextSeq;
    public List<JsonObject> Conflicts { get; } = new();
    public List<Func<Task>> Deferred { get; } = new();

    private readonly Dictionary<Guid, string> _kinds = new();
    // indexes over the plan, so a batch of thousands of operations stays linear
    internal Dictionary<Guid, StatementRow> PlanById { get; } = new();
    internal Dictionary<(Guid?, Guid?, string), List<StatementRow>> PlanBySubject { get; } = new();
    private readonly Dictionary<Guid, string> _planReview = new();
    internal HashSet<Guid> NewEntityIds { get; } = new();

    internal IEnumerable<StatementRow> PlanFor(Guid? entity, Guid? mention, string predicate) =>
        PlanBySubject.TryGetValue((entity, mention, predicate), out var l) ? l : Enumerable.Empty<StatementRow>();

    // ── plumbing ──────────────────────────────────────────────────────────────────────────
    public NpgsqlCommand Cmd(string sql, params (string, object?)[] args)
    {
        var c = new NpgsqlCommand(sql, C, Tx);
        foreach (var (k, v) in args)
        {
            if (v is null) c.Parameters.Add(new NpgsqlParameter(k, DBNull.Value));
            else c.Parameters.AddWithValue(k, v);
        }
        return c;
    }

    public async Task<List<T>> Query<T>(string sql, Func<NpgsqlDataReader, T> map, params (string, object?)[] args)
    {
        await using var cmd = Cmd(sql, args);
        await using var r = await cmd.ExecuteReaderAsync(Ct).ConfigureAwait(false);
        var list = new List<T>();
        while (await r.ReadAsync(Ct).ConfigureAwait(false)) list.Add(map(r));
        return list;
    }

    public async Task<T?> One<T>(string sql, Func<NpgsqlDataReader, T> map, params (string, object?)[] args)
    {
        var l = await Query(sql, map, args).ConfigureAwait(false);
        return l.Count == 0 ? default : l[0];
    }

    // ── entities and mentions ─────────────────────────────────────────────────────────────
    public async Task<string?> EntityKind(Guid id)
    {
        if (_kinds.TryGetValue(id, out var k)) return k;
        var p = Plan.Entities.FirstOrDefault(e => e.Id == id);
        if (p is not null) return _kinds[id] = p.Kind;
        var kind = await One("select kind from mem.entity where id = @i", r => r.GetString(0), ("i", id)).ConfigureAwait(false);
        if (kind is not null) _kinds[id] = kind;
        return kind;
    }

    public async Task<bool> MentionExists(Guid id) =>
        Plan.Mentions.Any(m => m.Id == id) || (await Query("select 1 from mem.mention where id = @i", r => r.GetInt32(0), ("i", id)).ConfigureAwait(false)).Count > 0;

    public async Task<Guid?> EntityByKey(string ns, string key)
    {
        var p = Plan.EntityKeys.FirstOrDefault(k => k.Ns == ns && k.Key == key);
        if (p is not null) return p.Entity;
        var rows = await Query("select entity from mem.entity_key where namespace = @n and key = @k", r => r.GetGuid(0), ("n", ns), ("k", key)).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    public Guid NewEntity(string kind, bool provisional)
    {
        var e = new EntityRow(Guid.NewGuid(), kind, provisional);
        Plan.Entities.Add(e);
        _kinds[e.Id] = kind;
        NewEntityIds.Add(e.Id);
        return e.Id;
    }

    // ── statements ────────────────────────────────────────────────────────────────────────
    public async Task<SInfo?> Statement(Guid id)
    {
        PlanById.TryGetValue(id, out var p);
        if (p is not null)
            return new SInfo(p.Id, p.SubjectEntity, p.SubjectMention, p.Predicate, p.Polarity, p.ValueKind, p.ValueEntity, p.ValueText, p.ValueLiteral?.ToJsonString(), p.Scope,
                             p.Basis, p.Certainty, Revision, p.Valid, p.Anchor, p.Corrects);
        return await One("select " + StatementColumns + " from mem.statement where id = @i", ReadStatement, ("i", id)).ConfigureAwait(false);
    }

    public const string StatementColumns = "id, subject_entity, subject_mention, predicate, polarity, value_kind, value_entity, value_text, value_literal::text, scope_key, basis, certainty, change_set, " +
                                           "vf_prec, vf_lo, vf_hi, vt_prec, vt_lo, vt_hi, wording, said_at, anchor, corrects";

    public static SInfo ReadStatement(NpgsqlDataReader r)
    {
        DateOnly? D(int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateOnly>(i);
        Guid? G(int i) => r.IsDBNull(i) ? null : r.GetGuid(i);
        var valid = new ValidTime(new TimeSide(r.GetString(13), D(14), D(15)), new TimeSide(r.GetString(16), D(17), D(18)),
                                  r.IsDBNull(19) ? null : r.GetString(19), D(20));
        return new SInfo(r.GetGuid(0), G(1), G(2), r.GetString(3), r.GetString(4), r.GetString(5), G(6), r.IsDBNull(7) ? null : r.GetString(7),
                         r.IsDBNull(8) ? null : r.GetString(8), r.GetString(9), r.GetString(10), r.GetString(11), r.GetInt64(12), valid, r.GetFieldValue<DateOnly>(21), G(22));
    }

    /// <summary>The latest review state of a statement (the plan's last row for it, else the ledger's), 'proposed' when it has none.</summary>
    public async Task<string> LatestReview(Guid statement)
    {
        if (_planReview.TryGetValue(statement, out var ps)) return ps;
        if (PlanById.ContainsKey(statement)) return "proposed";
        return await One("select state from mem.review where statement = @s order by change_set desc limit 1", r => r.GetString(0), ("s", statement)).ConfigureAwait(false) ?? "proposed";
    }

    /// <summary>The days a statement is retracted on at the head of the ledger plus this batch: originals minus what restoring rows lifted.</summary>
    public async Task<RangeSet> RetractionEffect(Guid target)
    {
        if (PlanById.ContainsKey(target)) return Effect(Plan.Retractions.Where(x => x.Target == target));      // born in this batch: nothing in the ledger yet
        var rows = (await Query("select id, whole, eff_from, eff_to, restores from mem.retraction where target = @t",
            r => new RetractionRow(r.GetGuid(0), target, r.GetBoolean(1), r.IsDBNull(2) ? null : r.GetFieldValue<DateOnly>(2), r.IsDBNull(3) ? null : r.GetFieldValue<DateOnly>(3),
                                   r.IsDBNull(4) ? null : r.GetGuid(4), null), ("t", target)).ConfigureAwait(false)).ToList();
        rows.AddRange(Plan.Retractions.Where(x => x.Target == target));
        return Effect(rows);
    }

    public static RangeSet Effect(IEnumerable<RetractionRow> rows)
    {
        var list = rows.ToList();
        var eff = new RangeSet();
        foreach (var o in list.Where(x => x.Restores is null))
        {
            var one = o.Whole ? RangeSet.Whole() : RangeSet.Of(o.From, o.To);
            foreach (var q in list.Where(x => x.Restores == o.Id))
                one = one.Subtract(q.Whole ? RangeSet.Whole() : RangeSet.Of(q.From, q.To));
            eff.AddAll(one);
        }
        return eff;
    }

    public StatementRow AddStatement(StatementRow s)
    {
        s.Id = Guid.NewGuid();
        s.Seq = NextSeq++;
        Plan.Statements.Add(s);
        PlanById[s.Id] = s;
        var k = (s.SubjectEntity, s.SubjectMention, s.Predicate);
        if (!PlanBySubject.TryGetValue(k, out var l)) PlanBySubject[k] = l = new();
        l.Add(s);
        return s;
    }

    public ReviewRow AddReview(Guid statement, string state, string? reason = null)
    {
        var r = new ReviewRow(Guid.NewGuid(), statement, state, reason);
        Plan.Reviews.Add(r);
        _planReview[statement] = state;
        return r;
    }

    public void AddEvidence(IEnumerable<EvSpec> specs, Guid? statement, Guid? review, Guid? retraction)
    {
        foreach (var e in specs)
            Plan.Evidence.Add(new EvidenceRow(Guid.NewGuid(), statement, review, retraction, e.Kind, e.SourceRecord, e.DocRev, e.Locator,
                e.Kind == "operator_statement" ? LoggedBy : null, e.Wording, e.SaidAt, e.Premises, e.Rationale, e.Ref, e.Limitation));
    }

    // ── confirmation requests (4.5) ───────────────────────────────────────────────────────
    public void Ask(int opIndex, string code, string needs, string question, IEnumerable<string>? entities, JsonObject? extra = null)
    {
        var o = new JsonObject
        {
            ["op_index"] = opIndex, ["code"] = code, ["needs"] = needs,
        };
        if (extra is not null) foreach (var kv in extra.ToList()) { extra.Remove(kv.Key); o[kv.Key] = kv.Value; }
        o["question"] = question;
        if (entities is not null) o["entities"] = new JsonArray(entities.Select(e => (JsonNode?)JsonValue.Create(e)).ToArray());
        Requests.Add(o);
    }

    /// <summary>Display text for the questions: the display name of an entity (earliest accepted name), else its id.</summary>
    public async Task<string> Describe(Guid entity)
    {
        var plan = Plan.Statements.Where(s => s.SubjectEntity == entity && s.Predicate == "name" && s.ValueText is not null).Select(s => (s.ValueText, s.Scope)).FirstOrDefault();
        (string? name, string? scope) row = plan.ValueText is null ? (null, null) : (plan.ValueText, plan.Scope);
        if (row.name is null)
        {
            var db = await Query("select value_text, scope_key from mem.statement where subject_entity = @e and predicate = 'name' and value_kind = 'text' order by change_set, id limit 1",
                r => (r.GetString(0), r.GetString(1)), ("e", entity)).ConfigureAwait(false);
            row = db.Count == 0 ? (null, null) : (db[0].Item1, db[0].Item2);
        }
        var id = Wire.Id(Wire.Entity, entity);
        if (row.name is null) return id;
        var chart = row.scope is { } sc && sc.StartsWith("chart:", StringComparison.Ordinal) ? ", chart " + sc[6..].Split('/')[0] : "";
        return $"{id} ({row.name}{chart})";
    }
}

/// <summary>One evidence entry resolved against the ledger (documents upserted, premises and record keys checked), ready to be attached.</summary>
internal sealed record EvSpec(string Kind, Guid? SourceRecord, Guid? DocRev, JsonNode? Locator, string? Wording, DateOnly? SaidAt, Guid[]? Premises, string? Rationale, string? Ref, string? Limitation);

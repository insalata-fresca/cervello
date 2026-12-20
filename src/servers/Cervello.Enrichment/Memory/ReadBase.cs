using System.Buffers.Binary;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Npgsql;
using NpgsqlTypes;

namespace Cervello.Enrichment.Memory;

/// <summary>
/// One statement as the readers see it at one revision R (mem.statement_state): everything that does NOT depend on the question date.
/// Immutable after the load: the verdict, the retraction at a date and the opposition live in the per-date <see cref="ReadModel"/>, never here,
/// because one instance is shared by every request that reads revision R.
/// </summary>
internal sealed class Stmt
{
    public Guid Id; public long ChangeSet; public int Seq;
    public Guid? Subject, SubjectCanon, SubjectMention;
    public string Predicate = "", Polarity = "", ValueKind = "";
    public Guid? ValueEntity, ValueCanon;
    public string? ValueLiteral, ValueText;
    public JsonObject Qualifiers = new();
    public string Scope = "", Basis = "", Certainty = "", Review = "";
    public Guid? Corrects;
    public List<(DateOnly? From, DateOnly? To)> Retracted = new();
    public bool Whole;
    public string VfPrec = "", VtPrec = "";
    public DateOnly? VfLo, VfHi, VtLo, VtHi, SaidAt;
    public string? Wording;
    public DateOnly Anchor;
    public DateOnly[] Obs = [];

    // derived once at load, from the fields above only
    /// <summary>Position in <see cref="ReadBase.Stmts"/>: the index of the per-date arrays of a <see cref="ReadModel"/>.</summary>
    public int Index;
    /// <summary>Statements about the same subject, predicate, scope and value (jsonb equality for a literal) share an id: the key of an opposition.</summary>
    public int ClaimId;
    /// <summary>The identity of the value as the conflict test of mem.resolved_at sees it (kind, canonical id, text, literal text).</summary>
    public string Sig = "";
    /// <summary>The id as PostgreSQL orders a uuid: the 16 bytes, big endian (not the .NET field order).</summary>
    public ulong IdHi, IdLo;
    public int CertRank;
    /// <summary>Statements with the same valid-time columns, anchor and observation dates share an id: their verdict is the same for every question date.</summary>
    public int TimeId;
    /// <summary>The claim slot of mem.resolved_at (canonical subject, predicate, scope) among the statements that can appear in it; -1 for the others.</summary>
    public int SlotId = -1;

    /// <summary>The identity the statement belongs to for reading: canonical entity, else the (unprojected) mention.</summary>
    public Guid? Owner => SubjectCanon ?? SubjectMention;
    public string SubjectWire => SubjectMention is { } m ? Wire.Id(Wire.Mention, m) : Wire.Id(Wire.Entity, Subject!.Value);

    public bool RetractedOn(DateOnly d)
    {
        foreach (var r in Retracted) if ((r.From is null || r.From <= d) && (r.To is null || d < r.To)) return true;
        return false;
    }

    public string ValueKey() => ValueKind switch
    {
        "entity" => "entity:" + ValueCanon,
        "text" => "text:" + ValueText,
        "literal" => "literal:" + ValueLiteral,
        _ => ValueKind,
    };

    public JsonObject ValueJson(bool canonical = false) => ValueKind switch
    {
        "entity" => new JsonObject { ["entity"] = Wire.Id(Wire.Entity, (canonical ? ValueCanon : ValueEntity)!.Value) },
        "text" => new JsonObject { ["text"] = ValueText },
        "literal" => new JsonObject { ["literal"] = JsonNode.Parse(ValueLiteral!) },
        "unknown" => new JsonObject { ["unknown"] = true },
        _ => new JsonObject { ["none"] = true },
    };
}

internal sealed record EntityInfo(Guid Id, string Kind, bool Provisional, long ChangeSet);
internal sealed record MentionInfo(Guid Id, string Surface, string? KindHint, long ChangeSet);
internal sealed record EventInfo(Guid Id, long ChangeSet, string? Kind, DateTime? OccurredAt, string Prec, DateOnly? OccurredOn, string Title, string? Summary,
                                 DateOnly? WinFrom, DateOnly? WinTo);
internal sealed record ResolvedRow(Guid Statement, Guid SubjectCanon, string Predicate, string Scope, string ValueKind, Guid? ValueCanon, string? ValueLiteral,
                                   string? ValueText, string Certainty, string Class, string Reason, int Rank, bool IsTop, bool Conflict);

/// <summary>
/// Everything a reader needs at one revision that does not depend on the question date, loaded with a handful of set-based queries: statements,
/// entities, mentions, identity closure, predicate cardinalities and events. Built once per revision, cached, never mutated after loading.
/// </summary>
internal sealed class ReadBase
{
    public long Revision { get; private init; }
    public IReadOnlyList<Stmt> Stmts => _stmts;
    public IReadOnlyDictionary<Guid, Stmt> ById => _byId;
    public IReadOnlyDictionary<Guid, EntityInfo> Entities => _entities;
    public IReadOnlyDictionary<Guid, MentionInfo> Mentions => _mentions;
    public IReadOnlyDictionary<Guid, Guid> Canon => _canon;                       // entity -> canonical (only entities in a non-trivial closure)
    public IReadOnlyDictionary<Guid, List<Guid>> Members => _members;             // canonical -> members, ordered (change_set, id)
    public IReadOnlyDictionary<Guid, Guid> MentionProj => _mentionProj;
    public IReadOnlyDictionary<string, string> Cardinality => _cardinality;       // core predicate -> single | multi
    public IReadOnlyDictionary<Guid, EventInfo> Events => _events;
    public ILookup<Guid, Stmt> ByOwner { get; private set; } = null!;
    public int ClaimCount { get; private set; }
    /// <summary>One statement per distinct time signature (see <see cref="Stmt.TimeId"/>): the verdict of a date is computed once for each.</summary>
    public IReadOnlyList<Stmt> TimeReps => _timeReps;
    /// <summary>The statements mem.resolved_at can ever return (core predicate, accepted, affirmed, canonical subject), ordered by slot and then by rank inside the slot, apart from the possible-last rule.</summary>
    public IReadOnlyList<Stmt> Resolvable => _resolvable;
    /// <summary>Statements with a retracted range.</summary>
    public IReadOnlyList<Stmt> RetractedStmts => _retractedStmts;
    /// <summary>Accepted negated last_seen statements: they oppose the carried tail of the same claim.</summary>
    public IReadOnlyList<Stmt> Negations => _negations;
    /// <summary>The statements of each claim that has a negation (the only claims an opposition can touch).</summary>
    public IReadOnlyDictionary<int, Stmt[]> ClaimsWithNegation => _claimsWithNegation;

    private Stmt[] _timeReps = [], _resolvable = [], _retractedStmts = [], _negations = [];
    private Dictionary<int, Stmt[]> _claimsWithNegation = new();

    private readonly List<Stmt> _stmts = new();
    private readonly Dictionary<Guid, Stmt> _byId = new();
    private readonly Dictionary<Guid, EntityInfo> _entities = new();
    private readonly Dictionary<Guid, MentionInfo> _mentions = new();
    private readonly Dictionary<Guid, Guid> _canon = new();
    private readonly Dictionary<Guid, List<Guid>> _members = new();
    private readonly Dictionary<Guid, Guid> _mentionProj = new();
    private readonly Dictionary<string, string> _cardinality = new();
    private readonly Dictionary<Guid, EventInfo> _events = new();
    private Dictionary<Guid, List<Stmt>> _names = new();

    public Guid CanonOf(Guid entity) => _canon.TryGetValue(entity, out var c) ? c : entity;
    public bool IsCore(string predicate) => _cardinality.ContainsKey(predicate);
    public bool Authoritative(Stmt s) => IsCore(s.Predicate) && s.Predicate != "note" && s.Review == "accepted";
    public IReadOnlyList<Guid> MembersOf(Guid canonical) => _members.TryGetValue(canonical, out var l) ? l : [canonical];
    public IReadOnlyList<Stmt> NamesOf(Guid entity) => _names.TryGetValue(entity, out var l) ? l : [];

    /// <summary>The base of the reader's revision, from the cache of the database when it is there.</summary>
    public static async Task<ReadBase> GetAsync(ReadTx tx, CancellationToken ct)
    {
        if (tx.Caches is { } caches && caches.Bases.TryGet(tx.Revision, out var hit)) return hit;
        var b = await LoadAsync(tx, ct).ConfigureAwait(false);
        tx.Caches?.Bases.Set(tx.Revision, b);
        return b;
    }

    private static async Task<ReadBase> LoadAsync(ReadTx tx, CancellationToken ct)
    {
        var m = new ReadBase { Revision = tx.Revision };
        void P(NpgsqlCommand c) => c.Parameters.AddWithValue("r", tx.Revision);

        await using (var c = tx.Cmd("select name, cardinality from mem.predicate_def"))
        await using (var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await r.ReadAsync(ct).ConfigureAwait(false)) m._cardinality[r.GetString(0)] = r.GetString(1);

        await using (var c = tx.Cmd("select id, kind, created_provisional, change_set from mem.entity where change_set <= @r"))
        {
            P(c);
            await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) m._entities[r.GetGuid(0)] = new EntityInfo(r.GetGuid(0), r.GetString(1), r.GetBoolean(2), r.GetInt64(3));
        }
        await using (var c = tx.Cmd("select id, surface, kind_hint, change_set from mem.mention where change_set <= @r"))
        {
            P(c);
            await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) m._mentions[r.GetGuid(0)] = new MentionInfo(r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt64(3));
        }
        await using (var c = tx.Cmd("select entity, canonical from mem.identity_closure(@r)"))
        {
            P(c);
            await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) m._canon[r.GetGuid(0)] = r.GetGuid(1);
        }
        foreach (var g in m._canon.GroupBy(kv => kv.Value))
            m._members[g.Key] = g.Select(kv => kv.Key).OrderBy(e => m._entities[e].ChangeSet).ThenBy(e => e).ToList();
        await using (var c = tx.Cmd("select mention, canonical from mem.mention_projection(@r)"))
        {
            P(c);
            await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) m._mentionProj[r.GetGuid(0)] = r.GetGuid(1);
        }

        await using (var c = tx.Cmd("""
            select s.id, s.change_set, s.seq, s.subject, s.subject_canonical, s.subject_mention, s.predicate, s.polarity,
                   s.value_kind, s.value_entity, s.value_canonical, s.value_literal::text, s.value_text, s.qualifiers::text,
                   s.scope_key, s.basis, s.certainty, s.corrects, s.review,
                   s.retracted,
                   s.whole_retracted, s.vf_prec, s.vf_lo, s.vf_hi, s.vt_prec, s.vt_lo, s.vt_hi, s.wording, s.said_at, s.anchor, s.obs
              from mem.statement_state(@r) s
            """))
        {
            P(c);
            await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var qualifierCache = new Dictionary<string, JsonObject>(StringComparer.Ordinal);       // few distinct qualifier texts; shared, read-only
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var s = new Stmt
                {
                    Id = r.GetGuid(0), ChangeSet = r.GetInt64(1), Seq = r.GetInt32(2),
                    Subject = G(r, 3), SubjectCanon = G(r, 4), SubjectMention = G(r, 5),
                    Predicate = r.GetString(6), Polarity = r.GetString(7), ValueKind = r.GetString(8),
                    ValueEntity = G(r, 9), ValueCanon = G(r, 10), ValueLiteral = S(r, 11), ValueText = S(r, 12),
                    Qualifiers = Qualifiers(qualifierCache, r.GetString(13)),
                    Scope = r.GetString(14), Basis = r.GetString(15), Certainty = r.GetString(16), Corrects = G(r, 17), Review = r.GetString(18),
                    Whole = r.GetBoolean(20), VfPrec = r.GetString(21), VfLo = D(r, 22), VfHi = D(r, 23), VtPrec = r.GetString(24),
                    VtLo = D(r, 25), VtHi = D(r, 26), Wording = S(r, 27), SaidAt = D(r, 28), Anchor = r.GetFieldValue<DateOnly>(29),
                    Obs = r.IsDBNull(30) ? [] : r.GetFieldValue<DateOnly[]>(30),
                };
                if (!r.IsDBNull(19))                                           // the retracted multirange: half-open ranges, an infinite side is null
                    foreach (var range in r.GetFieldValue<NpgsqlRange<DateOnly>[]>(19))
                        s.Retracted.Add((range.LowerBoundInfinite ? null : range.LowerBound, range.UpperBoundInfinite ? null : range.UpperBound));
                m._stmts.Add(s);
                m._byId[s.Id] = s;
            }
        }
        m._stmts.Sort((a, b) => a.ChangeSet != b.ChangeSet ? a.ChangeSet.CompareTo(b.ChangeSet) : a.Seq.CompareTo(b.Seq));
        m.Derive();

        await using (var c = tx.Cmd("""
            select v.event, v.change_set, v.kind, v.occurred_at, v.occurred_prec, v.occurred_on, v.title, v.summary,
                   lower(mem.event_window(v.occurred_prec, v.occurred_at)), upper(mem.event_window(v.occurred_prec, v.occurred_at))
              from mem.event_current(@r) v
            """))
        {
            P(c);
            await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                m._events[r.GetGuid(0)] = new EventInfo(r.GetGuid(0), r.GetInt64(1), S(r, 2), r.IsDBNull(3) ? null : r.GetDateTime(3), r.GetString(4), D(r, 5),
                    S(r, 6) ?? "", S(r, 7), D(r, 8), D(r, 9));
        }
        return m;
    }

    /// <summary>The parsed qualifiers of a statement. Parsed once per distinct text and fully materialised here, so concurrent readers of the shared object never race on its lazy dictionary.</summary>
    private static JsonObject Qualifiers(Dictionary<string, JsonObject> cache, string text)
    {
        if (cache.TryGetValue(text, out var q)) return q;
        q = (JsonObject)JsonNode.Parse(text)!;
        _ = q.ContainsKey("");
        cache[text] = q;
        return q;
    }

    /// <summary>The per-statement values that depend on the statement alone, computed once so a per-date view is plain arithmetic over them.</summary>
    private void Derive()
    {
        var claims = new Dictionary<(Guid? Subject, string Predicate, string Scope, string Kind, Guid? Canon, string? Text, string? Literal), int>();
        var bytes = new byte[16];
        var literalKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        var times = new Dictionary<string, int>(StringComparer.Ordinal);
        var timeReps = new List<Stmt>();
        var slots = new Dictionary<(Guid Subject, string Predicate, string Scope), int>();
        var resolvable = new List<Stmt>();
        for (var i = 0; i < _stmts.Count; i++)
        {
            var s = _stmts[i];
            s.Index = i;
            s.CertRank = s.Certainty switch { "firm" => 0, "likely" => 1, "tentative" => 2, _ => 3 };
            s.Id.TryWriteBytes(bytes, bigEndian: true, out _);
            s.IdHi = BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(0, 8));
            s.IdLo = BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(8, 8));
            // jsonb equality is by value: the literal of a claim is compared through its canonical key (1 equals 1.0)
            string? litKey = null;
            if (s.ValueLiteral is not null && !literalKeys.TryGetValue(s.ValueLiteral, out litKey)) literalKeys[s.ValueLiteral] = litKey = JsonKey.Of(s.ValueLiteral);
            var key = (s.SubjectCanon, s.Predicate, s.Scope, s.ValueKind, s.ValueCanon, s.ValueText, litKey);
            if (!claims.TryGetValue(key, out var id)) claims[key] = id = claims.Count;
            s.ClaimId = id;
            // the conflict test of mem.resolved_at compares the TEXT of the literal: chr(1) separates, chr(2) stands for NULL
            var tsig = string.Join('|', s.VfPrec, s.VfLo?.DayNumber, s.VfHi?.DayNumber, s.VtPrec, s.VtLo?.DayNumber, s.VtHi?.DayNumber, s.Anchor.DayNumber,
                                   s.Obs.Length == 0 ? "" : string.Join(',', s.Obs.Select(o => o.DayNumber)));
            if (!times.TryGetValue(tsig, out var tid)) { times[tsig] = tid = timeReps.Count; timeReps.Add(s); }
            s.TimeId = tid;
            if (_cardinality.ContainsKey(s.Predicate) && s.Review == "accepted" && s.Polarity == "affirmed" && s.SubjectCanon is { } subj)
            {
                var slot = (subj, s.Predicate, s.Scope);
                if (!slots.TryGetValue(slot, out var sid)) slots[slot] = sid = slots.Count;
                s.SlotId = sid;
                resolvable.Add(s);
            }
            s.Sig = s.ValueKind + "\u0001" + (s.ValueCanon?.ToString() ?? "\u0002") + "\u0001" + (s.ValueText ?? "\u0002") + "\u0001" + (s.ValueLiteral ?? "\u0002");
        }
        ClaimCount = claims.Count;
        _timeReps = timeReps.ToArray();
        // rank inside a slot: certainty, then the latest valid-from end first (unknown last), then the latest change-set, then the id as PostgreSQL orders a uuid
        resolvable.Sort((a, b) =>
        {
            var c = a.SlotId.CompareTo(b.SlotId);
            if (c != 0) return c;
            c = a.CertRank.CompareTo(b.CertRank);
            if (c != 0) return c;
            if (a.VfHi is null != b.VfHi is null) return a.VfHi is null ? 1 : -1;
            if (a.VfHi is { } ah && b.VfHi is { } bh && (c = bh.CompareTo(ah)) != 0) return c;
            c = b.ChangeSet.CompareTo(a.ChangeSet);
            if (c != 0) return c;
            c = a.IdHi.CompareTo(b.IdHi);
            return c != 0 ? c : a.IdLo.CompareTo(b.IdLo);
        });
        _resolvable = resolvable.ToArray();
        _retractedStmts = _stmts.Where(s => s.Retracted.Count > 0).ToArray();
        _negations = _stmts.Where(s => s.Polarity == "negated" && s.Review == "accepted" && s.VtPrec == "last_seen" && s.VtLo is not null).ToArray();
        var negated = _negations.Select(n => n.ClaimId).ToHashSet();
        _claimsWithNegation = _stmts.Where(s => negated.Contains(s.ClaimId)).GroupBy(s => s.ClaimId).ToDictionary(g => g.Key, g => g.ToArray());
        ByOwner = _stmts.Where(s => s.Owner is not null).ToLookup(s => s.Owner!.Value);
        _names = _stmts.Where(s => s.Predicate == "name" && s.Polarity == "affirmed" && (s.Subject ?? s.SubjectMention) is not null)
                       .GroupBy(s => (s.Subject ?? s.SubjectMention)!.Value).ToDictionary(g => g.Key, g => g.ToList());
    }

    /// <summary>Display name: accepted, not wholly retracted name statements (preferred first, then earliest), else a proposed one, else the event title, mention surface or id.</summary>
    public string Display(Guid id)
    {
        if (_mentions.TryGetValue(id, out var mn) && !_entities.ContainsKey(id)) return mn.Surface;
        var c = CanonOf(id);
        var cands = new List<Stmt>();
        foreach (var e in MembersOf(c)) if (_names.TryGetValue(e, out var l)) cands.AddRange(l);
        var live = cands.Where(s => !s.Whole && s.Review != "rejected").ToList();
        var pick = live.Where(s => s.Review == "accepted").OrderByDescending(s => s.Qualifiers["preferred"] is JsonValue p && p.TryGetValue<bool>(out var b) && b)
                       .ThenBy(s => s.ChangeSet).ThenBy(s => s.Seq).FirstOrDefault()
                   ?? live.OrderBy(s => s.ChangeSet).ThenBy(s => s.Seq).FirstOrDefault();
        if (pick?.ValueText is { } t) return t;
        if (_events.TryGetValue(c, out var ev) && ev.Title.Length > 0) return ev.Title;
        return Wire.Id(Wire.Entity, c);
    }

    public string KindOf(Guid id) =>
        _entities.TryGetValue(id, out var e) ? e.Kind : _mentions.TryGetValue(id, out var mn) ? mn.KindHint ?? "mention" : "unknown";

    public static Guid? G(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetGuid(i);
    public static string? S(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    public static DateOnly? D(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateOnly>(i);
}

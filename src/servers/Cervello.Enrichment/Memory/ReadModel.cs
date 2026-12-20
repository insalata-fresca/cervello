namespace Cervello.Enrichment.Memory;

/// <summary>
/// What a reader sees at one revision and one question date X: the shared, read-only <see cref="ReadBase"/> of the revision plus everything that
/// depends on X, derived in memory (a few milliseconds on 47,000 statements): the verdict of each statement (port of mem.time_verdict), the
/// retraction at X, the opposition of a later negation (contract 3.3 steps 1 and 7) and the RESOLVED view (port of mem.resolved_at).
/// Nothing here is written into a <see cref="Stmt"/>; a view is immutable once built and may be cached and shared.
/// </summary>
internal sealed class ReadModel
{
    private readonly string[] _timeClass, _timeReason;   // time_verdict of each distinct time signature of the base, at X
    private readonly bool[] _retracted;                   // a retracted range of the statement covers X
    private readonly bool[] _cut;                         // a carried claim demoted by a later accepted negation of the same claim
    private readonly Lazy<IReadOnlyList<ResolvedRow>> _resolved;
    private static readonly string[] Passes = [TimeVerdict.Supported, TimeVerdict.Possible];

    public ReadBase Base { get; }
    public long Revision => Base.Revision;
    public DateOnly X { get; }

    public IReadOnlyList<Stmt> Stmts => Base.Stmts;
    public IReadOnlyDictionary<Guid, Stmt> ById => Base.ById;
    public IReadOnlyDictionary<Guid, EntityInfo> Entities => Base.Entities;
    public IReadOnlyDictionary<Guid, MentionInfo> Mentions => Base.Mentions;
    public IReadOnlyDictionary<Guid, Guid> Canon => Base.Canon;
    public IReadOnlyDictionary<Guid, List<Guid>> Members => Base.Members;
    public IReadOnlyDictionary<Guid, Guid> MentionProj => Base.MentionProj;
    public IReadOnlyDictionary<string, string> Cardinality => Base.Cardinality;
    public IReadOnlyDictionary<Guid, EventInfo> Events => Base.Events;
    public ILookup<Guid, Stmt> ByOwner => Base.ByOwner;
    /// <summary>The RESOLVED view at X (mem.resolved_at): core predicates only, built on first use.</summary>
    public IReadOnlyList<ResolvedRow> Resolved => _resolved.Value;

    public Guid CanonOf(Guid entity) => Base.CanonOf(entity);
    public bool IsCore(string predicate) => Base.IsCore(predicate);
    public bool Authoritative(Stmt s) => Base.Authoritative(s);
    public IReadOnlyList<Guid> MembersOf(Guid canonical) => Base.MembersOf(canonical);
    public string Display(Guid id) => Base.Display(id);
    public IReadOnlyList<Stmt> NamesOf(Guid entity) => Base.NamesOf(entity);
    public string KindOf(Guid id) => Base.KindOf(id);

    /// <summary>Class of the statement at X after the retraction and the opposition: supported | possible | unknown.</summary>
    public string ClassOf(Stmt s) => _retracted[s.Index] || _cut[s.Index] ? TimeVerdict.Unknown : _timeClass[s.TimeId];
    public string ReasonOf(Stmt s) => _retracted[s.Index] ? "retracted_range" : _cut[s.Index] ? "negated_by" : _timeReason[s.TimeId];
    /// <summary>mem.time_verdict alone, before the retraction and the opposition (what the equivalence test compares with the SQL function).</summary>
    internal (string Class, string Reason) RawVerdictOf(Stmt s) => (_timeClass[s.TimeId], _timeReason[s.TimeId]);
    /// <summary>A retracted range of the statement covers X.</summary>
    public bool RetractedAt(Stmt s) => _retracted[s.Index];

    private ReadModel(ReadBase b, DateOnly x)
    {
        Base = b; X = x;
        var n = b.Stmts.Count;
        var reps = b.TimeReps;
        _timeClass = new string[reps.Count]; _timeReason = new string[reps.Count];
        for (var t = 0; t < reps.Count; t++) (_timeClass[t], _timeReason[t]) = TimeVerdict.Of(x, reps[t]);
        _retracted = new bool[n]; _cut = new bool[n];
        foreach (var s in b.RetractedStmts) _retracted[s.Index] = s.RetractedOn(x);

        // the opposing statements are few: per claim, the latest observation date of an accepted negated last_seen that is in force at X
        Dictionary<int, DateOnly>? opposed = null;
        foreach (var neg in b.Negations)
        {
            if (_retracted[neg.Index] || neg.VtLo is not { } seen || seen > x) continue;
            opposed ??= new Dictionary<int, DateOnly>();
            if (!opposed.TryGetValue(neg.ClaimId, out var best) || seen > best) opposed[neg.ClaimId] = seen;
        }
        if (opposed is not null)
            foreach (var (claim, latest) in opposed)
                foreach (var s in b.ClaimsWithNegation[claim])
                    if (s.Polarity == "affirmed" && !_retracted[s.Index] && _timeReason[s.TimeId] == "carried" && latest > (s.VtLo ?? s.Anchor)) _cut[s.Index] = true;
        _resolved = new Lazy<IReadOnlyList<ResolvedRow>>(BuildResolved, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>The view of <paramref name="x"/> over the base of the reader's revision. <paramref name="withResolved"/> is kept for the callers: the resolved rows are built on first use.</summary>
    public static async Task<ReadModel> LoadAsync(ReadTx tx, DateOnly x, bool withResolved, CancellationToken ct)
    {
        _ = withResolved;
        if (tx.Caches is { } caches && caches.Views.TryGet((tx.Revision, x), out var hit)) return hit;
        var b = await ReadBase.GetAsync(tx, ct).ConfigureAwait(false);
        var m = new ReadModel(b, x);
        tx.Caches?.Views.Set((tx.Revision, x), m);
        return m;
    }

    /// <summary>A view of an already loaded base (no cache): what the tests compare with the SQL functions.</summary>
    internal static ReadModel Of(ReadBase b, DateOnly x) => new(b, x);

    /// <summary>
    /// mem.resolved_at(X, revision): accepted affirmed statements of a CORE predicate with a canonical subject, not retracted at X, minus the carried ones a later
    /// accepted negation cut, kept when supported or possible; ranked per (subject, predicate, scope) by possible-last, certainty, valid-from end (latest first,
    /// unknown last), change-set (latest first) and id; a single-valued slot whose top has company of a different value in the same class is a conflict.
    /// The base holds the candidates already ordered by slot and rank, so a date only filters them and puts the possible ones after the supported ones.
    /// </summary>
    private IReadOnlyList<ResolvedRow> BuildResolved()
    {
        var order = Base.Resolvable;
        var rows = new List<ResolvedRow>(order.Count);
        var live = new List<Stmt>();
        for (var from = 0; from < order.Count;)
        {
            var slot = order[from].SlotId;
            var to = from;
            while (to < order.Count && order[to].SlotId == slot) to++;
            live.Clear();
            for (var k = from; k < to; k++)
            {
                var s = order[k];
                if (_retracted[s.Index] || _cut[s.Index] || _timeClass[s.TimeId] is not (TimeVerdict.Supported or TimeVerdict.Possible)) continue;
                live.Add(s);
            }
            from = to;
            if (live.Count == 0) continue;

            var head = live[0];
            var single = Base.Cardinality[head.Predicate] == "single";
            // conflict: another row of the same slot and the same class carries a different value (the text of its identity, as SQL compares it)
            string? firstSupported = null, firstPossible = null;
            bool differsSupported = false, differsPossible = false;
            foreach (var s in live)
            {
                if (_timeClass[s.TimeId] == TimeVerdict.Supported) { firstSupported ??= s.Sig; differsSupported |= !string.Equals(firstSupported, s.Sig, StringComparison.Ordinal); }
                else { firstPossible ??= s.Sig; differsPossible |= !string.Equals(firstPossible, s.Sig, StringComparison.Ordinal); }
            }
            var rank = 0;
            foreach (var pass in Passes)
                foreach (var s in live)
                {
                    if (_timeClass[s.TimeId] != pass) continue;
                    rank++;
                    var differs = pass == TimeVerdict.Supported ? differsSupported : differsPossible;
                    rows.Add(new ResolvedRow(s.Id, s.SubjectCanon!.Value, s.Predicate, s.Scope, s.ValueKind, s.ValueCanon, s.ValueLiteral, s.ValueText, s.Certainty, pass,
                        _timeReason[s.TimeId], rank, !single || rank == 1, single && rank == 1 && differs));
                }
        }
        return rows;
    }

    public static Guid? G(Npgsql.NpgsqlDataReader r, int i) => ReadBase.G(r, i);
    public static string? S(Npgsql.NpgsqlDataReader r, int i) => ReadBase.S(r, i);
    public static DateOnly? D(Npgsql.NpgsqlDataReader r, int i) => ReadBase.D(r, i);
}

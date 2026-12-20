using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.MemoryImport;

/// <summary>The counts of one chart, in the words of contract 7.1.</summary>
public sealed class ChartPlan
{
    public string ChartId = "";
    public string Scope = "";
    public DateOnly ObservedOn;
    public bool Complete;
    public JsonObject Request = new();
    public int Added, Removed, Changed, Unchanged, Ambiguous;
    public int StatementsAdded, EvidenceAdded, RetractionsAdded, CandidateLinks;
    public int NewPersons, NewUnits;
    /// <summary>Record key of a new person row to the index of the first operation naming it (to read the minted entity id).</summary>
    public Dictionary<string, int> NewRowFirstOp = new(StringComparer.Ordinal);
    public string? OperatorRowKey;
    public string? OperatorEntityId;
}

/// <summary>
/// Contract 10.1 and 10.2 as a pure function: a chart of the snapshot, the carried baseline and the existing same-name
/// entities in, one <c>remember</c> request (with the import envelope) out. No I/O, no clock.
/// Matching is by (unit id, normalised name); only a snapshot declared complete for the scope ends a membership (M8);
/// a claim is supported on the observation date only (start unknown, end last_seen D).
/// </summary>
public sealed class OrgChartPlanner
{
    private const string UnitNs = "chart_unit";
    private const string RowNs = "chart_row";

    private sealed record UnitM(string Id, string Title, string? ParentId, string Path, JsonObject Original);

    private sealed class RowM
    {
        public string UnitId = "", Name = "", Norm = "", Key = "", Path = "";
        public int K;
        public JsonObject Original = new();
        public bool Head;
        public BaselineRecord? Old;          // matched
        public string EntityKey = "";        // added: the chart_row key
        public bool Ambiguous;
        public string Id => Old is not null ? Old.EntityId : "new:" + Key;
        public bool IsNew => Old is null;
    }

    private sealed record Claim(string Pred, string Scope, string Cmp, JsonObject Value);

    private sealed record Derived(string Boss, string Rule);

    // ── inputs ──────────────────────────────────────────────────────────────────────────────────
    private readonly JsonObject _chart;
    private readonly int _chartIndex;
    private readonly string _chartId;
    private readonly string _chartScope;
    private readonly DateOnly _d;
    private readonly bool _complete;
    private readonly ImportBaseline _baseline;
    private readonly Dictionary<string, List<ExistingNamed>> _names;
    private readonly string? _operatorKey;
    private readonly string _fileSha;
    private readonly string _repoPath;
    private readonly string _importKey;
    private readonly DateTime _logged;

    // ── state ───────────────────────────────────────────────────────────────────────────────────
    private readonly ChartPlan _plan = new();
    private readonly JsonArray _ops = new();
    private readonly JsonArray _records = new();
    private readonly Dictionary<string, BaselineRecord> _unitRecs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _premise = new(StringComparer.Ordinal);   // "<entity id>|<predicate>" -> statement id or $ref
    private int _refCounter;

    public OrgChartPlanner(
        JsonObject chart, int chartIndex, DateOnly observedOn, bool complete, ImportBaseline baseline,
        Dictionary<string, List<ExistingNamed>> existingNames,
        string? operatorRowKey, string fileSha, string repoPath, string importKey, DateTime logged)
    {
        _chart = chart; _chartIndex = chartIndex; _d = observedOn; _complete = complete; _baseline = baseline;
        _names = existingNames; _operatorKey = operatorRowKey; _fileSha = fileSha; _repoPath = repoPath; _importKey = importKey; _logged = logged;
        _chartId = chart["id"]!.GetValue<string>();
        _chartScope = "chart:" + _chartId;
    }

    public static string RowKey(string chartId, string unitId, string norm, int k) => $"{chartId}|{unitId}|{norm}|{k}";
    public static string UnitKey(string chartId, string unitId) => $"{chartId}|unit|{unitId}";

    // ── the chart document ──────────────────────────────────────────────────────────────────────

    /// <summary>Flatten the chart into units and rows, validating the shape (400 <c>bad_chart_doc</c> names a path, never a value).</summary>
    public static (List<(string Id, string Title, string? Parent, string Path, JsonObject Original)> Units, List<(string UnitId, string Path, JsonObject Row)> Rows)
        Flatten(JsonObject chart, int chartIndex)
    {
        var units = new List<(string, string, string?, string, JsonObject)>();
        var rows = new List<(string, string, JsonObject)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonNode? node, string? parent, string path)
        {
            if (node is not JsonObject u) throw Bad(path, "must be an object");
            var id = u["id"] is JsonValue iv && iv.TryGetValue<string>(out var s) && s.Length > 0 ? s : throw Bad(path + ".id", "must be a non-empty string");
            var title = u["title"] is JsonValue tv && tv.TryGetValue<string>(out var t) && t.Length > 0 ? t : throw Bad(path + ".title", "must be a non-empty string");
            if (id.Contains('|', StringComparison.Ordinal)) throw Bad(path + ".id", "must not contain a bar");
            if (!seen.Add(id)) throw Bad(path + ".id", "duplicate unit id");
            var original = new JsonObject();
            foreach (var (k, v) in u)
                if (k is not ("members" or "units")) original[k] = v?.DeepClone();
            original["parent"] = parent;
            units.Add((id, title, parent, path, original));
            if (u["members"] is JsonArray ms)
                for (var j = 0; j < ms.Count; j++)
                {
                    var mp = $"{path}.members[{j}]";
                    if (ms[j] is not JsonObject m) throw Bad(mp, "must be an object");
                    if (m["name"] is not JsonValue nv || !nv.TryGetValue<string>(out var nm) || MemNorm.Norm(nm) is null) throw Bad(mp + ".name", "must be a name");
                    rows.Add((id, mp, m));
                }
            else if (u["members"] is not null) throw Bad(path + ".members", "must be an array");
            if (u["units"] is JsonArray us)
                for (var i = 0; i < us.Count; i++) Walk(us[i], id, $"{path}.units[{i}]");
            else if (u["units"] is not null) throw Bad(path + ".units", "must be an array");
        }
        Walk(chart["root"], null, $"charts[{chartIndex}].root");
        return (units, rows);
    }

    /// <summary>The record key of the one member row named <paramref name="name"/> (as written) in the unit titled <paramref name="unitTitle"/>; the count says how many rows matched.</summary>
    public static (int Matches, string? Key) FindOperatorRow(JsonObject chart, int chartIndex, string name, string unitTitle)
    {
        var chartId = chart["id"]!.GetValue<string>();
        var (units, rows) = Flatten(chart, chartIndex);
        var titleOf = units.ToDictionary(u => u.Id, u => u.Title, StringComparer.Ordinal);
        var hits = rows.Where(r => r.Row["name"]!.GetValue<string>() == name && titleOf[r.UnitId] == unitTitle).ToList();
        if (hits.Count != 1) return (hits.Count, null);
        var hit = hits[0];
        var norm = MemNorm.Norm(name)!;
        var same = rows.Where(r => r.UnitId == hit.UnitId && MemNorm.Norm(r.Row["name"]!.GetValue<string>()) == norm)
            .Select((r, i) => (r, i)).OrderBy(x => ImportJson.Canonical(x.r.Row), StringComparer.Ordinal).ThenBy(x => x.i).Select(x => x.r.Path).ToList();
        return (1, RowKey(chartId, hit.UnitId, norm, same.IndexOf(hit.Path)));
    }

    public static V2Exception Bad(string path, string problem) => V2Exception.BadRequest("bad_chart_doc", "the org chart document is not valid", V2Exception.Problem(path, problem));

    // ── the plan ────────────────────────────────────────────────────────────────────────────────

    public ChartPlan Plan()
    {
        _plan.ChartId = _chartId; _plan.Scope = _chartScope; _plan.ObservedOn = _d; _plan.Complete = _complete;
        var (units, flat) = Flatten(_chart, _chartIndex);
        var unitModels = units.Select(u => new UnitM(u.Id, u.Title, u.Parent, u.Path, u.Original)).ToList();
        var unitTitles = unitModels.ToDictionary(u => u.Id, u => u.Title, StringComparer.Ordinal);

        // rows with their record keys: k = rank among a unit's rows with the same normalised name, ordered by canonical JSON
        var rows = new List<RowM>();
        foreach (var grp in flat.Select((r, i) => (r, i)).GroupBy(x => (x.r.UnitId, Norm: MemNorm.Norm(x.r.Row["name"]!.GetValue<string>())!)))
        {
            var ordered = grp.OrderBy(x => ImportJson.Canonical(x.r.Row), StringComparer.Ordinal).ThenBy(x => x.i).ToList();
            for (var k = 0; k < ordered.Count; k++)
            {
                var (r, _) = ordered[k];
                rows.Add(new RowM
                {
                    UnitId = r.UnitId, Name = r.Row["name"]!.GetValue<string>(), Norm = grp.Key.Norm, K = k,
                    Key = RowKey(_chartId, r.UnitId, grp.Key.Norm, k), Path = r.Path, Original = (JsonObject)r.Row.DeepClone(),
                    Head = r.Row["head"] is JsonValue hv && hv.TryGetValue<bool>(out var hb) && hb,
                });
            }
        }
        rows = rows.OrderBy(r => flat.FindIndex(f => f.Path == r.Path)).ToList();   // file order, for stable operations

        // source records: units, then rows
        foreach (var u in unitModels) _records.Add(Record(UnitKey(_chartId, u.Id), u.Path, u.Original));
        foreach (var r in rows) _records.Add(Record(r.Key, r.Path, r.Original));

        // baseline split
        var oldRows = new List<(BaselineRecord Rec, string UnitId, string Norm)>();
        foreach (var rec in _baseline.Records)
        {
            var parts = rec.RecordKeys.Count > 0 ? rec.RecordKeys[^1].Split('|') : [];
            if (parts.Length == 3 && parts[1] == "unit") _unitRecs[parts[2]] = rec;
            // a row whose every claim but its name has ended no longer carries support: it is not a baseline row (its name stays, 10.2)
            else if (parts.Length >= 4 && rec.Claims.Any(c => !c.RetractedAtD && c.Predicate != "name"))
                oldRows.Add((rec, string.Join('|', parts[1..^2]), parts[^2]));
        }

        MatchRows(rows, oldRows, out var removed, out var heldOld);

        // units first (so every later operation can name them)
        foreach (var u in unitModels) DiffUnit(u);

        // rows
        foreach (var r in rows)
        {
            if (r.IsNew)
            {
                if (r.Ambiguous) _plan.Ambiguous++; else _plan.Added++;
                AddNewRow(r);
            }
            else DiffMatchedRow(r);
        }
        foreach (var (rec, _, _) in removed)
        {
            _plan.Removed++;
            if (_complete) RetractAll(rec, EvidenceForAbsent(rec));
        }

        Derive(unitModels, rows, oldRows.Select(o => o).ToList(), removed, heldOld);

        if (_operatorKey is not null) AssertSelf(rows);
        CandidateLinks(rows);

        var import = ImportJson.Envelope("org_chart", _chartScope, _fileSha, _d, _complete, _baseline.ImportIds.LastOrDefault(),
            new JsonObject { ["source_file"] = _repoPath }, _records);
        _plan.Request = ImportJson.Request(_importKey + ":" + _chartId, "import:" + _importKey, import, _ops, _logged, "import.org-chart");
        return _plan;
    }

    private static JsonObject Record(string key, string path, JsonObject original) => new() { ["key"] = key, ["path"] = path, ["original"] = original.DeepClone() };

    // ── matching (10.2 step 2) ──────────────────────────────────────────────────────────────────

    private void MatchRows(List<RowM> rows, List<(BaselineRecord Rec, string UnitId, string Norm)> oldRows,
        out List<(BaselineRecord Rec, string UnitId, string Norm)> removed, out List<(BaselineRecord Rec, string UnitId, string Norm)> held)
    {
        removed = []; held = [];
        var groups = rows.Select(r => (r.UnitId, r.Norm)).Concat(oldRows.Select(o => (o.UnitId, o.Norm))).Distinct().ToList();
        foreach (var g in groups)
        {
            var news = rows.Where(r => r.UnitId == g.UnitId && r.Norm == g.Norm).ToList();
            var olds = oldRows.Where(o => o.UnitId == g.UnitId && o.Norm == g.Norm).ToList();
            if (news.Count == 1 && olds.Count == 1) { news[0].Old = olds[0].Rec; continue; }
            if (olds.Count == 0) { foreach (var n in news) n.EntityKey = EntityKeyFor(n); continue; }
            if (news.Count == 0) { removed.AddRange(olds); continue; }

            // several on a side: pair identical originals first
            var freeNew = news.ToList();
            var freeOld = olds.ToList();
            foreach (var n in news)
            {
                var hit = freeOld.FirstOrDefault(o => ImportJson.Canonical(o.Rec.LastOriginal) == ImportJson.Canonical(n.Original));
                if (hit.Rec is null) continue;
                n.Old = hit.Rec; freeNew.Remove(n); freeOld.Remove(hit);
            }
            if (freeNew.Count == 1 && freeOld.Count == 1) { freeNew[0].Old = freeOld[0].Rec; continue; }
            if (freeOld.Count == 0) { foreach (var n in freeNew) n.EntityKey = EntityKeyFor(n); continue; }
            if (freeNew.Count == 0) { removed.AddRange(freeOld); continue; }
            // anything else is ambiguous: nothing of these rows is ended or changed, the new rows become new occurrences
            foreach (var n in freeNew) { n.Ambiguous = true; n.EntityKey = EntityKeyFor(n); }
            held.AddRange(freeOld);
        }
    }

    /// <summary>The first snapshot registers the plain record key (contract 10.1); a later one suffixes the date so a recycled key never finds an older occurrence.</summary>
    private string EntityKeyFor(RowM r) => _baseline.ImportIds.Count == 0 ? r.Key : $"{r.Key}@{ImportJson.Date(_d)}";

    // ── claims ──────────────────────────────────────────────────────────────────────────────────

    private string UnitScope(string unitId) => $"{_chartScope}/unit:{unitId}";

    private List<Claim> RowClaims(string unitId, JsonObject row)
    {
        var scope = UnitScope(unitId);
        var list = new List<Claim>
        {
            Text("name", _chartScope, row["name"]!.GetValue<string>()),
            new("member_of", scope, "u:" + unitId, new JsonObject()),
        };
        if (row["head"] is JsonValue hv && hv.TryGetValue<bool>(out var h) && h) list.Add(new Claim("head_of", scope, "u:" + unitId, new JsonObject()));
        void Opt(string field, string pred)
        {
            if (row[field] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0) list.Add(Text(pred, scope, s));
        }
        Opt("job", "job_title"); Opt("site", "site"); Opt("contract", "contract_kind");
        if (row["external"] is JsonValue ev && ev.TryGetValue<bool>(out var b))
            list.Add(new Claim("is_external", scope, "b:" + (b ? "1" : "0"), new JsonObject { ["literal"] = b }));
        return list;
    }

    private List<Claim> UnitClaims(string title, string? parent)
    {
        var list = new List<Claim> { Text("name", _chartScope, title) };
        if (parent is not null) list.Add(new Claim("part_of", _chartScope, "u:" + parent, new JsonObject()));
        return list;
    }

    private static Claim Text(string pred, string scope, string text) => new(pred, scope, "t:" + text, new JsonObject { ["text"] = text });

    private JsonNode UnitRef(string unitId) =>
        _unitRecs.TryGetValue(unitId, out var rec)
            ? JsonValue.Create(rec.EntityId)!
            : new JsonObject { ["key"] = new JsonObject { ["ns"] = UnitNs, ["key"] = $"{_chartId}|{unitId}" }, ["create"] = new JsonObject { ["kind"] = "org_unit" } };

    private JsonNode RowRef(RowM r) =>
        r.Old is not null
            ? JsonValue.Create(r.Old.EntityId)!
            : new JsonObject { ["key"] = new JsonObject { ["ns"] = RowNs, ["key"] = r.EntityKey }, ["create"] = new JsonObject { ["kind"] = "person" } };

    private JsonNode RefOfId(string id, IEnumerable<RowM> rows)
    {
        if (!id.StartsWith("new:", StringComparison.Ordinal)) return JsonValue.Create(id)!;
        return RowRef(rows.First(r => r.Id == id));
    }

    private JsonObject ValueOf(Claim c) =>
        c.Cmp.StartsWith("u:", StringComparison.Ordinal) ? new JsonObject { ["entity"] = UnitRef(c.Cmp[2..]) } : (JsonObject)c.Value.DeepClone();

    private (DateOnly lo, DateOnly hi)? Window(DateOnly? prevObserved)
    {
        if (prevObserved is null) return null;
        var lo = prevObserved.Value.AddDays(1);
        return lo <= _d ? (lo, _d) : null;
    }

    private (DateOnly lo, DateOnly hi)? WindowForNew() => Window(_baseline.PreviousComplete ? _baseline.PreviousObservedOn : null);

    private (DateOnly lo, DateOnly hi)? WindowForChanged(ClaimRef? old) =>
        old is not null && _baseline.PreviousComplete && old.LastObservedOn == _baseline.PreviousObservedOn ? Window(old.LastObservedOn) : null;

    private ClaimRef? Find(BaselineRecord? rec, string pred, string scope) =>
        rec?.Claims.FirstOrDefault(c => c.Predicate == pred && c.Scope == scope && !c.RetractedAtD);

    private JsonObject Retract(string target, BaselineRecord rec, string evidenceKey, string reason)
    {
        var next = rec.NextObservedOn;
        _plan.RetractionsAdded++;
        return new JsonObject
        {
            ["op"] = "retract", ["target"] = target,
            ["range"] = new JsonObject { ["from"] = ImportJson.Date(_d), ["to"] = next is { } n ? ImportJson.Date(n) : null },
            ["reason"] = reason,
            ["evidence"] = new JsonArray(ImportJson.SourceRecordEvidence(evidenceKey)),
        };
    }

    private string NewRef() => "$s" + _refCounter++;

    private JsonObject AssertOp(JsonNode subject, Claim c, DateOnly lastSeen, (DateOnly lo, DateOnly hi)? window, string evidenceKey, out string reference)
    {
        reference = NewRef();
        return new JsonObject
        {
            ["op"] = "assert", ["ref"] = reference, ["subject"] = subject.DeepClone(), ["predicate"] = c.Pred, ["value"] = ValueOf(c),
            ["qualifiers"] = new JsonObject { ["scope"] = c.Scope },
            ["basis"] = "declared", ["certainty"] = "firm", ["review"] = "accepted",
            ["valid"] = ImportJson.Valid(lastSeen, window),
            ["evidence"] = new JsonArray(ImportJson.SourceRecordEvidence(evidenceKey)),
        };
    }

    private static readonly string[] Managed = ["name", "member_of", "head_of", "job_title", "site", "contract_kind", "is_external", "part_of"];

    /// <summary>The <c>ClaimRef.ValueKey</c> of a claim (contract 12.2): <c>text:&lt;t&gt;</c>, <c>entity:&lt;e_ id&gt;</c>, <c>literal:&lt;canonical json&gt;</c>.</summary>
    private string? KeyOf(Claim c)
    {
        if (c.Cmp.StartsWith("t:", StringComparison.Ordinal)) return "text:" + c.Cmp[2..];
        if (c.Cmp.StartsWith("b:", StringComparison.Ordinal)) return c.Cmp == "b:1" ? "literal:true" : "literal:false";
        return _unitRecs.TryGetValue(c.Cmp[2..], out var u) ? "entity:" + u.EntityId : null;     // a unit created in this batch has no id yet: never equal
    }

    /// <summary>Diff the claims of one entity against the carried ones; returns true when anything is not "unchanged".</summary>
    private bool DiffEntity(string entityId, JsonNode subject, BaselineRecord? rec, List<Claim> newClaims, string evidenceKey)
    {
        var changed = false;
        foreach (var n in newClaims)
        {
            var claim = Find(rec, n.Pred, n.Scope);
            if (claim is not null && claim.ValueKey == KeyOf(n))
            {
                // seen again, same value: evidence on that claim only (add_evidence, contract 4.2)
                _ops.Add(new JsonObject
                {
                    ["op"] = "add_evidence", ["target"] = claim.StatementId,
                    ["evidence"] = new JsonArray(ImportJson.SourceRecordEvidence(evidenceKey)),
                });
                _plan.EvidenceAdded++;
                _premise[entityId + "|" + n.Pred] = claim.StatementId;
                continue;
            }
            if (rec is not null) changed = true;
            if (claim is not null) _ops.Add(Retract(claim.StatementId, rec!, evidenceKey, "org-chart snapshot " + ImportJson.Date(_d) + ": value changed"));
            _ops.Add(AssertOp(subject, n, _d, claim is not null ? WindowForChanged(claim) : WindowForNew(), evidenceKey, out var r));
            _plan.StatementsAdded++;
            _premise[entityId + "|" + n.Pred] = r;
        }
        if (rec is not null)
            foreach (var c in rec.Claims.Where(c => !c.RetractedAtD && Managed.Contains(c.Predicate)))
                if (!newClaims.Any(n => n.Pred == c.Predicate && n.Scope == c.Scope))
                {
                    changed = true;
                    _ops.Add(Retract(c.StatementId, rec, evidenceKey, "org-chart snapshot " + ImportJson.Date(_d) + ": value no longer stated"));
                }
        return changed;
    }

    private void DiffUnit(UnitM u)
    {
        _unitRecs.TryGetValue(u.Id, out var rec);
        if (rec is null) _plan.NewUnits++;
        DiffEntity(rec?.EntityId ?? "unit:" + u.Id, UnitRef(u.Id), rec, UnitClaims(u.Title, u.ParentId), UnitKey(_chartId, u.Id));
    }

    private void AddNewRow(RowM r)
    {
        _plan.NewPersons++;
        var first = _ops.Count;
        _plan.NewRowFirstOp[r.Key] = first;
        DiffEntity(r.Id, RowRef(r), null, RowClaims(r.UnitId, r.Original), r.Key);
    }

    private void DiffMatchedRow(RowM r)
    {
        var rec = r.Old!;
        var changed = DiffEntity(r.Id, RowRef(r), rec, RowClaims(r.UnitId, r.Original), r.Key);
        if (changed) _plan.Changed++; else _plan.Unchanged++;
    }

    private void RetractAll(BaselineRecord rec, string evidenceKey)
    {
        // the name of an occurrence stays: it is what identifies the row to a later snapshot and to the operator
        foreach (var c in rec.Claims.Where(c => !c.RetractedAtD && c.Predicate != "name"))
            _ops.Add(Retract(c.StatementId, rec, evidenceKey, "org-chart snapshot " + ImportJson.Date(_d) + ": row absent from a complete snapshot"));
    }

    /// <summary>An absent row has no record in this snapshot: the record of its unit (or of the chart root) is the evidence.</summary>
    private string EvidenceForAbsent(BaselineRecord rec)
    {
        var parts = rec.RecordKeys.Count > 0 ? rec.RecordKeys[^1].Split('|') : [];
        var unit = parts.Length >= 4 ? string.Join('|', parts[1..^2]) : _chartId;
        var (units, _) = Flatten(_chart, _chartIndex);
        return UnitKey(_chartId, units.Any(u => u.Id == unit) ? unit : _chartId);
    }

    // ── derived reports_to (R1, R2) ─────────────────────────────────────────────────────────────

    private sealed record Member(string Id, string UnitId, bool IsHead);

    private static Dictionary<string, Derived> Compute(List<Member> members, Dictionary<string, string?> parentOf)
    {
        var heads = members.Where(m => m.IsHead).GroupBy(m => m.UnitId).ToDictionary(g => g.Key, g => g.Select(x => x.Id).Distinct().ToList(), StringComparer.Ordinal);
        var result = new Dictionary<string, Derived>(StringComparer.Ordinal);
        foreach (var m in members)
        {
            if (!m.IsHead && heads.TryGetValue(m.UnitId, out var hs) && hs.Count == 1)
                result[m.Id] = new Derived(hs[0], "R1");
            else if (m.IsHead && parentOf.GetValueOrDefault(m.UnitId) is { } parent && heads.TryGetValue(parent, out var ps) && ps.Count == 1 && ps[0] != m.Id)
                result[m.Id] = new Derived(ps[0], "R2");
        }
        return result;
    }

    private void Derive(List<UnitM> units, List<RowM> rows,
        List<(BaselineRecord Rec, string UnitId, string Norm)> oldRows,
        List<(BaselineRecord Rec, string UnitId, string Norm)> removed,
        List<(BaselineRecord Rec, string UnitId, string Norm)> held)
    {
        var newParent = units.ToDictionary(u => u.Id, u => u.ParentId, StringComparer.Ordinal);
        var prevParent = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (uid, rec) in _unitRecs)
            prevParent[uid] = rec.LastOriginal["parent"] is JsonValue pv && pv.TryGetValue<string>(out var ps) ? ps : null;

        bool HeadOf(JsonObject o) => o["head"] is JsonValue hv && hv.TryGetValue<bool>(out var h) && h;

        var previous = Compute(oldRows.Select(o => new Member(o.Rec.EntityId, o.UnitId, HeadOf(o.Rec.LastOriginal))).ToList(), prevParent);

        // the structure after this snapshot: present rows plus every carried row that this snapshot does not end
        var members = rows.Select(r => new Member(r.Id, r.UnitId, r.Head)).ToList();
        var matchedOldIds = rows.Where(r => r.Old is not null).Select(r => r.Old!.EntityId).ToHashSet(StringComparer.Ordinal);
        var removedIds = removed.Select(r => r.Rec.EntityId).ToHashSet(StringComparer.Ordinal);
        foreach (var o in oldRows)
            if (!matchedOldIds.Contains(o.Rec.EntityId) && !(_complete && removedIds.Contains(o.Rec.EntityId)))
                members.Add(new Member(o.Rec.EntityId, o.UnitId, HeadOf(o.Rec.LastOriginal)));
        var parents = new Dictionary<string, string?>(prevParent, StringComparer.Ordinal);
        foreach (var (k, v) in newParent) parents[k] = v;
        var now = Compute(members, parents);

        foreach (var r in rows)
        {
            now.TryGetValue(r.Id, out var want);
            if (r.IsNew)
            {
                if (want is not null) AssertDerived(rows, r, want);
                continue;
            }
            previous.TryGetValue(r.Id, out var had);
            var claim = Find(r.Old, "reports_to", _chartScope);
            if (want is not null && had is not null && want.Boss == had.Boss && claim is not null) continue;   // unchanged
            if (want is not null)
            {
                if (claim is not null) _ops.Add(Retract(claim.StatementId, r.Old!, r.Key, "org-chart snapshot " + ImportJson.Date(_d) + ": derived report line changed"));
                AssertDerived(rows, r, want);
            }
            else if (claim is not null && _complete)
                _ops.Add(Retract(claim.StatementId, r.Old!, r.Key, "org-chart snapshot " + ImportJson.Date(_d) + ": derived report line no longer holds"));
        }
    }

    private void AssertDerived(List<RowM> rows, RowM subject, Derived d)
    {
        var premises = new List<string>();
        if (d.Rule == "R1")
        {
            if (_premise.TryGetValue(subject.Id + "|member_of", out var a)) premises.Add(a);
            if (_premise.TryGetValue(d.Boss + "|head_of", out var b)) premises.Add(b);
        }
        else
        {
            if (_premise.TryGetValue(subject.Id + "|head_of", out var a)) premises.Add(a);
            if (_premise.TryGetValue(d.Boss + "|head_of", out var b)) premises.Add(b);
        }
        if (premises.Count == 0) return;
        var window = WindowForNew();
        _ops.Add(new JsonObject
        {
            ["op"] = "assert", ["ref"] = NewRef(), ["subject"] = RowRef(subject), ["predicate"] = "reports_to",
            ["value"] = new JsonObject { ["entity"] = RefOfId(d.Boss, rows) },
            ["qualifiers"] = new JsonObject { ["scope"] = _chartScope },
            ["basis"] = "inferred", ["certainty"] = "likely", ["review"] = "accepted",
            ["valid"] = ImportJson.Valid(_d, window),
            ["evidence"] = new JsonArray(ImportJson.Inference(premises, "org-chart rule " + d.Rule)),
        });
        _plan.StatementsAdded++;
    }

    // ── operator (T3) and candidate links ───────────────────────────────────────────────────────

    private void AssertSelf(List<RowM> rows)
    {
        var row = rows.FirstOrDefault(r => r.Key == _operatorKey);
        if (row is null) return;
        _plan.OperatorRowKey = row.Key;
        if (row.Old is not null) _plan.OperatorEntityId = row.Old.EntityId;
        _ops.Add(new JsonObject
        {
            ["op"] = "assert", ["ref"] = NewRef(), ["subject"] = RowRef(row), ["predicate"] = "self", ["value"] = new JsonObject { ["none"] = true },
            ["basis"] = "declared", ["certainty"] = "firm", ["review"] = "accepted",
            ["valid"] = ImportJson.Valid(_d),
            ["evidence"] = new JsonArray(ImportJson.Operator("decision T3: the operator is this entity", "2026-12-02")),
        });
        _plan.StatementsAdded++;
    }

    private void CandidateLinks(List<RowM> rows)
    {
        var earlier = new List<RowM>();
        foreach (var r in rows.Where(r => r.IsNew))
        {
            var nameKey = r.Id + "|name";
            if (_names.TryGetValue(r.Norm, out var existing))
                foreach (var e in existing)
                    AddLink(JsonValue.Create(e.EntityId)!, RowRef(r), e.NameStatementId, _premise.GetValueOrDefault(nameKey));
            foreach (var o in earlier.Where(o => o.Norm == r.Norm))
                AddLink(RowRef(o), RowRef(r), _premise.GetValueOrDefault(o.Id + "|name"), _premise.GetValueOrDefault(nameKey));
            earlier.Add(r);
        }
    }

    private void AddLink(JsonNode a, JsonNode b, string? premiseA, string? premiseB)
    {
        var premises = new[] { premiseA, premiseB }.Where(p => p is not null).Select(p => p!).ToList();
        if (premises.Count == 0) return;
        _ops.Add(new JsonObject
        {
            ["op"] = "relate", ["ref"] = NewRef(), ["subject"] = a.DeepClone(), ["predicate"] = "same_as", ["object"] = b.DeepClone(),
            ["basis"] = "inferred", ["certainty"] = "tentative", ["review"] = "proposed",
            ["evidence"] = new JsonArray(ImportJson.Inference(premises, "equal normalised full name")),
        });
        _plan.StatementsAdded++;
        _plan.CandidateLinks++;
    }
}

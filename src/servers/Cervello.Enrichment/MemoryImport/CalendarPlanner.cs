using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;

namespace Cervello.Enrichment.MemoryImport;

/// <summary>The counts of one calendar import, in the words of the answer.</summary>
public sealed class CalendarPlan
{
    public JsonObject Request = new();
    public int Added, Removed, Changed, Unchanged;
    public int StatementsAdded, EvidenceAdded, RetractionsAdded, CandidateLinks;
    public int WithoutAttendeeList;
    public bool HasOperations;
    /// <summary>Email to the index of the operation that names the person first (its result says whether the entity was created).</summary>
    public Dictionary<string, int> PersonOp = new(StringComparer.Ordinal);
}

/// <summary>What the planner reads from the baseline: an event that carries the marker claim, and the invitations that point at it.</summary>
public sealed record OldEvent(string EntityId, string RecordKey, JsonObject LastOriginal, string MarkerStatement);
public sealed record OldRel(string Statement, string PersonEntity, string Predicate);

/// <summary>
/// The calendar mapping as a pure function: events of one file, the carried baseline of the scope, the names and addresses already in the
/// ledger in, ONE <c>remember</c> request (with the import envelope) out. No I/O, no clock.
/// </summary>
public sealed class CalendarPlanner
{
    public const string MarkerPredicate = "calendar.source";
    public const string EmailNs = "email";
    public const string EventNs = "calendar";

    private readonly CalendarDoc _doc;
    private readonly List<CalEvent> _events;          // imported events, in (start, key) order
    private readonly ImportBaseline _baseline;
    private readonly string _scope, _source, _fileSha, _repoPath, _importKey;
    private readonly DateOnly _observed;
    private readonly bool _complete;
    private readonly int _max;
    private readonly (string Email, string Entity)? _operator;
    private readonly DateTime _logged;

    private readonly Dictionary<string, OldEvent> _old = new(StringComparer.Ordinal);                // record key -> old event
    private readonly Dictionary<string, List<OldRel>> _rels = new(StringComparer.Ordinal);           // event entity -> invitations and the operator's participation
    private readonly Dictionary<string, string> _status = new(StringComparer.Ordinal);               // record key -> added | changed | unchanged

    private readonly CalendarPlan _plan = new();
    private readonly JsonArray _ops = new();
    private readonly JsonArray _records = new();
    private readonly Dictionary<string, string> _nameRef = new(StringComparer.Ordinal);              // email -> $ref of its name statement
    private readonly Dictionary<string, (string Name, string Norm)> _newPeople = new(StringComparer.Ordinal);
    private int _refs;

    public CalendarPlanner(CalendarDoc doc, List<CalEvent> events, ImportBaseline baseline, bool complete, int maxAttendees,
        (string Email, string Entity)? op, string fileSha, string repoPath, string importKey, DateTime logged)
    {
        _doc = doc; _events = events; _baseline = baseline; _complete = complete; _max = maxAttendees; _operator = op;
        _fileSha = fileSha; _repoPath = repoPath; _importKey = importKey; _logged = logged;
        _source = doc.Source; _scope = "calendar:" + _source; _observed = doc.GeneratedOn;
        IndexBaseline();
        Classify();
    }

    public static string RecordKey(string source, string key) => $"{source}|{key}";

    // ── what is already there ───────────────────────────────────────────────────────────────────

    private void IndexBaseline()
    {
        foreach (var rec in _baseline.Records)
        {
            var marker = rec.Claims.FirstOrDefault(c => c.Predicate == MarkerPredicate && c.Scope == _scope && !c.RetractedAtD);
            if (marker is not null && rec.RecordKeys.Count > 0)
                _old[rec.RecordKeys[^1]] = new OldEvent(rec.EntityId, rec.RecordKeys[^1], rec.LastOriginal, marker.StatementId);
            foreach (var c in rec.Claims.Where(c => !c.RetractedAtD && c.Predicate is "invited_to" or "participated_in" && c.ValueKey.StartsWith("entity:", StringComparison.Ordinal)))
            {
                var ev = c.ValueKey[7..];
                if (!_rels.TryGetValue(ev, out var l)) _rels[ev] = l = [];
                l.Add(new OldRel(c.StatementId, rec.EntityId, c.Predicate));
            }
        }
    }

    // ── the relation model ──────────────────────────────────────────────────────────────────────

    private sealed record Rel(string Response, string Type);

    private bool IsOperator(string email) => _operator is { } o && o.Email == email;
    private bool OperatorParticipates(CalEvent e) => _operator is not null && e.MyResponse is "accepted" or "organizer";

    /// <summary>The invitations an event states: email to (response, type). Declined rows, resources, rows without an address and (but the operator) rows without a name never appear.</summary>
    private Dictionary<string, Rel> Desired(CalEvent e)
    {
        var d = new Dictionary<string, Rel>(StringComparer.Ordinal);
        if (e.AttendeeCount > _max) return d;
        foreach (var p in e.Invitees())
        {
            if (p.Response == "declined") continue;
            if (IsOperator(p.Email))
            {
                if (OperatorParticipates(e)) continue;                  // a participant, not a mere invitee
                d[p.Email] = new Rel(e.MyResponse, p.Type);
            }
            else if (p.Name is not null) d[p.Email] = new Rel(p.Response, p.Type);
        }
        return d;
    }

    /// <summary>The people an event needs an entity for: the organizer and, below the cap, the invited, each with a name.</summary>
    private List<CalPerson> People(CalEvent e)
    {
        var list = new List<CalPerson>();
        foreach (var p in e.Invitees())
        {
            if (IsOperator(p.Email) || p.Name is null) continue;
            if (e.AttendeeCount > _max && p.Type != "organizer") continue;
            list.Add(p);
        }
        return list;
    }

    // ── classification (pure, before any lookup) ────────────────────────────────────────────────

    private void Classify()
    {
        foreach (var e in _events)
        {
            var rk = RecordKey(_source, e.Key);
            if (!_old.TryGetValue(rk, out var old)) { _status[rk] = "added"; _plan.Added++; continue; }
            var rels = _rels.GetValueOrDefault(old.EntityId) ?? [];
            var sameCounts = rels.Count(r => r.Predicate == "invited_to") == Desired(e).Count
                             && rels.Any(r => r.Predicate == "participated_in") == OperatorParticipates(e);
            if (ImportJson.Canonical(old.LastOriginal) == ImportJson.Canonical(e.Original) && sameCounts) { _status[rk] = "unchanged"; _plan.Unchanged++; }
            else { _status[rk] = "changed"; _plan.Changed++; }
        }
        var present = _events.Select(e => RecordKey(_source, e.Key)).ToHashSet(StringComparer.Ordinal);
        _plan.Removed = _old.Keys.Count(k => !present.Contains(k));
    }

    private IEnumerable<CalEvent> Written => _events.Where(e => _status[RecordKey(_source, e.Key)] != "unchanged");

    /// <summary>Every person the planned events need an entity for, in order of first appearance, with the name written first.</summary>
    public List<CalPerson> PeopleNeeded()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<CalPerson>();
        foreach (var e in Written)
            foreach (var p in People(e))
                if (seen.Add(p.Email)) list.Add(p);
        return list;
    }

    /// <summary>The person entities of the invitations of events that may change: their addresses are read before planning.</summary>
    public List<string> OldRelationPeople() =>
        Written.Select(e => _old.GetValueOrDefault(RecordKey(_source, e.Key))).Where(o => o is not null)
            .SelectMany(o => _rels.GetValueOrDefault(o!.EntityId) ?? [])
            .Select(r => r.PersonEntity).Where(p => _operator is null || p != _operator.Value.Entity).Distinct(StringComparer.Ordinal).ToList();

    // ── the plan ────────────────────────────────────────────────────────────────────────────────

    /// <param name="names">Existing person entities by normalised name (only to PROPOSE identity links).</param>
    /// <param name="emailsOf">Addresses (lower case) the ledger holds for an entity: the candidates of <paramref name="names"/> and the invited of old events.</param>
    public CalendarPlan Plan(Dictionary<string, List<ExistingNamed>> names, Dictionary<string, HashSet<string>> emailsOf)
    {
        _plan.WithoutAttendeeList = _events.Count(e => e.AttendeeCount > _max || (e.AttendeeCount > 0 && e.Attendees.Count == 0));
        foreach (var e in Written) WriteEvent(e, emailsOf);
        if (_complete) RemoveAbsent();
        ProposeLinks(names, emailsOf);

        var meta = new JsonObject { ["source_file"] = _repoPath, ["source"] = _source, ["time_zone"] = _doc.TimeZone };
        var import = ImportJson.Envelope("calendar", _scope, _fileSha, _observed, _complete, _baseline.ImportIds.LastOrDefault(), meta, _records);
        _plan.HasOperations = _ops.Count > 0;
        _plan.Request = ImportJson.Request(_importKey, "import:" + _importKey, import, _ops, _logged, CalendarImport.Tool);
        return _plan;
    }

    private string NewRef(string prefix) => prefix + _refs++;

    private static JsonNode PersonRef(string email) => new JsonObject
    {
        ["key"] = new JsonObject { ["ns"] = EmailNs, ["key"] = email },
        ["create"] = new JsonObject { ["kind"] = "person", ["provisional"] = true },
    };

    private JsonObject Valid() => ImportJson.Valid(_observed);

    private JsonObject Claim(string op, JsonNode subject, string predicate, string text, string recordKey) => new()
    {
        ["op"] = op, ["subject"] = subject.DeepClone(), ["predicate"] = predicate, ["value"] = new JsonObject { ["text"] = text },
        ["qualifiers"] = new JsonObject { ["scope"] = _scope }, ["basis"] = "declared", ["certainty"] = "firm", ["valid"] = Valid(),
        ["evidence"] = new JsonArray(ImportJson.SourceRecordEvidence(recordKey)),
    };

    private JsonObject Retract(string statement, string recordKey, string reason)
    {
        _plan.RetractionsAdded++;
        return new JsonObject
        {
            ["op"] = "retract", ["target"] = statement, ["range"] = "whole", ["reason"] = reason,
            ["evidence"] = new JsonArray(ImportJson.SourceRecordEvidence(recordKey)),
        };
    }

    private static JsonObject Day(DateOnly d) => new() { ["precision"] = "day", ["date"] = ImportJson.Date(d) };

    public static string Summary(CalEvent e)
    {
        var parts = new List<string>();
        if (e.AllDay) parts.Add(e.Start == e.End ? "all day" : "all day until " + e.End);
        else
        {
            var days = e.EndDay.DayNumber - e.StartDay.DayNumber;
            parts.Add($"{e.Start[11..]}–{e.End[11..]}" + (days > 0 ? $" (+{days} day{(days > 1 ? "s" : "")})" : ""));
        }
        if (e.Organizer?.Name is { } org) parts.Add("organizer " + org);
        if (e.AttendeeCount > 0) parts.Add($"{e.AttendeeCount} invited");
        if (!string.IsNullOrWhiteSpace(e.Location)) parts.Add(e.Location!.Trim());
        var s = string.Join(" · ", parts);
        return s.Length > 400 ? s[..400] : s;
    }

    private static string TitleOf(CalEvent e)
    {
        var t = e.Title.Trim();
        return t.Length == 0 ? "(untitled)" : t.Length > 500 ? t[..500] : t;
    }

    private void WriteEvent(CalEvent e, Dictionary<string, HashSet<string>> emailsOf)
    {
        var rk = RecordKey(_source, e.Key);
        var added = _status[rk] == "added";
        _old.TryGetValue(rk, out var old);
        _records.Add(new JsonObject { ["key"] = rk, ["path"] = $"events[{e.Index}]", ["original"] = e.Original.DeepClone() });
        var desired = Desired(e);

        // 1. what the event no longer states ends (before the event operation, so a participation that must be re-dated is not found as live)
        var keep = new HashSet<string>(StringComparer.Ordinal);
        var participantsNeeded = OperatorParticipates(e);
        if (old is not null)
        {
            var oldEv = CalendarDoc.TryParseEvent(old.LastOriginal);
            var sameDay = oldEv is not null && oldEv.StartDay == e.StartDay;
            var oldDesired = oldEv is null ? new Dictionary<string, Rel>() : Desired(oldEv);
            foreach (var r in _rels.GetValueOrDefault(old.EntityId) ?? [])
            {
                if (r.Predicate == "participated_in")
                {
                    if (sameDay && OperatorParticipates(e)) participantsNeeded = false;
                    else _ops.Add(Retract(r.Statement, rk, "calendar import: participation changed"));
                    continue;
                }
                var email = r.PersonEntity == _operator?.Entity ? _operator.Value.Email
                    : emailsOf.GetValueOrDefault(r.PersonEntity)?.FirstOrDefault(oldDesired.ContainsKey);
                if (sameDay && email is not null && desired.TryGetValue(email, out var nr) && oldDesired.TryGetValue(email, out var orl) && nr == orl) keep.Add(email);
                else _ops.Add(Retract(r.Statement, rk, "calendar import: invitation changed"));
            }
        }

        // 2. the event
        var evRef = NewRef("$e");
        var ev = new JsonObject
        {
            ["op"] = "event", ["ref"] = evRef, ["key"] = new JsonObject { ["ns"] = EventNs, ["key"] = rk }, ["kind"] = "meeting",
            ["occurred"] = e.AllDay ? new JsonObject { ["at"] = e.Start, ["precision"] = "day" } : new JsonObject { ["at"] = e.Start, ["precision"] = "minute" },
            ["title"] = TitleOf(e), ["summary"] = Summary(e),
            ["evidence"] = new JsonArray(ImportJson.SourceRecordEvidence(rk)),
        };
        if (participantsNeeded) { ev["participants"] = new JsonArray(_operator!.Value.Entity); _plan.StatementsAdded++; }
        _ops.Add(ev);

        // 3. the marker that lets the next import find the event again
        if (added)
        {
            _ops.Add(Claim("assert", JsonValue.Create(evRef)!, MarkerPredicate, _source, rk));
            _plan.StatementsAdded++;
        }
        else
        {
            _ops.Add(new JsonObject { ["op"] = "add_evidence", ["target"] = old!.MarkerStatement, ["evidence"] = new JsonArray(ImportJson.SourceRecordEvidence(rk)) });
            _plan.EvidenceAdded++;
        }

        // 4. the people (once per file), 5. their invitations
        foreach (var p in People(e))
            if (!_nameRef.ContainsKey(p.Email))
            {
                var nameRef = NewRef("$n");
                _nameRef[p.Email] = nameRef;
                _plan.PersonOp[p.Email] = _ops.Count;
                var name = Claim("assert", PersonRef(p.Email), "name", p.Name!, rk);
                name["ref"] = nameRef;
                _ops.Add(name);
                _ops.Add(Claim("assert", PersonRef(p.Email), "email", p.Email, rk));
                _plan.StatementsAdded += 2;
                _newPeople[p.Email] = (p.Name!, MemNorm.Norm(p.Name)!);
            }
        foreach (var (email, rel) in desired)
        {
            if (keep.Contains(email)) continue;
            _ops.Add(new JsonObject
            {
                ["op"] = "relate", ["subject"] = IsOperator(email) ? JsonValue.Create(_operator!.Value.Entity) : PersonRef(email), ["predicate"] = "invited_to", ["object"] = evRef,
                ["qualifiers"] = new JsonObject { ["scope"] = _scope, ["response"] = rel.Response, ["type"] = rel.Type },
                ["basis"] = "observed", ["certainty"] = "firm",
                ["valid"] = new JsonObject { ["from"] = Day(e.StartDay), ["to"] = Day(e.StartDay) },
                ["evidence"] = new JsonArray(ImportJson.SourceRecordEvidence(rk)),
            });
            _plan.StatementsAdded++;
        }
    }

    /// <summary>A complete file: an event that was carried and is no longer in it is withdrawn, its marker and invitations retracted.</summary>
    private void RemoveAbsent()
    {
        var present = _events.Select(e => RecordKey(_source, e.Key)).ToHashSet(StringComparer.Ordinal);
        foreach (var old in _old.Values.Where(o => !present.Contains(o.RecordKey)).OrderBy(o => o.RecordKey, StringComparer.Ordinal))
        {
            var absent = old.RecordKey + "|absent";
            _records.Add(new JsonObject { ["key"] = absent, ["path"] = "events", ["original"] = new JsonObject { ["absent"] = true, ["of"] = old.RecordKey } });
            foreach (var r in _rels.GetValueOrDefault(old.EntityId) ?? [])
                _ops.Add(Retract(r.Statement, absent, "calendar import: event absent from a complete file"));
            _ops.Add(Retract(old.MarkerStatement, absent, "calendar import: event absent from a complete file"));
            _ops.Add(new JsonObject { ["op"] = "event", ["id"] = old.EntityId, ["void"] = true });
        }
    }

    /// <summary>Equal normalised names only PROPOSE <c>same_as</c> (tentative, proposed, inferred): against existing persons, and between the new ones.</summary>
    private void ProposeLinks(Dictionary<string, List<ExistingNamed>> names, Dictionary<string, HashSet<string>> emailsOf)
    {
        var earlier = new List<(string Email, string Norm)>();
        foreach (var (email, (_, norm)) in _newPeople)
        {
            var existing = names.GetValueOrDefault(norm) ?? [];
            // somebody with this very address already carries this name: the person is not new, its links were proposed when it was
            var known = existing.Any(c => emailsOf.GetValueOrDefault(c.EntityId)?.Contains(email) == true);
            if (!known)
            {
                foreach (var c in existing)
                    AddLink(JsonValue.Create(c.EntityId)!, PersonRef(email), c.NameStatementId, _nameRef[email]);
                foreach (var o in earlier.Where(o => o.Norm == norm))
                    AddLink(PersonRef(o.Email), PersonRef(email), _nameRef[o.Email], _nameRef[email]);
            }
            earlier.Add((email, norm));
        }
    }

    private void AddLink(JsonNode a, JsonNode b, string premiseA, string premiseB)
    {
        _ops.Add(new JsonObject
        {
            ["op"] = "relate", ["subject"] = a.DeepClone(), ["predicate"] = "same_as", ["object"] = b.DeepClone(),
            ["basis"] = "inferred", ["certainty"] = "tentative", ["review"] = "proposed",
            ["evidence"] = new JsonArray(ImportJson.Inference([premiseA, premiseB], "equal normalised full name")),
        });
        _plan.StatementsAdded++;
        _plan.CandidateLinks++;
    }
}

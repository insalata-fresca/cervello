using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

internal sealed record RangeSpec(bool Whole, DateOnly? From, DateOnly? To)
{
    public RangeSet Set => Whole ? RangeSet.Whole() : RangeSet.Of(From, To);

    public static RangeSpec Parse(JsonNode? n, string path)
    {
        if (n is null) return new(true, null, null);
        if (n is JsonValue v && v.TryGetValue<string>(out var s)) return s == "whole" ? new(true, null, null) : throw Check.Bad("invalid_field", path, "must be \"whole\" or {from, to}");
        if (n is not JsonObject o) throw Check.Bad("invalid_field", path, "must be \"whole\" or {from, to}");
        Check.OnlyKeys(o, path, "from", "to");
        var from = Check.Date(o, "from", path, false);
        var to = Check.Date(o, "to", path, false);
        if (from is not null && to is not null && from >= to) throw Check.Bad("invalid_field", path, "from must be before to (half-open range)");
        return from is null && to is null ? new(true, null, null) : new(false, from, to);
    }
}

internal abstract class OpSpec
{
    public int Index;
    public string Name = "";
    public string Path => $"operations[{Index}]";
    public string? RefName;
    /// <summary>Validated evidence entries of the operation; null when the key is absent (the batch default applies).</summary>
    public List<JsonObject>? Evidence;
}

internal sealed class AssertSpec : OpSpec
{
    public JsonNode Subject = null!;
    public string Predicate = "";
    public string? PredicateNormalised;
    public string ValueKind = "text";
    public JsonNode? ValueNode;                    // entity ref | literal | text (string)
    public JsonObject Qualifiers = new();
    public string Polarity = "affirmed", Basis = "declared", Certainty = "firm";
    public ValidTime Valid = ValidTime.Default;
    public string? ReviewOverride;
    public bool IsReplacement;
}

internal sealed class CorrectSpec : OpSpec { public string Target = ""; public AssertSpec Replacement = null!; public RangeSpec Range = new(true, null, null); }
internal sealed class RetractSpec : OpSpec { public string Target = ""; public RangeSpec Range = new(true, null, null); public string? Reason; }
internal sealed class MergeSpec : OpSpec { public JsonNode A = null!, B = null!; public string? Reason; }
internal sealed class SplitSpec : OpSpec { public string? Link; public JsonNode? A, B; }
internal sealed class ReviewSpec : OpSpec { public List<string> Targets = new(); public string State = ""; public string? Reason; }
internal sealed class AddEvidenceSpec : OpSpec { public string Target = ""; }
internal sealed class UndoSpec : OpSpec { public long ChangeSet; public List<(string Retraction, RangeSpec Range)> Limits = new(); }

internal sealed class EventSpec : OpSpec
{
    public string? Id; public (string Ns, string Key)? Key; public string Kind = "";
    public DateTime? At; public string Prec = "unknown"; public string Title = ""; public string? Summary;
    public JsonObject? Document; public List<JsonNode> Participants = new(); public JsonNode? Locator; public bool Void;
    public bool ParticipantsComplete;
    /// <summary>Entities the event concerns without taking part in it (contract 15.1): one <c>about</c> statement each, additive.</summary>
    public List<JsonNode> About = new();
    public bool HasOccurred, HasKind, HasTitle, HasSummary, HasLocator, HasVoid;
}

internal static class Specs
{
    private static readonly string[] OpNames = ["assert", "relate", "correct", "retract", "merge", "split", "review", "undo", "event", "add_evidence"];

    public static List<OpSpec> ParseOperations(JsonArray ops)
    {
        var refs = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<OpSpec>();
        for (var i = 0; i < ops.Count; i++)
        {
            var path = $"operations[{i}]";
            if (ops[i] is not JsonObject o) throw Check.Bad("invalid_field", path, "must be an object");
            var name = Check.Str(o, "op", path, true, 1, 20)!;
            if (!OpNames.Contains(name)) throw Check.Bad("invalid_field", path + ".op", "unknown operation");
            OpSpec spec = name switch
            {
                "assert" or "relate" => ParseAssert(o, path, name == "relate", false),
                "correct" => ParseCorrect(o, path),
                "retract" => ParseRetract(o, path),
                "merge" => ParseMerge(o, path),
                "split" => ParseSplit(o, path),
                "review" => ParseReview(o, path),
                "undo" => ParseUndo(o, path),
                "add_evidence" => ParseAddEvidence(o, path),
                _ => ParseEvent(o, path),
            };
            spec.Index = i; spec.Name = name;
            spec.RefName = Check.Str(o, "ref", path, false, 2, 41, Check.RefName);
            if (spec.RefName is not null && !refs.Add(spec.RefName)) throw Check.Bad("invalid_field", path + ".ref", "a ref is defined twice");
            list.Add(spec);
        }
        if (list.Any(x => x is UndoSpec) && list.Count != 1) throw Check.Bad("undo_must_be_alone", "operations", "an undo must be the only operation of its batch");
        return list;
    }

    private static T WithEvidence<T>(T spec, JsonObject o, string path) where T : OpSpec
    {
        spec.Evidence = Check.Arr(o, "evidence", path, false, 0, 10) is { } a ? ParseEvidence(a, Check.Join(path, "evidence")) : null;
        return spec;
    }

    private static AssertSpec ParseAssert(JsonObject o, string path, bool relate, bool replacement)
    {
        var allowed = new List<string> { "op", "ref", "subject", "predicate", "qualifiers", "basis", "certainty", "valid", "polarity", "evidence", "review" };
        allowed.Add(relate ? "object" : "value");
        if (replacement) { allowed.Remove("op"); allowed.Remove("ref"); allowed.Add("value"); allowed.Add("object"); }
        Check.OnlyKeys(o, path, allowed.ToArray());
        var s = new AssertSpec { IsReplacement = replacement };
        s.Subject = Check.Get(o, "subject") ?? (replacement ? null! : throw Check.Bad("missing_field", path + ".subject", "required"));
        var pred = Check.Str(o, "predicate", path, !replacement, 1, 80);
        if (pred is not null) NormalisePredicate(pred, path, s);
        s.Qualifiers = Check.Obj(o, "qualifiers", path) ?? new JsonObject();
        if (Wire.Canon(s.Qualifiers).Length > 4096) throw Check.Bad("too_large", path + ".qualifiers", "qualifiers exceed 4 KiB");
        if (s.Qualifiers["scope"] is { } sc && !(sc is JsonValue sv && sv.TryGetValue<string>(out _))) throw Check.Bad("invalid_field", path + ".qualifiers.scope", "must be a string");
        if (s.Qualifiers["preferred"] is { } pf && !(pf is JsonValue pv && pv.TryGetValue<bool>(out _))) throw Check.Bad("invalid_field", path + ".qualifiers.preferred", "must be true or false");
        s.Polarity = Check.Str(o, "polarity", path, false, 1, 10) ?? "affirmed";
        if (s.Polarity is not ("affirmed" or "negated")) throw Check.Bad("invalid_field", path + ".polarity", "must be affirmed or negated");
        s.Basis = Check.Str(o, "basis", path, !replacement, 1, 10) ?? "declared";
        if (s.Basis is not ("declared" or "observed" or "inferred")) throw Check.Bad("invalid_field", path + ".basis", "must be declared, observed or inferred");
        s.Certainty = Check.Str(o, "certainty", path, false, 1, 10) ?? "firm";
        if (s.Certainty is not ("firm" or "likely" or "tentative" or "doubtful")) throw Check.Bad("invalid_field", path + ".certainty", "must be firm, likely, tentative or doubtful");
        s.Valid = ValidTime.Parse(Check.Obj(o, "valid", path), path + ".valid");
        s.ReviewOverride = Check.Str(o, "review", path, false, 1, 10);
        if (s.ReviewOverride is not null && s.ReviewOverride is not ("proposed" or "accepted")) throw Check.Bad("invalid_field", path + ".review", "must be proposed or accepted");
        // value
        var vn = Check.Get(o, "value");
        var on = Check.Get(o, "object");
        if (relate || on is not null)
        {
            if (vn is not null || (!relate && !replacement)) throw Check.Bad("invalid_field", path + (relate ? ".value" : ".object"), relate ? "relate takes object" : "assert takes value");
            if (on is null) throw Check.Bad("missing_field", path + ".object", "required");
            s.ValueKind = "entity"; s.ValueNode = on;
        }
        else if (vn is not null) ParseValue(vn, path + ".value", s);
        else throw Check.Bad("missing_field", path + ".value", "required");
        return WithEvidence(s, o, path);
    }

    private static void NormalisePredicate(string pred, string path, AssertSpec s)
    {
        var norm = pred.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        if (!Check.PredicateName.IsMatch(norm) || norm.Length > 80) throw Check.Bad("invalid_field", path + ".predicate", "must match ^[a-z][a-z0-9_]*(\\.[a-z][a-z0-9_]*)*$");
        if (norm != pred) s.PredicateNormalised = norm;
        s.Predicate = norm;
    }

    private static void ParseValue(JsonNode vn, string path, AssertSpec s)
    {
        if (vn is not JsonObject v) throw Check.Bad("invalid_field", path, "must be an object with one of entity, literal, text, unknown, none");
        Check.OnlyKeys(v, path, "entity", "literal", "text", "unknown", "none");
        if (v.Count != 1) throw Check.Bad("invalid_field", path, "exactly one of entity, literal, text, unknown, none");
        var kv = v.First();
        switch (kv.Key)
        {
            case "entity": s.ValueKind = "entity"; s.ValueNode = kv.Value ?? throw Check.Bad("invalid_field", path + ".entity", "must not be null"); break;
            case "literal":
                if (kv.Value is null) throw Check.Bad("invalid_field", path + ".literal", "must not be null");
                s.ValueKind = "literal"; s.ValueNode = kv.Value; break;
            case "text":
                s.ValueKind = "text"; s.ValueNode = JsonValue.Create(Check.Str(v, "text", path, true, 1, 20000)); break;
            default:
                if (Check.Bool(v, kv.Key, path, true) != true) throw Check.Bad("invalid_field", path + "." + kv.Key, "must be true");
                s.ValueKind = kv.Key; break;
        }
    }

    private static CorrectSpec ParseCorrect(JsonObject o, string path)
    {
        Check.OnlyKeys(o, path, "op", "ref", "target", "replacement", "range", "evidence", "reason");
        var s = new CorrectSpec
        {
            Target = Check.Str(o, "target", path, true, 2, 60)!,
            Range = RangeSpec.Parse(Check.Get(o, "range"), path + ".range"),
        };
        var rep = Check.Obj(o, "replacement", path, true)!;
        s.Replacement = ParseAssert(rep, path + ".replacement", false, true);
        return WithEvidence(s, o, path);
    }

    private static RetractSpec ParseRetract(JsonObject o, string path)
    {
        Check.OnlyKeys(o, path, "op", "ref", "target", "range", "reason", "evidence");
        return WithEvidence(new RetractSpec
        {
            Target = Check.Str(o, "target", path, true, 2, 60)!,
            Range = RangeSpec.Parse(Check.Get(o, "range"), path + ".range"),
            Reason = Check.Str(o, "reason", path, false, 1, 500),
        }, o, path);
    }

    private static MergeSpec ParseMerge(JsonObject o, string path)
    {
        Check.OnlyKeys(o, path, "op", "ref", "a", "b", "reason", "evidence");
        return WithEvidence(new MergeSpec { A = Check.Get(o, "a") ?? throw Check.Bad("missing_field", path + ".a", "required"), B = Check.Get(o, "b") ?? throw Check.Bad("missing_field", path + ".b", "required"), Reason = Check.Str(o, "reason", path, false, 1, 500) }, o, path);
    }

    private static SplitSpec ParseSplit(JsonObject o, string path)
    {
        Check.OnlyKeys(o, path, "op", "ref", "link", "a", "b", "reason", "evidence");
        var s = new SplitSpec { Link = Check.Str(o, "link", path, false, 2, 60), A = Check.Get(o, "a"), B = Check.Get(o, "b") };
        if ((s.Link is null) && (s.A is null || s.B is null)) throw Check.Bad("missing_field", path, "give link, or a and b");
        if (s.Link is not null && (s.A is not null || s.B is not null)) throw Check.Bad("invalid_field", path, "give link, or a and b, not both");
        return WithEvidence(s, o, path);
    }

    private static ReviewSpec ParseReview(JsonObject o, string path)
    {
        Check.OnlyKeys(o, path, "op", "ref", "target", "targets", "state", "reason", "evidence");
        var s = new ReviewSpec { State = Check.Str(o, "state", path, true, 1, 10)!, Reason = Check.Str(o, "reason", path, false, 1, 500) };
        if (s.State is not ("accepted" or "rejected" or "proposed")) throw Check.Bad("invalid_field", path + ".state", "must be accepted, rejected or proposed");
        var one = Check.Str(o, "target", path, false, 2, 60);
        var many = Check.Arr(o, "targets", path, false, 1, 200);
        if ((one is null) == (many is null)) throw Check.Bad(one is null ? "missing_field" : "invalid_field", path, "give target or targets");
        if (one is not null) s.Targets.Add(one);
        else foreach (var t in many!) s.Targets.Add(t is JsonValue v && v.TryGetValue<string>(out var str) && str.Length >= 2 ? str : throw Check.Bad("invalid_field", path + ".targets", "must be statement ids"));
        s.Targets = s.Targets.Distinct(StringComparer.Ordinal).ToList();
        return WithEvidence(s, o, path);
    }

    private static AddEvidenceSpec ParseAddEvidence(JsonObject o, string path)
    {
        Check.OnlyKeys(o, path, "op", "ref", "target", "evidence");
        var s = WithEvidence(new AddEvidenceSpec { Target = Check.Str(o, "target", path, true, 2, 60)! }, o, path);
        if (s.Evidence is null or { Count: 0 }) throw Check.Bad("evidence_required", path + ".evidence", "add_evidence needs at least one evidence entry");
        return s;
    }

    private static UndoSpec ParseUndo(JsonObject o, string path)
    {
        Check.OnlyKeys(o, path, "op", "ref", "change_set", "restore_limits", "evidence");
        var s = new UndoSpec { ChangeSet = Check.Int(o, "change_set", path, true, 1, long.MaxValue)!.Value };
        if (Check.Arr(o, "restore_limits", path, false, 0, 200) is { } lim)
            for (var i = 0; i < lim.Count; i++)
            {
                var p = $"{path}.restore_limits[{i}]";
                if (lim[i] is not JsonObject l) throw Check.Bad("invalid_field", p, "must be an object");
                Check.OnlyKeys(l, p, "retraction", "range");
                s.Limits.Add((Check.Str(l, "retraction", p, true, 2, 60)!, RangeSpec.Parse(Check.Get(l, "range") ?? throw Check.Bad("missing_field", p + ".range", "required"), p + ".range")));
            }
        return WithEvidence(s, o, path);
    }

    private static EventSpec ParseEvent(JsonObject o, string path)
    {
        Check.OnlyKeys(o, path, "op", "ref", "id", "key", "kind", "occurred", "title", "summary", "document", "participants", "participants_complete", "about", "locator", "void", "evidence");
        var s = new EventSpec { Id = Check.Str(o, "id", path, false, 34, 34) };
        if (Check.Obj(o, "key", path) is { } k)
        {
            Check.OnlyKeys(k, path + ".key", "ns", "key");
            s.Key = (Check.Str(k, "ns", path + ".key", true, 1, 80)!, Check.Str(k, "key", path + ".key", true, 1, 400)!);
        }
        if (s.Id is not null && s.Key is not null) throw Check.Bad("invalid_field", path, "give id or key, not both");
        s.HasVoid = o.ContainsKey("void");
        s.Void = Check.Bool(o, "void", path) ?? false;
        s.ParticipantsComplete = Check.Bool(o, "participants_complete", path) ?? false;
        s.HasKind = o.ContainsKey("kind"); s.HasTitle = o.ContainsKey("title"); s.HasSummary = o.ContainsKey("summary"); s.HasLocator = o.ContainsKey("locator");
        s.Kind = Check.Str(o, "kind", path, false, 1, 40, Check.KindName) ?? "";
        s.Title = Check.Str(o, "title", path, false, 1, 500) ?? "";
        s.Summary = Check.Str(o, "summary", path, false, 0, 20000);
        s.Locator = Check.Get(o, "locator");
        if (s.Locator is not null && s.Locator is not JsonObject) throw Check.Bad("invalid_field", path + ".locator", "must be an object");
        if (Check.Obj(o, "occurred", path) is { } oc)
        {
            s.HasOccurred = true;
            Check.OnlyKeys(oc, path + ".occurred", "at", "precision");
            s.Prec = Check.Str(oc, "precision", path + ".occurred", true, 1, 10)!;
            if (s.Prec is not ("minute" or "day" or "month" or "year" or "unknown")) throw Check.Bad("invalid_field", path + ".occurred.precision", "must be minute, day, month, year or unknown");
            if (s.Prec == "unknown") { if (oc.ContainsKey("at")) throw Check.Bad("invalid_field", path + ".occurred.at", "not allowed with precision unknown"); }
            else
            {
                var at = Check.Str(oc, "at", path + ".occurred", true, 4, 19)!;
                s.At = ParseAt(at, s.Prec) ?? throw Check.Bad("invalid_field", path + ".occurred.at", "does not fit the precision");
            }
        }
        s.Document = Check.Obj(o, "document", path);
        if (s.Document is not null) { Check.OnlyKeys(s.Document, path + ".document", "archive_path", "sha256"); DocParts(s.Document, path + ".document"); }
        if (Check.Arr(o, "participants", path, false, 0, 200) is { } ps)
            foreach (var p in ps) s.Participants.Add(p ?? throw Check.Bad("invalid_field", path + ".participants", "must not hold null"));
        if (Check.Arr(o, "about", path, false, 0, 50) is { } ab)
            foreach (var a in ab) s.About.Add(a ?? throw Check.Bad("invalid_field", path + ".about", "must not hold null"));
        return WithEvidence(s, o, path);
    }

    private static DateTime? ParseAt(string at, string prec)
    {
        var f = System.Globalization.CultureInfo.InvariantCulture;
        var ok = System.Globalization.DateTimeStyles.None;
        if (prec == "minute")
            return DateTime.TryParseExact(at, new[] { "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss" }, f, ok, out var m) ? m : null;
        if (prec == "day")
            return DateTime.TryParseExact(at, new[] { "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss" }, f, ok, out var d) ? d.Date : null;
        if (prec == "month")
            return DateTime.TryParseExact(at, new[] { "yyyy-MM", "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm" }, f, ok, out var mo) ? new DateTime(mo.Year, mo.Month, 1) : null;
        return DateTime.TryParseExact(at, new[] { "yyyy", "yyyy-MM", "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm" }, f, ok, out var y) ? new DateTime(y.Year, 1, 1) : null;
    }

    public static (string Path, string Sha) DocParts(JsonObject doc, string path) =>
        (Check.Str(doc, "archive_path", path, true, 1, 1000)!,
         Check.Str(doc, "sha256", path, true, 64, 64, new System.Text.RegularExpressions.Regex("^[0-9a-f]{64}$"))!);

    // ── evidence ─────────────────────────────────────────────────────────────────────────
    public static List<JsonObject> ParseEvidence(JsonArray a, string path)
    {
        var list = new List<JsonObject>();
        for (var i = 0; i < a.Count; i++)
        {
            var p = $"{path}[{i}]";
            if (a[i] is not JsonObject e) throw Check.Bad("invalid_field", p, "must be an object");
            var kind = Check.Str(e, "kind", p, true, 1, 30)!;
            switch (kind)
            {
                case "operator_statement":
                    Check.OnlyKeys(e, p, "kind", "wording", "said_at", "interface");
                    Check.Str(e, "wording", p, true, 1, 2000); Check.Date(e, "said_at", p, true); break;
                case "document_span":
                    Check.OnlyKeys(e, p, "kind", "document", "locator");
                    var doc = Check.Obj(e, "document", p);
                    var loc = Check.Obj(e, "locator", p);
                    if (doc is null || loc is null) throw Check.Bad("evidence_required", p, "a document span needs the document revision (archive_path and sha256) and a locator");
                    Check.OnlyKeys(doc, p + ".document", "archive_path", "sha256"); DocParts(doc, p + ".document");
                    if (loc.Count == 0) throw Check.Bad("evidence_required", p + ".locator", "the locator must not be empty");
                    break;
                case "reference":
                    Check.OnlyKeys(e, p, "kind", "ref", "limitation");
                    Check.Str(e, "ref", p, true, 1, 2000);
                    if (Check.Str(e, "limitation", p, false, 1, 500) is null) throw Check.Bad("evidence_required", p + ".limitation", "a reference states what it does not establish");
                    break;
                case "agent_inference":
                    Check.OnlyKeys(e, p, "kind", "premises", "rationale");
                    var pr = Check.Arr(e, "premises", p, true, 1, 50)!;
                    foreach (var x in pr) if (!(x is JsonValue v && v.TryGetValue<string>(out var sid) && (Wire.TryParse(sid, Wire.Statement, out _) || Check.RefName.IsMatch(sid)))) throw Check.Bad("invalid_field", p + ".premises", "must be statement ids");
                    Check.Str(e, "rationale", p, true, 1, 500); break;
                case "source_record":
                    Check.OnlyKeys(e, p, "kind", "record_key");
                    Check.Str(e, "record_key", p, true, 1, 1000); break;
                default: throw Check.Bad("invalid_field", p + ".kind", "unknown evidence kind");
            }
            list.Add(e);
        }
        return list;
    }
}

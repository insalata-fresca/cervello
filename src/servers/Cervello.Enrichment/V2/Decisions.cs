using System.Text;
using System.Text.Json;

namespace Cervello.Enrichment.V2;

public sealed record SpeakerDecision(string Speaker, string? Slug, string Name);
public sealed record BlockOverride(int Block, string Speaker);
public sealed record Replacement(string Find, string Replace, IReadOnlyList<int>? Blocks, bool CaseSensitive);
public sealed record AliasDecision(string Slug, string Alias);
public sealed record EventDecision(string Kind, string Title, string Text, string At, IReadOnlyList<string> People)
{
    /// <summary>The <c>about</c> references (contract 15.3), distinct and in ordinal order; resolved to entities at render (check) and at commit.</summary>
    public IReadOnlyList<string> About { get; init; } = [];
}

/// <summary>The decisions of <c>cervello_transcript_save</c> in canonical form (contract 2.6): every default materialised.</summary>
public sealed record Decisions(
    string TranscriptId,
    IReadOnlyList<SpeakerDecision> Speakers,
    IReadOnlyList<BlockOverride> BlockOverrides,
    IReadOnlyList<Replacement> Replacements,
    IReadOnlyList<string> Participants,
    IReadOnlyList<string> ParticipantsUnresolved,
    IReadOnlyList<AliasDecision> Aliases,
    string? Summary,
    IReadOnlyList<EventDecision> Events)
{
    /// <summary>Final participants: <c>participants</c> in the given order, then every speaker slug not already present.</summary>
    public IReadOnlyList<string> FinalParticipants()
    {
        var list = Participants.ToList();
        foreach (var s in Speakers)
            if (s.Slug is not null && !list.Contains(s.Slug, StringComparer.Ordinal)) list.Add(s.Slug);
        return list;
    }
}

/// <summary>Validation context for decisions: what exists in the transcript and in the people store.</summary>
public sealed record DecisionsContext(int BlockCount, ISet<string> RawKeys, string RecordedAt, Func<string, bool> PersonExists);

/// <summary>Parser, validator (every violation reported) and canonical serialiser of the decisions sidecar.</summary>
public static class DecisionsFile
{
    public const int MaxBytes = 131072;
    private static readonly string[] AllowedKinds = ["decision", "commitment", "note", "event"];

    public static string FoldSummary(string s)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (i < s.Length)
        {
            if (s[i] is '\r' or '\n')
            {
                while (sb.Length > 0 && (sb[^1] == ' ' || sb[^1] == '\t')) sb.Length--;
                while (i < s.Length && (s[i] is '\r' or '\n' or ' ' or '\t')) i++;
                sb.Append(' ');
                continue;
            }
            sb.Append(s[i++]);
        }
        return sb.ToString().Trim();
    }

    public static Decisions? Parse(JsonElement root, DecisionsContext ctx, V2Problems problems)
    {
        if (root.ValueKind != JsonValueKind.Object) { problems.Add("decisions", "must be an object"); return null; }
        if (Encoding.UTF8.GetByteCount(root.GetRawText()) > MaxBytes) problems.Add("decisions", $"larger than {MaxBytes} bytes");

        var known = new HashSet<string>(StringComparer.Ordinal)
        { "version", "transcript_id", "speakers", "block_overrides", "replacements", "participants", "participants_unresolved", "aliases", "summary", "events" };
        foreach (var p in root.EnumerateObject())
            if (!known.Contains(p.Name)) problems.Add(p.Name, "unknown key");

        if (!root.TryGetProperty("version", out var ver) || ver.ValueKind != JsonValueKind.Number || !ver.TryGetInt32(out var vn) || vn != 1)
            problems.Add("version", "must be 1");
        string id = "";
        if (!root.TryGetProperty("transcript_id", out var tid) || tid.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(tid.GetString()))
            problems.Add("transcript_id", "required");
        else
        {
            id = tid.GetString()!;
        }

        // speakers
        var speakers = new List<SpeakerDecision>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (e, i) in Items(root, "speakers", problems))
        {
            var path = $"speakers[{i}]";
            if (e.ValueKind != JsonValueKind.Object) { problems.Add(path, "must be an object"); continue; }
            Unknown(e, path, ["speaker", "slug", "name"], problems);
            var sp = Str(e, "speaker");
            var name = Str(e, "name");
            var slug = Str(e, "slug");
            var validKey = sp is not null && (ctx.RawKeys.Contains(sp) || IsExtraKey(sp));
            if (!validKey) problems.Add($"{path}.speaker", "must be a raw speaker key present in the text, \"0\" for unlabelled blocks, or an extra key x1, x2, ...");
            else if (!keys.Add(sp!)) problems.Add($"{path}.speaker", "duplicate speaker key");
            if (name is null || name.Trim().Length is < 1 or > 120 || name.Contains('\n', StringComparison.Ordinal))
                problems.Add($"{path}.name", "required, 1..120 characters, single line");
            if (slug is not null && !ctx.PersonExists(slug)) problems.Add($"{path}.slug", "unknown person");
            if (sp is not null && name is not null) speakers.Add(new SpeakerDecision(sp, slug, name.Trim()));
        }

        // block overrides
        var overrides = new List<BlockOverride>();
        foreach (var (e, i) in Items(root, "block_overrides", problems))
        {
            var path = $"block_overrides[{i}]";
            if (e.ValueKind != JsonValueKind.Object) { problems.Add(path, "must be an object"); continue; }
            Unknown(e, path, ["block", "speaker"], problems);
            int? block = e.TryGetProperty("block", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt32(out var bi) ? bi : null;
            var sp = Str(e, "speaker");
            if (block is null || block < 1 || block > ctx.BlockCount) problems.Add($"{path}.block", $"out of range 1..{ctx.BlockCount}");
            if (sp is null || !keys.Contains(sp)) problems.Add($"{path}.speaker", "must be a speakers[].speaker key");
            if (block is not null && sp is not null) overrides.Add(new BlockOverride(block.Value, sp));
        }

        // replacements
        var reps = new List<Replacement>();
        var repItems = Items(root, "replacements", problems).ToList();
        if (repItems.Count > 200) problems.Add("replacements", "at most 200");
        foreach (var (e, i) in repItems)
        {
            var path = $"replacements[{i}]";
            if (e.ValueKind != JsonValueKind.Object) { problems.Add(path, "must be an object"); continue; }
            Unknown(e, path, ["find", "replace", "blocks", "case_sensitive"], problems);
            var find = Str(e, "find");
            var rep = Str(e, "replace");
            if (find is null || find.Length is < 1 or > 200) problems.Add($"{path}.find", "required, 1..200 characters");
            if (rep is null || rep.Length > 200) problems.Add($"{path}.replace", "required, 0..200 characters");
            List<int>? blocks = null;
            if (e.TryGetProperty("blocks", out var bl) && bl.ValueKind != JsonValueKind.Null)
            {
                if (bl.ValueKind != JsonValueKind.Array) problems.Add($"{path}.blocks", "must be an array");
                else
                {
                    blocks = [];
                    var k = 0;
                    foreach (var n in bl.EnumerateArray())
                    {
                        if (n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var v) || v < 1 || v > ctx.BlockCount)
                            problems.Add($"{path}.blocks[{k}]", $"out of range 1..{ctx.BlockCount}");
                        else blocks.Add(v);
                        k++;
                    }
                }
            }
            var cs = true;
            if (e.TryGetProperty("case_sensitive", out var c) && c.ValueKind != JsonValueKind.Null)
            {
                if (c.ValueKind is JsonValueKind.True or JsonValueKind.False) cs = c.GetBoolean();
                else problems.Add($"{path}.case_sensitive", "must be a boolean");
            }
            if (find is not null && rep is not null) reps.Add(new Replacement(find, rep, blocks, cs));
        }

        // participants
        var participants = new List<string>();
        if (!root.TryGetProperty("participants", out var pa) || pa.ValueKind != JsonValueKind.Array)
            problems.Add("participants", "required array (may be empty)");
        else
        {
            var n = 0;
            foreach (var e in pa.EnumerateArray())
            {
                var s = e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                if (s is null || !ctx.PersonExists(s)) problems.Add($"participants[{n}]", "unknown person");
                else participants.Add(s);
                n++;
            }
            if (n > 30) problems.Add("participants", "at most 30");
        }

        var unresolved = new List<string>();
        if (root.TryGetProperty("participants_unresolved", out var pu) && pu.ValueKind != JsonValueKind.Null)
        {
            if (pu.ValueKind != JsonValueKind.Array) problems.Add("participants_unresolved", "must be an array of strings");
            else
            {
                var n = 0;
                foreach (var e in pu.EnumerateArray())
                {
                    var s = e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                    if (s is null || s.Trim().Length is < 1 or > 120 || s.Contains('\n', StringComparison.Ordinal))
                        problems.Add($"participants_unresolved[{n}]", "1..120 characters, single line");
                    else unresolved.Add(s.Trim());
                    n++;
                }
            }
        }

        // aliases
        var aliases = new List<AliasDecision>();
        foreach (var (e, i) in Items(root, "aliases", problems))
        {
            var path = $"aliases[{i}]";
            if (e.ValueKind != JsonValueKind.Object) { problems.Add(path, "must be an object"); continue; }
            Unknown(e, path, ["slug", "alias"], problems);
            var slug = Str(e, "slug");
            var alias = Str(e, "alias");
            if (slug is null || !ctx.PersonExists(slug)) problems.Add($"{path}.slug", "unknown person");
            if (alias is null || alias.Trim().Length is < 1 or > 120 || alias.Contains('\n', StringComparison.Ordinal))
                problems.Add($"{path}.alias", "required, 1..120 characters, single line");
            if (slug is not null && alias is not null) aliases.Add(new AliasDecision(slug, alias.Trim()));
        }

        // summary
        string? summary = null;
        if (root.TryGetProperty("summary", out var su) && su.ValueKind != JsonValueKind.Null)
        {
            if (su.ValueKind != JsonValueKind.String) problems.Add("summary", "must be a string or null");
            else
            {
                var s = su.GetString()!;
                if (s.Length > 1200) problems.Add("summary", "at most 1200 characters");
                var folded = FoldSummary(s);
                summary = folded.Length == 0 ? null : folded;
            }
        }

        // events
        var final = new List<string>(participants);
        foreach (var s in speakers) if (s.Slug is not null && !final.Contains(s.Slug, StringComparer.Ordinal)) final.Add(s.Slug);
        var events = new List<EventDecision>();
        var evItems = Items(root, "events", problems).ToList();
        if (evItems.Count > 20) problems.Add("events", "at most 20");
        foreach (var (e, i) in evItems)
        {
            var path = $"events[{i}]";
            if (e.ValueKind != JsonValueKind.Object) { problems.Add(path, "must be an object"); continue; }
            Unknown(e, path, ["kind", "title", "text", "at", "people", "about"], problems);
            var kind = Str(e, "kind");
            var title = Str(e, "title");
            var text = Str(e, "text");
            var at = Str(e, "at");
            if (kind is null || !AllowedKinds.Contains(kind)) problems.Add($"{path}.kind", "must be one of decision, commitment, note, event");
            if (title is null || title.Trim().Length is < 1 or > 120 || title.Contains('\n', StringComparison.Ordinal))
                problems.Add($"{path}.title", "required, 1..120 characters, single line");
            if (text is null || text.Trim().Length is < 1 or > 2000) problems.Add($"{path}.text", "required, 1..2000 characters");
            var atValue = ctx.RecordedAt;
            if (at is not null)
            {
                if (V2Request.TryMinute(at, out _)) atValue = at;
                else if (V2Request.TryDate(at, out _)) atValue = at + "T00:00";
                else problems.Add($"{path}.at", "must be YYYY-MM-DDTHH:MM");
            }
            var people = new List<string>(final);
            if (e.TryGetProperty("people", out var pe) && pe.ValueKind != JsonValueKind.Null)
            {
                people = [];
                if (pe.ValueKind != JsonValueKind.Array) problems.Add($"{path}.people", "must be an array");
                else
                {
                    var n = 0;
                    foreach (var x in pe.EnumerateArray())
                    {
                        var s = x.ValueKind == JsonValueKind.String ? x.GetString() : null;
                        if (s is null || !ctx.PersonExists(s)) problems.Add($"{path}.people[{n}]", "unknown person");
                        else people.Add(s);
                        n++;
                    }
                }
            }
            var about = MemoryRewire.AboutRefs.Read(e, $"{path}.about", problems);
            if (kind is not null && title is not null && text is not null)
                events.Add(new EventDecision(kind, title.Trim(), text.Trim(), atValue, people) { About = MemoryRewire.AboutRefs.Canonical(about) });
        }

        return new Decisions(id, speakers, overrides, reps, participants, unresolved, aliases, summary, events);
    }

    private static IEnumerable<(JsonElement e, int i)> Items(JsonElement root, string key, V2Problems problems)
    {
        if (!root.TryGetProperty(key, out var arr) || arr.ValueKind == JsonValueKind.Null) yield break;
        if (arr.ValueKind != JsonValueKind.Array) { problems.Add(key, "must be an array"); yield break; }
        var i = 0;
        foreach (var e in arr.EnumerateArray()) yield return (e, i++);
    }

    private static string? Str(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static void Unknown(JsonElement e, string path, string[] allowed, V2Problems problems)
    {
        foreach (var p in e.EnumerateObject())
            if (!allowed.Contains(p.Name)) problems.Add($"{path}.{p.Name}", "unknown key");
    }

    private static bool IsExtraKey(string k) =>
        k.Length >= 2 && k[0] == 'x' && k[1] != '0' && k[1..].All(char.IsAsciiDigit);

    // ── canonical serialisation (2.6) ───────────────────────────────────────────────────────────

    public static string Canonical(Decisions d)
    {
        var w = new CanonicalJson();
        w.Obj(o =>
        {
            o.Num("version", 1);
            o.Str("transcript_id", d.TranscriptId);
            o.Arr("speakers", d.Speakers, (a, s) => a.Obj(x => { x.Str("speaker", s.Speaker); x.StrOrNull("slug", s.Slug); x.Str("name", s.Name); }));
            o.Arr("block_overrides", d.BlockOverrides, (a, s) => a.Obj(x => { x.Num("block", s.Block); x.Str("speaker", s.Speaker); }));
            o.Arr("replacements", d.Replacements, (a, s) => a.Obj(x =>
            {
                x.Str("find", s.Find); x.Str("replace", s.Replace);
                if (s.Blocks is null) x.Null("blocks"); else x.Arr("blocks", s.Blocks, (b, n) => b.Num(n));
                x.Bool("case_sensitive", s.CaseSensitive);
            }));
            o.Arr("participants", d.Participants, (a, s) => a.Str(s));
            o.Arr("participants_unresolved", d.ParticipantsUnresolved, (a, s) => a.Str(s));
            o.Arr("aliases", d.Aliases, (a, s) => a.Obj(x => { x.Str("slug", s.Slug); x.Str("alias", s.Alias); }));
            o.StrOrNull("summary", d.Summary);
            o.Arr("events", d.Events, (a, s) => a.Obj(x =>
            {
                x.Str("kind", s.Kind); x.Str("title", s.Title); x.Str("text", s.Text); x.Str("at", s.At);
                x.Arr("people", s.People, (b, p) => b.Str(p));
                if (s.About.Count > 0) x.Arr("about", s.About, (b, p) => b.Str(p));   // only when present: a sidecar without about stays byte-identical
            }));
        });
        return w.ToString() + "\n";
    }
}

/// <summary>
/// Tiny writer for the canonical layout of 2.6 (<c>json.dumps(indent=2, ensure_ascii=False)</c>): 2-space
/// indent, one item per line, empty array <c>[]</c>, <c>\n</c> newlines on every platform.
/// </summary>
internal sealed class CanonicalJson
{
    private readonly StringBuilder _sb = new();
    private int _depth;

    public override string ToString() => _sb.ToString();

    public static string Escape(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\r': sb.Append("\\r"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    public void Obj(Action<ObjWriter> body)
    {
        _sb.Append("{\n");
        _depth++;
        var w = new ObjWriter(this);
        body(w);
        _depth--;
        _sb.Append('\n').Append(' ', _depth * 2).Append('}');
    }

    private void Indent() => _sb.Append(' ', _depth * 2);

    public sealed class ObjWriter(CanonicalJson j)
    {
        private bool _first = true;
        private void Key(string k)
        {
            if (!_first) j._sb.Append(",\n");
            _first = false;
            j.Indent();
            j._sb.Append(Escape(k)).Append(": ");
        }
        public void Str(string k, string v) { Key(k); j._sb.Append(Escape(v)); }
        public void StrOrNull(string k, string? v) { Key(k); j._sb.Append(v is null ? "null" : Escape(v)); }
        public void Null(string k) { Key(k); j._sb.Append("null"); }
        public void Num(string k, int v) { Key(k); j._sb.Append(v.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        public void Bool(string k, bool v) { Key(k); j._sb.Append(v ? "true" : "false"); }
        public void Arr<T>(string k, IReadOnlyList<T> items, Action<ArrWriter, T> each)
        {
            Key(k);
            j.Array(items, each);
        }
    }

    public sealed class ArrWriter(CanonicalJson j)
    {
        private bool _first = true;
        private void Sep()
        {
            if (!_first) j._sb.Append(",\n");
            _first = false;
            j.Indent();
        }
        public void Str(string v) { Sep(); j._sb.Append(Escape(v)); }
        public void Num(int v) { Sep(); j._sb.Append(v.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        public void Obj(Action<ObjWriter> body) { Sep(); j.Obj(body); }
    }

    internal void Array<T>(IReadOnlyList<T> items, Action<ArrWriter, T> each)
    {
        if (items.Count == 0) { _sb.Append("[]"); return; }
        _sb.Append("[\n");
        _depth++;
        var w = new ArrWriter(this);
        foreach (var it in items) each(w, it);
        _depth--;
        _sb.Append('\n').Append(' ', _depth * 2).Append(']');
    }
}

using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Cervello.Enrichment.V2;

/// <summary>
/// Minimal line-oriented YAML frontmatter access: enough to read and patch the flat scalar / flow-list
/// keys of person, timeline and attributed files WITHOUT re-serialising what is not touched.
/// </summary>
public sealed class FrontMatter
{

    public List<string> Lines { get; }
    /// <summary>Everything after the closing <c>---</c> line (starts with the newline-terminated remainder).</summary>
    public string Rest { get; }
    /// <summary>Line ending of the block: <c>\n</c> (canonical) or <c>\r\n</c> (lenient parse only).</summary>
    public string Eol { get; }
    /// <summary>True when the text started with a UTF-8 byte order mark (lenient parse only).</summary>
    public bool Bom { get; }
    /// <summary>True when some lines of the block end in CRLF and others in LF: such a file is never patched.</summary>
    public bool MixedEol { get; }
    /// <summary>The opening and closing fence lines as written (a lenient parse accepts trailing blanks after <c>---</c>).</summary>
    public string OpenFence { get; }
    public string CloseFence { get; }

    /// <summary>True when re-rendering would not reproduce the canonical LF layout (BOM, CRLF, fence blanks, mixed endings).</summary>
    public bool NonCanonical => Bom || Eol != "\n" || MixedEol || OpenFence != "---" || CloseFence != "---";

    private FrontMatter(List<string> lines, string rest, string eol = "\n", bool bom = false, bool mixed = false, string open = "---", string close = "---")
    {
        Lines = lines; Rest = rest; Eol = eol; Bom = bom; MixedEol = mixed; OpenFence = open; CloseFence = close;
    }

    /// <summary>Parse a document that starts with a <c>---</c> line; null when there is no closed frontmatter block.</summary>
    public static FrontMatter? Parse(string text)
    {
        if (!text.StartsWith("---\n", StringComparison.Ordinal)) return null;
        var lines = new List<string>();
        var pos = 4;
        while (pos <= text.Length)
        {
            var nl = text.IndexOf('\n', pos);
            if (nl < 0) return null;
            var line = text[pos..nl];
            pos = nl + 1;
            if (line == "---") return new FrontMatter(lines, text[pos..]);
            lines.Add(line);
        }
        return null;
    }

    /// <summary>
    /// Reading parse for files written by hand or by other tools: tolerates a UTF-8 BOM, CRLF line endings and
    /// blanks after a fence. Only the READ side may rely on it; a patch of such a file keeps the layout
    /// (<see cref="Render"/>) or refuses it (<see cref="MixedEol"/>).
    /// </summary>
    public static FrontMatter? ParseLenient(string text)
    {
        var bom = text.Length > 0 && text[0] == '\uFEFF';
        var start = bom ? 1 : 0;
        var pos = start;
        var lines = new List<string>();
        string? open = null;
        var cr = 0;
        var lf = 0;
        while (pos < text.Length)
        {
            var nl = text.IndexOf('\n', pos);
            if (nl < 0) return null;
            var raw = text[pos..nl];
            pos = nl + 1;
            var hasCr = raw.EndsWith('\r');
            var line = hasCr ? raw[..^1] : raw;
            if (open is null)
            {
                if (line.TrimEnd(' ', '\t') != "---") return null;
                open = line;
                if (hasCr) cr++; else lf++;
                continue;
            }
            if (hasCr) cr++; else lf++;
            if (line.TrimEnd(' ', '\t') == "---")
                return new FrontMatter(lines, text[pos..], cr > 0 && lf == 0 ? "\r\n" : "\n", bom, cr > 0 && lf > 0, open, line);
            lines.Add(line);
        }
        return null;
    }

    public int IndexOf(string key)
    {
        var prefix = key + ":";
        for (var i = 0; i < Lines.Count; i++)
            if (Lines[i].StartsWith(prefix, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>The text after <c>key:</c> on the key line, trimmed, with a trailing YAML comment removed; null when the key is absent.</summary>
    public string? RawValue(string key)
    {
        var i = IndexOf(key);
        return i < 0 ? null : SplitComment(Lines[i][(key.Length + 1)..]).value.Trim();
    }

    /// <summary>Split a value at the first <c>#</c> that starts a comment (outside quotes, at the start or after a blank).</summary>
    internal static (string value, string comment) SplitComment(string v)
    {
        var quote = '\0';
        var escaped = false;
        var itemStart = true; // a quote opens a quoted scalar only as the first character of a value or flow item
        for (var i = 0; i < v.Length; i++)
        {
            var ch = v[i];
            if (quote != '\0')
            {
                if (escaped) escaped = false;
                else if (ch == '\\' && quote == '"') escaped = true;
                else if (ch == quote) quote = '\0';
                continue;
            }
            if (char.IsWhiteSpace(ch)) continue;
            if ((ch == '"' || ch == '\'') && itemStart) { quote = ch; itemStart = false; continue; }
            if (ch == '#' && (i == 0 || char.IsWhiteSpace(v[i - 1]))) return (v[..i], v[i..]);
            itemStart = ch is '[' or ',';
        }
        return (v, "");
    }

    /// <summary>Scalar value with quotes removed; null when the key is absent.</summary>
    public string? Scalar(string key)
    {
        var raw = RawValue(key);
        return raw is null ? null : ParseScalar(raw);
    }

    /// <summary>
    /// The items of a list key: a flow list <c>[a, b]</c> (with or without a trailing comment, also over several lines
    /// when read), a block list of <c>- item</c> lines, or a single plain scalar; empty when the key is absent or empty.
    /// </summary>
    public IReadOnlyList<string> List(string key)
    {
        var info = InspectList(key);
        if (info.Form != ListForm.Unsupported) return info.Items;
        var raw = RawValue(key);
        if (raw is null) return [];
        if (raw.Length > 0)
        {
            if (raw[0] == '[' && !raw.EndsWith(']')) return ParseFlowList(JoinFlow(IndexOf(key), raw));
            return ParseFlowList(raw);
        }
        var items = new List<string>();
        for (var j = IndexOf(key) + 1; j < Lines.Count; j++)
        {
            var m = ItemRx.Match(Lines[j]);
            if (m.Success) { var v = SplitComment(m.Groups[2].Value).value.Trim(); if (v.Length > 0) items.Add(ParseScalar(v)); }
            else if (Lines[j].Length > 0 && !char.IsWhiteSpace(Lines[j][0]) && Lines[j][0] != '#') break;
        }
        return items;
    }

    private string JoinFlow(int keyLine, string first)
    {
        var sb = new StringBuilder(first);
        for (var j = keyLine + 1; j < Lines.Count && j < keyLine + 500; j++)
        {
            sb.Append(' ').Append(SplitComment(Lines[j]).value.Trim());
            if (sb.ToString().TrimEnd().EndsWith(']')) break;
        }
        return sb.ToString();
    }

    // ── list editing (aliases, tags): only the forms that can be edited without touching anything else ─────

    public enum ListForm { Absent, Empty, Flow, Block, Unsupported }

    /// <summary>What a list key looks like. <paramref name="End"/> is the last line of the key's span (the key line itself for flow and empty forms).</summary>
    public sealed record ListInfo(ListForm Form, int Start, int End, IReadOnlyList<string> Items, string Indent);

    private static readonly System.Text.RegularExpressions.Regex ItemRx =
        new(@"^(\s*)-(?:\s+(.*))?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly char[] ComplexStart = ['[', '{', '&', '*', '!', '|', '>', '%', '@', '`'];

    public ListInfo InspectList(string key)
    {
        var i = IndexOf(key);
        if (i < 0) return new ListInfo(ListForm.Absent, -1, -1, [], "");
        var after = Lines[i][(key.Length + 1)..];
        var val = SplitComment(after).value.Trim();
        ListInfo Bad() => new(ListForm.Unsupported, i, i, [], "");

        if (val.Length == 0)
        {
            var items = new List<string>();
            string? indent = null;
            var last = i;
            for (var j = i + 1; j < Lines.Count; j++)
            {
                var l = Lines[j];
                var m = ItemRx.Match(l);
                if (m.Success)
                {
                    var c = SplitComment(m.Groups[2].Success ? m.Groups[2].Value : "").value.Trim();
                    if (c.Length == 0 || ComplexStart.Contains(c[0]) || (c[0] is not ('"' or '\'') && IsMappingLike(c))) return Bad();
                    items.Add(ParseScalar(c));
                    indent ??= m.Groups[1].Value;
                    last = j;
                }
                else if (l.Trim().Length == 0 || l.TrimStart().StartsWith('#')) continue;
                else if (char.IsWhiteSpace(l[0])) return Bad();
                else break;
            }
            return items.Count == 0 ? new ListInfo(ListForm.Empty, i, i, [], "") : new ListInfo(ListForm.Block, i, last, items, indent ?? "");
        }

        if (val[0] != '[' || !val.EndsWith(']')) return Bad();
        // a flow list is editable only when it is flat: no nested collections, anchors, tags or mappings
        var quote = '\0';
        var escaped = false;
        var atItemStart = true;
        for (var k = 1; k < val.Length - 1; k++)
        {
            var ch = val[k];
            if (quote != '\0')
            {
                if (escaped) escaped = false;
                else if (ch == '\\' && quote == '"') escaped = true;
                else if (ch == quote) quote = '\0';
                continue;
            }
            if (ch == ',') { atItemStart = true; continue; }
            if (char.IsWhiteSpace(ch)) continue;
            if (atItemStart)
            {
                if (ch is '&' or '*' or '!' or '|' or '>') return Bad();
                if (ch is '"' or '\'') quote = ch;
                atItemStart = false;
                if (quote != '\0') continue;
            }
            if (ch is '[' or ']' or '{' or '}') return Bad();
            if (ch == ':' && (k + 1 >= val.Length - 1 || char.IsWhiteSpace(val[k + 1]))) return Bad();
        }
        if (quote != '\0') return Bad();
        return new ListInfo(ListForm.Flow, i, i, ParseFlowList(val), "");
    }

    // ── key spelling, duplicates and indentation: what a YAML parser would see versus what IndexOf sees ──────

    /// <summary>
    /// The first reason a YAML parser would read one of <paramref name="keys"/> differently from this class's
    /// line-prefix lookup: the key spelled with blanks before the colon or quoted, written twice, as a complex
    /// (<c>?</c>) key, or any line indented with a tab (not valid YAML). Null when the keys are unambiguous.
    /// Only top-level lines are considered; indented lines belong to the value above them.
    /// </summary>
    public (string Key, string Problem)? FindKeyProblem(IReadOnlyCollection<string> keys)
    {
        var first = keys.FirstOrDefault() ?? "frontmatter";
        var counts = keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
        foreach (var line in Lines)
        {
            if (line.Length == 0) continue;
            var lead = 0;
            while (lead < line.Length && line[lead] is ' ' or '\t') lead++;
            if (line[..lead].Contains('\t')) return (first, "tab indentation is not valid YAML");
            if (lead > 0 || line[0] == '#') continue;
            if (line[0] == '?') return (first, "complex key syntax");
            if (line[0] == '-') continue; // a block item written at the indentation of its key
            var detected = DetectKey(line);
            foreach (var k in keys)
            {
                var prefix = line.StartsWith(k + ":", StringComparison.Ordinal);
                if (detected != k && !prefix) continue;
                counts[k]++;
                var canonical = prefix && detected == k && (line.Length == k.Length + 1 || line[k.Length + 1] == ' ');
                if (!canonical) return (k, "the key is not written as a plain `key:` at the start of its line");
            }
        }
        foreach (var (k, n) in counts)
            if (n > 1) return (k, "the key appears more than once");
        return null;
    }

    /// <summary>The key a YAML parser reads on a top-level line (plain, double- or single-quoted), or null.</summary>
    private static string? DetectKey(string line)
    {
        if (line[0] is '"' or '\'')
        {
            var q = line[0];
            for (var i = 1; i < line.Length; i++)
            {
                if (q == '"' && line[i] == '\\') { i++; continue; }
                if (line[i] != q) continue;
                if (q == '\'' && i + 1 < line.Length && line[i + 1] == '\'') { i++; continue; }
                var rest = line[(i + 1)..].TrimStart(' ');
                if (!rest.StartsWith(':')) return null;
                return ParseScalar(line[..(i + 1)]);
            }
            return null;
        }
        for (var i = 0; i < line.Length; i++)
            if (line[i] == ':' && (i + 1 == line.Length || line[i + 1] is ' ' or '\t')) return line[..i].TrimEnd();
        return null;
    }

    private static bool IsMappingLike(string c) => c.EndsWith(':') || c.Contains(": ", StringComparison.Ordinal);

    /// <summary>The 400 that refuses to edit a list key whose form this service does not handle.</summary>
    public static V2Exception UnsupportedList(string key) =>
        V2Exception.BadRequest("invalid_field", $"{key} is written in a YAML form this service does not edit; nothing was written",
            V2Exception.Problem(key, "unsupported YAML form (multi-line flow list, anchor, nested value or scalar): edit the file by hand"));

    /// <summary>Throw <see cref="UnsupportedList"/> when the key exists in a form that cannot be appended to safely.</summary>
    public void EnsureListEditable(string key)
    {
        if (InspectList(key).Form == ListForm.Unsupported) throw UnsupportedList(key);
    }

    /// <summary>
    /// Append items to a list key without touching anything else: a flow list gets the items before its closing
    /// bracket (a trailing comment stays), a block list gets new dash lines after its last item, an empty or
    /// absent key becomes a flow list. Throws <see cref="UnsupportedList"/> for any other form.
    /// </summary>
    public void AppendToList(string key, IReadOnlyList<string> added)
    {
        if (added.Count == 0) return;
        var info = InspectList(key);
        var formatted = string.Join(", ", added.Select(a => FormatScalar(a, flow: true, key)));
        switch (info.Form)
        {
            case ListForm.Absent:
                Set(key, "[" + formatted + "]");
                break;
            case ListForm.Empty:
            {
                var line = Lines[info.Start];
                var comment = SplitComment(line[(key.Length + 1)..]).comment;
                Lines[info.Start] = key + ": [" + formatted + "]" + (comment.Length > 0 ? " " + comment : "");
                break;
            }
            case ListForm.Flow:
            {
                var line = Lines[info.Start];
                var valuePart = SplitComment(line[(key.Length + 1)..]).value;
                var rb = key.Length + 1 + valuePart.TrimEnd().LastIndexOf(']');
                var head = line[..rb].TrimEnd();
                var sep = head.EndsWith('[') ? "" : head.EndsWith(',') ? " " : ", ";
                Lines[info.Start] = head + sep + formatted + line[rb..];
                break;
            }
            case ListForm.Block:
                Lines.InsertRange(info.End + 1, added.Select(a => info.Indent + "- " + FormatScalar(a, flow: false, key)));
                break;
            default:
                throw UnsupportedList(key);
        }
    }

    public static string ParseScalar(string raw)
    {
        raw = raw.Trim();
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            try { return JsonSerializer.Deserialize<string>(raw) ?? ""; } catch (JsonException) { return raw[1..^1]; }
        }
        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'') return raw[1..^1].Replace("''", "'", StringComparison.Ordinal);
        return raw;
    }

    public static IReadOnlyList<string> ParseFlowList(string raw)
    {
        raw = raw.Trim();
        if (raw.Length < 2 || raw[0] != '[' || raw[^1] != ']') return raw.Length == 0 ? [] : [ParseScalar(raw)];
        var inner = raw[1..^1];
        var items = new List<string>();
        var sb = new StringBuilder();
        var quote = '\0';
        var escaped = false;
        foreach (var ch in inner)
        {
            if (quote != '\0')
            {
                sb.Append(ch);
                if (escaped) escaped = false;
                else if (ch == '\\' && quote == '"') escaped = true;
                else if (ch == quote) quote = '\0';
                continue;
            }
            if ((ch == '"' || ch == '\'') && sb.ToString().Trim().Length == 0) { quote = ch; sb.Append(ch); continue; }
            if (ch == ',') { Flush(); continue; }
            sb.Append(ch);
        }
        Flush();
        return items;

        void Flush()
        {
            var item = sb.ToString().Trim();
            sb.Clear();
            if (item.Length > 0) items.Add(ParseScalar(item));
        }
    }

    // ── formatting ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A value as it is written after <c>key:</c> (block context) or inside a flow list (<paramref name="flow"/>): plain
    /// ONLY when it is provably a safe plain scalar there (<see cref="IsSafePlain"/>), otherwise double-quoted with
    /// every character that is not plainly printable escaped. A value that cannot be written (an unpaired
    /// surrogate, a non-character) is refused with 400 <c>invalid_field</c> naming <paramref name="key"/>.
    /// </summary>
    public static string FormatScalar(string value, bool flow = false, string key = "value")
    {
        ArgumentNullException.ThrowIfNull(value);
        return IsSafePlain(value, flow) ? value : DoubleQuote(value, key);
    }

    public static string FormatList(IEnumerable<string> items, string key = "value") =>
        "[" + string.Join(", ", items.Select(i => FormatScalar(i, flow: true, key))) + "]";

    private const string FlowPunctuation = ".'-_()/@+";
    private const string BlockPunctuation = ".'-_()/@+:";
    private static readonly string[] Reserved = ["null", "true", "false", "yes", "no", "on", "off", "y", "n", "nan", "inf", "infinity"];

    /// <summary>
    /// The positive definition of "safe plain scalar": starts with a letter; continues with letters, digits, single
    /// spaces and a short list of punctuation known to be inert in the context (flow: <c>. ' - _ ( ) / @ +</c>; block
    /// adds <c>:</c>); ends with a letter, digit, <c>.</c>, <c>)</c> or <c>/</c>; never has <c>:</c> followed by a
    /// blank; is not a word YAML reads as null, a boolean or a number. Everything else is quoted.
    /// </summary>
    public static bool IsSafePlain(string v, bool flow)
    {
        if (v.Length == 0 || !char.IsLetter(v[0])) return false;
        var last = v[^1];
        if (!(char.IsLetterOrDigit(last) || last is '.' or ')' or '/')) return false;
        var allowed = flow ? FlowPunctuation : BlockPunctuation;
        for (var i = 0; i < v.Length; i++)
        {
            var c = v[i];
            if (char.IsLetterOrDigit(c)) continue;
            if (c == ' ') continue;
            if (!allowed.Contains(c, StringComparison.Ordinal)) return false;
            if (c == ':' && (i + 1 >= v.Length || v[i + 1] == ' ')) return false;
        }
        return !Reserved.Contains(v, StringComparer.OrdinalIgnoreCase);
    }

    private static string DoubleQuote(string v, string key)
    {
        var sb = new StringBuilder("\"");
        for (var i = 0; i < v.Length; i++)
        {
            var c = v[i];
            if (char.IsHighSurrogate(c) && i + 1 < v.Length && char.IsLowSurrogate(v[i + 1]))
            {
                var cp = char.ConvertToUtf32(c, v[i + 1]);
                if ((cp & 0xFFFE) == 0xFFFE) throw Unwritable(key);
                sb.Append(c).Append(v[++i]);
                continue;
            }
            switch (c)
            {
                case '"': sb.Append("\\\""); continue;
                case '\\': sb.Append("\\\\"); continue;
                case '\t': sb.Append("\\t"); continue;
                case '\n': sb.Append("\\n"); continue;
                case '\r': sb.Append("\\r"); continue;
            }
            if (char.IsSurrogate(c) || c is '\uFFFE' or '\uFFFF') throw Unwritable(key);
            var cat = char.GetUnicodeCategory(c);
            if (c < 0x20 || c == 0x7f || cat is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator
                or System.Globalization.UnicodeCategory.OtherNotAssigned or System.Globalization.UnicodeCategory.PrivateUse)
                sb.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    private static V2Exception Unwritable(string key) =>
        V2Exception.BadRequest("invalid_field", $"{key} contains a character that cannot be written to the file; nothing was written",
            V2Exception.Problem(key, "contains an unpaired surrogate or a non-character"));

    /// <summary>Set (replace in place) or insert-before-<paramref name="beforeKey"/> a <c>key: value</c> line.</summary>
    public void Set(string key, string formattedValue, string beforeKey = "updated")
    {
        var line = key + ": " + formattedValue;
        var i = IndexOf(key);
        if (i >= 0) { Lines[i] = line; return; }
        var at = IndexOf(beforeKey);
        if (at < 0) Lines.Add(line); else Lines.Insert(at, line);
    }

    /// <summary>The document again: the layout it was parsed with (BOM, line ending, fences) and <paramref name="rest"/> (default: the original body).</summary>
    public string Render(string? rest = null)
    {
        var sb = new StringBuilder();
        if (Bom) sb.Append('\uFEFF');
        sb.Append(OpenFence).Append(Eol);
        foreach (var l in Lines) sb.Append(l).Append(Eol);
        sb.Append(CloseFence).Append(Eol).Append(rest ?? Rest);
        return sb.ToString();
    }
}

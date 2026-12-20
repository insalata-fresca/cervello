using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.V2;

/// <summary>One timeline event (contract 2.2). <see cref="At"/> is <c>YYYY-MM-DDTHH:MM</c>.</summary>
public sealed record TimelineEvent(
    string Id, string At, string Kind, string Title, IReadOnlyList<string> People,
    string Source, string Logged, string Text);

public sealed record EventBlock(TimelineEvent? Event, string At, string Id, string Block);

/// <summary>
/// Timeline month file parse / serialise / splice (contract 2.2). Existing event blocks are spliced as
/// text and never re-serialised; a new event is inserted at its (at, id) position.
/// </summary>
public static class TimelineFile
{
    public static readonly string[] Kinds = ["transcript", "decision", "commitment", "note", "event", "session"];
    public const string Dir = "map/timeline";

    private static readonly Regex HeadingRx = new(
        @"^### ([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}) · ([a-z]+) · (.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex WikiRx = new(@"\[\[([^\]]+)\]\]", RegexOptions.CultureInvariant);

    public static string PathOf(string month) => $"{Dir}/{month}.md";

    // ── normalisation ───────────────────────────────────────────────────────────────────────────

    public static string NormaliseTitle(string title)
    {
        var sb = new StringBuilder();
        var pendingSpace = false;
        foreach (var ch in title)
        {
            if (char.IsWhiteSpace(ch)) { pendingSpace = sb.Length > 0; continue; }
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(ch);
        }
        var s = sb.ToString().Replace(" · ", " / ", StringComparison.Ordinal);
        if (s.Length > 120)
        {
            var n = char.IsHighSurrogate(s[119]) ? 119 : 120;
            s = s[..n].TrimEnd();
        }
        return s;
    }

    public static string NormaliseBody(string body)
    {
        var lines = body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim().Split('\n');
        for (var i = 0; i < lines.Length; i++)
            if (lines[i].StartsWith("### ", StringComparison.Ordinal)) lines[i] = "\\" + lines[i];
        return string.Join('\n', lines);
    }

    // ── ids ─────────────────────────────────────────────────────────────────────────────────────

    public static string TranscriptEventId(string transcriptId) => "ev_" + transcriptId;

    /// <summary>Deterministic id of a non-transcript event (2.2): <c>ev_&lt;YYYYMMDDTHHMM&gt;_&lt;h8&gt;</c>.</summary>
    public static string HashedEventId(string kind, string at, string title, IEnumerable<string> people, string source)
    {
        var sorted = people.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal);
        var input = string.Join('\n', kind, at, title, string.Join(',', sorted), source);
        var h8 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant()[..8];
        var stamp = at.Replace("-", "", StringComparison.Ordinal).Replace(":", "", StringComparison.Ordinal);
        return $"ev_{stamp}_{h8}";
    }

    // ── block rendering and parsing ─────────────────────────────────────────────────────────────

    public static string RenderBlock(TimelineEvent e)
    {
        var people = e.People.Count == 0 ? "none" : string.Join(' ', e.People.Select(p => $"[[{p}]]"));
        var sb = new StringBuilder();
        sb.Append("### ").Append(e.At).Append(" · ").Append(e.Kind).Append(" · ").Append(e.Title).Append('\n');
        sb.Append("- id: ").Append(e.Id).Append('\n');
        sb.Append("- people: ").Append(people).Append('\n');
        sb.Append("- source: ").Append(e.Source).Append('\n');
        sb.Append("- logged: ").Append(e.Logged).Append("\n\n");
        sb.Append(e.Text);
        return sb.ToString();
    }

    /// <summary>Split a month file into its header (everything before the first heading) and event blocks.</summary>
    public static (string header, List<EventBlock> blocks) Split(string text)
    {
        var lines = text.Split('\n');
        var headings = new List<int>();
        for (var i = 0; i < lines.Length; i++)
            if (HeadingRx.IsMatch(lines[i])) headings.Add(i);
        if (headings.Count == 0) return (text, []);
        var header = string.Join('\n', lines.Take(headings[0])) + "\n";
        var blocks = new List<EventBlock>();
        for (var h = 0; h < headings.Count; h++)
        {
            var end = h + 1 < headings.Count ? headings[h + 1] : lines.Length;
            var block = string.Join('\n', lines[headings[h]..end]).TrimEnd('\n');
            var ev = ParseBlock(block);
            var hm = HeadingRx.Match(lines[headings[h]]);
            blocks.Add(new EventBlock(ev, hm.Groups[1].Value, ev?.Id ?? "", block));
        }
        return (header, blocks);
    }

    public static TimelineEvent? ParseBlock(string block)
    {
        var lines = block.Split('\n');
        var hm = HeadingRx.Match(lines[0]);
        if (!hm.Success || lines.Length < 6) return null;
        string? Field(int i, string prefix) => i < lines.Length && lines[i].StartsWith(prefix, StringComparison.Ordinal) ? lines[i][prefix.Length..] : null;
        var id = Field(1, "- id: ");
        var people = Field(2, "- people: ");
        var source = Field(3, "- source: ");
        var logged = Field(4, "- logged: ");
        if (id is null || people is null || source is null || logged is null) return null;
        var slugs = people == "none" ? [] : WikiRx.Matches(people).Select(m => m.Groups[1].Value).ToList();
        var bodyStart = 5;
        if (bodyStart < lines.Length && lines[bodyStart].Length == 0) bodyStart++;
        var body = string.Join('\n', lines[bodyStart..]);
        return new TimelineEvent(id, hm.Groups[1].Value, hm.Groups[2].Value, hm.Groups[3].Value, slugs, source, logged, body);
    }

    public static IReadOnlyList<TimelineEvent> Parse(string text) =>
        Split(text).blocks.Where(b => b.Event is not null).Select(b => b.Event!).ToList();

    // ── write ───────────────────────────────────────────────────────────────────────────────────

    public static string NewFile(string month, string today, IEnumerable<string> blocks) =>
        $"---\ntype: timeline\nmonth: {month}\nupdated: {today}\n---\n\n# Timeline {month}\n\n{string.Join("\n\n", blocks)}\n";

    /// <summary>
    /// Insert or update one event in a month file. Returns the new file text (the input text when the event is
    /// unchanged) and the event-level action (<c>created</c>, <c>updated</c>, <c>unchanged</c>).
    /// Writing an id that already exists compares everything except the <c>logged</c> line.
    /// </summary>
    public static (string text, string action) Upsert(string? existing, string month, TimelineEvent ev, string today)
    {
        var block = RenderBlock(ev);
        if (existing is null) return (NewFile(month, today, [block]), "created");
        var (header, blocks) = Split(existing);
        var idx = blocks.FindIndex(b => b.Id == ev.Id && ev.Id.Length > 0);
        if (idx >= 0)
        {
            var old = blocks[idx].Event;
            if (old is not null && Same(old, ev)) return (existing, "unchanged");
            blocks[idx] = new EventBlock(ev, ev.At, ev.Id, block);
            return (Assemble(header, blocks, today), "updated");
        }
        var at = blocks.FindIndex(b => Compare(b.At, b.Id, ev.At, ev.Id) > 0);
        var item = new EventBlock(ev, ev.At, ev.Id, block);
        if (at < 0) blocks.Add(item); else blocks.Insert(at, item);
        return (Assemble(header, blocks, today), "created");
    }

    private static bool Same(TimelineEvent a, TimelineEvent b) =>
        a.At == b.At && a.Kind == b.Kind && a.Title == b.Title && a.Source == b.Source && a.Text == b.Text
        && a.People.SequenceEqual(b.People, StringComparer.Ordinal);

    private static int Compare(string atA, string idA, string atB, string idB)
    {
        var c = string.CompareOrdinal(atA, atB);
        return c != 0 ? c : string.CompareOrdinal(idA, idB);
    }

    private static string Assemble(string header, List<EventBlock> blocks, string today)
    {
        var fm = FrontMatter.Parse(header);
        if (fm is not null)
        {
            fm.Set("updated", today);
            header = fm.Render();
        }
        return header + string.Join("\n\n", blocks.Select(b => b.Block)) + "\n";
    }

    // ── helpers shared by services ──────────────────────────────────────────────────────────────

    /// <summary>The calendar months (<c>YYYY-MM</c>) from <paramref name="from"/> to <paramref name="to"/> inclusive.</summary>
    public static List<string> MonthsBetween(DateTime from, DateTime to)
    {
        var list = new List<string>();
        var cur = new DateTime(from.Year, from.Month, 1);
        var last = new DateTime(to.Year, to.Month, 1);
        while (cur <= last)
        {
            list.Add(cur.ToString("yyyy-MM", CultureInfo.InvariantCulture));
            cur = cur.AddMonths(1);
        }
        return list;
    }

    /// <summary>The 12 calendar months ending with the current month (5.6, 6.3).</summary>
    public static List<string> LastTwelveMonths(DateTime now) => MonthsBetween(now.AddMonths(-11), now);
}

/// <summary>Reads timeline month files through the repository port.</summary>
public sealed class TimelineStore
{
    private readonly IRepoFiles _repo;
    public TimelineStore(IRepoFiles repo) => _repo = repo;

    public async Task<IReadOnlyList<TimelineEvent>> EventsAsync(IEnumerable<string> months, CancellationToken ct)
    {
        var all = new List<TimelineEvent>();
        foreach (var month in months)
        {
            var file = await RepoMutator.Guard(() => _repo.ReadAsync(TimelineFile.PathOf(month), ct)).ConfigureAwait(false);
            if (file is null) continue;
            all.AddRange(TimelineFile.Parse(Encoding.UTF8.GetString(file.Bytes)));
        }
        return all;
    }
}

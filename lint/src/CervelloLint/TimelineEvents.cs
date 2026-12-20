using System.Globalization;
using System.Text.RegularExpressions;

namespace CervelloLint;

/// <summary>
/// Strict grammar of a timeline month file (contracts §2.2). Month files are
/// machine-written, so after the frontmatter the ONLY allowed content is:
/// one H1 `# Timeline &lt;YYYY-MM&gt;`, blank lines, and event blocks. An event block
/// starts with a heading exactly `### &lt;YYYY-MM-DDTHH:MM&gt; · &lt;kind&gt; · &lt;title&gt;` at
/// column 0 and runs until the next event heading or end of file; inside it the
/// header bullets (`- id:`, `- people:`, `- source:`, `- logged:`, up to the first
/// blank line) are inspected and the rest is free-text body. Anything else (any
/// other heading, text before the first event, a malformed event heading) is a
/// violation. Fenced code gets no special treatment: it cannot hide a heading or
/// stray content. The header bullets must be real bullets at column 0, outside any
/// fenced code block and any HTML comment, to count (notably `- source:`).
/// </summary>
public static partial class TimelineEvents
{
    public static readonly string[] Kinds = { "transcript", "decision", "commitment", "note", "event", "session" };

    [GeneratedRegex(@"^### (?<date>\d{4}-\d{2}-\d{2})T(?<time>\d{2}:\d{2}) · (?<kind>[^ ·]+) · (?<title>\S.*)$")]
    private static partial Regex EventHeading();

    [GeneratedRegex(@"^# Timeline (?<month>\d{4}-\d{2})$")]
    private static partial Regex H1Line();

    [GeneratedRegex(@"^\s*#{1,6}(\s|$)")]
    private static partial Regex AnyAtxHeading();

    [GeneratedRegex(@"^ {0,3}(=+|-+)\s*$")]
    private static partial Regex SetextUnderline();

    [GeneratedRegex(@"^-\s+source:(?<rest>.*)$")]
    private static partial Regex SourceBullet();

    public sealed record EventBlock(int HeadingLine, string Heading, int? SourceLine, List<string> Refs, string Date);

    public sealed record Violation(int Line, string Message);

    public sealed record ParseResult(
        List<EventBlock> Blocks,
        List<Violation> Violations,
        string? H1Month,
        List<(int Line, string Text)> EventLines);

    public static List<EventBlock> Parse(string content) => ParseStrict(content).Blocks;

    public static ParseResult ParseStrict(string content)
    {
        var parsed = ParsedMarkdown.Parse(content);
        var bodyStart = parsed.HasFrontmatter ? parsed.BodyStartLine : 1;
        var lines = parsed.Body.Replace("\r\n", "\n").Split('\n');

        var blocks = new List<EventBlock>();
        var violations = new List<Violation>();
        var eventLines = new List<(int, string)>();
        string? h1Month = null;
        var inEvent = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            var lineNo = bodyStart + i;
            var m = EventHeading().Match(line);
            if (m.Success)
            {
                inEvent = true;
                CheckHeading(m, lineNo, violations);
                blocks.Add(ReadBlock(lines, i, lineNo, line, m.Groups["date"].Value));
                eventLines.Add((lineNo, line));
                continue;
            }

            if (line.Length == 0)
            {
                if (inEvent)
                {
                    eventLines.Add((lineNo, line));
                }

                continue;
            }

            var isHeading = AnyAtxHeading().IsMatch(line)
                || (SetextUnderline().IsMatch(line) && i > 0 && IsSetextTarget(lines[i - 1]));
            if (isHeading)
            {
                var h1 = H1Line().Match(line);
                if (h1.Success && !inEvent && h1Month is null)
                {
                    h1Month = h1.Groups["month"].Value;
                    continue;
                }

                violations.Add(new Violation(lineNo,
                    $"heading `{Shorten(line)}` is not allowed in a month file (only the H1 `# Timeline <YYYY-MM>` and event headings `### <YYYY-MM-DDTHH:MM> · <kind> · <title>` at column 0)"));
                if (inEvent)
                {
                    eventLines.Add((lineNo, line));
                }

                continue;
            }

            if (inEvent)
            {
                eventLines.Add((lineNo, line));
                continue;
            }

            violations.Add(new Violation(lineNo,
                $"content outside an event block: `{Shorten(line)}` (a month file holds only the H1, blank lines and event blocks)"));
        }

        return new ParseResult(blocks, violations, h1Month, eventLines);
    }

    private static bool IsSetextTarget(string prev)
    {
        var t = prev.TrimEnd();
        return t.Length > 0 && !t.TrimStart().StartsWith("-", StringComparison.Ordinal)
            && !t.TrimStart().StartsWith("*", StringComparison.Ordinal)
            && !t.TrimStart().StartsWith("#", StringComparison.Ordinal);
    }

    private static void CheckHeading(Match m, int lineNo, List<Violation> violations)
    {
        var kind = m.Groups["kind"].Value;
        if (!Kinds.Contains(kind, StringComparer.Ordinal))
        {
            violations.Add(new Violation(lineNo,
                $"event kind `{kind}` is not one of {string.Join(", ", Kinds)}"));
        }

        var date = m.Groups["date"].Value;
        var time = m.Groups["time"].Value;
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            || !TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            violations.Add(new Violation(lineNo, $"event heading date-time `{date}T{time}` is not a valid date-time"));
        }
    }

    private static EventBlock ReadBlock(string[] lines, int i, int lineNo, string heading, string date)
    {
        int? sourceLine = null;
        var refs = new List<string>();
        var inFence = false;
        var inComment = false;
        for (var j = i + 1; j < lines.Length; j++)
        {
            var raw = lines[j].TrimEnd();
            if (raw.Trim().Length == 0 || EventHeading().IsMatch(raw))
            {
                break;
            }

            // A header bullet is a real bullet at column 0, outside any fenced code
            // block and any HTML comment (comment text is removed before matching).
            var trimmed = raw.TrimStart();
            if (!inComment && (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal)))
            {
                inFence = !inFence;
                continue;
            }

            if (inFence)
            {
                continue;
            }

            var visible = StripComments(raw, ref inComment);
            var m = SourceBullet().Match(visible);
            if (m.Success && sourceLine is null)
            {
                sourceLine = lineNo + (j - i);
                refs = m.Groups["rest"].Value
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
            }
        }

        return new EventBlock(lineNo, heading, sourceLine, refs, date);
    }

    /// <summary>Removes HTML comment text from one line, carrying the open-comment
    /// state across lines. Text that started inside a comment is dropped entirely, and a
    /// line whose first character belongs to a comment can never be a column-0 bullet.</summary>
    private static string StripComments(string line, ref bool inComment)
    {
        var sb = new System.Text.StringBuilder();
        var pos = 0;
        while (pos < line.Length)
        {
            if (inComment)
            {
                var end = line.IndexOf("-->", pos, StringComparison.Ordinal);
                if (end < 0)
                {
                    pos = line.Length;
                    break;
                }

                inComment = false;
                pos = end + 3;
                sb.Append(' '); // a comment never leaves the next text glued to column 0
                continue;
            }

            var start = line.IndexOf("<!--", pos, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(line, pos, line.Length - pos);
                break;
            }

            sb.Append(line, pos, start - pos);
            inComment = true;
            pos = start + 4;
        }

        return sb.ToString();
    }

    private static string Shorten(string s) => s.Length <= 60 ? s : s[..60] + "...";
}

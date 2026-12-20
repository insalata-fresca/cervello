using System.Text;

namespace Cervello.Enrichment.V2;

public sealed record CorrectionApplied(int Index, int Count);

public sealed record RenderedAttributed(
    string Markdown, int Turns, IReadOnlyList<CorrectionApplied> Applied, IReadOnlyList<int> Unmatched, bool UnmappedSpeaker);

/// <summary>Inputs of the frontmatter of an attributed file (contract 2.5).</summary>
public sealed record AttributedHeader(
    string Id, string RecordedAt, string Title, IReadOnlyList<string> Participants,
    IReadOnlyList<string> ParticipantsUnresolved, string RawSha256, string Status);

/// <summary>
/// The deterministic render of <c>attributed.md</c> (contract 2.5): blocks, overrides, corrections, turn merge,
/// speaker names, frontmatter. The order of operations is fixed by the contract and not reorderable.
/// </summary>
public static class AttributedRenderer
{
    public const int MaxBytes = 1048576;

    public static string Frontmatter(AttributedHeader h)
    {
        var year = h.Id[..4];
        var sb = new StringBuilder("---\n");
        sb.Append("id: ").Append(h.Id).Append('\n');
        sb.Append("type: transcript\n");
        sb.Append("recorded_at: ").Append(h.RecordedAt).Append('\n');
        sb.Append("title: ").Append(CanonicalJson.Escape(h.Title)).Append('\n');
        sb.Append("participants: [").Append(string.Join(", ", h.Participants)).Append("]\n");
        sb.Append("participants_unresolved: [").Append(string.Join(", ", h.ParticipantsUnresolved.Select(CanonicalJson.Escape))).Append("]\n");
        sb.Append("source: opencloud://cervello/transcripts/").Append(year).Append('/').Append(h.Id).Append("/original.txt\n");
        sb.Append("raw_sha256: ").Append(h.RawSha256).Append('\n');
        sb.Append("status: ").Append(h.Status).Append('\n');
        sb.Append("---\n");
        return sb.ToString();
    }

    /// <summary>Mode <c>decisions</c>, and mode <c>none</c> when <paramref name="decisions"/> is null.</summary>
    public static RenderedAttributed Render(ParsedBlocks parsed, Decisions? decisions, AttributedHeader header, string? summary)
    {
        var texts = parsed.Blocks.Select(b => b.Text).ToArray();
        var keys = parsed.Blocks.Select(b => b.Key).ToArray();

        // step 2: effective speaker (the last override of a block wins)
        if (decisions is not null)
            foreach (var o in decisions.BlockOverrides) keys[o.Block - 1] = o.Speaker;

        // step 3: corrections, in array order; rule k+1 sees the text rule k produced
        var applied = new List<CorrectionApplied>();
        var unmatched = new List<int>();
        if (decisions is not null)
        {
            for (var k = 0; k < decisions.Replacements.Count; k++)
            {
                var r = decisions.Replacements[k];
                var count = 0;
                for (var b = 0; b < texts.Length; b++)
                {
                    if (r.Blocks is not null && !r.Blocks.Contains(b + 1)) continue;
                    var (t, c) = ReplaceAll(texts[b], r.Find, r.Replace, r.CaseSensitive);
                    texts[b] = t;
                    count += c;
                }
                if (count > 0) applied.Add(new CorrectionApplied(k, count)); else unmatched.Add(k);
            }
        }

        // steps 4 to 6: consecutive blocks of one effective speaker form a turn; empty blocks add no
        // paragraph; a turn left with no paragraph is dropped; turns are not re-merged afterwards.
        var names = decisions?.Speakers.ToDictionary(s => s.Speaker, s => s.Name, StringComparer.Ordinal)
                    ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var turns = new List<(string speaker, List<string> paras)>();
        var unmapped = false;
        var i = 0;
        while (i < texts.Length)
        {
            var key = keys[i];
            var paras = new List<string>();
            while (i < texts.Length && keys[i] == key)
            {
                if (!string.IsNullOrWhiteSpace(texts[i])) paras.Add(texts[i]);
                i++;
            }
            if (paras.Count == 0) continue;
            string name;
            if (names.TryGetValue(key, out var mapped)) name = mapped;
            else
            {
                unmapped = true;
                name = key == "0" ? "Unknown speaker" : $"Speaker {key}";
            }
            turns.Add((name, paras));
        }

        // step 7: emit
        var parts = new List<string> { "# " + header.Title };
        if (summary is not null) parts.Add("**Summary.** " + summary);
        foreach (var (speaker, paras) in turns) parts.Add("**" + speaker + "**\n\n" + string.Join("\n\n", paras));
        var md = Frontmatter(header) + "\n" + string.Join("\n\n", parts) + "\n";
        return new RenderedAttributed(md, turns.Count, applied, unmatched, unmapped);
    }

    /// <summary>Mode <c>clean</c> (contract 6.8): keep the human-made body, replace the frontmatter.</summary>
    public static string RenderClean(string cleanBody, AttributedHeader header)
    {
        var body = cleanBody.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\n');
        if (!body.StartsWith("# ", StringComparison.Ordinal)) body = "# " + header.Title + "\n\n" + body;
        if (!body.EndsWith('\n')) body += "\n";
        return Frontmatter(header) + "\n" + body;
    }

    /// <summary>Number of speaker turns of a clean text: lines that are exactly one bold span, not the summary line.</summary>
    public static int CountTurns(string attributedMarkdown)
    {
        var n = 0;
        foreach (var line in attributedMarkdown.Split('\n'))
            if (line.Length > 4 && line.StartsWith("**", StringComparison.Ordinal) && line.EndsWith("**", StringComparison.Ordinal)
                && !line.StartsWith("**Summary.**", StringComparison.Ordinal)) n++;
        return n;
    }

    // ── replacement ─────────────────────────────────────────────────────────────────────────────

    public static (string text, int count) ReplaceAll(string text, string find, string replace, bool caseSensitive)
    {
        if (caseSensitive)
        {
            var count = 0;
            var sb = new StringBuilder();
            var pos = 0;
            while (true)
            {
                var i = text.IndexOf(find, pos, StringComparison.Ordinal);
                if (i < 0) break;
                sb.Append(text, pos, i - pos).Append(replace);
                pos = i + find.Length;
                count++;
            }
            if (count == 0) return (text, 0);
            sb.Append(text, pos, text.Length - pos);
            return (sb.ToString(), count);
        }

        // simple case folding per code point (not full folding): the German sharp s does not match "ss"
        var src = text.EnumerateRunes().ToArray();
        var pat = find.EnumerateRunes().Select(SimpleFold).ToArray();
        var folded = src.Select(SimpleFold).ToArray();
        var res = new StringBuilder();
        var cnt = 0;
        var p = 0;
        while (p < src.Length)
        {
            if (pat.Length > 0 && p + pat.Length <= src.Length && Matches(folded, p, pat))
            {
                res.Append(replace);
                p += pat.Length;
                cnt++;
            }
            else
            {
                res.Append(src[p].ToString());
                p++;
            }
        }
        return cnt == 0 ? (text, 0) : (res.ToString(), cnt);
    }

    private static bool Matches(Rune[] hay, int at, Rune[] pat)
    {
        for (var i = 0; i < pat.Length; i++) if (hay[at + i] != pat[i]) return false;
        return true;
    }

    private static Rune SimpleFold(Rune r) => Rune.ToLowerInvariant(Rune.ToUpperInvariant(r));
}

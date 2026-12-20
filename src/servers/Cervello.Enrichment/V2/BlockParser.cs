using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cervello.Enrichment.V2;

/// <summary>One numbered block of a raw transcript (contract 4.2). <see cref="Key"/> is the raw speaker key ("0" = unlabelled).</summary>
public sealed record TranscriptBlock(int N, string Key, string Text, int Words);

/// <summary>Per-speaker stats (contract 4.3).</summary>
public sealed record SpeakerStat(string Key, string? Speaker, int Blocks, int Words, decimal Share, int FirstBlock, string Sample);

public sealed record ParsedBlocks(IReadOnlyList<TranscriptBlock> Blocks, bool HasSpeakerLabels, int TotalWords)
{
    public IReadOnlyList<SpeakerStat> Speakers()
    {
        var order = new List<string>();
        var map = new Dictionary<string, List<TranscriptBlock>>(StringComparer.Ordinal);
        foreach (var b in Blocks)
        {
            if (!map.TryGetValue(b.Key, out var list)) { map[b.Key] = list = []; order.Add(b.Key); }
            list.Add(b);
        }
        var result = new List<SpeakerStat>();
        foreach (var key in order)
        {
            var list = map[key];
            var words = list.Sum(b => b.Words);
            var share = TotalWords == 0 ? 0m : System.Math.Round((decimal)words / TotalWords, 2, MidpointRounding.AwayFromZero);
            var first = list[0];
            var sample = first.Text.Length <= 160 ? first.Text : SafeCut(first.Text, 160);
            result.Add(new SpeakerStat(key, key == "0" ? null : key, list.Count, words, share, first.N, sample));
        }
        return result;
    }

    private static string SafeCut(string s, int n)
    {
        if (s.Length <= n) return s;
        if (char.IsHighSurrogate(s[n - 1])) n--;
        return s[..n];
    }
}

/// <summary>The speaker block model (contract section 4): a pure function of the raw text.</summary>
public static class BlockParser
{
    public const int MaxBlocks = 5000;
    private static readonly Regex HeaderRx = new(@"^\[Speaker ([1-9][0-9]*)\]$", RegexOptions.CultureInvariant);

    public static ParsedBlocks Parse(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var text = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var lines = text.Split('\n');

        var hasHeader = lines.Any(l => HeaderRx.IsMatch(l));
        var blocks = new List<(string key, List<string> paras)>();
        string? currentKey = hasHeader ? "0" : null;
        List<string>? currentParas = null;
        var run = new List<string>();

        void FlushRun()
        {
            if (run.Count == 0) return;
            var para = string.Join(' ', run);
            run.Clear();
            if (!hasHeader)
            {
                blocks.Add(("0", [para]));
                return;
            }
            if (currentParas is null)
            {
                currentParas = [];
                blocks.Add((currentKey!, currentParas));
            }
            currentParas.Add(para);
        }

        foreach (var line in lines)
        {
            var hm = HeaderRx.Match(line);
            if (hm.Success)
            {
                FlushRun();
                currentKey = hm.Groups[1].Value;
                currentParas = null; // a block exists only once a paragraph follows (rule 5)
                continue;
            }
            if (IsBlank(line)) { FlushRun(); continue; }
            run.Add(line.Trim(' ', '\t'));
        }
        FlushRun();

        var result = new List<TranscriptBlock>(blocks.Count);
        var total = 0;
        for (var i = 0; i < blocks.Count; i++)
        {
            var t = string.Join("\n\n", blocks[i].paras);
            var w = CountWords(t);
            total += w;
            result.Add(new TranscriptBlock(i + 1, blocks[i].key, t, w));
        }
        return new ParsedBlocks(result, hasHeader, total);
    }

    public static int CountWords(string text)
    {
        var count = 0;
        var inWord = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) inWord = false;
            else if (!inWord) { inWord = true; count++; }
        }
        return count;
    }

    private static bool IsBlank(string line)
    {
        foreach (var c in line) if (c != ' ' && c != '\t') return false;
        return true;
    }
}

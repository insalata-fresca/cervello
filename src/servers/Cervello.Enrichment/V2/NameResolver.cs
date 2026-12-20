using System.Text;

namespace Cervello.Enrichment.V2;

/// <summary>A ranked resolution candidate. <see cref="Confidence"/> is in integer hundredths (5.5).</summary>
public sealed record NameCandidate(string Slug, string Name, int Tier, int Confidence, string Why);

public sealed record NameResolution(string Query, string Resolution, IReadOnlyList<NameCandidate> Candidates);

/// <summary>Which pairs of people appear together in at least one timeline event (5.6).</summary>
public sealed class CoOccurrenceIndex
{
    private readonly HashSet<(string, string)> _pairs = [];
    public static readonly CoOccurrenceIndex Empty = new();

    public static CoOccurrenceIndex Build(IEnumerable<TimelineEvent> events)
    {
        var idx = new CoOccurrenceIndex();
        foreach (var e in events)
        {
            var p = e.People.Distinct(StringComparer.Ordinal).ToList();
            for (var i = 0; i < p.Count; i++)
                for (var j = 0; j < p.Count; j++)
                    if (i != j) idx._pairs.Add((p[i], p[j]));
        }
        return idx;
    }

    public bool Together(string a, string b) => _pairs.Contains((a, b));
}

/// <summary>
/// Name resolution (contract section 5): six deterministic matching tiers, ranking, integer-hundredths
/// confidence, <c>auto</c> / <c>ambiguous</c> / <c>none</c>, the exact <c>why</c> strings, co-occurrence.
/// Pure: the store snapshot and the co-occurrence index are inputs.
/// </summary>
public static class NameResolver
{
    private static readonly string[] TierNames = ["", "exact", "folded", "first-name", "surname", "prefix", "edit"];

    private sealed record Match(PersonRecord Person, int Tier, int Distance, string Detail);

    public static IReadOnlyList<NameResolution> Resolve(
        IReadOnlyList<PersonRecord> people, CoOccurrenceIndex co,
        IReadOnlyList<string> names, IReadOnlyList<string> contextSlugs, int limit)
    {
        var perName = names.Select(n => MatchAll(people, n.Trim())).ToList();
        var results = new List<NameResolution>();
        for (var i = 0; i < names.Count; i++)
        {
            var q = names[i].Trim();
            var matches = perName[i];
            if (matches.Count == 0)
            {
                results.Add(new NameResolution(names[i], "none", []));
                continue;
            }

            // other people in the same situation: candidates of the OTHER names, plus the context slugs
            var others = new HashSet<string>(StringComparer.Ordinal);
            for (var j = 0; j < names.Count; j++)
                if (j != i) foreach (var m in perName[j]) others.Add(m.Person.Slug);
            foreach (var s in contextSlugs) others.Add(s);

            var ranked = matches
                .Select(m => (m, coSet: others.Where(x => x != m.Person.Slug && co.Together(m.Person.Slug, x))
                                              .OrderBy(x => x, StringComparer.Ordinal).ToList()))
                .OrderBy(t => t.m.Tier)
                .ThenBy(t => t.m.Person.LastSeen is null ? 1 : 0)
                .ThenByDescending(t => t.m.Person.LastSeen ?? "", StringComparer.Ordinal)
                .ThenByDescending(t => t.coSet.Count)
                .ThenBy(t => t.m.Person.Slug, StringComparer.Ordinal)
                .ToList();

            var candidates = new List<NameCandidate>();
            foreach (var (m, coSet) in ranked)
            {
                var sameTier = ranked.Count(t => t.m.Tier == m.Tier) - 1;
                var conf = Confidence(m, sameTier, coSet.Count);
                var why = $"tier {m.Tier} {TierNames[m.Tier]}: {m.Detail}";
                if (coSet.Count > 0) why += "; co-occurs with " + string.Join(", ", coSet);
                if (sameTier > 0) why += $"; {sameTier} other candidate(s) at tier {m.Tier}";
                candidates.Add(new NameCandidate(m.Person.Slug, m.Person.Name, m.Tier, conf, why));
            }

            var top = ranked[0].m;
            var alone = ranked.Count(t => t.m.Tier == top.Tier) == 1;
            var resolution = alone && top.Tier <= 4 ? "auto" : "ambiguous";
            results.Add(new NameResolution(names[i], resolution, candidates.Take(limit).ToList()));
        }
        return results;
    }

    /// <summary>People matching <paramref name="q"/> at the best of tiers 1 and 2 (used to pair title tokens, 3.5).</summary>
    public static IReadOnlyList<PersonRecord> MatchTiers12(IReadOnlyList<PersonRecord> people, string q)
    {
        var ms = MatchAll(people, q.Trim()).Where(m => m.Tier <= 2).ToList();
        if (ms.Count == 0) return [];
        var best = ms.Min(m => m.Tier);
        return ms.Where(m => m.Tier == best).Select(m => m.Person).ToList();
    }

    private static int Confidence(Match m, int sameTier, int coCount)
    {
        if (m.Tier == 1 && sameTier == 0) return 100;
        var b = m.Tier switch { 1 => 100, 2 => 95, 3 => 85, 4 => 80, 5 => 70, _ => m.Distance == 1 ? 55 : 50 };
        var c = b - (sameTier > 0 ? 15 : 0) + 5 * System.Math.Min(coCount, 2);
        return System.Math.Clamp(c, 5, 99);
    }

    // ── matching ────────────────────────────────────────────────────────────────────────────────

    private static List<Match> MatchAll(IReadOnlyList<PersonRecord> people, string q)
    {
        var fq = Fold.Match(q);
        var single = !fq.Contains(' ', StringComparison.Ordinal);
        var result = new List<Match>();
        foreach (var p in people)
        {
            Match? best = null;
            var forms = new List<(string kind, string value)> { ("name", p.Name) };
            forms.AddRange(p.Aliases.Select(a => ("alias", a)));
            foreach (var (kind, value) in forms)
            {
                var m = TierOfForm(p, q, fq, single, kind, value);
                if (m is not null && (best is null || m.Tier < best.Tier)) best = m;
            }
            if (best is not null) result.Add(best);
        }
        return result;
    }

    private static Match? TierOfForm(PersonRecord p, string q, string fq, bool single, string kind, string value)
    {
        var where = $"{kind} '{value}'";
        if (string.Equals(q, value.Trim(), StringComparison.Ordinal))
            return new Match(p, 1, 0, $"'{q}' equals {where}");
        var folded = Fold.Match(value);
        if (fq == folded)
            return new Match(p, 2, 0, $"'{fq}' equals folded {where}");
        if (!single) return null;

        var words = folded.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return null;
        if (words[0] == fq) return new Match(p, 3, 0, $"'{fq}' is first word of {where}");
        if (words[^1] == fq) return new Match(p, 4, 0, $"'{fq}' is last word of {where}");
        if (fq.Length >= 3)
        {
            var w = words.FirstOrDefault(x => x.StartsWith(fq, StringComparison.Ordinal));
            if (w is not null) return new Match(p, 5, 0, $"'{fq}' starts word '{w}' of {where}");
        }
        if (fq.Length >= 4)
        {
            var maxD = fq.Length <= 6 ? 1 : 2;
            string? bestWord = null;
            var bestD = int.MaxValue;
            foreach (var w in words)
            {
                var d = EditDistance(fq, w);
                if (d >= 1 && d <= maxD && d < bestD) { bestD = d; bestWord = w; }
            }
            if (bestWord is not null)
                return new Match(p, 6, bestD, $"'{fq}' is {bestD} edit(s) from word '{bestWord}' of {where}");
        }
        return null;
    }

    /// <summary>Damerau-Levenshtein, optimal string alignment variant (insert, delete, substitute, adjacent transpose).</summary>
    public static int EditDistance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = System.Math.Min(System.Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                    d[i, j] = System.Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }
}

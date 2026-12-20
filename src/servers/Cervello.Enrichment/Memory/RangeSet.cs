namespace Cervello.Enrichment.Memory;

/// <summary>
/// A set of days as sorted, disjoint, half-open ranges <c>[Lo, Hi)</c> in day numbers; <see cref="long.MinValue"/> and
/// <see cref="long.MaxValue"/> are minus and plus infinity. The retraction convention of the contract (4.2): a null side is infinite.
/// </summary>
internal sealed class RangeSet
{
    public const long NegInf = long.MinValue, PosInf = long.MaxValue;
    private readonly List<(long Lo, long Hi)> _r = new();

    public IReadOnlyList<(long Lo, long Hi)> Ranges => _r;
    public bool IsEmpty => _r.Count == 0;

    public static long Lo(DateOnly? d) => d is null ? NegInf : d.Value.DayNumber;
    public static long Hi(DateOnly? d) => d is null ? PosInf : d.Value.DayNumber;
    public static DateOnly? ToDate(long v) => v == NegInf || v == PosInf ? null : DateOnly.FromDayNumber((int)v);

    public static RangeSet Of(DateOnly? from, DateOnly? to) => new RangeSet().Add(Lo(from), Hi(to));
    public static RangeSet Whole() => new RangeSet().Add(NegInf, PosInf);

    public RangeSet Add(long lo, long hi)
    {
        if (lo >= hi) return this;
        _r.Add((lo, hi));
        _r.Sort((a, b) => a.Lo.CompareTo(b.Lo));
        var merged = new List<(long Lo, long Hi)>();
        foreach (var x in _r)
        {
            if (merged.Count > 0 && x.Lo <= merged[^1].Hi) merged[^1] = (merged[^1].Lo, System.Math.Max(merged[^1].Hi, x.Hi));
            else merged.Add(x);
        }
        _r.Clear(); _r.AddRange(merged);
        return this;
    }

    public RangeSet AddAll(RangeSet other) { foreach (var (lo, hi) in other._r) Add(lo, hi); return this; }

    public RangeSet Clone() { var c = new RangeSet(); c._r.AddRange(_r); return c; }

    public RangeSet Subtract(RangeSet other)
    {
        var result = new RangeSet();
        foreach (var (lo, hi) in _r)
        {
            var cur = lo;
            foreach (var (olo, ohi) in other._r)
            {
                if (ohi <= cur || olo >= hi) continue;
                if (olo > cur) result.Add(cur, olo);
                cur = System.Math.Max(cur, ohi);
                if (cur >= hi) break;
            }
            if (cur < hi) result.Add(cur, hi);
        }
        return result;
    }

    public RangeSet Intersect(RangeSet other)
    {
        var result = new RangeSet();
        foreach (var (lo, hi) in _r)
            foreach (var (olo, ohi) in other._r)
                result.Add(System.Math.Max(lo, olo), System.Math.Min(hi, ohi));
        return result;
    }

    public bool Overlaps(RangeSet other) => !Intersect(other).IsEmpty;

    /// <summary>True when every day of <paramref name="other"/> is in this set.</summary>
    public bool Covers(RangeSet other) => other.Subtract(this).IsEmpty;

    public bool Contains(DateOnly d) => _r.Any(x => x.Lo <= d.DayNumber && d.DayNumber < x.Hi);

    public bool IsWhole => _r.Count == 1 && _r[0].Lo == NegInf && _r[0].Hi == PosInf;
}

namespace Cervello.Enrichment.V2;

/// <summary>The backend clock in Europe/Zurich (global rule 8), injectable so tests are byte-exact.</summary>
public interface IV2Clock
{
    /// <summary>Wall-clock now in Europe/Zurich (unspecified kind, no zone).</summary>
    DateTime NowLocal { get; }
}

public sealed class SystemV2Clock : IV2Clock
{
    public DateTime NowLocal => ZurichTime.FromUtc(DateTime.UtcNow);
}

public sealed class FixedV2Clock(DateTime local) : IV2Clock
{
    public DateTime NowLocal { get; set; } = local;
}

/// <summary>
/// Europe/Zurich wall-clock conversion with the EU summer-time rule (last Sunday of March 01:00 UTC to
/// last Sunday of October 01:00 UTC; UTC+1 in winter, UTC+2 in summer). Self-contained so the container
/// needs no tzdata.
/// </summary>
public static class ZurichTime
{
    public static DateTime FromUtc(DateTime utc)
    {
        var u = DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);
        var start = LastSunday(u.Year, 3).AddHours(1);
        var end = LastSunday(u.Year, 10).AddHours(1);
        var dst = u >= start && u < end;
        return u.AddHours(dst ? 2 : 1);
    }

    public static DateTime FromOffset(DateTimeOffset value) => FromUtc(value.UtcDateTime);

    private static DateTime LastSunday(int year, int month)
    {
        var d = new DateTime(year, month, DateTime.DaysInMonth(year, month), 0, 0, 0, DateTimeKind.Unspecified);
        while (d.DayOfWeek != DayOfWeek.Sunday) d = d.AddDays(-1);
        return d;
    }

    /// <summary>Minute-precision <c>YYYY-MM-DDTHH:MM</c>.</summary>
    public static string Minute(DateTime local) => local.ToString("yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    public static string Date(DateTime local) => local.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}

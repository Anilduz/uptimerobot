namespace Ayakta.Web.Monitoring;

public readonly record struct Outage(DateTime StartUtc, DateTime? EndUtc);

/// <summary>
/// Uptime is measured in time, not in checks. While a site is down we check it more often, so counting
/// checks would make every outage look longer than it was.
/// </summary>
public static class UptimeCalculator
{
    public static TimeSpan Downtime(IEnumerable<Outage> outages, DateTime from, DateTime to)
    {
        var total = TimeSpan.Zero;
        foreach (var o in outages)
        {
            var start = o.StartUtc > from ? o.StartUtc : from;
            var end = o.EndUtc is { } e && e < to ? e : to;
            if (end > start) total += end - start;
        }
        return total;
    }

    /// <summary>Percentage for a period, or null when the monitor did not exist yet.</summary>
    public static double? Percent(IEnumerable<Outage> outages, DateTime from, DateTime to, DateTime createdAt)
    {
        if (createdAt > from) from = createdAt;
        if (to <= from) return null;
        return 100 * (1 - Downtime(outages, from, to) / (to - from));
    }

    /// <summary>One entry per UTC day, oldest first; the last one is today.</summary>
    public static List<DayUptime> Days(IReadOnlyCollection<Outage> outages, DateTime now, DateTime createdAt, int days)
    {
        var result = new List<DayUptime>(days);
        for (var i = days - 1; i >= 0; i--)
        {
            var start = now.Date.AddDays(-i);
            var end = i == 0 ? now : start.AddDays(1);
            result.Add(new DayUptime(DateOnly.FromDateTime(start), Percent(outages, start, end, createdAt),
                Downtime(outages, start > createdAt ? start : createdAt, end)));
        }
        return result;
    }
}

public sealed record DayUptime(DateOnly Day, double? Percent, TimeSpan Downtime);

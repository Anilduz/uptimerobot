using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Monitoring;

public sealed record MonitorUptime(List<DayUptime> Days, double? Percent);

public sealed record SeriesPoint(DateTime T, int? Avg, int? Max);

/// <summary>Reads history for the panel, the status pages and the API.</summary>
public sealed class UptimeReader(AppDbContext db, TimeProvider clock)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<Dictionary<int, MonitorUptime>> ForAsync(IReadOnlyCollection<SiteMonitor> monitors, int days, CancellationToken ct)
    {
        var now = Now;
        var from = now.Date.AddDays(1 - days);
        var outages = await OutagesAsync(monitors.Select(m => m.Id).ToList(), from, ct);
        return monitors.ToDictionary(m => m.Id, m =>
        {
            var own = outages[m.Id].ToList();
            return new MonitorUptime(
                UptimeCalculator.Days(own, now, m.CreatedAtUtc, days), UptimeCalculator.Percent(own, from, now, m.CreatedAtUtc));
        });
    }

    public async Task<double?[]> PercentsAsync(SiteMonitor m, int[] days, CancellationToken ct)
    {
        var now = Now;
        var outages = (await OutagesAsync([m.Id], now.AddDays(-days.Max()), ct))[m.Id].ToList();
        return days.Select(d => UptimeCalculator.Percent(outages, now.AddDays(-d), now, m.CreatedAtUtc)).ToArray();
    }

    private async Task<ILookup<int, Outage>> OutagesAsync(List<int> ids, DateTime from, CancellationToken ct) =>
        (await db.Incidents.Where(i => ids.Contains(i.MonitorId) && (i.ResolvedAtUtc == null || i.ResolvedAtUtc > from))
            .Select(i => new { i.MonitorId, i.StartedAtUtc, i.ResolvedAtUtc }).ToListAsync(ct))
        .ToLookup(i => i.MonitorId, i => new Outage(i.StartedAtUtc, i.ResolvedAtUtc));

    /// <summary>Response times. A point without values is a gap: nothing was measured then.</summary>
    public async Task<List<SeriesPoint>> SeriesAsync(int monitorId, string range, CancellationToken ct)
    {
        var now = Now;
        if (range is not ("7d" or "30d" or "90d"))
        {
            // The last day comes from the raw results, averaged over ten minutes.
            var from = Floor(now.AddDays(-1), TimeSpan.FromMinutes(10));
            var raw = await db.CheckResults.Where(r => r.MonitorId == monitorId && r.AtUtc >= from && r.IsUp && r.ResponseMs != null)
                .Select(r => new { r.AtUtc, Ms = r.ResponseMs!.Value }).ToListAsync(ct);
            var groups = raw.GroupBy(r => Floor(r.AtUtc, TimeSpan.FromMinutes(10)))
                .ToDictionary(g => g.Key, g => ((int)g.Average(r => r.Ms), g.Max(r => r.Ms)));
            return Fill(from, now, TimeSpan.FromMinutes(10), groups);
        }

        var (days, period, step) = range switch
        {
            "7d" => (7, StatPeriod.Hour, TimeSpan.FromHours(1)),
            "30d" => (30, StatPeriod.Hour, TimeSpan.FromHours(6)),
            _ => (90, StatPeriod.Day, TimeSpan.FromDays(1)),
        };
        var start = now.Date.AddDays(1 - days);
        var stats = await db.CheckStats.AsNoTracking()
            .Where(s => s.MonitorId == monitorId && s.Period == period && s.StartUtc >= start && s.TimedChecks > 0).ToListAsync(ct);
        var points = stats.GroupBy(s => Floor(s.StartUtc, step))
            .ToDictionary(g => g.Key, g => ((int)(g.Sum(s => s.SumMs) / g.Sum(s => s.TimedChecks)), g.Max(s => s.MaxMs)));
        return Fill(start, now, step, points);
    }

    private static List<SeriesPoint> Fill(DateTime from, DateTime to, TimeSpan step, Dictionary<DateTime, (int Avg, int Max)> values)
    {
        var result = new List<SeriesPoint>();
        for (var t = from; t <= to; t += step)
            result.Add(values.TryGetValue(t, out var v) ? new SeriesPoint(t, v.Avg, v.Max) : new SeriesPoint(t, null, null));
        return result;
    }

    private static DateTime Floor(DateTime t, TimeSpan step) => new(t.Ticks - t.Ticks % step.Ticks, DateTimeKind.Utc);
}

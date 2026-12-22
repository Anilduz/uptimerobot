using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Monitoring;

/// <summary>Writes a result, opens or closes the incident and queues the alerts, all in one transaction.</summary>
public sealed class CheckRecorder(AppDbContext db, AlertWriter alerts, LiveUpdates live, TimeProvider clock)
{
    public async Task RecordAsync(int monitorId, Guid lease, CheckOutcome outcome, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await ReleaseAsync(monitorId, lease, ct)) return;

        var now = clock.GetUtcNow().UtcDateTime;
        var monitor = await db.Monitors.Include(m => m.Contacts).FirstAsync(m => m.Id == monitorId, ct);
        var before = monitor.Status;
        var transition = MonitorState.Apply(monitor, outcome, now);
        monitor.NextCheckAtUtc = MonitorState.NextCheck(monitor, now);

        db.CheckResults.Add(new CheckResult
        {
            MonitorId = monitorId, AtUtc = now, IsUp = outcome.IsUp,
            ResponseMs = outcome.ResponseMs, StatusCode = outcome.StatusCode, Error = outcome.Error,
        });
        await AddToStatAsync(monitorId, StatPeriod.Hour, now.Date.AddHours(now.Hour), outcome, ct);
        await AddToStatAsync(monitorId, StatPeriod.Day, now.Date, outcome, ct);

        if (transition == Transition.WentDown)
        {
            var incident = new Incident
            {
                MonitorId = monitorId, StartedAtUtc = monitor.StatusSinceUtc,
                Error = outcome.Error!, StatusCode = outcome.StatusCode,
            };
            db.Incidents.Add(incident);
            await alerts.QueueAsync(monitor, incident, now, ct);
        }
        else if (transition == Transition.Recovered)
        {
            var incident = await db.Incidents.FirstOrDefaultAsync(i => i.MonitorId == monitorId && i.ResolvedAtUtc == null, ct);
            if (incident is not null)
            {
                incident.ResolvedAtUtc = now;
                await alerts.QueueAsync(monitor, incident, now, ct);
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        live.Publish(monitor.UserId);
    }

    /// <summary>Gives the monitor back without a result: maintenance, no first heartbeat yet, or our own network is down.</summary>
    public async Task SkipAsync(int monitorId, Guid lease, CancellationToken ct)
    {
        var next = clock.GetUtcNow().UtcDateTime.AddSeconds(60);
        await db.Monitors.Where(m => m.Id == monitorId && m.LeaseId == lease).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.LeaseId, (Guid?)null)
            .SetProperty(m => m.LeaseUntilUtc, (DateTime?)null)
            .SetProperty(m => m.NextCheckAtUtc, next), ct);
    }

    /// <summary>
    /// False when the user paused or edited the monitor during the check, which cancels the claim: that result is dropped.
    /// Running this first also locks the row until the transaction ends.
    /// </summary>
    private async Task<bool> ReleaseAsync(int monitorId, Guid lease, CancellationToken ct) =>
        await db.Monitors.Where(m => m.Id == monitorId && m.LeaseId == lease).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.LeaseId, (Guid?)null)
            .SetProperty(m => m.LeaseUntilUtc, (DateTime?)null), ct) == 1;

    private async Task AddToStatAsync(int monitorId, StatPeriod period, DateTime start, CheckOutcome o, CancellationToken ct)
    {
        var stat = await db.CheckStats.FindAsync([monitorId, period, start], ct);
        if (stat is null)
        {
            stat = new CheckStat { MonitorId = monitorId, Period = period, StartUtc = start };
            db.CheckStats.Add(stat);
        }
        stat.Checks++;
        if (!o.IsUp) stat.Failures++;
        if (o is { IsUp: true, ResponseMs: { } ms })
        {
            stat.TimedChecks++;
            stat.SumMs += ms;
            stat.MaxMs = Math.Max(stat.MaxMs, ms);
        }
    }
}

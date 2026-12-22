using Ayakta.Web.Data.Entities;

namespace Ayakta.Web.Monitoring;

public enum Transition { None, WentDown, Recovered }

/// <summary>The rules for turning single results into "up" or "down". Pure logic, so every rule has a unit test.</summary>
public static class MonitorState
{
    private static readonly TimeSpan ConfirmDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxDelayWhenDown = TimeSpan.FromSeconds(60);

    /// <summary>
    /// One failure is only a suspicion: we look again after 30 seconds and call it an outage when
    /// <see cref="SiteMonitor.FailureThreshold"/> checks in a row have failed. One success ends an outage.
    /// </summary>
    public static Transition Apply(SiteMonitor m, CheckOutcome outcome, DateTime now)
    {
        m.LastCheckAtUtc = now;
        m.LastResponseMs = outcome.ResponseMs;
        m.LastError = outcome.Error;
        m.LastStatusCode = outcome.StatusCode;
        if (outcome.SslExpiresAtUtc is { } expires && expires != m.SslExpiresAtUtc)
        {
            m.SslExpiresAtUtc = expires;
            m.SslWarnedAtDays = null; // A renewed certificate starts a new countdown.
        }

        if (outcome.IsUp)
        {
            m.ConsecutiveFailures = 0;
            m.FirstFailureAtUtc = null;
            if (m.Status == MonitorStatus.Up) return Transition.None;
            var recovered = m.Status == MonitorStatus.Down;
            m.Status = MonitorStatus.Up;
            m.StatusSinceUtc = now;
            return recovered ? Transition.Recovered : Transition.None;
        }

        m.ConsecutiveFailures++;
        m.FirstFailureAtUtc ??= now;
        // A heartbeat already had its grace period, so one miss is enough.
        var threshold = m.Type == MonitorType.Heartbeat ? 1 : m.FailureThreshold;
        if (m.Status == MonitorStatus.Down || m.ConsecutiveFailures < threshold) return Transition.None;
        m.Status = MonitorStatus.Down;
        m.StatusSinceUtc = m.FirstFailureAtUtc.Value;
        return Transition.WentDown;
    }

    public static DateTime NextCheck(SiteMonitor m, DateTime now)
    {
        var interval = TimeSpan.FromSeconds(m.IntervalSeconds);
        if (m.Type == MonitorType.Heartbeat) return now + Min(interval, MaxDelayWhenDown);
        if (m.Status == MonitorStatus.Down) return now + Min(interval, MaxDelayWhenDown);
        if (m.ConsecutiveFailures > 0) return now + Min(interval, ConfirmDelay);
        // Count from the planned time, so a 60 second monitor does not slowly drift. After a long stop we do
        // not run the missed checks one by one, we just start again from now.
        var next = m.NextCheckAtUtc + interval;
        return next > now ? next : now + interval;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}

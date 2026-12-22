namespace Ayakta.Web.Data.Entities;

/// <summary>One raw measurement. Kept for a few days, then only the summaries in <see cref="CheckStat"/> remain.</summary>
public class CheckResult
{
    public long Id { get; set; }
    public int MonitorId { get; set; }
    public DateTime AtUtc { get; set; }
    public bool IsUp { get; set; }
    public int? ResponseMs { get; set; }
    public int? StatusCode { get; set; }
    public string? Error { get; set; }
}

public enum StatPeriod { Hour = 0, Day = 1 }

/// <summary>Response time summary of one hour or one day.</summary>
public class CheckStat
{
    public int MonitorId { get; set; }
    public StatPeriod Period { get; set; }
    public DateTime StartUtc { get; set; }
    public int Checks { get; set; }
    public int Failures { get; set; }
    public int TimedChecks { get; set; }
    public long SumMs { get; set; }
    public int MaxMs { get; set; }
}

/// <summary>A confirmed outage. Uptime percentages are calculated from these, not from check counts.</summary>
public class Incident
{
    public int Id { get; set; }
    public int MonitorId { get; set; }
    public SiteMonitor? Monitor { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public DateTime? ResolvedAtUtc { get; set; }
    /// <summary>A code from <see cref="Monitoring.CheckErrors"/>, translated when shown.</summary>
    public required string Error { get; set; }
    public int? StatusCode { get; set; }
}

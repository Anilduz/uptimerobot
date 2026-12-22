namespace Ayakta.Web.Data.Entities;

public enum MonitorType { Http = 0, Keyword = 1, Ping = 2, Port = 3, Heartbeat = 4 }

public enum MonitorStatus { Pending = 0, Up = 1, Down = 2, Paused = 3 }

/// <summary>Something we watch, with both its settings and its current state.</summary>
public class SiteMonitor
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public required string Name { get; set; }
    public MonitorType Type { get; set; }

    /// <summary>URL for Http and Keyword, host name or IP for Ping and Port, empty for Heartbeat.</summary>
    public string Target { get; set; } = "";
    public int? Port { get; set; }
    public string? Keyword { get; set; }
    /// <summary>True: the keyword must be on the page. False: it must not be.</summary>
    public bool KeywordMustExist { get; set; } = true;
    public string HttpMethod { get; set; } = "GET";
    /// <summary>For example "200-399" or "200,204,301".</summary>
    public string ExpectedStatus { get; set; } = "200-399";
    public bool IgnoreTlsErrors { get; set; }
    public int IntervalSeconds { get; set; } = 300;
    public int TimeoutSeconds { get; set; } = 15;
    /// <summary>How many failures in a row open an incident.</summary>
    public int FailureThreshold { get; set; } = 2;
    public string? HeartbeatToken { get; set; }
    public int GraceSeconds { get; set; } = 60;

    public MonitorStatus Status { get; set; }
    public DateTime StatusSinceUtc { get; set; }
    public int ConsecutiveFailures { get; set; }
    public DateTime? FirstFailureAtUtc { get; set; }
    public DateTime? LastCheckAtUtc { get; set; }
    public int? LastResponseMs { get; set; }
    public string? LastError { get; set; }
    public int? LastStatusCode { get; set; }
    public DateTime? LastHeartbeatAtUtc { get; set; }

    public DateTime NextCheckAtUtc { get; set; }
    /// <summary>Set while a worker is checking this monitor. See MonitorScheduler.</summary>
    public Guid? LeaseId { get; set; }
    public DateTime? LeaseUntilUtc { get; set; }

    public DateTime? SslExpiresAtUtc { get; set; }
    public int? SslWarnedAtDays { get; set; }
    public DateTime? DomainExpiresAtUtc { get; set; }
    public int? DomainWarnedAtDays { get; set; }
    public DateTime? DomainCheckedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public List<AlertContact> Contacts { get; set; } = [];
    public List<StatusPage> StatusPages { get; set; } = [];
    public List<MaintenanceWindow> MaintenanceWindows { get; set; } = [];
}

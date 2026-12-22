namespace Ayakta.Web.Data.Entities;

public enum ContactType { Email = 0, Telegram = 1, Slack = 2, Discord = 3, Webhook = 4 }

public class AlertContact
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public ContactType Type { get; set; }
    public required string Name { get; set; }
    /// <summary>E-mail address, Telegram chat id or webhook URL.</summary>
    public required string Address { get; set; }
    /// <summary>E-mail addresses get no alerts until their owner opens the confirmation link.</summary>
    public bool IsVerified { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public List<SiteMonitor> Monitors { get; set; } = [];
}

public enum RepeatRule { Once = 0, Daily = 1, Weekly = 2 }

/// <summary>Planned work. Checks are skipped and no alert is sent while a window is active.</summary>
public class MaintenanceWindow
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public required string Name { get; set; }
    /// <summary>Wall-clock time in <see cref="TimeZoneId"/>, so that a daily window stays at 03:00 across clock changes.</summary>
    public DateTime StartsAtLocal { get; set; }
    public required string TimeZoneId { get; set; }
    public int DurationMinutes { get; set; }
    public RepeatRule Repeat { get; set; }
    public bool AllMonitors { get; set; }
    public List<SiteMonitor> Monitors { get; set; } = [];
}

public class StatusPage
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public required string Slug { get; set; }
    public required string Title { get; set; }
    public string? Description { get; set; }
    public string Language { get; set; } = "en";
    public bool IsPublished { get; set; } = true;
    public bool AllowIndexing { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public List<SiteMonitor> Monitors { get; set; } = [];
}

/// <summary>
/// A message waiting to be delivered. It is saved in the same transaction as the event that caused it,
/// so a crash can delay an alert but never lose it.
/// </summary>
public class OutboxMessage
{
    public long Id { get; set; }
    public int? UserId { get; set; }
    public ContactType Channel { get; set; }
    public required string Address { get; set; }
    public required string Subject { get; set; }
    /// <summary>Emptied after delivery.</summary>
    public required string Body { get; set; }
    /// <summary>JSON for generic webhooks.</summary>
    public string? Payload { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime NextAttemptAtUtc { get; set; }
    public int Attempts { get; set; }
    public DateTime? SentAtUtc { get; set; }
    public bool Failed { get; set; }
    public string? LastError { get; set; }
}

public class AppSetting
{
    public required string Key { get; set; }
    public required string Value { get; set; }
}

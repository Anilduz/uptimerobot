using System.Text.RegularExpressions;
using Ayakta.Web.Accounts;
using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Settings;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Monitoring;

/// <summary>What a user can enter for a monitor. The web form and the JSON API share it.</summary>
public sealed class MonitorInput
{
    public string? Name { get; set; }
    public MonitorType Type { get; set; }
    public string? Target { get; set; }
    public int? Port { get; set; }
    public string? Keyword { get; set; }
    public bool KeywordMustExist { get; set; } = true;
    public string HttpMethod { get; set; } = "GET";
    public string? ExpectedStatus { get; set; } = "200-399";
    public bool IgnoreTlsErrors { get; set; }
    public int IntervalSeconds { get; set; } = 300;
    public int TimeoutSeconds { get; set; } = 15;
    public int FailureThreshold { get; set; } = 2;
    public int GraceSeconds { get; set; } = 300;
    /// <summary>Null means "all my confirmed contacts" (the API default).</summary>
    public List<int>? ContactIds { get; set; }

    public static MonitorInput From(SiteMonitor m) => new()
    {
        Name = m.Name, Type = m.Type, Target = m.Target, Port = m.Port, Keyword = m.Keyword, KeywordMustExist = m.KeywordMustExist,
        HttpMethod = m.HttpMethod, ExpectedStatus = m.ExpectedStatus, IgnoreTlsErrors = m.IgnoreTlsErrors,
        IntervalSeconds = m.IntervalSeconds, TimeoutSeconds = m.TimeoutSeconds, FailureThreshold = m.FailureThreshold,
        GraceSeconds = m.GraceSeconds, ContactIds = m.Contacts.Select(c => c.Id).ToList(),
    };
}

/// <summary>Creates, changes and pauses monitors. Errors are (field, text key) pairs.</summary>
public sealed partial class MonitorService(AppDbContext db, SettingsStore settings, LiveUpdates live, TimeProvider clock)
{
    public static readonly int[] Intervals = [30, 60, 120, 300, 600, 900, 1800, 3600, 21600, 43200, 86400];

    public async Task<(SiteMonitor? Monitor, Dictionary<string, string> Errors)> SaveAsync(
        int userId, int? id, MonitorInput input, CancellationToken ct)
    {
        var s = await settings.GetAsync(ct);
        var errors = Clean(input, s.MinIntervalSeconds);
        var monitor = id is null ? null : await db.Monitors.Include(m => m.Contacts).FirstOrDefaultAsync(m => m.Id == id && m.UserId == userId, ct);
        if (id is not null && monitor is null) return (null, errors);
        if (id is null && await db.Monitors.CountAsync(m => m.UserId == userId, ct) >= s.MaxMonitorsPerUser) errors[""] = "monitor.err.limit";
        if (errors.Count > 0) return (monitor, errors);

        var now = clock.GetUtcNow().UtcDateTime;
        if (monitor is null)
        {
            monitor = new SiteMonitor { UserId = userId, Name = "", CreatedAtUtc = now, StatusSinceUtc = now };
            db.Monitors.Add(monitor);
        }
        else
        {
            // Another address or type means the old state says nothing about the new one.
            if (monitor.Type != input.Type || monitor.Target != input.Target || monitor.Port != input.Port)
            {
                await CloseIncidentAsync(monitor.Id, now, ct);
                Reset(monitor, now);
                (monitor.SslExpiresAtUtc, monitor.SslWarnedAtDays) = (null, null);
                (monitor.DomainExpiresAtUtc, monitor.DomainWarnedAtDays, monitor.DomainCheckedAtUtc) = (null, null, null);
                (monitor.LastHeartbeatAtUtc, monitor.LastResponseMs) = (null, null);
            }
        }

        monitor.Name = input.Name!;
        monitor.Type = input.Type;
        monitor.Target = input.Target!;
        monitor.Port = input.Port;
        monitor.Keyword = input.Keyword;
        monitor.KeywordMustExist = input.KeywordMustExist;
        monitor.HttpMethod = input.HttpMethod;
        monitor.ExpectedStatus = input.ExpectedStatus!;
        monitor.IgnoreTlsErrors = input.IgnoreTlsErrors;
        monitor.IntervalSeconds = input.IntervalSeconds;
        monitor.TimeoutSeconds = input.TimeoutSeconds;
        monitor.FailureThreshold = input.FailureThreshold;
        monitor.GraceSeconds = input.GraceSeconds;
        if (input.Type == MonitorType.Heartbeat) monitor.HeartbeatToken ??= AccountService.NewToken();
        monitor.NextCheckAtUtc = now;
        // Dropping the claim makes a check that is running right now throw its result away.
        (monitor.LeaseId, monitor.LeaseUntilUtc) = (null, null);

        var contacts = await db.Contacts.Where(c => c.UserId == userId).ToListAsync(ct);
        monitor.Contacts = contacts.Where(c => input.ContactIds?.Contains(c.Id) ?? c.IsVerified).ToList();
        await db.SaveChangesAsync(ct);
        live.Publish(userId);
        return (monitor, errors);
    }

    /// <summary>Tidies the input and fills in what the chosen type does not need.</summary>
    internal static Dictionary<string, string> Clean(MonitorInput i, int minInterval)
    {
        var e = new Dictionary<string, string>();
        i.Name = i.Name?.Trim() ?? "";
        i.Target = i.Target?.Trim() ?? "";
        if (!Enum.IsDefined(i.Type)) e[nameof(i.Type)] = "err.invalid";

        var isHttp = i.Type is MonitorType.Http or MonitorType.Keyword;
        if (isHttp)
        {
            if (i.Target != "" && !i.Target.Contains("://")) i.Target = "https://" + i.Target;
            if (i.Target.Length > 2000 || !Uri.TryCreate(i.Target, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https") || uri.Host == "") e[nameof(i.Target)] = "monitor.err.url";
            else if (uri.UserInfo != "") e[nameof(i.Target)] = "monitor.err.userinfo";
            if (!StatusCodeRange.TryParse(i.ExpectedStatus, out _) || i.ExpectedStatus!.Length > 100) e[nameof(i.ExpectedStatus)] = "monitor.err.status";
            if (i.HttpMethod is not ("GET" or "HEAD")) e[nameof(i.HttpMethod)] = "err.invalid";
        }
        else
        {
            (i.ExpectedStatus, i.HttpMethod, i.IgnoreTlsErrors) = ("200-399", "GET", false);
            if (i.Type == MonitorType.Heartbeat) i.Target = "";
            else if (Uri.CheckHostName(i.Target) == UriHostNameType.Unknown || i.Target.Length > 253) e[nameof(i.Target)] = "monitor.err.host";
        }

        if (i.Type == MonitorType.Keyword)
        {
            i.HttpMethod = "GET"; // HEAD has no page to search.
            i.Keyword = i.Keyword?.Trim();
            if (string.IsNullOrEmpty(i.Keyword) || i.Keyword.Length > 200) e[nameof(i.Keyword)] = "monitor.err.keyword";
        }
        else i.Keyword = null;

        if (i.Type != MonitorType.Port) i.Port = null;
        else if (i.Port is not (>= 1 and <= 65535)) e[nameof(i.Port)] = "monitor.err.port";

        if (i.Name == "") i.Name = isHttp && Uri.TryCreate(i.Target, UriKind.Absolute, out var u) ? u.Host : i.Target;
        if (i.Name == "" || i.Name.Length > 100) e[nameof(i.Name)] = "monitor.err.name";
        if (i.IntervalSeconds < minInterval || i.IntervalSeconds > 86400) e[nameof(i.IntervalSeconds)] = "monitor.err.interval";
        if (i.TimeoutSeconds is < 1 or > 60) e[nameof(i.TimeoutSeconds)] = "err.invalid";
        if (i.FailureThreshold is < 1 or > 10) e[nameof(i.FailureThreshold)] = "err.invalid";
        if (i.GraceSeconds is < 0 or > 86400) e[nameof(i.GraceSeconds)] = "err.invalid";
        return e;
    }

    public async Task<bool> SetPausedAsync(int userId, int id, bool paused, CancellationToken ct)
    {
        var m = await db.Monitors.FirstOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct);
        if (m is null) return false;
        if (paused == (m.Status == MonitorStatus.Paused)) return true;
        var now = clock.GetUtcNow().UtcDateTime;
        if (paused) await CloseIncidentAsync(id, now, ct);
        Reset(m, now);
        if (paused) m.Status = MonitorStatus.Paused;
        // After a pause the last heartbeat is old by definition; wait for a new one instead of raising an alarm.
        else m.LastHeartbeatAtUtc = null;
        m.NextCheckAtUtc = now;
        (m.LeaseId, m.LeaseUntilUtc) = (null, null);
        await db.SaveChangesAsync(ct);
        live.Publish(userId);
        return true;
    }

    public async Task<bool> DeleteAsync(int userId, int id, CancellationToken ct)
    {
        var deleted = await db.Monitors.Where(m => m.Id == id && m.UserId == userId).ExecuteDeleteAsync(ct) == 1;
        if (deleted) live.Publish(userId);
        return deleted;
    }

    /// <summary>Asks for a check right away, or ten seconds after the last one so that the button cannot flood a site.</summary>
    public async Task CheckNowAsync(int userId, int id, CancellationToken ct)
    {
        var last = await db.Monitors.Where(m => m.Id == id && m.UserId == userId).Select(m => m.LastCheckAtUtc).FirstOrDefaultAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var at = last?.AddSeconds(10) is { } earliest && earliest > now ? earliest : now;
        await db.Monitors.Where(m => m.Id == id && m.UserId == userId && m.NextCheckAtUtc > at)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.NextCheckAtUtc, at), ct);
    }

    public async Task<bool> HeartbeatAsync(string token, CancellationToken ct)
    {
        if (!TokenShape().IsMatch(token)) return false;
        var now = clock.GetUtcNow().UtcDateTime;
        return await db.Monitors.Where(m => m.HeartbeatToken == token && m.Type == MonitorType.Heartbeat)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.LastHeartbeatAtUtc, now)
                .SetProperty(m => m.NextCheckAtUtc, m => m.Status == MonitorStatus.Up ? m.NextCheckAtUtc : now), ct) == 1;
    }

    private static void Reset(SiteMonitor m, DateTime now)
    {
        m.Status = MonitorStatus.Pending;
        m.StatusSinceUtc = now;
        m.ConsecutiveFailures = 0;
        m.FirstFailureAtUtc = null;
        m.LastError = null;
    }

    private async Task CloseIncidentAsync(int monitorId, DateTime now, CancellationToken ct)
    {
        foreach (var i in await db.Incidents.Where(i => i.MonitorId == monitorId && i.ResolvedAtUtc == null).ToListAsync(ct))
            i.ResolvedAtUtc = now;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{32}$")]
    private static partial Regex TokenShape();
}

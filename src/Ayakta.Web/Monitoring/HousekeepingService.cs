using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Notifications;
using Ayakta.Web.Settings;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Monitoring;

/// <summary>Slow background work, every ten minutes: expiry dates, expiry warnings and deleting old data.</summary>
public sealed class HousekeepingService(IServiceScopeFactory scopes, TimeProvider clock, ILogger<HousekeepingService> logger)
    : BackgroundService
{
    /// <summary>Days before expiry at which we warn. Each step is sent once.</summary>
    private static readonly int[] WarnAtDays = [30, 14, 7, 3, 1];

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        var lastCleanup = DateTimeOffset.MinValue;
        do
        {
            await TryAsync("Domain lookup", RefreshDomainsAsync, stop);
            await TryAsync("Expiry warnings", WarnAsync, stop);
            if (clock.GetUtcNow() - lastCleanup >= TimeSpan.FromHours(1))
            {
                await TryAsync("Cleanup", CleanUpAsync, stop);
                lastCleanup = clock.GetUtcNow();
            }
        } while (await timer.WaitForNextTickAsync(stop));
    }

    private async Task TryAsync(string name, Func<IServiceProvider, CancellationToken, Task> work, CancellationToken stop)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await work(scope.ServiceProvider, stop);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "{Work} failed.", name); }
    }

    private async Task RefreshDomainsAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var lookup = services.GetRequiredService<DomainLookup>();
        var now = clock.GetUtcNow().UtcDateTime;
        var yesterday = now.AddDays(-1);
        var due = await db.Monitors.AsNoTracking()
            .Where(m => (m.Type == MonitorType.Http || m.Type == MonitorType.Keyword) && m.Status != MonitorStatus.Paused
                        && (m.DomainCheckedAtUtc == null || m.DomainCheckedAtUtc < yesterday))
            .OrderBy(m => m.DomainCheckedAtUtc).Take(50).ToListAsync(ct);
        // Several monitors often share one domain; ask the registry once.
        foreach (var group in due.GroupBy(m => new Uri(m.Target).IdnHost))
        {
            var expires = await lookup.FindExpiryAsync(group.Key, ct);
            var ids = group.Select(m => m.Id).ToList();
            await db.Monitors.Where(m => ids.Contains(m.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.DomainCheckedAtUtc, now), ct);
            // A failed lookup keeps the date we already know.
            if (expires is not null)
                await db.Monitors.Where(m => ids.Contains(m.Id) && (m.DomainExpiresAtUtc == null || m.DomainExpiresAtUtc != expires))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(m => m.DomainExpiresAtUtc, expires)
                        .SetProperty(m => m.DomainWarnedAtDays, (int?)null), ct);
        }
    }

    internal async Task WarnAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var alerts = services.GetRequiredService<AlertWriter>();
        var now = clock.GetUtcNow().UtcDateTime;
        var horizon = now.AddDays(WarnAtDays[0]);
        var monitors = await db.Monitors.Include(m => m.Contacts)
            .Where(m => m.Status != MonitorStatus.Paused
                        && (m.SslExpiresAtUtc < horizon || m.DomainExpiresAtUtc < horizon)).ToListAsync(ct);
        foreach (var m in monitors)
        {
            if (NextWarning(m.SslExpiresAtUtc, m.SslWarnedAtDays, now) is { } ssl)
            {
                m.SslWarnedAtDays = ssl;
                await alerts.QueueExpiryAsync(m, "ssl", m.SslExpiresAtUtc!.Value, now, ct);
            }
            if (NextWarning(m.DomainExpiresAtUtc, m.DomainWarnedAtDays, now) is { } domain)
            {
                m.DomainWarnedAtDays = domain;
                await alerts.QueueExpiryAsync(m, "domain", m.DomainExpiresAtUtc!.Value, now, ct);
            }
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The warning step that is due now, or null when it was already sent, or the date is far away or past.</summary>
    internal static int? NextWarning(DateTime? expires, int? warnedAt, DateTime now)
    {
        if (expires is not { } e || e <= now) return null;
        var left = (e - now).TotalDays;
        var step = WarnAtDays.Where(d => left <= d).Select(d => (int?)d).Min();
        return step is null || step >= warnedAt ? null : step;
    }

    internal async Task CleanUpAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var s = await services.GetRequiredService<SettingsStore>().GetAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var (raw, hourly, history, mail) =
            (now.AddDays(-s.RawRetentionDays), now.AddDays(-90), now.AddDays(-s.HistoryRetentionDays), now.AddDays(-30));

        // In batches: one huge DELETE would lock the table while checks are trying to write to it.
        int deleted;
        do
        {
            deleted = await db.CheckResults.Where(r => db.CheckResults.Where(x => x.AtUtc < raw)
                .OrderBy(x => x.AtUtc).Take(5000).Select(x => x.Id).Contains(r.Id)).ExecuteDeleteAsync(ct);
        } while (deleted == 5000);
        await db.CheckStats.Where(x => (x.Period == StatPeriod.Hour && x.StartUtc < hourly) || x.StartUtc < history).ExecuteDeleteAsync(ct);
        await db.Incidents.Where(x => x.ResolvedAtUtc < history).ExecuteDeleteAsync(ct);
        await db.Outbox.Where(x => x.CreatedAtUtc < mail).ExecuteDeleteAsync(ct);
    }
}

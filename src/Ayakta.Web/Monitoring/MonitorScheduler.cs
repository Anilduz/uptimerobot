using System.Net.Sockets;
using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Settings;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Monitoring;

/// <summary>
/// Finds monitors that are due and checks them.
/// <para>
/// The plan lives in the database (NextCheckAtUtc), not in memory, so a restart simply continues. Before a check
/// starts, the worker claims the monitor with one conditional UPDATE. The database lets only one claim win, so the
/// same check never runs twice even with several copies of the app. If a worker dies, its claim expires and another takes over.
/// </para>
/// </summary>
public sealed class MonitorScheduler(
    IServiceScopeFactory scopes, MonitorChecker checker, SettingsStore settings, TimeProvider clock,
    ILogger<MonitorScheduler> logger) : BackgroundService
{
    private const int MaxParallel = 25;
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var slots = new SemaphoreSlim(MaxParallel);
        using var timer = new PeriodicTimer(Poll);
        do
        {
            try
            {
                foreach (var id in await FindDueAsync(slots.CurrentCount, stop))
                {
                    await slots.WaitAsync(stop);
                    _ = RunAsync(id, slots, stop);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not read the monitors that are due; trying again.");
            }
        } while (await timer.WaitForNextTickAsync(stop));
    }

    private async Task RunAsync(int id, SemaphoreSlim slots, CancellationToken stop)
    {
        try { await CheckOneAsync(id, stop); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogError(ex, "Check of monitor {MonitorId} failed unexpectedly.", id); }
        finally
        {
            try { slots.Release(); } catch (ObjectDisposedException) { /* The app is stopping. */ }
        }
    }

    private async Task<List<int>> FindDueAsync(int max, CancellationToken ct)
    {
        if (max == 0) return [];
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = clock.GetUtcNow().UtcDateTime;
        return await db.Monitors
            .Where(m => m.Status != MonitorStatus.Paused && m.NextCheckAtUtc <= now
                        && (m.LeaseUntilUtc == null || m.LeaseUntilUtc < now))
            .OrderBy(m => m.NextCheckAtUtc).Select(m => m.Id).Take(max).ToListAsync(ct);
    }

    /// <summary>Claims and checks one monitor. Returns false when another worker has it or it is no longer due.</summary>
    public async Task<bool> CheckOneAsync(int id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = clock.GetUtcNow().UtcDateTime;
        var lease = Guid.NewGuid();

        // The longest check allowed is 60 seconds, so two minutes means the worker is gone.
        var claimed = await db.Monitors
            .Where(m => m.Id == id && m.Status != MonitorStatus.Paused && m.NextCheckAtUtc <= now
                        && (m.LeaseUntilUtc == null || m.LeaseUntilUtc < now))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.LeaseId, lease)
                .SetProperty(m => m.LeaseUntilUtc, now.AddMinutes(2)), ct);
        if (claimed == 0) return false;

        var monitor = await db.Monitors.AsNoTracking().FirstAsync(m => m.Id == id, ct);
        var recorder = scope.ServiceProvider.GetRequiredService<CheckRecorder>();

        var windows = await db.MaintenanceWindows.AsNoTracking()
            .Where(w => w.UserId == monitor.UserId && (w.AllMonitors || w.Monitors.Any(m => m.Id == id))).ToListAsync(ct);
        var waitingForFirstBeat = monitor is { Type: MonitorType.Heartbeat, LastHeartbeatAtUtc: null };
        if (waitingForFirstBeat || windows.Any(w => MaintenanceSchedule.IsActive(w, now)))
        {
            await recorder.SkipAsync(id, lease, ct);
            return true;
        }

        var outcome = await checker.CheckAsync(monitor, ct);
        if (!outcome.IsUp && CheckErrors.CouldBeOurNetwork(outcome.Error) && !await WeAreOnlineAsync(ct))
        {
            logger.LogWarning("Our own connection looks down; the result of monitor {MonitorId} was ignored.", id);
            await recorder.SkipAsync(id, lease, ct);
            return true;
        }
        await recorder.RecordAsync(id, lease, outcome, ct);
        return true;
    }

    /// <summary>One reachable canary is enough to say that the problem is on the other side.</summary>
    private async Task<bool> WeAreOnlineAsync(CancellationToken ct)
    {
        var canaries = (await settings.GetAsync(ct)).CanaryHosts
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (canaries.Length == 0) return true;

        var results = await Task.WhenAll(canaries.Select(async canary =>
        {
            var colon = canary.LastIndexOf(':');
            if (colon < 1 || !int.TryParse(canary[(colon + 1)..], out var port)) return false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(canary[..colon], port, timeout.Token);
                return true;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException) { return false; }
        }));
        return results.Any(ok => ok);
    }
}

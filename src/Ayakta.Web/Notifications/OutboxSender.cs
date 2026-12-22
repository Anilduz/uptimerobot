using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Notifications;

/// <summary>
/// Delivers queued messages and retries with growing pauses. Delivery is "at least once": if the app stops right
/// after sending and before saving that fact, a message can arrive twice. For alerts that beats not arriving.
/// </summary>
public sealed class OutboxSender(IServiceScopeFactory scopes, TimeProvider clock, ILogger<OutboxSender> logger) : BackgroundService
{
    private static readonly TimeSpan[] RetryAfter =
        [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2)];

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            try { await SendDueAsync(stop); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Could not process the outbox; trying again."); }
        } while (await timer.WaitForNextTickAsync(stop));
    }

    public async Task SendDueAsync(CancellationToken ct)
    {
        List<OutboxMessage> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var now = clock.GetUtcNow().UtcDateTime;
            due = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Outbox.AsNoTracking()
                .Where(x => x.SentAtUtc == null && !x.Failed && x.NextAttemptAtUtc <= now)
                .OrderBy(x => x.NextAttemptAtUtc).Take(50).ToListAsync(ct);
        }
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = ct },
            async (message, token) => await SendOneAsync(message, token));
    }

    private async Task SendOneAsync(OutboxMessage message, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = clock.GetUtcNow().UtcDateTime;

        // Moving the next attempt forward is the claim: only one sender can change it from the value it read.
        var attempts = message.Attempts + 1;
        var retryAt = attempts <= RetryAfter.Length ? now + RetryAfter[attempts - 1] : now;
        var claimed = await db.Outbox
            .Where(x => x.Id == message.Id && x.Attempts == message.Attempts && x.SentAtUtc == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Attempts, attempts)
                .SetProperty(x => x.NextAttemptAtUtc, now.AddMinutes(1)), ct);
        if (claimed == 0) return;

        var row = db.Outbox.Where(x => x.Id == message.Id);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await scope.ServiceProvider.GetRequiredService<MessageSender>().SendAsync(message, timeout.Token);
            // The text may hold a one-time link, so it is not kept after delivery.
            await row.ExecuteUpdateAsync(s => s
                .SetProperty(x => x.SentAtUtc, now).SetProperty(x => x.Body, "").SetProperty(x => x.Payload, (string?)null)
                .SetProperty(x => x.LastError, (string?)null), CancellationToken.None);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var giveUp = attempts > RetryAfter.Length;
            var error = ex is MessageException ? ex.Message : ex.GetType().Name;
            logger.LogWarning("Message {Id} via {Channel} failed on attempt {Attempt}: {Error}", message.Id, message.Channel, attempts, error);
            await row.ExecuteUpdateAsync(s => s
                .SetProperty(x => x.LastError, error).SetProperty(x => x.Failed, giveUp).SetProperty(x => x.NextAttemptAtUtc, retryAt)
                .SetProperty(x => x.Body, x => giveUp ? "" : x.Body), CancellationToken.None);
        }
    }
}

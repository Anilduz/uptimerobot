using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Monitoring;
using Ayakta.Web.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ayakta.Tests;

public class MonitoringTests(App app) : IClassFixture<App>
{
    private Task<int> CountAsync<T>(Func<Ayakta.Web.Data.AppDbContext, IQueryable<T>> query) => app.WithDbAsync(db => query(db).CountAsync());

    [Fact]
    public async Task Outage_from_first_failure_to_recovery()
    {
        await using var site = await Target.StartAsync();
        await using var hook = await Target.StartAsync();
        var (_, user) = await app.SignUpAsync();
        var contact = new AlertContact { UserId = user.Id, Type = ContactType.Webhook, Name = "hook", Address = hook.Url, IsVerified = true };
        await app.WithDbAsync(db => { db.Add(contact); return db.SaveChangesAsync(); });
        var id = (await app.AddMonitorAsync(user.Id, new() { Target = site.Url })).Id;

        await app.CheckAsync(id);
        Assert.Equal(MonitorStatus.Up, (await app.MonitorAsync(id)).Status);

        site.Status = 503;
        await app.CheckAsync(id);
        Assert.Equal(0, await CountAsync(db => db.Incidents.Where(i => i.MonitorId == id)));
        await app.CheckAsync(id);
        await app.CheckAsync(id);
        var open = await app.WithDbAsync(db => db.Incidents.SingleAsync(i => i.MonitorId == id));
        Assert.Equal((CheckErrors.Status, 503, (DateTime?)null), (open.Error, open.StatusCode, open.ResolvedAtUtc));

        site.Status = 200;
        await app.CheckAsync(id);
        Assert.NotNull((await app.WithDbAsync(db => db.Incidents.SingleAsync(i => i.MonitorId == id))).ResolvedAtUtc);

        await app.Services.GetRequiredService<OutboxSender>().SendDueAsync(default);
        var events = hook.Received.Select(b => JsonDocument.Parse(b).RootElement.GetProperty("event").GetString()).Order();
        Assert.Equal(["down", "up"], events); // One message each, although three checks failed.

        var stat = await app.WithDbAsync(db => db.CheckStats.Where(s => s.MonitorId == id && s.Period == StatPeriod.Day).ToListAsync());
        Assert.Equal((5, 3), (stat.Sum(s => s.Checks), stat.Sum(s => s.Failures)));
    }

    [Fact]
    public async Task Same_check_never_runs_twice()
    {
        await using var site = await Target.StartAsync();
        var (_, user) = await app.SignUpAsync();
        var id = (await app.AddMonitorAsync(user.Id, new() { Target = site.Url })).Id;
        var scheduler = app.Services.GetRequiredService<MonitorScheduler>();
        var claims = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => scheduler.CheckOneAsync(id, default))));
        Assert.Single(claims, won => won);
        Assert.Single(site.Received);
    }

    [Fact]
    public async Task Abandoned_claim_expires()
    {
        await using var site = await Target.StartAsync();
        var (_, user) = await app.SignUpAsync();
        var id = (await app.AddMonitorAsync(user.Id, new() { Target = site.Url })).Id;
        var until = app.Clock.Now.AddMinutes(2);
        await app.WithDbAsync(db => db.Monitors.Where(m => m.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.LeaseId, Guid.NewGuid()).SetProperty(m => m.LeaseUntilUtc, until)));
        var scheduler = app.Services.GetRequiredService<MonitorScheduler>();
        Assert.False(await scheduler.CheckOneAsync(id, default));
        app.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.True(await scheduler.CheckOneAsync(id, default));
    }

    [Fact]
    public async Task Pausing_during_a_check_drops_its_result()
    {
        await using var site = await Target.StartAsync();
        var (_, user) = await app.SignUpAsync();
        var id = (await app.AddMonitorAsync(user.Id, new() { Target = site.Url })).Id;
        site.BeforeAnswer = () => app.WithServiceAsync<MonitorService, bool>(s => s.SetPausedAsync(user.Id, id, true, default));
        await app.CheckAsync(id);
        Assert.Equal(MonitorStatus.Paused, (await app.MonitorAsync(id)).Status);
        Assert.Equal(0, await CountAsync(db => db.CheckResults.Where(r => r.MonitorId == id)));
    }

    [Fact]
    public async Task Keyword_timeout_dns_and_port()
    {
        await using var site = await Target.StartAsync();
        var checker = app.Services.GetRequiredService<MonitorChecker>();
        async Task<string?> Error(SiteMonitor m) => (await checker.CheckAsync(m, default)).Error;
        SiteMonitor Keyword(string word, bool must) =>
            new() { Name = "x", Type = MonitorType.Keyword, Target = site.Url, Keyword = word, KeywordMustExist = must };

        Assert.Null(await Error(Keyword("FINE", true)));
        Assert.Equal(CheckErrors.KeywordMissing, await Error(Keyword("welcome", true)));
        Assert.Equal(CheckErrors.KeywordFound, await Error(Keyword("fine", false)));

        site.BeforeAnswer = () => Task.Delay(3000);
        Assert.Equal(CheckErrors.Timeout, await Error(new() { Name = "x", Target = site.Url, TimeoutSeconds = 1 }));
        Assert.Equal(CheckErrors.Dns, await Error(new() { Name = "x", Target = "http://does-not-exist.invalid" }));

        var port = new Uri(site.Url).Port;
        Assert.Null(await Error(new() { Name = "x", Type = MonitorType.Port, Target = "localhost", Port = port }));
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var freePort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        Assert.Equal(CheckErrors.Connect, await Error(new() { Name = "x", Type = MonitorType.Port, Target = "127.0.0.1", Port = freePort }));
    }

    [Fact]
    public async Task Bad_certificate_fails_but_its_date_is_kept()
    {
        var expires = DateTimeOffset.UtcNow.AddDays(20);
        await using var site = await Target.StartAsync(expires);
        var checker = app.Services.GetRequiredService<MonitorChecker>();
        var strict = await checker.CheckAsync(new() { Name = "x", Target = site.Url }, default);
        Assert.Equal((false, CheckErrors.Tls), (strict.IsUp, strict.Error));
        Assert.Equal(expires.UtcDateTime, strict.SslExpiresAtUtc!.Value, TimeSpan.FromSeconds(2));
        Assert.True((await checker.CheckAsync(new() { Name = "x", Target = site.Url, IgnoreTlsErrors = true }, default)).IsUp);
    }

    [Fact]
    public async Task Maintenance_skips_the_check()
    {
        await using var site = await Target.StartAsync();
        var (_, user) = await app.SignUpAsync();
        var id = (await app.AddMonitorAsync(user.Id, new() { Target = site.Url })).Id;
        await app.WithDbAsync(db =>
        {
            db.Add(new MaintenanceWindow
            {
                UserId = user.Id, Name = "x", TimeZoneId = "UTC", AllMonitors = true, DurationMinutes = 60,
                StartsAtLocal = DateTime.SpecifyKind(app.Clock.Now.AddMinutes(-5), DateTimeKind.Unspecified),
            });
            return db.SaveChangesAsync();
        });
        await app.CheckAsync(id);
        Assert.Empty(site.Received);
        app.Clock.Advance(TimeSpan.FromHours(2));
        await app.CheckAsync(id);
        Assert.Single(site.Received);
    }

    [Fact]
    public async Task Heartbeat_waits_for_the_first_report_then_alerts_on_silence()
    {
        var (_, user) = await app.SignUpAsync();
        var m = await app.AddMonitorAsync(user.Id, new() { Type = MonitorType.Heartbeat, Name = "backup", IntervalSeconds = 3600, GraceSeconds = 60 });
        var browser = app.Browser();
        await app.CheckAsync(m.Id);
        Assert.Equal(MonitorStatus.Pending, (await app.MonitorAsync(m.Id)).Status);

        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync($"/hb/{m.HeartbeatToken}")).StatusCode);
        await app.CheckAsync(m.Id);
        Assert.Equal(MonitorStatus.Up, (await app.MonitorAsync(m.Id)).Status);

        app.Clock.Advance(TimeSpan.FromMinutes(62));
        await app.CheckAsync(m.Id);
        Assert.Equal(MonitorStatus.Down, (await app.MonitorAsync(m.Id)).Status);

        await browser.PostAsync($"/hb/{m.HeartbeatToken}", null);
        await app.CheckAsync(m.Id);
        Assert.Equal(MonitorStatus.Up, (await app.MonitorAsync(m.Id)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/hb/" + new string('a', 32))).StatusCode);
    }

    [Fact]
    public async Task Failed_message_is_retried_later_and_given_up_in_the_end()
    {
        await using var hook = await Target.StartAsync();
        hook.Status = 500;
        var sender = app.Services.GetRequiredService<OutboxSender>();
        var message = AlertWriter.Create(ContactType.Webhook, hook.Url, "s", "b", app.Clock.Now, null, "{}");
        await app.WithDbAsync(db => { db.Add(message); return db.SaveChangesAsync(); });
        Task<OutboxMessage> Row() => app.WithDbAsync(db => db.Outbox.AsNoTracking().FirstAsync(o => o.Id == message.Id));

        await sender.SendDueAsync(default);
        await sender.SendDueAsync(default); // Not due yet.
        Assert.Equal(1, (await Row()).Attempts);
        for (var i = 0; i < 8; i++)
        {
            app.Clock.Advance(TimeSpan.FromHours(3));
            await sender.SendDueAsync(default);
        }
        var row = await Row();
        Assert.Equal((6, true, ""), (row.Attempts, row.Failed, row.Body));
        Assert.Equal(6, hook.Received.Count);
    }

    [Fact]
    public async Task Cleanup_keeps_recent_results_only()
    {
        var (_, user) = await app.SignUpAsync();
        var id = (await app.AddMonitorAsync(user.Id, new() { Target = "https://example.com" })).Id;
        await app.WithDbAsync(db =>
        {
            foreach (var days in new[] { 1, 6, 8, 100 }) db.Add(new CheckResult { MonitorId = id, AtUtc = app.Clock.Now.AddDays(-days), IsUp = true });
            return db.SaveChangesAsync();
        });
        await using var scope = app.Services.CreateAsyncScope();
        await app.Services.GetRequiredService<HousekeepingService>().CleanUpAsync(scope.ServiceProvider, default);
        Assert.Equal(2, await CountAsync(db => db.CheckResults.Where(r => r.MonitorId == id)));
    }
}

/// <summary>Has its own app, because it switches the protection for private networks on.</summary>
public class NetworkTests(App app) : IClassFixture<App>
{
    [Fact]
    public async Task Private_targets_are_refused()
    {
        await using var site = await Target.StartAsync();
        await app.ChangeSettingsAsync(s => s.AllowPrivateTargets = false);
        var checker = app.Services.GetRequiredService<MonitorChecker>();
        foreach (var m in new SiteMonitor[]
                 {
                     new() { Name = "x", Target = site.Url },
                     new() { Name = "x", Target = "http://[::1]:80/" },
                     new() { Name = "x", Type = MonitorType.Port, Target = "localhost", Port = new Uri(site.Url).Port },
                     new() { Name = "x", Type = MonitorType.Ping, Target = "127.0.0.1" },
                 })
            Assert.Equal(CheckErrors.Blocked, (await checker.CheckAsync(m, default)).Error);
        Assert.Empty(site.Received);
    }

    [Fact]
    public async Task Nobody_is_alerted_when_our_own_connection_is_down()
    {
        await app.ChangeSettingsAsync(s => s.CanaryHosts = "127.0.0.1:1");
        var (_, user) = await app.SignUpAsync();
        var id = (await app.AddMonitorAsync(user.Id, new() { Target = "http://does-not-exist.invalid" })).Id;
        for (var i = 0; i < 3; i++) await app.CheckAsync(id);
        var m = await app.MonitorAsync(id);
        Assert.Equal((MonitorStatus.Pending, 0), (m.Status, m.ConsecutiveFailures));
    }
}

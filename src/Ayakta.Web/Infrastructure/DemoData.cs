using Ayakta.Web.Accounts;
using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Monitoring;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Infrastructure;

/// <summary>Fills an empty database with invented history: dotnet run -- --demo</summary>
public static class DemoData
{
    public const string Email = "demo@example.com";
    public const string Password = "demo-password";

    public static async Task CreateAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<AppDbContext>();
        if (await db.Users.AnyAsync()) return;
        var (_, user) = await services.GetRequiredService<AccountService>()
            .RegisterAsync(Email, Password, "tr", "Europe/Istanbul", "http://localhost:5080", default);
        user!.CreatedAtUtc = user.CreatedAtUtc.AddDays(-120);
        await db.SaveChangesAsync();

        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var random = new Random(7); // Always the same picture.
        // The next check is set years ahead, so the demo never contacts anyone.
        (string Name, MonitorType Type, string Target, int Ms, MonitorStatus Status, int Age, int Outages)[] sites =
        [
            ("Mağaza", MonitorType.Http, "https://shop.example.com", 240, MonitorStatus.Up, 118, 3),
            ("Ödeme API", MonitorType.Keyword, "https://api.example.com/health", 95, MonitorStatus.Up, 118, 1),
            ("Blog", MonitorType.Http, "https://blog.example.com", 410, MonitorStatus.Down, 118, 4),
            ("E-posta sunucusu", MonitorType.Port, "mail.example.com", 32, MonitorStatus.Up, 60, 0),
            ("Gece yedeği", MonitorType.Heartbeat, "", 0, MonitorStatus.Up, 45, 1),
            ("Eski site", MonitorType.Ping, "old.example.com", 18, MonitorStatus.Paused, 90, 0),
        ];
        var monitors = new List<SiteMonitor>();
        foreach (var s in sites)
        {
            var created = now.AddDays(-s.Age);
            var web = s.Type is MonitorType.Http or MonitorType.Keyword;
            var m = new SiteMonitor
            {
                UserId = user.Id, Name = s.Name, Type = s.Type, Target = s.Target, Port = s.Type == MonitorType.Port ? 465 : null,
                Keyword = s.Type == MonitorType.Keyword ? "ok" : null, IntervalSeconds = 300, CreatedAtUtc = created, Status = s.Status,
                StatusSinceUtc = s.Status == MonitorStatus.Down ? now.AddMinutes(-23) : now.AddDays(-12),
                LastCheckAtUtc = now.AddSeconds(-40), LastResponseMs = s.Type == MonitorType.Heartbeat || s.Status == MonitorStatus.Down ? null : s.Ms,
                LastError = s.Status == MonitorStatus.Down ? CheckErrors.Status : null, LastStatusCode = s.Status == MonitorStatus.Down ? 503 : null,
                HeartbeatToken = s.Type == MonitorType.Heartbeat ? AccountService.NewToken() : null, LastHeartbeatAtUtc = s.Type == MonitorType.Heartbeat ? now : null,
                SslExpiresAtUtc = web ? now.AddDays(12 + random.Next(70)) : null, DomainExpiresAtUtc = web ? now.AddDays(214) : null,
                DomainCheckedAtUtc = now, NextCheckAtUtc = now.AddYears(5),
            };
            db.Monitors.Add(m);
            await db.SaveChangesAsync();
            monitors.Add(m);

            for (var o = 0; o < s.Outages; o++)
            {
                var start = created.AddMinutes(random.Next(s.Age * 1440 - 2880));
                db.Incidents.Add(new Incident
                {
                    MonitorId = m.Id, StartedAtUtc = start, ResolvedAtUtc = start.AddMinutes(random.Next(4, 190)),
                    Error = s.Type == MonitorType.Heartbeat ? CheckErrors.Heartbeat : o % 2 == 0 ? CheckErrors.Timeout : CheckErrors.Status, StatusCode = o % 2 == 0 ? null : 502,
                });
            }
            if (s.Status == MonitorStatus.Down)
                db.Incidents.Add(new Incident { MonitorId = m.Id, StartedAtUtc = m.StatusSinceUtc, Error = CheckErrors.Status, StatusCode = 503 });
            if (s.Ms > 0) AddTimings(db, m.Id, s.Ms, Math.Min(s.Age, 90), now, random);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        db.AttachRange(monitors);
        var contact = await db.Contacts.FirstAsync();
        foreach (var m in monitors) m.Contacts.Add(contact);
        db.StatusPages.Add(new StatusPage
        {
            UserId = user.Id, Slug = "demo", Title = "Örnek Mağaza", Description = "Sitelerimizin anlık durumu.", Language = "tr",
            CreatedAtUtc = now, Monitors = monitors.Take(4).ToList(),
        });
        await db.SaveChangesAsync();
    }

    private static void AddTimings(AppDbContext db, int monitorId, int baseMs, int days, DateTime now, Random random)
    {
        int Sample(DateTime t) => (int)(baseMs * (1 + 0.25 * Math.Sin((t.Hour - 8) / 24.0 * 2 * Math.PI) + random.NextDouble() * 0.2)
                                        * (random.Next(60) == 0 ? 2.2 : 1));
        for (var d = 0; d < days; d++)
        {
            var day = now.Date.AddDays(-d);
            var total = new CheckStat { MonitorId = monitorId, Period = StatPeriod.Day, StartUtc = day };
            for (var h = 0; h < 24 && day.AddHours(h) <= now; h++)
            {
                var ms = Sample(day.AddHours(h));
                db.CheckStats.Add(new CheckStat
                {
                    MonitorId = monitorId, Period = StatPeriod.Hour, StartUtc = day.AddHours(h), Checks = 12, TimedChecks = 12, SumMs = ms * 12L, MaxMs = ms + 40,
                });
                (total.Checks, total.TimedChecks, total.SumMs, total.MaxMs) =
                    (total.Checks + 12, total.TimedChecks + 12, total.SumMs + ms * 12L, Math.Max(total.MaxMs, ms + 40));
            }
            db.CheckStats.Add(total);
        }
        for (var t = now.AddDays(-1); t < now; t = t.AddMinutes(5))
            db.CheckResults.Add(new CheckResult { MonitorId = monitorId, AtUtc = t, IsUp = true, ResponseMs = Sample(t), StatusCode = 200 });
    }
}

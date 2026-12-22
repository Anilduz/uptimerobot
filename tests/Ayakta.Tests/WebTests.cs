using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ayakta.Web.Accounts;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Localization;
using Ayakta.Web.Monitoring;
using Ayakta.Web.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ayakta.Tests;

public class WebTests(App app) : IClassFixture<App>
{
    [Fact]
    public async Task Pages_open_in_every_language()
    {
        var (browser, user) = await app.SignUpAsync();
        var m = await app.AddMonitorAsync(user.Id, new() { Target = "https://example.com" });
        await app.WithDbAsync(db =>
        {
            db.Attach(m);
            db.Add(new StatusPage { UserId = user.Id, Slug = "all-pages", Title = "Test", Monitors = [m] });
            db.Add(new Incident { MonitorId = m.Id, StartedAtUtc = app.Clock.Now.AddHours(-1), Error = CheckErrors.Status, StatusCode = 500 });
            return db.SaveChangesAsync();
        });
        string[] pages =
        [
            "/", "/privacy", "/forgot", "/reset?token=x", "/verify?token=x", "/s/all-pages", "/app", $"/app/monitors/{m.Id}",
            $"/app/monitors/{m.Id}/edit", "/app/monitors/new", "/app/incidents", "/app/contacts", "/app/maintenance",
            "/app/status-pages", "/app/status-pages/new", "/app/account",
        ];
        foreach (var (code, _) in Languages.All)
        {
            foreach (var page in pages)
            {
                var response = await browser.GetAsync(page + (page.Contains('?') ? "&" : "?") + "lang=" + code);
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"{page} ({code}): {response.StatusCode}");
                var html = await response.Content.ReadAsStringAsync();
                Assert.Contains($"<html lang=\"{code}\"", html);
                // Razor leaves the token out of a form with its own action unless told otherwise.
                Assert.Equal(Regex.Count(html, "<form method=\"post\""), Regex.Count(html, "__RequestVerificationToken"));
            }
        }
    }

    [Fact]
    public async Task Users_cannot_reach_each_others_data()
    {
        var (_, owner) = await app.SignUpAsync();
        var (stranger, other) = await app.SignUpAsync();
        var m = await app.AddMonitorAsync(owner.Id, new() { Target = "https://example.com" });

        foreach (var url in new[] { "", "/edit", "/series" })
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/app/monitors/{m.Id}{url}")).StatusCode);
        foreach (var action in new[] { "pause", "resume", "delete", "edit" })
        {
            var response = await App.PostAsync(stranger, "/app/monitors/new", $"/app/monitors/{m.Id}/{action}",
                new() { ["Input.Target"] = "https://evil.example", ["Input.IntervalSeconds"] = "300" });
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.Equal("https://example.com", (await app.MonitorAsync(m.Id)).Target);

        // Naming someone else's contact or monitor in a form has no effect either.
        var contact = await app.WithDbAsync(db => db.Contacts.FirstAsync(c => c.UserId == owner.Id));
        var mine = await app.AddMonitorAsync(other.Id, new() { Target = "https://example.org", ContactIds = [contact.Id] });
        Assert.Empty(mine.Contacts);
        await App.PostAsync(stranger, "/app/status-pages/new", "/app/status-pages/new",
            new() { ["Title"] = "x", ["Slug"] = "stolen-page", ["MonitorIds"] = m.Id.ToString(), ["Language"] = "en" });
        Assert.Empty((await app.WithDbAsync(db => db.StatusPages.Include(p => p.Monitors).FirstAsync(p => p.Slug == "stolen-page"))).Monitors);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync("/admin")).StatusCode);
    }

    [Fact]
    public async Task Json_api()
    {
        var (_, user) = await app.SignUpAsync();
        var key = await app.WithDbAsync(async db =>
        {
            var service = ActivatorUtilities.CreateInstance<AccountService>(app.Services, db);
            return await service.CreateApiKeyAsync(await db.Users.FirstAsync(u => u.Id == user.Id), default);
        });
        var client = app.Browser();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/monitors")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", key);

        var created = await client.PostAsJsonAsync("/api/v1/monitors", new { type = "keyword", target = "example.com", keyword = "Example" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/monitors", new { target = "ftp://x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/v1/monitors/{id}/pause", null)).StatusCode);
        var list = await client.GetFromJsonAsync<JsonElement>("/api/v1/monitors");
        Assert.Equal("paused", list[0].GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/monitors/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/monitors/{id}")).StatusCode);
    }

    [Fact]
    public async Task Password_reset_link_works_once_and_ends_other_sessions()
    {
        var (browser, user) = await app.SignUpAsync();
        var guest = app.Browser();
        await App.PostAsync(guest, "/forgot", "/forgot", new() { ["Email"] = user.Email });
        var mail = await app.WithDbAsync(db => db.Outbox.OrderByDescending(o => o.Id).FirstAsync(o => o.UserId == user.Id));
        var token = Regex.Match(mail.Body, @"/reset\?token=(\S+)").Groups[1].Value;

        Task<HttpResponseMessage> Reset(string password) => App.PostAsync(guest, "/reset?token=" + token, "/reset", new() { ["token"] = token, ["password"] = password });
        await Reset("a brand new password");
        await Reset("another new password");
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/app")).StatusCode); // Signed out.
        Task<HttpResponseMessage> Login(string password) => App.PostAsync(guest, "/login", "/login",
            new() { ["Email"] = user.Email, ["Password"] = password, ["ReturnUrl"] = "https://evil.example" });
        Assert.Equal(HttpStatusCode.OK, (await Login("another new password")).StatusCode); // Form again: wrong password.
        Assert.Equal("/app", (await Login("a brand new password")).Headers.Location?.ToString()); // And no open redirect.
    }

    [Fact]
    public async Task Someone_elses_address_gets_nothing_before_it_is_confirmed()
    {
        var (browser, user) = await app.SignUpAsync();
        await App.PostAsync(browser, "/app/contacts", "/app/contacts", new() { ["Type"] = "Email", ["Address"] = "colleague@example.com" });
        var contact = await app.WithDbAsync(db => db.Contacts.AsNoTracking().FirstAsync(c => c.UserId == user.Id && c.Address == "colleague@example.com"));
        Assert.False(contact.IsVerified);
        var mail = await app.WithDbAsync(db => db.Outbox.FirstAsync(o => o.Address == "colleague@example.com"));
        var token = Regex.Match(mail.Body, @"/contact\?token=(\S+)").Groups[1].Value;

        var guest = app.Browser();
        await guest.GetAsync("/contact?token=" + token); // A mail scanner opening the link is not consent.
        Task<bool> Verified() => app.WithDbAsync(db => db.Contacts.Where(c => c.Id == contact.Id).Select(c => c.IsVerified).FirstAsync());
        Assert.False(await Verified());
        await App.PostAsync(guest, "/contact?token=" + token, "/contact", new() { ["token"] = token });
        Assert.True(await Verified());
    }

    [Fact]
    public async Task Forms_need_the_anti_forgery_token()
    {
        var (browser, _) = await app.SignUpAsync();
        var response = await browser.PostAsync("/logout", new FormUrlEncodedContent([]));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Deleting_the_account_removes_everything()
    {
        var (browser, user) = await app.SignUpAsync();
        var m = await app.AddMonitorAsync(user.Id, new() { Target = "https://example.com" });
        await app.WithDbAsync(async db =>
        {
            db.Attach(m);
            db.Add(new StatusPage { UserId = user.Id, Slug = "bye-bye", Title = "x", Monitors = [m] });
            db.Add(new MaintenanceWindow { UserId = user.Id, Name = "x", TimeZoneId = "UTC", DurationMinutes = 5, Monitors = [m] });
            m.Contacts.AddRange(await db.Contacts.Where(c => c.UserId == user.Id).ToListAsync());
            db.Add(new CheckResult { MonitorId = m.Id, AtUtc = app.Clock.Now });
            return await db.SaveChangesAsync();
        });
        await App.PostAsync(browser, "/app/account", "/app/account/delete", new() { ["password"] = "wrong password" });
        Assert.True(await app.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == user.Id)));
        await App.PostAsync(browser, "/app/account", "/app/account/delete", new() { ["password"] = App.Password });
        Assert.False(await app.WithDbAsync(async db =>
            await db.Users.AnyAsync(u => u.Id == user.Id) || await db.Monitors.AnyAsync(x => x.UserId == user.Id)
            || await db.Contacts.AnyAsync(x => x.UserId == user.Id) || await db.StatusPages.AnyAsync(x => x.UserId == user.Id)
            || await db.Outbox.AnyAsync(x => x.UserId == user.Id) || await db.CheckResults.AnyAsync(x => x.MonitorId == m.Id)));
    }
}

/// <summary>Needs an empty installation of its own.</summary>
public class FirstRunTests(App app) : IClassFixture<App>
{
    [Fact]
    public async Task First_account_is_admin_and_registration_can_be_closed()
    {
        await app.ChangeSettingsAsync(s => s.RegistrationOpen = false);
        var (admin, user) = await app.SignUpAsync(App.AdminEmail);
        Assert.True(user is { IsAdmin: true, EmailVerified: true });
        Assert.Contains("closed", await app.Browser().GetStringAsync("/register"));

        // Settings: the password is encrypted at rest and never sent back.
        var form = new Dictionary<string, string>
        {
            ["BaseUrl"] = "https://status.example.com", ["MaxMonitorsPerUser"] = "5", ["MinIntervalSeconds"] = "60", ["RawRetentionDays"] = "7",
            ["HistoryRetentionDays"] = "400", ["SmtpPort"] = "587", ["SmtpHost"] = "mail.example.com", ["SmtpPassword"] = "s3cret-value",
            ["SmtpFrom"] = "ayakta@example.com",
        };
        Assert.Equal(HttpStatusCode.Redirect, (await App.PostAsync(admin, "/admin", "/admin", form)).StatusCode);
        form["SmtpPassword"] = "";
        await App.PostAsync(admin, "/admin", "/admin", form);
        Assert.Equal("s3cret-value", (await app.Services.GetRequiredService<SettingsStore>().GetAsync()).SmtpPassword);
        Assert.DoesNotContain("s3cret-value", await admin.GetStringAsync("/admin"));
        Assert.False(await app.WithDbAsync(db => db.Settings.AnyAsync(s => s.Value.Contains("s3cret-value"))));
        form["MinIntervalSeconds"] = "1";
        Assert.Equal(HttpStatusCode.OK, (await App.PostAsync(admin, "/admin", "/admin", form)).StatusCode); // Refused, form shown again.
    }
}

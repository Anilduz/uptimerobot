using System.Globalization;
using System.Text.Json;
using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Localization;
using Ayakta.Web.Monitoring;
using Ayakta.Web.Settings;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Notifications;

/// <summary>Writes alerts into the outbox in the account's own language. The caller saves, so event and alert are stored together.</summary>
public sealed class AlertWriter(AppDbContext db, SettingsStore settings)
{
    public async Task QueueAsync(SiteMonitor m, Incident incident, DateTime now, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == m.UserId, ct);
        var recovered = incident.ResolvedAtUtc is not null;
        var reason = Languages.Text(user.Language, "error." + incident.Error, incident.StatusCode);
        string T(string key, params object?[] args) => Languages.Text(user.Language, key, args);

        var subject = T(recovered ? "alert.up.subject" : "alert.down.subject", m.Name);
        var lines = new List<string> { T("alert.reason", reason), T("alert.started", LocalTime(user, incident.StartedAtUtc)) };
        if (recovered)
            lines.Add(T("alert.duration", Translator.DurationText(user.Language, incident.ResolvedAtUtc!.Value - incident.StartedAtUtc)));
        if (m.Target != "") lines.Insert(0, m.Target);

        var payload = JsonSerializer.Serialize(new
        {
            @event = recovered ? "up" : "down",
            monitor = new { id = m.Id, name = m.Name, type = m.Type.ToString().ToLowerInvariant(), target = m.Target },
            incident = new
            {
                startedAt = incident.StartedAtUtc, resolvedAt = incident.ResolvedAtUtc,
                error = incident.Error, statusCode = incident.StatusCode,
            },
        });
        await AddForContactsAsync(m, user, subject, lines, payload, now, ct);
    }

    public async Task QueueExpiryAsync(SiteMonitor m, string kind, DateTime expires, DateTime now, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == m.UserId, ct);
        var days = (int)Math.Ceiling((expires - now).TotalDays);
        var subject = Languages.Text(user.Language, $"alert.{kind}.subject", m.Name, days);
        var lines = new List<string> { m.Target, Languages.Text(user.Language, "alert.expires", LocalTime(user, expires)) };
        var payload = JsonSerializer.Serialize(new
        {
            @event = kind + "_expiry",
            monitor = new { id = m.Id, name = m.Name, type = m.Type.ToString().ToLowerInvariant(), target = m.Target },
            expiresAt = expires,
        });
        await AddForContactsAsync(m, user, subject, lines, payload, now, ct);
    }

    private async Task AddForContactsAsync(
        SiteMonitor m, User user, string subject, List<string> lines, string payload, DateTime now, CancellationToken ct)
    {
        var baseUrl = (await settings.GetAsync(ct)).BaseUrl.TrimEnd('/');
        if (baseUrl != "") lines.Add($"{baseUrl}/app/monitors/{m.Id}");
        var body = string.Join("\n", lines);
        foreach (var contact in m.Contacts.Where(c => c.IsVerified))
            db.Outbox.Add(Create(contact.Type, contact.Address, subject, body, now, user.Id,
                contact.Type == ContactType.Webhook ? payload : null));
    }

    public static OutboxMessage Create(
        ContactType channel, string address, string subject, string body, DateTime now, int? userId, string? payload = null) => new()
    {
        Channel = channel, Address = address, Subject = subject, Body = body, Payload = payload,
        UserId = userId, CreatedAtUtc = now, NextAttemptAtUtc = now,
    };

    private static string LocalTime(User user, DateTime utc) =>
        MaintenanceSchedule.ToLocal(utc, user.TimeZoneId).ToString("g", CultureInfo.GetCultureInfo(user.Language)) + $" ({user.TimeZoneId})";
}

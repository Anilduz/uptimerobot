using System.Net.Http.Json;
using System.Text;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Monitoring;
using Ayakta.Web.Settings;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Ayakta.Web.Notifications;

/// <summary>A delivery problem whose text is safe to store and show; it never contains addresses or tokens.</summary>
public sealed class MessageException(string message) : Exception(message);

public sealed class MessageSender(SettingsStore store, NetworkGuard guard, IHttpClientFactory http)
{
    public async Task SendAsync(OutboxMessage m, CancellationToken ct)
    {
        var settings = await store.GetAsync(ct);
        var text = $"{m.Subject}\n{m.Body}";
        switch (m.Channel)
        {
            case ContactType.Email:
                await SendMailAsync(settings, m, ct);
                break;
            case ContactType.Telegram:
                if (settings.TelegramBotToken == "") throw new MessageException("Telegram bot is not configured");
                using (var response = await http.CreateClient("telegram").PostAsJsonAsync(
                    $"https://api.telegram.org/bot{settings.TelegramBotToken}/sendMessage",
                    new { chat_id = m.Address, text, disable_web_page_preview = true }, ct))
                    Check(response);
                break;
            case ContactType.Slack:
                await PostAsync(m.Address, JsonContent.Create(new { text }), ct);
                break;
            case ContactType.Discord:
                // An empty "parse" list keeps names such as @everyone from notifying a whole server.
                await PostAsync(m.Address, JsonContent.Create(new { content = text, allowed_mentions = new { parse = Array.Empty<string>() } }), ct);
                break;
            case ContactType.Webhook:
                await PostAsync(m.Address, new StringContent(m.Payload ?? "{}", Encoding.UTF8, "application/json"), ct);
                break;
        }
    }

    private static async Task SendMailAsync(SiteSettings s, OutboxMessage m, CancellationToken ct)
    {
        if (!s.MailConfigured) throw new MessageException("E-mail is not configured");
        var mail = new MimeMessage { Subject = m.Subject, Body = new TextPart("plain") { Text = m.Body } };
        mail.From.Add(new MailboxAddress("Ayakta", s.SmtpFrom));
        mail.To.Add(MailboxAddress.Parse(m.Address));
        using var client = new SmtpClient();
        await client.ConnectAsync(s.SmtpHost, s.SmtpPort, s.SmtpPort == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable, ct);
        if (s.SmtpUser != "")
        {
            if (!client.IsSecure) throw new MessageException("The mail server offers no encryption, so the password was not sent");
            await client.AuthenticateAsync(s.SmtpUser, s.SmtpPassword, ct);
        }
        await client.SendAsync(new SendRequest(mail), ct);
        await client.DisconnectAsync(true, ct);
    }

    /// <summary>Webhook addresses come from users, so they pass through the same guard as checks.</summary>
    private async Task PostAsync(string url, HttpContent content, CancellationToken ct)
    {
        using var handler = guard.CreateHandler();
        handler.AllowAutoRedirect = false;
        using var client = new HttpClient(handler);
        using var response = await client.PostAsync(url, content, ct);
        Check(response);
    }

    private static void Check(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode) throw new MessageException($"The service answered {(int)response.StatusCode}");
    }
}

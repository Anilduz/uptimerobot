using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Ayakta.Web.Data.Entities;

namespace Ayakta.Web.Monitoring;

/// <summary>Runs one check and reports what happened. Knows nothing about schedules, incidents or the database.</summary>
public sealed class MonitorChecker(NetworkGuard guard, TimeProvider clock)
{
    private const int MaxKeywordBytes = 2 * 1024 * 1024;

    public async Task<CheckOutcome> CheckAsync(SiteMonitor m, CancellationToken ct)
    {
        if (m.Type == MonitorType.Heartbeat) return CheckHeartbeat(m);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(m.TimeoutSeconds));
        try
        {
            return m.Type switch
            {
                MonitorType.Ping => await PingAsync(m, timeout.Token),
                MonitorType.Port => await PortAsync(m, timeout.Token),
                _ => await HttpAsync(m, timeout.Token),
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && Classify(ex) is { } error)
        {
            return CheckOutcome.Fail(error);
        }
    }

    private async Task<CheckOutcome> HttpAsync(SiteMonitor m, CancellationToken ct)
    {
        DateTime? sslExpires = null;
        // A new handler, and so a new connection, for each check: a kept-alive connection would hide
        // DNS, connection and certificate problems from us.
        using var handler = guard.CreateHandler();
        var monitoredHost = new Uri(m.Target).IdnHost;
        handler.SslOptions.RemoteCertificateValidationCallback = (sender, certificate, _, errors) =>
        {
            // After a redirect this runs again for the other host; keep only the monitored site's date.
            if (certificate is not null && sender is SslStream s && s.TargetHostName == monitoredHost)
                sslExpires = DateTime.Parse(certificate.GetExpirationDateString()).ToUniversalTime();
            return errors == SslPolicyErrors.None || m.IgnoreTlsErrors;
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(new HttpMethod(m.HttpMethod), m.Target);
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (compatible; AyaktaMonitor/1.0)");
        request.Headers.Accept.ParseAdd("*/*");

        var started = Stopwatch.GetTimestamp();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var ms = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var status = (int)response.StatusCode;

            string? error = null;
            if (!StatusCodeRange.Matches(m.ExpectedStatus, status)) error = CheckErrors.Status;
            else if (m.Type == MonitorType.Keyword && !string.IsNullOrEmpty(m.Keyword))
            {
                var found = (await ReadTextAsync(response, ct)).Contains(m.Keyword, StringComparison.OrdinalIgnoreCase);
                if (found != m.KeywordMustExist) error = found ? CheckErrors.KeywordFound : CheckErrors.KeywordMissing;
            }
            return new CheckOutcome(error is null, ms, status, error, sslExpires);
        }
        catch (Exception ex) when (sslExpires is not null && Classify(ex) is { } error)
        {
            // An expired certificate fails the check, but its date is still worth showing.
            return new CheckOutcome(false, Error: ct.IsCancellationRequested ? CheckErrors.Timeout : error, SslExpiresAtUtc: sslExpires);
        }
    }

    /// <summary>Reads at most 2 MB, so an endless page cannot fill our memory.</summary>
    private static async Task<string> ReadTextAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while (buffer.Length < MaxKeywordBytes && (read = await stream.ReadAsync(chunk, ct)) > 0)
            buffer.Write(chunk, 0, read);

        var encoding = Encoding.UTF8;
        try
        {
            if (response.Content.Headers.ContentType?.CharSet is { Length: > 0 } charset)
                encoding = Encoding.GetEncoding(charset.Trim('"'));
        }
        catch (ArgumentException) { /* Unknown charset: UTF-8 is the best guess. */ }
        return encoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private async Task<CheckOutcome> PortAsync(SiteMonitor m, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        using var socket = await guard.ConnectAsync(m.Target, m.Port!.Value, ct);
        return new CheckOutcome(true, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    private async Task<CheckOutcome> PingAsync(SiteMonitor m, CancellationToken ct)
    {
        var addresses = await guard.ResolveAsync(m.Target, ct);
        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(address, TimeSpan.FromSeconds(m.TimeoutSeconds), cancellationToken: ct);
        return reply.Status switch
        {
            IPStatus.Success => new CheckOutcome(true, (int)reply.RoundtripTime),
            IPStatus.TimedOut => CheckOutcome.Fail(CheckErrors.Timeout),
            _ => CheckOutcome.Fail(CheckErrors.Ping),
        };
    }

    private CheckOutcome CheckHeartbeat(SiteMonitor m)
    {
        var due = m.LastHeartbeatAtUtc!.Value.AddSeconds(m.IntervalSeconds + m.GraceSeconds);
        return clock.GetUtcNow().UtcDateTime <= due ? new CheckOutcome(true) : CheckOutcome.Fail(CheckErrors.Heartbeat);
    }

    /// <summary>Turns the many exceptions of the network stack into one of our error codes; null means it is a bug.</summary>
    internal static string? Classify(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case BlockedTargetException: return CheckErrors.Blocked;
                case OperationCanceledException: return CheckErrors.Timeout;
                case AuthenticationException: return CheckErrors.Tls;
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }:
                    return CheckErrors.Dns;
                case SocketException { SocketErrorCode: SocketError.TimedOut }: return CheckErrors.Timeout;
                case SocketException or IOException: return CheckErrors.Connect;
                case PingException when e.InnerException is null: return CheckErrors.Ping;
            }
        }
        return ex is HttpRequestException or PingException ? CheckErrors.Connect : null;
    }
}

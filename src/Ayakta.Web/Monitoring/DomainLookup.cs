using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ayakta.Web.Settings;

namespace Ayakta.Web.Monitoring;

/// <summary>Finds when a domain name runs out: RDAP for most endings, WHOIS for .tr, which has no RDAP service.</summary>
public sealed partial class DomainLookup(IHttpClientFactory http, SettingsStore settings, ILogger<DomainLookup> logger)
{
    public async Task<DateTime?> FindExpiryAsync(string host, CancellationToken ct)
    {
        var baseUrl = (await settings.GetAsync(ct)).RdapBaseUrl.TrimEnd('/');
        if (baseUrl == "" || IPAddress.TryParse(host, out _)) return null;
        foreach (var candidate in Candidates(host))
        {
            try
            {
                var expires = candidate.EndsWith(".tr", StringComparison.Ordinal)
                    ? ParseTrWhois(await WhoisAsync("whois.trabis.gov.tr", candidate, ct))
                    : await RdapAsync($"{baseUrl}/domain/{candidate}", ct);
                if (expires is not null) return expires;
            }
            catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException or JsonException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                logger.LogInformation("No expiry date for {Domain}: {Reason}", candidate, ex.Message);
            }
        }
        return null;
    }

    /// <summary>For shop.example.co.uk asks about "co.uk" and then "example.co.uk", which avoids keeping a list of all endings.</summary>
    internal static IEnumerable<string> Candidates(string host)
    {
        var labels = host.TrimEnd('.').ToLowerInvariant().Split('.');
        for (var take = 2; take <= Math.Min(3, labels.Length); take++) yield return string.Join('.', labels[^take..]);
    }

    private async Task<DateTime?> RdapAsync(string url, CancellationToken ct)
    {
        using var response = await http.CreateClient("rdap").GetAsync(url, ct);
        if (!response.IsSuccessStatusCode) return null;
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return ParseRdap(json.RootElement);
    }

    internal static DateTime? ParseRdap(JsonElement root)
    {
        if (!root.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array) return null;
        foreach (var e in events.EnumerateArray())
        {
            if (e.TryGetProperty("eventAction", out var action) && action.GetString() == "expiration"
                && e.TryGetProperty("eventDate", out var date) && date.TryGetDateTimeOffset(out var at))
                return at.UtcDateTime;
        }
        return null;
    }

    private static async Task<string> WhoisAsync(string server, string domain, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var client = new TcpClient();
        await client.ConnectAsync(server, 43, timeout.Token);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(domain + "\r\n"), timeout.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(timeout.Token);
    }

    /// <summary>Reads a line such as "Expires on..............: 2027-Jan-10."</summary>
    internal static DateTime? ParseTrWhois(string text) =>
        ExpiresLine().Match(text) is { Success: true } m
        && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MMM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null;

    [GeneratedRegex(@"Expires on\.*:\s*(\d{4}-[A-Za-z]{3}-\d{2})", RegexOptions.IgnoreCase)]
    private static partial Regex ExpiresLine();
}

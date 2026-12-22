namespace Ayakta.Web.Monitoring;

/// <summary>Why a check failed. Stored as text; the translations are under "error.*" in the language files.</summary>
public static class CheckErrors
{
    public const string Timeout = "timeout";
    public const string Dns = "dns";
    public const string Connect = "connect";
    public const string Tls = "tls";
    public const string Status = "status";
    public const string KeywordMissing = "keyword_missing";
    public const string KeywordFound = "keyword_found";
    public const string Ping = "ping";
    public const string Heartbeat = "heartbeat";
    public const string Blocked = "blocked";

    public static readonly string[] All =
        [Timeout, Dns, Connect, Tls, Status, KeywordMissing, KeywordFound, Ping, Heartbeat, Blocked];

    /// <summary>Failures that our own broken connection could also cause.</summary>
    public static bool CouldBeOurNetwork(string? error) => error is Timeout or Dns or Connect or Ping;
}

public sealed record CheckOutcome(
    bool IsUp, int? ResponseMs = null, int? StatusCode = null, string? Error = null, DateTime? SslExpiresAtUtc = null)
{
    public static CheckOutcome Fail(string error, int? statusCode = null) => new(false, null, statusCode, error);
}

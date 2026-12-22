using System.ComponentModel.DataAnnotations;

namespace Ayakta.Web.Settings;

/// <summary>Marks a setting that is encrypted before it is written to the database and never sent back to the browser.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SecretAttribute : Attribute;

/// <summary>Everything an administrator can change at /admin. Each property is one row in the Settings table.</summary>
public sealed class SiteSettings
{
    /// <summary>Public address used in alerts and mailed links. Filled in when the first account is created.</summary>
    [Url, MaxLength(200)] public string BaseUrl { get; set; } = "";
    public bool RegistrationOpen { get; set; }
    [Range(1, 10_000)] public int MaxMonitorsPerUser { get; set; } = 50;
    [Range(30, 86_400)] public int MinIntervalSeconds { get; set; } = 60;

    /// <summary>Allows checks and webhooks to reach private networks. Leave off when strangers can register.</summary>
    public bool AllowPrivateTargets { get; set; }
    /// <summary>host:port list used to tell "their site is down" from "our own connection is down". Empty turns it off.</summary>
    [MaxLength(300)] public string CanaryHosts { get; set; } = "1.1.1.1:443, 8.8.8.8:443";
    /// <summary>Registration data lookup for domain expiry dates. Empty turns domain checks off.</summary>
    [MaxLength(200)] public string RdapBaseUrl { get; set; } = "https://rdap.org";

    [Range(1, 90)] public int RawRetentionDays { get; set; } = 7;
    [Range(90, 3650)] public int HistoryRetentionDays { get; set; } = 400;

    [MaxLength(200)] public string SmtpHost { get; set; } = "";
    [Range(1, 65535)] public int SmtpPort { get; set; } = 587;
    [MaxLength(200)] public string SmtpUser { get; set; } = "";
    [Secret, MaxLength(200)] public string SmtpPassword { get; set; } = "";
    [EmailAddress, MaxLength(254)] public string SmtpFrom { get; set; } = "";
    [Secret, MaxLength(200)] public string TelegramBotToken { get; set; } = "";

    // Shown on the privacy page: who is responsible for the personal data (KVKK art. 10, GDPR art. 13).
    [MaxLength(200)] public string ControllerName { get; set; } = "";
    [MaxLength(400)] public string ControllerAddress { get; set; } = "";
    [EmailAddress, MaxLength(254)] public string ControllerEmail { get; set; } = "";

    public bool MailConfigured => SmtpHost != "" && SmtpFrom != "";
}

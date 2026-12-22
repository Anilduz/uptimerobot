using System.Globalization;
using Ayakta.Web.Accounts;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Localization;
using Ayakta.Web.Monitoring;

namespace Ayakta.Web.Infrastructure;

/// <summary>Small helpers for the views: times in the user's zone and names for our own values.</summary>
public sealed class Ui(CurrentUser current, Translator l, TimeProvider clock)
{
    public DateTime Now => clock.GetUtcNow().UtcDateTime;

    public string Time(DateTime utc) =>
        MaintenanceSchedule.ToLocal(utc, current.Cached?.TimeZoneId ?? "UTC").ToString("g", CultureInfo.CurrentCulture);

    public string Date(DateTime utc) =>
        MaintenanceSchedule.ToLocal(utc, current.Cached?.TimeZoneId ?? "UTC").ToString("d", CultureInfo.CurrentCulture);

    public string Ago(DateTime utc) => l["ago", l.Duration(Now - utc)];

    public string Interval(int seconds) => l.Duration(TimeSpan.FromSeconds(seconds));

    public string Status(MonitorStatus s) => l["status." + s.ToString().ToLowerInvariant()];

    public string Type(MonitorType t) => l["type." + t.ToString().ToLowerInvariant()];

    public string DaysLeft(DateTime utc)
    {
        var days = (int)Math.Floor((utc - Now).TotalDays);
        return days < 0 ? l["expired"] : l["days_left", days];
    }

    /// <summary>Hides the secret part of a webhook address.</summary>
    public string Address(AlertContact c) =>
        c.Type is ContactType.Email or ContactType.Telegram ? c.Address : new Uri(c.Address).Host + "/…";
}

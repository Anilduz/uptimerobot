using Ayakta.Web.Data.Entities;

namespace Ayakta.Web.Monitoring;

public static class MaintenanceSchedule
{
    /// <summary>Compared in the window's own time zone, so 03:00 stays 03:00 all year.</summary>
    public static bool IsActive(MaintenanceWindow w, DateTime nowUtc)
    {
        var local = ToLocal(nowUtc, w.TimeZoneId);
        if (local < w.StartsAtLocal) return false;
        var periodDays = w.Repeat switch { RepeatRule.Daily => 1, RepeatRule.Weekly => 7, _ => 0 };
        var start = w.StartsAtLocal;
        if (periodDays > 0) start = start.AddDays(Math.Floor((local - start).TotalDays / periodDays) * periodDays);
        return local < start.AddMinutes(w.DurationMinutes);
    }

    public static bool IsOver(MaintenanceWindow w, DateTime nowUtc) =>
        w.Repeat == RepeatRule.Once && ToLocal(nowUtc, w.TimeZoneId) >= w.StartsAtLocal.AddMinutes(w.DurationMinutes);

    public static DateTime ToLocal(DateTime utc, string timeZoneId) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), FindZone(timeZoneId));

    public static TimeZoneInfo FindZone(string id) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : TimeZoneInfo.Utc;
}

using System.Net;
using System.Text.Json;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Monitoring;

namespace Ayakta.Tests;

public class MonitorStateTests
{
    private static readonly DateTime Now = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly CheckOutcome Ok = new(true, 100, 200);
    private static readonly CheckOutcome Bad = CheckOutcome.Fail(CheckErrors.Timeout);

    private static SiteMonitor Monitor(MonitorStatus status = MonitorStatus.Up) =>
        new() { Name = "x", Status = status, FailureThreshold = 2, IntervalSeconds = 300, NextCheckAtUtc = Now };

    [Fact]
    public void One_failure_is_only_a_suspicion()
    {
        var m = Monitor();
        Assert.Equal(Transition.None, MonitorState.Apply(m, Bad, Now));
        Assert.Equal(MonitorStatus.Up, m.Status);
        Assert.Equal(Now.AddSeconds(30), MonitorState.NextCheck(m, Now));
    }

    [Fact]
    public void Second_failure_opens_the_outage_at_the_first_failure()
    {
        var m = Monitor();
        MonitorState.Apply(m, Bad, Now);
        Assert.Equal(Transition.WentDown, MonitorState.Apply(m, Bad, Now.AddSeconds(30)));
        Assert.Equal(Now, m.StatusSinceUtc);
        Assert.Equal(Transition.None, MonitorState.Apply(m, Bad, Now.AddSeconds(90))); // Reported once only.
    }

    [Fact]
    public void Success_between_failures_starts_the_count_again()
    {
        var m = Monitor();
        MonitorState.Apply(m, Bad, Now);
        MonitorState.Apply(m, Ok, Now);
        Assert.Equal(Transition.None, MonitorState.Apply(m, Bad, Now));
    }

    [Fact]
    public void Recovery_is_reported_but_the_first_success_is_not()
    {
        Assert.Equal(Transition.Recovered, MonitorState.Apply(Monitor(MonitorStatus.Down), Ok, Now));
        Assert.Equal(Transition.None, MonitorState.Apply(Monitor(MonitorStatus.Pending), Ok, Now));
    }

    [Fact]
    public void Schedule_does_not_drift_and_does_not_replay_missed_checks()
    {
        var m = Monitor();
        Assert.Equal(Now.AddSeconds(300), MonitorState.NextCheck(m, Now.AddSeconds(4)));
        Assert.Equal(Now.AddHours(5).AddSeconds(300), MonitorState.NextCheck(m, Now.AddHours(5)));
    }

    [Fact]
    public void Renewed_certificate_restarts_the_warnings()
    {
        var m = Monitor();
        (m.SslExpiresAtUtc, m.SslWarnedAtDays) = (Now.AddDays(3), 3);
        MonitorState.Apply(m, Ok with { SslExpiresAtUtc = Now.AddDays(90) }, Now);
        Assert.Null(m.SslWarnedAtDays);
    }
}

public class UptimeCalculatorTests
{
    private static readonly DateTime Now = new(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Counts_only_the_part_of_an_outage_inside_the_period()
    {
        Outage[] outages = [new(Now.AddHours(-30), Now.AddHours(-18)), new(Now.AddHours(-6), null)];
        Assert.Equal(TimeSpan.FromHours(12), UptimeCalculator.Downtime(outages, Now.AddDays(-1), Now));
        Assert.Equal(50, UptimeCalculator.Percent(outages, Now.AddDays(-1), Now, Now.AddYears(-1))!.Value, 6);
    }

    [Fact]
    public void Time_before_the_monitor_existed_does_not_count()
    {
        Outage[] outages = [new(Now.AddHours(-1), null)];
        Assert.Equal(50, UptimeCalculator.Percent(outages, Now.AddDays(-90), Now, Now.AddHours(-2))!.Value, 6);
        Assert.Null(UptimeCalculator.Percent([], Now.AddDays(-9), Now.AddDays(-8), Now));
    }

    [Fact]
    public void Outage_over_midnight_is_split_between_the_days()
    {
        var midnight = Now.Date;
        var days = UptimeCalculator.Days([new Outage(midnight.AddHours(-1), midnight.AddHours(2))], Now, Now.AddDays(-1.5), 3);
        Assert.Null(days[0].Percent);
        Assert.Equal(TimeSpan.FromHours(1), days[1].Downtime);
        Assert.Equal(TimeSpan.FromHours(2), days[2].Downtime);
    }
}

public class MaintenanceScheduleTests
{
    private static MaintenanceWindow Window(RepeatRule repeat, int minutes = 60) => new()
    {
        Name = "x", TimeZoneId = "Europe/Berlin", StartsAtLocal = new DateTime(2026, 3, 1, 3, 0, 0), DurationMinutes = minutes, Repeat = repeat,
    };
    private static DateTime Utc(int month, int day, int hour, int minute = 0) => new(2026, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(RepeatRule.Once, 1, 2, true)]     // 03:00 in Berlin is 02:00 UTC in winter
    [InlineData(RepeatRule.Once, 1, 3, false)]
    [InlineData(RepeatRule.Once, 2, 2, false)]
    [InlineData(RepeatRule.Daily, 2, 2, true)]
    [InlineData(RepeatRule.Weekly, 2, 2, false)]
    [InlineData(RepeatRule.Weekly, 8, 2, true)]
    public void Repeats(RepeatRule repeat, int day, int hourUtc, bool active) =>
        Assert.Equal(active, MaintenanceSchedule.IsActive(Window(repeat), Utc(3, day, hourUtc, 15)));

    [Fact]
    public void Keeps_the_local_hour_in_summer_time()
    {
        Assert.True(MaintenanceSchedule.IsActive(Window(RepeatRule.Daily), Utc(7, 1, 1, 30)));
        Assert.False(MaintenanceSchedule.IsActive(Window(RepeatRule.Daily), Utc(7, 1, 2, 30)));
    }

    [Fact]
    public void Window_may_cross_midnight() =>
        Assert.True(MaintenanceSchedule.IsActive(Window(RepeatRule.Daily, 23 * 60), Utc(3, 5, 0, 30)));
}

public class ParsingTests
{
    [Theory]
    [InlineData("200-399", 302, true)]
    [InlineData("200-399", 404, false)]
    [InlineData("200, 401", 401, true)]
    [InlineData("abc", 200, false)]
    [InlineData("399-200", 300, false)]
    public void Status_codes(string text, int code, bool matches) => Assert.Equal(matches, StatusCodeRange.Matches(text, code));

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.31.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("64:ff9b::a00:1", false)]
    [InlineData("2002:a00:1::", false)]
    [InlineData("fd00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("1.1.1.1", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void Private_addresses_are_recognised(string address, bool isPublic) =>
        Assert.Equal(isPublic, NetworkGuard.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public void Domain_expiry_formats()
    {
        using var json = JsonDocument.Parse("""{"events":[{"eventAction":"registration","eventDate":"2020-01-01T00:00:00Z"},{"eventAction":"expiration","eventDate":"2027-06-11T10:00:00Z"}]}""");
        Assert.Equal(new DateTime(2027, 6, 11, 10, 0, 0), DomainLookup.ParseRdap(json.RootElement));
        Assert.Equal(new DateTime(2027, 1, 10), DomainLookup.ParseTrWhois("Created on..............: 2020-Jan-11.\nExpires on..............: 2027-Jan-10.\n"));
        Assert.Null(DomainLookup.ParseTrWhois("No match found"));
        Assert.Equal(["co.uk", "example.co.uk"], DomainLookup.Candidates("shop.example.co.uk"));
    }

    [Theory]
    [InlineData(40.0, null, null)]
    [InlineData(29.5, null, 30)]
    [InlineData(29.5, 30, null)]
    [InlineData(6.0, 14, 7)]
    [InlineData(0.5, 3, 1)]
    [InlineData(-1.0, 1, null)]
    public void Expiry_warnings_are_sent_once_per_step(double daysLeft, int? warnedAt, int? expected)
    {
        var now = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expected, HousekeepingService.NextWarning(now.AddDays(daysLeft), warnedAt, now));
    }

    [Fact]
    public void Input_is_tidied_and_checked()
    {
        var input = new MonitorInput { Type = MonitorType.Http, Target = " example.com ", IntervalSeconds = 60 };
        Assert.Empty(MonitorService.Clean(input, 60));
        Assert.Equal(("https://example.com", "example.com"), (input.Target, input.Name));

        string[] Errors(MonitorInput i) => [.. MonitorService.Clean(i, 60).Keys.Order()];
        Assert.Equal(["Target"], Errors(new() { Name = "x", Target = "ftp://example.com" }));
        Assert.Equal(["Target"], Errors(new() { Name = "x", Target = "https://user:pw@example.com" }));
        Assert.Equal(["Port", "Target"], Errors(new() { Name = "x", Type = MonitorType.Port, Target = "a b" }));
        Assert.Equal(["Keyword"], Errors(new() { Name = "x", Type = MonitorType.Keyword, Target = "example.com" }));
        Assert.Equal(["IntervalSeconds"], Errors(new() { Name = "x", Target = "example.com", IntervalSeconds = 30 }));
    }
}

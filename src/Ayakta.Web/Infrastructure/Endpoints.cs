using Ayakta.Web.Accounts;
using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Localization;
using Ayakta.Web.Monitoring;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Infrastructure;

/// <summary>Everything that is not a web page: heartbeats, live updates, chart data, health and the JSON API.</summary>
public static class EndpointMapping
{
    public static void MapEndpoints(this WebApplication app)
    {
        app.MapGet("/health", async (AppDbContext db, CancellationToken ct) =>
            await db.Database.CanConnectAsync(ct) ? Results.Text("ok") : Results.StatusCode(503));

        app.MapMethods("/hb/{token}", ["GET", "POST", "HEAD"], async (string token, MonitorService monitors, CancellationToken ct) =>
            await monitors.HeartbeatAsync(token, ct) ? Results.Text("ok") : Results.NotFound())
            .RequireRateLimiting("heartbeat");

        app.MapGet("/app/live", (CurrentUser user, LiveUpdates live, IHostApplicationLifetime host, HttpContext http) =>
        {
            // Open streams would otherwise hold up a shutdown.
            var ct = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, host.ApplicationStopping);
            http.Response.RegisterForDispose(ct);
            http.Response.Headers["X-Accel-Buffering"] = "no";
            return TypedResults.ServerSentEvents(live.ListenAsync(user.Id, ct.Token));
        }).RequireAuthorization();

        app.MapGet("/app/monitors/{id:int}/series", async (int id, string? range, CurrentUser user, AppDbContext db, UptimeReader reader, CancellationToken ct) =>
            await db.Monitors.AnyAsync(m => m.Id == id && m.UserId == user.Id, ct)
                ? Results.Ok(await reader.SeriesAsync(id, range ?? "24h", ct)) : Results.NotFound())
            .RequireAuthorization();

        var api = app.MapGroup("/api/v1/monitors").RequireRateLimiting("api").DisableAntiforgery()
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = ApiKeyHandler.SchemeName });

        api.MapGet("/", async (CurrentUser user, AppDbContext db, UptimeReader reader, CancellationToken ct) =>
        {
            var list = await db.Monitors.AsNoTracking().Where(m => m.UserId == user.Id).OrderBy(m => m.Id).ToListAsync(ct);
            var uptime = await reader.ForAsync(list, 30, ct);
            return list.Select(m => Dto(m, uptime[m.Id].Percent));
        });
        api.MapGet("/{id:int}", async (int id, CurrentUser user, AppDbContext db, UptimeReader reader, CancellationToken ct) =>
        {
            var m = await db.Monitors.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id && m.UserId == user.Id, ct);
            return m is null ? Results.NotFound() : Results.Ok(Dto(m, (await reader.ForAsync([m], 30, ct))[m.Id].Percent));
        });
        api.MapPost("/", async (MonitorInput input, CurrentUser user, MonitorService monitors, CancellationToken ct) =>
        {
            var (m, errors) = await monitors.SaveAsync(user.Id, null, input, ct);
            return errors.Count > 0
                ? Results.ValidationProblem(errors.ToDictionary(e => e.Key, e => new[] { Languages.Text("en", e.Value) }))
                : Results.Created($"/api/v1/monitors/{m!.Id}", Dto(m, null));
        });
        api.MapPost("/{id:int}/pause", async (int id, CurrentUser user, MonitorService monitors, CancellationToken ct) =>
            await monitors.SetPausedAsync(user.Id, id, true, ct) ? Results.NoContent() : Results.NotFound());
        api.MapPost("/{id:int}/resume", async (int id, CurrentUser user, MonitorService monitors, CancellationToken ct) =>
            await monitors.SetPausedAsync(user.Id, id, false, ct) ? Results.NoContent() : Results.NotFound());
        api.MapDelete("/{id:int}", async (int id, CurrentUser user, MonitorService monitors, CancellationToken ct) =>
            await monitors.DeleteAsync(user.Id, id, ct) ? Results.NoContent() : Results.NotFound());
    }

    private static object Dto(SiteMonitor m, double? uptime30) => new
    {
        m.Id, m.Name, m.Type, m.Target, m.Port, m.Status, m.StatusSinceUtc, m.LastCheckAtUtc, m.LastResponseMs, m.LastError,
        m.IntervalSeconds, m.SslExpiresAtUtc, m.DomainExpiresAtUtc, m.HeartbeatToken,
        UptimePercent30Days = uptime30 is { } u ? Math.Floor(u * 1000) / 1000 : (double?)null,
    };
}

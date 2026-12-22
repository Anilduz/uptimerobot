using System.Globalization;
using System.Threading.RateLimiting;
using Ayakta.Web.Accounts;
using Ayakta.Web.Data;
using Ayakta.Web.Infrastructure;
using Ayakta.Web.Localization;
using Ayakta.Web.Monitoring;
using Ayakta.Web.Notifications;
using Ayakta.Web.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;

// ---- Database: SQLite works out of the box, SQL Server is meant for production. ----
var provider = builder.Configuration["Database:Provider"] ?? "Sqlite";
var connection = builder.Configuration.GetConnectionString("Default") ?? throw new InvalidOperationException("ConnectionStrings:Default is missing.");
switch (provider.ToLowerInvariant())
{
    case "sqlserver":
        services.AddDbContext<AppDbContext, SqlServerDbContext>(o => o.UseSqlServer(connection));
        services.AddDataProtection().SetApplicationName("Ayakta").PersistKeysToDbContext<SqlServerDbContext>();
        break;
    case "sqlite":
        services.AddDbContext<AppDbContext, SqliteDbContext>(o => o.UseSqlite(connection));
        services.AddDataProtection().SetApplicationName("Ayakta").PersistKeysToDbContext<SqliteDbContext>();
        break;
    default:
        throw new InvalidOperationException($"Database:Provider must be Sqlite or SqlServer, not '{provider}'.");
}

services.AddSingleton(TimeProvider.System);
services.AddSingleton<SettingsStore>();
services.AddSingleton<NetworkGuard>();
services.AddSingleton<MonitorChecker>();
services.AddSingleton<LiveUpdates>();
services.AddSingleton<DomainLookup>();
services.AddScoped<CheckRecorder>();
services.AddScoped<AlertWriter>();
services.AddScoped<MessageSender>();
services.AddScoped<MonitorService>();
services.AddScoped<UptimeReader>();
services.AddScoped<AccountService>();
services.AddScoped<CurrentUser>();
services.AddScoped<Translator>();
services.AddScoped<Ui>();
services.AddHttpContextAccessor();
services.AddHttpClient("rdap", c => c.Timeout = TimeSpan.FromSeconds(15));
// The bot token is part of the Telegram address, so this client must not write addresses to the log.
services.AddHttpClient("telegram", c => c.Timeout = TimeSpan.FromSeconds(15)).RemoveAllLoggers();

services.AddSingleton<MonitorScheduler>();
services.AddSingleton<OutboxSender>();
services.AddSingleton<HousekeepingService>();
// Tests run the workers by hand.
if (builder.Configuration.GetValue("Workers:Enabled", true))
{
    services.AddHostedService(p => p.GetRequiredService<MonitorScheduler>());
    services.AddHostedService(p => p.GetRequiredService<OutboxSender>());
    services.AddHostedService(p => p.GetRequiredService<HousekeepingService>());
}

services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/login";
        o.ReturnUrlParameter = "returnUrl";
        o.Cookie.Name = "ayakta.auth";
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.ExpireTimeSpan = TimeSpan.FromDays(30);
        o.Events.OnValidatePrincipal = CurrentUser.ValidateCookieAsync;
    })
    .AddScheme<AuthenticationSchemeOptions, ApiKeyHandler>(ApiKeyHandler.SchemeName, null);
services.AddAuthorization();
services.AddAntiforgery(o => o.Cookie.Name = "ayakta.csrf");

services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    static FixedWindowRateLimiterOptions PerMinute(int n) => new() { PermitLimit = n, Window = TimeSpan.FromMinutes(1) };
    var authLimit = builder.Configuration.GetValue("RateLimits:AuthPerMinute", 10);
    o.AddPolicy("auth", c => RateLimitPartition.GetFixedWindowLimiter(Ip(c), _ => PerMinute(authLimit)));
    o.AddPolicy("api", c => RateLimitPartition.GetFixedWindowLimiter(Ip(c), _ => PerMinute(120)));
    o.AddPolicy("heartbeat", c => RateLimitPartition.GetFixedWindowLimiter(Ip(c), _ => PerMinute(600)));
    static string Ip(HttpContext c) => c.Connection.RemoteIpAddress?.ToString() ?? "";
});

services.AddControllersWithViews(o =>
{
    o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
    // Our own validation gives translated messages; the built-in "field is required" text would be English only.
    o.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true;
    static string Invalid() => Languages.Text(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "err.invalid");
    o.ModelBindingMessageProvider.SetAttemptedValueIsInvalidAccessor((_, _) => Invalid());
    o.ModelBindingMessageProvider.SetValueMustNotBeNullAccessor(_ => Invalid());
    o.ModelBindingMessageProvider.SetValueMustBeANumberAccessor(_ => Invalid());
});
services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(
    new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase)));

var behindProxy = builder.Configuration.GetValue("ReverseProxy:Enabled", false);
if (behindProxy)
    services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
    });

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    if (args.Contains("--demo") && app.Environment.IsDevelopment()) await DemoData.CreateAsync(scope.ServiceProvider);
}

if (behindProxy) app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error/500");
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/error/{0}");
app.Use((context, next) =>
{
    var h = context.Response.Headers;
    h.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
    h.XContentTypeOptions = "nosniff";
    h["Referrer-Policy"] = "same-origin"; // Mailed links carry a token in their address.
    return next();
});
if (builder.Configuration.GetValue("HttpsRedirect", false)) app.UseHttpsRedirection();
app.UseStaticFiles();

var cultures = Languages.All.Select(l => new CultureInfo(l.Code)).ToList();
app.UseRequestLocalization(new RequestLocalizationOptions
{
    DefaultRequestCulture = new(Languages.Default),
    SupportedCultures = cultures,
    SupportedUICultures = cultures,
    RequestCultureProviders =
    [
        new Microsoft.AspNetCore.Localization.QueryStringRequestCultureProvider { QueryStringKey = "lang", UIQueryStringKey = "lang" },
        new StatusPageCultureProvider(),
        new Microsoft.AspNetCore.Localization.CookieRequestCultureProvider { CookieName = "ayakta.lang" },
        new Microsoft.AspNetCore.Localization.AcceptLanguageHeaderRequestCultureProvider(),
    ],
});

app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapEndpoints();
app.Run();

public partial class Program;

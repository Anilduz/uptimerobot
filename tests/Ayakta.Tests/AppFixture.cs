using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Monitoring;
using Ayakta.Web.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Ayakta.Tests;

public sealed class FakeClock : TimeProvider
{
    // Real time as the base, because cookies and certificates are compared with it.
    private TimeSpan _offset;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;
    public DateTime Now => GetUtcNow().UtcDateTime;
    public void Advance(TimeSpan by) => _offset += by;
}

/// <summary>
/// The real app with its own empty database. Uses SQLite, or SQL Server when AYAKTA_TEST_SQLSERVER holds a
/// connection string without a database name (that is how the CI run covers both).
/// </summary>
public sealed partial class App : WebApplicationFactory<Program>, IAsyncLifetime
{
    private static readonly string? SqlServer = Environment.GetEnvironmentVariable("AYAKTA_TEST_SQLSERVER");
    private readonly string _name = "ayakta_test_" + Guid.NewGuid().ToString("N");
    public FakeClock Clock { get; } = new();
    public const string AdminEmail = "admin@example.com";
    public const string Password = "correct horse battery";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("Workers:Enabled", "false");
        builder.UseSetting("RateLimits:AuthPerMinute", "1000");
        builder.UseSetting("Database:Provider", SqlServer is null ? "Sqlite" : "SqlServer");
        builder.UseSetting("ConnectionStrings:Default",
            SqlServer is null ? $"Data Source={Path.Combine(Path.GetTempPath(), _name)}.db" : $"{SqlServer};Database={_name}");
        builder.ConfigureLogging(l => l.ClearProviders());
        builder.ConfigureTestServices(s => s.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock)));
    }

    public async Task InitializeAsync()
    {
        await ChangeSettingsAsync(s =>
        {
            s.AllowPrivateTargets = true; // The test targets run on this machine.
            s.CanaryHosts = "";
            s.RegistrationOpen = true;
            s.BaseUrl = "http://localhost";
        });
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await WithDbAsync(db => db.Database.EnsureDeletedAsync());
        await base.DisposeAsync();
    }

    public async Task ChangeSettingsAsync(Action<SiteSettings> change)
    {
        var store = Services.GetRequiredService<SettingsStore>();
        var s = await store.GetAsync();
        change(s);
        await store.SaveAsync(s);
    }

    public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>A signed-in browser with a new account.</summary>
    public async Task<(HttpClient Browser, User User)> SignUpAsync(string? email = null)
    {
        email ??= $"user{Guid.NewGuid():N}@example.com";
        var browser = Browser();
        var response = await PostAsync(browser, "/register", "/register",
            new() { ["Email"] = email, ["Password"] = Password, ["TimeZone"] = "Europe/Istanbul" });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return (browser, await WithDbAsync(db => db.Users.AsNoTracking().FirstAsync(u => u.Email == email)));
    }

    /// <summary>Loads a page for its anti-forgery token and then posts the form, as a browser does.</summary>
    public static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string page, string action, Dictionary<string, string> fields)
    {
        var html = await browser.GetStringAsync(page);
        fields["__RequestVerificationToken"] = TokenField().Match(html).Groups[1].Value;
        return await browser.PostAsync(action, new FormUrlEncodedContent(fields));
    }

    public Task<SiteMonitor> AddMonitorAsync(int userId, MonitorInput input) => WithServiceAsync<MonitorService, SiteMonitor>(async s =>
    {
        var (monitor, errors) = await s.SaveAsync(userId, null, input, default);
        Assert.Empty(errors);
        return monitor!;
    });

    public async Task<TResult> WithServiceAsync<TService, TResult>(Func<TService, Task<TResult>> work) where TService : notnull
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<TService>());
    }

    /// <summary>Moves the clock to the next planned check and runs it.</summary>
    public async Task<bool> CheckAsync(int monitorId)
    {
        var next = (await MonitorAsync(monitorId)).NextCheckAtUtc;
        if (next > Clock.Now) Clock.Advance(next - Clock.Now + TimeSpan.FromMilliseconds(5));
        return await Services.GetRequiredService<MonitorScheduler>().CheckOneAsync(monitorId, default);
    }

    public Task<SiteMonitor> MonitorAsync(int id) => WithDbAsync(db => db.Monitors.AsNoTracking().FirstAsync(m => m.Id == id));

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex TokenField();
}

/// <summary>A small web server that plays the monitored site or the receiver of a webhook.</summary>
public sealed class Target : IAsyncDisposable
{
    private readonly WebApplication _app;
    public int Status { get; set; } = 200;
    public string Body { get; set; } = "Everything is fine";
    public Func<Task>? BeforeAnswer { get; set; }
    public List<string> Received { get; } = [];
    public string Url { get; }

    private Target(WebApplication app, string url) => (_app, Url) = (app, url);

    public static async Task<Target> StartAsync(DateTimeOffset? certificateExpires = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, o =>
        {
            if (certificateExpires is { } expires) o.UseHttps(SelfSigned(expires));
        }));
        var app = builder.Build();
        Target? target = null;
        app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            lock (target!.Received) target.Received.Add(body);
            if (target.BeforeAnswer is { } wait) await wait();
            context.Response.StatusCode = target.Status;
            await context.Response.WriteAsync(target.Body);
        });
        await app.StartAsync();
        target = new Target(app, app.Urls.First().Replace("127.0.0.1", "localhost"));
        return target;
    }

    private static X509Certificate2 SelfSigned(DateTimeOffset expires)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-30), expires);
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

using System.ComponentModel.DataAnnotations;
using Ayakta.Web.Accounts;
using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Infrastructure;
using Ayakta.Web.Localization;
using Ayakta.Web.Monitoring;
using Ayakta.Web.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Controllers;

public class HomeController(AccountService accounts, SettingsStore settings, CurrentUser current, AppDbContext db) : Controller
{
    [HttpGet("/")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.CanRegister = await accounts.RegistrationOpenAsync(ct);
        return View();
    }

    [HttpGet("/privacy")]
    public async Task<IActionResult> Privacy(CancellationToken ct) => View(await settings.GetAsync(ct));

    [HttpGet("/lang/{code}")]
    public async Task<IActionResult> Language(string code, string? returnUrl, CancellationToken ct)
    {
        if (!Languages.IsSupported(code)) return NotFound();
        SetLanguageCookie(HttpContext, code);
        if (current.Cached is { } user)
        {
            user.Language = code;
            await db.SaveChangesAsync(ct);
        }
        return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl : "/");
    }

    internal static void SetLanguageCookie(HttpContext http, string code) => http.Response.Cookies.Append(
        "ayakta.lang", CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(code)),
        new CookieOptions { MaxAge = TimeSpan.FromDays(365), SameSite = SameSiteMode.Lax, HttpOnly = true, IsEssential = true, Secure = http.Request.IsHttps });

    [Route("/error/{code:int}"), IgnoreAntiforgeryToken]
    public IActionResult Error(int code) => View(code);
}

public sealed class CredentialsForm
{
    public string? Email { get; set; }
    public string? Password { get; set; }
    public string? TimeZone { get; set; }
    public string? ReturnUrl { get; set; }
}

public class AccountController(AccountService accounts, Translator l, CurrentUser current) : Controller
{
    public const int MinPassword = 10;

    [HttpGet("/login")]
    public async Task<IActionResult> Login(string? returnUrl, CancellationToken ct)
    {
        if (current.Cached is not null) return Redirect("/app");
        ViewBag.CanRegister = await accounts.RegistrationOpenAsync(ct);
        return View(new CredentialsForm { ReturnUrl = returnUrl });
    }

    [HttpPost("/login"), EnableRateLimiting("auth")]
    public async Task<IActionResult> Login(CredentialsForm form, CancellationToken ct)
    {
        var user = await accounts.CheckPasswordAsync(form.Email ?? "", form.Password ?? "", ct);
        if (user is null)
        {
            ViewBag.CanRegister = await accounts.RegistrationOpenAsync(ct);
            ModelState.AddModelError("", l["login.failed"]);
            return View(form);
        }
        await AccountService.SignInAsync(HttpContext, user);
        HomeController.SetLanguageCookie(HttpContext, user.Language);
        return LocalRedirect(Url.IsLocalUrl(form.ReturnUrl) ? form.ReturnUrl : "/app");
    }

    [HttpGet("/register")]
    public async Task<IActionResult> Register(CancellationToken ct) =>
        await accounts.RegistrationOpenAsync(ct) ? View(new CredentialsForm()) : View("Message", ("register.closed", "register.closed_text"));

    [HttpPost("/register"), EnableRateLimiting("auth")]
    public async Task<IActionResult> Register(CredentialsForm form, CancellationToken ct)
    {
        if (!IsEmail(form.Email)) ModelState.AddModelError(nameof(form.Email), l["err.email"]);
        CheckPassword(form.Password, nameof(form.Password));
        if (!ModelState.IsValid) return View(form);

        var (result, user) = await accounts.RegisterAsync(
            form.Email!, form.Password!, l.Language, form.TimeZone, $"{Request.Scheme}://{Request.Host}", ct);
        if (result != RegisterResult.Ok)
        {
            ModelState.AddModelError(nameof(form.Email), l[result == RegisterResult.Closed ? "register.closed" : "register.taken"]);
            return View(form);
        }
        await AccountService.SignInAsync(HttpContext, user!);
        return Redirect("/app");
    }

    [HttpPost("/logout")]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync();
        return Redirect("/");
    }

    [HttpGet("/forgot")]
    public IActionResult Forgot() => View(new CredentialsForm());

    [HttpPost("/forgot"), EnableRateLimiting("auth")]
    public async Task<IActionResult> Forgot(CredentialsForm form, CancellationToken ct)
    {
        await accounts.RequestPasswordResetAsync(form.Email ?? "", ct);
        // The same answer for every address, so nobody can find out who has an account.
        return View("Message", ("forgot.sent", "forgot.sent_text"));
    }

    [HttpGet("/reset")]
    public IActionResult Reset(string? token) => View(model: token);

    [HttpPost("/reset"), EnableRateLimiting("auth")]
    public async Task<IActionResult> Reset(string? token, string? password, CancellationToken ct)
    {
        CheckPassword(password, "password");
        if (!ModelState.IsValid) return View(model: token);
        return await accounts.ResetPasswordAsync(token ?? "", password!, ct)
            ? View("Message", ("reset.done", "reset.done_text")) : View("Message", ("link.invalid", "link.invalid_text"));
    }

    // Opening a link must not be enough: mail scanners open every link they see. So the page has a button.
    [HttpGet("/verify"), HttpGet("/contact")]
    public IActionResult ConfirmLink(string? token) => View(model: token);

    [HttpPost("/verify"), EnableRateLimiting("auth")]
    public async Task<IActionResult> Verify(string? token, CancellationToken ct) => Confirmed(await accounts.VerifyEmailAsync(token ?? "", ct));

    [HttpPost("/contact"), EnableRateLimiting("auth")]
    public async Task<IActionResult> Contact(string? token, CancellationToken ct) => Confirmed(await accounts.ConfirmContactAsync(token ?? "", ct));

    private ViewResult Confirmed(bool ok) =>
        View("Message", ok ? ("confirm.done", "confirm.done_text") : ("link.invalid", "link.invalid_text"));

    private void CheckPassword(string? password, string field)
    {
        if (password is not { Length: >= MinPassword and <= 128 }) ModelState.AddModelError(field, l["err.password", MinPassword]);
    }

    internal static bool IsEmail(string? email) =>
        email is { Length: <= 254 } && new EmailAddressAttribute().IsValid(email.Trim()) && MimeKit.MailboxAddress.TryParse(email.Trim(), out _);
}

public sealed record StatusPageModel(
    StatusPage Page, List<SiteMonitor> Monitors, Dictionary<int, MonitorUptime> Uptime, List<Incident> Incidents, HashSet<int> InMaintenance)
{
    public int DownCount => Monitors.Count(m => m.Status == MonitorStatus.Down);
}

public class PublicStatusController(AppDbContext db, UptimeReader reader, Ui ui) : Controller
{
    public const int Days = 90;

    [HttpGet("/s/{slug}")]
    public async Task<IActionResult> Show(string slug, CancellationToken ct)
    {
        var page = await db.StatusPages.AsNoTracking().Include(p => p.Monitors).FirstOrDefaultAsync(p => p.Slug == slug && p.IsPublished, ct);
        if (page is null) return NotFound();
        if (!page.AllowIndexing) Response.Headers["X-Robots-Tag"] = "noindex";

        var monitors = page.Monitors.Where(m => m.Status != MonitorStatus.Paused).OrderBy(m => m.Name).ToList();
        var ids = monitors.Select(m => m.Id).ToList();
        var since = ui.Now.AddDays(-30);
        var incidents = await db.Incidents.AsNoTracking().Include(i => i.Monitor)
            .Where(i => ids.Contains(i.MonitorId) && i.StartedAtUtc >= since).OrderByDescending(i => i.StartedAtUtc).Take(20).ToListAsync(ct);
        var windows = await db.MaintenanceWindows.AsNoTracking().Include(w => w.Monitors).Where(w => w.UserId == page.UserId).ToListAsync(ct);
        var active = windows.Where(w => MaintenanceSchedule.IsActive(w, ui.Now)).ToList();
        var maintenance = ids.Where(id => active.Any(w => w.AllMonitors || w.Monitors.Any(m => m.Id == id))).ToHashSet();
        return View(new StatusPageModel(page, monitors, await reader.ForAsync(monitors, Days, ct), incidents, maintenance));
    }
}

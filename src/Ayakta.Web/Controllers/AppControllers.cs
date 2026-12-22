using System.Text.RegularExpressions;
using Ayakta.Web.Accounts;
using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Infrastructure;
using Ayakta.Web.Localization;
using Ayakta.Web.Monitoring;
using Ayakta.Web.Notifications;
using Ayakta.Web.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Controllers;

/// <summary>Base for the signed-in area.</summary>
[Authorize]
public abstract class AppController(AppDbContext db, CurrentUser current, Translator l) : Controller
{
    protected AppDbContext Db => db;
    protected Translator L => l;
    protected User Me => current.User;

    protected IActionResult Done(string url, string messageKey)
    {
        TempData["Done"] = l[messageKey];
        return Redirect(url);
    }

    protected void AddError(string field, string key) => ModelState.AddModelError(field, l[key]);

    protected Task<List<SiteMonitor>> MyMonitorsAsync(CancellationToken ct) =>
        db.Monitors.Where(m => m.UserId == Me.Id).OrderBy(m => m.Name).ToListAsync(ct);
}

public sealed record MonitorListModel(List<SiteMonitor> Monitors, Dictionary<int, MonitorUptime> Uptime);
public sealed record MonitorDetailModel(SiteMonitor Monitor, double?[] Percents, MonitorUptime Uptime, List<Incident> Incidents, string BaseUrl);
public sealed record MonitorFormModel(int? Id, MonitorInput Input, List<AlertContact> Contacts, int MinInterval);

[Route("/app")]
public class MonitorsController(
    AppDbContext db, CurrentUser current, Translator l, MonitorService monitors, UptimeReader reader, SettingsStore settings)
    : AppController(db, current, l)
{
    public static readonly int[] Periods = [1, 7, 30, 90];

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var list = (await MyMonitorsAsync(ct)).OrderBy(m => m.Status switch
        {
            MonitorStatus.Down => 0, MonitorStatus.Pending => 1, MonitorStatus.Up => 2, _ => 3,
        }).ToList();
        return View(new MonitorListModel(list, await reader.ForAsync(list, 30, ct)));
    }

    [HttpGet("monitors/{id:int}")]
    public async Task<IActionResult> Show(int id, CancellationToken ct)
    {
        var m = await Db.Monitors.Include(x => x.Contacts).FirstOrDefaultAsync(x => x.Id == id && x.UserId == Me.Id, ct);
        if (m is null) return NotFound();
        var incidents = await Db.Incidents.Where(i => i.MonitorId == id).OrderByDescending(i => i.StartedAtUtc).Take(20).ToListAsync(ct);
        return View(new MonitorDetailModel(m, await reader.PercentsAsync(m, Periods, ct),
            (await reader.ForAsync([m], 90, ct))[id], incidents, (await settings.GetAsync(ct)).BaseUrl.TrimEnd('/')));
    }

    [HttpGet("monitors/new")]
    public async Task<IActionResult> New(CancellationToken ct)
    {
        var input = new MonitorInput { ContactIds = await Db.Contacts.Where(c => c.UserId == Me.Id).Select(c => c.Id).ToListAsync(ct) };
        return await FormAsync(null, input, ct);
    }

    [HttpGet("monitors/{id:int}/edit")]
    public async Task<IActionResult> Edit(int id, CancellationToken ct)
    {
        var m = await Db.Monitors.Include(x => x.Contacts).FirstOrDefaultAsync(x => x.Id == id && x.UserId == Me.Id, ct);
        return m is null ? NotFound() : await FormAsync(id, MonitorInput.From(m), ct);
    }

    [HttpPost("monitors/new"), HttpPost("monitors/{id:int}/edit")]
    public async Task<IActionResult> Save(int? id, [Bind(Prefix = "Input")] MonitorInput input, CancellationToken ct)
    {
        input.ContactIds ??= []; // No box ticked: no alerts.
        if (!ModelState.IsValid) return await FormAsync(id, input, ct);
        var (monitor, errors) = await monitors.SaveAsync(Me.Id, id, input, ct);
        foreach (var (field, key) in errors) AddError(field == "" ? "" : "Input." + field, key);
        if (errors.Count > 0) return await FormAsync(id, input, ct);
        return monitor is null ? NotFound() : Done($"/app/monitors/{monitor.Id}", "saved");
    }

    [HttpPost("monitors/{id:int}/pause")]
    public async Task<IActionResult> Pause(int id, CancellationToken ct) =>
        await monitors.SetPausedAsync(Me.Id, id, true, ct) ? Done($"/app/monitors/{id}", "monitor.paused") : NotFound();

    [HttpPost("monitors/{id:int}/resume")]
    public async Task<IActionResult> Resume(int id, CancellationToken ct) =>
        await monitors.SetPausedAsync(Me.Id, id, false, ct) ? Done($"/app/monitors/{id}", "monitor.resumed") : NotFound();

    [HttpPost("monitors/{id:int}/check")]
    public async Task<IActionResult> Check(int id, CancellationToken ct)
    {
        await monitors.CheckNowAsync(Me.Id, id, ct);
        return Done($"/app/monitors/{id}", "monitor.checking");
    }

    [HttpPost("monitors/{id:int}/delete")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) =>
        await monitors.DeleteAsync(Me.Id, id, ct) ? Done("/app", "deleted") : NotFound();

    private async Task<IActionResult> FormAsync(int? id, MonitorInput input, CancellationToken ct) => View("Form", new MonitorFormModel(
        id, input, await Db.Contacts.Where(c => c.UserId == Me.Id).OrderBy(c => c.Type).ToListAsync(ct), (await settings.GetAsync(ct)).MinIntervalSeconds));
}

[Route("/app/incidents")]
public class IncidentsController(AppDbContext db, CurrentUser current, Translator l) : AppController(db, current, l)
{
    public const int PageSize = 50;

    [HttpGet("")]
    public async Task<IActionResult> Index(int page = 1, CancellationToken ct = default)
    {
        page = Math.Clamp(page, 1, 10_000);
        ViewBag.Page = page;
        return View(await Db.Incidents.Include(i => i.Monitor).Where(i => i.Monitor!.UserId == Me.Id)
            .OrderByDescending(i => i.StartedAtUtc).Skip((page - 1) * PageSize).Take(PageSize + 1).ToListAsync(ct));
    }
}

[Route("/app/contacts")]
public class ContactsController(
    AppDbContext db, CurrentUser current, Translator l, AccountService accounts, SettingsStore settings, TimeProvider clock)
    : AppController(db, current, l)
{
    private const int MaxContacts = 20;

    [HttpGet("")]
    public Task<IActionResult> Index(CancellationToken ct) => ListAsync(new ContactForm(), ct);

    public sealed class ContactForm
    {
        public ContactType Type { get; set; }
        public string? Name { get; set; }
        public string? Address { get; set; }
    }

    [HttpPost(""), EnableRateLimiting("auth")]
    public async Task<IActionResult> Add(ContactForm form, CancellationToken ct)
    {
        var address = form.Address?.Trim() ?? "";
        var error = form.Type switch
        {
            ContactType.Email => AccountController.IsEmail(address) ? null : "err.email",
            ContactType.Telegram => Regex.IsMatch(address, @"^(-?\d{3,20}|@\w{5,32})$") ? null : "contact.err.telegram",
            ContactType.Slack or ContactType.Discord or ContactType.Webhook =>
                address.Length <= 1000 && Uri.TryCreate(address, UriKind.Absolute, out var u) && u.Scheme == "https" ? null : "contact.err.url",
            _ => "err.invalid",
        };
        if (error is not null) AddError(nameof(form.Address), error);
        if (form.Name?.Length > 100) AddError(nameof(form.Name), "err.invalid");
        if (await Db.Contacts.CountAsync(c => c.UserId == Me.Id, ct) >= MaxContacts) AddError("", "contact.err.limit");
        if (!ModelState.IsValid) return await ListAsync(form, ct);

        var isMail = form.Type == ContactType.Email;
        if (isMail) address = AccountService.Normalize(address);
        var contact = new AlertContact
        {
            UserId = Me.Id, Type = form.Type, Address = address, CreatedAtUtc = clock.GetUtcNow().UtcDateTime,
            Name = string.IsNullOrWhiteSpace(form.Name) ? L["contact." + form.Type.ToString().ToLowerInvariant()] : form.Name.Trim(),
            IsVerified = !isMail || (Me.EmailVerified && address == Me.Email),
        };
        Db.Contacts.Add(contact);
        await Db.SaveChangesAsync(ct);
        if (!contact.IsVerified) await QueueConfirmationAsync(contact, ct);
        return Done("/app/contacts", contact.IsVerified ? "contact.added" : "contact.added_confirm");
    }

    [HttpPost("{id:int}/test"), EnableRateLimiting("auth")]
    public async Task<IActionResult> Test(int id, CancellationToken ct)
    {
        if (await FindAsync(id, ct) is not { } c) return NotFound();
        if (!c.IsVerified)
        {
            await QueueConfirmationAsync(c, ct);
            return Done("/app/contacts", "contact.added_confirm");
        }
        Db.Outbox.Add(AlertWriter.Create(c.Type, c.Address, L["alert.test.subject"], L["alert.test.body"],
            clock.GetUtcNow().UtcDateTime, Me.Id, """{"event":"test"}"""));
        await Db.SaveChangesAsync(ct);
        return Done("/app/contacts", "contact.tested");
    }

    [HttpPost("{id:int}/delete")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        if (await FindAsync(id, ct) is not { } c) return NotFound();
        Db.Contacts.Remove(c);
        await Db.SaveChangesAsync(ct);
        return Done("/app/contacts", "deleted");
    }

    private Task<AlertContact?> FindAsync(int id, CancellationToken ct) =>
        Db.Contacts.FirstOrDefaultAsync(c => c.Id == id && c.UserId == Me.Id, ct);

    private async Task QueueConfirmationAsync(AlertContact c, CancellationToken ct)
    {
        if (c.Address == Me.Email) await accounts.QueueVerificationAsync(Me, ct);
        else await accounts.QueueContactConfirmationAsync(Me, c, ct);
        await Db.SaveChangesAsync(ct);
    }

    private async Task<IActionResult> ListAsync(ContactForm form, CancellationToken ct)
    {
        var s = await settings.GetAsync(ct);
        ViewBag.Form = form;
        ViewBag.MailMissing = !s.MailConfigured;
        ViewBag.TelegramMissing = s.TelegramBotToken == "";
        ViewBag.Messages = await Db.Outbox.AsNoTracking().Where(o => o.UserId == Me.Id)
            .OrderByDescending(o => o.Id).Take(15).ToListAsync(ct);
        return View("Index", await Db.Contacts.Where(c => c.UserId == Me.Id).OrderBy(c => c.Id).ToListAsync(ct));
    }
}

[Route("/app/maintenance")]
public class MaintenanceController(AppDbContext db, CurrentUser current, Translator l, Ui ui) : AppController(db, current, l)
{
    public sealed class WindowForm
    {
        public string? Name { get; set; }
        public DateTime? StartsAt { get; set; }
        public int DurationMinutes { get; set; } = 60;
        public RepeatRule Repeat { get; set; }
        public bool AllMonitors { get; set; } = true;
        public List<int> MonitorIds { get; set; } = [];
    }

    [HttpGet("")]
    public Task<IActionResult> Index(CancellationToken ct) => ListAsync(new WindowForm
    {
        StartsAt = MaintenanceSchedule.ToLocal(ui.Now, Me.TimeZoneId).Date.AddDays(1).AddHours(3),
    }, ct);

    [HttpPost("")]
    public async Task<IActionResult> Add(WindowForm form, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(form.Name) || form.Name.Length > 100) AddError(nameof(form.Name), "monitor.err.name");
        if (form.StartsAt is null) AddError(nameof(form.StartsAt), "err.invalid");
        var maxMinutes = form.Repeat switch { RepeatRule.Daily => 1439, RepeatRule.Weekly => 7 * 1440 - 1, _ => 30 * 1440 };
        if (form.DurationMinutes < 1 || form.DurationMinutes > maxMinutes || !Enum.IsDefined(form.Repeat))
            AddError(nameof(form.DurationMinutes), "maintenance.err.duration");
        if (!form.AllMonitors && form.MonitorIds.Count == 0) AddError(nameof(form.MonitorIds), "err.pick_monitor");
        if (!ModelState.IsValid) return await ListAsync(form, ct);

        Db.MaintenanceWindows.Add(new MaintenanceWindow
        {
            UserId = Me.Id, Name = form.Name!.Trim(), TimeZoneId = Me.TimeZoneId, Repeat = form.Repeat,
            StartsAtLocal = DateTime.SpecifyKind(form.StartsAt!.Value, DateTimeKind.Unspecified), DurationMinutes = form.DurationMinutes,
            AllMonitors = form.AllMonitors,
            Monitors = form.AllMonitors ? [] : await Db.Monitors.Where(m => m.UserId == Me.Id && form.MonitorIds.Contains(m.Id)).ToListAsync(ct),
        });
        await Db.SaveChangesAsync(ct);
        return Done("/app/maintenance", "saved");
    }

    [HttpPost("{id:int}/delete")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) =>
        await Db.MaintenanceWindows.Where(w => w.Id == id && w.UserId == Me.Id).ExecuteDeleteAsync(ct) == 1
            ? Done("/app/maintenance", "deleted") : NotFound();

    private async Task<IActionResult> ListAsync(WindowForm form, CancellationToken ct)
    {
        ViewBag.Form = form;
        ViewBag.Monitors = await MyMonitorsAsync(ct);
        return View("Index", await Db.MaintenanceWindows.Include(w => w.Monitors).Where(w => w.UserId == Me.Id)
            .OrderByDescending(w => w.StartsAtLocal).ToListAsync(ct));
    }
}

[Route("/app/status-pages")]
public class StatusPagesController(AppDbContext db, CurrentUser current, Translator l, TimeProvider clock) : AppController(db, current, l)
{
    private const int MaxPages = 20;

    public sealed class PageForm
    {
        public int? Id { get; set; }
        public string? Title { get; set; }
        public string? Slug { get; set; }
        public string? Description { get; set; }
        public string? Language { get; set; }
        public bool IsPublished { get; set; } = true;
        public bool AllowIndexing { get; set; }
        public List<int> MonitorIds { get; set; } = [];
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct) =>
        View(await Db.StatusPages.Include(p => p.Monitors).Where(p => p.UserId == Me.Id).OrderBy(p => p.Title).ToListAsync(ct));

    [HttpGet("new")]
    public Task<IActionResult> New(CancellationToken ct) => FormAsync(new PageForm { Language = Me.Language }, ct);

    [HttpGet("{id:int}")]
    public async Task<IActionResult> Edit(int id, CancellationToken ct)
    {
        var p = await Db.StatusPages.Include(x => x.Monitors).FirstOrDefaultAsync(x => x.Id == id && x.UserId == Me.Id, ct);
        return p is null ? NotFound() : await FormAsync(new PageForm
        {
            Id = p.Id, Title = p.Title, Slug = p.Slug, Description = p.Description, Language = p.Language,
            IsPublished = p.IsPublished, AllowIndexing = p.AllowIndexing, MonitorIds = p.Monitors.Select(m => m.Id).ToList(),
        }, ct);
    }

    [HttpPost("new"), HttpPost("{id:int}")]
    public async Task<IActionResult> Save(int? id, PageForm form, CancellationToken ct)
    {
        form.Id = id;
        var slug = form.Slug?.Trim().ToLowerInvariant() ?? "";
        if (string.IsNullOrWhiteSpace(form.Title) || form.Title.Length > 100) AddError(nameof(form.Title), "monitor.err.name");
        if (!Regex.IsMatch(slug, "^[a-z0-9]+(-[a-z0-9]+)*$") || slug.Length is < 3 or > 60) AddError(nameof(form.Slug), "page.err.slug");
        else if (await Db.StatusPages.AnyAsync(p => p.Slug == slug && p.Id != id, ct)) AddError(nameof(form.Slug), "page.err.taken");
        if (form.Description?.Length > 500) AddError(nameof(form.Description), "err.invalid");
        if (form.MonitorIds.Count == 0) AddError(nameof(form.MonitorIds), "err.pick_monitor");
        if (id is null && await Db.StatusPages.CountAsync(p => p.UserId == Me.Id, ct) >= MaxPages) AddError("", "page.err.limit");
        if (!ModelState.IsValid) return await FormAsync(form, ct);

        var page = id is null
            ? new StatusPage { UserId = Me.Id, Slug = slug, Title = "", CreatedAtUtc = clock.GetUtcNow().UtcDateTime }
            : await Db.StatusPages.Include(p => p.Monitors).FirstOrDefaultAsync(p => p.Id == id && p.UserId == Me.Id, ct);
        if (page is null) return NotFound();
        if (id is null) Db.StatusPages.Add(page);
        page.Slug = slug;
        page.Title = form.Title!.Trim();
        page.Description = form.Description?.Trim();
        page.Language = Languages.OrDefault(form.Language);
        page.IsPublished = form.IsPublished;
        page.AllowIndexing = form.AllowIndexing;
        page.Monitors = await Db.Monitors.Where(m => m.UserId == Me.Id && form.MonitorIds.Contains(m.Id)).ToListAsync(ct);
        await Db.SaveChangesAsync(ct);
        return Done("/app/status-pages", "saved");
    }

    [HttpPost("{id:int}/delete")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct) =>
        await Db.StatusPages.Where(p => p.Id == id && p.UserId == Me.Id).ExecuteDeleteAsync(ct) == 1
            ? Done("/app/status-pages", "deleted") : NotFound();

    private async Task<IActionResult> FormAsync(PageForm form, CancellationToken ct)
    {
        ViewBag.Monitors = await MyMonitorsAsync(ct);
        return View("Form", form);
    }
}

[Route("/app/account")]
public class ProfileController(AppDbContext db, CurrentUser current, Translator l, AccountService accounts) : AppController(db, current, l)
{
    [HttpGet("")]
    public IActionResult Index() => View(Me);

    [HttpPost("timezone")]
    public async Task<IActionResult> TimeZone(string? timeZone, CancellationToken ct)
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone ?? "", out _)) return BadRequest();
        Me.TimeZoneId = timeZone!;
        await Db.SaveChangesAsync(ct);
        return Done("/app/account", "saved");
    }

    [HttpPost("password"), EnableRateLimiting("auth")]
    public async Task<IActionResult> Password(string? currentPassword, string? newPassword, CancellationToken ct)
    {
        if (await accounts.CheckPasswordAsync(Me.Email, currentPassword ?? "", ct) is null) AddError("currentPassword", "account.wrong_password");
        if (newPassword is not { Length: >= AccountController.MinPassword and <= 128 })
            ModelState.AddModelError("newPassword", L["err.password", AccountController.MinPassword]);
        if (!ModelState.IsValid) return View("Index", Me);
        await accounts.SetPasswordAsync(Me, newPassword!, ct);
        await AccountService.SignInAsync(HttpContext, Me);
        return Done("/app/account", "account.password_changed");
    }

    [HttpPost("api-key")]
    public async Task<IActionResult> ApiKey(CancellationToken ct)
    {
        // Shown in this response only, never stored in a cookie or the database.
        ViewBag.NewKey = await accounts.CreateApiKeyAsync(Me, ct);
        return View("Index", Me);
    }

    [HttpPost("api-key/delete")]
    public async Task<IActionResult> DeleteApiKey(CancellationToken ct)
    {
        Me.ApiKeyHash = null;
        await Db.SaveChangesAsync(ct);
        return Done("/app/account", "deleted");
    }

    [HttpPost("delete"), EnableRateLimiting("auth")]
    public async Task<IActionResult> Delete(string? password, CancellationToken ct)
    {
        if (await accounts.CheckPasswordAsync(Me.Email, password ?? "", ct) is null)
        {
            AddError("password", "account.wrong_password");
            return View("Index", Me);
        }
        await accounts.DeleteAsync(Me.Id, ct);
        await HttpContext.SignOutAsync();
        return Redirect("/");
    }
}

[Route("/admin")]
public class AdminController(AppDbContext db, CurrentUser current, Translator l, SettingsStore store) : AppController(db, current, l)
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        // "Not found" rather than "forbidden": other users need not know that this page exists.
        if (!Me.IsAdmin) context.Result = NotFound();
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct) => View(await store.GetAsync(ct));

    [HttpPost("")]
    public async Task<IActionResult> Save(SiteSettings form, CancellationToken ct)
    {
        // A cleared box posts nothing.
        foreach (var p in typeof(SiteSettings).GetProperties().Where(p => p.CanWrite && p.PropertyType == typeof(string)))
            p.SetValue(form, ((string?)p.GetValue(form))?.Trim() ?? "");
        ModelState.Clear();
        TryValidateModel(form);
        foreach (var name in new[] { nameof(form.BaseUrl), nameof(form.SmtpFrom), nameof(form.ControllerEmail) })
            if ((string)typeof(SiteSettings).GetProperty(name)!.GetValue(form)! == "") ModelState.Remove(name);
        foreach (var (field, state) in ModelState.Where(s => s.Value!.Errors.Count > 0).ToList())
        {
            state!.Errors.Clear();
            AddError(field, "err.invalid");
        }

        // Saved secrets are never sent to the browser, so an empty box means "leave it as it is".
        var saved = await store.GetAsync(ct);
        if (form.SmtpPassword == "" && form.SmtpHost != "") form.SmtpPassword = saved.SmtpPassword;
        if (form.TelegramBotToken == "" && Request.Form["clearTelegram"] != "true") form.TelegramBotToken = saved.TelegramBotToken;
        if (!ModelState.IsValid) return View("Index", form);
        await store.SaveAsync(form, ct);
        return Done("/admin", "saved");
    }
}

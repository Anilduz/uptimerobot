using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Ayakta.Web.Localization;
using Ayakta.Web.Monitoring;
using Ayakta.Web.Notifications;
using Ayakta.Web.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Accounts;

public enum RegisterResult { Ok, Closed, EmailTaken }

public sealed class AccountService(
    AppDbContext db, SettingsStore settings, IDataProtectionProvider protection, TimeProvider clock)
{
    private static readonly PasswordHasher<User> Hasher = new();
    private static readonly User Nobody = new() { Email = "" };
    /// <summary>Compared against when the address is unknown, so the answer takes equally long either way.</summary>
    private static readonly string DecoyHash = Hasher.HashPassword(Nobody, Guid.NewGuid().ToString());

    public static string Normalize(string email) => email.Trim().ToLowerInvariant();

    public async Task<bool> RegistrationOpenAsync(CancellationToken ct) =>
        (await settings.GetAsync(ct)).RegistrationOpen || !await db.Users.AnyAsync(ct);

    /// <summary>The first account becomes the administrator of the installation.</summary>
    public async Task<(RegisterResult Result, User? User)> RegisterAsync(
        string email, string password, string language, string? timeZone, string requestBaseUrl, CancellationToken ct)
    {
        email = Normalize(email);
        var first = !await db.Users.AnyAsync(ct);
        var s = await settings.GetAsync(ct);
        if (!first && !s.RegistrationOpen) return (RegisterResult.Closed, null);
        if (await db.Users.AnyAsync(u => u.Email == email, ct)) return (RegisterResult.EmailTaken, null);

        var user = new User
        {
            Email = email, IsAdmin = first, EmailVerified = first, Language = Languages.OrDefault(language),
            TimeZoneId = TimeZoneInfo.TryFindSystemTimeZoneById(timeZone ?? "", out var zone) ? zone.Id : "UTC", CreatedAtUtc = Now,
        };
        user.PasswordHash = Hasher.HashPassword(user, password);
        db.Users.Add(user);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) when (db.Users.AsNoTracking().Any(u => u.Email == email)) { return (RegisterResult.EmailTaken, null); }

        if (first && s.BaseUrl == "")
        {
            s.BaseUrl = requestBaseUrl;
            await settings.SaveAsync(s, ct);
        }
        db.Contacts.Add(new AlertContact
        {
            UserId = user.Id, Type = ContactType.Email, Name = email, Address = email, IsVerified = first, CreatedAtUtc = Now,
        });
        if (!first) await QueueVerificationAsync(user, ct);
        await db.SaveChangesAsync(ct);
        return (RegisterResult.Ok, user);
    }

    public async Task<User?> CheckPasswordAsync(string email, string password, CancellationToken ct)
    {
        email = Normalize(email);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
        var result = Hasher.VerifyHashedPassword(user ?? Nobody, user?.PasswordHash ?? DecoyHash, password);
        if (user is null || result == PasswordVerificationResult.Failed) return null;
        if (result == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = Hasher.HashPassword(user, password);
            await db.SaveChangesAsync(ct);
        }
        return user;
    }

    public static Task SignInAsync(HttpContext http, User user) => http.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(new ClaimsIdentity(
            [new("uid", user.Id.ToString()), new("stamp", user.SecurityStamp)], CookieAuthenticationDefaults.AuthenticationScheme)),
        new AuthenticationProperties { IsPersistent = true });

    // ---- Mailed links. The token itself carries the data, encrypted and with an end date, so there is no token table. ----

    /// <summary>Queues the mail; the caller saves.</summary>
    public async Task QueueVerificationAsync(User user, CancellationToken ct) =>
        await QueueLinkAsync(user, user.Email, "verify", $"{user.Id}|{user.Email}", TimeSpan.FromDays(3), ct);

    public async Task<bool> VerifyEmailAsync(string token, CancellationToken ct)
    {
        if (Open("verify", token) is not [var id, var email]) return false;
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == int.Parse(id) && u.Email == email, ct);
        if (user is null) return false;
        user.EmailVerified = true;
        foreach (var c in await db.Contacts.Where(c => c.UserId == user.Id && c.Type == ContactType.Email && c.Address == email).ToListAsync(ct))
            c.IsVerified = true;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task RequestPasswordResetAsync(string email, CancellationToken ct)
    {
        email = Normalize(email);
        if (await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct) is not { } user) return;
        await QueueLinkAsync(user, user.Email, "reset", $"{user.Id}|{user.SecurityStamp}", TimeSpan.FromHours(1), ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The token holds the security stamp, which this changes, so a link works only once.</summary>
    public async Task<bool> ResetPasswordAsync(string token, string password, CancellationToken ct)
    {
        if (Open("reset", token) is not [var id, var stamp]) return false;
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == int.Parse(id) && u.SecurityStamp == stamp, ct);
        if (user is null) return false;
        await SetPasswordAsync(user, password, ct);
        return true;
    }

    public async Task SetPasswordAsync(User user, string password, CancellationToken ct)
    {
        user.PasswordHash = Hasher.HashPassword(user, password);
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Another person's address gets alerts only after that person agrees. Queues the mail; the caller saves.</summary>
    public async Task QueueContactConfirmationAsync(User user, AlertContact contact, CancellationToken ct) =>
        await QueueLinkAsync(user, contact.Address, "contact", $"{contact.Id}|{contact.Address}", TimeSpan.FromDays(3), ct);

    public async Task<bool> ConfirmContactAsync(string token, CancellationToken ct)
    {
        if (Open("contact", token) is not [var id, var address]) return false;
        return await db.Contacts.Where(c => c.Id == int.Parse(id) && c.Address == address)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.IsVerified, true), ct) == 1;
    }

    private async Task QueueLinkAsync(User user, string to, string purpose, string data, TimeSpan life, CancellationToken ct)
    {
        var token = WebEncoders.Base64UrlEncode(Protector(purpose).Protect(Encoding.UTF8.GetBytes(data), clock.GetUtcNow() + life));
        var url = $"{(await settings.GetAsync(ct)).BaseUrl.TrimEnd('/')}/{purpose}?token={token}";
        string T(string key, params object?[] args) => Languages.Text(user.Language, key, args);
        db.Outbox.Add(AlertWriter.Create(ContactType.Email, to, T($"mail.{purpose}.subject"),
            T($"mail.{purpose}.body", url, user.Email), Now, user.Id));
    }

    private string[]? Open(string purpose, string token)
    {
        try { return Encoding.UTF8.GetString(Protector(purpose).Unprotect(WebEncoders.Base64UrlDecode(token))).Split('|', 2); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }

    private ITimeLimitedDataProtector Protector(string purpose) =>
        protection.CreateProtector("Ayakta.Link." + purpose).ToTimeLimitedDataProtector();

    // ---- API key ----

    public static string HashKey(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>Returns the new key. It is shown once; we keep only its hash.</summary>
    public async Task<string> CreateApiKeyAsync(User user, CancellationToken ct)
    {
        var key = "ay_" + NewToken();
        user.ApiKeyHash = HashKey(key);
        await db.SaveChangesAsync(ct);
        return key;
    }

    public static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(24));

    /// <summary>Deletes the account and everything that belongs to it (KVKK art. 7, GDPR art. 17).</summary>
    public async Task DeleteAsync(int userId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Outbox.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
        await db.Monitors.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct); // Results, stats and incidents follow by cascade.
        await db.Contacts.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
        await db.MaintenanceWindows.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
        await db.StatusPages.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
        await db.Users.Where(x => x.Id == userId).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
}

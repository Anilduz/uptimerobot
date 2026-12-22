using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Settings;

/// <summary>Reads and writes <see cref="SiteSettings"/>. Cached briefly, so other instances pick up a change within seconds.</summary>
public sealed class SettingsStore(
    IServiceScopeFactory scopes, IDataProtectionProvider protection, TimeProvider clock, ILogger<SettingsStore> logger)
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(10);
    private static readonly PropertyInfo[] Properties =
        typeof(SiteSettings).GetProperties().Where(p => p.CanWrite).ToArray();

    private readonly IDataProtector _protector = protection.CreateProtector("Ayakta.Settings");
    private (SiteSettings Value, DateTimeOffset LoadedAt)? _cache;

    public async Task<SiteSettings> GetAsync(CancellationToken ct = default)
    {
        if (_cache is { } c && clock.GetUtcNow() - c.LoadedAt < CacheTime) return c.Value;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.Settings.AsNoTracking().ToDictionaryAsync(x => x.Key, x => x.Value, ct);
        var settings = new SiteSettings();
        foreach (var p in Properties)
        {
            if (!rows.TryGetValue(p.Name, out var raw)) continue;
            if (IsSecret(p)) raw = Unprotect(p.Name, raw);
            p.SetValue(settings, Convert.ChangeType(raw, p.PropertyType, CultureInfo.InvariantCulture));
        }
        _cache = (settings, clock.GetUtcNow());
        return settings;
    }

    public async Task SaveAsync(SiteSettings settings, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.Settings.ToDictionaryAsync(x => x.Key, ct);
        foreach (var p in Properties)
        {
            var value = Convert.ToString(p.GetValue(settings), CultureInfo.InvariantCulture) ?? "";
            if (IsSecret(p) && value != "") value = _protector.Protect(value);
            if (rows.TryGetValue(p.Name, out var row)) row.Value = value;
            else db.Settings.Add(new AppSetting { Key = p.Name, Value = value });
        }
        await db.SaveChangesAsync(ct);
        _cache = null;
    }

    private static bool IsSecret(PropertyInfo p) => p.IsDefined(typeof(SecretAttribute));

    private string Unprotect(string key, string value)
    {
        if (value == "") return "";
        try { return _protector.Unprotect(value); }
        catch (CryptographicException)
        {
            logger.LogError("Setting {Key} cannot be decrypted with the current keys. Enter it again at /admin.", key);
            return "";
        }
    }
}

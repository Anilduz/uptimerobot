using System.Security.Claims;
using System.Text.Encodings.Web;
using Ayakta.Web.Data;
using Ayakta.Web.Data.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Ayakta.Web.Accounts;

/// <summary>The signed-in user of this request. Every query for user data filters by its Id.</summary>
public sealed class CurrentUser(IHttpContextAccessor http)
{
    /// <summary>Filled in when the cookie or API key is checked.</summary>
    internal const string ItemKey = "Ayakta.User";

    public User? Cached => http.HttpContext?.Items[ItemKey] as User;
    public User User => Cached ?? throw new InvalidOperationException("Not signed in.");
    public int Id => User.Id;

    /// <summary>Runs on every request: ends the session when the account is gone or its password has changed.</summary>
    public static async Task ValidateCookieAsync(CookieValidatePrincipalContext context)
    {
        var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
        var user = int.TryParse(context.Principal?.FindFirstValue("uid"), out var id)
            ? await db.Users.FirstOrDefaultAsync(u => u.Id == id, context.HttpContext.RequestAborted) : null;
        if (user is null || user.SecurityStamp != context.Principal!.FindFirstValue("stamp"))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }
        context.HttpContext.Items[ItemKey] = user;
    }
}

/// <summary>Reads "Authorization: Bearer ay_..." for the JSON API.</summary>
public sealed class ApiKeyHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, AppDbContext db)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ay_", StringComparison.Ordinal)) return AuthenticateResult.NoResult();
        var hash = AccountService.HashKey(header["Bearer ".Length..]);
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ApiKeyHash == hash, Context.RequestAborted);
        if (user is null) return AuthenticateResult.Fail("Unknown API key.");
        Context.Items[CurrentUser.ItemKey] = user;
        var identity = new ClaimsIdentity([new Claim("uid", user.Id.ToString())], Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }
}

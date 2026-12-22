using Ayakta.Web.Data;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;

namespace Ayakta.Web.Infrastructure;

/// <summary>A public status page opens in the language its owner chose; visitors can switch with ?lang=.</summary>
public sealed class StatusPageCultureProvider : RequestCultureProvider
{
    public override async Task<ProviderCultureResult?> DetermineProviderCultureResult(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/s", out var rest)) return null;
        var slug = rest.Value!.Trim('/');
        var language = await context.RequestServices.GetRequiredService<AppDbContext>().StatusPages
            .Where(p => p.Slug == slug).Select(p => p.Language).FirstOrDefaultAsync(context.RequestAborted);
        return language is null ? null : new ProviderCultureResult(language);
    }
}

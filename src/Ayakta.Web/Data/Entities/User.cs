namespace Ayakta.Web.Data.Entities;

public class User
{
    public int Id { get; set; }
    /// <summary>Always stored trimmed and lower-cased.</summary>
    public required string Email { get; set; }
    public string PasswordHash { get; set; } = "";
    public bool EmailVerified { get; set; }
    /// <summary>Changes with the password, which signs out every other session and voids mailed links.</summary>
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");
    public string Language { get; set; } = "en";
    public string TimeZoneId { get; set; } = "UTC";
    public bool IsAdmin { get; set; }
    /// <summary>SHA-256 of the API key. The key itself is shown once and never stored.</summary>
    public string? ApiKeyHash { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

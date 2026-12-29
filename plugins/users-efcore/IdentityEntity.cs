namespace Qodalis.Server.Plugin.Users.EfCore;

/// <summary>A row of the <c>QdIdentities</c> table: a user's account at a sign-in provider (identity plugin).</summary>
public class IdentityEntity
{
    /// <summary>The link's id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The id of the user the account is linked to.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>The provider's id (<c>github</c>), at most 32 characters.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>The person's stable id at the provider.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>The handle there.</summary>
    public string? Login { get; set; }

    /// <summary>The verified email there.</summary>
    public string? Email { get; set; }

    /// <summary>Creation time, epoch milliseconds.</summary>
    public long CreatedAt { get; set; }

    /// <summary>Last sign-in or link, epoch milliseconds.</summary>
    public long LastUsedAt { get; set; }
}

using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Identity;

/// <summary>The codes of the failures a person sees (<c>?identityError=&lt;code&gt;</c>); the Console and hosts translate them.</summary>
public static class IdentityErrorCodes
{
    public const string InvalidState = "invalid_state";
    public const string AccessDenied = "access_denied";
    public const string ProviderError = "provider_error";
    public const string NotAllowed = "not_allowed";
    public const string SignUpDisabled = "sign_up_disabled";
    public const string DomainNotAllowed = "domain_not_allowed";
    public const string SignUpRefused = "sign_up_refused";
    public const string AccountDisabled = "account_disabled";
    public const string AlreadyLinked = "already_linked";
    public const string ProviderAlreadyLinked = "provider_already_linked";
    public const string RateLimited = "rate_limited";

    /// <summary>The codes a provider may raise through <see cref="IdentityProviderException"/> (every other code is <c>provider_error</c>).</summary>
    public static readonly IReadOnlyList<string> All =
    [
        InvalidState, AccessDenied, ProviderError, NotAllowed, SignUpDisabled, DomainNotAllowed, SignUpRefused,
        AccountDisabled, AlreadyLinked, ProviderAlreadyLinked, RateLimited,
    ];
}

/// <summary>Rules for provider ids and icons.</summary>
public static partial class IdentityProviders
{
    [GeneratedRegex("^[a-z][a-z0-9-]{1,31}$")]
    private static partial Regex IdPattern();

    /// <summary>Whether <paramref name="id"/> is a valid provider id (<c>^[a-z][a-z0-9-]{1,31}$</c>).</summary>
    public static bool IsValidId(string? id) => id != null && IdPattern().IsMatch(id);

    /// <summary>The icons the Console knows; any other name is shown as <c>key</c>.</summary>
    public static readonly IReadOnlyList<string> KnownIcons = ["github", "google", "microsoft", "gitlab", "apple", "key"];
}

/// <summary>What a provider knows about the person once they signed in there.</summary>
public sealed class IdentityProfile
{
    /// <summary>Stable id at the provider (GitHub: the numeric id as a string), at most 255 characters.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>The handle there (<c>octocat</c>).</summary>
    public string? Login { get; set; }

    /// <summary>Lower-cased; only when the provider says it is verified, else null.</summary>
    public string? Email { get; set; }

    public string? Name { get; set; }

    /// <summary><c>https</c> only.</summary>
    public string? AvatarUrl { get; set; }
}

/// <summary>A provider failure with the code a person sees (<c>not_allowed</c>, <c>provider_error</c>, ...). Other failures are <c>provider_error</c>.</summary>
public sealed class IdentityProviderException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>What a provider needs to build the authorize URL of one attempt.</summary>
/// <param name="RedirectUri">Where the provider sends the person back (<c>&lt;origin&gt;/api/v1/qd/identity/{provider}/callback</c>).</param>
/// <param name="State">The attempt's <c>state</c>.</param>
/// <param name="CodeChallenge">The PKCE challenge, S256.</param>
public sealed record IdentityAuthorizeContext(string RedirectUri, string State, string CodeChallenge);

/// <summary>What a provider needs to turn the callback into a profile.</summary>
/// <param name="RedirectUri">The same redirect URI the authorize URL used.</param>
/// <param name="Query">The callback's query (the first value of each key).</param>
/// <param name="CodeVerifier">The PKCE verifier of the attempt.</param>
public sealed record IdentityProfileContext(string RedirectUri, IReadOnlyDictionary<string, string> Query, string CodeVerifier);

/// <summary>An external sign-in provider. A provider is always its own plugin: the identity plugin ships none.</summary>
public interface IQdIdentityProvider
{
    /// <summary><c>^[a-z][a-z0-9-]{1,31}$</c>, unique per server.</summary>
    string Id { get; }

    /// <summary><c>GitHub</c>: the button reads "Continue with GitHub".</summary>
    string Title { get; }

    /// <summary>A known icon name (<c>github</c>, <c>google</c>, <c>microsoft</c>, <c>gitlab</c>, <c>apple</c>, <c>key</c>); unknown reads as <c>key</c>.</summary>
    string? Icon => null;

    /// <summary>The provider's authorize URL for this attempt.</summary>
    Task<string> AuthorizeUrlAsync(IdentityAuthorizeContext context);

    /// <summary>Exchanges the callback's query for the person's profile. Throws <see cref="IdentityProviderException"/>.</summary>
    Task<IdentityProfile> ProfileAsync(IdentityProfileContext context, CancellationToken cancellationToken = default);

    /// <summary>Whether the provider is configured (client id and secret present). Unconfigured providers are not listed.</summary>
    bool Configured();

    /// <summary>Whether an administrator turned it on (setting <c>enabled</c>); default true. Disabled providers are not listed.</summary>
    bool Enabled() => true;
}

/// <summary>A person's account at a provider, linked to a user. Timestamps are epoch milliseconds.</summary>
public sealed class IdentityLink
{
    public string Id { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string? Login { get; set; }
    public string? Email { get; set; }
    public long CreatedAt { get; set; }
    public long LastUsedAt { get; set; }

    public IdentityLink Clone() => (IdentityLink)MemberwiseClone();
}

/// <summary><c>AddAsync</c> refused: the (provider, subject) is linked already, or the user has a link for the provider.</summary>
public sealed class IdentityLinkConflictException(string message = "identity link already exists") : Exception(message);

/// <summary>Where the links are kept: in memory by default, in a database with <c>Qodalis.Server.Plugin.Users.EfCore</c>.</summary>
public interface IQdIdentityStore
{
    Task<IdentityLink?> FindAsync(string provider, string subject);

    /// <summary>Oldest first.</summary>
    Task<List<IdentityLink>> ListForUserAsync(string userId);

    /// <summary>Throws <see cref="IdentityLinkConflictException"/> when (provider, subject) is taken or the user has a link for the provider.</summary>
    Task<IdentityLink> AddAsync(IdentityLink link);

    /// <summary>Sets <c>LastUsedAt</c>, and <c>Login</c> and <c>Email</c> when given (a value not given is kept).</summary>
    Task TouchAsync(string id, string? login, string? email, long now);

    /// <summary>Removes the user's link for the provider; false when there was none.</summary>
    Task<bool> RemoveAsync(string userId, string provider);

    Task<int> CountForUserAsync(string userId);

    /// <summary>Removes every link of the user (stores without a cascading foreign key). Default: nothing.</summary>
    Task RemoveAllForUserAsync(string userId) => Task.CompletedTask;

    /// <summary>
    /// Removes the user's link for the provider in <b>one atomic step</b>: with <paramref name="keepOne"/> the user's last link stays
    /// (<see cref="IdentityUnlinkResult.Last"/>), so two concurrent unlinks cannot both succeed. The default (for a store that does not
    /// override it) counts and removes in two steps: a store that can be called concurrently should implement it atomically.
    /// </summary>
    async Task<IdentityUnlinkResult> UnlinkAsync(string userId, string provider, bool keepOne)
    {
        var links = await ListForUserAsync(userId);
        if (!links.Any(l => l.Provider == provider)) return IdentityUnlinkResult.NotLinked;
        if (keepOne && links.Count == 1) return IdentityUnlinkResult.Last;
        return await RemoveAsync(userId, provider) ? IdentityUnlinkResult.Removed : IdentityUnlinkResult.NotLinked;
    }
}

/// <summary>The outcome of <see cref="IQdIdentityStore.UnlinkAsync"/>.</summary>
public enum IdentityUnlinkResult
{
    Removed,
    NotLinked,
    /// <summary>It is the user's only link and the caller asked to keep one.</summary>
    Last,
}

/// <summary>The host's say on a sign-up (<see cref="IdentityOptions.OnSignUp"/>): refuse it, or change the new user's groups or name.</summary>
public sealed class IdentitySignUpDecision
{
    private IdentitySignUpDecision() { }

    public bool Refused { get; private init; }
    public List<string>? Groups { get; private init; }
    public string? Name { get; private init; }

    /// <summary>The sign-up is refused (<c>sign_up_refused</c>).</summary>
    public static IdentitySignUpDecision Refuse() => new() { Refused = true };

    /// <summary>The sign-up goes on; the groups and the name base replace the defaults when given.</summary>
    public static IdentitySignUpDecision Allow(IEnumerable<string>? groups = null, string? name = null) =>
        new() { Groups = groups?.ToList(), Name = name };
}

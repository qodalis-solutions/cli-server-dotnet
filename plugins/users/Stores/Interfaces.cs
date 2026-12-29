using Qodalis.Server.Plugin.Users.Models;

namespace Qodalis.Server.Plugin.Users.Stores;

/// <summary>
/// Storage interface for user records. Validation (duplicates, protections,
/// group references) is performed by the plugin before the store is called.
/// </summary>
public interface IUserStore
{
    Task<List<User>> GetUsersAsync();

    /// <summary>
    /// One page of users, oldest first: <paramref name="query"/> matches name or email substrings
    /// (case-insensitive), then <paramref name="skip"/> and <paramref name="take"/> (null: all) apply.
    /// The default loads every user with <see cref="GetUsersAsync"/> and pages in memory; stores backed
    /// by a database should implement it with a query.
    /// </summary>
    async Task<List<User>> QueryUsersAsync(string? query, int skip, int? take)
    {
        IEnumerable<User> users = await GetUsersAsync();
        if (!string.IsNullOrEmpty(query))
        {
            users = users.Where(u =>
                u.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                u.Email.Contains(query, StringComparison.OrdinalIgnoreCase));
        }
        if (skip > 0) users = users.Skip(skip);
        if (take.HasValue) users = users.Take(take.Value);
        return users.ToList();
    }

    /// <summary>
    /// Counts the users for the statistics page (<paramref name="now"/> in epoch milliseconds). The default reads every user;
    /// a database store overrides it with count queries.
    /// </summary>
    async Task<UserCounts> CountUsersAsync(long now)
    {
        var users = await GetUsersAsync();
        const long Day = 86_400_000L;
        return new UserCounts(users.Count, users.Count(u => u.Disabled), users.Count(u => u.LastLoginAt is { } t && t >= now - 7 * Day),
            users.Count(u => u.LastLoginAt == null), users.Count(u => u.CreatedAt >= now - 30 * Day), users.Count(u => u.MustChangePassword));
    }

    /// <summary>How many users are in each group (group names compared ignoring case; the key is lower-cased).</summary>
    async Task<Dictionary<string, int>> CountMembersAsync()
    {
        var counts = new Dictionary<string, int>();
        foreach (var user in await GetUsersAsync())
            foreach (var group in user.Groups.Select(g => g.ToLowerInvariant()).Distinct())
                counts[group] = counts.GetValueOrDefault(group) + 1;
        return counts;
    }

    /// <summary>Finds a user by id, or by name (case-insensitive).</summary>
    Task<User?> GetUserAsync(string idOrName);

    Task<User> CreateUserAsync(CreateUserDto data);

    /// <summary>Applies the non-null fields of <paramref name="data"/>; throws when the user does not exist.</summary>
    Task<User> UpdateUserAsync(string id, UpdateUserDto data);

    Task DeleteUserAsync(string id);
}

/// <summary>
/// Storage interface for active sessions. Sessions are keyed by the SHA-256 hash (lower-case hex)
/// of their bearer token; raw tokens are never passed to the store.
/// </summary>
public interface ISessionStore
{
    /// <summary>Persists a fully populated session (id, token, user, timestamps).</summary>
    Task<Session> CreateSessionAsync(Session session);

    Task<Session?> GetSessionAsync(string tokenHash);
    Task<Session?> GetSessionByIdAsync(string id);
    Task<List<Session>> GetActiveSessionsAsync();
    Task<List<Session>> GetUserSessionsAsync(string userId);
    Task DeleteSessionAsync(string tokenHash);
    Task DeleteSessionByIdAsync(string id);
    Task DeleteUserSessionsAsync(string userId);

    /// <summary>Sets the session's last activity to <paramref name="timestamp"/> (epoch ms).</summary>
    Task UpdateLastActivityAsync(string tokenHash, long timestamp);

    /// <summary>Deletes sessions whose last activity is before <paramref name="lastActivityBefore"/> (epoch ms).</summary>
    Task DeleteIdleSessionsAsync(long lastActivityBefore);
}

/// <summary>
/// Storage interface for user credentials.
/// </summary>
public interface ICredentialStore
{
    /// <summary>
    /// Stores the password hash for a user. <paramref name="hash"/> is the full encoded
    /// hash (<c>pbkdf2$iterations$salt$hash</c>); <paramref name="salt"/> is informational.
    /// </summary>
    Task SetPasswordAsync(string userId, string hash, string salt);
    Task<Credentials?> GetCredentialsAsync(string userId);
    Task DeleteCredentialsAsync(string userId);
}

/// <summary>
/// Storage interface for user groups. Group names are case-insensitive keys, stored as given.
/// </summary>
public interface IGroupStore
{
    Task<List<Group>> GetGroupsAsync();

    /// <summary>Finds a group by name (case-insensitive).</summary>
    Task<Group?> GetGroupAsync(string name);

    /// <summary>Creates a group; throws <see cref="InvalidOperationException"/> when the name exists.</summary>
    Task<Group> CreateGroupAsync(Group group);

    /// <summary>Applies the non-null fields of <paramref name="data"/>; throws when the group does not exist.</summary>
    Task<Group> UpdateGroupAsync(string name, UpdateGroupDto data);

    Task DeleteGroupAsync(string name);
}

/// <summary>
/// Storage interface for API tokens. Tokens are looked up by the SHA-256 hash (lower-case hex)
/// of the raw token; raw tokens are never passed to the store.
/// </summary>
public interface IApiTokenStore
{
    Task<ApiToken> CreateTokenAsync(ApiToken token);
    Task<ApiToken?> GetTokenByHashAsync(string tokenHash);
    Task<ApiToken?> GetTokenAsync(string id);

    /// <summary>Every token, or only the tokens of <paramref name="userId"/>, oldest first.</summary>
    Task<List<ApiToken>> GetTokensAsync(string? userId = null);
    Task DeleteTokenAsync(string id);
    Task DeleteUserTokensAsync(string userId);

    /// <summary>Sets the token's last use to <paramref name="lastUsedAt"/> (epoch ms).</summary>
    Task UpdateLastUsedAsync(string id, long lastUsedAt);
}

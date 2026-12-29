using System.Reflection;
using System.Text.Json;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Stores;

namespace Qodalis.Server.Plugin.Users.Services;

/// <summary>
/// What the principal cache keeps (contract 20.1): what request handlers have always received, so a cached and an uncached request look the same to host
/// code: the user with its public fields (never a password hash: credentials are another store), the effective permissions, and the session or token row
/// without its hash (the hash is the cache key; it is put back from the request's bearer token). It lives in process memory only (<c>cache.Local</c>).
/// </summary>
internal sealed class CachedPrincipal
{
    public User User { get; set; } = new();
    public List<string> Permissions { get; set; } = [];
    public Session? Session { get; set; }
    public ApiToken? ApiToken { get; set; }

    public static CachedPrincipal Of(UsersAuthContext context) => new()
    {
        User = context.User.Clone(),
        Permissions = [.. context.Permissions],
        Session = context.Session == null ? null : Strip(context.Session.Clone()),
        ApiToken = context.ApiToken == null ? null : Strip(context.ApiToken.Clone()),
    };

    private static Session Strip(Session s) { s.TokenHash = ""; return s; }

    private static ApiToken Strip(ApiToken t) { t.TokenHash = ""; return t; }

    /// <summary>The request context: what an uncached request has, the bearer token's hash put back.</summary>
    public UsersAuthContext ToContext(string hash, long now, long sessionTimeoutMs, long maxLifetimeMs, long lastActivity)
    {
        var session = Session?.Clone();
        if (session != null) { session.TokenHash = hash; session.LastActivity = lastActivity; }
        var token = ApiToken?.Clone();
        if (token != null) token.TokenHash = hash;
        return new UsersAuthContext
        {
            User = User.Clone(),
            Permissions = [.. Permissions],
            Session = session,
            SessionId = session?.Id ?? $"api-token-{token!.Id}",
            ApiToken = token,
            LoginTime = session?.LoginTime ?? token!.CreatedAt,
            LastActivity = session != null ? lastActivity : now,
            ExpiresAt = session != null ? Math.Min(lastActivity + sessionTimeoutMs, session.LoginTime + maxLifetimeMs) : token!.ExpiresAt ?? 0,
        };
    }
}

/// <summary>
/// Drops cached principals when a store of the users plugin changes an account's access, before the change is reported done (so this copy honours it at once);
/// other copies drop theirs through the plugin's <c>user:*</c>, <c>group:*</c>, <c>session:*</c> and <c>token:*</c> events. A touch (last activity, last use) changes nothing.
/// </summary>
internal class PrincipalInvalidatingProxy<T> : DispatchProxy where T : class
{
    private T _target = null!;
    private PrincipalDrops _drops = null!;

    public static T Wrap(T target, PrincipalDrops drops)
    {
        if (!drops.Enabled) return target;
        var proxy = Create<T, PrincipalInvalidatingProxy<T>>();
        var self = (PrincipalInvalidatingProxy<T>)(object)proxy;
        self._target = target;
        self._drops = drops;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        object? result;
        try
        {
            result = method!.Invoke(_target, args);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
        var name = method.Name;
        if (!PrincipalDrops.Changes(name) || result is not Task task) return result;
        if (method.ReturnType == typeof(Task)) return Then(task, name, args ?? []);
        var value = method.ReturnType.GetGenericArguments()[0];
        return typeof(PrincipalInvalidatingProxy<T>).GetMethod(nameof(ThenOf), BindingFlags.Instance | BindingFlags.NonPublic)!.MakeGenericMethod(value).Invoke(this, [task, name, args ?? []]);
    }

    private async Task Then(Task task, string name, object?[] args)
    {
        await task;
        await _drops.AfterAsync(name, args);
    }

    private async Task<R> ThenOf<R>(Task<R> task, string name, object?[] args)
    {
        var value = await task;
        await _drops.AfterAsync(name, args);
        return value;
    }
}

/// <summary>The cached principals of this copy and how a change drops them.</summary>
internal sealed class PrincipalDrops
{
    private readonly IQdCache? _cache;
    public PrincipalDrops(IQdCache? cache) => _cache = cache;

    public bool Enabled => _cache != null;

    public static string Key(string tokenHash) => $"principal:{tokenHash}";

    /// <summary>Whether a store method changes who may do what (a touch and a create of something new do not).</summary>
    public static bool Changes(string method) =>
        (method.StartsWith("Update", StringComparison.Ordinal) && method is not ("UpdateLastActivityAsync" or "UpdateLastUsedAsync"))
        || method.StartsWith("Delete", StringComparison.Ordinal) || method.StartsWith("Create", StringComparison.Ordinal) && method == "CreateGroupAsync";

    public async Task AfterAsync(string method, object?[] args)
    {
        if (_cache == null) return;
        var first = args.Length > 0 ? args[0] as string : null;
        try
        {
            switch (method)
            {
                case "DeleteSessionAsync": if (first != null) await _cache.DeleteAsync(Key(first)); break;
                case "DeleteSessionByIdAsync": if (first != null) await _cache.DeleteByTagAsync($"session:{first}"); break;
                case "DeleteTokenAsync": if (first != null) await _cache.DeleteByTagAsync($"token:{first}"); break;
                case "DeleteUserSessionsAsync" or "DeleteUserTokensAsync" or "UpdateUserAsync" or "DeleteUserAsync":
                    if (first != null) await _cache.DeleteByTagAsync($"user:{first}");
                    break;
                case "DeleteIdleSessionsAsync" or "CreateGroupAsync" or "UpdateGroupAsync" or "DeleteGroupAsync":
                    await _cache.DeleteByPrefixAsync("principal:");
                    break;
            }
        }
        catch (Exception)
        {
            // a cache that fails never fails the change; the entry expires within its seconds
        }
    }
}

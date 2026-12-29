using System.Collections.Concurrent;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Plugin.Users.Models;

namespace Qodalis.Server.Plugin.Users.Services;

public partial class AuthService
{
    /// <summary>The most <c>PrincipalCacheSeconds</c> may be: with the memory event transport another copy honours a kicked session this long.</summary>
    public const int MaxPrincipalCacheSeconds = 60;

    /// <summary>A session's last activity is written at most once per this interval (a quarter of a short idle timeout at most).</summary>
    public const long SessionActivityIntervalMs = 60_000;

    private readonly ConcurrentDictionary<string, long> _lastTouch = new();

    /// <summary>Seconds a resolved principal is kept (0 turns the cache off).</summary>
    public int PrincipalCacheSeconds => Math.Clamp(_options.PrincipalCacheSeconds, 0, MaxPrincipalCacheSeconds);

    /// <summary>
    /// Subscribes to the plugin's own events so every copy drops what an account's change touches: <c>user:*</c>, <c>session:*</c>, <c>token:*</c> by tag, <c>group:*</c>
    /// (and a user event without a user) by prefix.
    /// </summary>
    private void SubscribePrincipalInvalidation()
    {
        var cache = _principals;
        if (cache == null) return;
        static string? Id(IReadOnlyDictionary<string, object?> d, string key) => d.TryGetValue(key, out var v) ? v?.ToString() : null;
        static IEnumerable<string> One(string prefix, IReadOnlyDictionary<string, object?> d, string key) => Id(d, key) is { Length: > 0 } id ? [$"{prefix}:{id}"] : [];
        cache.InvalidateOn("user:*", e => One("user", e.Data, "userId"), "Forgets cached sign-ins");
        cache.InvalidateOn("session:*", e => One("session", e.Data, "sessionId").Concat(One("user", e.Data, "userId")), "Forgets cached sign-ins");
        cache.InvalidateOn("token:*", e => One("token", e.Data, "tokenId").Concat(One("user", e.Data, "userId")), "Forgets cached sign-ins");
        cache.InvalidatePrefixOn("group:*", _ => ["principal:"], "Forgets cached sign-ins");
        cache.InvalidatePrefixOn("user:*", e => Id(e.Data, "userId") is { Length: > 0 } ? [] : ["principal:"], "Forgets cached sign-ins");
    }

    /// <summary>A principal from the cache, or made by <paramref name="resolve"/> and kept for <see cref="PrincipalCacheSeconds"/>.</summary>
    private async Task<UsersAuthContext> ThroughPrincipalCacheAsync(string hash, Func<Task<UsersAuthContext>> resolve)
    {
        var cache = _principals;
        var seconds = PrincipalCacheSeconds;
        if (cache == null || seconds <= 0) return await resolve();
        UsersAuthContext? fresh = null;
        var cached = await cache.GetOrCreateAsync(PrincipalDrops.Key(hash), async () =>
        {
            fresh = await resolve();
            return CachedPrincipal.Of(fresh);
        }, new QdCacheOptions
        {
            Ttl = seconds,
            TagsFrom = v => v is CachedPrincipal p
                ? [$"user:{p.User.Id}", .. (p.Session != null ? [$"session:{p.Session.Id}"] : Array.Empty<string>()), .. (p.ApiToken != null ? [$"token:{p.ApiToken.Id}"] : Array.Empty<string>())]
                : [],
        });
        if (fresh != null) return fresh;

        var now = Now();
        if (cached.Session is { } session)
        {
            var key = "s:" + session.Id;
            var last = Math.Max(session.LastActivity, _lastTouch.GetValueOrDefault(key));
            // The idle and absolute limits are checked on every request with the live settings
            if (now - last > SessionTimeoutMs || now - session.LoginTime > MaxSessionLifetimeMs)
            {
                await cache.DeleteAsync(PrincipalDrops.Key(hash));
                return await resolve();
            }
            var interval = Math.Min(SessionActivityIntervalMs, SessionTimeoutMs / 4);
            if (now - last >= interval)
            {
                Remember(key, now);
                await _sessionStore.UpdateLastActivityAsync(hash, now);
                last = now;
            }
            return cached.ToContext(hash, now, SessionTimeoutMs, MaxSessionLifetimeMs, last);
        }
        if (cached.ApiToken is { } token)
        {
            if (token.IsExpired(now))
            {
                await cache.DeleteAsync(PrincipalDrops.Key(hash));
                return await resolve();
            }
            var key = "t:" + token.Id;
            var last = Math.Max(token.LastUsedAt ?? 0, _lastTouch.GetValueOrDefault(key));
            if (now - last >= ApiTokenLastUsedIntervalMs)
            {
                Remember(key, now);
                await _apiTokens.UpdateLastUsedAsync(token.Id, now);
            }
        }
        return cached.ToContext(hash, now, SessionTimeoutMs, MaxSessionLifetimeMs, now);
    }

    private void Remember(string key, long at)
    {
        if (_lastTouch.Count > 10_000) _lastTouch.Clear();
        _lastTouch[key] = at;
    }
}

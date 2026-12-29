using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Plugin.Users;
using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Services;
using Qodalis.Server.Plugin.Users.Stores;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Plugin.Identity;

/// <summary>An error with an HTTP status and a code: <c>{ "error": message, "code": code }</c>.</summary>
public sealed class IdentityApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>One provider as the API lists it.</summary>
public sealed record IdentityProviderView(string Id, string Title, string Icon);

/// <summary>One link as the API lists it (<c>id</c> is the provider id).</summary>
public sealed record IdentityLinkView(string Id, string Title, string Icon, string Provider, string? Login, string? Email, long CreatedAt, long LastUsedAt);

/// <summary><c>GET /providers</c>.</summary>
public sealed record IdentityPublicInfo(IReadOnlyList<IdentityProviderView> Providers, bool SignUp, bool Password);

/// <summary><c>GET /links</c> and <c>GET /users/{id}/links</c>.</summary>
public sealed record IdentityLinksView(IReadOnlyList<IdentityLinkView> Links, IReadOnlyList<IdentityProviderView> Providers, bool HasPassword);

/// <summary>The redirect of <c>/start</c>: the provider's authorize URL and the attempt cookie.</summary>
public sealed record IdentityStartResult(string Location, string SetCookie);

/// <summary>The redirect of <c>/callback</c> and the header that clears the cookie.</summary>
public sealed record IdentityCallbackResult(string Location, string ClearCookie);

/// <summary>The sign-in flow: attempts, callbacks, accounts, links.</summary>
public sealed class IdentityService
{
    public const string Prefix = IdentityCookie.Path;
    /// <summary>Lifetime of a link intent.</summary>
    public const int IntentTtlSeconds = 120;
    /// <summary><c>/start</c> and <c>/callback</c>: attempts per client address per minute.</summary>
    public const int FlowRateLimit = 30;
    /// <summary><c>/link-intents</c>: per user per minute.</summary>
    public const int IntentRateLimit = 10;

    private readonly AuthService _auth;
    private readonly UsersService _users;
    private readonly IUserStore _userStore;
    private readonly UsersModuleOptions _usersOptions;
    private readonly IpRateLimiter _ip;
    private readonly IQdIdentityStore _store;
    private readonly IdentityOptions _options;
    private readonly Func<IdentitySettings> _settings;
    private readonly ILogger<IdentityService> _logger;
    private readonly TimeProvider _time;
    private readonly List<IQdIdentityProvider> _providers = [];
    private readonly byte[] _key;
    private readonly IdentityRateLimiter _flowLimiter = new(FlowRateLimit);
    private readonly IdentityRateLimiter _intentLimiter = new(IntentRateLimit);
    private readonly IdentityRateLimiter _confirmLimiter = new(IntentRateLimit);
    private readonly List<string> _allowedOrigins;
    private readonly string? _publicUrl;
    // The health list (contract 37): one entry per sign-in provider, identity:<provider id>, unknown until its first profile read
    private readonly Qodalis.Server.Abstractions.Health.IQdServiceHealth? _health;
    private readonly ConcurrentDictionary<string, Qodalis.Server.Abstractions.Health.QdPluginHealthHandle> _healthHandles = new();

    public IdentityService(AuthService auth, UsersService users, IUserStore userStore, UsersModuleOptions usersOptions, IpRateLimiter ip,
        IQdIdentityStore store, IdentityOptions options, IdentitySettingsSource settings, IEnumerable<IQdIdentityProvider> providers,
        ILogger<IdentityService> logger, TimeProvider? time = null, Qodalis.Server.Abstractions.Health.IQdServiceHealth? health = null)
    {
        _health = health;
        _auth = auth;
        _users = users;
        _userStore = userStore;
        _usersOptions = usersOptions;
        _ip = ip;
        _store = store;
        _options = options;
        _settings = settings.Read;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _key = options.Secret is { Length: > 0 } secret ? IdentityCookie.DeriveKey(secret) : IdentityCookie.DeriveKey(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        _allowedOrigins = IdentityReturnTo.NormalizeOrigins(options.AllowedReturnOrigins);
        if (options.PublicUrl != null)
        {
            if (IdentityReturnTo.OriginOf(options.PublicUrl) == null) throw new InvalidOperationException("[identity] publicUrl must be an http(s) URL");
            _publicUrl = options.PublicUrl.TrimEnd('/');
        }
        foreach (var provider in providers) AddProvider(provider);
    }

    private long Now() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>False when the users plugin is in guard-only or external-auth mode: the host owns sign-in, so the routes answer 404.</summary>
    public bool Active => !_usersOptions.GuardOnly && !_usersOptions.UsesExternalAuth;

    // ------------------------------------------------------------ providers

    /// <summary>Checks a provider's id and title (called at registration and by the service).</summary>
    public static void ValidateProvider(IQdIdentityProvider provider)
    {
        if (provider == null || !IdentityProviders.IsValidId(provider.Id))
            throw new InvalidOperationException($"[identity] invalid provider id: {provider?.Id} (use ^[a-z][a-z0-9-]{{1,31}}$)");
        if (string.IsNullOrWhiteSpace(provider.Title)) throw new InvalidOperationException($"[identity] provider {provider.Id} needs a title");
    }

    private void AddProvider(IQdIdentityProvider provider)
    {
        ValidateProvider(provider);
        if (_providers.Any(p => p.Id == provider.Id)) throw new InvalidOperationException($"[identity] provider already registered: {provider.Id}");
        _providers.Add(provider);
        if (_health != null)
            _healthHandles[provider.Id] = Qodalis.Server.Abstractions.Health.QdPluginHealth.Register(_health, $"identity:{provider.Id}", $"Sign-in: {provider.Title}", $"{provider.Title} sign-in");
    }

    /// <summary>Takes the providers out of the health list (the plugin stops).</summary>
    public void ClearHealth()
    {
        foreach (var handle in _healthHandles.Values) handle.Unregister();
        _healthHandles.Clear();
    }

    /// <summary>Every registered provider, in registration order.</summary>
    public IReadOnlyList<IQdIdentityProvider> Registered() => [.. _providers];

    /// <summary>Configured and enabled.</summary>
    public static bool IsUsable(IQdIdentityProvider provider) => provider.Configured() && provider.Enabled();

    /// <summary>The usable provider with this id.</summary>
    public IQdIdentityProvider? Usable(string? id) => id == null ? null : _providers.FirstOrDefault(p => p.Id == id && IsUsable(p));

    private static IdentityProviderView View(IQdIdentityProvider p) =>
        new(p.Id, p.Title, p.Icon != null && IdentityProviders.KnownIcons.Contains(p.Icon) ? p.Icon : "key");

    /// <summary><c>GET /providers</c>.</summary>
    public IdentityPublicInfo PublicInfo()
    {
        var settings = _settings();
        return new IdentityPublicInfo([.. _providers.Where(IsUsable).Select(View)], settings.SignUp && !_auth.Options.UsersReadOnly, settings.PasswordSignIn);
    }

    /// <summary>The settings now in force.</summary>
    public IdentitySettings Settings => _settings();

    // -------------------------------------------------------------- intents

    /// <summary>
    /// A sealed intent for a link flow of <paramref name="userId"/> (valid 120 seconds, nothing kept in memory, not single use: only a session of
    /// that user can confirm the link it leads to); 429 over 10 a minute per user.
    /// </summary>
    public (string Intent, int ExpiresIn) CreateIntent(string userId, string providerId)
    {
        if (!_intentLimiter.TryAcquire(userId, Now())) throw new IdentityApiException(429, "rate_limited", "too many requests, try again later");
        var intent = IdentityCookie.SealObject(_key, IdentityCookie.IntentAad, ("userId", userId), ("provider", providerId), ("exp", Now() + IntentTtlSeconds * 1000L));
        return (intent, IntentTtlSeconds);
    }

    /// <summary>The user id of a sealed intent for <paramref name="providerId"/>; null when it does not open, is expired or is for another provider.</summary>
    private string? OpenIntent(string? intent, string providerId)
    {
        if (IdentityCookie.OpenObject(_key, IdentityCookie.IntentAad, intent) is not { } o) return null;
        if (!o.TryGetProperty("userId", out var u) || u.ValueKind != System.Text.Json.JsonValueKind.String || u.GetString() is not { Length: > 0 } userId) return null;
        if (!o.TryGetProperty("provider", out var p) || p.ValueKind != System.Text.Json.JsonValueKind.String || p.GetString() != providerId) return null;
        if (!o.TryGetProperty("exp", out var e) || !e.TryGetInt64(out var exp) || exp <= Now()) return null;
        return userId;
    }

    /// <summary>The users plugin reported a user deleted: their links go too (stores without a cascading key keep none).</summary>
    public Task OnUserDeletedAsync(string userId) => _store.RemoveAllForUserAsync(userId);

    /// <summary>The header that clears the attempt cookie, Secure on https; never throws.</summary>
    public string ClearCookieHeader(HttpContext http)
    {
        try { return IdentityCookie.ClearHeader(IsSecure(http) || http.Request.IsHttps); }
        catch (Exception) { return IdentityCookie.ClearHeader(http.Request.IsHttps); }
    }

    /// <summary>Forgets old rate-limit entries.</summary>
    public void Sweep()
    {
        var now = Now();
        _flowLimiter.Sweep(now);
        _intentLimiter.Sweep(now);
        _confirmLimiter.Sweep(now);
    }

    // ---------------------------------------------------------------- start

    private static string? ForwardedEntry(string? header, int hops)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var entries = header.Split(',').Select(e => e.Trim()).ToArray();
        var entry = entries[Math.Max(0, entries.Length - Math.Max(1, hops))];
        return entry.Length > 0 ? entry : null;
    }

    /// <summary>The request's origin without a default port (<c>https://host</c>, not <c>https://host:443</c>), by the users plugin's trusted-proxy rules.</summary>
    private string? RequestOrigin(HttpContext http)
    {
        var request = http.Request;
        var scheme = request.Scheme;
        var host = request.Host.HasValue ? request.Host.Value : null;
        if (_usersOptions.TrustProxy)
        {
            var hops = _usersOptions.TrustedProxyHops;
            scheme = ForwardedEntry(string.Join(",", request.Headers["X-Forwarded-Proto"].ToArray()), hops) ?? scheme;
            host = ForwardedEntry(string.Join(",", request.Headers["X-Forwarded-Host"].ToArray()), hops) ?? host;
        }
        return string.IsNullOrEmpty(host) ? null : IdentityReturnTo.OriginOf($"{scheme}://{host}");
    }

    private string Origin(HttpContext http) =>
        (_publicUrl ?? RequestOrigin(http))
        ?? throw new IdentityApiException(400, "invalid_host", "the server address cannot be determined: set publicUrl");

    private bool IsSecure(HttpContext http) =>
        (RequestOrigin(http) ?? "").StartsWith("https:", StringComparison.Ordinal) || (_publicUrl?.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ?? false);

    private string RedirectUri(HttpContext http, string provider) => $"{Origin(http)}{Prefix}/{provider}/callback";

    /// <summary><c>GET /{provider}/start</c>: the provider's authorize URL and the cookie of the attempt.</summary>
    public async Task<IdentityStartResult> StartAsync(HttpContext http, string providerId)
    {
        if (!_flowLimiter.TryAcquire(_ip.ClientIp(http), Now())) throw new IdentityApiException(429, "rate_limited", "too many requests, try again later");
        var provider = Usable(providerId) ?? throw new IdentityApiException(404, "unknown_provider", "unknown provider");
        var query = http.Request.Query;
        var mode = "signin";
        if (query.TryGetValue("mode", out var modeIn))
        {
            if (modeIn.Count != 1 || modeIn[0] is not ("signin" or "link")) throw new IdentityApiException(400, "invalid_mode", "mode must be signin or link");
            mode = modeIn[0]!;
        }
        string? returnTo = IdentityReturnTo.Default;
        if (query.TryGetValue("returnTo", out var returnIn))
            returnTo = returnIn.Count == 1 ? IdentityReturnTo.Validate(returnIn[0], _allowedOrigins) : null;
        if (returnTo == null) throw new IdentityApiException(400, "invalid_return", "returnTo must be a path of this server or an allowed address");
        string? userId = null;
        if (mode == "link")
        {
            userId = OpenIntent(query.TryGetValue("intent", out var intent) && intent.Count == 1 ? intent[0] : null, providerId);
            if (userId == null) throw new IdentityApiException(400, "invalid_intent", "the link intent is missing, expired or already used");
        }
        var state = IdentityCookie.RandomToken();
        var verifier = IdentityCookie.RandomToken();
        var redirectUri = RedirectUri(http, providerId);
        string location;
        try
        {
            location = await provider.AuthorizeUrlAsync(new IdentityAuthorizeContext(redirectUri, state, IdentityCookie.PkceChallenge(verifier)));
        }
        catch (Exception ex)
        {
            _logger.LogError("[identity] {Provider}: building the authorize URL failed: {Message}", providerId, ex.Message);
            throw new IdentityApiException(502, "provider_error", "the provider could not be reached");
        }
        var attempt = new IdentityAttempt(state, verifier, providerId, returnTo, mode, userId, Now() + IdentityCookie.MaxAgeSeconds * 1000L);
        return new IdentityStartResult(location, IdentityCookie.SetHeader(IdentityCookie.Seal(_key, attempt), IsSecure(http)));
    }

    // ------------------------------------------------------------- callback

    private IdentityAttempt? ReadAttempt(HttpContext http)
    {
        var attempt = IdentityCookie.Open(_key, IdentityCookie.Read(http.Request.Headers.Cookie.ToString(), IdentityCookie.Name));
        return attempt != null && attempt.Exp > Now() ? attempt : null;
    }

    private static Dictionary<string, string> FirstValues(IQueryCollection query)
    {
        var map = new Dictionary<string, string>();
        foreach (var (key, values) in query)
            if (values.Count > 0 && values[0] is { } first) map[key] = first;
        return map;
    }

    /// <summary><c>GET /{provider}/callback</c>: always a redirect and always clears the cookie.</summary>
    public async Task<IdentityCallbackResult> CallbackAsync(HttpContext http, string providerId)
    {
        var clearCookie = ClearCookieHeader(http);
        var attempt = ReadAttempt(http);
        var returnTo = (attempt != null ? IdentityReturnTo.Validate(attempt.ReturnTo, _allowedOrigins) : null) ?? IdentityReturnTo.Default;
        var providerParam = IdentityProviders.IsValidId(providerId) ? providerId : null;

        async Task<IdentityCallbackResult> Failed(string code, User? user = null, IdentityProfile? profile = null)
        {
            await AuditAsync(http, "identity.failed", providerId, user, Props(("code", code), ("login", profile?.Login)), user?.Name ?? profile?.Login ?? "", code);
            var parameters = new List<(string, string)> { ("identityError", code) };
            if (providerParam != null) parameters.Add(("provider", providerParam));
            return new IdentityCallbackResult(IdentityReturnTo.WithQuery(returnTo, [.. parameters]), clearCookie);
        }

        try
        {
            if (!_flowLimiter.TryAcquire(_ip.ClientIp(http), Now())) return await Failed(IdentityErrorCodes.RateLimited);
            var provider = Usable(providerId);
            var query = FirstValues(http.Request.Query);
            if (attempt == null || provider == null || attempt.Provider != providerId || !IdentityCookie.SafeEqual(attempt.State, query.GetValueOrDefault("state") ?? ""))
                return await Failed(IdentityErrorCodes.InvalidState);
            if (query.GetValueOrDefault("error") is { Length: > 0 } error)
                return await Failed(error == "access_denied" ? IdentityErrorCodes.AccessDenied : IdentityErrorCodes.ProviderError);

            IdentityProfile profile;
            try
            {
                profile = NormalizeProfile(await provider.ProfileAsync(new IdentityProfileContext(RedirectUri(http, providerId), query, attempt.Verifier), http.RequestAborted));
                if (_healthHandles.TryGetValue(providerId, out var answered)) answered.Ok();
            }
            catch (IdentityProviderException ex) when (IdentityErrorCodes.All.Contains(ex.Code))
            {
                // A refusal about the person (a code they cannot use) says the provider answered; provider_error is the provider failing
                if (_healthHandles.TryGetValue(providerId, out var handle))
                {
                    if (ex.Code == IdentityErrorCodes.ProviderError) handle.Failing(ex.Message);
                    else handle.Ok();
                }
                return await Failed(ex.Code);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_healthHandles.TryGetValue(providerId, out var handle)) handle.Failing(ex.Message);
                _logger.LogError("[identity] {Provider}: the profile could not be read: {Message}", providerId, ex.Message);
                return await Failed(IdentityErrorCodes.ProviderError);
            }

            return attempt.Mode == "link"
                ? await FinishLinkAsync(http, provider, profile, attempt, returnTo, clearCookie, Failed)
                : await FinishSignInAsync(http, provider, profile, returnTo, clearCookie, Failed);
        }
        catch (Exception ex)
        {
            _logger.LogError("[identity] {Provider}: the callback failed: {Message}: {Failure}", providerId, ex.Message, QdLogSafe.Failure(ex));
            try { return await Failed(IdentityErrorCodes.ProviderError); }
            catch (Exception) { return new IdentityCallbackResult(IdentityReturnTo.WithQuery(returnTo, ("identityError", IdentityErrorCodes.ProviderError)), clearCookie); }
        }
    }

    private async Task<IdentityCallbackResult> FinishLinkAsync(HttpContext http, IQdIdentityProvider provider, IdentityProfile profile, IdentityAttempt attempt,
        string returnTo, string clearCookie, Func<string, User?, IdentityProfile?, Task<IdentityCallbackResult>> failed)
    {
        var user = attempt.UserId != null ? await GetUserAsync(attempt.UserId) : null;
        if (user == null) return await failed(IdentityErrorCodes.InvalidState, null, profile);
        if (user.Disabled) return await failed(IdentityErrorCodes.AccountDisabled, user, profile);
        if (await LinkConflictAsync(user.Id, provider.Id, profile.Subject) is { } conflict) return await failed(conflict, user, profile);
        // The callback never writes a link (a browser can be sent here by anyone): the signed-in Console confirms it with this code
        var code = IdentityCookie.SealObject(_key, IdentityCookie.LinkCodeAad, ("userId", user.Id), ("provider", provider.Id), ("subject", profile.Subject),
            ("login", profile.Login), ("email", profile.Email), ("exp", Now() + IntentTtlSeconds * 1000L));
        return new IdentityCallbackResult(IdentityReturnTo.WithQuery(returnTo, ("identity", "confirm"), ("provider", provider.Id), ("code", code)), clearCookie);
    }

    /// <summary>The refusal code of linking <paramref name="subject"/> to <paramref name="userId"/>, or null when it may be linked (or refreshed).</summary>
    private async Task<string?> LinkConflictAsync(string userId, string provider, string subject)
    {
        var existing = await _store.FindAsync(provider, subject);
        if (existing != null && existing.UserId != userId && await GetUserAsync(existing.UserId) == null)
        {
            // The link belongs to a user that no longer exists (the store did not cascade): drop it and go on
            await _store.RemoveAllForUserAsync(existing.UserId);
            existing = null;
        }
        if (existing != null && existing.UserId != userId) return IdentityErrorCodes.AlreadyLinked;
        var own = (await _store.ListForUserAsync(userId)).FirstOrDefault(l => l.Provider == provider);
        return own != null && own.Subject != subject ? IdentityErrorCodes.ProviderAlreadyLinked : null;
    }

    /// <summary><c>POST /links/confirm</c>: adds the link a callback in link mode sealed into <paramref name="code"/> (the caller must be the user it names).</summary>
    public async Task<IdentityLinkView> ConfirmLinkAsync(HttpContext http, string callerUserId, string callerName, string? code)
    {
        if (!_confirmLimiter.TryAcquire(callerUserId, Now())) throw new IdentityApiException(429, "rate_limited", "too many requests, try again later");
        const string invalid = "the link confirmation is missing, expired or invalid";
        if (IdentityCookie.OpenObject(_key, IdentityCookie.LinkCodeAad, code) is not { } o) throw new IdentityApiException(400, "invalid_code", invalid);
        string? Str(string name) => o.TryGetProperty(name, out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String && p.GetString() is { Length: > 0 } v ? v : null;
        if (!o.TryGetProperty("exp", out var e) || !e.TryGetInt64(out var exp) || exp <= Now() || Str("userId") is not { } userId || Str("provider") is not { } providerId || Str("subject") is not { } subject)
            throw new IdentityApiException(400, "invalid_code", invalid);
        if (userId != callerUserId) throw new IdentityApiException(403, "forbidden", "this link was started by another account");
        var title = _providers.FirstOrDefault(p => p.Id == providerId)?.Title ?? providerId;
        var profile = new IdentityProfile { Subject = subject, Login = Str("login"), Email = Str("email") };
        if (await LinkConflictAsync(userId, providerId, subject) is { } conflict)
        {
            throw conflict == IdentityErrorCodes.AlreadyLinked
                ? new IdentityApiException(409, conflict, $"this {title} account is already linked to another user")
                : new IdentityApiException(409, conflict, $"this account already has a {title} account linked: unlink it first");
        }
        var own = (await _store.ListForUserAsync(userId)).FirstOrDefault(l => l.Provider == providerId);
        if (own != null)
        {
            await _store.TouchAsync(own.Id, profile.Login, profile.Email, Now());
        }
        else
        {
            try { await AddLinkAsync(userId, providerId, profile); }
            catch (IdentityLinkConflictException) { throw new IdentityApiException(409, IdentityErrorCodes.AlreadyLinked, $"this {title} account is already linked to another user"); }
        }
        var user = await GetUserAsync(userId);
        await AuditAsync(http, "identity.link", providerId, user, Props(("login", profile.Login)), user?.Name ?? callerName);
        var stored = (await _store.FindAsync(providerId, subject))!;
        var provider = _providers.FirstOrDefault(p => p.Id == providerId);
        var view = provider != null ? View(provider) : new IdentityProviderView(providerId, providerId, "key");
        return new IdentityLinkView(view.Id, view.Title, view.Icon, providerId, stored.Login, stored.Email, stored.CreatedAt, stored.LastUsedAt);
    }

    private async Task<IdentityCallbackResult> FinishSignInAsync(HttpContext http, IQdIdentityProvider provider, IdentityProfile profile,
        string returnTo, string clearCookie, Func<string, User?, IdentityProfile?, Task<IdentityCallbackResult>> failed)
    {
        var settings = _settings();
        User? user = null;
        var link = await _store.FindAsync(provider.Id, profile.Subject);
        if (link != null)
        {
            user = await GetUserAsync(link.UserId);
            if (user == null)
            {
                // The user was deleted and the store did not cascade
                await _store.RemoveAllForUserAsync(link.UserId);
                link = null;
            }
        }
        if (user == null && settings.LinkByEmail && profile.Email != null)
        {
            var same = (await _userStore.GetUsersAsync()).Where(u => string.Equals(u.Email, profile.Email, StringComparison.OrdinalIgnoreCase)).ToList();
            if (same.Count == 1)
            {
                user = same[0];
                if (!user.Disabled && !(await _store.ListForUserAsync(user.Id)).Any(l => l.Provider == provider.Id))
                {
                    try { link = await AddLinkAsync(user.Id, provider.Id, profile); }
                    catch (IdentityLinkConflictException) { }
                }
                else if (!user.Disabled)
                {
                    // The account has another account of this provider linked: not this person's
                    return await failed(IdentityErrorCodes.ProviderAlreadyLinked, user, profile);
                }
            }
        }
        if (user == null)
        {
            var (created, refusal) = await SignUpAsync(provider, profile, settings);
            if (refusal != null) return await failed(refusal, null, profile);
            user = created!;
            link = await _store.FindAsync(provider.Id, profile.Subject);
            await AuditAsync(http, "identity.signUp", provider.Id, user, Props(("login", profile.Login)));
        }
        if (user.Disabled) return await failed(IdentityErrorCodes.AccountDisabled, user, profile);
        if (link != null) await _store.TouchAsync(link.Id, profile.Login, profile.Email, Now());
        var metadata = new SessionMetadata
        {
            RemoteAddress = _ip.ClientIp(http),
            UserAgent = UsersValidation.Sanitize(http.Request.Headers.UserAgent.FirstOrDefault(), 512),
        };
        var result = await _auth.CreateSessionForAsync(user.Id, metadata, $"Login with {provider.Title}");
        await AuditAsync(http, "identity.signIn", provider.Id, user, Props(("login", profile.Login)));
        return new IdentityCallbackResult(IdentityReturnTo.WithToken(returnTo, result.Token), clearCookie);
    }

    private async Task<User?> GetUserAsync(string id)
    {
        var user = await _userStore.GetUserAsync(id);
        return user != null && user.Id == id ? user : null;
    }

    private Task<IdentityLink> AddLinkAsync(string userId, string provider, IdentityProfile profile)
    {
        var now = Now();
        return _store.AddAsync(new IdentityLink
        {
            Id = Guid.NewGuid().ToString(),
            UserId = userId,
            Provider = provider,
            Subject = profile.Subject,
            Login = profile.Login,
            Email = profile.Email,
            CreatedAt = now,
            LastUsedAt = now,
        });
    }

    /// <summary>A new user and its link, or the code of the refusal.</summary>
    private async Task<(User? User, string? Refusal)> SignUpAsync(IQdIdentityProvider provider, IdentityProfile profile, IdentitySettings settings)
    {
        if (!settings.SignUp || _auth.Options.UsersReadOnly) return (null, IdentityErrorCodes.SignUpDisabled);
        if (settings.AllowedEmailDomains.Count > 0)
        {
            var domain = profile.Email?.Split('@').ElementAtOrDefault(1);
            if (string.IsNullOrEmpty(domain) || !settings.AllowedEmailDomains.Contains(domain)) return (null, IdentityErrorCodes.DomainNotAllowed);
        }
        var decision = _options.SignUpHook != null ? await _options.SignUpHook(profile, provider.Id) : null;
        if (decision is { Refused: true }) return (null, IdentityErrorCodes.SignUpRefused);
        var all = await _userStore.GetUsersAsync();
        var taken = new HashSet<string>(all.SelectMany(u => new[] { u.Name.ToLowerInvariant(), u.Email.ToLowerInvariant() }));
        // A verified email another account already has is not used (the account is not linked by email)
        var email = profile.Email != null && !taken.Contains(profile.Email) && IsValidEmail(profile.Email) ? profile.Email : null;
        var caller = new UsersAuthContext
        {
            User = new User { Id = $"identity:{provider.Id}", Name = $"identity:{provider.Id}", Groups = [Group.AdminGroup] },
            Permissions = ["*"],
            SessionId = $"identity:{provider.Id}",
        };
        var groups = decision?.Groups ?? [.. settings.SignUpGroups];
        var data = new Dictionary<string, object>();
        if (profile.AvatarUrl != null) data["avatarUrl"] = profile.AvatarUrl;
        var displayName = profile.Name ?? profile.Login;
        if (displayName != null) data["displayName"] = displayName;
        for (var tries = 0; tries < 50; tries++)
        {
            var name = IdentityNames.Choose(decision?.Name, profile.Login, profile.Email, provider.Id, taken);
            if (name == null) break;
            User user;
            try
            {
                user = await _users.CreateUserAsync(new CreateUserDto { Name = name, Email = email ?? IdentityNames.Placeholder(name, provider.Id), Groups = groups.Count > 0 ? groups : null, Data = data.Count > 0 ? data : null }, caller);
            }
            catch (UsersApiException ex) when (ex.StatusCode == 409)
            {
                taken.Add(name.ToLowerInvariant());
                continue;
            }
            try
            {
                await AddLinkAsync(user.Id, provider.Id, profile);
            }
            catch
            {
                // Through the users plugin's own delete (audit entry and event); the store as a last resort
                try { await _users.DeleteUserAsync(user.Id, caller); }
                catch { try { await _userStore.DeleteUserAsync(user.Id); } catch { /* best effort */ } }
                throw;
            }
            return (user, null);
        }
        throw new InvalidOperationException("no free user name for the new account");
    }

    private static bool IsValidEmail(string email)
    {
        try { UsersValidation.Email(email); return true; }
        catch (UsersApiException) { return false; }
    }

    // ---------------------------------------------------------------- links

    /// <summary>The links of a user and the usable providers (<c>GET /links</c>).</summary>
    public async Task<IdentityLinksView> LinksViewAsync(string userId)
    {
        var links = await _store.ListForUserAsync(userId);
        return new IdentityLinksView(
            [.. links.Select(l =>
            {
                var provider = _providers.FirstOrDefault(p => p.Id == l.Provider);
                var view = provider != null ? View(provider) : new IdentityProviderView(l.Provider, l.Provider, "key");
                return new IdentityLinkView(view.Id, view.Title, view.Icon, l.Provider, l.Login, l.Email, l.CreatedAt, l.LastUsedAt);
            })],
            [.. _providers.Where(IsUsable).Select(View)],
            await _auth.HasPasswordAsync(userId));
    }

    /// <summary>
    /// Removes a user's link. Their own last way to sign in cannot go (409 <c>last_sign_in_method</c>; the check and the delete are one atomic
    /// step of the store); an administrator removing it (<paramref name="enforceLastMethod"/> false) may.
    /// </summary>
    public async Task UnlinkAsync(string userId, string provider, string actorName, string? actorId, bool enforceLastMethod, string? ip = null)
    {
        var keepOne = enforceLastMethod && !await _auth.HasPasswordAsync(userId);
        switch (await _store.UnlinkAsync(userId, provider, keepOne))
        {
            case IdentityUnlinkResult.NotLinked:
                throw new IdentityApiException(404, "not_linked", "this account is not linked to that provider");
            case IdentityUnlinkResult.Last:
                throw new IdentityApiException(409, "last_sign_in_method", "this is the only way to sign in to this account: set a password or link another provider first");
        }
        var user = await GetUserAsync(userId);
        await _auth.AuditAsync("identity.unlink", user?.Name ?? userId, $"Unlinked {provider}", actorName, new AuditMetadata { RemoteAddress = ip },
            userId, actorId, properties: new Dictionary<string, object?> { ["provider"] = provider });
    }

    /// <summary>403 (the users routes' text) unless the caller's permissions cover the target's: the rule for changing another user.</summary>
    public async Task EnsureCanActOnAsync(string callerUserId, IReadOnlyList<string> callerPermissions, User target)
    {
        if (callerUserId == target.Id) return;
        var targetPermissions = await _auth.GetEffectivePermissionsAsync(target);
        if (!PermissionMatcher.Covers(callerPermissions, targetPermissions)) throw new IdentityApiException(403, "forbidden", UsersService.InsufficientPrivilegesMessage);
    }

    /// <summary>Whether the server protects commands with a users sign-in (no caller then means no sign-in; unprotected, the operator may do everything).</summary>
    public bool ServerProtected => _usersOptions.ProtectServer;

    /// <summary>Whether the user's group is the operator's (the password form stays open to them).</summary>
    public static bool IsOperator(User user) => user.IsInGroup(Group.AdminGroup);

    public Task<User?> FindUserAsync(string idOrName) => _userStore.GetUserAsync(idOrName)!;

    public Task<bool> HasPasswordAsync(string userId) => _auth.HasPasswordAsync(userId);

    private static Dictionary<string, object?> Props(params (string Key, string? Value)[] values)
    {
        var map = new Dictionary<string, object?>();
        foreach (var (key, value) in values) if (value != null) map[key] = value;
        return map;
    }

    private async Task AuditAsync(HttpContext http, string @event, string provider, User? user, Dictionary<string, object?>? properties = null, string? username = null, string? code = null)
    {
        try
        {
            var props = new Dictionary<string, object?> { ["provider"] = provider };
            if (properties != null) foreach (var (k, v) in properties) props[k] = v;
            await _auth.AuditAsync(@event, username ?? user?.Name ?? "", code, null, new AuditMetadata { RemoteAddress = _ip.ClientIp(http) }, user?.Id, properties: props);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[identity] audit failed: {Message}", ex.Message);
        }
    }

    /// <summary>The profile as the flow stores it: trimmed, the email lower-cased, an avatar only over https; throws without a subject.</summary>
    internal static IdentityProfile NormalizeProfile(IdentityProfile raw)
    {
        var subject = raw?.Subject?.Trim() ?? "";
        if (subject.Length == 0 || subject.Length > 255) throw new InvalidOperationException("the provider returned no usable subject");
        static string? Text(string? value, int max = 255) => value != null && value.Trim() is { Length: > 0 } t ? (t.Length > max ? t[..max] : t) : null;
        var avatar = Text(raw!.AvatarUrl, 1024);
        return new IdentityProfile
        {
            Subject = subject,
            Login = Text(raw.Login),
            Email = Text(raw.Email, 254)?.ToLowerInvariant(),
            Name = Text(raw.Name),
            AvatarUrl = avatar != null && avatar.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? avatar : null,
        };
    }

    public static string BaseName(string value) => IdentityNames.BaseName(value);
}

/// <summary>Where the identity service reads its live settings (the <c>identity</c> config provider).</summary>
public sealed class IdentitySettingsSource(QdStoredConfigProvider provider)
{
    public QdStoredConfigProvider Provider { get; } = provider;
    public IdentitySettings Read() => IdentitySettings.Read(Provider);
}

/// <summary>A sliding-window limiter by key (attempts per minute); tracks at most <see cref="MaxKeys"/> keys.</summary>
public sealed class IdentityRateLimiter(int limit, long windowMs = 60_000)
{
    public const int MaxKeys = 10_000;

    private sealed class Bucket
    {
        public readonly Queue<long> Hits = new();
        public bool Dead;
    }

    private readonly ConcurrentDictionary<string, Bucket> _hits = new();

    public bool TryAcquire(string key, long now)
    {
        if (_hits.Count >= MaxKeys && !_hits.ContainsKey(key))
        {
            Sweep(now);
            // Still full of live keys: make room by dropping one, so a flood of new keys cannot grow the table
            if (_hits.Count >= MaxKeys) Evict();
        }
        while (true)
        {
            var bucket = _hits.GetOrAdd(key, _ => new Bucket());
            lock (bucket)
            {
                // A sweep removed this bucket between the lookup and the lock: take the new one
                if (bucket.Dead) continue;
                while (bucket.Hits.Count > 0 && bucket.Hits.Peek() <= now - windowMs) bucket.Hits.Dequeue();
                if (bucket.Hits.Count >= limit) return false;
                bucket.Hits.Enqueue(now);
                return true;
            }
        }
    }

    private void Evict()
    {
        foreach (var (key, bucket) in _hits)
        {
            lock (bucket)
            {
                bucket.Dead = true;
                _hits.TryRemove(key, out _);
            }
            return;
        }
    }

    public void Sweep(long now)
    {
        foreach (var (key, bucket) in _hits)
        {
            lock (bucket)
            {
                while (bucket.Hits.Count > 0 && bucket.Hits.Peek() <= now - windowMs) bucket.Hits.Dequeue();
                if (bucket.Hits.Count == 0)
                {
                    bucket.Dead = true;
                    _hits.TryRemove(key, out _);
                }
            }
        }
    }

    public int Count => _hits.Count;
}

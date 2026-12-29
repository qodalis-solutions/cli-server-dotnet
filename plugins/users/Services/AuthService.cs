using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Events;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Regex = System.Text.RegularExpressions.Regex;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Cli.Plugin.Users.Models;
using Qodalis.Cli.Plugin.Users.Stores;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Plugin.Users.Services;

/// <summary>
/// Authentication core: password hashing (bounded concurrency), login/logout, atomic lockout,
/// request authentication (hashed tokens, idle + absolute expiry, live user resolution),
/// WebSocket tickets, effective permissions, session revocation (user-scoped
/// <c>session-kicked</c>), API tokens and audit logging.
/// </summary>
public partial class AuthService
{
    private readonly IUserStore _userStore;
    private readonly ISessionStore _sessionStore;
    private readonly ICredentialStore _credentialStore;
    private readonly IAuditStore _auditStore;
    private readonly IGroupStore _groupStore;
    private readonly UsersModuleOptions _options;
    private readonly ICliEventSocketManager? _events;
    private readonly TimeProvider _time;
    private readonly ILogger<AuthService> _logger;
    private readonly ICliShellSessions? _shells;
    private readonly ICliLogSocketManager? _logs;
    private readonly ICliPluginSocketSessions? _pluginSockets;
    private readonly IApiTokenStore _apiTokens;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly ConcurrentDictionary<string, LockoutState> _lockouts = new();
    private readonly ConcurrentDictionary<string, WsTicket> _tickets = new();
    private readonly ConditionalWeakTable<CliPrincipal, ExternalRequestSnapshot> _externalRequests = new();
    private readonly SemaphoreSlim _hashGate;
    private volatile Func<User, string, UsersSignInRefusal?>? _signInPolicy;
    private readonly Qodalis.Cli.Abstractions.Cache.ICliCache? _principals;
    private readonly PrincipalDrops _drops;

    /// <summary>Tracked lockout entries above which expired ones are pruned.</summary>
    internal int MaxTrackedLockouts { get; init; } = 10_000;

    /// <summary>Number of tracked lockout entries (names and users).</summary>
    internal int TrackedLockouts => _lockouts.Count;

    private const int MaxOutstandingTickets = 10_000;

    /// <summary>WebSocket ticket lifetime in seconds.</summary>
    public const int TicketLifetimeSeconds = 30;

    public const string AccountLockedMessage = "account locked, try again later";
    public const string InvalidCredentialsMessage = "invalid credentials";
    public const string AccountDisabledMessage = "account disabled";
    public const string PasswordChangeRequiredMessage = "password change required";

    // Used to spend the same PBKDF2 time for unknown users.
    private static readonly string DummyHash = PasswordHasher.Hash(Guid.NewGuid().ToString()).Encoded;

    /// <summary>Reasons sent in <c>session-kicked</c> events.</summary>
    public static class RevokeReasons
    {
        public const string Revoked = "revoked";
        public const string UserDeleted = "user_deleted";
        public const string UserDisabled = "user_disabled";
        public const string PasswordChanged = "password_changed";
    }

    /// <summary>Failure count of one name or user. Mutated only under <c>lock (state)</c>.</summary>
    private sealed class LockoutState
    {
        public int Failures;
        public long LastFailure;
        public long LockedUntil;

        /// <summary>Detached from the table (pruned or reset): callers retry with a fresh entry.</summary>
        public bool Removed;
    }

    private sealed record WsTicket(string? SessionId, ExternalAuthResult? External, ExternalRequestSnapshot? ExternalRequest,
        long ExpiresAt, string? ApiTokenId = null, string? UserId = null);

    /// <summary>Prefix of API tokens (<c>qcli_pat_</c> + 32 random bytes, base64url without padding).</summary>
    public const string ApiTokenPrefix = "qcli_pat_";

    /// <summary>Maximum number of (non-expired) API tokens per user.</summary>
    public const int MaxApiTokensPerUser = 20;

    /// <summary>Default API token lifetime in days.</summary>
    public const int DefaultApiTokenExpiryDays = 90;

    /// <summary>Maximum API token lifetime in days.</summary>
    public const int MaxApiTokenExpiryDays = 365;

    /// <summary><c>lastUsedAt</c> is updated at most once per this interval.</summary>
    public const long ApiTokenLastUsedIntervalMs = 60_000;

    private const long DayMs = 24L * 60 * 60 * 1000;

    public const string ApiTokensCannotCreateTokensMessage = "forbidden: API tokens cannot create tokens";
    public const string HostTokensCreatedByHostMessage = "host tokens can only be created by the host application";
    public const string InvalidAudienceMessage = "audience must be cli or host";
    public const string HostTokensCannotUseCliRoutesMessage = "forbidden: host tokens cannot use CLI routes";
    public const string HostTokenRequiredMessage = "forbidden: a host token is required";
    public const string HostTokensNeedPermissionsMessage = "host tokens need permissions";
    public const string NotAHostPermissionMessagePrefix = "not a host permission: ";
    public const string ExpiryConflictMessage = "expiresInDays and neverExpires cannot both be set";
    private const string ApiTokenNameMessage = "name must be 1-64 characters of [A-Za-z0-9._ -]";
    private const string ApiTokenExpiryMessage = "expiresInDays must be an integer between 1 and 365";
    public const string ApiTokensCannotChangePasswordsMessage = "forbidden: API tokens cannot change passwords";

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9._ -]{1,64}$")]
    private static partial Regex ApiTokenNameRegex();

    public AuthService(
        IUserStore userStore,
        ISessionStore sessionStore,
        ICredentialStore credentialStore,
        IAuditStore auditStore,
        IGroupStore groupStore,
        UsersModuleOptions? options = null,
        ICliEventSocketManager? eventSocketManager = null,
        TimeProvider? timeProvider = null,
        ILogger<AuthService>? logger = null,
        ICliShellSessions? shellSessions = null,
        ICliLogSocketManager? logSocketManager = null,
        IApiTokenStore? apiTokenStore = null,
        ICliEventBus? eventBus = null,
        ICliPluginSocketSessions? pluginSocketSessions = null,
        Qodalis.Cli.Abstractions.Cache.ICliCache? cache = null)
    {
        Events = new UsersEvents(eventBus);
        _options = options ?? new UsersModuleOptions();
        // Who a caller is is kept on cache.Local, the process memory, whatever store is mounted: a shared store must never decide a sign-in (contract 20.1)
        _principals = cache?.Namespace("users").Local;
        _drops = new PrincipalDrops(_principals);
        _userStore = PrincipalInvalidatingProxy<IUserStore>.Wrap(userStore, _drops);
        _sessionStore = PrincipalInvalidatingProxy<ISessionStore>.Wrap(sessionStore, _drops);
        _credentialStore = credentialStore;
        _auditStore = auditStore;
        _groupStore = PrincipalInvalidatingProxy<IGroupStore>.Wrap(groupStore, _drops);
        _events = eventSocketManager;
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<AuthService>.Instance;
        _shells = shellSessions;
        _logs = logSocketManager;
        _pluginSockets = pluginSocketSessions;
        _apiTokens = PrincipalInvalidatingProxy<IApiTokenStore>.Wrap(apiTokenStore ?? new InMemoryApiTokenStore(), _drops);
        _hashGate = new SemaphoreSlim(Math.Max(1, _options.PasswordHashConcurrency));
        SubscribePrincipalInvalidation();
    }

    public UsersModuleOptions Options => _options;

    /// <summary>A store of the users plugin that drops cached principals when it changes an account's access (UsersService wraps its stores with it).</summary>
    internal T Guarded<T>(T store) where T : class => PrincipalInvalidatingProxy<T>.Wrap(store, _drops);

    /// <summary>Publishes the plugin's server events (<c>user:*</c>, <c>group:*</c>, <c>token:*</c>, <c>session:*</c>).</summary>
    public UsersEvents Events { get; }

    /// <summary>Current time in epoch milliseconds (from the configured <see cref="TimeProvider"/>).</summary>
    public long Now() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    public long SessionTimeoutMs => _options.EffectiveSessionTimeoutMs;

    public long MaxSessionLifetimeMs => _options.EffectiveMaxSessionLifetimeMs;

    /// <summary><c>min(lastActivity + idle timeout, loginTime + absolute lifetime)</c>.</summary>
    public long ExpiresAt(long loginTime, long lastActivity) =>
        Math.Min(lastActivity + SessionTimeoutMs, loginTime + MaxSessionLifetimeMs);

    // -------------------------------------------------------------------------
    // Tokens & passwords
    // -------------------------------------------------------------------------

    /// <summary>Generates a cryptographically secure opaque token (32 random bytes, hex).</summary>
    public string GenerateToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    /// <summary>Lower-case hex SHA-256 of a token; stores only ever see this.</summary>
    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    /// <summary>Throws 400 when the password violates the policy.</summary>
    public void ValidatePassword(string? password)
    {
        if (string.IsNullOrEmpty(password))
            throw UsersApiException.BadRequest("password is required");
        if (password.Length < _options.MinPasswordLength)
            throw UsersApiException.BadRequest($"password must be at least {_options.MinPasswordLength} characters");
        if (password.Length > _options.MaxPasswordLength)
            throw UsersApiException.BadRequest($"password must be at most {_options.MaxPasswordLength} characters");
    }

    private async Task<T> HashWorkAsync<T>(Func<T> work)
    {
        await _hashGate.WaitAsync();
        try
        {
            return await Task.Run(work);
        }
        finally
        {
            _hashGate.Release();
        }
    }

    /// <summary>Hashes and stores the password for a user (no policy check).</summary>
    public async Task SetPasswordAsync(string userId, string password)
    {
        var (encoded, salt) = await HashWorkAsync(() => PasswordHasher.Hash(password));
        await _credentialStore.SetPasswordAsync(userId, encoded, salt);
    }

    /// <summary>Verifies a password against the stored credentials (constant-time, bounded concurrency).</summary>
    public async Task<bool> VerifyPasswordAsync(string userId, string password)
    {
        var creds = await _credentialStore.GetCredentialsAsync(userId);
        if (creds == null)
        {
            await HashWorkAsync(() => PasswordHasher.Verify(password, DummyHash));
            return false;
        }

        var valid = await HashWorkAsync(() => PasswordHasher.Verify(password, creds.PasswordHash, creds.Salt));
        if (valid && PasswordHasher.NeedsRehash(creds.PasswordHash))
            await SetPasswordAsync(userId, password);
        return valid;
    }

    // -------------------------------------------------------------------------
    // Lockout (atomic: an attempt is reserved before PBKDF2 runs)
    // -------------------------------------------------------------------------

    private static string UserKey(string userId) => "u:" + userId;

    private static string NameKey(string attempted) => "n:" + attempted.Trim().ToLowerInvariant();

    public bool IsLocked(string userId) => IsKeyLocked(UserKey(userId));

    private bool IsKeyLocked(string key) =>
        _lockouts.TryGetValue(key, out var state) && Volatile.Read(ref state.LockedUntil) > Now();

    /// <summary>
    /// Reserves an attempt for <paramref name="key"/>: false when locked. The attempt counts as a
    /// failure until <see cref="AttemptSucceeded"/> resets it, so concurrent requests cannot exceed
    /// <see cref="UsersModuleOptions.MaxLoginAttempts"/>. Failures older than
    /// <see cref="UsersModuleOptions.LockoutMs"/> no longer count. Above
    /// <see cref="MaxTrackedLockouts"/> entries, expired ones are pruned first.
    /// </summary>
    private bool TryReserveAttempt(string key)
    {
        if (_lockouts.Count > MaxTrackedLockouts) PruneLockouts();

        while (true)
        {
            var state = _lockouts.GetOrAdd(key, _ => new LockoutState());
            lock (state)
            {
                // Pruned or reset between the lookup and the lock: use the table's current entry.
                if (state.Removed) continue;

                var now = Now();
                if (state.LockedUntil > now) return false;
                if (state.LockedUntil != 0 || now - state.LastFailure > _options.LockoutMs)
                {
                    state.LockedUntil = 0;
                    state.Failures = 0;
                }
                state.Failures++;
                state.LastFailure = now;
                if (state.Failures >= Math.Max(1, _options.MaxLoginAttempts))
                    state.LockedUntil = now + _options.LockoutMs;
                return true;
            }
        }
    }

    private void AttemptSucceeded(string key) => RemoveLockout(key, _ => true);

    /// <summary>
    /// Removes entries whose failures all expired (not locked, last failure older than the lockout
    /// window). Partial failure counts that still apply are kept.
    /// </summary>
    private void PruneLockouts()
    {
        var now = Now();
        foreach (var key in _lockouts.Keys)
            RemoveLockout(key, state => state.LockedUntil <= now && now - state.LastFailure > _options.LockoutMs);
    }

    /// <summary>
    /// Removes the entry for <paramref name="key"/> when <paramref name="predicate"/> holds, atomically
    /// with respect to <see cref="TryReserveAttempt"/> (an attempt in progress is never lost).
    /// </summary>
    private void RemoveLockout(string key, Func<LockoutState, bool> predicate)
    {
        if (!_lockouts.TryGetValue(key, out var state)) return;
        lock (state)
        {
            if (state.Removed || !predicate(state)) return;
            state.Removed = true;
            _lockouts.TryRemove(new KeyValuePair<string, LockoutState>(key, state));
        }
    }

    /// <summary>Clears lockout state for a user (admin password reset, user deletion).</summary>
    public void ClearLockout(string userId) => RemoveLockout(UserKey(userId), _ => true);

    // -------------------------------------------------------------------------
    // Permissions
    // -------------------------------------------------------------------------

    /// <summary>
    /// Effective permissions: union of the permissions of the user's groups, with the new name of every renamed one
    /// appended (<c>dashboard:install</c> also lists <c>console:install</c>, see <see cref="Qodalis.Cli.Abstractions.CliPermissionAliases"/>).
    /// </summary>
    public async Task<List<string>> GetEffectivePermissionsAsync(User user)
    {
        var lists = new List<IEnumerable<string>?>();
        foreach (var groupName in user.Groups.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var group = await _groupStore.GetGroupAsync(groupName);
            lists.Add(group?.Permissions);
        }
        return Qodalis.Cli.Abstractions.CliPermissionAliases.WithAliases(PermissionMatcher.Merge(lists));
    }

    // -------------------------------------------------------------------------
    // Login / logout
    // -------------------------------------------------------------------------

    /// <summary>Finds a user by name, then by email (both case-insensitive).</summary>
    public async Task<User?> FindByNameOrEmailAsync(string nameOrEmail)
    {
        var users = await _userStore.GetUsersAsync();
        return users.FirstOrDefault(u => string.Equals(u.Name, nameOrEmail, StringComparison.OrdinalIgnoreCase))
            ?? users.FirstOrDefault(u => string.Equals(u.Email, nameOrEmail, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Authenticates by name or email and creates a session.
    /// Throws <see cref="UsersApiException"/>: 401 invalid credentials, 403 disabled, 429 locked.
    /// Unknown names are locked like known users and spend the same PBKDF2 time.
    /// </summary>
    public async Task<LoginResponse> LoginAsync(string username, string password, SessionMetadata? metadata = null)
    {
        metadata ??= new SessionMetadata();
        var auditMeta = new AuditMetadata { RemoteAddress = metadata.RemoteAddress };

        var user = await FindByNameOrEmailAsync(username);
        var auditName = user?.Name ?? UsersValidation.Sanitize(username, UsersValidation.MaxNameLength);
        var key = user != null ? UserKey(user.Id) : NameKey(username);

        if (!TryReserveAttempt(key))
        {
            await AuditAsync(AuditEvents.LoginFailed, auditName, "account locked", metadata: auditMeta, userId: user?.Id);
            throw new UsersApiException(429, AccountLockedMessage);
        }

        bool valid;
        if (user != null)
        {
            valid = await VerifyPasswordAsync(user.Id, password);
        }
        else
        {
            await HashWorkAsync(() => PasswordHasher.Verify(password, DummyHash));
            valid = false;
        }

        if (!valid || user == null)
        {
            await AuditAsync(AuditEvents.LoginFailed, auditName, user == null ? "unknown user" : "wrong password",
                metadata: auditMeta, userId: user?.Id);
            throw UsersApiException.Unauthorized(InvalidCredentialsMessage);
        }

        AttemptSucceeded(key);

        // After the password is verified, so a refusal never tells a stranger who exists
        if (_signInPolicy?.Invoke(user, SignInMethods.Password) is { } refusal)
        {
            await AuditAsync(AuditEvents.LoginFailed, user.Name, refusal.Message, metadata: auditMeta, userId: user.Id);
            throw new UsersApiException(refusal.Status, refusal.Message, refusal.Code);
        }

        return await OpenSessionAsync(user, metadata, "login successful");
    }

    /// <summary>
    /// The session a password login creates, for a sign-in that proved the identity another way (the identity plugin's
    /// providers): the same lifetime, metadata, events and <c>lastLoginAt</c>. Throws 404 for an unknown user and 403
    /// <c>account disabled</c> for a disabled one; audits <c>login</c> with <paramref name="details"/>.
    /// </summary>
    public async Task<LoginResponse> CreateSessionForAsync(string userId, SessionMetadata? metadata = null, string details = "login successful")
    {
        var user = await _userStore.GetUserAsync(userId);
        if (user == null || user.Id != userId) throw UsersApiException.NotFound("user not found");
        return await OpenSessionAsync(user, metadata ?? new SessionMetadata(), details);
    }

    /// <summary>True when the user has a password (a user created by an external sign-in has none).</summary>
    public async Task<bool> HasPasswordAsync(string userId) => await _credentialStore.GetCredentialsAsync(userId) != null;

    /// <summary>Sets (or, with null, removes) the policy applied to password sign-ins.</summary>
    public void SetSignInPolicy(Func<User, string, UsersSignInRefusal?>? policy) => _signInPolicy = policy;

    private async Task<LoginResponse> OpenSessionAsync(User user, SessionMetadata metadata, string details)
    {
        var auditMeta = new AuditMetadata { RemoteAddress = metadata.RemoteAddress };
        if (user.Disabled)
        {
            await AuditAsync(AuditEvents.LoginFailed, user.Name, "account disabled", metadata: auditMeta, userId: user.Id);
            throw UsersApiException.Forbidden(AccountDisabledMessage);
        }

        var now = Now();
        user = await _userStore.UpdateUserAsync(user.Id, new UpdateUserDto { LastLoginAt = now });

        var token = GenerateToken();
        var session = await _sessionStore.CreateSessionAsync(new Session
        {
            Id = Guid.NewGuid().ToString(),
            TokenHash = HashToken(token),
            UserId = user.Id,
            UserName = user.Name,
            LoginTime = now,
            LastActivity = now,
            Metadata = metadata,
        });

        await AuditAsync(AuditEvents.Login, user.Name, details,
            metadata: new AuditMetadata { RemoteAddress = metadata.RemoteAddress, SessionId = session.Id },
            userId: user.Id);
        await Events.SessionAsync(UsersEvents.SessionOpened, session, user.Name);

        return new LoginResponse
        {
            Token = token,
            Session = new CurrentSession
            {
                Id = session.Id,
                User = user,
                Permissions = await GetEffectivePermissionsAsync(user),
                LoginTime = session.LoginTime,
                LastActivity = session.LastActivity,
                ExpiresAt = ExpiresAt(session.LoginTime, session.LastActivity),
                UsersReadOnly = _options.UsersReadOnly,
                GroupsReadOnly = _options.GroupsReadOnly,
            },
        };
    }

    /// <summary>Ends a session (logout).</summary>
    public async Task LogoutAsync(Session session)
    {
        await _sessionStore.DeleteSessionByIdAsync(session.Id);
        _shells?.CloseBySession(session.Id);
        await CloseEndedSessionSocketsAsync();
        await AuditAsync(AuditEvents.Logout, session.UserName, "user logged out",
            actor: session.UserName, metadata: new AuditMetadata { SessionId = session.Id },
            userId: session.UserId, actorId: session.UserId);
        await Events.SessionAsync(UsersEvents.SessionClosed, session, session.UserName);
    }

    /// <summary>Ends the session associated with a raw bearer token.</summary>
    public async Task LogoutAsync(string token)
    {
        var session = await _sessionStore.GetSessionAsync(HashToken(token));
        if (session != null) await LogoutAsync(session);
    }

    /// <summary>
    /// Verifies a user's password through the lockout (429 when locked; failures counted and
    /// audited as <c>login_failed</c>). Used by verify-password and self password change.
    /// </summary>
    public async Task<bool> VerifyPasswordWithLockoutAsync(User user, string password, string? actor, string? actorId = null)
    {
        var key = UserKey(user.Id);
        if (!TryReserveAttempt(key))
            throw new UsersApiException(429, AccountLockedMessage);

        var valid = await VerifyPasswordAsync(user.Id, password);
        if (valid)
        {
            AttemptSucceeded(key);
        }
        else
        {
            await AuditAsync(AuditEvents.LoginFailed, user.Name, "password verification failed", actor,
                userId: user.Id, actorId: actorId);
        }
        return valid;
    }

    // -------------------------------------------------------------------------
    // Request authentication
    // -------------------------------------------------------------------------

    /// <summary>
    /// Authenticates a raw bearer token (looked up by its hash). Throws 401 on failure.
    /// </summary>
    public Task<UsersAuthContext> AuthenticateTokenAsync(string token) => AuthenticateTokenAsync(token, null);

    private async Task<UsersAuthContext> AuthenticateTokenAsync(string token, HttpContext? context)
    {
        if (IsApiToken(token)) return await AuthenticateApiTokenAsync(token, context);

        var hash = HashToken(token);
        return await ThroughPrincipalCacheAsync(hash, async () =>
        {
            var session = await _sessionStore.GetSessionAsync(hash)
                ?? throw UsersApiException.Unauthorized("invalid or expired token");
            return await AuthenticateSessionAsync(session);
        });
    }

    /// <summary>
    /// Validates a stored session: idle and absolute expiry (expired sessions are deleted), live
    /// user (missing or disabled → 401); slides <c>lastActivity</c>.
    /// </summary>
    public async Task<UsersAuthContext> AuthenticateSessionAsync(Session session)
    {
        var now = Now();
        if (now - session.LastActivity > SessionTimeoutMs || now - session.LoginTime > MaxSessionLifetimeMs)
        {
            await _sessionStore.DeleteSessionByIdAsync(session.Id);
            await Events.SessionAsync(UsersEvents.SessionClosed, session);
            throw UsersApiException.Unauthorized("session expired");
        }

        var user = await _userStore.GetUserAsync(session.UserId);
        if (user == null || user.Id != session.UserId)
        {
            await _sessionStore.DeleteSessionByIdAsync(session.Id);
            await Events.SessionAsync(UsersEvents.SessionClosed, session);
            throw UsersApiException.Unauthorized("invalid or expired token");
        }

        if (user.Disabled)
            throw UsersApiException.Unauthorized(AccountDisabledMessage);

        await _sessionStore.UpdateLastActivityAsync(session.TokenHash, now);
        session.LastActivity = now;

        return new UsersAuthContext
        {
            User = user,
            Permissions = await GetEffectivePermissionsAsync(user),
            Session = session,
            SessionId = session.Id,
            LoginTime = session.LoginTime,
            LastActivity = now,
            ExpiresAt = ExpiresAt(session.LoginTime, now),
        };
    }

    /// <summary>
    /// Builds the auth context for a request authenticated by an external adapter: the permissions of the
    /// user's groups (plus <c>admin</c> with <see cref="ExternalAuthResult.IsAdmin"/>) and
    /// <see cref="ExternalAuthResult.Permissions"/>. <paramref name="request"/> is the request the adapter accepted (kept for re-validation).
    /// </summary>
    public async Task<UsersAuthContext> AuthenticateExternalAsync(ExternalAuthResult result,
        ExternalRequestSnapshot? request = null)
    {
        var source = result.User;
        if (source.Disabled) throw UsersApiException.Unauthorized(AccountDisabledMessage);
        var groups = new List<string>(source.Groups ?? []);
        if (result.IsAdmin && !groups.Any(g => string.Equals(g, Group.AdminGroup, StringComparison.OrdinalIgnoreCase)))
            groups.Add(Group.AdminGroup);

        var user = source.Clone();
        user.Groups = groups;

        var permissions = await GetEffectivePermissionsAsync(user);
        if (result.Permissions is { Count: > 0 } granted)
            permissions = PermissionMatcher.Merge([permissions, granted]);

        var now = Now();
        return new UsersAuthContext
        {
            User = user,
            Permissions = permissions,
            Session = null,
            SessionId = $"external-{user.Id}",
            LoginTime = now,
            LastActivity = now,
            ExpiresAt = now + SessionTimeoutMs,
            IsExternal = true,
            ExternalResult = result,
            ExternalRequest = request,
        };
    }

    /// <summary>
    /// Authenticates an HTTP request with the external adapter (when configured) or the
    /// <c>Authorization: Bearer</c> token. Returns null when no credentials were presented;
    /// throws 401 for invalid credentials.
    /// </summary>
    public async Task<UsersAuthContext?> AuthenticateRequestAsync(HttpContext context, IExternalAuthAdapter? adapter)
    {
        if (adapter != null)
        {
            // API tokens next to the host's sign-in (UsersModuleOptions.ApiTokensWithExternalAuth): a qcli_pat_ bearer
            // token is the plugin's own, so the adapter never sees it
            if (_options.ApiTokensWithExternalAuth && BearerToken(context) is { } bearer && IsApiToken(bearer))
                return await AuthenticateApiTokenAsync(bearer, context);

            var result = await adapter.AuthenticateAsync(context, context.RequestAborted);
            return result?.User == null
                ? null
                : await AuthenticateExternalAsync(result, ExternalRequestSnapshot.Capture(context));
        }

        var token = BearerToken(context);
        return token == null ? null : await AuthenticateTokenAsync(token, context);
    }

    /// <summary>The bearer token from the Authorization header, or null.</summary>
    public static string? BearerToken(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrEmpty(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        var token = header["Bearer ".Length..].Trim();
        return token.Length == 0 ? null : token;
    }

    // -------------------------------------------------------------------------
    // WebSocket tickets
    // -------------------------------------------------------------------------

    /// <summary>Issues a single-use WebSocket ticket bound to the caller's session (30 s).</summary>
    public WsTicketResponse IssueTicket(UsersAuthContext auth)
    {
        var now = Now();
        if (_tickets.Count > MaxOutstandingTickets)
        {
            foreach (var (k, t) in _tickets)
                if (t.ExpiresAt <= now) _tickets.TryRemove(k, out _);
        }

        var ticket = GenerateToken();
        _tickets[HashToken(ticket)] = new WsTicket(auth.Session?.Id, auth.ExternalResult, auth.ExternalRequest,
            now + TicketLifetimeSeconds * 1000L, auth.ApiToken?.Id, auth.User.Id);
        return new WsTicketResponse { Ticket = ticket, ExpiresIn = TicketLifetimeSeconds };
    }

    /// <summary>
    /// Consumes a ticket (single use) and authenticates its session. Null when the ticket is
    /// unknown, used, expired, or its session is no longer valid.
    /// </summary>
    public async Task<UsersAuthContext?> ConsumeTicketAsync(string? ticket)
    {
        if (string.IsNullOrEmpty(ticket)) return null;
        if (!_tickets.TryRemove(HashToken(ticket), out var entry)) return null;
        if (entry.ExpiresAt <= Now()) return null;

        // External mode: the ticket keeps the request the adapter accepted when it was issued.
        if (entry.External != null)
            return await AuthenticateExternalAsync(entry.External, entry.ExternalRequest);

        // API token identity: re-validated against the token store (revoked/expired → no socket).
        if (entry.ApiTokenId != null)
            return await RevalidateApiTokenAsync(entry.ApiTokenId, entry.UserId);

        if (entry.SessionId == null) return null;
        var session = await _sessionStore.GetSessionByIdAsync(entry.SessionId);
        if (session == null) return null;
        try
        {
            return await AuthenticateSessionAsync(session);
        }
        catch (UsersApiException)
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Sessions
    // -------------------------------------------------------------------------

    /// <summary>The sessions that have not expired (idle timeout and maximum lifetime).</summary>
    public async Task<IEnumerable<Session>> GetLiveSessionsAsync()
    {
        var now = Now();
        return (await _sessionStore.GetActiveSessionsAsync()).Where(s => ExpiresAt(s.LoginTime, s.LastActivity) > now);
    }

    /// <summary>Listing view of a stored session (never includes the token or its hash).</summary>
    public SessionInfo ToSessionInfo(Session session, string? userName, string? currentSessionId) => new()
    {
        Id = session.Id,
        UserId = session.UserId,
        UserName = userName ?? session.UserName,
        CreatedAt = session.LoginTime,
        LastActivity = session.LastActivity,
        ExpiresAt = ExpiresAt(session.LoginTime, session.LastActivity),
        Metadata = new SessionMetadata
        {
            UserAgent = session.Metadata?.UserAgent,
            RemoteAddress = session.Metadata?.RemoteAddress,
        },
        Current = currentSessionId != null && session.Id == currentSessionId,
    };

    /// <summary>
    /// Revokes a session: deletes it, audits <c>session_revoked</c>, sends <c>session-kicked</c>
    /// to the event sockets of that user only, then closes the events/logs sockets bound to it (4401).
    /// </summary>
    public async Task RevokeSessionAsync(Session session, string reason, string? actor, string? actorId = null)
    {
        await _sessionStore.DeleteSessionByIdAsync(session.Id);
        _shells?.CloseBySession(session.Id);
        await AuditAsync(AuditEvents.SessionRevoked, session.UserName, reason, actor,
            new AuditMetadata { SessionId = session.Id }, session.UserId, actorId);
        await Events.SessionAsync(UsersEvents.SessionClosed, session, actor);
        await SendSessionKickedAsync(session, reason);
        await CloseEndedSessionSocketsAsync();
    }

    /// <summary>Revokes all sessions of a user, optionally keeping one.</summary>
    public async Task RevokeUserSessionsAsync(string userId, string reason, string? actor,
        string? exceptSessionId = null, string? actorId = null)
    {
        var sessions = await _sessionStore.GetUserSessionsAsync(userId);
        foreach (var session in sessions.Where(s => s.Id != exceptSessionId))
            await RevokeSessionAsync(session, reason, actor, actorId);
        // Also ends shells not tied to a stored session (e.g. external-adapter principals).
        if (exceptSessionId == null) _shells?.CloseByUser(userId);
    }

    private async Task SendSessionKickedAsync(Session session, string reason)
    {
        try
        {
            await Events.SessionKickedAsync(session.UserId, session.Id, reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to send session-kicked for session {SessionId}: {Failure}", session.Id, CliLogSafe.Failure(ex));
        }
    }

    /// <summary>
    /// Asks open shells to re-validate their session and <c>shell:execute</c> now, and closes the
    /// events/logs sockets whose session ended (after a user, group or membership change).
    /// </summary>
    public void NotifyPermissionsChanged()
    {
        _shells?.RequestRecheck();
        _ = CloseEndedSessionSocketsAsync();
        _ = CloseSocketsWithoutServerAccessAsync();
    }

    /// <summary>
    /// Closes (4401 <c>permission removed</c>) the events and logs sockets whose account no longer has server access
    /// (the <see cref="UsersModuleOptions.ServerAccessPermission"/> option, only on a protected server). Plugin sockets and
    /// shells re-check themselves. External-adapter sockets are left to the adapter's own re-check.
    /// </summary>
    public async Task CloseSocketsWithoutServerAccessAsync()
    {
        if (!Options.ProtectServer || Options.ServerAccessPermission is not { Length: > 0 } permission) return;
        try
        {
            async Task<bool> HasAccess(CliPrincipal principal)
            {
                if (IsExternalPrincipal(principal)) return true;
                var ctx = principal.TokenId != null
                    ? await RevalidateApiTokenAsync(principal.TokenId, principal.UserId)
                    : principal.SessionId == null ? null : await RevalidateSessionAsync(principal.SessionId, touch: false);
                // gone or ended sessions are the other check's business
                return ctx == null || ctx.HasServerAccess(permission);
            }
            await Task.WhenAll(
                _events?.CloseWithoutServerAccessAsync(HasAccess) ?? Task.CompletedTask,
                _logs?.CloseWithoutServerAccessAsync(HasAccess) ?? Task.CompletedTask);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to close sockets of accounts without server access: {Failure}", CliLogSafe.Failure(ex));
        }
    }

    /// <summary>
    /// Whether the stored session behind an events/logs socket is still alive: not logged out,
    /// revoked or expired, and its user neither deleted nor disabled. Never extends the session.
    /// External-adapter principals have no stored session and stay valid here: they are re-checked through
    /// the adapter by <see cref="RecheckExternalSocketsAsync"/>.
    /// </summary>
    public async Task<bool> IsSocketSessionActiveAsync(CliPrincipal principal)
    {
        if (principal.TokenId != null)
            return await RevalidateApiTokenAsync(principal.TokenId, principal.UserId) != null;
        if (principal.SessionId == null) return false;
        if (IsExternalPrincipal(principal)) return true;

        var session = await _sessionStore.GetSessionByIdAsync(principal.SessionId);
        if (session == null || session.UserId != principal.UserId) return false;
        var now = Now();
        if (now - session.LastActivity > SessionTimeoutMs || now - session.LoginTime > MaxSessionLifetimeMs) return false;

        var user = await _userStore.GetUserAsync(principal.UserId);
        return user != null && user.Id == principal.UserId && !user.Disabled;
    }

    /// <summary>Closes (4401 <c>session ended</c>) the events/logs sockets whose session ended.</summary>
    private async Task CloseEndedSessionSocketsAsync()
    {
        try
        {
            await Task.WhenAll(
                _events?.CloseEndedSessionsAsync(IsSocketSessionActiveAsync) ?? Task.CompletedTask,
                _logs?.CloseEndedSessionsAsync(IsSocketSessionActiveAsync) ?? Task.CompletedTask,
                _pluginSockets?.CloseEndedSessionsAsync(IsSocketSessionActiveAsync) ?? Task.CompletedTask);
            // The account changed (groups, permissions): the events sockets read their permissions again at once
            if (_events != null) await _events.PrincipalsChangedAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to close sockets of ended sessions: {Failure}", CliLogSafe.Failure(ex));
        }
    }

    /// <summary>
    /// Re-validates a stored session for a long-lived connection (an open shell) without the
    /// side effects of a request: null when the session is gone, expired (idle or absolute), or the
    /// user is missing, disabled or must change the password. <paramref name="touch"/> slides
    /// <c>lastActivity</c> (the connection was used since the last check).
    /// </summary>
    public async Task<UsersAuthContext?> RevalidateSessionAsync(string sessionId, bool touch)
    {
        var session = await _sessionStore.GetSessionByIdAsync(sessionId);
        if (session == null) return null;

        var now = Now();
        if (now - session.LastActivity > SessionTimeoutMs || now - session.LoginTime > MaxSessionLifetimeMs)
        {
            await _sessionStore.DeleteSessionByIdAsync(session.Id);
            await Events.SessionAsync(UsersEvents.SessionClosed, session);
            return null;
        }

        var user = await _userStore.GetUserAsync(session.UserId);
        if (user == null || user.Id != session.UserId || user.Disabled || user.MustChangePassword) return null;

        if (touch)
        {
            await _sessionStore.UpdateLastActivityAsync(session.TokenHash, now);
            session.LastActivity = now;
        }

        return new UsersAuthContext
        {
            User = user,
            Permissions = await GetEffectivePermissionsAsync(user),
            Session = session,
            SessionId = session.Id,
            LoginTime = session.LoginTime,
            LastActivity = session.LastActivity,
            ExpiresAt = ExpiresAt(session.LoginTime, session.LastActivity),
        };
    }

    /// <summary>
    /// Remembers the request behind an external-adapter <paramref name="principal"/> so a long-lived
    /// connection (an open shell) can be re-validated with <see cref="RevalidateExternalAsync"/>.
    /// </summary>
    public void BindExternalRequest(CliPrincipal principal, ExternalRequestSnapshot request) =>
        _externalRequests.AddOrUpdate(principal, request);

    /// <summary>
    /// Re-validates an external-adapter principal by running <paramref name="adapter"/> again on the
    /// request it originally accepted (see <see cref="BindExternalRequest"/>). Null when no request is
    /// known, the adapter returns no user, a different or disabled user, or throws.
    /// </summary>
    public async Task<UsersAuthContext?> RevalidateExternalAsync(CliPrincipal principal, IExternalAuthAdapter adapter,
        IServiceProvider? services = null, CancellationToken cancellationToken = default)
    {
        if (!_externalRequests.TryGetValue(principal, out var request)) return null;

        ExternalAuthResult? result;
        try
        {
            var context = await request.ToAuthenticatedHttpContextAsync(services);
            result = await adapter.AuthenticateAsync(context, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("External auth adapter failed while re-validating user {UserId}: {Failure}", principal.UserId, CliLogSafe.Failure(ex));
            return null;
        }
        if (result?.User == null || result.User.Id != principal.UserId || result.User.Disabled) return null;

        return await AuthenticateExternalAsync(result, request);
    }

    /// <summary>True for principals authenticated by an external adapter (no stored session or token).</summary>
    internal static bool IsExternalPrincipal(CliPrincipal principal) =>
        principal.TokenId == null && principal.SessionId?.StartsWith("external-", StringComparison.Ordinal) == true;

    /// <summary>
    /// Re-checks the events and logs sockets opened through the external adapter: the adapter runs again on
    /// the request each socket was opened with (see <see cref="BindExternalRequest"/>), and the socket closes
    /// with 4401 <c>session ended</c> when it returns no user, another user or a disabled user, throws, or the
    /// user no longer holds the socket's permission (<c>logs:read</c> for logs). Other sockets are untouched
    /// (they are checked against their stored session or token).
    /// </summary>
    public async Task RecheckExternalSocketsAsync(IExternalAuthAdapter adapter, IServiceProvider? services = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await Task.WhenAll(
                _events?.CloseEndedSessionsAsync(p =>
                    IsExternalSocketActiveAsync(p, null, adapter, services, cancellationToken)) ?? Task.CompletedTask,
                _logs?.CloseEndedSessionsAsync(p =>
                    IsExternalSocketActiveAsync(p, CliRoutePolicy.LogsRead, adapter, services, cancellationToken)) ?? Task.CompletedTask);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to re-check external-auth sockets: {Failure}", CliLogSafe.Failure(ex));
        }
    }

    /// <summary>
    /// Whether an external-adapter socket principal is still authenticated and holds
    /// <paramref name="permission"/>; true for any other principal.
    /// </summary>
    internal async Task<bool> IsExternalSocketActiveAsync(CliPrincipal principal, string? permission,
        IExternalAuthAdapter adapter, IServiceProvider? services, CancellationToken cancellationToken)
    {
        if (!IsExternalPrincipal(principal)) return true;
        using var scope = services?.CreateScope();
        var current = await RevalidateExternalAsync(principal, adapter, scope?.ServiceProvider, cancellationToken);
        return current != null && (permission == null || current.Can(permission));
    }

    /// <summary>
    /// Deletes sessions idle for longer than the session timeout and closes the events/logs sockets
    /// whose session expired (idle or absolute lifetime).
    /// </summary>
    public async Task SweepIdleSessionsAsync()
    {
        var cutoff = Now() - SessionTimeoutMs;
        var idle = (await _sessionStore.GetActiveSessionsAsync()).Where(s => s.LastActivity < cutoff).ToList();
        await _sessionStore.DeleteIdleSessionsAsync(cutoff);
        foreach (var session in idle)
            await Events.SessionAsync(UsersEvents.SessionClosed, session);
        await CloseEndedSessionSocketsAsync();
    }


    // -------------------------------------------------------------------------
    // API tokens
    // -------------------------------------------------------------------------

    /// <summary>True when <paramref name="token"/> has the API token format (<c>qcli_pat_…</c>).</summary>
    public static bool IsApiToken(string? token) =>
        token != null && token.StartsWith(ApiTokenPrefix, StringComparison.Ordinal);

    /// <summary>Generates a new raw API token: <c>qcli_pat_</c> + 32 random bytes, base64url without padding.</summary>
    public static string GenerateApiToken() =>
        ApiTokenPrefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// Effective permissions of a token: the user's live permissions, narrowed to the scope entries
    /// the user still holds when the token is scoped (renamed permissions listed under their new name too).
    /// </summary>
    public static List<string> ScopePermissions(List<string> userPermissions, List<string>? scope) =>
        scope == null
            ? userPermissions
            : Qodalis.Cli.Abstractions.CliPermissionAliases.WithAliases(scope.Where(p => PermissionMatcher.HasPermission(userPermissions, p)));

    /// <summary>Validates a stored token: not expired, live user present and enabled (401 otherwise).</summary>
    private async Task<UsersAuthContext> ValidateApiTokenAsync(ApiToken token)
    {
        var now = Now();
        if (token.IsExpired(now))
            throw UsersApiException.Unauthorized("invalid or expired token");

        var user = await _userStore.GetUserAsync(token.UserId);
        if (user == null || user.Id != token.UserId || user.Disabled)
            throw UsersApiException.Unauthorized("invalid or expired token");

        return new UsersAuthContext
        {
            User = user,
            Permissions = ScopePermissions(await GetEffectivePermissionsAsync(user), token.Permissions),
            Session = null,
            SessionId = $"api-token-{token.Id}",
            ApiToken = token,
            LoginTime = token.CreatedAt,
            LastActivity = now,
            ExpiresAt = token.ExpiresAt ?? 0,
        };
    }

    /// <summary>
    /// True when the request's bearer is an API token (<c>qcli_pat_…</c>) whose stored audience is not exactly
    /// <c>cli</c>. Reads the token store only: no <c>LastUsedAt</c> update, no external adapter, no expiry or user check.
    /// The stored token is kept on the request, so authenticating it afterwards does not read the store again.
    /// With <paramref name="exceptExpired"/> an expired host token gives false, so authentication answers 401 for it
    /// like for any expired token.
    /// </summary>
    public async Task<bool> IsHostApiTokenAsync(HttpContext context, bool exceptExpired = false)
    {
        var bearer = BearerToken(context);
        if (!IsApiToken(bearer)) return false;
        var stored = await FindApiTokenAsync(bearer!, context);
        return stored != null && stored.Audience != ApiTokenAudience.Cli && !(exceptExpired && stored.IsExpired(Now()));
    }

    /// <summary>A stored API token by id, expired or not (no pruning, no validation).</summary>
    internal Task<ApiToken?> GetApiTokenAsync(string id) => _apiTokens.GetTokenAsync(id);

    private const string ApiTokenLookupKey = "Qodalis.Cli.Plugin.Users.ApiTokenLookup";

    /// <summary>A token store lookup made earlier in the request (by hash; the token is null when none matched).</summary>
    private sealed record ApiTokenLookup(string Hash, ApiToken? Token);

    /// <summary>The stored API token for <paramref name="token"/>, reusing the request's earlier lookup when there is one.</summary>
    private async Task<ApiToken?> FindApiTokenAsync(string token, HttpContext? context)
    {
        var hash = HashToken(token);
        if (context?.Items.TryGetValue(ApiTokenLookupKey, out var item) == true && item is ApiTokenLookup lookup && lookup.Hash == hash)
            return lookup.Token?.Clone();

        var stored = await _apiTokens.GetTokenByHashAsync(hash);
        if (context != null)
            context.Items[ApiTokenLookupKey] = new ApiTokenLookup(hash, stored?.Clone());
        return stored;
    }

    /// <summary>Authenticates a raw API token (looked up by its hash) and records its use. Throws 401 on failure.</summary>
    public Task<UsersAuthContext> AuthenticateApiTokenAsync(string token) => AuthenticateApiTokenAsync(token, null);

    private async Task<UsersAuthContext> AuthenticateApiTokenAsync(string token, HttpContext? context)
    {
        return await ThroughPrincipalCacheAsync(HashToken(token), async () =>
        {
            var stored = await FindApiTokenAsync(token, context)
                ?? throw UsersApiException.Unauthorized("invalid or expired token");
            var ctx = await ValidateApiTokenAsync(stored);

            var now = Now();
            if (stored.LastUsedAt == null || now - stored.LastUsedAt.Value >= ApiTokenLastUsedIntervalMs)
            {
                await _apiTokens.UpdateLastUsedAsync(stored.Id, now);
                stored.LastUsedAt = now;
            }
            return ctx;
        });
    }

    /// <summary>
    /// Re-validates a token identity (long-lived sockets): null when the token was revoked or expired,
    /// or its user is missing or disabled.
    /// </summary>
    public async Task<UsersAuthContext?> RevalidateApiTokenAsync(string tokenId, string? userId = null)
    {
        var token = await _apiTokens.GetTokenAsync(tokenId);
        if (token == null || (userId != null && token.UserId != userId)) return null;
        try
        {
            return await ValidateApiTokenAsync(token);
        }
        catch (UsersApiException)
        {
            return null;
        }
    }

    /// <summary>Tokens of <paramref name="userId"/>, or every token when null, oldest first.</summary>
    public async Task<List<ApiToken>> ListApiTokensAsync(string? userId) =>
        (await _apiTokens.GetTokensAsync(userId)).OrderBy(t => t.CreatedAt).ToList();

    /// <summary>API view of a token (never the token or its hash).</summary>
    public static ApiTokenView ToApiTokenView(ApiToken token, string userName) => new()
    {
        Id = token.Id,
        Name = token.Name,
        UserId = token.UserId,
        UserName = userName,
        CreatedAt = token.CreatedAt,
        ExpiresAt = token.ExpiresAt,
        LastUsedAt = token.LastUsedAt,
        // The API only ever answers cli or host: any stored value but exactly cli is a host token (fail closed).
        Audience = token.Audience == ApiTokenAudience.Cli ? ApiTokenAudience.Cli : ApiTokenAudience.Host,
        Permissions = token.Permissions == null ? null : [.. token.Permissions],
    };

    /// <summary>
    /// Creates an API token for the caller (session only: 403 when authenticated by an API token).
    /// Validates the name (400; duplicate 409), the expiry (1-365 days, default 90; <c>null</c> only with
    /// <see cref="UsersModuleOptions.AllowNonExpiringTokens"/>), the 20-token limit (400) and the scope
    /// (each entry valid, 400, and covered by the caller's permissions, 403). Audits <c>token_created</c>.
    /// </summary>
    public async Task<(string Token, ApiToken ApiToken)> CreateApiTokenAsync(UsersAuthContext caller, CreateApiTokenRequest request)
    {
        if (caller.ApiToken != null)
            throw UsersApiException.Forbidden(ApiTokensCannotCreateTokensMessage);

        // Only cli tokens over HTTP: host tokens come from IApiTokenManager.
        switch (request.Audience.ValueKind)
        {
            case JsonValueKind.Undefined:
                break;
            case JsonValueKind.String when request.Audience.GetString() == ApiTokenAudience.Cli:
                break;
            case JsonValueKind.String when request.Audience.GetString() == ApiTokenAudience.Host:
                throw UsersApiException.BadRequest(HostTokensCreatedByHostMessage);
            default:
                throw UsersApiException.BadRequest(InvalidAudienceMessage);
        }

        // Checked here as well as in CreateApiTokenForAsync so a bad name still wins over a bad expiresInDays.
        var name = request.Name;
        if (name == null || !ApiTokenNameRegex().IsMatch(name))
            throw UsersApiException.BadRequest(ApiTokenNameMessage);

        int? expiresInDays = null;
        var neverExpires = false;
        switch (request.ExpiresInDays.ValueKind)
        {
            case JsonValueKind.Undefined:
                break;
            case JsonValueKind.Null:
                neverExpires = true;
                break;
            default:
                if (request.ExpiresInDays.ValueKind != JsonValueKind.Number || !request.ExpiresInDays.TryGetInt32(out var days))
                    throw UsersApiException.BadRequest(ApiTokenExpiryMessage);
                expiresInDays = days;
                break;
        }

        return await CreateApiTokenForAsync(caller.User, caller.Permissions, new ApiTokenCreateOptions
        {
            Name = name,
            ExpiresInDays = expiresInDays,
            NeverExpires = neverExpires,
            Permissions = request.Permissions,
            Audience = ApiTokenAudience.Cli,
        }, caller.User.Name, caller.User.Id);
    }

    /// <summary>
    /// The creation path shared by <c>POST /tokens</c> and <see cref="IApiTokenManager"/> (contract rules 3-7):
    /// name and expiry (400), permission syntax (400), for <c>host</c> tokens the catalog's <c>host</c> entries
    /// (400; stored with the catalog's spelling), each permission held by <paramref name="grantable"/> (403),
    /// then the name (409) and the 20-token limit (400). Audits <c>token_created</c> as <paramref name="actorName"/>.
    /// </summary>
    internal async Task<(string Token, ApiToken ApiToken)> CreateApiTokenForAsync(User owner, IReadOnlyList<string> grantable,
        ApiTokenCreateOptions options, string actorName, string? actorId, ICliPermissionCatalog? catalog = null)
    {
        // Also checked by CreateApiTokenAsync before it parses the body (keeps the HTTP error order).
        var name = options.Name;
        if (name == null || !ApiTokenNameRegex().IsMatch(name))
            throw UsersApiException.BadRequest(ApiTokenNameMessage);

        var now = Now();
        long? expiresAt;
        if (options.NeverExpires)
        {
            if (options.ExpiresInDays != null)
                throw UsersApiException.BadRequest(ExpiryConflictMessage);
            if (!_options.AllowNonExpiringTokens)
                throw UsersApiException.BadRequest("non-expiring tokens are not allowed");
            expiresAt = null;
        }
        else
        {
            var days = options.ExpiresInDays ?? DefaultApiTokenExpiryDays;
            if (days < 1 || days > MaxApiTokenExpiryDays)
                throw UsersApiException.BadRequest(ApiTokenExpiryMessage);
            expiresAt = now + days * DayMs;
        }

        List<string>? permissions = null;
        if (options.Permissions != null)
            permissions = UsersValidation.Permissions([.. options.Permissions])!;

        if (options.Audience == ApiTokenAudience.Host)
        {
            if (permissions == null || permissions.Count == 0)
                throw UsersApiException.BadRequest(HostTokensNeedPermissionsMessage);
            permissions = permissions
                .Select(p => catalog?.Find(p) is { Surface: CliPermissionSurface.Host } entry
                    ? entry.Name
                    : throw UsersApiException.BadRequest(NotAHostPermissionMessagePrefix + p))
                .Distinct()
                .ToList();
        }

        if (permissions != null)
        {
            foreach (var p in permissions)
            {
                if (!PermissionMatcher.HasPermission(grantable, p))
                    throw UsersApiException.Forbidden($"forbidden: cannot grant {p}");
            }
        }

        await _tokenGate.WaitAsync();
        try
        {
            var existing = await _apiTokens.GetTokensAsync(owner.Id);
            if (existing.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw UsersApiException.Conflict($"token '{name}' already exists");
            if (existing.Count(t => !t.IsExpired(now)) >= MaxApiTokensPerUser)
                throw UsersApiException.BadRequest($"a user may have at most {MaxApiTokensPerUser} tokens");

            var token = GenerateApiToken();
            var apiToken = await _apiTokens.CreateTokenAsync(new ApiToken
            {
                Id = Guid.NewGuid().ToString(),
                UserId = owner.Id,
                Name = name,
                TokenHash = HashToken(token),
                CreatedAt = now,
                ExpiresAt = expiresAt,
                Permissions = permissions,
                Audience = options.Audience,
            });

            await AuditAsync(AuditEvents.TokenCreated, owner.Name, $"{apiToken.Name} ({apiToken.Id})",
                actorName, new AuditMetadata { TokenId = apiToken.Id, TokenName = apiToken.Name },
                owner.Id, actorId);
            await Events.TokenAsync(UsersEvents.TokenCreated, apiToken, actorName);
            return (token, apiToken);
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    /// <summary>
    /// Revokes a token: its owner, or a caller with <paramref name="canRevokeAny"/> (<c>tokens:revoke</c>).
    /// Unknown tokens and other users' tokens without the permission → 404. Audits <c>token_revoked</c>
    /// and closes the sockets opened with the token (4401).
    /// </summary>
    public async Task RevokeApiTokenAsync(UsersAuthContext caller, string id, bool canRevokeAny)
    {
        var token = await _apiTokens.GetTokenAsync(id);
        if (token == null || (token.UserId != caller.User.Id && !canRevokeAny))
            throw UsersApiException.NotFound("token not found");

        var ownerName = token.UserId == caller.User.Id
            ? caller.User.Name
            : (await _userStore.GetUserAsync(token.UserId))?.Name ?? token.UserId;
        await RevokeApiTokenCoreAsync(token, ownerName, caller.User.Name, caller.User.Id);
    }

    /// <summary>Deletes a token found by the caller, audits <c>token_revoked</c>, publishes the event and closes its sockets.</summary>
    internal async Task RevokeApiTokenCoreAsync(ApiToken token, string ownerName, string actorName, string? actorId)
    {
        await _apiTokens.DeleteTokenAsync(token.Id);
        await AuditAsync(AuditEvents.TokenRevoked, ownerName, $"{token.Name} ({token.Id})", actorName,
            new AuditMetadata { TokenId = token.Id, TokenName = token.Name }, token.UserId, actorId);
        await Events.TokenAsync(UsersEvents.TokenRevoked, token, actorName);

        NotifyApiTokensChanged();
        await CloseEndedSessionSocketsAsync();
    }

    /// <summary>Deletes every token of a user (user deletion) and closes the sockets opened with them.</summary>
    public async Task DeleteUserApiTokensAsync(string userId, string? actor = null)
    {
        var tokens = await _apiTokens.GetTokensAsync(userId);
        await _apiTokens.DeleteUserTokensAsync(userId);
        foreach (var token in tokens)
            await Events.TokenAsync(UsersEvents.TokenRevoked, token, actor);
        NotifyApiTokensChanged();
        await CloseEndedSessionSocketsAsync();
    }

    /// <summary>Open shells re-validate their identity (token shells close when the token ended).</summary>
    private void NotifyApiTokensChanged() => _shells?.RequestRecheck();

    // -------------------------------------------------------------------------
    // Audit
    // -------------------------------------------------------------------------

    /// <summary>Logs an audit entry; username and details are sanitized (no control characters).</summary>
    public Task AuditAsync(string @event, string username, string? details = null, string? actor = null,
        AuditMetadata? metadata = null, string? userId = null, string? actorId = null, string? target = null,
        Dictionary<string, object?>? properties = null) =>
        _auditStore.LogAsync(new AuditEntry
        {
            Id = Guid.NewGuid().ToString(),
            Timestamp = Now(),
            Event = @event,
            Username = UsersValidation.Sanitize(username, 256),
            UserId = userId,
            Details = details == null ? null : UsersValidation.Sanitize(details),
            Actor = actor == null ? null : UsersValidation.Sanitize(actor, 256),
            ActorId = actorId,
            Target = target == null ? null : UsersValidation.Sanitize(target, 256),
            Properties = properties,
            Metadata = metadata,
        });
}

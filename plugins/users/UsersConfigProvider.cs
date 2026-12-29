using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;

namespace Qodalis.Server.Plugin.Users;

/// <summary>
/// <c>users</c>: sessions, lockout and passwords, changeable at runtime (read on every sign-in, request and password
/// change); how the plugin protects the server is read-only.
/// </summary>
public static class UsersConfigProvider
{
    private const long Minute = 60_000;
    private const long Day = 86_400_000;

    public static QdStoredConfigProvider Create(UsersModuleOptions options, Action? onServerAccessChanged = null)
    {
        var sessionTimeout = QdConfigValues.FormatDuration(options.EffectiveSessionTimeoutMs);
        var maxSessionLifetime = QdConfigValues.FormatDuration(options.EffectiveMaxSessionLifetimeMs);
        var lockout = QdConfigValues.FormatDuration(options.LockoutMs);
        var maxLoginAttempts = options.MaxLoginAttempts;
        var principalCacheSeconds = options.PrincipalCacheSeconds;
        var minPasswordLength = options.MinPasswordLength;
        var serverAccess = options.ServerAccessPermission ?? string.Empty;

        static long Ms(JsonNode? value, string fallback) =>
            QdConfigValues.ParseDuration(value) ?? QdConfigValues.ParseDuration(fallback)!.Value;
        static string? Whole(JsonNode value) => QdConfigValues.IsInteger(value) ? null : "must be a whole number";
        static QdConfigSettingDefinition ReadOnly(string key, string label, string description, JsonNode value) => new()
        {
            Key = key,
            Label = label,
            Description = description,
            Type = QdConfigValues.AsBoolean(value) != null ? QdConfigEntryTypes.Boolean : QdConfigEntryTypes.String,
            Mutable = false,
            RequiresRestart = true,
            Default = value,
        };

        var signIn = options.GuardOnly ? "guard-only" : options.UsesExternalAuth ? "external" : "users";
        return new UsersProvider(new QdStoredConfigProviderOptions
        {
            Id = "users",
            Title = "Users",
            Description = "Sign-in sessions, lockout and passwords of the users plugin",
            Order = 70,
            Sections =
            [
                new QdConfigSectionDefinition
                {
                    Id = "sessions",
                    Title = "Sessions",
                    Settings =
                    [
                        new QdConfigSettingDefinition
                        {
                            Key = "sessionTimeout", Label = "Idle timeout", Description = "A session without activity for this long ends",
                            Type = QdConfigEntryTypes.Duration, Default = sessionTimeout,
                            Validation = new QdConfigValidation { Min = Minute, Max = 30 * Day },
                            Apply = value => options.SessionTimeoutMs = Ms(value, sessionTimeout),
                        },
                        new QdConfigSettingDefinition
                        {
                            Key = "maxSessionLifetime", Label = "Maximum lifetime", Description = "A session ends this long after sign-in, whatever its activity",
                            Type = QdConfigEntryTypes.Duration, Default = maxSessionLifetime,
                            Validation = new QdConfigValidation { Min = Minute, Max = 365 * Day },
                            Apply = value => options.MaxSessionLifetimeMs = Ms(value, maxSessionLifetime),
                        },
                        new QdConfigSettingDefinition
                        {
                            Key = "principalCacheSeconds", Label = "Permissions kept in memory (seconds)",
                            Description = "How long a copy keeps the permissions of a signed-in user before it reads them again (0 reads them on every request, at most 60). With the memory event transport another copy honours a removed session this long",
                            Type = QdConfigEntryTypes.Number, Default = principalCacheSeconds,
                            Validation = new QdConfigValidation { Min = 0, Max = Qodalis.Server.Plugin.Users.Services.AuthService.MaxPrincipalCacheSeconds },
                            Validate = Whole,
                            Apply = value => options.PrincipalCacheSeconds = QdConfigValues.AsNumber(value) is { } n ? (int)n : principalCacheSeconds,
                        },
                    ],
                },
                new QdConfigSectionDefinition
                {
                    Id = "security",
                    Title = "Lockout and passwords",
                    Settings =
                    [
                        new QdConfigSettingDefinition
                        {
                            Key = "maxLoginAttempts", Label = "Failed sign-ins before lockout", Description = "Consecutive failures that lock an account",
                            Type = QdConfigEntryTypes.Number, Default = maxLoginAttempts,
                            Validation = new QdConfigValidation { Min = 1, Max = 100 },
                            Validate = Whole,
                            Apply = value => options.MaxLoginAttempts = QdConfigValues.AsNumber(value) is { } n ? (int)n : maxLoginAttempts,
                        },
                        new QdConfigSettingDefinition
                        {
                            Key = "lockout", Label = "Lockout", Description = "How long a locked account stays locked (also the window failures are counted in)",
                            Type = QdConfigEntryTypes.Duration, Default = lockout,
                            Validation = new QdConfigValidation { Min = 1000, Max = Day },
                            Apply = value => options.LockoutMs = Ms(value, lockout),
                        },
                        new QdConfigSettingDefinition
                        {
                            Key = "minPasswordLength", Label = "Minimum password length", Description = "Applies to new passwords",
                            Type = QdConfigEntryTypes.Number, Default = minPasswordLength,
                            Validation = new QdConfigValidation { Min = 1, Max = 1024 },
                            Validate = Whole,
                            Apply = value => options.MinPasswordLength = QdConfigValues.AsNumber(value) is { } n ? (int)n : minPasswordLength,
                        },
                    ],
                },
                new QdConfigSectionDefinition
                {
                    Id = "serverAccess",
                    Title = "Server access",
                    Settings =
                    [
                        new QdConfigSettingDefinition
                        {
                            Key = "serverAccessPermission", Placeholder = "app:access", Choices = new QdConfigChoicesDeclaration { Provider = "permissions", AllowCustom = true }, Label = "Server access permission",
                            Description = "Signed-in accounts without this permission can only sign out, change their password and manage their own tokens; empty: every account can use the server",
                            Type = QdConfigEntryTypes.String, Default = serverAccess,
                            Apply = value =>
                            {
                                options.ServerAccessPermission = QdConfigValues.AsString(value)?.Trim() is { Length: > 0 } v ? v : null;
                                onServerAccessChanged?.Invoke();
                            },
                        },
                    ],
                },
                new QdConfigSectionDefinition
                {
                    Id = "access",
                    Title = "Access",
                    Description = "Set in code",
                    Settings =
                    [
                        ReadOnly("protectServer", "Protects the server", "Every route and socket needs a users session", options.ProtectServer),
                        ReadOnly("signIn", "Sign-in", "users: the plugin's accounts; external: the host's auth adapter; guard-only: tokens only", signIn),
                        ReadOnly("allowNonExpiringTokens", "Non-expiring tokens", "API tokens may never expire", options.AllowNonExpiringTokens),
                        ReadOnly("apiTokensWithExternalAuth", "Tokens with external sign-in", "API tokens accepted beside the host's adapter", options.ApiTokensWithExternalAuth),
                        ReadOnly("usersReadOnly", "Users managed by the host", "User writes answer 501", options.UsersReadOnly),
                        ReadOnly("groupsReadOnly", "Groups managed by the host", "Group writes answer 501", options.GroupsReadOnly),
                    ],
                },
            ],
        });
    }

    /// <summary>
    /// R7: a caller may only set <c>serverAccessPermission</c> to a permission they hold themselves (clearing it is always
    /// allowed), so nobody locks themselves out by naming a permission they lack.
    /// </summary>
    private sealed class UsersProvider(QdStoredConfigProviderOptions options) : QdStoredConfigProvider(options)
    {
        public override async Task<IReadOnlyDictionary<string, string>> ValidateAsync(string sectionId,
            IReadOnlyDictionary<string, JsonNode?> changes, QdConfigContext context, CancellationToken cancellationToken = default)
        {
            var errors = new Dictionary<string, string>(await base.ValidateAsync(sectionId, changes, context, cancellationToken));
            if (sectionId == "serverAccess" && !errors.ContainsKey("serverAccessPermission")
                && changes.TryGetValue("serverAccessPermission", out var value)
                && QdConfigValues.AsString(value)?.Trim() is { Length: > 0 } permission
                && !context.HasPermission(permission))
                errors["serverAccessPermission"] = "you do not hold this permission yourself";
            return errors;
        }
    }
}

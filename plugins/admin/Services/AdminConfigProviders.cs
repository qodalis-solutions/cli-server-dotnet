using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>The admin plugin's config providers: <c>auth</c> (read-only), <c>logs</c> and <c>console</c>.</summary>
public static class AdminConfigProviders
{
    /// <summary>How the Console signs users in: <c>password</c>, <c>users</c> or <c>external</c>.</summary>
    public static readonly IReadOnlyList<string> SignInModes = ["password", "users", "external"];

    /// <summary>
    /// <c>auth</c> (read-only): how the Qodalis Console signs users in: the mode, the static admin's username, whether the
    /// default credentials or an explicit JWT secret are in use, the token lifetime and the host's sign-in URL. Never a
    /// password or the secret itself.
    /// </summary>
    public static IQdConfigProvider Auth(AdminConfig config, Func<string> mode) => new AuthProvider(config, mode);

    private sealed class AuthProvider(AdminConfig config, Func<string> mode) : IQdConfigProvider
    {
        public string Id => "auth";
        public string Title => "Authentication";
        public string? Description => "How the Qodalis Console signs users in (read-only)";
        public int Order => 10;
        public QdConfigProviderStorage? Storage => new() { Kind = QdConfigStorageKinds.Options, Description = "Read from the admin plugin's options" };

        public Task<IReadOnlyList<QdConfigSection>> GetSectionsAsync(QdConfigContext context, CancellationToken cancellationToken = default)
        {
            var current = mode();
            static string SourceOf(string variable) =>
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)) ? QdConfigSources.Environment : QdConfigSources.Default;
            IReadOnlyList<QdConfigSection> sections =
            [
                new()
                {
                    Id = "admin",
                    Title = "Qodalis Console",
                    Entries =
                    [
                        new()
                        {
                            Key = "mode", Label = "Sign-in mode",
                            Description = "password: the static admin credentials; users: the users plugin's accounts; external: the host application signs users in",
                            Type = QdConfigEntryTypes.Enum, Value = current,
                            Validation = new QdConfigValidation { Options = SignInModes.ToList() },
                        },
                        new()
                        {
                            Key = "username", Label = "Admin username", Description = "The static admin (password mode)",
                            Type = QdConfigEntryTypes.String, Value = config.Username, Source = SourceOf("QD_ADMIN_USERNAME"),
                        },
                        new()
                        {
                            Key = "defaultCredentials", Label = "Default credentials",
                            Description = "The well-known admin / admin credentials are in effect (password mode)",
                            Type = QdConfigEntryTypes.Boolean, Value = current == "password" && config.UsesDefaultCredentials(),
                        },
                        new()
                        {
                            Key = "jwtSecretConfigured", Label = "JWT secret set",
                            Description = "Whether JWT secret is explicitly set (otherwise random per start)",
                            Type = QdConfigEntryTypes.Boolean,
                            Value = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QD_ADMIN_JWT_SECRET")),
                            Source = SourceOf("QD_ADMIN_JWT_SECRET"),
                        },
                        new()
                        {
                            Key = "jwtExpiry", Label = "Token lifetime", Description = "How long a Console sign-in lasts (password mode)",
                            Type = QdConfigEntryTypes.Duration, Value = QdConfigValues.FormatDuration(config.JwtExpiry),
                        },
                        new()
                        {
                            Key = "signInUrl", Label = "Sign-in URL", Description = "Where the host application signs users in (external mode)",
                            Type = QdConfigEntryTypes.String, Value = config.SignInUrl is { } url ? JsonValue.Create(url) : null,
                        },
                    ],
                },
            ];
            return Task.FromResult(sections);
        }
    }

    /// <summary><c>logs</c>: the admin log buffer (what the Console's Logs page and the logs socket show), changeable at runtime.</summary>
    public static QdStoredConfigProvider Logs(LogRingBuffer buffer)
    {
        var capacity = buffer.Capacity;
        var minLevel = buffer.MinLevel;
        return new QdStoredConfigProvider(new QdStoredConfigProviderOptions
        {
            Id = "logs",
            Title = "Logs",
            Description = "The log buffer of the Qodalis Console",
            Order = 80,
            Sections =
            [
                new QdConfigSectionDefinition
                {
                    Id = "buffer",
                    Title = "Log buffer",
                    Settings =
                    [
                        new QdConfigSettingDefinition
                        {
                            Key = "capacity", Label = "Entries kept", Description = "How many log entries the server keeps in memory (the newest)",
                            Type = QdConfigEntryTypes.Number, Default = capacity,
                            Validation = new QdConfigValidation { Min = LogRingBuffer.MinCapacity, Max = LogRingBuffer.MaxCapacity },
                            Validate = value => QdConfigValues.IsInteger(value) ? null : "must be a whole number",
                            Apply = value => buffer.Resize(QdConfigValues.AsNumber(value) is { } n ? (int)n : capacity),
                        },
                        new QdConfigSettingDefinition
                        {
                            Key = "minLevel", Label = "Lowest level", Description = "Entries below this level are neither kept nor streamed",
                            Type = QdConfigEntryTypes.Enum, Default = minLevel,
                            Validation = new QdConfigValidation { Options = LogRingBuffer.Levels.ToList() },
                            Apply = value => buffer.MinLevel = QdConfigValues.AsString(value) ?? minLevel,
                        },
                    ],
                },
            ],
        });
    }

    /// <summary>The most pages the <c>console</c> provider's <c>hiddenPages</c> holds.</summary>
    public const int ConsoleHiddenPagesMax = 100;

    /// <summary>
    /// <c>console</c>: settings of the Qodalis Console for every user. One section, <c>navigation</c>, with
    /// <c>hiddenPages</c>: the Console pages (plugin ids) left out of the left menu; they stay reachable from the Plugins
    /// page and by their address. At most 100 ids, each 1 to 100 characters of <c>[A-Za-z0-9._-]</c>; the stored array
    /// is kept as sent, duplicates are removed when it is read (<see cref="ConsoleConfigProvider.HiddenPages"/>).
    /// </summary>
    public static ConsoleConfigProvider Console(bool redirectRootByDefault = false) => new(redirectRootByDefault);

    /// <summary>The <c>console</c> config provider.</summary>
    public sealed class ConsoleConfigProvider(bool redirectRootByDefault = false) : QdStoredConfigProvider(Options(redirectRootByDefault))
    {
        private static QdConfigSettingDefinition PageSetting(string key, string label, string description) => new()
        {
            Key = key, Label = label,
            Description = $"{description} One HTML document; the tokens {{{{path}}}}, {{{{status}}}}, {{{{serverName}}}} and {{{{homeUrl}}}} are filled in (escaped). At most 256 KB; no script, iframe, object, embed, base, http-equiv or on... attributes. Empty: the built-in page.",
            Type = QdConfigEntryTypes.String, Default = null, Editor = "html",
            Validate = value => value is JsonValue v && v.TryGetValue<string>(out var text) ? (text.Length == 0 ? null : Qodalis.Server.ErrorPages.QdErrorPageText.Refusal(text)) : "must be text",
        };

        private static QdStoredConfigProviderOptions Options(bool redirectRootByDefault) => new()
        {
            Id = "console",
            Title = "Qodalis Console",
            Description = "Settings of the Qodalis Console for every user",
            Order = 85,
            Sections =
            [
                new QdConfigSectionDefinition
                {
                    Id = "navigation",
                    Title = "Navigation",
                    Settings =
                    [
                        new QdConfigSettingDefinition
                        {
                            Key = "hiddenPages", Label = "Pages hidden from the menu",
                            Description = "Console pages (plugin ids) left out of the left menu for every user; they stay reachable from the Plugins page and by their address",
                            Type = QdConfigEntryTypes.StringList, Default = new JsonArray(),
                            Choices = new QdConfigChoicesDeclaration { Provider = "console-pages", AllowCustom = true },
                            Validation = new QdConfigValidation { Max = ConsoleHiddenPagesMax, Pattern = "^[A-Za-z0-9._-]+$" },
                            Validate = value =>
                            {
                                if (value is not JsonArray ids) return null;
                                var texts = ids.Select(id => id is JsonValue v && v.TryGetValue<string>(out var text) ? text : null).OfType<string>().ToList();
                                // Explicit (the pattern already rejects it): a trailing newline must never pass
                                if (texts.Any(t => t.AsSpan().IndexOfAny('\r', '\n') >= 0)) return "ids must not contain line breaks";
                                return texts.Any(t => t.Length is < 1 or > 100) ? "each id must be 1 to 100 characters" : null;
                            },
                        },
                    ],
                },
                new QdConfigSectionDefinition
                {
                    Id = "address",
                    Title = "Address",
                    Settings =
                    [
                        new QdConfigSettingDefinition
                        {
                            Key = "redirectRoot", Label = "Open the Console at the server's address",
                            Description = "For a server that only serves the Console: its root address (/) redirects to the Console.",
                            Type = QdConfigEntryTypes.Boolean, Default = redirectRootByDefault,
                        },
                    ],
                },
                new QdConfigSectionDefinition
                {
                    Id = "errorPages",
                    Title = "Error pages",
                    Description = "The pages the server answers itself in a browser: an address nobody serves, no access, an error and maintenance. Under /api and /ws, and for requests that do not accept HTML, the answers stay JSON.",
                    Settings =
                    [
                        PageSetting("notFound", "404 Not found", "Shown for an address nobody serves."),
                        PageSetting("noAccess", "403 No access", "Shown when the server refuses the visitor."),
                        PageSetting("serverError", "500 Something went wrong", "Shown when a request fails; it never shows the cause."),
                        PageSetting("maintenancePage", "503 Maintenance", "Shown to every site and unmatched address while Maintenance is on."),
                        new QdConfigSettingDefinition
                        {
                            Key = "maintenance", Label = "Maintenance",
                            Description = "While on, every site and unmatched address answers 503 with Retry-After; /qd, /api and /ws keep working.",
                            Type = QdConfigEntryTypes.Boolean, Default = false,
                        },
                    ],
                },
            ],
        };

        /// <summary>Whether <c>GET</c> and <c>HEAD</c> of the root address redirect to the Console now (the stored setting, else the builder's default).</summary>
        public bool RedirectRoot() => QdConfigValues.AsBoolean(GetValue("address", "redirectRoot")) ?? false;

        /// <summary>The customized page of a kind now (the stored setting, else the builder's default), or null for the built-in one.</summary>
        public string? ErrorPage(Qodalis.Server.ErrorPages.QdErrorPageStatus status) =>
            QdConfigValues.AsString(GetValue("errorPages", Qodalis.Server.ErrorPages.QdErrorPageText.SettingOf(status))) is { } html && !string.IsNullOrWhiteSpace(html) ? html : null;

        /// <summary>Whether maintenance is on now.</summary>
        public bool Maintenance() => QdConfigValues.AsBoolean(GetValue("errorPages", "maintenance")) ?? false;

        /// <summary>The ids hidden now (duplicates removed).</summary>
        public HashSet<string> HiddenPages() =>
            GetValue("navigation", "hiddenPages") is JsonArray ids
                ? ids.Select(id => id is JsonValue v && v.TryGetValue<string>(out var text) ? text : null).OfType<string>().ToHashSet(StringComparer.Ordinal)
                : [];
    }
}

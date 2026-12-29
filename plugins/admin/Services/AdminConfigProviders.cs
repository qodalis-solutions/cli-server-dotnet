using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;

namespace Qodalis.Cli.Plugin.Admin.Services;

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
    public static ICliConfigProvider Auth(AdminConfig config, Func<string> mode) => new AuthProvider(config, mode);

    private sealed class AuthProvider(AdminConfig config, Func<string> mode) : ICliConfigProvider
    {
        public string Id => "auth";
        public string Title => "Authentication";
        public string? Description => "How the Qodalis Console signs users in (read-only)";
        public int Order => 10;
        public CliConfigProviderStorage? Storage => new() { Kind = CliConfigStorageKinds.Options, Description = "Read from the admin plugin's options" };

        public Task<IReadOnlyList<CliConfigSection>> GetSectionsAsync(CliConfigContext context, CancellationToken cancellationToken = default)
        {
            var current = mode();
            static string SourceOf(string variable) =>
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)) ? CliConfigSources.Environment : CliConfigSources.Default;
            IReadOnlyList<CliConfigSection> sections =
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
                            Type = CliConfigEntryTypes.Enum, Value = current,
                            Validation = new CliConfigValidation { Options = SignInModes.ToList() },
                        },
                        new()
                        {
                            Key = "username", Label = "Admin username", Description = "The static admin (password mode)",
                            Type = CliConfigEntryTypes.String, Value = config.Username, Source = SourceOf("QCLI_ADMIN_USERNAME"),
                        },
                        new()
                        {
                            Key = "defaultCredentials", Label = "Default credentials",
                            Description = "The well-known admin / admin credentials are in effect (password mode)",
                            Type = CliConfigEntryTypes.Boolean, Value = current == "password" && config.UsesDefaultCredentials(),
                        },
                        new()
                        {
                            Key = "jwtSecretConfigured", Label = "JWT secret set",
                            Description = "Whether JWT secret is explicitly set (otherwise random per start)",
                            Type = CliConfigEntryTypes.Boolean,
                            Value = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QCLI_ADMIN_JWT_SECRET")),
                            Source = SourceOf("QCLI_ADMIN_JWT_SECRET"),
                        },
                        new()
                        {
                            Key = "jwtExpiry", Label = "Token lifetime", Description = "How long a Console sign-in lasts (password mode)",
                            Type = CliConfigEntryTypes.Duration, Value = CliConfigValues.FormatDuration(config.JwtExpiry),
                        },
                        new()
                        {
                            Key = "signInUrl", Label = "Sign-in URL", Description = "Where the host application signs users in (external mode)",
                            Type = CliConfigEntryTypes.String, Value = config.SignInUrl is { } url ? JsonValue.Create(url) : null,
                        },
                    ],
                },
            ];
            return Task.FromResult(sections);
        }
    }

    /// <summary><c>logs</c>: the admin log buffer (what the Console's Logs page and the logs socket show), changeable at runtime.</summary>
    public static CliStoredConfigProvider Logs(LogRingBuffer buffer)
    {
        var capacity = buffer.Capacity;
        var minLevel = buffer.MinLevel;
        return new CliStoredConfigProvider(new CliStoredConfigProviderOptions
        {
            Id = "logs",
            Title = "Logs",
            Description = "The log buffer of the Qodalis Console",
            Order = 80,
            Sections =
            [
                new CliConfigSectionDefinition
                {
                    Id = "buffer",
                    Title = "Log buffer",
                    Settings =
                    [
                        new CliConfigSettingDefinition
                        {
                            Key = "capacity", Label = "Entries kept", Description = "How many log entries the server keeps in memory (the newest)",
                            Type = CliConfigEntryTypes.Number, Default = capacity,
                            Validation = new CliConfigValidation { Min = LogRingBuffer.MinCapacity, Max = LogRingBuffer.MaxCapacity },
                            Validate = value => CliConfigValues.IsInteger(value) ? null : "must be a whole number",
                            Apply = value => buffer.Resize(CliConfigValues.AsNumber(value) is { } n ? (int)n : capacity),
                        },
                        new CliConfigSettingDefinition
                        {
                            Key = "minLevel", Label = "Lowest level", Description = "Entries below this level are neither kept nor streamed",
                            Type = CliConfigEntryTypes.Enum, Default = minLevel,
                            Validation = new CliConfigValidation { Options = LogRingBuffer.Levels.ToList() },
                            Apply = value => buffer.MinLevel = CliConfigValues.AsString(value) ?? minLevel,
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
    public static ConsoleConfigProvider Console() => new();

    /// <summary>The <c>console</c> config provider.</summary>
    public sealed class ConsoleConfigProvider() : CliStoredConfigProvider(Options())
    {
        private static CliStoredConfigProviderOptions Options() => new()
        {
            Id = "console",
            Title = "Qodalis Console",
            Description = "Settings of the Qodalis Console for every user",
            Order = 85,
            Sections =
            [
                new CliConfigSectionDefinition
                {
                    Id = "navigation",
                    Title = "Navigation",
                    Settings =
                    [
                        new CliConfigSettingDefinition
                        {
                            Key = "hiddenPages", Label = "Pages hidden from the menu",
                            Description = "Console pages (plugin ids) left out of the left menu for every user; they stay reachable from the Plugins page and by their address",
                            Type = CliConfigEntryTypes.StringList, Default = new JsonArray(),
                            Choices = new CliConfigChoicesDeclaration { Provider = "console-pages", AllowCustom = true },
                            Validation = new CliConfigValidation { Max = ConsoleHiddenPagesMax, Pattern = "^[A-Za-z0-9._-]+$" },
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
            ],
        };

        /// <summary>The ids hidden now (duplicates removed).</summary>
        public HashSet<string> HiddenPages() =>
            GetValue("navigation", "hiddenPages") is JsonArray ids
                ? ids.Select(id => id is JsonValue v && v.TryGetValue<string>(out var text) ? text : null).OfType<string>().ToHashSet(StringComparer.Ordinal)
                : [];
    }
}

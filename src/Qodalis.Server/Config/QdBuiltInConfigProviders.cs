using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Memory;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Security;

namespace Qodalis.Server.Config;

/// <summary>
/// <c>server</c> (read-only): the server process: platform, .NET version, server version, environment, process id, host
/// name, operating system, start time and uptime.
/// </summary>
public sealed class QdServerConfigProvider : IQdConfigProvider
{
    private readonly DateTimeOffset _startedAt;
    private readonly string _version;
    private readonly Func<string?> _environment;

    public QdServerConfigProvider(string? version = null, Func<string?>? environment = null, DateTimeOffset? startedAt = null)
    {
        _version = version ?? ServerVersion;
        _environment = environment ?? (() => Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
                                             ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"));
        _startedAt = startedAt ?? new DateTimeOffset(Process.GetCurrentProcess().StartTime.ToUniversalTime(), TimeSpan.Zero);
    }

    /// <summary>The version of the Qodalis.Server package.</summary>
    public static string ServerVersion
    {
        get
        {
            var assembly = typeof(QdServerConfigProvider).Assembly;
            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return informational?.Split('+')[0] ?? assembly.GetName().Version?.ToString() ?? "0.0.0";
        }
    }

    public string Id => "server";
    public string Title => "Server";
    public string? Description => "The server process (read-only)";
    public int Order => 0;
    public QdConfigProviderStorage? Storage => new() { Kind = QdConfigStorageKinds.Runtime, Description = "Read from the running server process" };

    public Task<IReadOnlyList<QdConfigSection>> GetSectionsAsync(QdConfigContext context, CancellationToken cancellationToken = default)
    {
        var uptimeSeconds = Math.Max(0, Math.Floor((DateTimeOffset.UtcNow - _startedAt).TotalSeconds));
        var environment = _environment();
        IReadOnlyList<QdConfigSection> sections =
        [
            new()
            {
                Id = "runtime",
                Title = "Runtime",
                Entries =
                [
                    new() { Key = "platform", Label = "Platform", Description = "Server platform", Type = QdConfigEntryTypes.String, Value = "dotnet" },
                    new() { Key = "platformVersion", Label = "Platform version", Description = ".NET version", Type = QdConfigEntryTypes.String, Value = Environment.Version.ToString() },
                    new() { Key = "version", Label = "Server version", Description = "Version of Qodalis.Server", Type = QdConfigEntryTypes.String, Value = _version },
                    new()
                    {
                        Key = "environment", Label = "Environment", Description = "ASPNETCORE_ENVIRONMENT", Type = QdConfigEntryTypes.String,
                        Value = environment ?? "Production",
                        Source = environment != null ? QdConfigSources.Environment : QdConfigSources.Default,
                    },
                    new() { Key = "pid", Label = "Process id", Description = "Process ID", Type = QdConfigEntryTypes.Number, Value = Environment.ProcessId },
                    new() { Key = "hostname", Label = "Host name", Description = "Name of the machine", Type = QdConfigEntryTypes.String, Value = Environment.MachineName },
                    new() { Key = "os", Label = "Operating system", Description = "OS platform and architecture", Type = QdConfigEntryTypes.String, Value = $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}" },
                    new() { Key = "startedAt", Label = "Started at", Description = "When the server started (UTC)", Type = QdConfigEntryTypes.String, Value = _startedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") },
                    new() { Key = "uptime", Label = "Uptime", Description = "Time since the server started", Type = QdConfigEntryTypes.Duration, Value = QdConfigValues.FormatDuration(uptimeSeconds * 1000) },
                ],
            },
        ];
        return Task.FromResult(sections);
    }
}

/// <summary>Which environment variables and configuration keys the <c>host</c> provider shows (<c>qd.ConfigureConfig</c>).</summary>
public sealed class QdHostEnvironmentOptions
{
    /// <summary>
    /// The names shown by default: the server's own (<c>QD_*</c>, <c>Qd:*</c>) and a few harmless ones. Everything
    /// else (PATH, session ids, socket paths, cloud credentials, connection strings, ...) stays out unless allowed.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultAllow =
    [
        "QD_*", "Qd:*", "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT", "ASPNETCORE_URLS", "ASPNETCORE_HTTP_PORTS",
        "ASPNETCORE_HTTPS_PORTS", "PORT", "HOST", "TZ", "LANG", "Urls", "AllowedHosts", "Logging:*",
    ];

    /// <summary>Further names to show, besides <see cref="DefaultAllow"/>; <c>*</c> matches any run of characters.</summary>
    public List<string> Allow { get; set; } = [];

    /// <summary>
    /// Names to show instead of <see cref="DefaultAllow"/> (and <see cref="Allow"/>): replaces it entirely, so
    /// <c>["*"]</c> shows every variable and key. Values that look secret are masked either way.
    /// </summary>
    public List<string>? Include { get; set; }

    /// <summary>Names to leave out, applied after the allowed ones.</summary>
    public List<string> Exclude { get; set; } = [];

    /// <summary>Further names whose values are secrets (masked), besides the built-in rule.</summary>
    public List<string> Secrets { get; set; } = [];
}

/// <summary>A server option the <c>host</c> provider lists.</summary>
public sealed record QdHostOption(string Key, string? Label, string? Description, JsonNode? Value);

/// <summary>
/// <c>host</c> (read-only): the host's configuration. Section <c>options</c>: the options the server was created with;
/// <c>environment</c>: the allowed process environment variables; <c>configuration</c>: the allowed keys of the host's
/// <see cref="IConfiguration"/> (appsettings, user secrets, command line, ...; the keys of environment variables are in
/// <c>environment</c>). Only <see cref="QdHostEnvironmentOptions.DefaultAllow"/> plus
/// <see cref="QdHostEnvironmentOptions.Allow"/> are listed, or <see cref="QdHostEnvironmentOptions.Include"/>. Secrets
/// are masked (<c>value: null</c>, <c>isSet: true</c>; see <see cref="IsSecret"/>).
/// </summary>
public sealed class QdHostConfigProvider : IQdConfigProvider
{
    /// <summary>
    /// Names treated as secrets: anything with SECRET, PASS (PASSWORD, PASSWD, PASSPHRASE), PWD_, TOKEN, KEY, SESSION,
    /// CREDENTIAL, AUTH, PRIVATE, CONN (CONNECTION, ConnectionStrings:*), DSN, COOKIE, SALT, SIGNATURE or CERT in it,
    /// anywhere and in any case. Broad on purpose: a harmless variable masked costs less than a secret shown.
    /// </summary>
    private static readonly Regex SecretName = new(
        "(SECRET|PASS|PWD_|TOKEN|KEY|SESSION|CREDENTIAL|AUTH|PRIVATE|CONN|DSN|COOKIE|SALT|SIGNATURE|CERT)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary><c>scheme://user:password@host</c>: a URL carrying credentials.</summary>
    private static readonly Regex UrlWithCredentials = new(@"^[a-z][a-z0-9+.-]*://[^/\s@]*:[^/\s@]*@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A connection string with a password (<c>Password=...</c>, <c>Pwd=...</c>).</summary>
    private static readonly Regex ConnectionStringPassword = new(@"(^|;)\s*(password|pwd)\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly Func<IEnumerable<QdHostOption>> _options;
    private readonly IConfiguration? _configuration;
    private readonly Func<IDictionary<string, string?>> _environment;
    private readonly List<Regex> _include;
    private readonly List<Regex> _exclude;
    private readonly List<string> _secrets;

    public QdHostConfigProvider(Func<IEnumerable<QdHostOption>> options, IConfiguration? configuration = null,
        QdHostEnvironmentOptions? environment = null, Func<IDictionary<string, string?>>? variables = null)
    {
        _options = options;
        _configuration = configuration;
        var env = environment ?? new QdHostEnvironmentOptions();
        _include = (env.Include ?? [.. QdHostEnvironmentOptions.DefaultAllow, .. env.Allow]).Select(GlobToRegex).ToList();
        _exclude = env.Exclude.Select(GlobToRegex).ToList();
        _secrets = env.Secrets.ToList();
        _environment = variables ?? (() => Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => e.Value as string));
    }

    public string Id => "host";
    public string Title => "Host";
    public string? Description => "Server options, environment variables and configuration (read-only, secrets masked)";
    public int Order => 20;

    /// <summary>
    /// Server options, then the host's configuration sources in the order they apply (later ones override earlier
    /// ones): file names only (<c>appsettings.json</c>, <c>appsettings.Development.json</c>), <c>User secrets</c>,
    /// <c>Environment variables</c>, <c>Command line</c>. Without an <see cref="IConfigurationRoot"/>: server options and
    /// environment variables.
    /// </summary>
    public QdConfigProviderStorage? Storage => _configuration is IConfigurationRoot root
        ? new()
        {
            Kind = QdConfigStorageKinds.Configuration,
            Description = "Server options, environment variables and the host's configuration",
            Sources = ["Server options", .. ConfigurationSources(root)],
        }
        : new()
        {
            Kind = QdConfigStorageKinds.Options,
            Description = "Server options and environment variables",
            Sources = ["Server options", "Environment variables"],
        };

    /// <summary>
    /// The names of a configuration's providers in the order they apply; a name given twice keeps its last place (the
    /// one that wins). In-memory sources (the host's defaults) are left out; a chained configuration is expanded.
    /// </summary>
    public static IReadOnlyList<string> ConfigurationSources(IConfigurationRoot root)
    {
        var names = new List<string>();
        void Add(IConfigurationRoot configuration)
        {
            foreach (var provider in configuration.Providers)
            {
                if (provider is ChainedConfigurationProvider chained)
                {
                    if (chained.Configuration is IConfigurationRoot inner) Add(inner);
                    continue;
                }
                var name = SourceName(provider);
                if (name == null) continue;
                names.Remove(name);
                names.Add(name);
            }
        }
        Add(root);
        return names;
    }

    /// <summary>How a configuration provider is shown: a file by its name only, never its directory; null to leave it out.</summary>
    private static string? SourceName(IConfigurationProvider provider)
    {
        switch (provider)
        {
            case MemoryConfigurationProvider:
                return null;
            case EnvironmentVariablesConfigurationProvider:
                return "Environment variables";
            case CommandLineConfigurationProvider:
                return "Command line";
            case FileConfigurationProvider file:
            {
                var path = file.Source.Path ?? string.Empty;
                var physical = file.Source.FileProvider?.GetFileInfo(path).PhysicalPath ?? path;
                if (physical.Contains("usersecrets", StringComparison.OrdinalIgnoreCase)) return "User secrets";
                var name = Path.GetFileName(path);
                return string.IsNullOrEmpty(name) ? null : name;
            }
            default:
            {
                var type = provider.GetType().Name;
                return type.EndsWith("ConfigurationProvider", StringComparison.Ordinal) && type.Length > "ConfigurationProvider".Length
                    ? type[..^"ConfigurationProvider".Length]
                    : type;
            }
        }
    }

    private static Regex GlobToRegex(string glob) =>
        new("^" + Regex.Escape(glob).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>True when a variable or configuration key holds a secret: by its name, a configured name, or its value (a URL with credentials, a connection string with a password).</summary>
    public static bool IsSecret(string name, string? value, IEnumerable<string>? extra = null)
    {
        if (SecretName.IsMatch(name)) return true;
        if (extra?.Any(pattern => GlobToRegex(pattern).IsMatch(name)) == true) return true;
        return value != null && (UrlWithCredentials.IsMatch(value) || ConnectionStringPassword.IsMatch(value));
    }

    private bool Shown(string name) => _include.Any(r => r.IsMatch(name)) && !_exclude.Any(r => r.IsMatch(name));

    private QdConfigEntry Variable(string name, string? value, string source) =>
        IsSecret(name, value, _secrets)
            ? new QdConfigEntry { Key = name, Type = QdConfigEntryTypes.Secret, IsSet = !string.IsNullOrEmpty(value), Sensitive = true, Source = source }
            : new QdConfigEntry { Key = name, Type = QdConfigEntryTypes.String, Value = value ?? string.Empty, Source = source };

    private static string TypeOf(JsonNode? value) => value switch
    {
        JsonArray => QdConfigEntryTypes.StringList,
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.Number => QdConfigEntryTypes.Number,
        JsonValue v when v.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => QdConfigEntryTypes.Boolean,
        _ => QdConfigEntryTypes.String,
    };

    public Task<IReadOnlyList<QdConfigSection>> GetSectionsAsync(QdConfigContext context, CancellationToken cancellationToken = default)
    {
        var environment = _environment()
            .Where(p => Shown(p.Key))
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => Variable(p.Key, p.Value, QdConfigSources.Environment))
            .ToList();

        var sections = new List<QdConfigSection>
        {
            new()
            {
                Id = "options",
                Title = "Server options",
                Description = "The options the server was created with",
                Entries = _options().Select(o => new QdConfigEntry
                {
                    Key = o.Key,
                    Label = o.Label,
                    Description = o.Description,
                    Type = TypeOf(o.Value),
                    Value = o.Value?.DeepClone(),
                }).ToList(),
            },
            new() { Id = "environment", Title = "Environment variables", Description = "Secrets are masked", Entries = environment },
        };

        if (_configuration is IConfigurationRoot root)
        {
            var entries = new List<QdConfigEntry>();
            foreach (var (key, value) in root.AsEnumerable().OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (value == null || !Shown(key)) continue;
                // The provider that supplies the value: environment variables are listed in their own section
                var provider = root.Providers.Reverse().FirstOrDefault(p => p.TryGet(key, out _));
                if (provider is EnvironmentVariablesConfigurationProvider) continue;
                var source = provider is FileConfigurationProvider ? QdConfigSources.File : QdConfigSources.Default;
                entries.Add(Variable(key, value, source));
            }
            sections.Add(new QdConfigSection
            {
                Id = "configuration",
                Title = "Configuration",
                Description = "The host's IConfiguration (appsettings, user secrets, command line); secrets are masked",
                Entries = entries,
            });
        }
        return Task.FromResult<IReadOnlyList<QdConfigSection>>(sections);
    }
}

/// <summary>How CORS headers are decided.</summary>
public static class QdCorsMode
{
    /// <summary>CORS headers for the allowed origins (the default policy, applied by <c>app.UseCors()</c>) and same-origin.</summary>
    public const string Origins = "origins";
}

/// <summary>The runtime providers of the core: <c>cors</c>, <c>mcp</c> and <c>filesystem</c>.</summary>
public static class QdRuntimeConfigProviders
{
    /// <summary>An origin: <c>http(s)://host[:port]</c> or <c>http(s)://host:*</c> (any port), no path.</summary>
    private static readonly Regex OriginPattern = new(@"^https?://[^\s/:?#]+(:(\d{1,5}|\*))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The first invalid origin of a list, as an error message; null when every one is valid.</summary>
    public static string? InvalidOrigin(JsonNode? value)
    {
        foreach (var origin in QdConfigValues.AsStringList(value) ?? [])
        {
            var match = OriginPattern.Match(origin.Trim().TrimEnd('/'));
            var port = match.Groups[2].Value;
            var valid = match.Success && (port.Length == 0 || port == "*" || int.Parse(port, System.Globalization.CultureInfo.InvariantCulture) <= 65535);
            if (!valid) return $"'{origin}' is not an origin (http(s)://host[:port], or :* for any port)";
        }
        return null;
    }

    /// <summary>
    /// <c>cors</c>: the allowed origins, changeable at runtime. <paramref name="origins"/> is the server's live list
    /// (<see cref="QdServerOptions.AllowedOrigins"/>: CORS, WebSocket upgrades, the users plugin's CSRF check): changes
    /// replace its items.
    /// </summary>
    public static QdStoredConfigProvider Cors(List<string> origins, string mode)
    {
        var initial = origins.ToList();
        var gate = new object();
        return new QdStoredConfigProvider(new QdStoredConfigProviderOptions
        {
            Id = "cors",
            Title = "CORS",
            Description = "Origins allowed to call the server from a browser and to open its WebSockets",
            Order = 30,
            Sections =
            [
                new QdConfigSectionDefinition
                {
                    Id = "cors",
                    Title = "CORS",
                    Settings =
                    [
                        new QdConfigSettingDefinition
                        {
                            Key = "mode",
                            Label = "Mode",
                            Description = "origins: CORS headers for the allowed origins (the default policy, applied where the host calls app.UseCors())",
                            Type = QdConfigEntryTypes.Enum,
                            Mutable = false,
                            Default = mode,
                            Validation = new QdConfigValidation { Options = [QdCorsMode.Origins] },
                        },
                        new QdConfigSettingDefinition
                        {
                            Key = "allowedOrigins",
                            Label = "Allowed origins",
                            Description = "Exact origins (http://host:port; http://host:* for any port). Used for CORS, WebSocket upgrades, the MCP endpoint and CSRF checks",
                            Type = QdConfigEntryTypes.StringList,
                            Default = QdConfigValues.StringList(initial),
                            Editor = "origins",
                            Validate = InvalidOrigin,
                            Apply = value =>
                            {
                                var next = (QdConfigValues.AsStringList(value) ?? initial).Select(o => o.Trim()).ToList();
                                lock (gate)
                                {
                                    origins.Clear();
                                    origins.AddRange(next);
                                }
                            },
                        },
                    ],
                },
            ],
        });
    }

    /// <summary>
    /// <c>mcp</c>: the MCP endpoint's tool lists, instructions and read-only mode, changeable at runtime
    /// (<paramref name="options"/> is the endpoint's live options). Read-only when MCP is off.
    /// </summary>
    public static QdStoredConfigProvider Mcp(McpOptions? options, string path)
    {
        var enabled = options is { Enabled: true };
        var live = options ?? new McpOptions();
        var tools = live.Tools?.ToList() ?? [];
        var exclude = live.Exclude?.ToList() ?? [];
        var instructions = live.Instructions ?? string.Empty;
        var readOnly = live.ReadOnly;
        List<string>? List(JsonNode? value) => QdConfigValues.AsStringList(value) is { Count: > 0 } items ? items : null;
        return new QdStoredConfigProvider(new QdStoredConfigProviderOptions
        {
            Id = "mcp",
            Title = "MCP",
            Description = "The MCP endpoint: which tools AI clients see",
            Order = 40,
            Sections =
            [
                new QdConfigSectionDefinition
                {
                    Id = "mcp",
                    Title = "MCP endpoint",
                    Settings =
                    [
                        new QdConfigSettingDefinition { Key = "enabled", Label = "Enabled", Description = "The MCP endpoint is served (cli.AddMcp())", Type = QdConfigEntryTypes.Boolean, Mutable = false, RequiresRestart = true, Default = enabled },
                        new QdConfigSettingDefinition { Key = "path", Label = "Path", Description = "Where the endpoint is served", Type = QdConfigEntryTypes.String, Mutable = false, Default = path },
                        new QdConfigSettingDefinition
                        {
                            Key = "tools", Label = "Allowed tools", Description = "Allow-list of tool names (a trailing * matches a prefix); empty: every tool",
                            Type = QdConfigEntryTypes.StringList, Default = QdConfigValues.StringList(tools), Editor = "tags", Mutable = enabled,
                            Choices = new QdConfigChoicesDeclaration { Provider = "mcp-tools", AllowCustom = true },
                            Validation = new QdConfigValidation { Pattern = "^[a-z0-9_*-]{1,64}$" },
                            Apply = value => live.Tools = List(value),
                        },
                        new QdConfigSettingDefinition
                        {
                            Key = "exclude", Label = "Excluded tools", Description = "Deny-list of tool names, applied after the allow-list",
                            Type = QdConfigEntryTypes.StringList, Default = QdConfigValues.StringList(exclude), Editor = "tags", Mutable = enabled,
                            Choices = new QdConfigChoicesDeclaration { Provider = "mcp-tools", AllowCustom = true },
                            Validation = new QdConfigValidation { Pattern = "^[a-z0-9_*-]{1,64}$" },
                            Apply = value => live.Exclude = List(value),
                        },
                        new QdConfigSettingDefinition
                        {
                            Key = "instructions", Label = "Instructions", Description = "Returned to clients by initialize",
                            Type = QdConfigEntryTypes.String, Default = instructions, Editor = "textarea", Mutable = enabled,
                            Validation = new QdConfigValidation { Max = 4000 },
                            Apply = value => live.Instructions = QdConfigValues.AsString(value) is { Length: > 0 } text ? text : null,
                        },
                        new QdConfigSettingDefinition
                        {
                            Key = "readOnly", Label = "Read-only", Description = "Only tools annotated read-only (readOnlyHint) are listed and callable",
                            Type = QdConfigEntryTypes.Boolean, Default = readOnly, Mutable = enabled,
                            Apply = value => live.ReadOnly = QdConfigValues.AsBoolean(value) == true,
                        },
                    ],
                },
            ],
        });
    }

    /// <summary>
    /// <c>filesystem</c> (read-only): the filesystem API's storage and allowed roots. Read-only on purpose: widening what
    /// the server may read is a deployment decision, not a form field.
    /// </summary>
    public static QdStoredConfigProvider FileSystem(string storage, IReadOnlyList<string>? roots, FileSystemOptions? limits = null)
    {
        limits ??= new FileSystemOptions();
        // A whole number within [min, max]; every limit is read per request from the options
        QdConfigSettingDefinition Limit(string key, string label, string description, double min, double max, long initial, Action<long> apply, string? unit = null) => new()
        {
            Key = key, Label = label, Description = description, Type = QdConfigEntryTypes.Number, Default = JsonValue.Create(initial), Unit = unit,
            Validation = new QdConfigValidation { Min = min, Max = max },
            Validate = value => QdConfigValues.AsNumber(value) is { } n && n == Math.Floor(n) ? null : "must be a whole number",
            Apply = value => apply(QdConfigValues.AsNumber(value) is { } n ? (long)n : initial),
        };
        return new QdStoredConfigProvider(new QdStoredConfigProviderOptions
        {
            Id = "filesystem",
            Title = "Filesystem",
            Description = "The filesystem API (/api/qd/fs)",
            Order = 50,
            Sections =
            [
                new QdConfigSectionDefinition
                {
                    Id = "filesystem",
                    Title = "Filesystem",
                    Settings =
                    [
                        new QdConfigSettingDefinition { Key = "storage", Label = "Storage", Description = "The storage provider", Type = QdConfigEntryTypes.String, Mutable = false, Default = storage },
                        new QdConfigSettingDefinition
                        {
                            Key = "allowedPaths", Label = "Allowed roots", Description = "Directories the API may access (OS storage); set in code",
                            Type = QdConfigEntryTypes.StringList, Mutable = false, RequiresRestart = true,
                            Default = QdConfigValues.StringList(roots ?? []),
                        },
                        Limit("maxUploadBytes", "Upload limit", "Largest file accepted by POST /upload and PUT /write, in bytes", 1, 10L * 1024 * 1024 * 1024, limits.MaxUploadBytes, v => limits.MaxUploadBytes = v),
                        Limit("maxTextBytes", "Text file limit", "Largest text file GET /cat answers (and the Console editor opens), in bytes", 1, 1024L * 1024 * 1024, limits.MaxTextBytes, v => limits.MaxTextBytes = v),
                        Limit("maxUploadFiles", "Files per upload", "Most files in one POST /upload", 1, 1000, limits.MaxUploadFiles, v => limits.MaxUploadFiles = (int)v),
                        Limit("maxUploadTotalBytes", "Upload total limit", "Largest POST /upload request, all its files together, in bytes (counted while the bytes stream)", 1, 100L * 1024 * 1024 * 1024, limits.MaxUploadTotalBytes, v => limits.MaxUploadTotalBytes = v),
                        Limit("maxZipEntries", "Zip entries limit", "Most files and folders in one zip", 1, 65_535, limits.MaxZipEntries, v => limits.MaxZipEntries = (int)v),
                        Limit("maxZipBytes", "Zip size limit", "Most bytes of the files in one zip", 1, 4L * 1024 * 1024 * 1024, limits.MaxZipBytes, v => limits.MaxZipBytes = v),
                        Limit("maxVisited", "Search entries limit", "Most entries one search looks at", 1, 10_000_000, limits.MaxVisited, v => limits.MaxVisited = (int)v),
                        Limit("searchTimeoutMs", "Search time limit", "Longest search, in milliseconds", 100, 600_000, limits.SearchTimeoutMs, v => limits.SearchTimeoutMs = (int)v, "ms"),
                    ],
                },
            ],
        });
    }
}

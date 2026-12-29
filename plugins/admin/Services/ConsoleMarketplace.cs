using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Models;
using Qodalis.Cli.Security;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Plugin.Admin.Services;

/// <summary>
/// The admin plugin's marketplace (<see cref="AdminConfig.Marketplace"/>): Console plugins and server plugins; on by
/// default.
/// </summary>
public class ConsoleMarketplaceOptions
{
    /// <summary>The marketplace's default URL.</summary>
    public const string DefaultUrl = "https://plugins.qodalis.com";

    /// <summary>False turns the marketplace off: no routes, no <c>admin console</c> command, installed plugins not loaded.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The marketplace (default <c>https://plugins.qodalis.com</c>).</summary>
    public string Url { get; set; } = DefaultUrl;

    /// <summary>
    /// Who may install: <c>verified</c> (default): listed versions of verified publishers only; <c>listed</c>: any
    /// listed version; <c>off</c>: browse only.
    /// </summary>
    public string Install { get; set; } = "verified";

    /// <summary>
    /// Where installed Console plugins are kept (default <c>&lt;data dir&gt;/console-plugins</c>: the server's data
    /// directory, <c>ConfigureServerPlugins(o =&gt; o.DataDir = ...)</c>, else <c>QCLI_DATA_DIR</c>, else <c>qcli-data</c>
    /// in the working directory; a <c>dashboard-plugins</c> folder left by an older version is moved there at start).
    /// Used as given when set, even a folder named <c>dashboard-plugins</c>.
    /// </summary>
    public string? Dir { get; set; }

    /// <summary>The HTTP handler for the marketplace and the CDNs (default: a <see cref="SocketsHttpHandler"/>); tests pass a fake.</summary>
    public HttpMessageHandler? HttpHandler { get; set; }

    /// <summary>The CDNs bundles are downloaded from, in order (default jsDelivr, then unpkg).</summary>
    public IList<string> Cdns { get; set; } = [.. ConsoleMarketplace.DefaultCdns];

    /// <summary>Timeout of each request (default 15 seconds).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The NuGet feed server plugins are downloaded from: its flat container (default
    /// <c>https://api.nuget.org/v3-flatcontainer</c>).
    /// </summary>
    public string NuGetFeed { get; set; } = ServerPluginMarketplace.DefaultNuGetFeed;

    /// <summary>
    /// NuGet packages a server plugin may depend on without a hash in the marketplace record (ids, or prefixes as
    /// <c>Acme.*</c>), downloaded from <see cref="NuGetFeed"/> unchecked. Any other dependency the server lacks must
    /// be listed with its sha512 in the marketplace's version record (<c>dependencies</c>), or the install is refused.
    /// </summary>
    public IList<string> TrustedDependencies { get; set; } = [];

    /// <summary>Throws <see cref="ArgumentException"/> <c>invalid marketplace url</c> or <c>invalid marketplace install policy</c>.</summary>
    public void Validate()
    {
        if (!Enabled) return;
        var url = (Url ?? string.Empty).Trim().TrimEnd('/');
        if (!Regex.IsMatch(url, @"^https?://[^/\s]+", RegexOptions.IgnoreCase))
            throw new ArgumentException($"invalid plugin store url: {Url}", nameof(Url));
        if (Install is not ("verified" or "listed" or "off"))
            throw new ArgumentException($"invalid plugin store install policy: {Install}", nameof(Install));
        if (Timeout <= TimeSpan.Zero) throw new ArgumentException("invalid plugin store timeout", nameof(Timeout));
        if (!Regex.IsMatch((NuGetFeed ?? string.Empty).Trim(), @"^https?://[^/\s]+", RegexOptions.IgnoreCase))
            throw new ArgumentException($"invalid NuGet feed: {NuGetFeed}", nameof(NuGetFeed));
    }
}

/// <summary>The old name of <see cref="ConsoleMarketplaceOptions"/> (it derives from it).</summary>
[Obsolete("Use ConsoleMarketplaceOptions.")]
public sealed class DashboardMarketplaceOptions : ConsoleMarketplaceOptions
{
}

/// <summary>
/// A refused or failed marketplace operation: the HTTP status and the <c>{ error }</c> text (<see cref="Errors"/>:
/// per-key messages of settings).
/// </summary>
public sealed class ConsoleMarketplaceException(int status, string message, IReadOnlyDictionary<string, string>? errors = null,
    System.Text.Json.Nodes.JsonObject? details = null) : Exception(message)
{
    public int Status { get; } = status;

    /// <summary>Per-key messages of the settings given with an install or update (400 <c>validation failed</c>); null otherwise.</summary>
    public IReadOnlyDictionary<string, string>? Errors { get; } = errors;

    /// <summary>More fields of the error's body (<c>code</c>, <c>plan</c>, <c>dependents</c>, <c>installed</c>); null otherwise.</summary>
    public System.Text.Json.Nodes.JsonObject? Details { get; } = details;
}

/// <summary>Who installs or removes a plugin (recorded as <c>installedBy</c> and in the audit log).</summary>
public sealed record ConsoleMarketplaceActor(string? UserId, string UserName)
{
    /// <summary>Nobody signed in (a server without sign-in).</summary>
    public static ConsoleMarketplaceActor Anonymous { get; } = new(null, "anonymous");
}

/// <summary>One file of an installed plugin as <c>installed.json</c> keeps it.</summary>
public sealed class InstalledConsolePluginFile
{
    /// <summary>The stored file: <c>extension.js</c> or <c>extension.css</c>.</summary>
    [JsonPropertyName("file")] public required string File { get; init; }

    /// <summary>The file in the npm package (<c>dist/extension.js</c>).</summary>
    [JsonPropertyName("path")] public required string Path { get; init; }

    /// <summary><c>sha384-…</c>, as the marketplace published it and the stored bytes match.</summary>
    [JsonPropertyName("integrity")] public required string Integrity { get; init; }

    [JsonPropertyName("size")] public long? Size { get; init; }
}

/// <summary>An installed plugin as <c>installed.json</c> keeps it.</summary>
public sealed class InstalledConsolePluginRecord
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }

    /// <summary>The Console extension's id (its page: <c>/x/&lt;id&gt;</c>, its files: <c>/qcli/modules/&lt;id&gt;/</c>).</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    [JsonPropertyName("title")] public required string Title { get; init; }

    [JsonPropertyName("icon")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Icon { get; init; }

    [JsonPropertyName("files")] public required IReadOnlyList<InstalledConsolePluginFile> Files { get; init; }

    /// <summary>ISO 8601 UTC.</summary>
    [JsonPropertyName("installedAt")] public required string InstalledAt { get; init; }

    [JsonPropertyName("installedBy")] public required string InstalledBy { get; init; }

    /// <summary>
    /// The installed version's settings (<c>config.entries</c> of its marketplace record), so they are restored offline;
    /// absent when it has none.
    /// </summary>
    [JsonPropertyName("config")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ConsolePluginConfig? Config { get; set; }
}

/// <summary>An installed plugin as <c>GET /installed</c> lists it.</summary>
public sealed class InstalledConsolePlugin
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }

    [JsonPropertyName("icon")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Icon { get; init; }

    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("installedAt")] public required string InstalledAt { get; init; }
    [JsonPropertyName("installedBy")] public required string InstalledBy { get; init; }

    /// <summary>The plugin has settings: the section <c>console-plugins.&lt;id&gt;</c> of the config providers.</summary>
    [JsonPropertyName("hasConfig")] public bool HasConfig { get; init; }

    /// <summary>Whether the marketplace has a newer installable version; absent when it was not asked or unreachable.</summary>
    [JsonPropertyName("updateAvailable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UpdateAvailable { get; init; }

    /// <summary>An install or update only: why the version's settings were ignored (a bad marketplace record).</summary>
    [JsonPropertyName("warnings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Warnings { get; init; }

    internal static InstalledConsolePlugin Of(InstalledConsolePluginRecord r, bool? updateAvailable = null, IReadOnlyList<string>? warnings = null) => new()
    {
        Name = r.Name,
        Version = r.Version,
        Title = r.Title,
        Icon = r.Icon,
        Id = r.Id,
        InstalledAt = r.InstalledAt,
        InstalledBy = r.InstalledBy,
        HasConfig = r.Config != null,
        UpdateAvailable = updateAvailable,
        Warnings = warnings,
    };
}

/// <summary>
/// The result of an update: the plugin, whether it changed, the version before, and the stored settings the new version
/// no longer has or whose value it no longer accepts (deleted).
/// </summary>
public sealed record ConsolePluginUpdate(InstalledConsolePlugin Plugin, bool Changed, string PreviousVersion, IReadOnlyList<string> ConfigDropped);

/// <summary>A setting of an installed plugin with its value (<c>admin console info</c>).</summary>
public sealed class ConsolePluginSetting
{
    [JsonPropertyName("key")] public required string Key { get; init; }

    [JsonPropertyName("label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; init; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonPropertyName("type")] public required string Type { get; init; }

    [JsonPropertyName("default")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public JsonNode? Default { get; init; }

    [JsonPropertyName("validation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CliConfigValidation? Validation { get; init; }

    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public JsonNode? Value { get; init; }

    /// <summary>Nothing is stored for it: the value is the default.</summary>
    [JsonPropertyName("isDefault")] public bool IsDefault { get; init; }
}

/// <summary>An installed plugin with its files and its settings' values (<c>admin console info</c>).</summary>
public sealed class ConsolePluginInfo
{
    [JsonPropertyName("plugin")] public required InstalledConsolePlugin Plugin { get; init; }
    [JsonPropertyName("files")] public required IReadOnlyList<InstalledConsolePluginFile> Files { get; init; }

    /// <summary>The section's version; null without settings.</summary>
    [JsonPropertyName("configVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? ConfigVersion { get; init; }

    [JsonPropertyName("settings")] public required IReadOnlyList<ConsolePluginSetting> Settings { get; init; }
}

/// <summary>
/// Console plugins from the marketplace: browses its Console plugins (<c>kind=dashboard</c>, the wire value every
/// marketplace understands; records of kind <c>console</c> count too), installs, updates and removes
/// plugins (bundles from jsDelivr then unpkg, checked against the marketplace's sha384 before anything is stored),
/// keeps them in <c>&lt;dir&gt;/&lt;name&gt;/&lt;version&gt;/</c> with <c>&lt;dir&gt;/installed.json</c> (written
/// atomically), registers each as a Console extension and serves its files at <c>/qcli/modules/&lt;id&gt;/</c>.
/// Changes run one at a time.
/// </summary>
public sealed partial class ConsoleMarketplace : IDisposable
{
    /// <summary>The Console extension API this server's Console implements; versions needing a newer one are refused.</summary>
    public const int ConsoleApiVersion = 1;

    /// <summary>The public API of the marketplace, below its URL.</summary>
    public const string MarketplaceApiPath = "/api/v1/qcli/marketplace";

    /// <summary>
    /// Published when a plugin is installed, updated or removed (audience <c>admin:access</c>), followed at once by
    /// <see cref="LegacyExtensionsChangedEvent"/> with the same payload (Consoles of the old version listen to that one).
    /// </summary>
    public const string ExtensionsChangedEvent = "console:extensions-changed";

    /// <summary>The old name of <see cref="ExtensionsChangedEvent"/>, still published right after it.</summary>
    public const string LegacyExtensionsChangedEvent = "dashboard:extensions-changed";

    /// <summary>The most bytes one file of a Console plugin may have.</summary>
    public const long MaxFileBytes = 5 * 1024 * 1024;

    /// <summary>Where the plugins' files are served.</summary>
    public const string ModulesPrefix = "/qcli/modules";

    /// <summary>Below the content root.</summary>
    public static readonly string DefaultDir = System.IO.Path.Combine("qcli-data", "console-plugins");

    /// <summary>The folder of the Console plugins in the server's data directory.</summary>
    public const string ConsolePluginsDirName = "console-plugins";

    /// <summary>Its old name: a folder of that name left by an older version is moved to <see cref="ConsolePluginsDirName"/> at start.</summary>
    public const string LegacyConsolePluginsDirName = "dashboard-plugins";

    /// <summary>jsDelivr, then unpkg.</summary>
    public static readonly IReadOnlyList<string> DefaultCdns = ["https://cdn.jsdelivr.net/npm", "https://unpkg.com"];

    private const string InstalledFile = "installed.json";

    private static readonly JsonSerializerOptions FileJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly CliConsoleExtensions _extensions;
    private readonly Func<IReadOnlyList<CliInstalledPlugin>> _serverPlugins;
    private readonly Func<IAuditStore?> _audit;
    private readonly Func<ICliEventBus?> _bus;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly HttpClient _http;
    private readonly string[] _cdns;
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly object _lock = new();
    // Installed plugins by page id, in installation order
    private readonly List<InstalledConsolePluginRecord> _plugins = [];

    public ConsoleMarketplace(
        ConsoleMarketplaceOptions options,
        string contentRoot,
        CliConsoleExtensions extensions,
        Func<IReadOnlyList<CliInstalledPlugin>> serverPlugins,
        Func<IAuditStore?>? audit = null,
        Func<ICliEventBus?>? bus = null,
        ILogger? logger = null,
        TimeProvider? time = null,
        string? dataDir = null)
    {
        options.Validate();
        Enabled = options.Enabled;
        Url = (options.Url ?? ConsoleMarketplaceOptions.DefaultUrl).Trim().TrimEnd('/');
        Install = options.Install;
        _logger = logger ?? NullLogger.Instance;
        // The server's data directory unless the host names the folder (used as given); the old folder name is moved
        Dir = System.IO.Path.GetFullPath(options.Dir
            ?? ResolvePluginsDir(dataDir ?? System.IO.Path.Combine(contentRoot, "qcli-data"), _logger));
        FolderHint = options.Dir != null ? PluginsFolder.MarketplaceDirHint : PluginsFolder.DataDirHint;
        _extensions = extensions;
        _serverPlugins = serverPlugins;
        _audit = audit ?? (() => null);
        _bus = bus ?? (() => null);
        _time = time ?? TimeProvider.System;
        _cdns = (options.Cdns ?? [.. DefaultCdns]).Select(c => c.TrimEnd('/')).ToArray();
        _http = new HttpClient(options.HttpHandler ?? new SocketsHttpHandler(), disposeHandler: options.HttpHandler == null)
        {
            Timeout = options.Timeout,
        };
    }

    /// <summary>
    /// The Console plugins folder in <paramref name="dataDir"/>: <c>console-plugins</c>. When only the old
    /// <c>dashboard-plugins</c> exists (a data directory of an older version) it is renamed to the new name (one log
    /// line); when both exist the new one is used and the old one left alone; nothing is created. A rename that fails
    /// is logged as a warning and the old folder is used where it is, so the installed plugins stay loaded.
    /// </summary>
    public static string ResolvePluginsDir(string dataDir, ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        var current = System.IO.Path.GetFullPath(System.IO.Path.Combine(dataDir, ConsolePluginsDirName));
        var legacy = System.IO.Path.GetFullPath(System.IO.Path.Combine(dataDir, LegacyConsolePluginsDirName));
        if (Directory.Exists(current) || !Directory.Exists(legacy)) return current;
        try
        {
            Directory.Move(legacy, current);
            logger.LogInformation("[qcli-admin] moved the Console plugins folder {Old} to {New}", legacy, current);
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("[qcli-admin] could not move the Console plugins folder {Old} to {New}, using it where it is: {Error}",
                legacy, current, ex.Message);
            return legacy;
        }
    }

    /// <summary>False when the host turned the marketplace off.</summary>
    public bool Enabled { get; }

    /// <summary>
    /// The <c>console-plugins</c> config provider (also found under its old id <c>dashboard-plugins</c>): a section per
    /// installed plugin with settings (registered by the admin plugin when the marketplace is on).
    /// </summary>
    public ConsolePluginsConfigProvider Config { get; } = new();

    public string Url { get; }

    /// <summary><c>verified</c>, <c>listed</c> or <c>off</c>.</summary>
    public string Install { get; }

    /// <summary>Where installed plugins are kept (absolute).</summary>
    public string Dir { get; }

    /// <summary>What to do when <see cref="Dir"/> cannot be written (named in the 500 and the startup WARNING).</summary>
    public string FolderHint { get; }

    /// <summary>
    /// <c>GET /</c>: the marketplace, the install policy and the Console API this server runs (<c>consoleApi</c>, and
    /// <c>dashboardApi</c> with the same value for Consoles of the old version).
    /// </summary>
    public JsonObject Info() => new()
    {
        ["marketplaceUrl"] = Url,
        ["install"] = Install,
        ["consoleApi"] = ConsoleApiVersion,
        ["dashboardApi"] = ConsoleApiVersion,
    };

    /// <summary>True when <paramref name="id"/> is the page of an installed marketplace plugin.</summary>
    public bool HasExtension(string id)
    {
        lock (_lock) return _plugins.Any(p => p.Id == id);
    }

    // ---------------------------------------------------------------- names, versions, hashes

    [GeneratedRegex(@"^(?:@[a-z0-9\-~][a-z0-9\-._~]*/)?[a-z0-9\-~][a-z0-9\-._~]*\z")]
    private static partial Regex NpmName();

    [GeneratedRegex(@"^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z")]
    private static partial Regex Semver();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,39}\z")]
    private static partial Regex ExtensionId();

    [GeneratedRegex(@"^@qodalis/(?:console-module-|cli-dashboard-module-)([a-z0-9][a-z0-9-]{0,39})\z")]
    private static partial Regex OfficialModule();

    /// <summary>The npm prefix of the official Console modules: <c>@qodalis/console-module-</c>.</summary>
    public const string ModulePackagePrefix = "@qodalis/console-module-";

    /// <summary>Their old prefix, <c>@qodalis/cli-dashboard-module-</c>: recognised everywhere the new one is.</summary>
    public const string LegacyModulePackagePrefix = "@qodalis/cli-dashboard-module-";

    /// <summary>
    /// The id of an official Console module from its package name, under either name
    /// (<c>@qodalis/console-module-jobs</c>, <c>@qodalis/cli-dashboard-module-jobs</c> -&gt; <c>jobs</c>); null otherwise.
    /// </summary>
    public static string? OfficialModuleId(string? name)
    {
        if (name == null) return null;
        var match = OfficialModule().Match(name);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>The package names of an official module, the new one first: <c>[@qodalis/console-module-&lt;id&gt;, @qodalis/cli-dashboard-module-&lt;id&gt;]</c>.</summary>
    public static IReadOnlyList<string> ModulePackageNames(string id) => [ModulePackagePrefix + id, LegacyModulePackagePrefix + id];

    /// <summary>True for the same plugin: equal names, or the same official module under its two names.</summary>
    public static bool SamePlugin(string? a, string? b) =>
        a != null && b != null && (a == b || (OfficialModuleId(a) is { } id && id == OfficialModuleId(b)));

    [GeneratedRegex(@"^[A-Za-z0-9_-][A-Za-z0-9._-]*(?:/[A-Za-z0-9_-][A-Za-z0-9._-]*)*\z")]
    private static partial Regex FilePath();

    [GeneratedRegex(@"^sha384-[A-Za-z0-9+/]+={0,2}\z")]
    private static partial Regex Integrity();

    /// <summary>True for a valid npm package name (lower case, optionally scoped, at most 214 characters).</summary>
    public static bool IsValidName(string? name) => name != null && name.Length <= 214 && NpmName().IsMatch(name);

    /// <summary>True for a semver version (<c>1.2.3</c>, <c>1.2.3-beta.1</c>).</summary>
    public static bool IsValidVersion(string? version) => version != null && version.Length <= 64 && Semver().IsMatch(version);

    /// <summary>
    /// The directory a package is kept in: the scope's <c>/</c> as <c>+</c> (<c>@acme/tickets</c> -&gt;
    /// <c>@acme+tickets</c>), which no npm name contains, so names never clash or leave the storage directory. Throws
    /// 400 <c>invalid package name</c>.
    /// </summary>
    public static string DirName(string? name)
    {
        if (!IsValidName(name)) throw new ConsoleMarketplaceException(400, "invalid package name");
        return name!.Replace('/', '+');
    }

    /// <summary>
    /// The Console extension id of a package: an official module (<c>@qodalis/console-module-&lt;id&gt;</c> or
    /// <c>@qodalis/cli-dashboard-module-&lt;id&gt;</c>) -&gt; <c>&lt;id&gt;</c>, else the extension's own id, else the
    /// package's own name (scope dropped, the <c>console-module-</c> / <c>console-plugin-</c> prefix, then
    /// <c>cli-dashboard-</c> with <c>module-</c>/<c>plugin-</c>, dropped, other characters as <c>-</c>, at most 40). Null
    /// when nothing fits.
    /// </summary>
    public static string? PluginId(string name, string? extensionId = null)
    {
        var official = OfficialModule().Match(name);
        if (official.Success) return official.Groups[1].Value;
        if (extensionId != null && ExtensionId().IsMatch(extensionId)) return extensionId;
        var tail = name.Split('/')[^1];
        tail = Regex.Replace(tail, "^console-(?:module|plugin)-", "");
        tail = Regex.Replace(tail, "^cli-dashboard-(?:module-|plugin-)?", "");
        tail = Regex.Replace(tail, "[^a-z0-9-]+", "-").TrimStart('-');
        if (tail.Length > 40) tail = tail[..40];
        tail = tail.TrimEnd('-');
        return ExtensionId().IsMatch(tail) ? tail : null;
    }

    /// <summary>Compares two semver versions (prereleases before their release); a non-semver text compares as text.</summary>
    public static int CompareVersions(string a, string b)
    {
        var pa = Semver().Match(a);
        var pb = Semver().Match(b);
        if (!pa.Success || !pb.Success) return Math.Sign(string.CompareOrdinal(a, b));
        for (var i = 1; i <= 3; i++)
        {
            var d = BigInteger(pa.Groups[i].Value).CompareTo(BigInteger(pb.Groups[i].Value));
            if (d != 0) return Math.Sign(d);
        }
        var xa = pa.Groups[4].Success ? pa.Groups[4].Value.Split('.') : null;
        var xb = pb.Groups[4].Success ? pb.Groups[4].Value.Split('.') : null;
        if (xa == null && xb == null) return 0;
        if (xa == null) return 1;
        if (xb == null) return -1;
        for (var i = 0; i < Math.Max(xa.Length, xb.Length); i++)
        {
            if (i >= xa.Length) return -1;
            if (i >= xb.Length) return 1;
            var na = xa[i].All(char.IsAsciiDigit);
            var nb = xb[i].All(char.IsAsciiDigit);
            if (na && nb)
            {
                var d = BigInteger(xa[i]).CompareTo(BigInteger(xb[i]));
                if (d != 0) return Math.Sign(d);
            }
            else if (na != nb)
            {
                return na ? -1 : 1;
            }
            else if (xa[i] != xb[i])
            {
                return Math.Sign(string.CompareOrdinal(xa[i], xb[i]));
            }
        }
        return 0;
    }

    private static System.Numerics.BigInteger BigInteger(string digits) =>
        System.Numerics.BigInteger.Parse(digits, CultureInfo.InvariantCulture);

    /// <summary><c>sha384-&lt;base64&gt;</c> of the bytes (Subresource Integrity).</summary>
    public static string Sha384Integrity(ReadOnlySpan<byte> bytes) => $"sha384-{Convert.ToBase64String(SHA384.HashData(bytes))}";

    /// <summary>
    /// The .NET server package a plugin needs: <c>serverPackages.dotnet</c> (<c>{ node, dotnet, python }</c>), or the
    /// <c>nuget</c> entry of the marketplace's list form (<c>[{ ecosystem: 'nuget', name }]</c>).
    /// </summary>
    public static string? DotnetServerPackage(JsonNode? serverPackages)
    {
        if (serverPackages is JsonArray list)
        {
            var nuget = list.OfType<JsonObject>().FirstOrDefault(p => Str(p, "ecosystem") == "nuget");
            return Str(nuget, "name") is { Length: > 0 } name ? name : null;
        }
        return serverPackages is JsonObject map && Str(map, "dotnet") is { Length: > 0 } dotnet ? dotnet : null;
    }

    // ---------------------------------------------------------------- JSON of the marketplace

    private static string? Str(JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static double? Num(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? v.GetValue<double>() : null;

    private static int? PositiveInt(JsonNode? value) =>
        Num(value) is { } n && n > 0 && n == Math.Floor(n) && n <= int.MaxValue ? (int)n : null;

    /// <summary>The Console API a record needs: <c>consoleApi</c>, else its old name <c>dashboardApi</c>, else 1 (positive integers only).</summary>
    private static int ApiOf(JsonNode? record) =>
        PositiveInt(record?["consoleApi"]) ?? PositiveInt(record?["dashboardApi"]) ?? 1;

    /// <summary>A Console plugin's kind: <c>dashboard</c> (the wire value) or <c>console</c>.</summary>
    public static bool IsConsoleKind(string? kind) => kind is "dashboard" or "console";

    private static bool IsTrue(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    private static bool IsConsoleVersion(JsonObject v, JsonObject plugin) => IsConsoleKind(Str(v, "kind") ?? Str(plugin, "kind"));

    private static IEnumerable<JsonObject> Versions(JsonObject plugin) =>
        plugin["versions"] is JsonArray versions ? versions.OfType<JsonObject>() : [];

    private static JsonObject? Newest(IEnumerable<JsonObject> versions) =>
        versions.OrderByDescending(v => Str(v, "version")!, Comparer<string>.Create(CompareVersions)).FirstOrDefault();

    /// <summary>The newest listed version, whatever API it needs.</summary>
    private static JsonObject? LatestListed(JsonObject plugin) =>
        Newest(Versions(plugin).Where(v => IsValidVersion(Str(v, "version")) && Str(v, "status") == "listed" && IsConsoleVersion(v, plugin)));

    /// <summary>The newest listed version this Console can run.</summary>
    private static JsonObject? LatestFitting(JsonObject plugin) =>
        Newest(Versions(plugin).Where(v => IsValidVersion(Str(v, "version")) && Str(v, "status") == "listed" && IsConsoleVersion(v, plugin)
            && ApiOf(v) <= ConsoleApiVersion));

    private sealed record PlannedFile(string File, string Path, string Integrity, long? Size);

    /// <summary>The files to store: exactly one <c>.js</c> (as <c>extension.js</c>) and at most one <c>.css</c> (as <c>extension.css</c>).</summary>
    private static List<PlannedFile> PlannedFiles(JsonNode? files)
    {
        static ConsoleMarketplaceException Invalid() => new(502, "invalid plugin store record: files");
        if (files is not JsonArray list || list.Count == 0 || list.Count > 2) throw Invalid();
        var planned = new List<PlannedFile>();
        foreach (var node in list)
        {
            if (node is not JsonObject f) throw Invalid();
            var path = Str(f, "path");
            if (path == null || !FilePath().IsMatch(path) || path.Split('/').Any(s => s is "." or "..")) throw Invalid();
            var integrity = Str(f, "integrity");
            if (integrity == null || !Integrity().IsMatch(integrity)) throw Invalid();
            var file = path.EndsWith(".js", StringComparison.Ordinal) ? "extension.js" : path.EndsWith(".css", StringComparison.Ordinal) ? "extension.css" : null;
            if (file == null || planned.Any(p => p.File == file)) throw Invalid();
            long? size = null;
            if (f.ContainsKey("size"))
            {
                if (Num(f["size"]) is not { } n || n < 0) throw Invalid();
                if (n > MaxFileBytes) throw new ConsoleMarketplaceException(502, $"file too large: {path}");
                size = (long)n;
            }
            planned.Add(new PlannedFile(file, path, integrity, size));
        }
        if (planned.All(p => p.File != "extension.js")) throw Invalid();
        return planned;
    }

    // ---------------------------------------------------------------- browsing

    /// <summary>
    /// <c>GET /plugins</c>: the marketplace's Console plugins, annotated. Asks with <c>kind=dashboard&amp;dashboardApi=&lt;n&gt;</c>,
    /// the query every marketplace understands. Throws 502 when it is unreachable.
    /// </summary>
    public async Task<JsonObject> SearchAsync(string? query = null, int? page = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var qs = new List<string> { KindQuery, $"dashboardApi={ConsoleApiVersion}" };
        var q = query?.Trim();
        if (!string.IsNullOrEmpty(q)) qs.Add($"query={Uri.EscapeDataString(q.Length > 200 ? q[..200] : q)}");
        if (page != null) qs.Add($"page={page}");
        if (pageSize != null) qs.Add($"pageSize={pageSize}");
        // The store's answer is what is kept (the annotations follow what is installed now)
        var url = $"/plugins?{string.Join('&', qs)}";
        var body = await Lists.ReadAsync("search", url, async () => await GetJsonAsync(url, CancellationToken.None) as JsonObject ?? throw new ConsoleMarketplaceException(502, "plugin store unreachable"));
        if (body["items"] is not JsonArray all) throw new ConsoleMarketplaceException(502, "plugin store unreachable");
        // Only Console plugins (kind dashboard, or console), whatever an older marketplace sends
        var items = all.OfType<JsonObject>().Where(i => IsValidName(Str(i, "name")) && IsConsoleKind(Str(i, "kind"))).ToList();
        // A marketplace that ignored the kind filter counted its other plugins too: its total only holds when it sent nothing else
        var filtered = items.Count == all.Count;
        var annotated = new JsonArray();
        foreach (var item in items)
        {
            var copy = item.DeepClone().AsObject();
            Annotate(copy, item);
            annotated.Add(copy);
        }
        return new JsonObject
        {
            ["items"] = annotated,
            ["total"] = filtered && Num(body["total"]) != null ? body["total"]!.DeepClone() : items.Count,
            ["page"] = Num(body["page"]) != null ? body["page"]!.DeepClone() : page ?? 1,
            ["pageSize"] = Num(body["pageSize"]) != null ? body["pageSize"]!.DeepClone() : pageSize ?? items.Count,
        };
    }

    /// <summary>The kept answers of the store's lists and details (<c>search</c> and <c>details</c> only; installs ask the store).</summary>
    public StoreListCache Lists { get; } = new("console");

    /// <summary><c>GET /plugins/{name}</c>: one plugin with its versions, annotated. Throws 400, 404 or 502.</summary>
    public async Task<JsonObject> DetailsAsync(string? name, CancellationToken cancellationToken = default)
    {
        var plugin = await Lists.ReadAsync("details", name ?? "", () => FetchPluginAsync(name, CancellationToken.None)); // shared: one caller leaving never cancels the others
        var copy = plugin.DeepClone().AsObject();
        var versions = new JsonArray();
        foreach (var node in (JsonArray)plugin["versions"]!)
        {
            if (node is not JsonObject v)
            {
                versions.Add(node?.DeepClone());
                continue;
            }
            var version = v.DeepClone().AsObject();
            var reason = VersionBlockedReason(plugin, v);
            version["allowed"] = reason == null;
            if (reason != null) version["blockedReason"] = reason;
            versions.Add(version);
        }
        copy["versions"] = versions;
        Annotate(copy, plugin);
        return copy;
    }

    /// <summary>Adds the annotations of <paramref name="item"/> to <paramref name="target"/>.</summary>
    private void Annotate(JsonObject target, JsonObject item)
    {
        var record = RecordOf(Str(item, "name"));
        var code = record == null ? AddedInCode(Str(item, "name"), Str(item["extension"], "id")) : null;
        var installedVersion = record?.Version ?? code?.Version;
        string? latest;
        int api;
        if (item["versions"] is JsonArray)
        {
            var fitting = LatestFitting(item);
            latest = Str(fitting, "version");
            api = fitting != null ? ApiOf(fitting) : ApiOf(LatestListed(item));
        }
        else
        {
            latest = Str(item, "version") ?? Str(item, "latest");
            api = ApiOf(item);
        }
        // An official module installed under its old package name: the entry under the new name is its update
        var renamed = record != null && record.Name != Str(item, "name");
        var blocked = BlockedReason(item, api);
        var serverPackage = DotnetServerPackage(item["serverPackages"]);
        target["installed"] = record != null
            ? new JsonObject { ["version"] = record.Version, ["source"] = "marketplace" }
            : code != null ? new JsonObject { ["version"] = code.Version, ["source"] = "code" } : null;
        target["updateAvailable"] = (record != null || code != null) && IsValidVersion(installedVersion) && IsValidVersion(latest)
            && (renamed ? CompareVersions(latest!, installedVersion!) >= 0 : CompareVersions(latest!, installedVersion!) > 0);
        target["allowed"] = blocked == null;
        if (blocked != null) target["blockedReason"] = blocked;
        else target.Remove("blockedReason");
        target["requires"] = serverPackage == null
            ? null
            : new JsonObject
            {
                ["serverPackage"] = serverPackage,
                ["installed"] = _serverPlugins().Any(p => string.Equals(p.Id, serverPackage, StringComparison.OrdinalIgnoreCase)),
            };
    }

    /// <summary>Why the trust policy or the API refuses a plugin: <c>install disabled</c>, <c>unverified publisher</c>, <c>needs Console API &lt;n&gt;</c>.</summary>
    private string? BlockedReason(JsonObject item, int api)
    {
        if (Install == "off") return "install disabled";
        if (Install == "verified" && !IsTrue(item["publisher"]?["verified"])) return "unverified publisher";
        if (api > ConsoleApiVersion) return $"needs Console API {api}";
        return null;
    }

    private string? VersionBlockedReason(JsonObject plugin, JsonObject v)
    {
        var reason = BlockedReason(plugin, ApiOf(v));
        if (reason != null) return reason;
        if (!IsConsoleVersion(v, plugin)) return "not a Console plugin";
        if (Str(v, "status") != "listed") return $"version {Str(v, "status") ?? "not listed"}";
        return null;
    }

    /// <summary>
    /// The kind every marketplace call names: the marketplace answers <c>/plugins/{name}</c> and its versions only for
    /// the kind asked for (default <c>web</c>), 404 for a Console plugin without it. <c>dashboard</c> is the wire value
    /// every marketplace understands (newer ones also accept <c>console</c>).
    /// </summary>
    internal const string KindQuery = "kind=dashboard";

    /// <summary>GETs a path of the marketplace's public API: its JSON, null for a 404, 502 <c>marketplace unreachable</c> otherwise.</summary>

    private async Task<JsonNode?> GetJsonAsync(string path, CancellationToken cancellationToken, Action<JsonNode?>? notFound = null)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Url}{MarketplaceApiPath}{path}");
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                if (notFound != null)
                {
                    JsonNode? body = null;
                    try
                    {
                        body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                    }
                    catch (System.Text.Json.JsonException)
                    {
                    }
                    notFound(body);
                }
                return null;
            }
            if (!response.IsSuccessStatusCode) throw new ConsoleMarketplaceException(502, "plugin store unreachable");
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is not ConsoleMarketplaceException && !cancellationToken.IsCancellationRequested)
        {
            throw new ConsoleMarketplaceException(502, "plugin store unreachable");
        }
    }

    /// <summary>
    /// A plugin's details with its versions. Throws 400 for an invalid name, 404 when the marketplace does not list it.
    /// An answer under another name is accepted when it lists the asked name in its <c>aliases</c> and both are the same
    /// official module (the old package name of a module answers its entry under the new name).
    /// </summary>
    private async Task<JsonObject> FetchPluginAsync(string? name, CancellationToken cancellationToken)
    {
        if (!IsValidName(name)) throw new ConsoleMarketplaceException(400, "invalid package name");
        // A listed plugin of another kind: the marketplace's 404 names its kind
        string? otherKind = null;
        if (await GetJsonAsync($"/plugins/{Uri.EscapeDataString(name!)}?{KindQuery}", cancellationToken,
                body => otherKind = body is JsonObject o ? Str(o, "kind") : null) is not JsonObject plugin)
        {
            if (otherKind != null && !IsConsoleKind(otherKind)) throw new ConsoleMarketplaceException(400, $"not a Console plugin: {name}");
            throw new ConsoleMarketplaceException(404, $"plugin not found: {name}");
        }
        var aliased = plugin["aliases"] is JsonArray aliases && aliases.Any(a => a is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() == name)
            && SamePlugin(Str(plugin, "name"), name);
        if (Str(plugin, "name") != name && !aliased) throw new ConsoleMarketplaceException(502, "plugin store unreachable");
        if (plugin["versions"] is not JsonArray) plugin["versions"] = new JsonArray();
        return plugin;
    }

    // ---------------------------------------------------------------- installed

    /// <summary>The installed plugins, in installation order.</summary>
    public IReadOnlyList<InstalledConsolePluginRecord> Records()
    {
        lock (_lock) return _plugins.ToArray();
    }

    /// <summary>
    /// The page the host adds in code for the package <paramref name="name"/>: one whose <c>package</c> is it, else (a
    /// page without one) the page of an official module's id (<c>@qodalis/console-module-&lt;id&gt;</c>, or the old
    /// <c>@qodalis/cli-dashboard-module-&lt;id&gt;</c>; a page built from either name matches both). Marketplace installs
    /// are not code.
    /// </summary>
    public CliConsoleExtension? AddedInCode(string? name, string? extensionId = null)
    {
        if (name == null) return null;
        var pages = _extensions.All.Where(e => !HasExtension(e.Id)).ToList();
        var byPackage = pages.FirstOrDefault(e => e.Package != null && SamePlugin(e.Package, name));
        if (byPackage != null) return byPackage;
        if (!OfficialModule().IsMatch(name)) return null;
        var id = PluginId(name, extensionId);
        return pages.FirstOrDefault(e => e.Package == null && e.Id == id);
    }

    /// <summary>The installed record of <paramref name="name"/>: the same name, else an official module installed under its other name.</summary>
    internal InstalledConsolePluginRecord? RecordOf(string? name)
    {
        lock (_lock) return _plugins.FirstOrDefault(p => p.Name == name) ?? _plugins.FirstOrDefault(p => SamePlugin(p.Name, name));
    }

    /// <summary>
    /// <c>GET /installed</c>: the installed plugins; with <paramref name="checkUpdates"/>, <c>updateAvailable</c> from the
    /// marketplace (left out of a plugin it does not answer for).
    /// </summary>
    public async Task<IReadOnlyList<InstalledConsolePlugin>> InstalledAsync(bool checkUpdates = false, CancellationToken cancellationToken = default)
    {
        var records = Records();
        if (!checkUpdates) return records.Select(r => InstalledConsolePlugin.Of(r)).ToList();
        return await Task.WhenAll(records.Select(async r =>
        {
            try
            {
                var plugin = await FetchPluginAsync(r.Name, cancellationToken);
                var latest = Str(LatestFitting(plugin), "version");
                // Installed under an official module's old name: the entry under the new name is its update
                var renamed = Str(plugin, "name") != r.Name;
                var order = latest != null ? CompareVersions(latest, r.Version) : -1;
                return InstalledConsolePlugin.Of(r, latest != null && (renamed ? order >= 0 : order > 0));
            }
            catch (ConsoleMarketplaceException)
            {
                return InstalledConsolePlugin.Of(r);
            }
        }));
    }

    // ---------------------------------------------------------------- changes

    /// <summary>
    /// <c>POST /installed</c>: installs <paramref name="name"/> (the newest fitting version when <paramref name="version"/>
    /// is null) with the values of its settings in <paramref name="config"/> (<c>{ key: value }</c>, checked against the
    /// version's settings before anything is downloaded: 400 <c>validation failed</c> with per-key errors).
    /// <c>Warnings</c> when the marketplace's settings of the version are invalid (it is installed without settings).
    /// </summary>
    public Task<InstalledConsolePlugin> InstallPluginAsync(string? name, string? version, ConsoleMarketplaceActor actor,
        JsonNode? config = null, CancellationToken cancellationToken = default) =>
        ExclusiveAsync(async () =>
        {
            CheckNameAndVersion(name, version);
            var values = ConfigValuesOf(config);
            if (RecordOf(name) is { } existing) throw new ConsoleMarketplaceException(409, $"already installed: {existing.Name}@{existing.Version}");
            if (AddedInCode(name) is { } code)
                throw new ConsoleMarketplaceException(409, $"already added in code: {name}{(code.Version != null ? $"@{code.Version}" : "")}");
            var (plugin, target) = await ResolveAsync(name!, version, cancellationToken);
            var settings = SettingsOf(name!, target);
            CheckConfigValues(settings.Config, values);
            var id = PluginId(name!, Str(target["extension"], "id") ?? Str(plugin["extension"], "id"))
                ?? throw new ConsoleMarketplaceException(400, $"no Console extension id for {name}");
            if (_extensions.Contains(id)) throw new ConsoleMarketplaceException(409, $"Console extension already registered: {id}");
            var record = await StoreAsync(name!, target, id, plugin, actor, cancellationToken);
            record.Config = settings.Config;
            try
            {
                Register(record);
            }
            catch (InvalidOperationException ex)
            {
                DeleteDirectory(VersionDir(name!, record.Version));
                throw new ConsoleMarketplaceException(409, ex.Message);
            }
            Save();
            // A section left from an earlier install of the page (removed while its store was unreachable) starts clean
            var leftover = (await Config.StoredValuesAsync(id, CancellationToken.None)).Keys;
            var set = values.Where(p => p.Value != null).Select(p => p.Key).ToList();
            var changes = leftover.Where(k => !set.Contains(k)).ToDictionary(k => k, _ => (JsonNode?)null, StringComparer.Ordinal);
            foreach (var key in set) changes[key] = values[key]!.DeepClone();
            await WriteConfigAsync(record, changes, actor);
            await ChangedAsync("install", record, actor, null, set.Count > 0 ? set : null, null);
            return InstalledConsolePlugin.Of(record, warnings: settings.Warning != null ? [settings.Warning] : null);
        });

    /// <summary>
    /// <c>PUT /installed/{name}</c>: updates to <paramref name="version"/> (default: the newest fitting one), with values of
    /// its settings in <paramref name="config"/> (checked against the new version's settings before anything is
    /// downloaded). Stored values whose key the new version still has and whose value it still accepts are kept, the
    /// others deleted (<c>ConfigDropped</c>). Unchanged when it already is that version (the values are applied all the
    /// same). The page keeps its id.
    /// <para>
    /// An official module installed under its old name (<c>@qodalis/cli-dashboard-module-&lt;id&gt;</c>) is updated to the
    /// marketplace's entry under the new name (<c>@qodalis/console-module-&lt;id&gt;</c>, which lists the old one in
    /// <c>aliases</c>), also at the same version: the new package replaces the old record and folder, the page keeps its id.
    /// </para>
    /// </summary>
    public Task<ConsolePluginUpdate> UpdatePluginAsync(string? name, string? version, ConsoleMarketplaceActor actor,
        JsonNode? config = null, CancellationToken cancellationToken = default) =>
        ExclusiveAsync(async () =>
        {
            CheckNameAndVersion(name, version);
            var values = ConfigValuesOf(config);
            var current = RecordOf(name) ?? throw new ConsoleMarketplaceException(404, $"not installed: {name}");
            var (plugin, target) = await ResolveAsync(current.Name, version, cancellationToken);
            // The package to install: the marketplace's name (an official module's new name for a record under the old one)
            var package = Str(plugin, "name")!;
            var renamed = package != current.Name;
            if (Str(target, "version") == current.Version && !renamed)
            {
                CheckConfigValues(current.Config, values);
                await WriteConfigAsync(current, values, actor);
                return new ConsolePluginUpdate(InstalledConsolePlugin.Of(current), false, current.Version, []);
            }
            var settings = SettingsOf(package, target);
            CheckConfigValues(settings.Config, values);
            // The page keeps its id, so open Consoles and links keep working
            var record = await StoreAsync(package, target, current.Id, plugin, actor, cancellationToken);
            record.Config = settings.Config;
            Unregister(current.Id);
            try
            {
                Register(record);
            }
            catch (InvalidOperationException ex)
            {
                Register(current);
                DeleteDirectory(VersionDir(package, record.Version));
                throw new ConsoleMarketplaceException(409, ex.Message);
            }
            Save();
            // The old version's files; the whole folder of a package installed under its old name
            if (renamed) DeleteDirectory(System.IO.Path.Combine(Dir, DirName(current.Name)));
            else DeleteDirectory(VersionDir(package, current.Version));
            // Stored values the new version still accepts are kept, the others dropped
            var stored = await Config.StoredValuesAsync(record.Id, CancellationToken.None);
            var set = values.Where(p => p.Value != null).Select(p => p.Key).ToList();
            var dropped = stored.Where(p => record.Config?.Entry(p.Key) is not { } entry || entry.Check(p.Value) != null)
                .Select(p => p.Key).ToList();
            var changes = dropped.ToDictionary(k => k, _ => (JsonNode?)null, StringComparer.Ordinal);
            foreach (var (key, value) in values) changes[key] = value?.DeepClone();
            await WriteConfigAsync(record, changes, actor);
            var configDropped = dropped.Where(k => !set.Contains(k)).ToList();
            await ChangedAsync("update", record, actor, current.Version, set.Count > 0 ? set : null, configDropped.Count > 0 ? configDropped : null);
            return new ConsolePluginUpdate(InstalledConsolePlugin.Of(record, warnings: settings.Warning != null ? [settings.Warning] : null),
                true, current.Version, configDropped);
        });

    /// <summary><c>DELETE /installed/{name}</c>: unregisters the page, deletes its files and its stored settings.</summary>
    public Task<InstalledConsolePlugin> RemovePluginAsync(string? name, ConsoleMarketplaceActor actor) =>
        ExclusiveAsync(async () =>
        {
            CheckNameAndVersion(name, null);
            var current = RecordOf(name) ?? throw new ConsoleMarketplaceException(404, $"not installed: {name}");
            Unregister(current.Id);
            Save();
            DeleteDirectory(System.IO.Path.Combine(Dir, DirName(current.Name)));
            // Its settings go with it
            var (keys, configVersion) = await Config.ClearAsync(current.Id);
            if (configVersion != null) await ConfigChangedAsync(current.Id, keys, configVersion, actor);
            await ChangedAsync("remove", current, actor, null, null, null);
            return InstalledConsolePlugin.Of(current);
        });

    /// <summary>
    /// <c>GET /installed/{name}/config</c>: the values of a plugin's settings (stored over defaults) and the section's
    /// version; <c>{ values: {}, version: null }</c> for a plugin without settings. Throws 400 for an invalid name, 404
    /// when it is not installed.
    /// </summary>
    public async Task<JsonObject> PluginConfigAsync(string? name, CancellationToken cancellationToken = default)
    {
        CheckNameAndVersion(name, null);
        var record = RecordOf(name) ?? throw new ConsoleMarketplaceException(404, $"not installed: {name}");
        var current = await Config.ValuesAsync(record.Id, cancellationToken);
        return new JsonObject
        {
            ["values"] = current?.Values ?? new JsonObject(),
            ["version"] = current?.Version,
        };
    }

    /// <summary>An installed plugin with its files and its settings' values (<c>admin console info</c>). Throws 400 or 404.</summary>
    public async Task<ConsolePluginInfo> PluginInfoAsync(string? name, CancellationToken cancellationToken = default)
    {
        CheckNameAndVersion(name, null);
        var record = RecordOf(name) ?? throw new ConsoleMarketplaceException(404, $"not installed: {name}");
        var current = await Config.ValuesAsync(record.Id, cancellationToken);
        var stored = current != null ? await Config.StoredValuesAsync(record.Id, cancellationToken) : [];
        return new ConsolePluginInfo
        {
            Plugin = InstalledConsolePlugin.Of(record),
            Files = record.Files.ToList(),
            ConfigVersion = current?.Version,
            Settings = (record.Config?.Entries ?? []).Select(e => new ConsolePluginSetting
            {
                Key = e.Key,
                Label = e.Label,
                Description = e.Description,
                Type = e.Type,
                Default = e.Default?.DeepClone(),
                Validation = e.Validation?.Clone(),
                Value = current?.Values[e.Key]?.DeepClone(),
                IsDefault = !stored.ContainsKey(e.Key),
            }).ToList(),
        };
    }

    /// <summary>The <c>config</c> of an install or update: <c>{ key: value }</c>; null is none. Throws 400 for anything else.</summary>
    private static Dictionary<string, JsonNode?> ConfigValuesOf(JsonNode? config)
    {
        if (config == null) return new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (config is not JsonObject o) throw new ConsoleMarketplaceException(400, "config must be an object");
        return o.ToDictionary(p => p.Key, p => p.Value?.DeepClone(), StringComparer.Ordinal);
    }

    /// <summary>Throws 400 <c>validation failed</c> with per-key errors when values do not fit the settings.</summary>
    private static void CheckConfigValues(ConsolePluginConfig? config, Dictionary<string, JsonNode?> values)
    {
        var errors = ConsolePluginConfigs.ValidateValues(config, values);
        if (errors.Count > 0) throw new ConsoleMarketplaceException(400, "validation failed", errors);
    }

    /// <summary>A version's settings; a bad record (a secret, invalid rules or defaults) installs without them, with a warning.</summary>
    private static (ConsolePluginConfig? Config, string? Warning) SettingsOf(string name, JsonObject target)
    {
        try
        {
            return (ConsolePluginConfigs.Parse(target["config"]), null);
        }
        catch (ConsolePluginConfigException ex)
        {
            return (null, $"the settings of {name}@{Str(target, "version")} are invalid and were ignored: {ex.Message}");
        }
    }

    /// <summary>Writes a plugin's setting changes (none: nothing written) and publishes <c>config:changed</c>.</summary>
    private async Task WriteConfigAsync(InstalledConsolePluginRecord record, Dictionary<string, JsonNode?> changes, ConsoleMarketplaceActor actor)
    {
        if (changes.Count == 0) return;
        var version = await Config.WriteAsync(record.Id, changes);
        await ConfigChangedAsync(record.Id, changes.Keys.ToList(), version, actor);
    }

    /// <summary>This copy's id, sent as <c>origin</c> in <c>config:changed</c> (set by the admin plugin).</summary>
    public Func<string?>? InstanceId { get; set; }

    private async Task ConfigChangedAsync(string section, IReadOnlyList<string> keys, string version, ConsoleMarketplaceActor actor)
    {
        if (_bus() is not { } bus) return;
        var data = new Dictionary<string, object?>
        {
            ["provider"] = ConsolePluginConfigs.ProviderId,
            ["section"] = section,
            ["keys"] = keys.ToList(),
            ["version"] = version,
            ["requiresRestart"] = false,
            ["store"] = Config.StoreKind,
            ["user"] = actor.UserName,
        };
        // The copies that did not save it read the section again (contract 35.2)
        if (InstanceId?.Invoke() is { Length: > 0 } origin) data["origin"] = origin;
        try
        {
            await bus.PublishAsync(CliConfigConstants.ChangedEvent, data, CliEventAudience.WithPermission(CliConfigPermissions.Read));
        }
        catch (Exception ex)
        {
            _logger.LogError("[qcli-admin] publishing a Console plugin's settings change failed: {Failure}", CliLogSafe.Failure(ex));
        }
    }

    private static void CheckNameAndVersion(string? name, string? version)
    {
        if (!IsValidName(name)) throw new ConsoleMarketplaceException(400, "invalid package name");
        if (version != null && !IsValidVersion(version)) throw new ConsoleMarketplaceException(400, "invalid version");
    }

    /// <summary>Runs changes one at a time; a file system error on the plugins folder becomes a 500 naming the folder.</summary>
    private async Task<T> ExclusiveAsync<T>(Func<Task<T>> change)
    {
        await _changes.WaitAsync();
        try
        {
            return await change();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && PluginsFolder.ErrorFor(ex, Dir, FolderHint) != null)
        {
            _logger.LogError("[qcli-admin] Console plugin store: the plugins folder cannot be written: {Failure}", CliLogSafe.Failure(ex));
            throw new ConsoleMarketplaceException(500, PluginsFolder.ErrorFor(ex, Dir, FolderHint)!);
        }
        finally
        {
            _changes.Release();
        }
    }

    /// <summary>The plugin and the version to install, after the kind, trust policy and API checks.</summary>
    private async Task<(JsonObject Plugin, JsonObject Target)> ResolveAsync(string name, string? version, CancellationToken cancellationToken)
    {
        var plugin = await FetchPluginAsync(name, cancellationToken);
        if (!IsConsoleKind(Str(plugin, "kind"))) throw new ConsoleMarketplaceException(400, $"not a Console plugin: {name}");
        if (Install == "off") throw new ConsoleMarketplaceException(403, "install disabled");
        if (Install == "verified" && !IsTrue(plugin["publisher"]?["verified"])) throw new ConsoleMarketplaceException(403, "publisher not verified");
        JsonObject? target;
        if (version != null)
        {
            target = Versions(plugin).FirstOrDefault(v => Str(v, "version") == version);
            if (target == null || Str(target, "status") != "listed") throw new ConsoleMarketplaceException(404, $"version not found: {name}@{version}");
            if (!IsConsoleVersion(target, plugin)) throw new ConsoleMarketplaceException(400, $"not a Console plugin: {name}@{version}");
            var api = ApiOf(target);
            if (api > ConsoleApiVersion) throw new ConsoleMarketplaceException(400, $"needs Console API {api}");
        }
        else
        {
            target = LatestFitting(plugin);
            if (target == null)
            {
                if (LatestListed(plugin) is { } newest) throw new ConsoleMarketplaceException(400, $"needs Console API {ApiOf(newest)}");
                throw new ConsoleMarketplaceException(404, $"no installable version: {name}");
            }
        }
        target = target.DeepClone().AsObject();
        if (target["files"] is not JsonArray || !target.ContainsKey("config"))
        {
            // A details view without files (an older marketplace) or settings: the version record has them
            var targetVersion = Str(target, "version")!;
            var record = await GetJsonAsync($"/plugins/{Uri.EscapeDataString(Str(plugin, "name") ?? name)}/versions/{Uri.EscapeDataString(targetVersion)}?{KindQuery}", cancellationToken) as JsonObject;
            if (record == null && target["files"] is not JsonArray)
                throw new ConsoleMarketplaceException(404, $"version not found: {name}@{targetVersion}");
            if (target["files"] is not JsonArray) target["files"] = record!["files"]?.DeepClone();
            if (!target.ContainsKey("config")) target["config"] = record?["config"]?.DeepClone();
        }
        return (plugin, target);
    }

    /// <summary>Downloads and verifies every file, then stores them in <c>&lt;dir&gt;/&lt;name&gt;/&lt;version&gt;/</c> (staged, then moved into place).</summary>
    private async Task<InstalledConsolePluginRecord> StoreAsync(string name, JsonObject target, string id, JsonObject plugin,
        ConsoleMarketplaceActor actor, CancellationToken cancellationToken)
    {
        var version = Str(target, "version")!;
        var planned = PlannedFiles(target["files"]);
        var downloaded = new List<(InstalledConsolePluginFile File, byte[] Bytes)>();
        foreach (var f in planned)
        {
            var bytes = await DownloadAsync(name, version, f.Path, f.Integrity, cancellationToken);
            downloaded.Add((new InstalledConsolePluginFile { File = f.File, Path = f.Path, Integrity = f.Integrity, Size = bytes.Length }, bytes));
        }
        // Verified: now write
        var final = VersionDir(name, version);
        Directory.CreateDirectory(Dir);
        var staging = System.IO.Path.Combine(Dir, $".staging-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}");
        try
        {
            Directory.CreateDirectory(staging);
            foreach (var (file, bytes) in downloaded)
                await File.WriteAllBytesAsync(PluginFilePaths.ResolveOrThrow(staging, file.File, name), bytes, CancellationToken.None);
            Directory.CreateDirectory(System.IO.Path.Combine(Dir, DirName(name)));
            DeleteDirectory(final);
            Directory.Move(staging, final);
        }
        catch
        {
            DeleteDirectory(staging);
            throw;
        }
        var title = new[] { Str(plugin, "title"), Str(plugin, "shortName"), name }.First(t => !string.IsNullOrWhiteSpace(t))!.Trim();
        return new InstalledConsolePluginRecord
        {
            Name = name,
            Version = version,
            Id = id,
            Title = title.Length > 40 ? title[..40] : title,
            Icon = Str(plugin, "icon"),
            Files = downloaded.Select(d => d.File).ToList(),
            InstalledAt = Now(),
            InstalledBy = actor.UserName,
        };
    }

    private string Now() => _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>One file from the first CDN whose bytes match <paramref name="integrity"/>. Throws 502 <c>integrity mismatch</c> or <c>download failed</c>.</summary>
    private async Task<byte[]> DownloadAsync(string name, string version, string path, string integrity, CancellationToken cancellationToken)
    {
        var encodedPath = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        var mismatch = false;
        foreach (var cdn in _cdns)
        {
            byte[] bytes;
            try
            {
                using var response = await _http.GetAsync($"{cdn}/{name}@{Uri.EscapeDataString(version)}/{encodedPath}",
                    HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode) continue;
                if (response.Content.Headers.ContentLength > MaxFileBytes) continue;
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxFileBytes) break;
                }
                if (buffer.Length > MaxFileBytes) continue;
                bytes = buffer.ToArray();
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                continue;
            }
            if (Sha384Integrity(bytes) == integrity) return bytes;
            mismatch = true;
        }
        throw new ConsoleMarketplaceException(502, mismatch ? $"integrity mismatch: {path}" : $"download failed: {path}");
    }

    private string VersionDir(string name, string version)
    {
        var dir = System.IO.Path.GetFullPath(System.IO.Path.Combine(Dir, DirName(name), version));
        // Valid names and versions never leave the directory; checked all the same
        if (!dir.StartsWith(Dir + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) || !IsValidVersion(version))
            throw new ConsoleMarketplaceException(400, "invalid version");
        return dir;
    }

    private static void DeleteDirectory(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    /// <summary>Adds the plugin's page (served from this server). Throws <see cref="InvalidOperationException"/> when the id is taken.</summary>
    private void Register(InstalledConsolePluginRecord record)
    {
        var dir = VersionDir(record.Name, record.Version);
        string? Hash(string file)
        {
            var path = System.IO.Path.Combine(dir, file);
            return File.Exists(path) ? Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))[..12] : null;
        }

        var prefix = $"{ModulesPrefix}/{record.Id}";
        var css = record.Files.Any(f => f.File == "extension.css") ? Hash("extension.css") : null;
        CliConsoleExtension Page(string? icon) => new()
        {
            Id = record.Id,
            Title = record.Title,
            Icon = icon,
            Version = record.Version,
            Package = record.Name,
            Entry = $"{prefix}/extension.js?v={Hash("extension.js")}",
            Styles = css == null ? null : [$"{prefix}/extension.css?v={css}"],
        };

        try
        {
            _extensions.Add(Page(record.Icon));
        }
        catch (ArgumentException) when (record.Icon != null)
        {
            // An icon the Console cannot show is left out
            _extensions.Add(Page(null));
        }
        lock (_lock) _plugins.Add(record);
        if (record.Config != null) Config.SetSection(record.Id, record.Title, record.Config, $"{record.Name}@{record.Version}");
        else Config.RemoveSection(record.Id);
    }

    private void Unregister(string id)
    {
        _extensions.Remove(id);
        lock (_lock) _plugins.RemoveAll(p => p.Id == id);
        Config.RemoveSection(id);
    }

    /// <summary>Writes <c>installed.json</c> atomically (a temporary file moved over it).</summary>
    private void Save()
    {
        Directory.CreateDirectory(Dir);
        var file = System.IO.Path.Combine(Dir, InstalledFile);
        var temp = $"{file}.{Environment.ProcessId}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.tmp";
        var body = JsonSerializer.Serialize(new { plugins = Records() }, FileJson) + "\n";
        try
        {
            File.WriteAllText(temp, body, new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, file, overwrite: true);
        }
        catch
        {
            if (File.Exists(temp)) File.Delete(temp);
            throw;
        }
    }

    private async Task ChangedAsync(string action, InstalledConsolePluginRecord record, ConsoleMarketplaceActor actor, string? previousVersion,
        IReadOnlyList<string>? config, IReadOnlyList<string>? configDropped)
    {
        var properties = new Dictionary<string, object?> { ["name"] = record.Name, ["version"] = record.Version, ["id"] = record.Id };
        if (previousVersion != null) properties["previousVersion"] = previousVersion;
        // The event carries the plugin; the audit entry also the settings given and dropped
        var data = new Dictionary<string, object?> { ["action"] = action };
        foreach (var (key, value) in properties) data[key] = value;
        if (config != null) properties["config"] = config.ToList();
        if (configDropped != null) properties["configDropped"] = configDropped.ToList();
        if (_audit() is { } audit)
        {
            try
            {
                await audit.LogAsync(new AuditEntry
                {
                    Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(),
                    Event = $"console.plugin.{action}",
                    Username = actor.UserName,
                    UserId = actor.UserId,
                    ActorId = actor.UserId,
                    Actor = actor.UserName,
                    Target = record.Name,
                    Details = previousVersion != null ? $"{record.Name} {previousVersion} -> {record.Version}" : $"{record.Name}@{record.Version}",
                    Properties = new Dictionary<string, object?>(properties),
                });
            }
            catch (Exception ex)
            {
                _logger.LogError("[qcli-admin] audit of a Console plugin change failed: {Failure}", CliLogSafe.Failure(ex));
            }
        }
        if (_bus() is { } bus)
        {
            try
            {
                // The new event, then its old name with the same payload (Consoles of the old version listen to that one)
                var audience = CliEventAudience.WithPermission(CliRoutePolicy.AdminAccess);
                await bus.PublishAsync(ExtensionsChangedEvent, data, audience);
                await bus.PublishAsync(LegacyExtensionsChangedEvent, new Dictionary<string, object?>(data), audience);
            }
            catch (Exception ex)
            {
                _logger.LogError("[qcli-admin] publishing a Console plugin change failed: {Failure}", CliLogSafe.Failure(ex));
            }
        }
    }

    // ---------------------------------------------------------------- startup and serving

    /// <summary>
    /// Registers the plugins <c>installed.json</c> lists (at startup). A plugin whose files are missing or changed on
    /// disk, or whose id is taken, is skipped with a warning; a broken <c>installed.json</c> loads nothing.
    /// </summary>
    public void Load()
    {
        if (!Enabled) return;
        var file = System.IO.Path.Combine(Dir, InstalledFile);
        if (!File.Exists(file)) return;
        JsonArray? records;
        try
        {
            records = JsonNode.Parse(File.ReadAllText(file))?["plugins"] as JsonArray;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            _logger.LogWarning("[qcli-admin] {File} is not readable JSON, no Console plugins loaded: {Error}", file, ex.Message);
            return;
        }
        if (records == null) return;
        var superseded = new List<(string Name, string Version)>();
        foreach (var raw in records)
        {
            var name = Str(raw, "name");
            var version = Str(raw, "version");
            try
            {
                var id = Str(raw, "id");
                if (!IsValidName(name) || !IsValidVersion(version) || id == null || !ExtensionId().IsMatch(id)) throw new InvalidDataException("invalid record");
                if (RecordOf(name) != null) throw new InvalidDataException("listed twice");
                var rawFiles = raw!["files"] as JsonArray;
                var files = PlannedFiles(rawFiles == null ? null : new JsonArray(rawFiles.Select(f => (JsonNode?)new JsonObject
                {
                    ["path"] = f?["path"]?.DeepClone(),
                    ["integrity"] = f?["integrity"]?.DeepClone(),
                }).ToArray()));
                var dir = VersionDir(name!, version!);
                foreach (var f in files)
                {
                    var path = System.IO.Path.Combine(dir, f.File);
                    if (!File.Exists(path) || Sha384Integrity(File.ReadAllBytes(path)) != f.Integrity)
                        throw new InvalidDataException($"{f.File} is missing or changed on disk");
                }
                if (AddedInCode(name, id) is { } code)
                {
                    // Installed before the server added the same page in code (a server plugin installed since serves it):
                    // the server's page is used, and this copy removed so it is not left listed nowhere and kept on disk
                    _logger.LogWarning("[qcli-admin] Console plugin {Name}@{Version} removed: the server adds its page ({Id}) in code{Version2}",
                        name, version, id, code.Version != null ? $" ({code.Version})" : string.Empty);
                    superseded.Add((name!, version!));
                    continue;
                }
                if (_extensions.Contains(id)) throw new InvalidDataException($"Console extension already registered: {id}");
                var title = Str(raw, "title");
                ConsolePluginConfig? config = null;
                try
                {
                    config = ConsolePluginConfigs.Parse(raw["config"]);
                }
                catch (ConsolePluginConfigException ex)
                {
                    _logger.LogWarning("[qcli-admin] the settings of Console plugin {Name}@{Version} are invalid, loaded without them: {Error}",
                        name, version, ex.Message);
                }
                Register(new InstalledConsolePluginRecord
                {
                    Name = name!,
                    Version = version!,
                    Id = id,
                    Title = Cut(string.IsNullOrWhiteSpace(title) ? name! : title),
                    Icon = Str(raw, "icon"),
                    Files = files.Select((f, i) => new InstalledConsolePluginFile
                    {
                        File = f.File,
                        Path = f.Path,
                        Integrity = f.Integrity,
                        Size = Num(rawFiles![i]?["size"]) is { } size ? (long)size : null,
                    }).ToList(),
                    InstalledAt = Str(raw, "installedAt") ?? string.Empty,
                    InstalledBy = Str(raw, "installedBy") ?? string.Empty,
                    Config = config,
                });
            }
            catch (Exception ex) when (ex is InvalidDataException or ConsoleMarketplaceException or InvalidOperationException or ArgumentException or IOException)
            {
                _logger.LogWarning("[qcli-admin] Console plugin {Name}@{Version} not loaded: {Error}", name, version, ex.Message);
            }
        }
        if (superseded.Count == 0) return;
        try
        {
            Save();
            foreach (var (name, version) in superseded)
            {
                DeleteDirectory(VersionDir(name, version));
                var parent = System.IO.Path.GetDirectoryName(VersionDir(name, version))!;
                if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("[qcli-admin] could not remove superseded Console plugins: {Error}", ex.Message);
        }
    }

    private static string Cut(string text) => text.Length > 40 ? text[..40] : text;

    /// <summary>
    /// Serves the installed plugins' files below <c>/qcli/modules</c> (<c>/&lt;id&gt;/extension.js</c>,
    /// <c>/&lt;id&gt;/extension.css</c>) with an ETag, to anyone; false for anything else.
    /// </summary>
    public async Task<bool> TryServeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) return false;
        if (!request.Path.StartsWithSegments(ModulesPrefix, StringComparison.Ordinal, out var rest)) return false;
        var parts = (rest.Value ?? string.Empty).Split('/');
        if (parts.Length != 3 || parts[0].Length != 0 || parts[2] is not ("extension.js" or "extension.css")) return false;
        InstalledConsolePluginRecord? record;
        lock (_lock) record = _plugins.FirstOrDefault(p => p.Id == parts[1]);
        var file = record?.Files.FirstOrDefault(f => f.File == parts[2]);
        if (record == null || file == null) return false;
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(PluginFilePaths.Resolve(VersionDir(record.Name, record.Version), file.File)
                ?? throw new FileNotFoundException(file.File), context.RequestAborted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        var response = context.Response;
        var etag = $"\"{file.Integrity}\"";
        // The file is asked for with its content hash (?v=): immutable only when v is the hash of the file this copy serves. During a rolling update
        // one copy can get the URL of the new build and hold the old file: that answer must not be kept for a year
        var current = Convert.ToHexStringLower(SHA256.HashData(bytes))[..12];
        response.Headers.CacheControl = request.Query["v"].ToString() == current ? Qodalis.Cli.Abstractions.Http.CliCacheControl.Immutable : "no-cache";
        response.Headers.ETag = etag;
        if (Qodalis.Cli.Http.CliHttpCacheExtensions.IsNotModified(request, new Qodalis.Cli.Abstractions.Http.CliValidators(etag)))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return true;
        }
        response.ContentType = file.File == "extension.js" ? "text/javascript; charset=utf-8" : "text/css; charset=utf-8";
        response.ContentLength = bytes.Length;
        if (HttpMethods.IsGet(request.Method)) await response.Body.WriteAsync(bytes, context.RequestAborted);
        return true;
    }

    public void Dispose()
    {
        _http.Dispose();
        _changes.Dispose();
    }
}

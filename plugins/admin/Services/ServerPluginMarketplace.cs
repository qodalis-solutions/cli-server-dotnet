using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Plugins;
using Qodalis.Server.Abstractions.Restart;
using Qodalis.Server.Models;
using Qodalis.Server.Plugins;
using Qodalis.Server.Security;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>An installed server plugin as <c>GET /installed</c> lists it.</summary>
public sealed class InstalledServerPlugin
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("package")] public required string Package { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }

    [JsonPropertyName("icon")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Icon { get; init; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Description { get; init; }

    [JsonPropertyName("installedAt")] public required string InstalledAt { get; init; }
    [JsonPropertyName("installedBy")] public required string InstalledBy { get; init; }

    /// <summary>
    /// <c>loaded</c>: running this version; <c>needs-configuration</c>: running, a required setting has no value;
    /// <c>pending</c>: installed or updated, running after a restart; <c>failed</c>: the last start could not load it
    /// (<see cref="Error"/>); <c>skipped</c>: the host installed the same package; <c>needs-dependencies</c>: a plugin it
    /// requires is missing, incompatible or did not load (<see cref="Dependencies"/>); <c>removed</c>: removed, still
    /// running until a restart.
    /// </summary>
    [JsonPropertyName("status")] public required string Status { get; init; }

    /// <summary>The version this process runs, null when none.</summary>
    [JsonPropertyName("loadedVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? LoadedVersion { get; init; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }

    /// <summary>While <c>needs-configuration</c>: the required settings without a value (<c>&lt;provider&gt;.&lt;section&gt;.&lt;key&gt;</c>).</summary>
    [JsonPropertyName("missing")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Missing { get; init; }

    /// <summary>The config provider of its settings (<c>config set &lt;settings&gt;.settings.&lt;key&gt;</c>), once it ran.</summary>
    [JsonPropertyName("settings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Settings { get; init; }

    [JsonPropertyName("updateAvailable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UpdateAvailable { get; init; }

    /// <summary>Its dependencies on other plugins, as the marketplace declared them at install (normalized: <c>before:&lt;range&gt;</c>).</summary>
    [JsonPropertyName("requires")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Requires { get; init; }

    [JsonPropertyName("optional")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Optional { get; init; }

    [JsonPropertyName("requiresCapability")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RequiresCapability { get; init; }

    [JsonPropertyName("provides")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Provides { get; init; }

    /// <summary>What it declared it does beyond its server (<see cref="QdPluginCapabilities"/>): shown by the Console before the install and on the plugin's row.</summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Capabilities { get; init; }

    /// <summary>How its dependencies are doing (this start's, else the unmet ones the last start kept).</summary>
    [JsonPropertyName("dependencies")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<QdPluginDependencyState>? Dependencies { get; init; }

    /// <summary>The installed and loaded plugins that hard-require it.</summary>
    [JsonPropertyName("dependents")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Dependents { get; init; }

    /// <summary>True when it was installed as a dependency of another plugin.</summary>
    [JsonPropertyName("auto")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Auto { get; init; }

    /// <summary>Where its setup wizard stands (<c>pending</c>, <c>skipped</c> or <c>done</c>); absent for a plugin without setup (and installs from before the wizard).</summary>
    [JsonPropertyName("setup")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Setup { get; init; }

    // What an install, update or removal answers (202)

    [JsonPropertyName("restartRequired")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RestartRequired { get; init; }

    [JsonPropertyName("changed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Changed { get; init; }

    [JsonPropertyName("previousVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousVersion { get; init; }

    /// <summary>Every package the change installed or updated, in order, ending with the plugin itself.</summary>
    [JsonPropertyName("installed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ServerPluginInstalledItem>? Installed { get; init; }

    internal InstalledServerPlugin With(bool? restartRequired = null, bool? changed = null, string? previousVersion = null,
        string? status = null, bool? updateAvailable = null, IReadOnlyList<ServerPluginInstalledItem>? installed = null) => new()
    {
        Name = Name, Package = Package, Version = Version, Title = Title, Icon = Icon, Description = Description,
        InstalledAt = InstalledAt, InstalledBy = InstalledBy, Status = status ?? Status, LoadedVersion = LoadedVersion, Error = Error, Missing = Missing, Settings = Settings,
        UpdateAvailable = updateAvailable ?? UpdateAvailable, RestartRequired = restartRequired ?? RestartRequired,
        Changed = changed ?? Changed, PreviousVersion = previousVersion ?? PreviousVersion,
        Requires = Requires, Optional = Optional, RequiresCapability = RequiresCapability, Provides = Provides, Capabilities = Capabilities, Dependencies = Dependencies,
        Dependents = Dependents, Auto = Auto, Setup = Setup, Installed = installed ?? Installed,
    };
}

/// <summary>
/// Server plugins from the marketplace (<c>kind=server</c>), the .NET package only (<c>platforms.dotnet</c>): browses
/// them, and installs, updates and removes NuGet packages in <c>&lt;data dir&gt;/server-plugins/&lt;package&gt;/&lt;version&gt;/</c>
/// (the .nupkg downloaded from the NuGet feed and checked against the marketplace's sha512; its <c>lib/&lt;tfm&gt;</c>
/// assemblies and those of the dependencies the server does not have extracted there), records them in
/// <c>installed.json</c> and marks a restart as required: they are loaded at the next start.
/// </summary>
public sealed partial class ServerPluginMarketplace : IDisposable
{
    /// <summary>This server's platform in the marketplace (<c>platforms.dotnet</c>).</summary>
    public const string Platform = "dotnet";

    /// <summary>
    /// What <see cref="SearchAsync"/> lists: <c>this</c> (default) this server's platform, <c>all</c> every server plugin,
    /// or one platform's (the marketplace's <c>platform</c> filter).
    /// </summary>
    public static readonly IReadOnlyList<string> PlatformFilters = ["this", "all", "node", "python", "dotnet"];

    /// <summary>The permission to install, update and remove server plugins.</summary>
    public const string InstallPermission = QdRoutePolicy.PluginsInstall;

    /// <summary>nuget.org's flat container.</summary>
    public const string DefaultNuGetFeed = "https://api.nuget.org/v3-flatcontainer";

    /// <summary>The largest .nupkg accepted (each).</summary>
    public const long MaxPackageBytes = 50L * 1024 * 1024;

    /// <summary>The most packages one install downloads (the plugin and its dependencies).</summary>
    public const int MaxPackages = 50;

    /// <summary>The server package whose version this server reports (every server package shares one version).</summary>
    public const string ServerCorePackage = "Qodalis.Server";

    /// <summary>The packages a plugin's dependency range on the server is read from.</summary>
    public static readonly IReadOnlyList<string> ServerCorePackages = ["Qodalis.Server", "Qodalis.Server.Abstractions"];

    /// <summary>Published when a server plugin is installed, updated or removed (audience <c>admin:access</c>).</summary>
    public const string ChangedEvent = "server:plugins-changed";

    /// <summary>The API's route.</summary>
    public const string ApiPath = "/api/v1/qd/server/marketplace";

    private readonly QdServerPlugins _plugins;
    private readonly Func<IReadOnlyList<QdInstalledPlugin>> _installed;
    private readonly Func<IQdServerRestart?> _restart;
    private readonly Func<IAuditStore?> _audit;
    private readonly Func<IQdEventBus?> _bus;
    private readonly Func<Qodalis.Server.Abstractions.Secrets.IQdSecrets?> _secrets;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _changes = new(1, 1);

    /// <summary>What to do when the plugins folder cannot be written (named in the 500 and the startup WARNING).</summary>
    public string FolderHint => Path.GetFullPath(_plugins.Dir).StartsWith(Path.GetFullPath(_plugins.DataDir) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        ? PluginsFolder.DataDirHint
        : PluginsFolder.ServerPluginsDirHint;

    /// <summary>Where the plugins are installed (absolute).</summary>
    public string Dir => _plugins.Dir;

    /// <summary>False when the host turned the runtime plugins off (nothing can be installed).</summary>
    public bool PluginsEnabled => _plugins.Enabled;

    public ServerPluginMarketplace(
        ConsoleMarketplaceOptions options,
        QdServerPlugins plugins,
        Func<IReadOnlyList<QdInstalledPlugin>> installed,
        Func<IQdServerRestart?>? restart = null,
        Func<IAuditStore?>? audit = null,
        Func<IQdEventBus?>? bus = null,
        ILogger? logger = null,
        TimeProvider? time = null,
        Func<Qodalis.Server.Abstractions.Secrets.IQdSecrets?>? secrets = null)
    {
        options.Validate();
        Url = (options.Url ?? ConsoleMarketplaceOptions.DefaultUrl).Trim().TrimEnd('/');
        Install = options.Install;
        NuGetFeed = (options.NuGetFeed ?? DefaultNuGetFeed).Trim().TrimEnd('/');
        TrustedDependencies = (options.TrustedDependencies ?? []).Select(t => t.Trim()).Where(t => t.Length > 0).ToArray();
        _plugins = plugins;
        _installed = installed;
        _restart = restart ?? (() => null);
        _audit = audit ?? (() => null);
        _bus = bus ?? (() => null);
        _secrets = secrets ?? (() => null);
        _logger = logger ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
        _http = new HttpClient(options.HttpHandler ?? new SocketsHttpHandler(), disposeHandler: options.HttpHandler == null)
        {
            // Downloads get at least a minute; the marketplace's JSON the configured timeout
            Timeout = options.Timeout > TimeSpan.FromMinutes(1) ? options.Timeout : TimeSpan.FromMinutes(1),
        };
        _timeout = options.Timeout;
    }

    private readonly TimeSpan _timeout;

    public string Url { get; }

    /// <summary><c>verified</c>, <c>listed</c> or <c>off</c>.</summary>
    public string Install { get; }

    /// <summary>The NuGet flat container packages are downloaded from.</summary>
    public string NuGetFeed { get; }

    /// <summary>Dependencies installed without a hash in the marketplace record (ids or <c>Prefix.*</c>).</summary>
    public IReadOnlyList<string> TrustedDependencies { get; }

    private bool Trusted(string id) => TrustedDependencies.Any(t => t.EndsWith(".*", StringComparison.Ordinal)
        ? id.StartsWith(t[..^1], StringComparison.OrdinalIgnoreCase)
        : string.Equals(t, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The dependencies the marketplace pins for a version, by id: <c>dependencies: [{ id, version, integrity }]</c>
    /// (or <c>package</c> for <c>id</c>), or <c>{ id: { version, integrity } }</c>; entries without a sha512 are left out.
    /// The marketplace pins the dependency tree, so an id can be pinned at several versions (each for the range of the
    /// package needing it): all are kept, newest first (see <see cref="PinFor"/>).
    /// </summary>
    internal static Dictionary<string, List<(string Version, string Integrity)>> PinnedDependencies(JsonObject version)
    {
        var pinned = new Dictionary<string, List<(string Version, string Integrity)>>(StringComparer.OrdinalIgnoreCase);
        void Add(string? id, JsonNode? node)
        {
            var v = Str(node, "version");
            var integrity = Str(node, "integrity");
            if (id == null || !NuGetPackage.IsVersion(v) || integrity == null || !Sha512().IsMatch(integrity)) return;
            if (!pinned.TryGetValue(id, out var pins)) pinned[id] = pins = [];
            if (!pins.Any(p => NuGetPackage.CompareVersions(p.Version, v!) == 0)) pins.Add((v!, integrity));
        }
        switch (version["dependencies"])
        {
            case JsonArray list:
                foreach (var d in list.OfType<JsonObject>()) Add(Str(d, "id") ?? Str(d, "package"), d);
                break;
            case JsonObject map:
                foreach (var (id, d) in map) Add(id, d);
                break;
        }
        foreach (var pins in pinned.Values) pins.Sort((a, b) => NuGetPackage.CompareVersions(b.Version, a.Version));
        return pinned;
    }

    /// <summary>
    /// The pin of <paramref name="id"/> for <paramref name="range"/>: the newest pinned version inside it; null when the id
    /// is not pinned. Throws (502) when it is pinned only outside the range.
    /// </summary>
    internal static (string Version, string Integrity)? PinFor(Dictionary<string, List<(string Version, string Integrity)>> pinned, string id, string? range)
    {
        if (!pinned.TryGetValue(id, out var pins) || pins.Count == 0) return null;
        foreach (var pin in pins)
        {
            if (NuGetPackage.SatisfiesNuGetRange(pin.Version, range)) return pin;
        }
        throw new ConsoleMarketplaceException(502, $"the plugin store pins {id} {string.Join(", ", pins.Select(p => p.Version))}, outside {range}");
    }

    /// <summary>The server's runtime plugins.</summary>
    public QdServerPlugins Plugins => _plugins;

    /// <summary>The running server's version (<c>Qodalis.Server</c>).</summary>
    public string? ServerVersion => _installed().FirstOrDefault(p => p.Id == ServerCorePackage)?.Version;

    /// <summary><c>GET /</c>: the marketplace, the policy, this platform and the server's version.</summary>
    public JsonObject Info() => new()
    {
        ["marketplaceUrl"] = Url,
        ["install"] = Install,
        ["platform"] = Platform,
        ["serverVersion"] = ServerVersion,
        ["enabled"] = _plugins.Enabled,
    };

    // ---------------------------------------------------------------- JSON and ranges

    private static string? Str(JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static bool? Bool(JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? v.GetValue<bool>() : null;

    private static bool IsTrue(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    [GeneratedRegex(@"^sha512-[A-Za-z0-9+/]+={0,2}$")]
    private static partial Regex Sha512();

    /// <summary><c>sha512-&lt;base64&gt;</c> of the bytes.</summary>
    public static string Sha512Integrity(ReadOnlySpan<byte> bytes) => $"sha512-{Convert.ToBase64String(SHA512.HashData(bytes))}";

    [GeneratedRegex(@"^v?(\d+)(?:\.(\d+|[xX*]))?(?:\.(\d+|[xX*]))?(?:-([0-9A-Za-z-.]+))?$")]
    private static partial Regex Partial();

    [GeneratedRegex(@"^(\^|~|>=|<=|>|<|=)?(.+)$")]
    private static partial Regex Comparator();

    /// <summary>
    /// True when <paramref name="version"/> is in the range: a NuGet range (<c>[1.0.0-beta.29, 2.0.0)</c>) or an npm one
    /// (<c>^1.0.0-beta.29</c>, <c>&gt;=1.0.0 &lt;2</c>, <c>1.x || 2.x</c>), prereleases compared like releases. An empty
    /// range accepts every version; one it cannot read accepts none.
    /// </summary>
    public static bool SatisfiesServerRange(string version, string? range)
    {
        var text = (range ?? string.Empty).Trim();
        if (text.Length == 0 || text is "*" or "latest") return true;
        if (text[0] is '[' or '(') return NuGetPackage.SatisfiesNuGetRange(version, text);
        if (!NuGetPackage.IsVersion(version)) return false;
        return text.Split("||").Any(set =>
        {
            var normalized = Regex.Replace(set.Trim(), @"(>=|<=|>|<|=|\^|~)\s+", "$1");
            var hyphen = Regex.Match(normalized, @"^(\S+)\s+-\s+(\S+)$");
            var tests = Comparators(hyphen.Success ? $">={hyphen.Groups[1].Value} <={hyphen.Groups[2].Value}" : normalized);
            return tests != null && tests.All(t => t(version));
        });
    }

    private static List<Func<string, bool>>? Comparators(string set)
    {
        var tests = new List<Func<string, bool>>();
        static int Cmp(string a, string b) => NuGetPackage.CompareVersions(a, b);
        foreach (var token in set.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token is "*" or "x" or "X") continue;
            var m = Comparator().Match(token);
            var op = m.Groups[1].Success ? m.Groups[1].Value : string.Empty;
            var p = Partial().Match(m.Groups[2].Value);
            if (!p.Success) return null;
            int? Num(int i) => p.Groups[i].Success && !Regex.IsMatch(p.Groups[i].Value, "^[xX*]$")
                ? int.Parse(p.Groups[i].Value, CultureInfo.InvariantCulture) : null;
            var major = Num(1)!.Value;
            var minor = Num(2);
            var patch = minor == null ? null : Num(3);
            var pre = p.Groups[4].Success ? p.Groups[4].Value : null;
            var low = $"{major}.{minor ?? 0}.{patch ?? 0}{(pre != null ? "-" + pre : string.Empty)}";
            string? high = null;
            if (op == "^")
            {
                if (major > 0 || minor == null) high = $"{major + 1}.0.0-0";
                else if (minor > 0 || patch == null) high = $"0.{minor + 1}.0-0";
                else high = $"0.0.{patch + 1}-0";
            }
            else if (op == "~")
            {
                high = minor == null ? $"{major + 1}.0.0-0" : $"{major}.{minor + 1}.0-0";
            }
            else if (op is "" or "=")
            {
                if (minor == null) high = $"{major + 1}.0.0-0";
                else if (patch == null) high = $"{major}.{minor + 1}.0-0";
                else
                {
                    tests.Add(v => Cmp(v, low) == 0);
                    continue;
                }
            }
            switch (op)
            {
                case ">": tests.Add(v => Cmp(v, low) > 0); break;
                case "<": tests.Add(v => Cmp(v, low) < 0); break;
                case "<=": tests.Add(v => Cmp(v, low) <= 0); break;
                default: tests.Add(v => Cmp(v, low) >= 0); break;
            }
            if (high != null)
            {
                var h = high;
                tests.Add(v => Cmp(v, h) < 0);
            }
        }
        return tests;
    }

    /// <summary>The platforms of an item: <c>{ dotnet: {...}, node: {...} }</c> from either form (map or list).</summary>
    private static Dictionary<string, JsonObject> PlatformsOf(JsonObject item)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        switch (item["platforms"])
        {
            case JsonArray list:
                foreach (var p in list.OfType<JsonObject>())
                    if (Str(p, "platform") is { } platform && Str(p, "package") != null) result[platform] = p;
                break;
            case JsonObject map:
                foreach (var (key, value) in map)
                    if (value is JsonObject p && Str(p, "package") != null) result[key] = p;
                break;
        }
        return result;
    }

    /// <summary>This platform's versions: the plugin's flat list (each with its <c>platform</c>), else the platform's own.</summary>
    private static List<JsonObject>? PlatformVersions(JsonObject item, JsonObject own)
    {
        if (item["versions"] is JsonArray all)
            return all.OfType<JsonObject>().Where(v => (Str(v, "platform") ?? Platform) == Platform).ToList();
        return own["versions"] is JsonArray versions ? versions.OfType<JsonObject>().ToList() : null;
    }

    /// <summary>The listed versions of this platform, newest first (its <c>latest</c> alone for a list item).</summary>
    private static List<JsonObject> ListedVersions(JsonObject item, JsonObject own)
    {
        var versions = PlatformVersions(item, own)
            ?? (Str(own, "latest") is { } latest ? [new JsonObject { ["version"] = latest, ["status"] = "listed", ["serverRange"] = Str(own, "serverRange") }] : []);
        return versions.Where(v => NuGetPackage.IsVersion(Str(v, "version")) && (Str(v, "status") ?? "listed") == "listed")
            .OrderByDescending(v => Str(v, "version")!, Comparer<string>.Create(NuGetPackage.CompareVersions)).ToList();
    }

    /// <summary>Whether the plugin runs without the host's code: the version's, else the platform's, else the item's <c>autoInstall</c>.</summary>
    private static (bool AutoInstall, string? Reason) AutoInstallOf(JsonObject item, JsonObject? own, JsonObject? version = null)
    {
        foreach (var source in new[] { version, own, item })
        {
            if (Bool(source, "autoInstall") is { } auto) return auto ? (true, null) : (false, Str(source, "autoInstallReason"));
        }
        return (true, null);
    }

    /// <summary>The fields of a list item that describe the platform the marketplace was asked for.</summary>
    private static readonly string[] PlatformViewFields = ["latest", "version", "compatible", "reason", "autoInstall", "autoInstallReason", "autoInstallDerived", "needsConfiguration"];

    /// <summary>
    /// A list item without the marketplace's view of the platform it was asked for (another one's, or none), so this
    /// server's annotation comes from its own package only.
    /// </summary>
    private static JsonObject WithoutPlatformView(JsonObject item)
    {
        var copy = item.DeepClone().AsObject();
        foreach (var key in PlatformViewFields) copy.Remove(key);
        return copy;
    }

    private static string? RangeOf(JsonObject? version, JsonObject own) => Str(version, "serverRange") ?? Str(own, "serverRange");

    // ---------------------------------------------------------------- browsing

    private string PlatformQuery()
    {
        var qs = $"kind=server&platform={Platform}";
        return ServerVersion is { } server ? $"{qs}&serverVersion={Uri.EscapeDataString(server)}" : qs;
    }

    /// <summary>
    /// <c>GET /plugins</c>: the marketplace's server plugins, annotated for this server. Throws 502 when it is unreachable.
    /// <paramref name="platform"/>: <c>this</c> (default) the ones with a .NET package, checked against this server's
    /// version; <c>all</c> every server plugin; or <c>node</c>, <c>python</c>, <c>dotnet</c>, passed on to the marketplace
    /// (anything else: 400). Plugins without a .NET package are listed but not installable (<c>not available for dotnet</c>),
    /// also when the marketplace ignores the filter.
    /// </summary>
    public async Task<JsonObject> SearchAsync(string? query = null, int? page = null, int? pageSize = null, string? platform = null, CancellationToken cancellationToken = default)
    {
        var filter = string.IsNullOrEmpty(platform) ? "this" : platform;
        if (!PlatformFilters.Contains(filter)) throw new ConsoleMarketplaceException(400, $"invalid platform: {filter} ({string.Join(", ", PlatformFilters)})");
        var asked = filter == "this" ? Platform : filter == "all" ? null : filter;
        // The marketplace's view of an item (latest, compatible, reason, autoInstall) is this server's only when it was asked for this platform
        var ownView = asked == Platform;
        var qs = ownView ? PlatformQuery() : asked != null ? $"kind=server&platform={asked}" : "kind=server";
        var q = query?.Trim();
        if (!string.IsNullOrEmpty(q)) qs += $"&query={Uri.EscapeDataString(q.Length > 200 ? q[..200] : q)}";
        if (page != null) qs += $"&page={page}";
        if (pageSize != null) qs += $"&pageSize={pageSize}";
        // The store's answer is what is kept (the annotations follow what is installed now)
        var url = $"{Url}{ConsoleMarketplace.MarketplaceApiPath}/plugins?{qs}";
        var body = await Lists.ReadAsync("search", url, async () => await GetJsonAsync(url, CancellationToken.None) as JsonObject ?? throw new ConsoleMarketplaceException(502, "plugin store unreachable"));
        if (body["items"] is not JsonArray all) throw new ConsoleMarketplaceException(502, "plugin store unreachable");
        var items = all.OfType<JsonObject>().Where(i => QdServerPlugins.IsValidName(Str(i, "name")) && Str(i, "kind") == "server").ToList();
        var filtered = items.Count == all.Count;
        var annotated = new JsonArray();
        foreach (var item in items)
        {
            var copy = item.DeepClone().AsObject();
            Annotate(copy, ownView ? item : WithoutPlatformView(item));
            annotated.Add(copy);
        }
        static bool IsNum(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number;
        return new JsonObject
        {
            ["items"] = annotated,
            ["total"] = filtered && IsNum(body["total"]) ? body["total"]!.DeepClone() : items.Count,
            ["page"] = IsNum(body["page"]) ? body["page"]!.DeepClone() : page ?? 1,
            ["pageSize"] = IsNum(body["pageSize"]) ? body["pageSize"]!.DeepClone() : pageSize ?? items.Count,
        };
    }

    /// <summary>The kept answers of the store's lists and details (<c>search</c> and <c>details</c> only; installs ask the store).</summary>
    public StoreListCache Lists { get; } = new("server");

    /// <summary><c>GET /plugins/{name}</c>: one plugin with its platforms and versions (this platform's with <c>allowed</c> and <c>blockedReason</c>).</summary>
    public async Task<JsonObject> DetailsAsync(string? name, CancellationToken cancellationToken = default)
    {
        var plugin = await Lists.ReadAsync("details", name ?? "", () => FetchPluginAsync(name, CancellationToken.None)); // shared: one caller leaving never cancels the others
        var copy = plugin.DeepClone().AsObject();
        var own = PlatformsOf(plugin).GetValueOrDefault(Platform);
        if (own != null && copy["versions"] is JsonArray versions)
        {
            foreach (var v in versions.OfType<JsonObject>())
            {
                if ((Str(v, "platform") ?? Platform) != Platform) continue;
                var reason = VersionBlockedReason(plugin, own, v);
                v["allowed"] = reason == null;
                if (reason != null) v["blockedReason"] = reason;
            }
        }
        Annotate(copy, plugin);
        return copy;
    }

    private void Annotate(JsonObject target, JsonObject item)
    {
        var platforms = PlatformsOf(item);
        var own = platforms.GetValueOrDefault(Platform);
        var record = RecordOf(Str(item, "name")!);
        var auto = AutoInstallOf(item, own);
        JsonObject? platform = null;
        bool compatible = false;
        string? reason = null;
        string? latest = null;
        if (own != null && PlatformVersions(item, own) == null)
        {
            // A list item: the marketplace says whether it runs here (it was given this server's version)
            compatible = Bool(item, "compatible") != false;
            latest = Str(item, "latest") ?? (compatible ? Str(own, "latest") : null);
            if (!compatible) reason = Str(item, "reason") ?? "not compatible with this server";
        }
        else if (own != null)
        {
            var listed = ListedVersions(item, own);
            var server = ServerVersion;
            var fitting = listed.FirstOrDefault(v => server == null || SatisfiesServerRange(server, RangeOf(v, own)));
            compatible = fitting != null;
            latest = Str(fitting, "version");
            if (!compatible)
                reason = listed.Count > 0 ? $"needs server {RangeOf(listed[0], own)} (this server has {server})" : $"no listed version for {Platform}";
        }
        if (own != null)
        {
            platform = new JsonObject
            {
                ["package"] = Str(own, "package"),
                ["latest"] = latest,
                ["installed"] = record?.Version,
                ["compatible"] = compatible,
            };
            if (reason != null) platform["reason"] = reason;
        }
        var blocked = BlockedReason(item, own, own == null ? null : (compatible, reason), auto);
        target["platform"] = platform;
        target["otherPlatforms"] = new JsonArray(platforms.Keys.Where(p => p != Platform).Select(p => (JsonNode?)p).ToArray());
        target["autoInstall"] = auto.AutoInstall;
        if (auto.Reason != null) target["autoInstallReason"] = auto.Reason;
        var code = record == null && own != null ? AddedInCode(Str(own, "package")!) : null;
        var installedVersion = record?.Version ?? code?.Version;
        target["installed"] = record != null
            ? new JsonObject { ["version"] = record.Version, ["source"] = "marketplace" }
            : code != null ? new JsonObject { ["version"] = code.Value.Version, ["source"] = "code" } : null;
        target["updateAvailable"] = installedVersion != null && latest != null && NuGetPackage.CompareVersions(latest, installedVersion) > 0;
        target["allowed"] = blocked == null;
        if (blocked != null) target["blockedReason"] = blocked;
    }

    /// <summary><c>server plugins disabled</c>, <c>install disabled</c>, <c>unverified publisher</c>, <c>not available for dotnet</c>, <c>needs setup in code</c>, the range.</summary>
    private string? BlockedReason(JsonObject item, JsonObject? own, (bool Compatible, string? Reason)? platform, (bool AutoInstall, string? Reason) auto)
    {
        if (!_plugins.Enabled) return "server plugins disabled";
        if (Install == "off") return "install disabled";
        if (Install == "verified" && !IsTrue(item["publisher"]?["verified"])) return "unverified publisher";
        if (own == null) return $"not available for {Platform}";
        if (!auto.AutoInstall) return "needs setup in code";
        if (platform is { Compatible: false } p) return p.Reason;
        return null;
    }

    private string? VersionBlockedReason(JsonObject plugin, JsonObject own, JsonObject v)
    {
        var server = ServerVersion;
        var compatible = server == null || SatisfiesServerRange(server, RangeOf(v, own));
        var reason = BlockedReason(plugin, own, (compatible, compatible ? null : $"needs server {RangeOf(v, own)} (this server has {server})"),
            AutoInstallOf(plugin, own, v));
        if (reason != null) return reason;
        if ((Str(v, "status") ?? "listed") != "listed") return $"version {Str(v, "status")}";
        return null;
    }

    private async Task<JsonNode?> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        var what = url.StartsWith(Url, StringComparison.Ordinal) ? "plugin store unreachable" : "NuGet feed unreachable";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await _http.SendAsync(request, timeout.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new ConsoleMarketplaceException(502, what);
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        }
        catch (Exception ex) when (ex is not ConsoleMarketplaceException && !cancellationToken.IsCancellationRequested)
        {
            throw new ConsoleMarketplaceException(502, what);
        }
    }

    private async Task<JsonObject> FetchPluginAsync(string? name, CancellationToken cancellationToken)
    {
        if (!QdServerPlugins.IsValidName(name)) throw new ConsoleMarketplaceException(400, "invalid plugin name");
        if (await GetJsonAsync($"{Url}{ConsoleMarketplace.MarketplaceApiPath}/plugins/{Uri.EscapeDataString(name!)}?{PlatformQuery()}", cancellationToken)
            is not JsonObject plugin)
            throw new ConsoleMarketplaceException(404, $"plugin not found: {name}");
        if (Str(plugin, "name") != name) throw new ConsoleMarketplaceException(502, "plugin store unreachable");
        return plugin;
    }

    // ---------------------------------------------------------------- installed

    private QdServerPluginRecord? RecordOf(string name) => _plugins.Records().FirstOrDefault(r => r.Name == name);

    /// <summary>Loaded in this process (registered, or waiting for its settings or its dependencies).</summary>
    private static bool Running(QdServerPluginState s) =>
        s.Status is QdServerPluginStatuses.Loaded or QdServerPluginStatuses.NeedsConfiguration or QdServerPluginStatuses.NeedsDependencies;

    /// <summary>This process's states of installed plugins (not those added in code).</summary>
    private IEnumerable<QdServerPluginState> MarketplaceStates() => _plugins.States().Where(s => s.Source == QdServerPluginSources.Marketplace);

    private QdServerPluginState? LoadedOf(string name) => MarketplaceStates().FirstOrDefault(s => s.Name == name && Running(s));

    /// <summary>One installed plugin with how it runs in this process.</summary>
    public InstalledServerPlugin View(QdServerPluginRecord record)
    {
        var state = MarketplaceStates().FirstOrDefault(s => s.Name == record.Name);
        var loaded = state != null && Running(state) ? state.Version : null;
        string status;
        var error = record.Error;
        if (state != null && state.Version == record.Version && (state.Status != QdServerPluginStatuses.Loaded))
        {
            status = state.Status;
            error = state.Error ?? error;
        }
        else
        {
            status = loaded == record.Version ? QdServerPluginStatuses.Loaded : "pending";
        }
        var dependencies = loaded == record.Version ? state!.Dependencies : null;
        if (dependencies == null && record.UnmetDependencies is { Count: > 0 }) dependencies = record.UnmetDependencies;
        var declared = Fields(QdPluginDependencyResolver.Normalize(record.Declaration()));
        var dependents = DependentsOf(record.Name).Select(d => d.Name).ToList();
        return new InstalledServerPlugin
        {
            Name = record.Name,
            Package = record.Package,
            Version = record.Version,
            Title = record.Title ?? record.Name,
            Icon = record.Icon,
            Description = record.Description,
            InstalledAt = record.InstalledAt,
            InstalledBy = record.InstalledBy,
            Status = status,
            LoadedVersion = loaded,
            Error = status is QdServerPluginStatuses.Loaded or "pending" ? null : error,
            Missing = status == QdServerPluginStatuses.NeedsConfiguration ? state?.Missing : null,
            Settings = state?.Settings ?? record.Settings,
            Requires = declared.Requires,
            Optional = declared.Optional,
            RequiresCapability = declared.Capabilities,
            Provides = declared.Provides,
            Capabilities = record.Capabilities is { Count: > 0 } caps ? [.. QdPluginCapabilities.Normalize(caps)] : null,
            Dependencies = dependencies is { Count: > 0 } ? dependencies.Select(d => d.Clone()).ToList() : null,
            Dependents = dependents.Count > 0 ? dependents : null,
            Auto = record.Auto == true ? true : null,
            Setup = record.Setup?.State,
        };
    }

    /// <summary><c>GET /installed</c>: the installed plugins, then the removed ones still running; <c>updateAvailable</c> when the marketplace answers.</summary>
    public async Task<IReadOnlyList<InstalledServerPlugin>> InstalledAsync(bool checkUpdates = false, CancellationToken cancellationToken = default)
    {
        await _plugins.CheckSettingsAsync();
        var records = _plugins.Records();
        var views = records.Select(View).ToList();
        foreach (var s in MarketplaceStates())
        {
            if (!Running(s) || records.Any(r => r.Name == s.Name)) continue;
            views.Add(new InstalledServerPlugin
            {
                Name = s.Name, Package = s.Package, Version = s.Version, Title = s.Name, InstalledAt = string.Empty, InstalledBy = string.Empty,
                Status = "removed", LoadedVersion = s.Version,
            });
        }
        if (!checkUpdates) return views;
        var checkedViews = await Task.WhenAll(views.Select(async v =>
        {
            if (v.Status == "removed") return v;
            try
            {
                var plugin = await FetchPluginAsync(v.Name, cancellationToken);
                var copy = new JsonObject();
                Annotate(copy, plugin);
                var latest = Str(copy["platform"], "latest");
                return v.With(updateAvailable: latest != null && NuGetPackage.CompareVersions(latest, v.Version) > 0);
            }
            catch (ConsoleMarketplaceException)
            {
                return v;
            }
        }));
        return checkedViews;
    }

    // ---------------------------------------------------------------- changes

    /// <summary>Runs changes one at a time; a file system error on the plugins folder becomes a 500 naming the folder.</summary>
    private async Task<T> ExclusiveAsync<T>(Func<Task<T>> action)
    {
        await _changes.WaitAsync();
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && PluginsFolder.ErrorFor(ex, _plugins.Dir, FolderHint) != null)
        {
            _logger.LogError("[qd-admin] server plugin store: the plugins folder cannot be written: {Failure}", QdLogSafe.Failure(ex));
            throw new ConsoleMarketplaceException(500, PluginsFolder.ErrorFor(ex, _plugins.Dir, FolderHint)!);
        }
        finally
        {
            _changes.Release();
        }
    }

    /// <summary><c>POST /installed</c>: installs this platform's package of <paramref name="name"/> (the newest compatible version, or <paramref name="version"/>), with the plugins it requires.</summary>
    public Task<InstalledServerPlugin> InstallPluginAsync(string? name, string? version, ConsoleMarketplaceActor actor, CancellationToken cancellationToken = default) =>
        InstallPluginAsync(name, version, actor, new ServerPluginChangeOptions(), cancellationToken);

    /// <summary>
    /// <c>POST /installed</c>: installs this platform's package of <paramref name="name"/> (the newest compatible version,
    /// or <paramref name="version"/>), with the plugins it requires first (the plan's <c>install</c> and <c>update</c>,
    /// dependencies before dependents; <see cref="ServerPluginChangeOptions.Dependencies"/> false installs it alone, it
    /// then shows <c>needs-dependencies</c>). A conflict refuses everything (409 <c>dependency-conflict</c> with the
    /// plan); a failure stops there and says what was installed (<c>installed</c>).
    /// </summary>
    public Task<InstalledServerPlugin> InstallPluginAsync(string? name, string? version, ConsoleMarketplaceActor actor, ServerPluginChangeOptions options,
        CancellationToken cancellationToken = default) =>
        ExclusiveAsync(async () =>
        {
            var (plugin, own, target) = await PrepareAsync(name, version, cancellationToken);
            var pluginName = Str(plugin, "name")!;
            if (RecordOf(pluginName) is { } existing) throw new ConsoleMarketplaceException(409, $"already installed: {pluginName}@{existing.Version}");
            var installed = new List<ServerPluginInstalledItem>();
            if (options.Dependencies)
            {
                var (plan, steps) = await PlanChangeAsync("install", plugin, own, target, cancellationToken);
                if (!plan.Ok)
                    throw new ConsoleMarketplaceException(409, $"dependency conflict: {string.Join("; ", plan.Conflicts.Select(c => c.Message))}",
                        details: new JsonObject { ["code"] = "dependency-conflict", ["plan"] = PlanJson(plan) });
                await RunStepsAsync(steps, actor, installed, cancellationToken);
            }
            var record = await InstallPackageAsync(plugin, own, target, actor, cancellationToken);
            _plugins.Save([.. _plugins.Records().Where(r => r.Name != record.Name), record]);
            var restartRequired = SyncRestart(record.Name, $"Install {record.Name} {record.Version}");
            await ChangedAsync("install", record, actor, null);
            installed.Add(new ServerPluginInstalledItem(record.Name, record.Version));
            return View(record).With(restartRequired: restartRequired, installed: installed);
        });

    /// <summary><c>PUT /installed/{name}</c>: updates to <paramref name="version"/> (default the newest compatible one); <c>changed: false</c> when it already is.</summary>
    public Task<InstalledServerPlugin> UpdatePluginAsync(string? name, string? version, ConsoleMarketplaceActor actor, CancellationToken cancellationToken = default) =>
        UpdatePluginAsync(name, version, actor, new ServerPluginChangeOptions(), cancellationToken);

    /// <summary>
    /// <c>PUT /installed/{name}</c>: updates to <paramref name="version"/> (default the newest compatible one), with what the
    /// new version requires first; <c>changed: false</c> when it already is. Refused (409 <c>breaks-dependents</c> with
    /// the plan) when an installed plugin requires a range the new version leaves, unless <see cref="ServerPluginChangeOptions.Force"/>.
    /// </summary>
    public Task<InstalledServerPlugin> UpdatePluginAsync(string? name, string? version, ConsoleMarketplaceActor actor, ServerPluginChangeOptions options,
        CancellationToken cancellationToken = default) =>
        ExclusiveAsync(async () =>
        {
            if (!QdServerPlugins.IsValidName(name)) throw new ConsoleMarketplaceException(400, "invalid plugin name");
            var current = RecordOf(name!) ?? throw new ConsoleMarketplaceException(404, $"not installed: {name}");
            var (plugin, own, target) = await PrepareAsync(name, version, cancellationToken);
            var package = Str(own, "package")!;
            if (!string.Equals(package, current.Package, StringComparison.OrdinalIgnoreCase))
                throw new ConsoleMarketplaceException(409, $"the plugin store's package is {package}, {current.Package} is installed: remove it first");
            var targetVersion = Str(target, "version")!;
            if (string.Equals(targetVersion, current.Version, StringComparison.OrdinalIgnoreCase))
                return View(current).With(restartRequired: RestartPending(current.Name), changed: false, previousVersion: current.Version);
            var (plan, steps) = await PlanChangeAsync("update", plugin, own, target, cancellationToken);
            var breaks = plan.Conflicts.Where(c => c.Reason == "breaks-dependent").ToList();
            var others = plan.Conflicts.Where(c => c.Reason != "breaks-dependent").ToList();
            if (others.Count > 0)
                throw new ConsoleMarketplaceException(409, $"dependency conflict: {string.Join("; ", others.Select(c => c.Message))}",
                    details: new JsonObject { ["code"] = "dependency-conflict", ["plan"] = PlanJson(plan) });
            if (breaks.Count > 0 && !options.Force)
                throw new ConsoleMarketplaceException(409, $"breaks dependents: {string.Join("; ", breaks.Select(c => c.Message))} (force to update anyway)",
                    details: new JsonObject { ["code"] = "breaks-dependents", ["plan"] = PlanJson(plan) });
            var installed = new List<ServerPluginInstalledItem>();
            await RunStepsAsync(steps, actor, installed, cancellationToken);
            var record = await InstallPackageAsync(plugin, own, target, actor, cancellationToken);
            if (current.Auto == true) record.Auto = true;
            // Updating keeps where the wizard stands (a new version that asks for more shows needs-configuration; the wizard reopens by hand)
            record.Setup = current.Setup;
            _plugins.Save(_plugins.Records().Select(r => r.Name == record.Name ? record : r).ToList());
            // The old version's files stay while this process may run them: removed unless they are loaded
            if (LoadedOf(current.Name)?.Version != current.Version) DeleteVersion(current.Package, current.Version);
            var restartRequired = SyncRestart(record.Name, $"Update {record.Name} {current.Version} -> {record.Version}");
            await ChangedAsync("update", record, actor, current.Version);
            installed.Add(new ServerPluginInstalledItem(record.Name, record.Version));
            return View(record).With(restartRequired: restartRequired, changed: true, previousVersion: current.Version, installed: installed);
        });

    /// <summary><c>DELETE /installed/{name}</c>: uninstalls the package; it keeps running until a restart.</summary>
    public Task<InstalledServerPlugin> RemovePluginAsync(string? name, ConsoleMarketplaceActor actor) =>
        RemovePluginAsync(name, actor, new ServerPluginChangeOptions());

    /// <summary>
    /// <c>DELETE /installed/{name}</c>: uninstalls the package; it keeps running until a restart. Refused (409
    /// <c>has-dependents</c> with them) while installed or loaded plugins require it, unless <see cref="ServerPluginChangeOptions.Force"/>.
    /// </summary>
    public Task<InstalledServerPlugin> RemovePluginAsync(string? name, ConsoleMarketplaceActor actor, ServerPluginChangeOptions options) =>
        ExclusiveAsync(async () =>
        {
            if (!QdServerPlugins.IsValidName(name)) throw new ConsoleMarketplaceException(400, "invalid plugin name");
            if (!_plugins.Enabled) throw new ConsoleMarketplaceException(403, "server plugins disabled");
            var current = RecordOf(name!) ?? throw new ConsoleMarketplaceException(404, $"not installed: {name}");
            var dependents = DependentsOf(current.Name);
            if (dependents.Count > 0 && !options.Force)
                throw new ConsoleMarketplaceException(409,
                    $"has dependents: {string.Join(", ", dependents.Select(d => d.Name))} require {current.Name} (force to remove it anyway)",
                    details: new JsonObject { ["code"] = "has-dependents", ["dependents"] = System.Text.Json.JsonSerializer.SerializeToNode(dependents) });
            _plugins.Save(_plugins.Records().Where(r => r.Name != current.Name).ToList());
            await ForgetSetupAsync(current.Name);
            var loaded = LoadedOf(current.Name);
            if (loaded == null) DeleteVersion(current.Package, current.Version);
            var restartRequired = SyncRestart(current.Name, $"Remove {current.Name} {current.Version}");
            await ChangedAsync("remove", current, actor, null);
            var view = View(current);
            return view.With(restartRequired: restartRequired, status: loaded != null ? "removed" : view.Status);
        });

    /// <summary>Deletes a version's folder (and the package's when empty); errors are logged (files in use on Windows).</summary>
    private void DeleteVersion(string package, string version)
    {
        try
        {
            var dir = _plugins.VersionDir(package, version);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            var parent = Path.GetDirectoryName(dir)!;
            if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning("[qd-admin] could not delete {Package} {Version}: {Error}", package, version, ex.Message);
        }
    }

    /// <summary>The plugin, this platform's package and the version to install, after the policy, platform, setup and range checks.</summary>
    private async Task<(JsonObject Plugin, JsonObject Own, JsonObject Target)> PrepareAsync(string? name, string? version, CancellationToken cancellationToken)
    {
        if (!QdServerPlugins.IsValidName(name)) throw new ConsoleMarketplaceException(400, "invalid plugin name");
        if (version != null && !NuGetPackage.IsVersion(version)) throw new ConsoleMarketplaceException(400, "invalid version");
        if (!_plugins.Enabled) throw new ConsoleMarketplaceException(403, "server plugins disabled");
        var plugin = await FetchPluginAsync(name, cancellationToken);
        if (Str(plugin, "kind") != "server") throw new ConsoleMarketplaceException(400, $"not a server plugin: {name}");
        if (Install == "off") throw new ConsoleMarketplaceException(403, "install disabled");
        if (Install == "verified" && !IsTrue(plugin["publisher"]?["verified"])) throw new ConsoleMarketplaceException(403, "publisher not verified");
        var own = PlatformsOf(plugin).GetValueOrDefault(Platform) ?? throw new ConsoleMarketplaceException(400, $"not available for {Platform}: {name}");
        if (!QdServerPlugins.IsValidPackage(Str(own, "package"))) throw new ConsoleMarketplaceException(502, "invalid plugin store record: package");
        var listed = ListedVersions(plugin, own);
        var server = ServerVersion;
        JsonObject? target;
        if (version != null)
        {
            target = listed.FirstOrDefault(v => string.Equals(Str(v, "version"), version, StringComparison.OrdinalIgnoreCase))
                ?? throw new ConsoleMarketplaceException(404, $"version not found: {name}@{version}");
        }
        else
        {
            target = listed.FirstOrDefault(v => server == null || SatisfiesServerRange(server, RangeOf(v, own))) ?? listed.FirstOrDefault()
                ?? throw new ConsoleMarketplaceException(404, $"no installable version: {name}");
        }
        var auto = AutoInstallOf(plugin, own, target);
        if (!auto.AutoInstall) throw new ConsoleMarketplaceException(400, $"needs setup in code{(auto.Reason != null ? $": {auto.Reason}" : string.Empty)}");
        var range = RangeOf(target, own);
        if (server != null && !SatisfiesServerRange(server, range))
            throw new ConsoleMarketplaceException(400, $"incompatible: {Str(own, "package")}@{Str(target, "version")} needs server {range} (this server has {server})");
        var package = Str(own, "package")!;
        if (AddedInCode(package) is { } code && !IsBuiltIn(name, package, code))
            throw new ConsoleMarketplaceException(409, $"already added in code: {package}{(code.Version != null ? $"@{code.Version}" : "")}");
        return (plugin, own, target);
    }

    /// <summary>
    /// A plugin whose package the host has without adding it (<c>filesystem</c>, part of the server on .NET; a dependency
    /// of another package) and that has an entry there: its install turns the host's copy on, nothing is downloaded (see
    /// <see cref="QdServerPlugins.HostEntry"/>).
    /// </summary>
    private static bool IsBuiltIn(string? name, string package, (string? Version, bool Listed)? code = null) =>
        code is not { Listed: true } && QdServerPlugins.HostEntry(name, package) != null;

    /// <summary>
    /// The package as the host adds it in its code: listed among the installed plugins not from the marketplace, or an
    /// assembly the host references; its version when listed. Null when the host does not have it.
    /// </summary>
    private (string? Version, bool Listed)? AddedInCode(string package)
    {
        var listed = _installed().FirstOrDefault(p => string.Equals(p.Id, package, StringComparison.OrdinalIgnoreCase) && p.Source != QdInstalledPlugin.MarketplaceSource);
        if (listed != null) return (string.IsNullOrEmpty(listed.Version) ? null : listed.Version, true);
        return QdPluginLoadContext.HostHas(package) ? (null, false) : null;
    }

    /// <summary>The flat container URL of a package (<c>{feed}/{id}/{version}/{id}.{version}.nupkg</c>, lower case).</summary>
    public string PackageUrl(string id, string version)
    {
        var lid = id.ToLowerInvariant();
        var lver = version.ToLowerInvariant();
        return $"{NuGetFeed}/{Uri.EscapeDataString(lid)}/{Uri.EscapeDataString(lver)}/{Uri.EscapeDataString(lid)}.{Uri.EscapeDataString(lver)}.nupkg";
    }

    private async Task<byte[]> DownloadAsync(string id, string version, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync(PackageUrl(id, version), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
        {
            throw new ConsoleMarketplaceException(502, $"download failed: {id} {version}");
        }
        using (response)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                throw new ConsoleMarketplaceException(404, $"not on the NuGet feed: {id}@{version}");
            if (!response.IsSuccessStatusCode) throw new ConsoleMarketplaceException(502, $"download failed: {id} {version} ({(int)response.StatusCode})");
            if (response.Content.Headers.ContentLength > MaxPackageBytes) throw new ConsoleMarketplaceException(502, $"package too large: {id}");
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > MaxPackageBytes) throw new ConsoleMarketplaceException(502, $"package too large: {id}");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
    }

    /// <summary>The lowest version on the feed in a NuGet range (stable ones unless the range's minimum is a prerelease).</summary>
    private async Task<string?> ResolveAsync(string id, string? range, CancellationToken cancellationToken)
    {
        var index = await GetJsonAsync($"{NuGetFeed}/{Uri.EscapeDataString(id.ToLowerInvariant())}/index.json", cancellationToken);
        var minimum = NuGetPackage.RangeMinimum(range);
        var prerelease = minimum?.Contains('-') == true;
        var versions = (index?["versions"] as JsonArray)?.Select(v => v is JsonValue j && j.GetValueKind() == JsonValueKind.String ? j.GetValue<string>() : null)
            .OfType<string>().Where(v => NuGetPackage.IsVersion(v) && (prerelease || !v.Contains('-')) && NuGetPackage.SatisfiesNuGetRange(v, range))
            .OrderBy(v => v, Comparer<string>.Create(NuGetPackage.CompareVersions)).ToList();
        return versions?.FirstOrDefault() ?? minimum;
    }

    /// <summary>
    /// The version of the host's copy of <paramref name="id"/> when it is below <paramref name="range"/> (the plugin would
    /// get an older copy than it needs), else null (in or above the range, or a version the host does not tell).
    /// </summary>
    internal static string? HostBelowRange(string id, string? range, Func<string, string?>? hostVersion = null)
    {
        var minimum = NuGetPackage.RangeMinimum(range);
        var version = (hostVersion ?? QdPluginLoadContext.HostVersion)(id);
        if (minimum == null || version == null || !NuGetPackage.IsVersion(version)) return null;
        var compared = NuGetPackage.CompareVersions(version, minimum);
        var exclusive = (range ?? string.Empty).TrimStart().StartsWith('(');
        return compared < 0 || (compared == 0 && exclusive) ? version : null;
    }

    /// <summary>A package of the official server plugins (<c>Qodalis.Server.Plugin.*</c>), which the marketplace lists as plugins of their own.</summary>
    internal static bool IsServerPluginPackage(string id) => id.StartsWith("Qodalis.Server.Plugin.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The marketplace's record of the server plugin whose .NET package is <paramref name="package"/>: its newest listed
    /// version inside <paramref name="range"/> (and this server's range) with a sha512, and the dependencies it pins. Null
    /// when the marketplace lists no such plugin or version.
    /// </summary>
    private async Task<(string Version, string Integrity, Dictionary<string, List<(string Version, string Integrity)>> Pins)?> MarketplacePinAsync(
        string package, string? range, CancellationToken cancellationToken)
    {
        string? name = null;
        for (var page = 1; page <= 5 && name == null; page++)
        {
            if (await GetJsonAsync($"{Url}{ConsoleMarketplace.MarketplaceApiPath}/plugins?{PlatformQuery()}&pageSize=100&page={page}", cancellationToken)
                is not JsonObject body || body["items"] is not JsonArray items) break;
            name = items.OfType<JsonObject>()
                .FirstOrDefault(i => string.Equals(Str(PlatformsOf(i).GetValueOrDefault(Platform), "package"), package, StringComparison.OrdinalIgnoreCase))
                is { } item ? Str(item, "name") : null;
            if (items.Count < 100) break;
        }
        if (name == null) return null;
        var plugin = await FetchPluginAsync(name, cancellationToken);
        if (PlatformsOf(plugin).GetValueOrDefault(Platform) is not { } own
            || !string.Equals(Str(own, "package"), package, StringComparison.OrdinalIgnoreCase)) return null;
        var server = ServerVersion;
        var version = ListedVersions(plugin, own).FirstOrDefault(v =>
            NuGetPackage.SatisfiesNuGetRange(Str(v, "version")!, range)
            && (server == null || SatisfiesServerRange(server, RangeOf(v, own)))
            && Str(v, "integrity") is { } i && Sha512().IsMatch(i));
        return version == null ? null : (Str(version, "version")!, Str(version, "integrity")!, PinnedDependencies(version));
    }

    /// <summary>Packages the server never downloads: the framework's own.</summary>
    private static bool IsFramework(string id) =>
        id.Equals("NETStandard.Library", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("Microsoft.NETCore.", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("runtime.", StringComparison.OrdinalIgnoreCase)
        || id.Equals("Microsoft.AspNetCore.App", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Downloads the package, checks it against the marketplace's sha512 and itself, extracts its assemblies and those of
    /// the dependencies the server does not have, then moves them in place. Throws without changing anything when a check fails.
    /// </summary>
    private async Task<QdServerPluginRecord> InstallPackageAsync(JsonObject plugin, JsonObject own, JsonObject target, ConsoleMarketplaceActor actor,
        CancellationToken cancellationToken)
    {
        var package = Str(own, "package")!;
        var version = Str(target, "version")!;
        var integrity = Str(target, "integrity");
        if (integrity == null || !Sha512().IsMatch(integrity))
            throw new ConsoleMarketplaceException(502, "the plugin store record has no sha512 integrity");
        if (IsBuiltIn(Str(plugin, "name"), package, AddedInCode(package)))
        {
            // Part of the server: recorded with the server's copy's version, nothing downloaded or extracted
            return NewRecord(plugin, target, package, QdPluginLoadContext.HostVersion(package) ?? version, integrity, new Dictionary<string, string>(), actor);
        }
        var bytes = await DownloadAsync(package, version, cancellationToken);
        if (!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(Sha512Integrity(bytes)), System.Text.Encoding.ASCII.GetBytes(integrity)))
            throw new ConsoleMarketplaceException(502, $"integrity mismatch: {package}@{version}");

        var finalDir = _plugins.VersionDir(package, version);
        var staging = $"{finalDir}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.tmp";
        Directory.CreateDirectory(staging);
        Dictionary<string, string> files;
        JsonObject? manifest = null;
        try
        {
            var server = ServerVersion;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<NuGetDependency>();
            using (var zip = OpenPackage(bytes, package))
            {
                NuGetPackage.Nuspec nuspec;
                try
                {
                    nuspec = NuGetPackage.ReadNuspec(zip);
                }
                catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException)
                {
                    throw new ConsoleMarketplaceException(502, $"invalid package: {package} ({ex.Message})");
                }
                if (!string.Equals(nuspec.Id, package, StringComparison.OrdinalIgnoreCase) || NuGetPackage.CompareVersions(nuspec.Version, version) != 0)
                    throw new ConsoleMarketplaceException(502, $"the package is {nuspec.Id}@{nuspec.Version}, not {package}@{version}");
                var folder = NuGetPackage.LibFolder(zip)
                    ?? throw new ConsoleMarketplaceException(400, $"{package}@{version} has no assemblies for .NET {NuGetPackage.RuntimeVersion}");
                var main = zip.GetEntry($"{folder}{package}.dll")
                    ?? zip.Entries.FirstOrDefault(e => e.FullName.Equals($"{folder}{package}.dll", StringComparison.OrdinalIgnoreCase))
                    ?? throw new ConsoleMarketplaceException(400, $"{package}@{version} has no {package}.dll in {folder}");
                QdPluginAssemblyInfo info;
                try
                {
                    using var stream = new MemoryStream();
                    await using (var entry = main.Open()) await entry.CopyToAsync(stream, cancellationToken);
                    stream.Position = 0;
                    info = NuGetPackage.ReadPluginAssembly(stream);
                }
                catch (BadImageFormatException)
                {
                    throw new ConsoleMarketplaceException(502, $"invalid package: {package}.dll is not a .NET assembly");
                }
                if (!info.AutoInstall)
                    throw new ConsoleMarketplaceException(400, $"needs setup in code{(info.AutoInstallReason != null ? $": {info.AutoInstallReason}" : string.Empty)}");
                if (!info.HasEntry)
                    throw new ConsoleMarketplaceException(400, $"{package} declares no [assembly: QdPlugin(typeof(...))] entry");
                foreach (var dependency in nuspec.Dependencies)
                {
                    if (server != null && ServerCorePackages.Contains(dependency.Id, StringComparer.OrdinalIgnoreCase)
                        && !NuGetPackage.SatisfiesNuGetRange(server, dependency.Range))
                        throw new ConsoleMarketplaceException(400, $"incompatible: {package}@{version} needs server {dependency.Range} (this server has {server})");
                    queue.Enqueue(dependency);
                }
                Extract(zip, folder, staging, package);
                // The setup wizard's manifest (qodalis.json at the package's root) is kept with the plugin's files (hashed with them)
                if (QdPluginManifestFile.ReadFrom(zip, reason => _logger.LogWarning("[qd-admin] {Package}: {Reason}", package, reason)) is { } manifestBytes
                    && QdPluginManifestFile.Parse(manifestBytes, reason => _logger.LogWarning("[qd-admin] {Package}: {Reason}", package, reason)) is { } parsed)
                {
                    manifest = parsed;
                    // A malformed setup block is ignored as a whole (the install goes on); say why
                    QdPluginSetup.ParseOf(parsed, reason => _logger.LogWarning("[qd-admin] {Package}: the setup block of {File} is ignored: {Reason}", package, QdPluginManifestFile.FileName, reason));
                    await File.WriteAllBytesAsync(Path.Combine(staging, QdPluginManifestFile.FileName), manifestBytes, cancellationToken);
                }
                seen.Add(package);
            }

            // The dependencies the server does not have, from the same feed: the version the marketplace pins with its
            // sha512 (checked), else, for a dependency the host trusts, the lowest version of the range (as NuGet resolves)
            var pinned = PinnedDependencies(target);
            while (queue.Count > 0)
            {
                var dependency = queue.Dequeue();
                if (!seen.Add(dependency.Id) || IsFramework(dependency.Id)) continue;
                if (QdPluginLoadContext.HostHas(dependency.Id))
                {
                    // The plugin gets the host's copy: refused when it is older than the plugin needs
                    if (HostBelowRange(dependency.Id, dependency.Range) is { } hostVersion)
                        throw new ConsoleMarketplaceException(400,
                            $"incompatible dependency: {package} needs {dependency.Id} {dependency.Range}, the server has {hostVersion}");
                    continue;
                }
                if (seen.Count > MaxPackages) throw new ConsoleMarketplaceException(502, $"too many dependencies: {package}");
                if (!QdServerPlugins.IsValidPackage(dependency.Id)) throw new ConsoleMarketplaceException(502, $"invalid dependency: {dependency.Id}");
                string resolved;
                string? expected = null;
                if (PinFor(pinned, dependency.Id, dependency.Range) is { } pin)
                {
                    resolved = pin.Version;
                    expected = pin.Integrity;
                }
                else if (IsServerPluginPackage(dependency.Id)
                         && await MarketplacePinAsync(dependency.Id, dependency.Range, cancellationToken) is { } listedPlugin)
                {
                    // A server plugin's package (Qodalis.Server.Plugin.Databases.EfCore under the EF Core stores): the marketplace
                    // does not pin the host's packages, so its own record gives the version, the sha512 and its dependencies' pins
                    resolved = listedPlugin.Version;
                    expected = listedPlugin.Integrity;
                    foreach (var (id, pins) in listedPlugin.Pins)
                    {
                        if (!pinned.TryGetValue(id, out var have)) pinned[id] = have = [];
                        foreach (var extra in pins.Where(p => !have.Any(h => NuGetPackage.CompareVersions(h.Version, p.Version) == 0))) have.Add(extra);
                        have.Sort((a, b) => NuGetPackage.CompareVersions(b.Version, a.Version));
                    }
                }
                else if (Trusted(dependency.Id))
                {
                    resolved = await ResolveAsync(dependency.Id, dependency.Range, cancellationToken)
                        ?? throw new ConsoleMarketplaceException(502, $"dependency not found: {dependency.Id} {dependency.Range}");
                }
                else
                {
                    throw new ConsoleMarketplaceException(400,
                        $"untrusted dependency: {dependency.Id} (the plugin store gives no sha512 for it; a host can allow it with TrustedDependencies)");
                }
                var depBytes = await DownloadAsync(dependency.Id, resolved, cancellationToken);
                if (expected != null && !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(Sha512Integrity(depBytes)),
                        System.Text.Encoding.ASCII.GetBytes(expected)))
                    throw new ConsoleMarketplaceException(502, $"integrity mismatch: {dependency.Id}@{resolved}");
                using var zip = OpenPackage(depBytes, dependency.Id);
                NuGetPackage.Nuspec nuspec;
                try
                {
                    nuspec = NuGetPackage.ReadNuspec(zip);
                }
                catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException)
                {
                    throw new ConsoleMarketplaceException(502, $"invalid package: {dependency.Id} ({ex.Message})");
                }
                if (!string.Equals(nuspec.Id, dependency.Id, StringComparison.OrdinalIgnoreCase))
                    throw new ConsoleMarketplaceException(502, $"the package is {nuspec.Id}, not {dependency.Id}");
                foreach (var next in nuspec.Dependencies) queue.Enqueue(next);
                Extract(zip, NuGetPackage.LibFolder(zip), staging, dependency.Id);
            }

            files = QdServerPlugins.FileManifest(staging);
            if (Directory.Exists(finalDir)) Directory.Delete(finalDir, recursive: true);
            Directory.Move(staging, finalDir);
        }
        catch
        {
            try
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
            catch (IOException)
            {
                // left for the next install
            }
            throw;
        }

        return NewRecord(plugin, target, package, version, integrity, files, actor, manifest);
    }

    private QdServerPluginRecord NewRecord(JsonObject plugin, JsonObject target, string package, string version, string integrity, Dictionary<string, string> files,
        ConsoleMarketplaceActor actor, JsonObject? manifest = null)
    {
        var title = new[] { Str(plugin, "title"), Str(plugin, "name") }.First(t => !string.IsNullOrWhiteSpace(t))!.Trim();
        var description = Str(plugin, "description");
        // Its dependencies on other plugins, from the marketplace's version: its dependents are known without loading it
        var declared = Fields(DependenciesOf(target));
        return new QdServerPluginRecord
        {
            Name = Str(plugin, "name")!,
            Package = package,
            Version = version,
            Integrity = integrity,
            Files = files,
            Title = title.Length > 60 ? title[..60] : title,
            Icon = Str(plugin, "icon"),
            Description = description != null && description.Length > 500 ? description[..500] : description,
            InstalledAt = _time.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            InstalledBy = actor.UserName,
            Requires = declared.Requires,
            Optional = declared.Optional,
            RequiresCapability = declared.Capabilities,
            Provides = declared.Provides,
            // what it declared it does beyond its server (the package's `qodalis.capabilities`)
            Capabilities = QdPluginCapabilities.Normalize(QdPluginCapabilities.DeclarationOf(target)) is { Count: > 0 } declaredCapabilities ? declaredCapabilities : null,
            // Written as pending when the package's manifest says the plugin needs setup; a plugin without the file has none
            Setup = manifest != null && QdPluginSetup.Plan(manifest).HasSetup
                ? new QdPluginSetupRecord { State = QdPluginSetupStates.Pending, At = _time.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture), By = actor.UserName }
                : null,
        };
    }

    private static ZipArchive OpenPackage(byte[] bytes, string id)
    {
        try
        {
            return new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        }
        catch (InvalidDataException)
        {
            throw new ConsoleMarketplaceException(502, $"invalid package: {id} is not a .nupkg");
        }
    }

    /// <summary>
    /// Extracts a package's files into <paramref name="dir"/>: its <c>lib/&lt;tfm&gt;</c> folder's files at the top, its
    /// satellite assemblies in <c>&lt;culture&gt;/</c>, and the assets of this runtime and its fallbacks as in the package
    /// (<c>runtimes/&lt;rid&gt;/native/</c>, <c>runtimes/&lt;rid&gt;/lib/&lt;tfm&gt;/</c>). A file already there (from the
    /// plugin or an earlier dependency) wins, and an assembly the host has is never written (the plugin uses the host's:
    /// one copy). An entry that is not a plain file name is refused.
    /// </summary>
    private static void Extract(ZipArchive zip, string? folder, string dir, string package)
    {
        var files = new List<(ZipArchiveEntry Entry, string Path, bool Assembly)>();
        if (folder != null)
        {
            // The name after the folder as it is in the package: a drive (C:x.json), a backslash or a dot name is refused
            files.AddRange(NuGetPackage.LibFiles(zip, folder).Select(e => (e, e.FullName[folder.Length..], true)));
            files.AddRange(NuGetPackage.SatelliteFiles(zip, folder).Select(s => (s.Entry, s.Path, false)));
        }
        files.AddRange(NuGetPackage.RuntimeFiles(zip, QdPluginLoadContext.RuntimeIdentifiers)
            .Select(r => (r.Entry, r.Path, r.Path.Split('/')[2].Equals("lib", StringComparison.OrdinalIgnoreCase))));
        long total = 0;
        foreach (var (entry, relative, assembly) in files)
        {
            var path = PluginFilePaths.ResolveRelativeOrThrow(dir, relative, package);
            var fileName = relative.Split('/')[^1];
            if (assembly && QdPluginLoadContext.HostHas(Path.GetFileNameWithoutExtension(fileName))) continue;
            total += entry.Length;
            if (total > 4 * MaxPackageBytes) throw new ConsoleMarketplaceException(502, "package too large unpacked");
            if (File.Exists(path)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                entry.ExtractToFile(path);
            }
            catch
            {
                // no partial file left behind (the caller removes the staging folder too)
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                }
                throw;
            }
        }
    }

    /// <summary>True when the installed list differs from what this process runs for <paramref name="name"/>.</summary>
    private bool RestartPending(string name)
    {
        var record = RecordOf(name);
        var loaded = LoadedOf(name);
        return record != null ? loaded?.Version != record.Version : loaded != null;
    }

    /// <summary>Marks (or clears, when the installed list is back to what runs) the restart for a plugin; true when one is needed.</summary>
    private bool SyncRestart(string name, string description)
    {
        var pending = RestartPending(name);
        if (_restart() is { } restart)
        {
            var id = $"plugin:{name}";
            restart.ClearRequired(id);
            if (pending) restart.MarkRequired(new QdRestartRequirementInput(id, "plugins", description));
        }
        return pending;
    }

    // ---------------------------------------------------------------- setup wizard

    /// <summary>The installed record of a plugin.</summary>
    internal QdServerPluginRecord? InstalledRecord(string name) => RecordOf(name);

    /// <summary>The <c>qodalis.json</c> of an installed plugin (read from its folder, so it is there before the plugin ever loads); null when there is none or it is unreadable.</summary>
    internal JsonObject? PackageManifest(QdServerPluginRecord record) =>
        QdPluginManifestFile.ReadFrom(_plugins.VersionDir(record.Package, record.Version), reason => _logger.LogWarning("[qd-admin] {Package}: {Reason}", record.Package, reason));

    /// <summary>What this process loaded for an installed plugin (whatever its status), null when it did not load it.</summary>
    internal QdServerPluginState? LoadedState(string name) => LoadedOf(name);

    /// <summary>True when the installed list differs from what this process runs for the plugin (a restart brings it in).</summary>
    internal bool RestartPendingFor(string name) => RestartPending(name);

    /// <summary>Runs a change of the installed list after the changes in progress, one at a time (the setup wizard's state shares it with installs).</summary>
    internal Task<T> RunExclusiveAsync<T>(Func<Task<T>> action) => ExclusiveAsync(action);

    /// <summary>The audit log and nothing else: what a plugin's setup records (the keys, never a value).</summary>
    internal async Task AuditSetupAsync(ConsoleMarketplaceActor actor, QdServerPluginRecord record, IDictionary<string, object?> properties, string details)
    {
        if (_audit() is not { } audit) return;
        try
        {
            var all = new Dictionary<string, object?> { ["name"] = record.Name, ["package"] = record.Package, ["version"] = record.Version };
            foreach (var (key, value) in properties) all[key] = value;
            await audit.LogAsync(new AuditEntry
            {
                Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(),
                Event = SetupEvent,
                Username = actor.UserName,
                UserId = actor.UserId,
                ActorId = actor.UserId,
                Actor = actor.UserName,
                Target = record.Name,
                Details = details,
                Properties = all,
            });
        }
        catch (Exception ex)
        {
            _logger.LogError("[qd-admin] audit of a server plugin setup failed: {Failure}", QdLogSafe.Failure(ex));
        }
    }

    /// <summary>The audit event of a plugin's setup.</summary>
    public const string SetupEvent = "server.plugin.setup";

    /// <summary>Removes the kept setup answers of a plugin and every <c>setup:&lt;id&gt;:*</c> secret in the vault.</summary>
    private async Task ForgetSetupAsync(string name)
    {
        try
        {
            await _plugins.SetupAnswers.DeleteAsync(name);
            if (_secrets() is { } vault)
            {
                var prefix = QdPluginSetup.SecretPrefix(name);
                var page = await vault.ListAsync(new Qodalis.Server.Abstractions.Secrets.QdSecretFilter { Owner = name, Size = 200 });
                foreach (var item in page.Items.Where(i => i.Name.StartsWith(prefix, StringComparison.Ordinal))) await vault.DeleteAsync(item.Name);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("[qd-admin] removing the setup answers of a plugin failed: {Failure}", QdLogSafe.Failure(ex));
        }
    }

    private async Task ChangedAsync(string action, QdServerPluginRecord record, ConsoleMarketplaceActor actor, string? previousVersion)
    {
        var properties = new Dictionary<string, object?> { ["name"] = record.Name, ["package"] = record.Package, ["version"] = record.Version };
        if (previousVersion != null) properties["previousVersion"] = previousVersion;
        if (_audit() is { } audit)
        {
            try
            {
                await audit.LogAsync(new AuditEntry
                {
                    Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(),
                    Event = $"server.plugin.{action}",
                    Username = actor.UserName,
                    UserId = actor.UserId,
                    ActorId = actor.UserId,
                    Actor = actor.UserName,
                    Target = record.Name,
                    Details = previousVersion != null ? $"{record.Package} {previousVersion} -> {record.Version}" : $"{record.Package}@{record.Version}",
                    Properties = new Dictionary<string, object?>(properties),
                });
            }
            catch (Exception ex)
            {
                _logger.LogError("[qd-admin] audit of a server plugin change failed: {Failure}", QdLogSafe.Failure(ex));
            }
        }
        if (_bus() is { } bus)
        {
            try
            {
                var data = new Dictionary<string, object?> { ["action"] = action };
                foreach (var (key, value) in properties) data[key] = value;
                await bus.PublishAsync(ChangedEvent, data, QdEventAudience.WithPermission(QdRoutePolicy.AdminAccess));
            }
            catch (Exception ex)
            {
                _logger.LogError("[qd-admin] publishing a server plugin change failed: {Failure}", QdLogSafe.Failure(ex));
            }
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _changes.Dispose();
    }
}

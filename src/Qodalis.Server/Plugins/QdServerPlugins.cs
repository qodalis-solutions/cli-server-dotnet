using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Plugins;
using Qodalis.Server.Abstractions.Restart;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Secrets;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugins;

/// <summary>Where the runtime-installed plugins are kept and whether they are loaded (<c>qd.ConfigureServerPlugins(o =&gt; ...)</c>).</summary>
public sealed class QdServerPluginsOptions
{
    /// <summary>The server's data directory unless set: <c>QD_DATA_DIR</c>, else <c>qd-data</c> in the working directory.</summary>
    public const string DefaultDataDir = "qd-data";

    /// <summary>The environment variable that moves the data directory when <see cref="DataDir"/> is not set.</summary>
    public const string DataDirEnvironmentVariable = "QD_DATA_DIR";

    /// <summary>The server's data directory: <paramref name="dataDir"/> when set, else <c>QD_DATA_DIR</c>, else <c>qd-data</c> in the working directory (absolute).</summary>
    public static string ResolveDataDir(string? dataDir = null) =>
        ResolveDataDir(dataDir, Environment.GetEnvironmentVariable(DataDirEnvironmentVariable));

    /// <summary>The server's data directory from <paramref name="dataDir"/>, else <paramref name="environmentValue"/> (the value of <c>QD_DATA_DIR</c>), else <c>qd-data</c> in the working directory (absolute).</summary>
    public static string ResolveDataDir(string? dataDir, string? environmentValue)
    {
        if (!string.IsNullOrEmpty(dataDir)) return Path.GetFullPath(dataDir);
        if (!string.IsNullOrEmpty(environmentValue)) return Path.GetFullPath(environmentValue);
        // The default: where a 3.0.0 server kept its data, the folder is renamed once (never when a folder is configured)
        var resolved = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), DefaultDataDir));
        Qodalis.Server.Upgrade.QdUpgrade.MoveDataFolder(resolved);
        return resolved;
    }

    /// <summary>False: installed plugins are not loaded, and the server marketplace cannot install any.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The server's data directory (default: the <c>QD_DATA_DIR</c> environment variable, else
    /// <c>&lt;working directory&gt;/qd-data</c>): runtime-installed server plugins, their data and settings, and the
    /// admin plugin's Console plugins. It must be writable.
    /// </summary>
    public string? DataDir { get; set; }

    /// <summary>The plugins directory (default <c>&lt;data dir&gt;/server-plugins</c>).</summary>
    public string? Dir { get; set; }
}

/// <summary>
/// Loads a plugin's assemblies in a collectible context of its own; an assembly the host has (<c>Qodalis.Server</c>, its
/// abstractions, the framework, any package the host references) resolves to the host's copy, so there is one copy of the
/// contracts and of every shared type. The plugin's folder holds its <c>lib</c> assemblies, satellite assemblies in
/// <c>&lt;culture&gt;/</c>, and the assets of this runtime and its fallbacks in <c>runtimes/&lt;rid&gt;/lib/&lt;tfm&gt;/</c>
/// (preferred over the <c>lib</c> ones) and <c>runtimes/&lt;rid&gt;/native/</c> (native libraries). An assembly neither
/// the host nor the folder has is looked up in the folders other plugins share (<see cref="QdPluginContext.ShareAssemblies"/>:
/// a database driver) and loaded in this context, so it binds to this plugin's copies of what it builds on.
/// </summary>
public sealed class QdPluginLoadContext : AssemblyLoadContext
{
    private readonly QdPluginSharedAssemblies? _shared;

    public QdPluginLoadContext(string name, string dir) : this(name, dir, null)
    {
    }

    internal QdPluginLoadContext(string name, string dir, QdPluginSharedAssemblies? shared) : base($"qd-plugin:{name}", isCollectible: true)
    {
        Dir = dir;
        _shared = shared;
    }

    private static readonly Lazy<Dictionary<string, string>> HostAssemblies = new(() =>
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
            foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                paths.TryAdd(Path.GetFileNameWithoutExtension(path), path);
        return paths;
    });

    private static readonly Lazy<IReadOnlyList<string>> CurrentRids = new(() => RuntimeIdentifierChain(RuntimeInformation.RuntimeIdentifier));

    /// <summary>True when the host has the assembly (its dependencies, or loaded already).</summary>
    public static bool HostHas(string assemblyName) =>
        HostAssemblies.Value.ContainsKey(assemblyName)
        || Default.Assemblies.Any(a => string.Equals(a.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The version of the host's copy of an assembly: its informational version (the package version, without
    /// <c>+metadata</c>), else its file version, else its assembly version; null when the host does not have it.
    /// </summary>
    public static string? HostVersion(string assemblyName)
    {
        var loaded = Default.Assemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase));
        if (loaded != null)
        {
            var informational = loaded.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? loaded.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
            return Plain(informational) ?? loaded.GetName().Version?.ToString();
        }
        if (!HostAssemblies.Value.TryGetValue(assemblyName, out var path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
            if (!pe.HasMetadata) return null;
            var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            string? informational = null, file = null;
            foreach (var handle in md.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = md.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != System.Reflection.Metadata.HandleKind.MemberReference) continue;
                var parent = md.GetMemberReference((System.Reflection.Metadata.MemberReferenceHandle)attribute.Constructor).Parent;
                if (parent.Kind != System.Reflection.Metadata.HandleKind.TypeReference) continue;
                var typeName = md.GetString(md.GetTypeReference((System.Reflection.Metadata.TypeReferenceHandle)parent).Name);
                if (typeName is not ("AssemblyInformationalVersionAttribute" or "AssemblyFileVersionAttribute")) continue;
                var blob = md.GetBlobReader(attribute.Value);
                if (blob.Length < 2 || blob.ReadUInt16() != 1) continue;
                var value = blob.ReadSerializedString();
                if (typeName == "AssemblyInformationalVersionAttribute") informational = value;
                else file = value;
            }
            return Plain(informational) ?? Plain(file) ?? md.GetAssemblyDefinition().Version.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return null;
        }

        static string? Plain(string? version) => string.IsNullOrWhiteSpace(version) ? null : version.Split('+')[0].Trim();
    }

    /// <summary>
    /// A runtime identifier and the ones it falls back to, most specific first, as NuGet's portable graph has them:
    /// <c>osx-arm64</c>: osx-arm64, osx, unix, any; <c>linux-musl-x64</c>: linux-musl-x64, linux-musl, linux-x64, linux, unix,
    /// any; <c>win-x64</c>: win-x64, win, any.
    /// </summary>
    public static IReadOnlyList<string> RuntimeIdentifierChain(string rid)
    {
        var chain = new List<string>();
        void Add(string r)
        {
            if (!chain.Contains(r, StringComparer.OrdinalIgnoreCase)) chain.Add(r);
        }
        rid = rid.Trim().ToLowerInvariant();
        Add(rid);
        var dash = rid.LastIndexOf('-');
        var os = dash > 0 ? rid[..dash] : rid;
        var arch = dash > 0 ? rid[(dash + 1)..] : null;
        // A versioned RID (osx.14-arm64, ubuntu.22.04-x64) falls back to its family
        var family = os.Split('.')[0];
        if (family != os && arch != null) Add($"{family}-{arch}");
        if (family == "linux-musl")
        {
            Add("linux-musl");
            if (arch != null) Add($"linux-{arch}");
            Add("linux");
        }
        else if (family is "ubuntu" or "debian" or "rhel" or "fedora" or "centos" or "alpine" or "opensuse" or "sles")
        {
            if (arch != null) Add($"linux-{arch}");
            Add("linux");
        }
        else
        {
            Add(family);
        }
        if (!family.StartsWith("win", StringComparison.Ordinal)) Add("unix");
        Add("any");
        return chain;
    }

    /// <summary>This runtime's identifier and its fallbacks (<see cref="RuntimeIdentifierChain"/>).</summary>
    public static IReadOnlyList<string> RuntimeIdentifiers => CurrentRids.Value;

    public string Dir { get; }

    /// <summary>
    /// The assembly <paramref name="name"/> as code of <paramref name="owner"/> sees it: the copy in the load context
    /// that loaded <paramref name="owner"/> (a plugin's own, else the host's), loaded there when it is not yet. Never
    /// another plugin's copy, as <c>AppDomain.GetAssemblies()</c> may give (its types would not match the caller's).
    /// Null when it cannot be found.
    /// </summary>
    public static Assembly? FindAssembly(string name, Assembly owner) =>
        FindAssembly(name, GetLoadContext(owner) ?? Default);

    /// <summary>
    /// The assembly <paramref name="name"/> in <paramref name="context"/>, loaded there when it is not yet; null when not
    /// found. A plugin's context also finds the assemblies other plugins share (a database driver); so does the server's
    /// own, for the host's code (<see cref="QdPluginContext.ShareAssemblies"/>).
    /// </summary>
    public static Assembly? FindAssembly(string name, AssemblyLoadContext context)
    {
        var loaded = context.Assemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase));
        if (loaded != null) return loaded;
        try
        {
            return context.LoadFromAssemblyName(new AssemblyName(name));
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            if (context != Default) return null;
        }
        try
        {
            return QdPluginSharedAssemblies.LoadIntoDefault(name);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The file of a managed assembly in the plugin's folder: a satellite in <c>&lt;culture&gt;/</c>, else this runtime's
    /// (<c>runtimes/&lt;rid&gt;/lib/&lt;tfm&gt;/</c>, the most specific RID first), else the <c>lib</c> one; null when the
    /// host has it or the folder does not.
    /// </summary>
    internal string? ResolveManaged(AssemblyName assemblyName) =>
        ResolveManagedIn(Dir, assemblyName) ?? _shared?.ResolveManaged(assemblyName);

    /// <summary>The file of a managed assembly in <paramref name="dir"/> (see <see cref="ResolveManaged"/>); null when the host has it or the folder does not.</summary>
    internal static string? ResolveManagedIn(string dir, AssemblyName assemblyName)
    {
        var name = assemblyName.Name;
        if (name == null || name.IndexOfAny(['/', '\\']) >= 0 || name.Contains("..", StringComparison.Ordinal)) return null;
        if (!string.IsNullOrEmpty(assemblyName.CultureName))
        {
            var culture = assemblyName.CultureName;
            if (culture.IndexOfAny(['/', '\\', '.']) >= 0) return null;
            var satellite = Path.Combine(dir, culture, name + ".dll");
            return File.Exists(satellite) ? satellite : null;
        }
        if (HostHas(name)) return null;
        foreach (var rid in RuntimeIdentifiers)
        {
            var ridLib = Path.Combine(dir, "runtimes", rid, "lib");
            if (!Directory.Exists(ridLib)) continue;
            foreach (var tfm in Directory.EnumerateDirectories(ridLib))
            {
                var candidate = Path.Combine(tfm, name + ".dll");
                if (File.Exists(candidate)) return candidate;
            }
        }
        var path = Path.Combine(dir, name + ".dll");
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// The file of a native library in the plugin's folder: <c>runtimes/&lt;rid&gt;/native/</c> for this runtime and its
    /// fallbacks, then the folder itself, trying the platform's names (<c>e_sqlite3</c>: <c>libe_sqlite3.dylib</c>,
    /// <c>libe_sqlite3.so</c>, <c>e_sqlite3.dll</c>); null when none is there.
    /// </summary>
    internal string? ResolveUnmanaged(string unmanagedDllName) =>
        ResolveUnmanagedIn(Dir, unmanagedDllName) ?? _shared?.ResolveUnmanaged(unmanagedDllName);

    /// <summary>The file of a native library in <paramref name="dir"/> (see <see cref="ResolveUnmanaged"/>); null when none is there.</summary>
    internal static string? ResolveUnmanagedIn(string dir, string unmanagedDllName)
    {
        if (string.IsNullOrEmpty(unmanagedDllName) || unmanagedDllName.IndexOfAny(['/', '\\', ':']) >= 0 || unmanagedDllName.Contains("..", StringComparison.Ordinal))
            return null;
        var dirs = RuntimeIdentifiers.Select(rid => Path.Combine(dir, "runtimes", rid, "native")).Append(dir);
        foreach (var folder in dirs)
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var candidate in NativeNames(unmanagedDllName))
            {
                var path = Path.Combine(folder, candidate);
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }

    /// <summary>The names a native library may have on this platform.</summary>
    internal static IEnumerable<string> NativeNames(string name)
    {
        yield return name;
        if (OperatingSystem.IsWindows())
        {
            if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) yield return name + ".dll";
            yield break;
        }
        var extension = OperatingSystem.IsMacOS() ? ".dylib" : ".so";
        var hasPrefix = name.StartsWith("lib", StringComparison.Ordinal);
        if (!name.EndsWith(extension, StringComparison.Ordinal))
        {
            if (!hasPrefix) yield return "lib" + name + extension;
            yield return name + extension;
        }
        if (!hasPrefix) yield return "lib" + name;
    }

    protected override Assembly? Load(AssemblyName assemblyName) =>
        ResolveManaged(assemblyName) is { } path ? LoadFromAssemblyPath(path) : null;

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName) =>
        ResolveUnmanaged(unmanagedDllName) is { } path ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
}

/// <summary>The restart service until the container exists (the server sets it at startup).</summary>
internal sealed class QdDeferredRestart : IQdServerRestart
{
    public IQdServerRestart? Target { get; set; }

    private IQdServerRestart Real => Target ?? throw new InvalidOperationException("the restart service is available once the server started");

    public string StartedAt => Real.StartedAt;
    public bool Restarting => Real.Restarting;
    public QdServerRestartStatus Status() => Real.Status();
    public IReadOnlyList<QdRestartRequirement> Pending() => Real.Pending();
    public void MarkRequired(QdRestartRequirementInput requirement) => Real.MarkRequired(requirement);
    public bool ClearRequired(string id) => Real.ClearRequired(id);

    public Task<QdServerRestartResult> RestartAsync(QdServerRestartRequest? request = null, CancellationToken cancellationToken = default) =>
        Real.RestartAsync(request, cancellationToken);
}

/// <summary>A plugin's logger: buffered until the server's logging exists, then forwarded.</summary>
internal sealed class QdPluginLogger(string category) : ILogger
{
    private readonly List<(LogLevel Level, string Message, Exception? Error)> _buffer = [];
    private ILogger? _target;

    public void Attach(ILoggerFactory factory)
    {
        List<(LogLevel, string, Exception?)> buffered;
        lock (_buffer)
        {
            _target = factory.CreateLogger(category);
            buffered = [.. _buffer];
            _buffer.Clear();
        }
        foreach (var (level, message, error) in buffered) _target.Log(level, Redacted(error), "{Message}", Qodalis.Server.Secrets.QdLogSafe.Scrub(message));
    }

    /// <summary>The error with the secret values the vault holds masked in its message and trace (the same error when none occurs in it).</summary>
    private static Exception? Redacted(Exception? error)
    {
        if (error == null) return null;
        var text = error.ToString();
        var masked = Qodalis.Server.Secrets.QdLogSafe.Scrub(text);
        return ReferenceEquals(masked, text) || masked == text ? error : new QdRedactedException(Qodalis.Server.Secrets.QdLogSafe.Scrub(error.Message), masked);
    }

    private sealed class QdRedactedException(string message, string text) : Exception(message)
    {
        public override string ToString() => text;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _target?.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => _target?.IsEnabled(logLevel) ?? logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_buffer)
        {
            if (_target == null)
            {
                if (_buffer.Count < 200) _buffer.Add((logLevel, formatter(state, exception), exception));
                return;
            }
        }
        _target.Log(logLevel, eventId, Qodalis.Server.Secrets.QdLogSafe.Scrub(formatter(state, exception)), Redacted(exception), static (message, _) => message);
    }
}

/// <summary>
/// The server's runtime-installed plugins: <c>&lt;data dir&gt;/server-plugins/installed.json</c> lists them (written by the
/// admin plugin's server marketplace), each one's assemblies are in <c>server-plugins/&lt;package&gt;/&lt;version&gt;/</c>.
/// While the server's services are registered (<c>AddQd</c>, after the host's own), each package's assembly is loaded
/// in a <see cref="QdPluginLoadContext"/>, its <c>[assembly: QdPlugin]</c> entry created and, in their declared
/// order, registered. A plugin that fails is logged and its error kept in <c>installed.json</c>: startup goes on.
/// </summary>
public sealed partial class QdServerPlugins
{
    /// <summary>The plugins directory below the data directory.</summary>
    public const string DirName = "server-plugins";

    /// <summary>The installed list in that directory.</summary>
    public const string InstalledFile = "installed.json";

    private static readonly JsonSerializerOptions FileJson = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly List<QdServerPluginState> _states = [];
    private readonly List<(QdServerPluginState State, QdStoredConfigProvider Provider)> _settings = [];
    private readonly List<QdPluginLogger> _loggers = [];
    private readonly Dictionary<QdServerPluginState, QdInstalledPlugin> _installed = new();
    private readonly Dictionary<QdServerPluginState, List<string>> _needs = new();
    private readonly HashSet<string> _ownStoreless = new(StringComparer.Ordinal);
    private readonly QdPluginSharedAssemblies _shared = new();
    private IQdConfigStore? _pluginSettingsStore;

    /// <summary>The file of the plugins' settings while the server keeps its settings in memory.</summary>
    public const string SettingsFile = "plugin-settings.json";

    /// <summary>
    /// Where the plugins' settings are kept while the server's default config store is in memory:
    /// <c>&lt;data dir&gt;/plugin-settings.json</c> (mode 0600 on Unix), so a setting saved from the Console survives a restart.
    /// </summary>
    public IQdConfigStore PluginSettingsStore =>
        _pluginSettingsStore ??= new JsonFileConfigStore(Path.Combine(DataDir, SettingsFile));

    /// <summary>The settings providers of the registered plugins that have no store of their own.</summary>
    internal IReadOnlyList<string> StorelessSettings()
    {
        lock (_lock) return [.. _ownStoreless];
    }
    private readonly object _lock = new();
    private bool _loaded;

    public QdServerPlugins(QdServerPluginsOptions? options = null)
    {
        options ??= new QdServerPluginsOptions();
        Enabled = options.Enabled;
        DataDir = QdServerPluginsOptions.ResolveDataDir(options.DataDir);
        Dir = Path.GetFullPath(options.Dir ?? Path.Combine(DataDir, DirName));
        SetupAnswers = new QdSetupAnswers(Dir);
        // Taken now, before this start writes anything: the connections' upgrade decides from it whether the plugins predate the feature
        ServerExisted = Qodalis.Server.Connections.QdConnections.ServerExistedBefore(DataDir);
    }

    /// <summary>The setup wizard's answers for plugins that have not loaded yet (<c>setup-answers.json</c>): applied once the settings stores are loaded.</summary>
    public QdSetupAnswers SetupAnswers { get; }

    /// <summary>
    /// Whether a plugin of this load order gets no setup answers before its first load: it loads before the settings stores and the vault settle
    /// (the loader's own threshold, <see cref="QdPluginOrder.ConfigStore"/> and below).
    /// </summary>
    public static bool IsEarlyOrder(double order) => order <= QdPluginOrder.ConfigStore;

    /// <summary>The settings providers an installed plugin registered at this start, in the order it registered them (empty when it did not load).</summary>
    public IReadOnlyList<QdStoredConfigProvider> SettingsProvidersOf(string name)
    {
        lock (_lock) return [.. _setupTargets.Where(t => t.Name == name).SelectMany(t => t.Providers)];
    }

    /// <summary>The marketplace plugins that registered, with the settings providers they added and whether they are early (setup answers).</summary>
    private readonly List<(QdServerPluginState State, string Name, IReadOnlyList<QdStoredConfigProvider> Providers, bool Early)> _setupTargets = [];

    /// <summary>The server's data directory held more than the connections and secrets features' own files before this start (see <c>QdConnections.ServerExistedBefore</c>).</summary>
    internal bool ServerExisted { get; }

    /// <summary>False when the host turned loading off.</summary>
    public bool Enabled { get; }

    /// <summary>The server's data directory.</summary>
    public string DataDir { get; }

    /// <summary>The official plugins of 3.0.0 waiting for their reinstall under the new package names (read by the admin plugin at start).</summary>
    public IReadOnlyList<Qodalis.Server.Upgrade.QdPendingPluginUpgrade> PendingUpgrades { get; private set; } = [];

    /// <summary><c>&lt;data dir&gt;/server-plugins</c>.</summary>
    public string Dir { get; }

    internal QdDeferredRestart Restart { get; } = new();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,99}\z")]
    private static partial Regex PackageId();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,63}\z")]
    private static partial Regex PluginName();

    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z")]
    private static partial Regex Semver();

    /// <summary>True for a NuGet package id (<c>Qodalis.Server.Plugin.Weather</c>).</summary>
    public static bool IsValidPackage(string? id) => id != null && PackageId().IsMatch(id) && !id.Contains("..", StringComparison.Ordinal);

    /// <summary>True for a marketplace plugin id (<c>weather</c>, <c>data-explorer-postgres</c>) or a package id.</summary>
    public static bool IsValidName(string? name) => name != null && (PluginName().IsMatch(name) || IsValidPackage(name));

    /// <summary>True for a semver version (NuGet's four-part versions too).</summary>
    public static bool IsValidVersion(string? version) => version != null && version.Length <= 64 && Semver().IsMatch(version);

    /// <summary><c>&lt;dir&gt;/&lt;package&gt;/&lt;version&gt;</c>, inside the plugins directory. Throws <see cref="ArgumentException"/> for a bad id or version.</summary>
    public string VersionDir(string package, string version)
    {
        if (!IsValidPackage(package) || !IsValidVersion(version)) throw new ArgumentException("invalid package");
        var path = Path.GetFullPath(Path.Combine(Dir, package, version));
        if (!path.StartsWith(Dir + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new ArgumentException("invalid package");
        return path;
    }

    /// <summary>
    /// The files of an installed plugin's folder: each path relative to <paramref name="dir"/> (<c>/</c>-separated) with
    /// <c>sha256-&lt;base64&gt;</c> of its bytes (<see cref="QdServerPluginRecord.Files"/>).
    /// </summary>
    public static Dictionary<string, string> FileManifest(string dir)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            files[Path.GetRelativePath(dir, path).Replace(Path.DirectorySeparatorChar, '/')] = Sha256Of(path);
        return new Dictionary<string, string>(files, StringComparer.Ordinal);
    }

    private static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return $"sha256-{Convert.ToBase64String(SHA256.HashData(stream))}";
    }

    /// <summary>
    /// True when <paramref name="dir"/> holds exactly the files of <paramref name="manifest"/> with their hashes (none
    /// missing, none added, none changed); false without a manifest.
    /// </summary>
    public static bool FilesUnchanged(string dir, IReadOnlyDictionary<string, string>? manifest)
    {
        if (manifest == null || manifest.Count == 0 || !Directory.Exists(dir)) return false;
        var actual = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(dir, p).Replace(Path.DirectorySeparatorChar, '/')).ToList();
        if (actual.Count != manifest.Count) return false;
        foreach (var relative in actual)
        {
            if (!manifest.TryGetValue(relative, out var expected)) return false;
            var hash = Sha256Of(Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(expected))) return false;
        }
        return true;
    }

    private readonly List<string> _removed = [];

    /// <summary>
    /// Deletes the version folders <c>installed.json</c> no longer lists (a plugin updated or removed while it was
    /// loaded: its folder could not be deleted then), the leftovers of interrupted installs, and package folders left
    /// empty. Runs at startup before any plugin is loaded; nothing is deleted when the list cannot be read. Returns the
    /// folders deleted (relative to <see cref="Dir"/>).
    /// </summary>
    internal IReadOnlyList<string> RemoveStaleVersions()
    {
        var file = Path.Combine(Dir, InstalledFile);
        if (!Directory.Exists(Dir) || !File.Exists(file)) return [];
        var keep = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        try
        {
            if (JsonNode.Parse(File.ReadAllText(file))?["plugins"] is not JsonArray plugins) return [];
            foreach (var node in plugins)
            {
                // Every listed package and version is kept, even a record the loader leaves out
                if (node?["package"] is JsonValue p && p.TryGetValue<string>(out var package)
                    && node["version"] is JsonValue v && v.TryGetValue<string>(out var version))
                    keep.Add($"{package}/{version}");
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return [];
        }
        var removed = new List<string>();
        foreach (var packageDir in Directory.EnumerateDirectories(Dir))
        {
            var package = Path.GetFileName(packageDir);
            if (!IsValidPackage(package)) continue;
            foreach (var versionDir in Directory.EnumerateDirectories(packageDir))
            {
                var version = Path.GetFileName(versionDir);
                if (keep.Contains($"{package}/{version}")) continue;
                try
                {
                    Directory.Delete(versionDir, recursive: true);
                    removed.Add($"{package}/{version}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // tried again at the next start
                }
            }
            try
            {
                if (!Directory.EnumerateFileSystemEntries(packageDir).Any()) Directory.Delete(packageDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        lock (_lock) _removed.AddRange(removed);
        return removed;
    }

    /// <summary>The installed list (<c>installed.json</c>); empty when there is none or it is not readable.</summary>
    public IReadOnlyList<QdServerPluginRecord> Records()
    {
        var file = Path.Combine(Dir, InstalledFile);
        if (!File.Exists(file)) return [];
        try
        {
            if (JsonNode.Parse(File.ReadAllText(file))?["plugins"] is not JsonArray plugins) return [];
            var records = new List<QdServerPluginRecord>();
            foreach (var node in plugins)
            {
                try
                {
                    var record = node?.Deserialize<QdServerPluginRecord>();
                    if (record != null && IsValidName(record.Name) && IsValidPackage(record.Package) && IsValidVersion(record.Version)
                        && !string.IsNullOrEmpty(record.Integrity))
                        records.Add(record);
                }
                catch (JsonException)
                {
                    // a broken record is left out
                }
            }
            return records;
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>Writes the installed list atomically (a temporary file moved over it).</summary>
    public void Save(IEnumerable<QdServerPluginRecord> records)
    {
        Directory.CreateDirectory(Dir);
        var file = Path.Combine(Dir, InstalledFile);
        var temp = $"{file}.{Environment.ProcessId}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new { plugins = records.ToList() }, FileJson) + "\n", new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, file, overwrite: true);
        }
        catch
        {
            if (File.Exists(temp)) File.Delete(temp);
            throw;
        }
    }

    private static List<string>? CapabilitiesOrNull(List<string> list) => list.Count > 0 ? list : null;

    /// <summary>
    /// The capabilities a plugin this loader loaded declared (empty: it declared none); null for a plugin it did not load (the host's own code, or one that did not load): what the host checks the plugin's registrations
    /// against. Shared as the plugin service <see cref="QdServerPluginDirectory.Name"/>.
    /// </summary>
    public IReadOnlyList<string>? CapabilitiesOf(string plugin)
    {
        lock (_lock)
        {
            // recorded at discovery, whatever the plugin's load state (a plugin waiting for its dependencies is checked against them when it loads)
            var state = _states.LastOrDefault(s => s.Name == plugin);
            return state != null ? state.Capabilities ?? [] : null;
        }
    }

    /// <summary>What this process loaded at startup (copies).</summary>
    public IReadOnlyList<QdServerPluginState> States()
    {
        lock (_lock) return _states.Select(s => s.Clone()).ToList();
    }

    /// <summary>
    /// A plugin to register: from the installed list (<see cref="Record"/>) or added in code, with its dependencies on
    /// other plugins (the record's, the entry's winning per field).
    /// </summary>
    private sealed record Candidate(QdServerPluginRecord? Record, QdServerPluginState State, IQdPluginEntry Entry, int Order, int Index,
        string Name, string Package, string Version, string? Title, string Source, JsonObject? Options, QdPluginDependencies Dependencies);

    /// <summary>The declarations of an entry (<see cref="IQdPluginEntry.Requires"/>, ...; null fields: not declared).</summary>
    public static QdPluginDependencyDeclaration DeclarationOf(IQdPluginEntry entry) => new()
    {
        Requires = entry.Requires, Optional = entry.Optional, RequiresCapability = entry.RequiresCapability, Provides = entry.Provides,
    };

    /// <summary>The host's packages (installed without an entry) at this start: loaded plugins for the dependencies.</summary>
    private List<QdPluginGraphHost> _hostPackages = [];

    /// <summary>The states of the candidates not attempted yet (<see cref="QdPluginContext.Plugin"/> does not see them).</summary>
    private readonly HashSet<QdServerPluginState> _pending = [];

    /// <summary>Which plugin shared a service (<see cref="QdPluginContext.Provide"/>).</summary>
    private readonly Dictionary<string, string> _providers = new(StringComparer.Ordinal);
    /// <summary>The services whose provider said another plugin may replace them (<c>Provide(name, value, replaceable: true)</c>).</summary>
    private readonly HashSet<string> _replaceable = new(StringComparer.Ordinal);

    /// <summary>The host's packages (installed without an entry) this start counted as loaded plugins.</summary>
    public IReadOnlyList<QdPluginGraphHost> HostPackages
    {
        get
        {
            lock (_lock) return [.. _hostPackages];
        }
    }

    /// <summary>A plugin added in code (<c>qd.AddPlugin</c>), run with the installed ones.</summary>
    private sealed record CodePlugin(IQdPluginEntry Entry, string? Id, JsonObject Options);

    private readonly List<CodePlugin> _code = [];

    /// <summary>Queues a plugin added in code; <see cref="Load"/> runs it with the installed ones, in the declared order.</summary>
    internal void AddCode(IQdPluginEntry entry, string? id, JsonObject options)
    {
        lock (_lock)
        {
            if (_loaded) throw new InvalidOperationException("plugins are added while the server's services are configured");
            _code.Add(new CodePlugin(entry, id, options));
        }
    }

    /// <summary>
    /// Registers the plugins added in code and the installed ones on <paramref name="builder"/>, in their declared order
    /// (once; <c>AddQd</c> calls it after the host's own registrations). Errors are kept, never thrown.
    /// </summary>
    public void Load(QdBuilder builder)
    {
        List<CodePlugin> code;
        lock (_lock)
        {
            if (_loaded) return;
            _loaded = true;
            code = [.. _code];
        }
        var candidates = new List<Candidate>();
        var index = 0;
        foreach (var plugin in code)
        {
            var type = plugin.Entry.GetType();
            var assembly = type.Assembly;
            var attribute = type.GetCustomAttribute<QdPluginAttribute>()
                ?? (assembly.GetCustomAttribute<QdPluginAttribute>() is { } a && a.EntryType == type ? a : null);
            var package = assembly.GetName().Name ?? type.Name;
            var version = (assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString() ?? "0.0.0").Split('+')[0];
            var name = plugin.Id ?? attribute?.Id ?? package;
            var state = new QdServerPluginState
            {
                Name = name, Package = package, Version = version, Status = QdServerPluginStatuses.Loaded, Source = QdServerPluginSources.Code,
            };
            lock (_lock) _states.Add(state);
            try
            {
                state.Capabilities = CapabilitiesOrNull(QdPluginCapabilities.Normalize(plugin.Entry.Capabilities));
                var dependencies = QdPluginDependencyResolver.Normalize(DeclarationOf(plugin.Entry));
                candidates.Add(new Candidate(null, state, plugin.Entry, attribute?.Order ?? QdPluginOrder.Default, index++, name, package, version,
                    null, QdServerPluginSources.Code, plugin.Options, dependencies));
            }
            catch (Exception ex)
            {
                Fail(state, ex);
            }
        }
        // Before anything is loaded: the folders of versions updated or removed while the last run had them loaded
        if (Enabled) RemoveStaleVersions();
        // The official plugins installed by 3.0.0 are reinstalled under their new names (the admin plugin does it); they are not loaded now
        if (Enabled && Directory.Exists(Dir)) PendingUpgrades = Qodalis.Server.Upgrade.QdPluginUpgrade.Prepare(Dir);
        var records = Enabled ? Records() : [];
        // Installed packages that cannot be prepared are still installed: a plugin requiring one is not-loaded
        var unprepared = new List<QdPluginGraphNode>();
        foreach (var record in records)
        {
            var state = new QdServerPluginState { Name = record.Name, Package = record.Package, Version = record.Version, Status = QdServerPluginStatuses.Loaded };
            lock (_lock) _states.Add(state);
            try
            {
                // Built for server 3.0 (it references the server's old assembly): left on disk, not loaded, named once by the "failed to load" notification
                if (Qodalis.Server.Upgrade.QdPluginUpgrade.BuiltForPreviousVersion(VersionDir(record.Package, record.Version)))
                    throw new InvalidOperationException("built for server 3.0; ask its author for a 3.1 version");
                var (entry, order) = Prepare(builder, record);
                state.Capabilities = CapabilitiesOrNull(QdPluginCapabilities.Normalize(record.Capabilities, entry.Capabilities));
                var dependencies = QdPluginDependencyResolver.Normalize(record.Declaration(), DeclarationOf(entry));
                candidates.Add(new Candidate(record, state, entry, order, index++, record.Name, record.Package, record.Version, record.Title,
                    QdServerPluginSources.Marketplace, null, dependencies));
            }
            catch (Exception ex)
            {
                Fail(state, ex);
                if (ex is not SkippedException)
                    unprepared.Add(new QdPluginGraphNode { Id = record.Name, Version = record.Version, Source = QdServerPluginSources.Marketplace });
            }
        }
        // The host's own packages (AddModule, its extension methods) count as loaded plugins
        var entryPackages = candidates.Select(c => c.Package).Concat(records.Select(r => r.Package)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hostPackages = builder.InstalledPlugins
            .Where(p => p.Source != QdInstalledPlugin.MarketplaceSource && !entryPackages.Contains(p.Id))
            .Select(p => new QdPluginGraphHost(QdPluginDependencyResolver.PluginIdOfPackage(p.Id), p.Version))
            .ToList();
        var hostIds = hostPackages.Select(h => h.Id).ToHashSet(StringComparer.Ordinal);
        lock (_lock)
        {
            _hostPackages = hostPackages;
            foreach (var c in candidates) _pending.Add(c.State);
        }
        // The load order: by order (code first on a tie), dependencies first; without declarations, by order alone
        var resolution = QdPluginDependencyResolver.Resolve(
            [
                .. candidates.Select(c => new QdPluginGraphNode
                {
                    Id = c.Name, Version = c.Version, Order = c.Order, Source = c.Source, Dependencies = c.Dependencies.ToDeclaration(),
                }),
                .. unprepared,
            ],
            hostPackages);
        for (var i = 0; i < candidates.Count; i++)
        {
            if (resolution.Plugins[i].Blocked) NeedsDependencies(builder, candidates[i], resolution.Plugins[i], resolution.Plugins[i].Dependencies);
        }
        foreach (var i in resolution.Indexes.Where(i => i < candidates.Count))
        {
            var candidate = candidates[i];
            var resolved = resolution.Plugins[i];
            // Every hard dependency must be loaded by now
            var atLoad = QdPluginDependencyResolver.AtLoad(resolved.Dependencies, IsLoaded, hostIds.Contains);
            if (atLoad.Any(d => d.Status == QdPluginDependencyStatuses.NotLoaded))
            {
                NeedsDependencies(builder, candidate, resolved, atLoad);
                continue;
            }
            lock (_lock) _pending.Remove(candidate.State);
            try
            {
                Register(builder, candidate, resolved);
            }
            catch (Exception ex)
            {
                Fail(candidate.State, ex is TargetInvocationException { InnerException: { } inner } ? inner : ex);
            }
        }
        lock (_lock) _pending.Clear();
        Publish();
    }

    /// <summary>True when a plugin of this start was attempted and is <c>loaded</c>.</summary>
    private bool IsLoaded(string id)
    {
        lock (_lock) return _states.Any(s => s.Name == id && !_pending.Contains(s) && s.Status == QdServerPluginStatuses.Loaded);
    }

    /// <summary><see cref="QdPluginContext.Plugin"/>: a plugin of this start (attempted already) or a host package.</summary>
    private QdPluginInfo? PluginInfo(string id)
    {
        lock (_lock)
        {
            var state = _states.LastOrDefault(s => s.Name == id && !_pending.Contains(s));
            if (state != null) return new QdPluginInfo { Id = id, Version = state.Version, Status = state.Status };
            var package = _hostPackages.FirstOrDefault(h => h.Id == id);
            return package != null ? new QdPluginInfo { Id = id, Version = package.Version, Status = QdServerPluginStatuses.Loaded } : null;
        }
    }

    /// <summary>The dependency fields of a state and its listing (absent when the plugin declares none and nothing needs it).</summary>
    private static void SetDependencyFields(QdServerPluginState state, Candidate candidate, QdPluginResolved? resolved,
        IReadOnlyList<QdPluginDependencyState> dependencies)
    {
        var d = candidate.Dependencies;
        state.Requires = d.Requires.Count > 0 ? new Dictionary<string, string>(d.Requires) : null;
        state.Optional = d.Optional.Count > 0 ? new Dictionary<string, string>(d.Optional) : null;
        state.RequiresCapability = d.RequiresCapability.Count > 0 ? [.. d.RequiresCapability] : null;
        state.Provides = d.Provides.Count > 0 ? [.. d.Provides] : null;
        state.Dependencies = dependencies.Count > 0 ? dependencies.Select(x => x.Clone()).ToList() : null;
        state.Dependents = resolved?.Dependents.Count > 0 ? [.. resolved.Dependents] : null;
    }

    /// <summary>Copies the dependency fields of a state onto its listing among the installed plugins.</summary>
    private static void SetDependencyFields(QdInstalledPlugin listing, QdServerPluginState state)
    {
        listing.PluginId = state.Name;
        listing.Requires = state.Requires;
        listing.Optional = state.Optional;
        listing.RequiresCapability = state.RequiresCapability;
        listing.Provides = state.Provides;
        listing.Capabilities = state.Capabilities;
        listing.Dependencies = state.Dependencies?.Select(x => x.Clone()).ToList();
        listing.Dependents = state.Dependents;
    }

    /// <summary>
    /// A plugin whose hard dependencies are not all <c>ok</c> (statically, or not loaded at its turn): it registers
    /// nothing, is listed <c>needs-dependencies</c> with them, and runs once they are there and the server restarts.
    /// </summary>
    private void NeedsDependencies(QdBuilder builder, Candidate candidate, QdPluginResolved resolved, IReadOnlyList<QdPluginDependencyState> dependencies)
    {
        var state = candidate.State;
        QdInstalledPlugin listing;
        lock (_lock)
        {
            _pending.Remove(state);
            state.Status = QdServerPluginStatuses.NeedsDependencies;
            state.Error = null;
            SetDependencyFields(state, candidate, resolved, dependencies);
        }
        if (candidate.Source == QdServerPluginSources.Marketplace)
        {
            var record = candidate.Record!;
            listing = new QdInstalledPlugin
            {
                Id = record.Package, Name = record.Title ?? record.Name, Version = record.Version, Description = record.Description, Icon = record.Icon,
                Source = QdInstalledPlugin.MarketplaceSource,
            };
        }
        else
        {
            listing = QdInstalledPlugin.FromAssembly(candidate.Entry.GetType().Assembly);
            listing.Source = QdInstalledPlugin.CodeSource;
        }
        listing.Status = QdServerPluginStatuses.NeedsDependencies;
        SetDependencyFields(listing, state);
        builder.AddInstalledPlugin(listing);
        if (builder.InstalledPlugins.Contains(listing))
        {
            lock (_lock) _installed[state] = listing;
        }
    }

    private static void Fail(QdServerPluginState state, Exception ex)
    {
        state.Status = ex is SkippedException ? QdServerPluginStatuses.Skipped : QdServerPluginStatuses.Failed;
        var message = (ex.Message ?? ex.GetType().Name).Split('\n')[0];
        state.Error = message.Length > 500 ? message[..500] : message;
    }

    /// <summary>
    /// The entry of the marketplace plugin <paramref name="name"/> in the host's own copy of its package: the server's
    /// entries (<c>filesystem</c>, <c>data-explorer</c>: their packages are part of the server on .NET), else the
    /// <c>[assembly: QdPlugin]</c> of <paramref name="package"/> when the host references it (as a dependency of
    /// another package, without adding it). Installing the plugin from the marketplace then turns that copy on (one
    /// copy of its types: the host's). Null when the host has no entry for it.
    /// </summary>
    public static QdPluginAttribute? HostEntry(string? name, string? package)
    {
        if (name == null || package == null || !QdPluginLoadContext.HostHas(package)) return null;
        if (BuiltInEntries.Value.GetValueOrDefault(name) is { } builtIn) return builtIn;
        try
        {
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(package));
            return assembly.GetCustomAttribute<QdPluginAttribute>() is { } entry
                   && (entry.Id == null || string.Equals(entry.Id, name, StringComparison.OrdinalIgnoreCase))
                   && typeof(IQdPluginEntry).IsAssignableFrom(entry.EntryType)
                ? entry
                : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return null;
        }
    }

    private static readonly Lazy<Dictionary<string, QdPluginAttribute>> BuiltInEntries = new(() =>
        typeof(QdServerPlugins).Assembly.GetTypes()
            .Select(t => t.GetCustomAttribute<QdPluginAttribute>())
            .OfType<QdPluginAttribute>()
            .Where(a => a.Id != null && typeof(IQdPluginEntry).IsAssignableFrom(a.EntryType))
            .ToDictionary(a => a.Id!, StringComparer.OrdinalIgnoreCase));

    /// <summary>Loads a plugin's assembly in a context of its own and creates its entry. Throws why it cannot.</summary>
    private (IQdPluginEntry Entry, int Order) Prepare(QdBuilder builder, QdServerPluginRecord record)
    {
        if (builder.InstalledPlugins.Any(p => string.Equals(p.Id, record.Package, StringComparison.OrdinalIgnoreCase) && p.Source != QdInstalledPlugin.MarketplaceSource))
            throw new SkippedException("already installed by the host");
        if (States().Count(s => string.Equals(s.Package, record.Package, StringComparison.OrdinalIgnoreCase)) > 1)
            throw new SkippedException("listed twice");
        if (QdPluginLoadContext.HostHas(record.Package))
        {
            // A package the host carries without adding it (Qodalis.Server.Plugin.FileSystem, part of the server; a
            // dependency of another package): its entry in the host's copy, nothing loaded from the plugin's folder
            if (HostEntry(record.Name, record.Package) is { } builtIn)
                return ((IQdPluginEntry)(Activator.CreateInstance(builtIn.EntryType)
                    ?? throw new InvalidOperationException($"could not create {builtIn.EntryType.FullName}")), builtIn.Order);
            throw new SkippedException("already installed by the host");
        }
        var dir = VersionDir(record.Package, record.Version);
        var main = Path.Combine(dir, record.Package + ".dll");
        if (!File.Exists(main)) throw new FileNotFoundException($"not installed in {dir}");
        // Nothing is loaded from a folder that differs from what was verified and extracted at install
        if (!FilesUnchanged(dir, record.Files)) throw new InvalidOperationException("files changed since install");
        var context = new QdPluginLoadContext(record.Name, dir, _shared);
        var assembly = context.LoadFromAssemblyPath(main);
        var attribute = assembly.GetCustomAttribute<QdPluginAttribute>()
            ?? throw new InvalidOperationException("the assembly declares no [assembly: QdPlugin(typeof(...))] entry");
        if (!typeof(IQdPluginEntry).IsAssignableFrom(attribute.EntryType))
            throw new InvalidOperationException($"{attribute.EntryType.FullName} does not implement IQdPluginEntry");
        var entry = (IQdPluginEntry)(Activator.CreateInstance(attribute.EntryType)
            ?? throw new InvalidOperationException($"could not create {attribute.EntryType.FullName}"));
        return (entry, attribute.Order);
    }

    /// <summary>The folders whose assemblies the installed plugins share (<see cref="QdPluginContext.ShareAssemblies"/>).</summary>
    public IReadOnlyList<string> SharedAssemblyDirs => _shared.Dirs;

    /// <summary>Shares the folder of <paramref name="entry"/>'s plugin; false for an entry the host loaded (it has its assemblies already).</summary>
    private bool ShareAssemblies(IQdPluginEntry entry)
    {
        if (AssemblyLoadContext.GetLoadContext(entry.GetType().Assembly) is not QdPluginLoadContext context) return false;
        _shared.Add(context.Dir);
        return true;
    }

    /// <summary>The settings with the code options as their defaults (source <c>code</c>).</summary>
    internal static List<QdConfigSectionDefinition> WithOptions(List<QdConfigSectionDefinition> sections, JsonObject? options)
    {
        if (options == null || options.Count == 0) return sections;
        return sections.Select(section => new QdConfigSectionDefinition
        {
            Id = section.Id,
            Title = section.Title,
            Description = section.Description,
            AllowCustomKeys = section.AllowCustomKeys,
            Settings = section.Settings.Select(setting =>
            {
                // { key: value } is the section "settings"; { section: { key: value } } any section
                JsonNode? value = null;
                var found = options[section.Id] is JsonObject nested && nested.TryGetPropertyValue(setting.Key, out value)
                    || (section.Id == "settings" && options.TryGetPropertyValue(setting.Key, out value) && value is not JsonObject);
                if (!found || value == null) return setting;
                return new QdConfigSettingDefinition
                {
                    Key = setting.Key, Label = setting.Label, Description = setting.Description, Type = setting.Type,
                    Default = value.DeepClone(), Source = QdConfigSources.Code, Mutable = setting.Mutable,
                    RequiresRestart = setting.RequiresRestart, Sensitive = setting.Sensitive, Required = setting.Required,
                    Validation = setting.Validation, Editor = setting.Editor, Value = setting.Value, Validate = setting.Validate, Apply = setting.Apply,
                };
            }).ToList(),
        }).ToList();
    }

    private void Register(QdBuilder builder, Candidate candidate, QdPluginResolved? resolved = null)
    {
        var services = builder.Services.Count;
        var snapshot = builder.Snapshot();
        // what this loader knows of the plugins it loaded, for the plugins that check a registration against the declaration of its owner (the site plugin: block packs)
        if (!builder.PluginServices.Has(QdServerPluginDirectory.Name)) builder.PluginServices.Set(QdServerPluginDirectory.Name, new QdServerPluginDirectory(CapabilitiesOf));
        lock (_lock) SetDependencyFields(candidate.State, candidate, resolved, resolved?.Dependencies ?? []);
        if (candidate.Source == QdServerPluginSources.Marketplace)
        {
            // Listed first, as installed from the marketplace (the plugin's own listing of its assembly is then ignored)
            var record = candidate.Record!;
            var listing = new QdInstalledPlugin
            {
                Id = record.Package,
                Name = record.Title ?? record.Name,
                Version = record.Version,
                Description = record.Description,
                Icon = record.Icon,
                Source = QdInstalledPlugin.MarketplaceSource,
            };
            SetDependencyFields(listing, candidate.State);
            builder.AddInstalledPlugin(listing);
        }
        else
        {
            builder.AddInstalledPlugin(candidate.Entry.GetType().Assembly);
        }
        var dataDir = Path.Combine(DataDir, "plugin-data", candidate.Name);
        Directory.CreateDirectory(dataDir);
        var logger = new QdPluginLogger($"Qodalis.Server.Plugin:{candidate.Name}");
        var providers = new List<QdStoredConfigProvider>();
        var context = new QdPluginContext(candidate.Name, candidate.Package, candidate.Version, builder, logger, dataDir, DataDir, Restart, options =>
        {
            var sections = options.Sections ?? [new QdConfigSectionDefinition { Id = "settings", Title = "Settings", Settings = options.Settings ?? [] }];
            var provider = new QdStoredConfigProvider(new QdStoredConfigProviderOptions
            {
                Id = options.Id ?? candidate.Name,
                Title = options.Title ?? candidate.Title ?? candidate.Name,
                Description = options.Description,
                Store = options.Store,
                Sections = WithOptions(sections, candidate.Options),
            });
            provider.LegacySource = options.LegacySource;
            builder.AddConfigProvider(provider);
            providers.Add(provider);
            return provider;
        }, candidate.Source, candidate.Options, PluginSettingsStore, () => ShareAssemblies(candidate.Entry), (name, value, replaceable) =>
        {
            // A service that exists (the host's or another plugin's) is not replaced unless its first provider declared it replaceable; a plugin may replace its own
            string? previous;
            lock (_lock)
            {
                var exists = builder.PluginServices.Has(name);
                previous = _providers.GetValueOrDefault(name);
                if (exists && previous != candidate.Name && !(previous != null && _replaceable.Contains(name)))
                    throw new InvalidOperationException($"the plugin \"{candidate.Name}\" cannot provide the service \"{name}\": it is already provided by {(previous == null ? "the host" : $"the plugin \"{previous}\"")}");
                _providers[name] = candidate.Name;
                if (replaceable) _replaceable.Add(name); else _replaceable.Remove(name);
                builder.PluginServices.Set(name, value);
            }
            if (previous != null && previous != candidate.Name) logger.LogWarning("replaces the service {Name} provided by {Previous}", name, previous);
        }, PluginInfo);
        if (candidate.Source == QdServerPluginSources.Marketplace && !IsEarlyOrder(candidate.Order) && Enabled)
            context.BootApply = provider => ApplyBootSetupAnswers(candidate.Name, provider, logger);
        if (builder.SecretsRuntime is { } vaultRuntime)
        {
            var view = new Qodalis.Server.Secrets.QdLazyPluginSecrets(() => vaultRuntime.Ready ? vaultRuntime.Vault : null, candidate.Name);
            vaultRuntime.Views.Add(view);
            context.Secrets = view;
        }
        // What the plugin adds to the data explorer from its own settings is listed with origin `plugin` (read-only in the Console)
        var sourcesBefore = builder.Services.Count(d => d.ServiceType == typeof(DataExplorerProviderRegistration));
        try
        {
            candidate.Entry.Register(context);
            foreach (var added in builder.Services.Where(d => d.ServiceType == typeof(DataExplorerProviderRegistration)).Skip(sourcesBefore).Select(d => d.ImplementationInstance).OfType<DataExplorerProviderRegistration>())
                if (added.Options.Origin != DataExplorerSourceConstants.Code) added.Origin = DataExplorerSourceConstants.Plugin;
        }
        catch
        {
            // Nothing of a failed plugin stays registered but its settings, so what made it fail (a connection, a
            // dialect whose provider is missing) can be corrected from the Console before the next restart
            while (builder.Services.Count > services) builder.Services.RemoveAt(builder.Services.Count - 1);
            builder.Restore(snapshot);
            foreach (var provider in providers) builder.AddConfigProvider(provider);
            lock (_lock)
            {
                foreach (var provider in providers)
                {
                    _settings.Add((candidate.State, provider));
                    if (provider.OwnStore == null) _ownStoreless.Add(provider.Id);
                }
                candidate.State.Settings = providers.FirstOrDefault()?.Id;
            }
            throw;
        }
        // An entry of the server itself (the filesystem's) is not a package of its own
        var listed = candidate.Entry.GetType().Assembly == typeof(QdBuilder).Assembly ? null
            : builder.InstalledPlugins.FirstOrDefault(p => string.Equals(p.Id, candidate.Package, StringComparison.OrdinalIgnoreCase));
        if (listed != null && candidate.Source == QdServerPluginSources.Code)
        {
            listed.Source = QdInstalledPlugin.CodeSource;
            // One listing per package: the first plugin of an assembly describes it
            if (listed.PluginId == null || listed.PluginId == candidate.Name)
            {
                lock (_lock) SetDependencyFields(listed, candidate.State);
            }
        }
        lock (_lock)
        {
            _loggers.Add(logger);
            foreach (var provider in providers)
            {
                _settings.Add((candidate.State, provider));
                if (provider.OwnStore == null) _ownStoreless.Add(provider.Id);
            }
            candidate.State.Settings = providers.FirstOrDefault()?.Id;
            if (candidate.Source == QdServerPluginSources.Marketplace) _setupTargets.Add((candidate.State, candidate.Name, [.. providers], IsEarlyOrder(candidate.Order)));
            // A version that declares an old form to convert (a connection string, a dialect) has it converted into a connection once the services started
            foreach (var provider in providers)
                if (provider.LegacySource != null || Qodalis.Server.Connections.QdConnectionUpgrade.LegacySettings(provider.Definitions).Count > 0)
                    builder.AddPendingUpgrade(new Qodalis.Server.Extensions.QdPendingUpgrade(candidate.Name, provider, candidate.Options ?? [], dataDir, logger));
            if (context.Needs.Count > 0)
            {
                _needs[candidate.State] = [.. context.Needs];
                candidate.State.Status = QdServerPluginStatuses.NeedsConfiguration;
                candidate.State.Missing = [.. context.Needs];
                candidate.State.Error = $"needs configuration: {string.Join(", ", context.Needs)}";
            }
            // One listing per package: the first plugin of an assembly describes it (its status, settings, dependencies)
            if (listed != null && !_installed.Values.Contains(listed)) _installed[candidate.State] = listed;
        }
    }

    /// <summary>
    /// The states on the installed plugins' list (status, missing, settings) and in <c>installed.json</c> (with the
    /// error of a plugin that could not load, cleared once it loads), for the Console.
    /// </summary>
    private void Publish()
    {
        var states = States();
        lock (_lock)
        {
            foreach (var (state, plugin) in _installed)
            {
                plugin.Status = state.Status;
                plugin.Missing = state.Missing?.ToList();
                plugin.Settings = state.Settings;
            }
        }
        if (!Enabled) return;
        try
        {
            var records = Records();
            var changed = false;
            foreach (var record in records)
            {
                var state = states.FirstOrDefault(s => s.Source == QdServerPluginSources.Marketplace && s.Name == record.Name && s.Version == record.Version);
                if (state == null) continue;
                var error = state.Status is QdServerPluginStatuses.Failed or QdServerPluginStatuses.Skipped ? state.Error : null;
                var unmet = state.Status == QdServerPluginStatuses.NeedsDependencies
                    ? QdPluginDependencyResolver.Blocking(state.Dependencies ?? [])
                    : null;
                if (record.Error == error && record.Status == state.Status && record.Settings == state.Settings
                    && (record.Missing ?? []).SequenceEqual(state.Missing ?? [])
                    && JsonSerializer.Serialize(record.UnmetDependencies) == JsonSerializer.Serialize(unmet)) continue;
                record.Error = error;
                record.Status = state.Status;
                record.Missing = state.Missing?.ToList();
                record.UnmetDependencies = unmet;
                record.Settings = state.Settings;
                changed = true;
            }
            if (changed) Save(records);
        }
        catch (Exception)
        {
            // read-only directory: the states stay in this process
        }
    }

    /// <summary>
    /// Once the server started: the plugins' logs go to the server's logging, the restart service is set, and a loaded
    /// plugin whose required settings have no value is marked <c>needs-configuration</c>.
    /// </summary>
    internal Task StartedAsync(IServiceProvider services)
    {
        if (services.GetService<ILoggerFactory>() is { } factory)
        {
            List<QdPluginLogger> loggers;
            lock (_lock) loggers = [.. _loggers];
            foreach (var logger in loggers) logger.Attach(factory);
            var log = factory.CreateLogger("Qodalis.Server.Plugins");
            List<string> removed;
            lock (_lock) removed = [.. _removed];
            foreach (var folder in removed) log.LogInformation("Removed {Folder} (no longer installed)", folder);
            foreach (var state in States())
            {
                if (state.Status == QdServerPluginStatuses.Loaded) log.LogInformation("Loaded {Name} ({Package} {Version})", state.Name, state.Package, state.Version);
                else if (state.Status == QdServerPluginStatuses.NeedsDependencies)
                    log.LogWarning("{Name} needs dependencies: {Problems}", state.Name, QdPluginDependencyResolver.Problems(state.Dependencies ?? []));
                else log.LogWarning("{Name} ({Package} {Version}) not loaded: {Error}", state.Name, state.Package, state.Version, state.Error);
            }
        }
        Restart.Target = services.GetService<IQdServerRestart>();
        // The settings are read once the config stores are attached and loaded (after every hosted service started)
        if (services.GetService<IHostApplicationLifetime>() is { } lifetime)
        {
            lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
            {
                try
                {
                    if (services.GetService<QdConfigRegistry>() is { } registry) await registry.ReadyAsync();
                }
                catch (Exception)
                {
                    // logged by the config startup
                }
                try
                {
                    await ApplySetupAnswersAsync(services);
                    await CheckSettingsAsync();
                    // Plugins that failed to load or need configuration at this start; those of the last start that load now are resolved
                    if (services.GetService<Qodalis.Server.Notifications.QdNotificationService>() is { } notifications)
                        Qodalis.Server.Notifications.QdSystemNotifications.SyncPlugins(notifications, States());
                }
                catch (Exception ex)
                {
                    services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugins").LogError("Checking the plugins after start failed: {Failure}", QdLogSafe.Failure(ex));
                }
                finally
                {
                    _startupCheck.TrySetResult();
                }
            }));
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// The kept answers of a plugin whose boot settings were just attached, written straight to the provider (validated as the config service would, as the person
    /// who set it up): a plugin that reads them while it registers sees them on its first load. An answer typed as a secret waits for the apply after the server started
    /// (the vault is not readable yet); the others leave the file here, so the later apply does not see them again. Never throws.
    /// </summary>
    private void ApplyBootSetupAnswers(string name, QdStoredConfigProvider provider, ILogger logger)
    {
        try
        {
            if (SetupAnswers.Get(name).Count == 0) return;
            var host = new QdSetupApplyHost
            {
                Answers = SetupAnswers,
                Logger = logger,
                SkipTypedSecrets = true,
                Write = async (_, sectionId, changes) =>
                {
                    var errors = await provider.ValidateAsync(sectionId, changes, QdSetupApply.Context);
                    if (errors.Count > 0) throw new QdConfigException(400, "validation failed", errors);
                    await provider.UpdateAsync(sectionId, changes, null, QdSetupApply.Context);
                },
            };
            QdSetupApply.ApplyAsync(host, name, provider.Id, provider.Definitions).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("{Plugin}: applying the setup answers while it registers failed: {Failure}", name, QdLogSafe.Failure(ex));
        }
    }

    /// <summary>
    /// The setup wizard's kept answers of the plugins that loaded at this start: written to their settings through the config service (its validation, secret
    /// handling and audit hold) once the config stores are loaded and before the plugins' required settings are checked, then removed from the file; an
    /// answer no provider claimed, and every answer of an early plugin (it loads before the settings stores and the vault settle), is dropped and logged.
    /// A failure never stops the server.
    /// </summary>
    internal async Task ApplySetupAnswersAsync(IServiceProvider services)
    {
        List<(QdServerPluginState State, string Name, IReadOnlyList<QdStoredConfigProvider> Providers, bool Early)> targets;
        lock (_lock) targets = [.. _setupTargets];
        if (targets.Count == 0 || !Enabled) return;
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugins.Setup") ?? (ILogger)Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var config = services.GetService<IQdConfigService>();
        foreach (var (state, name, providers, early) in targets)
        {
            // A plugin that did not load keeps its answers for the next start
            if (state.Status is not (QdServerPluginStatuses.Loaded or QdServerPluginStatuses.NeedsConfiguration)) continue;
            try
            {
                if (SetupAnswers.Get(name).Count == 0) continue;
                var host = new QdSetupApplyHost { Config = config!, Secrets = services.GetService<Qodalis.Server.Abstractions.Secrets.IQdSecrets>(), Answers = SetupAnswers, Logger = logger };
                if (!early && config != null)
                    foreach (var provider in providers) await QdSetupApply.ApplyAsync(host, name, provider.Id, provider.Definitions);
                await QdSetupApply.FinishAsync(host, name, early ? "the plugin loads before the settings stores and the vault settle" : null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("{Plugin}: applying the setup answers failed: {Failure}", name, QdLogSafe.Failure(ex));
            }
        }
    }

    private readonly TaskCompletionSource _startupCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the settings check run after the server started has finished (and published the states).</summary>
    public Task StartupCheck => _startupCheck.Task;

    /// <summary>Marks the loaded plugins whose required settings have no value <c>needs-configuration</c> with <c>missing</c> (and back).</summary>
    public async Task CheckSettingsAsync()
    {
        List<(QdServerPluginState State, QdStoredConfigProvider Provider)> settings;
        Dictionary<QdServerPluginState, List<string>> needs;
        lock (_lock)
        {
            settings = [.. _settings];
            needs = new(_needs);
        }
        var states = settings.Select(s => s.State).Concat(needs.Keys).Distinct().ToList();
        foreach (var state in states)
        {
            var missing = new List<string>(needs.GetValueOrDefault(state) ?? []);
            foreach (var (_, provider) in settings.Where(s => s.State == state))
            {
                try
                {
                    await provider.ReadyAsync();
                    missing.AddRange(provider.Missing());
                }
                catch (Exception)
                {
                    // a store that cannot be read: the config page shows why
                }
            }
            lock (_lock)
            {
                if (state.Status is not (QdServerPluginStatuses.Loaded or QdServerPluginStatuses.NeedsConfiguration)) continue;
                state.Status = missing.Count > 0 ? QdServerPluginStatuses.NeedsConfiguration : QdServerPluginStatuses.Loaded;
                state.Error = missing.Count > 0 ? $"needs configuration: {string.Join(", ", missing)}" : null;
                state.Missing = missing.Count > 0 ? missing : null;
            }
        }
        Publish();
    }

    private sealed class SkippedException(string message) : Exception(message);
}

/// <summary>Hands the runtime-installed plugins the server's services once it started.</summary>
internal sealed class QdServerPluginsStartup(QdServerPlugins plugins, IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => plugins.StartedAsync(services);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

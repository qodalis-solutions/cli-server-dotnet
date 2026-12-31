using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Plugins;
using Qodalis.Server.Abstractions.Restart;
using Qodalis.Server.Extensions;

namespace Qodalis.Server.Plugins;

// Server plugins installed at runtime (from the marketplace): the entry point a plugin package declares and the context
// the server hands it. The same contract on every platform: Node (qodalis.entry exporting createPlugin(context)),
// Python (entry point group qodalis_server.plugins) and .NET:
//
//     [assembly: QdPlugin(typeof(WeatherPluginEntry))]
//
//     public sealed class WeatherPluginEntry : IQdPluginEntry
//     {
//         public void Register(QdPluginContext context)
//         {
//             var settings = context.Settings(new() { Title = "Weather", Settings = [new() { Key = "defaultLocation", Type = "string", Default = "London" }] });
//             context.Builder.AddModule(new WeatherModule(() => settings.GetValue("settings", "defaultLocation")?.ToString()));
//         }
//     }

/// <summary>When a plugin registers among the others (ascending; then in the installed order).</summary>
public static class QdPluginOrder
{
    /// <summary>
    /// Database drivers (database-postgres, database-mssql): before everything, so the stores and the databases plugin
    /// find them while they register.
    /// </summary>
    public const int Driver = 1;

    /// <summary>Authentication (users and its stores): first, the others may need the principal.</summary>
    public const int Auth = 10;

    /// <summary>Config stores: before the providers whose settings they keep.</summary>
    public const int ConfigStore = 20;

    /// <summary>Core services other plugins extend (data explorer, filesystem storage).</summary>
    public const int Core = 30;

    /// <summary>Most plugins.</summary>
    public const int Default = 50;

    /// <summary>What plugs into another plugin (data explorer sources).</summary>
    public const int Source = 70;
}

/// <summary>
/// Declares an assembly's entry point for installs from the marketplace: <c>[assembly: QdPlugin(typeof(MyPluginEntry))]</c>,
/// the type implementing <see cref="IQdPluginEntry"/> with a public parameterless constructor.
/// </summary>
// Also on an entry class (its id and order when added in code), for an assembly with several entries
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class, AllowMultiple = false)]
public sealed class QdPluginAttribute(Type entryType) : Attribute
{
    public Type EntryType { get; } = entryType;

    /// <summary>
    /// The plugin's id (its marketplace entry, <c>weather</c>): the default id of its settings when added in code with
    /// <c>qd.AddPlugin</c> (installed from the marketplace, the marketplace's id is used). Default: the assembly's name.
    /// </summary>
    public string? Id { get; set; }

    /// <summary>When it registers among the installed plugins (<see cref="QdPluginOrder"/>; default <see cref="QdPluginOrder.Default"/>).</summary>
    public int Order { get; set; } = QdPluginOrder.Default;
}

/// <summary>The entry point of a server plugin installed at runtime.</summary>
public interface IQdPluginEntry
{
    /// <summary>
    /// Registers the plugin as the host would in code (<c>context.Builder.AddModule(...)</c>, services, config providers),
    /// while the server's services are being registered. Read settings lazily (their stored values are loaded once the
    /// server starts). Throwing leaves the plugin out (its services removed); the server starts all the same.
    /// </summary>
    void Register(QdPluginContext context);

    /// <summary>
    /// The plugins it cannot work without: plugin id -&gt; version range (<c>*</c>, <c>&gt;=1.2</c>, <c>^1.0</c>), or
    /// <c>"before:&lt;range&gt;"</c> when it extends the other plugin and loads before it (users-efcore gives users its
    /// stores). Missing, incompatible or not loaded: the plugin is <c>needs-dependencies</c> and registers nothing.
    /// Null (default): none.
    /// </summary>
    IReadOnlyDictionary<string, string>? Requires => null;

    /// <summary>The plugins it uses when present: loaded before it when present and compatible; never blocks. Null (default): none.</summary>
    IReadOnlyDictionary<string, string>? Optional => null;

    /// <summary>The capabilities it cannot work without (<c>messaging.email</c>): any plugin that provides one satisfies it. Null (default): none.</summary>
    IReadOnlyList<string>? RequiresCapability => null;

    /// <summary>The capabilities it provides (it always provides its own id). Null (default): none.</summary>
    IReadOnlyList<string>? Provides => null;

    /// <summary>What it does beyond its own server (<see cref="Qodalis.Server.Abstractions.Plugins.QdPluginCapabilities"/>: <c>site-blocks</c>, <c>visitor-scripts</c>, <c>public-routes</c>, <c>outbound-http</c>); a plugin that uses one without declaring it is refused where the host checks. Null (default): none.</summary>
    IReadOnlyList<string>? Capabilities => null;
}

/// <summary>A plugin as <see cref="QdPluginContext.Plugin"/> describes it.</summary>
public sealed class QdPluginInfo
{
    [JsonPropertyName("id")] public required string Id { get; init; }

    [JsonPropertyName("version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; init; }

    /// <summary><see cref="QdServerPluginStatuses"/>.</summary>
    [JsonPropertyName("status")] public required string Status { get; init; }
}

/// <summary>The settings of a plugin: one <see cref="QdStoredConfigProvider"/>, registered with the server's config providers.</summary>
public sealed class QdPluginSettingsOptions
{
    /// <summary>The provider id (default: the plugin's id).</summary>
    public string? Id { get; init; }

    /// <summary>The provider's title (default: the plugin's title).</summary>
    public string? Title { get; init; }

    public string? Description { get; init; }

    /// <summary>One section <c>settings</c> with these settings.</summary>
    public List<QdConfigSettingDefinition>? Settings { get; init; }

    /// <summary>Several sections instead.</summary>
    public List<QdConfigSectionDefinition>? Sections { get; init; }

    /// <summary>Its own store (the host's store for the provider id still wins, else the server's default store).</summary>
    public IQdConfigStore? Store { get; init; }

    /// <summary>
    /// For a data explorer provider plugin that used to be one source made of settings: the old keys, converted once into a connection and a stored source of the same name by the per-plugin
    /// upgrade (the plugin itself has no settings any more).
    /// </summary>
    public QdLegacySourceDeclaration? LegacySource { get; init; }
}

/// <summary>What the server hands a plugin's <see cref="IQdPluginEntry.Register"/>.</summary>
public sealed class QdPluginContext
{
    private readonly Func<QdPluginSettingsOptions, QdStoredConfigProvider> _settings;
    private readonly IQdConfigStore? _settingsFile;
    private readonly Func<bool>? _share;
    private readonly Action<string, object, bool>? _provide;
    private readonly Func<string, QdPluginInfo?>? _plugin;

    internal QdPluginContext(string pluginId, string packageName, string version, QdBuilder builder, ILogger logger, string dataDir,
        string serverDataDir, IQdServerRestart restart, Func<QdPluginSettingsOptions, QdStoredConfigProvider> settings,
        string source = QdServerPluginSources.Marketplace, System.Text.Json.Nodes.JsonObject? options = null, IQdConfigStore? settingsFile = null,
        Func<bool>? share = null, Action<string, object, bool>? provide = null, Func<string, QdPluginInfo?>? plugin = null)
    {
        _settingsFile = settingsFile;
        _share = share;
        _provide = provide;
        _plugin = plugin;
        Source = source;
        Options = options ?? [];
        PluginId = pluginId;
        PackageName = packageName;
        Version = version;
        Builder = builder;
        Logger = logger;
        DataDir = dataDir;
        ServerDataDir = serverDataDir;
        Restart = restart;
        _settings = settings;
        Connections = new Qodalis.Server.Connections.QdPluginConnections(() => builder.Connections, () => { lock (_ownProviders) return [.. _ownProviders]; }, () => builder.BootConnections());
    }

    /// <summary>The store of the plugins' own settings file (the plugin settings store): a plugin keeps small state of its own in it, such as the groups an events transport paused. Null for a context made without one.</summary>
    public IQdConfigStore? SettingsStore => _settingsFile;

    /// <summary>The marketplace entry's id (<c>weather</c>).</summary>
    public string PluginId { get; }

    /// <summary><c>marketplace</c> (installed at runtime) or <c>code</c> (<c>qd.AddPlugin</c>).</summary>
    public string Source { get; }

    /// <summary>
    /// The options of a plugin added in code (<c>qd.AddPlugin&lt;T&gt;(options)</c>): <c>{ key: value }</c> for the
    /// section <c>settings</c>, or <c>{ section: { key: value } }</c>; empty for one installed from the marketplace.
    /// <see cref="Settings"/> takes them as the defaults (source <c>code</c>); saved settings override them.
    /// </summary>
    public System.Text.Json.Nodes.JsonObject Options { get; }

    /// <summary>The NuGet package (<c>Qodalis.Server.Plugin.Weather</c>).</summary>
    public string PackageName { get; }

    /// <summary>The installed version.</summary>
    public string Version { get; }

    /// <summary>The server's builder: everything is registered as if the host had done it in code.</summary>
    public QdBuilder Builder { get; }

    /// <summary>
    /// The event bus as this plugin must use it: every event it publishes is stamped with <see cref="PluginId"/> (a source it names itself is ignored), so it can
    /// publish its own types and never forge another plugin's. A plugin keeps this view (<c>services.AddSingleton(sp =&gt; context.EventsFor(sp))</c>) and does not
    /// publish through the host's raw <see cref="Qodalis.Server.Abstractions.Events.IQdEventBus"/>, whose source is the server's.
    /// </summary>
    /// <summary>
    /// The cache as this plugin must use it: its own namespace (the plugin's id), local part included (<c>.Local</c> stays inside the namespace). Another plugin using the
    /// same namespace, or one of the server's own, is refused with an error naming both.
    /// </summary>
    public Qodalis.Server.Abstractions.Cache.IQdCache CacheFor(IServiceProvider services) =>
        services.GetRequiredService<Qodalis.Server.Abstractions.Cache.IQdCache>() is Qodalis.Server.Cache.QdCache root
            ? root.NamespaceFor(PluginId, PluginId)
            : services.GetRequiredService<Qodalis.Server.Abstractions.Cache.IQdCache>().Namespace(PluginId);

    public Qodalis.Server.Abstractions.Events.IQdEventBus EventsFor(IServiceProvider services) =>
        Qodalis.Server.Abstractions.Events.QdEventBusSourceExtensions.ForSource(services.GetRequiredService<Qodalis.Server.Abstractions.Events.IQdEventBus>(), PluginId);

    /// <summary>
    /// The subscribers registry as this plugin must use it (<c>GET /events/subscribers</c>): what <c>Register(group, provider)</c> adds is stamped with <see cref="PluginId"/>, the same
    /// source the plugin's <see cref="EventsFor"/> view stamps on its subscriptions. A plugin tells what its catch-all event groups do; the source is never its own to name.
    /// </summary>
    public Qodalis.Server.Abstractions.Events.IQdEventSubscribersRegistrar EventSubscribersFor(IServiceProvider services) =>
        services.GetRequiredService<Qodalis.Server.Abstractions.Events.IQdEventSubscribers>().ForSource(PluginId);

    /// <summary>The server's services (<see cref="QdBuilder.Services"/>).</summary>
    public IServiceCollection Services => Builder.Services;

    /// <summary>Logs under the category <c>Qodalis.Server.Plugin:&lt;id&gt;</c> (kept until the server's logging starts).</summary>
    public ILogger Logger { get; }

    /// <summary>A directory of the plugin's own (<c>&lt;data dir&gt;/plugin-data/&lt;id&gt;</c>), created; kept across updates.</summary>
    public string DataDir { get; }

    /// <summary>The server's data directory (<c>qd-data</c> in the working directory by default).</summary>
    public string ServerDataDir { get; }

    /// <summary>
    /// The secrets vault as this plugin sees it: its own secrets (owner = the plugin's id) and the shared ones, never another plugin's. Usable from the moment the plugin
    /// registers; reads answer nothing, and writing throws, until the server started and the vault loaded its records. Null for a context made without a vault.
    /// </summary>
    public Qodalis.Server.Abstractions.Secrets.IQdSecrets? Secrets { get; internal set; }

    /// <summary>
    /// The connections: resolve a named one, read the default of a kind and <c>ForSetting(key)</c> for the plugin's own <c>connection</c> settings. Usable from the moment the
    /// plugin registers; reads answer nothing until the server started and the connections service loaded its records.
    /// </summary>
    public Qodalis.Server.Connections.QdPluginConnections Connections { get; }

    /// <summary>The server's restart service (usable once the server started; a setting that needs a restart marks it).</summary>
    public IQdServerRestart Restart { get; }

    /// <summary>
    /// The server's notifications (<see cref="QdBuilder.Notifications"/>): <c>Notify(new() { Key, Kind, Severity, Title,
    /// Message })</c> tells the Console's users, <c>Resolve(key)</c> removes it once the condition ended. Usable now.
    /// </summary>
    public Qodalis.Server.Abstractions.Notifications.IQdNotifications Notifications => Builder.Notifications;

    /// <summary>
    /// Registers the plugin's settings as a config provider (defaults, validation, values kept in the config store),
    /// edited from the Console's Config page and <c>config set &lt;id&gt;.&lt;section&gt;.&lt;key&gt;</c>. The code
    /// options (<see cref="Options"/>) are the defaults, with source <c>code</c>; saved settings override them. Read a
    /// value with <c>provider.GetValue(section, key)</c> once the server started (the stored values load then: read
    /// them lazily). A <c>Required</c> setting without a value marks the plugin <c>needs-configuration</c> (with
    /// <c>missing</c>); it should then stay idle until the value is set.
    /// </summary>
    public QdStoredConfigProvider Settings(QdPluginSettingsOptions options)
    {
        var provider = _settings(options ?? new QdPluginSettingsOptions());
        lock (_ownProviders) _ownProviders.Add(provider);
        return provider;
    }

    private readonly List<QdStoredConfigProvider> _ownProviders = [];

    /// <summary>
    /// Lets the other installed plugins load the assemblies of this plugin's folder that neither they nor the host have
    /// (a database driver: <c>Npgsql</c> and its EF Core provider for the databases plugin and the EF Core stores). Each
    /// plugin loads its own copy in its own context, bound to its copies of what the assembly builds on. Call it first
    /// thing in <see cref="IQdPluginEntry.Register"/> with an order before the plugins that use it
    /// (<see cref="QdPluginOrder.Driver"/>). False when nothing is shared: a plugin the host loads (added in code, or a
    /// package it references) has its assemblies in the host already.
    /// </summary>
    public bool ShareAssemblies() => _share?.Invoke() ?? false;

    /// <summary>
    /// Shares a service with the other plugins (<see cref="QdBuilder.PluginServices"/>, also in the server's services
    /// as <see cref="QdPluginServices"/>) remembering this plugin as its provider: a warning is logged when another
    /// plugin replaces it. By convention a capability's name is the name of the service its provider shares.
    /// A service that already exists (the host's or another plugin's) is not replaced: the plugin fails to load, the error naming both. A plugin may replace
    /// its own, and a service its first provider shared with <paramref name="replaceable"/> (an override point it designed; default false) may be replaced.
    /// </summary>
    public void Provide(string name, object value, bool replaceable = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);
        if (_provide != null) _provide(name, value, replaceable);
        else Builder.PluginServices.Provide(PluginId, name, value, replaceable);
    }

    /// <summary>
    /// A service another plugin shared (<see cref="Provide"/>), as this plugin sees it: a service that is bound to its user
    /// (<see cref="Qodalis.Server.Abstractions.Plugins.IQdOwnerBoundService"/>, the site plugin's <c>site.blocks</c>) is handed bound to this plugin's id, so
    /// it acts as this plugin and no other. Null when no plugin shared it (yet).
    /// </summary>
    public T? Service<T>(string name) where T : class
    {
        object? found = Builder.PluginServices.Get<object>(name);
        if (found is Qodalis.Server.Abstractions.Plugins.IQdOwnerBoundService bound) found = bound.BindTo(PluginId);
        return found as T;
    }

    /// <summary>
    /// A plugin or host package of this start (<c>{ Id, Version, Status }</c>), null when there is none or it has not
    /// been attempted yet (it loads later): how a plugin checks an optional dependency
    /// (<c>context.Plugin("search")?.Status == "loaded"</c>).
    /// </summary>
    public QdPluginInfo? Plugin(string id) => _plugin?.Invoke(id);

    /// <summary>What the plugin still needs (<see cref="NeedsConfiguration"/>).</summary>
    internal List<string> Needs { get; } = [];

    /// <summary>
    /// Marks the plugin <c>needs-configuration</c> for a reason besides its own required settings (another plugin it
    /// builds on: <c>"users plugin"</c>); it should register nothing else and is loaded again at the next start.
    /// </summary>
    public void NeedsConfiguration(params string[] missing)
    {
        foreach (var m in missing) if (!string.IsNullOrWhiteSpace(m) && !Needs.Contains(m)) Needs.Add(m);
    }

    /// <summary>
    /// What an older version of the plugin kept under <paramref name="key"/>, read now (the upgrade step runs once the server started, so for the first run after an upgrade the old
    /// keys are still stored): the stored value of the old key (a reference to the vault resolved), else the option the host passed in code under that key; empty when there is none.
    /// </summary>
    public string OldSetting(QdStoredConfigProvider provider, string key, string section = "settings")
    {
        ArgumentNullException.ThrowIfNull(provider);
        var stored = provider.ReadStoredAsync(section).GetAwaiter().GetResult().Values;
        string Text(System.Text.Json.Nodes.JsonNode? node) => node is System.Text.Json.Nodes.JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString().Trim('"')).Trim() : "";
        var value = stored.TryGetValue(key, out var raw) ? Text(raw) : "";
        if (value.Length > 0)
            return Qodalis.Server.Abstractions.Secrets.QdSecretReferences.IsReference(value) ? Builder.SecretsRuntime?.BootResolve(value) ?? "" : value;
        return Options.TryGetPropertyValue(key, out var code) && code is not System.Text.Json.Nodes.JsonObject ? Text(code) : "";
    }

    /// <summary>
    /// Settings needed while the services are registered (a config store's own connection, a database's): kept in
    /// <c>&lt;data dir&gt;/plugin-settings.json</c> (never in the store they may set up) and read now, so
    /// <c>provider.GetValue</c> already returns the saved values. A change applies after a restart.
    /// </summary>
    public QdStoredConfigProvider BootSettings(QdPluginSettingsOptions options)
    {
        var store = options?.Store ?? _settingsFile ?? throw new InvalidOperationException("no plugin settings file");
        var provider = _settings(new QdPluginSettingsOptions
        {
            Id = options?.Id, Title = options?.Title, Description = options?.Description, Settings = options?.Settings, Sections = options?.Sections, Store = store,
        });
        // A secret setting kept in the vault as a reference (a database connection) is read now, before the vault started
        if (Builder.SecretsRuntime is { } vault) provider.SetSecretResolver(new Qodalis.Server.Secrets.QdBootSecretResolver(vault));
        provider.AttachStoreAsync(store).GetAwaiter().GetResult();
        lock (_ownProviders) _ownProviders.Add(provider);
        // The setup wizard's kept answers are in before the plugin reads its first value (it chooses its backend from them while it registers)
        BootApply?.Invoke(provider);
        return provider;
    }

    /// <summary>Applies the setup wizard's kept answers to a boot settings provider (set for a Plugin store plugin that may take them).</summary>
    internal Action<QdStoredConfigProvider>? BootApply { get; set; }
}

/// <summary>How a server plugin was added.</summary>
public static class QdServerPluginSources
{
    /// <summary>Installed at runtime from the marketplace (<c>installed.json</c>).</summary>
    public const string Marketplace = "marketplace";

    /// <summary>Added by the host in code (<c>qd.AddPlugin</c>).</summary>
    public const string Code = "code";
}

/// <summary>The statuses of a server plugin in this process.</summary>
public static class QdServerPluginStatuses
{
    public const string Loaded = "loaded";
    public const string Failed = "failed";
    public const string Skipped = "skipped";

    /// <summary>Loaded, but a required setting has no value: it waits for its settings.</summary>
    public const string NeedsConfiguration = "needs-configuration";

    /// <summary>A plugin it requires is missing, incompatible or did not load: it registered nothing.</summary>
    public const string NeedsDependencies = "needs-dependencies";
}

/// <summary>A plugin installed at runtime, as <c>&lt;data dir&gt;/server-plugins/installed.json</c> keeps it.</summary>
public sealed class QdServerPluginRecord
{
    /// <summary>The marketplace entry's id (<c>weather</c>).</summary>
    [JsonPropertyName("name")] public required string Name { get; init; }

    /// <summary>The NuGet package id.</summary>
    [JsonPropertyName("package")] public required string Package { get; init; }

    [JsonPropertyName("version")] public required string Version { get; init; }

    /// <summary><c>sha512-…</c> of the .nupkg, checked before it was installed.</summary>
    [JsonPropertyName("integrity")] public required string Integrity { get; init; }

    [JsonPropertyName("title")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    [JsonPropertyName("icon")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Icon { get; init; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    /// <summary>
    /// Every file of its folder (paths relative to it, <c>/</c>-separated) with its <c>sha256-…</c>, written when it was
    /// extracted: at startup the folder must hold exactly these files with these hashes, or the plugin is not loaded
    /// (<c>failed</c>, "files changed since install").
    /// </summary>
    [JsonPropertyName("files")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Files { get; init; }

    /// <summary>ISO 8601 UTC.</summary>
    [JsonPropertyName("installedAt")] public required string InstalledAt { get; init; }

    [JsonPropertyName("installedBy")] public required string InstalledBy { get; init; }

    /// <summary>Why the last start could not load it (cleared once it loads).</summary>
    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }

    /// <summary>Its status at the last start (<see cref="QdServerPluginStatuses"/>), kept for the Console.</summary>
    [JsonPropertyName("status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; set; }

    /// <summary>While <c>needs-configuration</c>: the required settings without a value.</summary>
    [JsonPropertyName("missing")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Missing { get; set; }

    /// <summary>
    /// While <c>needs-dependencies</c>: its dependencies on other plugins that are not ok (named so: the NuGet packages
    /// installed with it are its files).
    /// </summary>
    [JsonPropertyName("unmetDependencies")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<QdPluginDependencyState>? UnmetDependencies { get; set; }

    /// <summary>The config provider of its settings (<c>config set &lt;settings&gt;.settings.&lt;key&gt;</c>).</summary>
    [JsonPropertyName("settings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Settings { get; set; }

    /// <summary>Its dependencies on other plugins, copied from the marketplace's version at install (normalized: <c>before:&lt;range&gt;</c>).</summary>
    [JsonPropertyName("requires")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Requires { get; set; }

    [JsonPropertyName("optional")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Optional { get; set; }

    [JsonPropertyName("requiresCapability")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RequiresCapability { get; set; }

    [JsonPropertyName("provides")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Provides { get; set; }

    /// <summary>What it declared it does beyond its server (<see cref="Qodalis.Server.Abstractions.Plugins.QdPluginCapabilities"/>), known values only.</summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Capabilities { get; set; }

    /// <summary>True when it was installed as a dependency of another plugin.</summary>
    [JsonPropertyName("auto")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Auto { get; set; }

    /// <summary>
    /// Where its setup wizard stands; written at install when its <c>qodalis.json</c> says it needs setup, absent otherwise (and on installs from before the wizard).
    /// </summary>
    [JsonPropertyName("setup")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QdPluginSetupRecord? Setup { get; set; }

    /// <summary>Its declared dependencies as a declaration (null fields: not declared).</summary>
    public QdPluginDependencyDeclaration Declaration() => new()
    {
        Requires = Requires, Optional = Optional, RequiresCapability = RequiresCapability, Provides = Provides,
    };
}

/// <summary>A plugin the server tried to load at startup.</summary>
public sealed class QdServerPluginState
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("package")] public required string Package { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }

    /// <summary><see cref="QdServerPluginStatuses"/>.</summary>
    [JsonPropertyName("status")] public required string Status { get; set; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }

    /// <summary><see cref="QdServerPluginSources"/>: <c>marketplace</c> or <c>code</c>.</summary>
    [JsonPropertyName("source")] public string Source { get; init; } = QdServerPluginSources.Marketplace;

    /// <summary>The required settings without a value (<c>&lt;section&gt;.&lt;key&gt;</c> of the <see cref="Settings"/> provider, as on the Node and Python servers), and the plugins it needs, while <c>needs-configuration</c>.</summary>
    [JsonPropertyName("missing")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Missing { get; set; }

    /// <summary>The config provider of its settings, when it has some.</summary>
    [JsonPropertyName("settings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Settings { get; set; }

    /// <summary>Its dependencies on other plugins as declared (normalized: <c>before:&lt;range&gt;</c>); absent when none.</summary>
    [JsonPropertyName("requires")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Requires { get; set; }

    [JsonPropertyName("optional")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Optional { get; set; }

    [JsonPropertyName("requiresCapability")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RequiresCapability { get; set; }

    [JsonPropertyName("provides")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Provides { get; set; }

    /// <summary>What it declared it does beyond its server (<see cref="Qodalis.Server.Abstractions.Plugins.QdPluginCapabilities"/>), known values only.</summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Capabilities { get; set; }

    /// <summary>Its declared dependencies and how each is doing (all of them; <c>needs-dependencies</c>: some are not <c>ok</c>).</summary>
    [JsonPropertyName("dependencies")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<QdPluginDependencyState>? Dependencies { get; set; }

    /// <summary>Ids of the plugins of this start that hard-require it.</summary>
    [JsonPropertyName("dependents")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Dependents { get; set; }

    /// <summary>Its declared dependencies as a declaration (null fields: not declared).</summary>
    public QdPluginDependencyDeclaration Declaration() => new()
    {
        Requires = Requires, Optional = Optional, RequiresCapability = RequiresCapability, Provides = Provides,
    };

    internal QdServerPluginState Clone() => new()
    {
        Name = Name, Package = Package, Version = Version, Status = Status, Error = Error, Source = Source, Missing = Missing?.ToList(),
        Settings = Settings, Requires = Requires?.ToDictionary(), Optional = Optional?.ToDictionary(), RequiresCapability = RequiresCapability?.ToList(),
        Provides = Provides?.ToList(), Capabilities = Capabilities?.ToList(), Dependencies = Dependencies?.Select(d => d.Clone()).ToList(), Dependents = Dependents?.ToList(),
    };
}

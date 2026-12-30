using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Connections;
using Qodalis.Server.Secrets;
using Qodalis.Server.Security;

namespace Qodalis.Server.Extensions;

public partial class QdBuilder
{
    private readonly List<Action<QdConnections>> _pendingConnections = [];
    private QdConnections? _connections;

    /// <summary>
    /// The connections service (types, stored and declared connections, defaults): null before the settings store has settled; what <see cref="AddConnectionType"/>,
    /// <see cref="AddConnectionTester"/> and <see cref="AddConnection"/> were given until then is applied when it starts.
    /// </summary>
    public QdConnections? Connections => _connections;

    private QdConnections? _boot;
    private bool _bootTried;

    /// <summary>
    /// The connections as the plugins read them while they register, before the service started: a read-only copy over the records file (and the vault's boot copy for the
    /// secret fields), with what the host declared in code. Null for a shared store (a database settings store cannot be read this early: those consumers resolve their
    /// connection when they first need it) or when the vault did not open.
    /// </summary>
    internal QdConnections? BootConnections()
    {
        lock (_pendingConnections)
        {
            if (_bootTried) return _boot;
            _bootTried = true;
            try
            {
                var runtime = SecretsRuntime;
                var vault = runtime?.BootVault();
                if (runtime == null || vault == null) return null;
                var options = ConnectionsOptions;
                var store = options.Store ?? new JsonFileConnectionStore(options.File ?? (Environment.GetEnvironmentVariable("QD_CONNECTIONS_FILE") is { Length: > 0 } env ? env.Trim() : Path.Combine(runtime.DataDir, "connections.json")), runtime.Logger, readOnly: true);
                if (store.Shared) return null;
                var boot = new QdConnections(new QdConnectionsOptions { Store = store, Secrets = vault, Logger = runtime.Logger, DataDir = runtime.DataDir });
                boot.StartAsync().GetAwaiter().GetResult();
                foreach (var apply in _pendingConnections.ToList())
                {
                    try { apply(boot); }
                    catch { /* a refused declaration is reported when the real service applies it */ }
                }
                foreach (var (name, kind, fallback) in _liveDeclarations) RegisterLive(boot, name, kind, fallback);
                _boot = boot;
            }
            catch (Exception e)
            {
                SecretsRuntime?.Logger.LogWarning("connections: the records could not be read while the plugins register: {Error}", QdLogSafe.Message(e));
                _boot = null;
            }
            return _boot;
        }
    }

    private readonly List<(string Name, string Kind, bool FallbackDefault)> _liveDeclarations = [];

    private static void RegisterLive(QdConnections connections, string name, string kind, bool fallbackDefault)
    {
        try { connections.RegisterExternal(name, "unknown", kind, QdConnectionOrigins.Code, opaque: true, fallbackDefault: fallbackDefault); }
        catch { /* a record of the same name wins: the plugin reports it when it lists its own */ }
    }

    /// <summary>
    /// Declares a connection a plugin holds as a live object and lists once the connections service started; declared here so the plugins that register before that can see it exists
    /// (they read the read-only copy: an opaque connection of type <c>unknown</c>, origin <c>code</c>). Not applied to the started service: the plugin registers the real record itself then.
    /// <paramref name="fallbackDefault"/> makes it the default of its kind while no other default is set (the first one declared wins).
    /// </summary>
    public QdBuilder DeclareLiveConnection(string name, string kind, bool fallbackDefault = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(kind);
        lock (_pendingConnections)
        {
            if (_liveDeclarations.Any(d => d.Name == name)) return this;
            _liveDeclarations.Add((name, kind, fallbackDefault));
            if (_boot != null) RegisterLive(_boot, name, kind, fallbackDefault);
        }
        return this;
    }

    private readonly List<QdPendingUpgrade> _pendingUpgrades = [];

    /// <summary>The plugins whose settings declare an old form to convert (<c>connection</c> settings with <c>legacy</c>): the upgrade step runs for each once the services started.</summary>
    internal IReadOnlyList<QdPendingUpgrade> PendingUpgrades
    {
        get
        {
            lock (_pendingUpgrades) return [.. _pendingUpgrades];
        }
    }

    internal void AddPendingUpgrade(QdPendingUpgrade upgrade)
    {
        lock (_pendingUpgrades) _pendingUpgrades.Add(upgrade);
    }

    /// <summary>What the host sets about the connections store (<see cref="ConfigureConnections"/>).</summary>
    internal QdConnectionsHostOptions ConnectionsOptions { get; } = new();

    /// <summary>
    /// Sets where the connections are kept in code: a store of the host's own, the file (default <c>QD_CONNECTIONS_FILE</c>, else <c>&lt;data dir&gt;/connections.json</c>)
    /// or the test time limit. A shared settings store (a database) keeps them itself.
    /// </summary>
    public QdBuilder ConfigureConnections(Action<QdConnectionsHostOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(ConnectionsOptions);
        return this;
    }

    /// <summary>Set by the server when the connections service started; applies what was registered before.</summary>
    internal void SetConnections(QdConnections connections)
    {
        _connections = connections;
        List<Action<QdConnections>> pending;
        lock (_pendingConnections)
        {
            pending = [.. _pendingConnections];
            _pendingConnections.Clear();
        }
        foreach (var apply in pending)
        {
            try { apply(connections); }
            catch (Exception e) { new Qodalis.Server.Plugins.QdPluginLogger("Qodalis.Server.Connections").LogWarning("a connection registration was refused: {Error}", QdLogSafe.Message(e)); }
        }
        List<Action<QdConnections>> hooks;
        lock (_pendingConnections) hooks = [.. _startedHooks];
        foreach (var hook in hooks)
        {
            try { hook(connections); }
            catch (Exception e) { new Qodalis.Server.Plugins.QdPluginLogger("Qodalis.Server.Connections").LogWarning("a connections hook failed: {Error}", QdLogSafe.Message(e)); }
        }
    }

    private void WithConnections(Action<QdConnections> apply)
    {
        var service = _connections;
        if (service != null)
        {
            apply(service);
            return;
        }
        lock (_pendingConnections) _pendingConnections.Add(apply);
    }

    /// <summary>Adds a connection type (a form and a way to build the driver's connection string); the kind may be a new string.</summary>
    public QdBuilder AddConnectionType(QdConnectionTypeDescriptor descriptor)
    {
        WithConnections(c => c.AddType(descriptor));
        return this;
    }

    /// <summary>
    /// Runs <paramref name="apply"/> once the connections service started (at once when it did): how a plugin that holds objects in code lists them as connections
    /// (the databases plugin) once the service can take them. Not run for the read-only copy the plugins read while they register.
    /// </summary>
    public QdBuilder OnConnectionsStarted(Action<QdConnections> apply)
    {
        ArgumentNullException.ThrowIfNull(apply);
        lock (_pendingConnections) _startedHooks.Add(apply);
        if (_connections != null) apply(_connections);
        return this;
    }

    private readonly List<Action<QdConnections>> _startedHooks = [];

    /// <summary>Registers what tries a connection of the type; without one the core only checks that the host answers.</summary>
    public QdBuilder AddConnectionTester(string type, QdConnectionTester tester)
    {
        WithConnections(c => c.AddTester(type, tester));
        return this;
    }

    /// <summary>Like <see cref="AddConnectionTester"/>, but leaves the tester another plugin registered for the type in place (the data explorer provider plugins share the types the drivers also test).</summary>
    public QdBuilder AddConnectionTesterIfAbsent(string type, QdConnectionTester tester)
    {
        WithConnections(c =>
        {
            if (!c.Testable(type)) c.AddTester(type, tester);
        });
        return this;
    }

    /// <summary>
    /// Declares a connection in code (origin <c>code</c>: shown, not editable; kept in memory only). Secret fields as text or <c>{ "secretRef": ... }</c>; <paramref name="isDefault"/>
    /// fixes the default of its kind; <paramref name="opaque"/> ones have no fields (a live object the databases plugin holds).
    /// </summary>
    public QdBuilder AddConnection(string name, string type, string? kind = null, JsonObject? settings = null, string? description = null, bool isDefault = false, bool opaque = false)
    {
        WithConnections(c => c.RegisterExternal(name, type, kind ?? c.Types().FirstOrDefault(t => t.Id == type)?.Kind ?? type, QdConnectionOrigins.Code, opaque, settings, isDefault, description));
        return this;
    }

    /// <summary>The <c>connections</c> list: kind and types (comma separated) narrow it. Any of connections:read, config:read or data:admin sees them all; a caller who may run SQL sees the SQL ones.</summary>
    private void RegisterConnectionChoices()
    {
        Choices.Add("connections", request =>
        {
            var connections = _connections;
            if (connections == null) return [];
            request.Params.TryGetValue("kind", out var kind);
            var caller = request.Caller;
            var sees = caller == null || new[] { QdRoutePolicy.ConnectionsRead, QdConfigPermissions.Read, QdRoutePolicy.DataAdmin }.Any(caller.HasPermission)
                || (kind == "sql" && caller.HasPermission("databases:query"));
            if (!sees) return [];
            var types = request.Params.TryGetValue("types", out var t) ? t.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList() : [];
            var known = connections.Types();
            // `none=<label>` (the connection.noneLabel of the setting; `true` for "None"): the value none of a connection setting, first in the list
            var none = request.Params.TryGetValue("none", out var noneLabel)
                ? [new QdConfigChoice { Value = "none", Label = noneLabel is { Length: > 0 } && noneLabel != "true" ? noneLabel : "None", Description = "No connection", Group = "none" }]
                : new List<QdConfigChoice>();
            return [.. none, .. connections.List(kind: string.IsNullOrEmpty(kind) ? null : kind).Items
                .Where(c => types.Count == 0 || types.Contains(c.Type))
                .Select(c => new QdConfigChoice
                {
                    Value = c.Name,
                    Label = c.Name,
                    Description = string.Join(" · ", new[] { known.FirstOrDefault(x => x.Id == c.Type)?.Title ?? c.Type, c.Description }.Where(x => !string.IsNullOrEmpty(x))),
                    Group = c.Kind,
                    Badge = c.IsDefault ? "default" : null,
                })];
        });
    }
}

/// <summary>A plugin's settings provider with old forms to convert, and what the step needs of the plugin.</summary>
internal sealed record QdPendingUpgrade(string PluginId, QdStoredConfigProvider Provider, JsonObject CodeOptions, string DataDir, ILogger Logger);

/// <summary>What the host sets about the connections store.</summary>
public sealed class QdConnectionsHostOptions
{
    /// <summary>Where the records are kept; default: the settings store when it is shared (a database), else <see cref="File"/>.</summary>
    public IQdConnectionStore? Store { get; set; }

    /// <summary>The records file of the default store (default <c>QD_CONNECTIONS_FILE</c>, else <c>&lt;data dir&gt;/connections.json</c>).</summary>
    public string? File { get; set; }

    /// <summary>The time limit of a test (default 10 seconds).</summary>
    public TimeSpan? TestTimeout { get; set; }

    /// <summary>How many tests one caller may start per <see cref="RateLimitWindow"/> (default 10).</summary>
    public int RateLimitMax { get; set; } = 10;

    /// <summary>The window of <see cref="RateLimitMax"/> (default one minute).</summary>
    public TimeSpan RateLimitWindow { get; set; } = TimeSpan.FromMinutes(1);
}

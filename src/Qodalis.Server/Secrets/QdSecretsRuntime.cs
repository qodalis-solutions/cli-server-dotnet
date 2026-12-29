using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Config;
using Qodalis.Server.Events;
using Qodalis.Server.Plugins;
using Qodalis.Server.Services;

namespace Qodalis.Server.Secrets;

/// <summary>
/// What the host sets about the secrets vault (<see cref="Extensions.QdBuilder.ConfigureSecrets"/>): the master key and the previous ones (hex, base64 or raw bytes, as
/// <c>QD_SECRETS_KEY</c> is), the store of the records and the file of the default store. The environment wins over code for the key.
/// </summary>
public sealed class QdSecretsHostOptions
{
    /// <summary>The master key as text: 64 hex characters or base64 of 32 bytes (the environment variable <c>QD_SECRETS_KEY</c> wins).</summary>
    public string? Key { get; set; }

    /// <summary>The master key as 32 bytes.</summary>
    public byte[]? KeyBytes { get; set; }

    /// <summary>Earlier master keys the records may still sit under (text).</summary>
    public List<string> PreviousKeys { get; set; } = [];

    /// <summary>Earlier master keys as bytes.</summary>
    public List<byte[]> PreviousKeyBytes { get; set; } = [];

    /// <summary>Where the records are kept; default: the settings store when it is shared (a database), else <see cref="File"/>.</summary>
    public IQdSecretStore? Store { get; set; }

    /// <summary>How many reveals a caller may make in a window (default 30 a minute; every reveal route counts).</summary>
    public int RevealRateLimitMax { get; set; } = 30;

    public TimeSpan RevealRateLimitWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The environment this server runs in (<c>dev</c>, <c>staging</c>, <c>prod</c>: lower case letters, digits and <c>-</c>; default <c>QD_ENVIRONMENT</c>, else none). A secret can have a value of its own per environment; this server reads its own environment's value, else the base value.</summary>
    public string? Environment { get; set; }

    /// <summary>The records file of the default store (default <c>QD_SECRETS_FILE</c>, else <c>&lt;data dir&gt;/secrets.json</c>).</summary>
    public string? File { get; set; }

    /// <summary>Where the mounts of external backends are kept; default: the settings store when it is shared, else <c>&lt;data dir&gt;/secret-mounts.json</c>.</summary>
    public IQdSecretMountStore? MountStore { get; set; }

    /// <summary>How long a call to an external backend may take (default 10 seconds).</summary>
    public TimeSpan? MountTimeout { get; set; }

    /// <summary>How many tests of a mount's backend a caller may make in a window (default 10 a minute).</summary>
    public int MountTestRateLimitMax { get; set; } = 10;

    public TimeSpan MountTestRateLimitWindow { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>A store chosen when the server starts (the settings store settles then): the vault is built with the master key at registration time.</summary>
internal sealed class QdDeferredSecretStore : IQdSecretStore
{
    private volatile IQdSecretStore? _inner;

    public IQdSecretStore Inner
    {
        get => _inner ?? throw new InvalidOperationException("the secrets vault is not started yet");
        set => _inner = value;
    }

    public bool Shared => _inner?.Shared ?? false;

    public Task<IReadOnlyList<QdSecretRecord>> ListAsync(CancellationToken cancellationToken = default) => Inner.ListAsync(cancellationToken);

    public Task<QdSecretRecord?> GetAsync(string name, CancellationToken cancellationToken = default) => Inner.GetAsync(name, cancellationToken);

    public Task PutAsync(QdSecretRecord record, long? expectedVersion = null, CancellationToken cancellationToken = default) => Inner.PutAsync(record, expectedVersion, cancellationToken);

    public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default) => Inner.DeleteAsync(name, cancellationToken);

    public bool SupportsFolders => _inner?.SupportsFolders ?? false;

    public Task<IReadOnlyList<QdSecretFolderRecord>> ListFoldersAsync(CancellationToken cancellationToken = default) => Inner.ListFoldersAsync(cancellationToken);

    public Task PutFolderAsync(QdSecretFolderRecord folder, CancellationToken cancellationToken = default) => Inner.PutFolderAsync(folder, cancellationToken);

    public Task<bool> DeleteFolderAsync(string path, CancellationToken cancellationToken = default) => Inner.DeleteFolderAsync(path, cancellationToken);
}

/// <summary>The vault and what the server knows about it: whether it started and where its records are kept.</summary>
internal sealed class QdSecretsRuntime
{
    public QdSecretsRuntime(QdSecretsHostOptions options, string dataDir, QdPluginLogger logger)
    {
        Options = options;
        Usage = new QdSecretUsageStore(Path.Combine(dataDir, "secrets-usage.json"));
        DataDir = dataDir;
        Logger = logger;
        Keys = QdSecretKeyLoader.Load(QdSecretKeyLoader.ProcessEnvironment(), dataDir, new QdSecretKeyOptions
        {
            Key = options.Key, KeyBytes = options.KeyBytes, PreviousKeys = options.PreviousKeys, PreviousKeyBytes = options.PreviousKeyBytes,
        }, allowGenerated: false);
        Vault = new QdSecrets(new QdSecretsOptions
        {
            Store = Store,
            Keys = Keys,
            Logger = logger,
            Publish = (name, change) => PublishHook?.Invoke(name, change, null),
            PublishKind = (name, change, kind) => PublishHook?.Invoke(name, change, kind),
            KeepVersions = () => Live.KeepVersions,
            DueSoonDays = () => Live.DueSoonDays,
            Usage = Usage,
            Environment = QdSecretEnvironments.Resolve(options.Environment, new Dictionary<string, string?> { ["QD_ENVIRONMENT"] = System.Environment.GetEnvironmentVariable("QD_ENVIRONMENT") }),
            Environments = () => QdSecretEnvironments.ParseKnown(Live.Environments),
            Redact = QdSecretRedaction.Register,
            GenerateKey = () => QdSecretKeyLoader.Generate(dataDir),
        });
    }

    public QdSecretsHostOptions Options { get; }

    /// <summary>The settings <c>secrets.keepVersions</c> and <c>secrets.dueSoonDays</c> as the vault reads them.</summary>
    public QdSecretLiveSettings Live { get; } = new();

    /// <summary>Run-time use per consumer, counted in memory and flushed every minute and at stop.</summary>
    public QdSecretUsageStore Usage { get; }

    /// <summary>The hourly expiry check, once the vault started.</summary>
    public QdSecretExpiryMonitor? Expiry { get; set; }
    public string DataDir { get; }
    public QdPluginLogger Logger { get; }
    public QdSecretKeys Keys { get; }
    public QdDeferredSecretStore Store { get; } = new();
    public QdSecrets Vault { get; }

    /// <summary>True once the store is chosen and the records are loaded.</summary>
    public volatile bool Ready;

    /// <summary>Where the records are kept, as <c>status</c> says it: <c>file</c>, <c>settings-store</c> or <c>custom</c>.</summary>
    public string Backend { get; set; } = "file";

    public Action<string, QdSecretChange, string?>? PublishHook { get; set; }

    /// <summary>The mounts of external backends, once started.</summary>
    public QdSecretMounts? Mounts { get; set; }

    private QdSecrets? _boot;
    private bool _bootTried;

    /// <summary>
    /// The value a stored string stands for while the server registers its plugins, before the vault started: a plugin reads its settings (a database connection) then. A
    /// reference is resolved through a read-only copy of the vault over the records file (the store plugin settings are written to while the settings are kept in
    /// memory); a shared store cannot be read this early: the reference stays unresolved (null).
    /// </summary>
    public string? BootResolve(string stored) => QdSecretReferences.IsReference(stored) ? BootVault()?.Resolve(stored) : stored;

    /// <summary>The read-only copy of the vault <see cref="BootResolve"/> reads through; null for a shared store (it cannot be read this early) or a vault that did not open.</summary>
    internal QdSecrets? BootVault()
    {
        lock (this)
        {
            if (!_bootTried)
            {
                _bootTried = true;
                try
                {
                    var store = Options.Store ?? new JsonFileSecretStore(Options.File ?? (Environment.GetEnvironmentVariable("QD_SECRETS_FILE") is { Length: > 0 } env ? env : Path.Combine(DataDir, "secrets.json")), readOnly: true);
                    if (!store.Shared)
                    {
                        var boot = new QdSecrets(new QdSecretsOptions { Store = store, Keys = Keys, Logger = Logger });
                        boot.StartAsync().GetAwaiter().GetResult();
                        _boot = boot;
                    }
                }
                catch
                {
                    _boot = null;
                }
            }
            return _boot;
        }
    }

    /// <summary>The views plugins hold (listeners they asked for before the vault started are attached when it does).</summary>
    public System.Collections.Concurrent.ConcurrentBag<QdLazyPluginSecrets> Views { get; } = [];
}

/// <summary>What a plugin's boot-time settings read secret references with, before the vault started (<see cref="QdSecretsRuntime.BootResolve"/>); writing waits for the vault.</summary>
internal sealed class QdBootSecretResolver(QdSecretsRuntime runtime) : IQdConfigSecretResolver
{
    public string? Resolve(string stored, QdConfigSecretContext? setting = null) => runtime.BootResolve(stored);

    public Task<JsonNode?> StoreAsync(string provider, string section, string key, JsonNode? value) => Task.FromResult(value?.DeepClone());

    public string? Check(string name, QdConfigContext? context = null) => "the secrets vault is not started yet";
}

/// <summary>The vault of a plugin: scoped to it, and usable from the moment it registers (reads answer nothing until the vault started).</summary>
internal sealed class QdLazyPluginSecrets(Func<QdSecrets?> vault, string pluginId) : IQdSecrets
{
    private readonly object _gate = new();
    private readonly List<(Action<string, QdSecretChange> Listener, Disposable Handle)> _pending = [];

    private sealed class Disposable : IDisposable
    {
        public IDisposable? Inner;
        public bool Disposed;

        public void Dispose()
        {
            Disposed = true;
            Inner?.Dispose();
        }
    }

    private IQdSecrets? View => vault()?.Scoped(pluginId);

    private IQdSecrets Started => View ?? throw new InvalidOperationException("the secrets vault is not started yet");

    public Task<string?> GetAsync(string name, string? field = null) => Task.FromResult(Get(name, field));

    public string? Get(string name, string? field = null) => View?.Get(name, field);

    public Task<string?> ResolveAsync(string valueOrReference) => Task.FromResult(Resolve(valueOrReference));

    public string? Resolve(string valueOrReference) => View is { } v ? v.Resolve(valueOrReference) : QdSecretReferences.IsReference(valueOrReference) ? null : valueOrReference;

    public Task<QdSecretInfo?> DescribeAsync(string name) => View is { } v ? v.DescribeAsync(name) : Task.FromResult<QdSecretInfo?>(null);

    public Task<QdSecretPage> ListAsync(QdSecretFilter? filter = null) => View is { } v ? v.ListAsync(filter) : Task.FromResult(new QdSecretPage([], 0));

    public Task<QdSecretInfo> SetAsync(string name, string value, QdSecretSetOptions? options = null) => Started.SetAsync(name, value, options);

    public Task<QdSecretInfo> PutAsync(string name, QdSecretPut input) => Started.PutAsync(name, input);

    public Task<bool> DeleteAsync(string name) => Started.DeleteAsync(name);

    public Task<QdSecretVersionPage> VersionsAsync(string name, int? page = null, int? size = null) => Started.VersionsAsync(name, page, size);

    public Task<string> RevealVersionAsync(string name, long version, string? field = null) => Started.RevealVersionAsync(name, version, field);

    public Task<QdSecretInfo> RestoreAsync(string name, long version, QdSecretSetOptions? options = null) => Started.RestoreAsync(name, version, options);

    public Task DeleteVersionAsync(string name, long version) => Started.DeleteVersionAsync(name, version);

    public IDisposable OnChange(Action<string, QdSecretChange> listener)
    {
        lock (_gate)
        {
            var handle = new Disposable();
            if (View is { } v)
            {
                handle.Inner = v.OnChange(listener);
                return handle;
            }
            _pending.Add((listener, handle));
            return handle;
        }
    }

    /// <summary>Attaches what listeners asked for before the vault started.</summary>
    public void Attach()
    {
        lock (_gate)
        {
            if (View is not { } v) return;
            foreach (var (listener, handle) in _pending)
                if (!handle.Disposed) handle.Inner = v.OnChange(listener);
            _pending.Clear();
        }
    }
}

/// <summary>The default <see cref="IQdSecretUseCheck"/>: the rules of the vault, in the caller's own view.</summary>
internal sealed class QdVaultSecretUseCheck(Func<QdSecrets?> vault) : IQdSecretUseCheck
{
    public bool MayUse(Qodalis.Server.Security.QdPrincipal caller, string name)
    {
        var secrets = vault();
        if (secrets == null) return true;
        var baseName = name.Split('#')[0];
        // Judged by the rules whether or not the secret exists (the folders above a missing name speak for it), so no answer tells a missing name from a hidden one.
        // Only what is no vault path (an environment record never resolves; a host's own source) is decided by the reference alone
        if (baseName.Contains('@') || !QdSecretConstants.IsValidName(baseName)) return true;
        var person = new QdSecretPerson { UserId = caller.UserId, UserName = caller.UserName, Groups = caller.Groups, TokenId = caller.TokenId, Admin = caller.Can("secrets:admin") };
        return secrets.Permit(baseName, person, QdSecretRuleKinds.Use).Allowed;
    }
}

/// <summary>The default <see cref="IFlowSecretService"/>: the flows read <c>secrets.&lt;name&gt;</c> from the vault (a host or plugin that registered its own keeps it).</summary>
internal sealed class QdVaultFlowSecretService(Func<QdSecrets?> vault) : IFlowSecretService
{
    public string? Get(string name, FlowSecretReader? flow = null) =>
        vault()?.Use(flow?.Id is { Length: > 0 } id ? $"flow:{id}" : "flow").Resolve(QdSecretConstants.ReferencePrefix + name);
}

/// <summary>Starts the vault once the settings store settled: picks the store, loads the records, shares the service, listens for the other copies' changes.</summary>
internal sealed class QdSecretsStartup(QdSecretsRuntime runtime, QdPluginServices pluginServices, IServiceProvider services, Extensions.QdBuilder? builder = null) : IHostedService
{
    private IDisposable? _subscription;
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var logger = services.GetService<ILoggerFactory>();
        if (logger != null) runtime.Logger.Attach(logger);
        var registry = services.GetRequiredService<QdConfigRegistry>();
        try
        {
            runtime.Store.Inner = await ChooseStoreAsync(registry, cancellationToken);
            runtime.Usage.Load();
            await runtime.Vault.StartAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A settings store that cannot be reached is reported by the config entry of the health list; the vault stays down (503 not_ready) and the server starts all the same
            services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Secrets").LogError("The secrets vault could not start: {Error}", QdLogSafe.MessageWith(ex, runtime.Vault));
            return;
        }
        runtime.Ready = true;
        // Secret settings: stored providers keep them in the vault as references (those registered before the vault get the resolver now)
        registry.SetSecretResolver(new QdConfigSecretResolver(runtime.Vault));
        runtime.Vault.AddUsageProvider(name => QdSecretSettings.SettingsUsing(registry, name));
        runtime.Vault.AddRenameRewriter(QdSecretSettings.SettingsRenameRewriter(registry));
        pluginServices.Set(QdSecretConstants.ServiceId, runtime.Vault);
        foreach (var view in runtime.Views.ToArray()) view.Attach();
        var instance = services.GetService<QdServerInstance>()?.InstanceId;
        var bus = services.GetService<QdEventBus>()?.SystemView("core");
        StartExpiryCheck(bus);
        if (bus == null)
        {
            await StartMountsAsync(registry);
            return;
        }
        runtime.PublishHook = (name, change, kind) =>
        {
            var data = new Dictionary<string, object?> { ["name"] = name, ["change"] = change == QdSecretChange.Deleted ? "deleted" : "set" };
            if (kind != null) data["kind"] = kind;
            data["origin"] = instance;
            _ = PublishQuietly(bus, data);
        };
        _subscription = bus.Subscribe(QdSecretConstants.ChangedEvent, async (e, ct) =>
        {
            // another copy changed a secret: read the vault again (the event holds the name, never the value)
            if (e.Data.TryGetValue("origin", out var origin) && string.Equals(origin?.ToString(), instance, StringComparison.Ordinal)) return;
            try
            {
                // A mount was created, changed or removed by another copy: read the mounts again; else the vault
                if (e.Data.TryGetValue("kind", out var kind) && string.Equals(kind?.ToString(), "mount", StringComparison.Ordinal) && runtime.Mounts is { } mounts) await mounts.ReloadAsync();
                else await runtime.Vault.RefreshAsync();
            }
            catch (Exception ex) { services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Secrets").LogWarning("secrets: refresh failed: {Error}", QdLogSafe.MessageWith(ex, runtime.Vault)); }
        });
        await StartMountsAsync(registry);
    }

    /// <summary>External backends: mounts attach them to folders of the vault; what they hold is in memory only.</summary>
    private async Task StartMountsAsync(QdConfigRegistry registry)
    {
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Secrets") ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var shared = registry.HasDefaultStore && string.Equals(registry.DefaultStore.Source, "database", StringComparison.Ordinal);
        var store = runtime.Options.MountStore ?? (shared ? new ConfigStoreSecretMountStore(registry.DefaultStore) : new JsonFileSecretMountStore(Path.Combine(runtime.DataDir, "secret-mounts.json"), logger));
        var instance = services.GetService<QdServerInstance>()?.InstanceId;
        var bus = services.GetService<QdEventBus>()?.SystemView("core");
        var health = services.GetService<Qodalis.Server.Abstractions.Health.IQdServiceHealth>();
        var notifications = services.GetService<Qodalis.Server.Abstractions.Notifications.IQdNotifications>();
        var mounts = new QdSecretMounts(new QdSecretMountsOptions
        {
            Secrets = runtime.Vault,
            Store = store,
            Backends = () => builder?.SecretBackends ?? [],
            Logger = logger,
            Timeout = runtime.Options.MountTimeout ?? TimeSpan.FromSeconds(10),
            Publish = (id, change) =>
            {
                if (bus == null) return;
                var data = new Dictionary<string, object?> { ["name"] = id, ["change"] = change == "deleted" ? "deleted" : "set", ["kind"] = "mount", ["origin"] = instance };
                _ = PublishQuietly(bus, data);
            },
            OnState = (info, previous) =>
            {
                var healthId = $"secrets-mount:{info.Id}";
                var key = $"secret.mount:{info.Id}";
                try
                {
                    if (info.State is QdSecretMountStates.Ok or QdSecretMountStates.Pending)
                    {
                        health?.Unregister(healthId);
                        notifications?.Resolve(key);
                        return;
                    }
                    health?.Register(healthId, $"Secrets mount {info.Id}");
                    health?.ReportFailure(healthId, info.State == QdSecretMountStates.Stale
                        ? $"the backend cannot be reached: serving the last values read{(info.LastError != null ? $" ({info.LastError})" : "")}"
                        : info.LastError ?? "the backend cannot be reached");
                    if (previous == info.State || notifications == null) return;
                    var isError = info.State == QdSecretMountStates.Error;
                    notifications.Notify(new Qodalis.Server.Abstractions.Notifications.QdNotificationInput
                    {
                        Key = key, Kind = "secret", Severity = isError ? "error" : "warning",
                        Title = isError ? "A secrets mount cannot be read" : "A secrets mount cannot be reached",
                        Message = isError
                            ? $"The mount {info.Id} ({info.Path}) holds nothing: {info.LastError ?? "its backend did not answer"}."
                            : $"The mount {info.Id} ({info.Path}) serves the values it read last, until they are too old.",
                        Link = "/system/secrets", RequiredPermission = "secrets:admin",
                        Data = new JsonObject { ["mount"] = info.Id, ["state"] = info.State },
                    });
                }
                catch { /* the health list and the notifications are best effort here */ }
            },
        });
        runtime.Mounts = mounts;
        await mounts.StartAsync();
        builder?.SetSecretMounts(mounts, message => logger.LogWarning("{Text}", message));
        pluginServices.Set(QdSecretMountServices.Mounts, mounts);
    }

    /// <summary>The expiry check: at start, every hour and at once after a change of a secret (a notification and an event for each change of state, one health entry).</summary>
    private void StartExpiryCheck(Qodalis.Server.Abstractions.Events.IQdEventBus? bus)
    {
        var notifications = services.GetService<Qodalis.Server.Abstractions.Notifications.IQdNotifications>();
        if (notifications == null) return;
        var health = services.GetService<Qodalis.Server.Abstractions.Health.IQdServiceHealth>();
        var monitor = new QdSecretExpiryMonitor(new QdSecretExpiryMonitorOptions
        {
            Secrets = runtime.Vault,
            Notifications = notifications,
            Publish = e =>
            {
                if (bus == null) return;
                var data = new Dictionary<string, object?> { ["name"] = e.Name, ["status"] = e.Status, ["at"] = e.At };
                _ = PublishExpiring(bus, data);
            },
            // The entry exists only while a secret is expired or overdue
            HealthOk = () => { try { health?.Unregister(QdSecretExpiryMonitor.HealthId); } catch { /* the health list is best effort */ } },
            HealthFailing = message =>
            {
                if (health == null) return;
                try
                {
                    health.Register(QdSecretExpiryMonitor.HealthId, "Secrets");
                    health.ReportFailure(QdSecretExpiryMonitor.HealthId, message);
                }
                catch { /* the health list is best effort */ }
            },
        });
        runtime.Expiry = monitor;
        monitor.Start();
        var queued = 0;
        _change = runtime.Vault.OnChange((_, _) =>
        {
            if (Interlocked.Exchange(ref queued, 1) == 1) return;
            _ = Task.Run(() =>
            {
                Interlocked.Exchange(ref queued, 0);
                try { monitor.Check(); } catch { /* the next hour tries again */ }
            });
        });
    }

    private IDisposable? _change;

    private static async Task PublishExpiring(Qodalis.Server.Abstractions.Events.IQdEventBus bus, Dictionary<string, object?> data)
    {
        try { await bus.PublishAsync(QdSecretExpiryMonitor.EventType, data); }
        catch { /* a lost event is repeated by no one: the notification still holds the state */ }
    }

    private static async Task PublishQuietly(Qodalis.Server.Abstractions.Events.IQdEventBus bus, Dictionary<string, object?> data)
    {
        try { await bus.PublishAsync(QdSecretConstants.ChangedEvent, data); }
        catch { /* a lost event is repaired by the periodic refresh of a shared store */ }
    }

    private async Task<IQdSecretStore> ChooseStoreAsync(QdConfigRegistry registry, CancellationToken cancellationToken)
    {
        if (runtime.Options.Store != null)
        {
            runtime.Backend = "custom";
            return runtime.Options.Store;
        }
        if (registry.HasDefaultStore && string.Equals(registry.DefaultStore.Source, "database", StringComparison.Ordinal))
        {
            await registry.DefaultStore.ReadyAsync(cancellationToken);
            runtime.Backend = "settings-store";
            return new ConfigStoreSecretStore(registry.DefaultStore);
        }
        var file = runtime.Options.File
            ?? (Environment.GetEnvironmentVariable("QD_SECRETS_FILE") is { Length: > 0 } env ? env : Path.Combine(runtime.DataDir, "secrets.json"));
        runtime.Backend = "file";
        return new JsonFileSecretStore(file, services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Secrets"));
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _change?.Dispose();
        runtime.Expiry?.Stop();
        runtime.Mounts?.Stop();
        runtime.Vault.Stop();
        runtime.Usage.Stop();
        return Task.CompletedTask;
    }
}

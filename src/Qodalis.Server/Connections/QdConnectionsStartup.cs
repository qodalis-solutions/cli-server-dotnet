using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Config;
using Qodalis.Server.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Secrets;
using Qodalis.Server.Plugins;
using Qodalis.Server.Services;

namespace Qodalis.Server.Connections;

/// <summary>
/// Starts the connections service once the settings store settled and the vault started (secret fields are its managed secrets): picks the store, loads the records, shares the
/// service, applies what was registered before, listens for the other copies' changes.
/// </summary>
internal sealed class QdConnectionsStartup(QdBuilder builder, QdSecretsRuntime secrets, IServiceProvider services) : IHostedService
{
    private IDisposable? _subscription;
    private QdConnections? _connections;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var loggers = services.GetService<ILoggerFactory>();
        var logger = (ILogger?)loggers?.CreateLogger("Qodalis.Server.Connections") ?? new Qodalis.Server.Plugins.QdPluginLogger("Qodalis.Server.Connections");
        if (!secrets.Ready)
        {
            logger.LogError("The connections could not start: the secrets vault is not running");
            return;
        }
        var registry = services.GetRequiredService<QdConfigRegistry>();
        var options = builder.ConnectionsOptions;
        IQdConnectionStore store;
        try
        {
            if (options.Store != null) store = options.Store;
            else if (registry.HasDefaultStore && string.Equals(registry.DefaultStore.Source, "database", StringComparison.Ordinal))
            {
                await registry.DefaultStore.ReadyAsync(cancellationToken);
                store = new ConfigStoreConnectionStore(registry.DefaultStore);
            }
            else
            {
                var file = options.File ?? (Environment.GetEnvironmentVariable("QD_CONNECTIONS_FILE") is { Length: > 0 } env ? env.Trim() : Path.Combine(secrets.DataDir, "connections.json"));
                store = new JsonFileConnectionStore(file, logger);
            }
            var instance = services.GetService<QdServerInstance>()?.InstanceId;
            var bus = services.GetService<QdEventBus>()?.SystemView("core");
            var connections = new QdConnections(new QdConnectionsOptions
            {
                Store = store,
                Secrets = secrets.Vault,
                Logger = logger,
                DataDir = secrets.DataDir,
                TestTimeout = options.TestTimeout ?? TimeSpan.FromSeconds(10),
                Publish = bus == null ? null : (name, change) => _ = PublishQuietly(bus, new Dictionary<string, object?> { ["name"] = name, ["change"] = change, ["origin"] = instance }),
            });
            await connections.StartAsync();
            _connections = connections;
            if (bus != null)
                _subscription = bus.Subscribe(QdConnectionConstants.ChangedEvent, async (e, ct) =>
                {
                    // another copy changed a connection: read the records again (the event holds the name, never a value)
                    if (e.Data.TryGetValue("origin", out var origin) && string.Equals(origin?.ToString(), instance, StringComparison.Ordinal)) return;
                    try { await connections.RefreshAsync(); }
                    catch (Exception ex) { logger.LogWarning("connections: refresh failed: {Error}", QdLogSafe.MessageWith(ex, secrets.Vault)); }
                });
            builder.PluginServices.Set(QdConnectionConstants.ServiceId, connections);
            builder.ConnectionHook = new QdConnectionHook(connections);
            connections.AddUsageProvider(name => QdConnectionSettings.SettingsUsing(registry, connections, name));
            secrets.Vault.AddUsageProvider(name => connections.SecretUsage(name));
            secrets.Vault.AddRenameRewriter(renames => connections.RewriteSecretRefsAsync(renames));
            // The hooks of the plugins that list objects as connections (the databases plugin) may need the container: a mounted plugin builds its stores right after this
            builder.RuntimeServices ??= services;
            builder.SetConnections(connections);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A settings store that cannot be reached is reported by the config entry of the health list; the connections stay down and the server starts all the same
            logger.LogError("The connections could not start: {Error}", QdLogSafe.MessageWith(ex, secrets.Vault));
        }
    }

    private static async Task PublishQuietly(Qodalis.Server.Abstractions.Events.IQdEventBus bus, Dictionary<string, object?> data)
    {
        try { await bus.PublishAsync(QdConnectionConstants.ChangedEvent, data); }
        catch { /* a lost event is repaired by the periodic refresh of a shared store */ }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _connections?.Stop();
        return Task.CompletedTask;
    }
}

/// <summary>
/// Runs the per-plugin upgrade step (<see cref="QdConnectionUpgrade"/>) for every plugin that declares an old form to convert, after the settings providers attached their
/// stores and the connections service started. A plugin registers while the server is built and reads its settings then (before this service exists), so for that first run it
/// uses the old settings it finds under their old keys; this step turns them into a connection and a <c>connection</c> setting, and the next start reads those.
/// </summary>
internal sealed class QdConnectionsUpgradeStartup(QdBuilder builder, IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var connections = builder.Connections;
        if (connections == null) return;
        var vault = services.GetService<QdSecretsRuntime>() ?? builder.SecretsRuntime;
        // Driver plugins first (they register at their order): a driver's connection is what an EF store with an empty connection string of its dialect resolves to
        // Decided once for the whole server: before the feature (every plugin of this start keeps what it used) or fresh / a plugin installed later
        var existed = connections.DecideEra(builder.ServerPlugins.ServerExisted);
        var failed = false;
        foreach (var pending in builder.PendingUpgrades)
        {
            try
            {
                await pending.Provider.ReadyAsync();
                if (!await QdConnectionUpgrade.RunAsync(new QdUpgradeArgs
                {
                    PluginId = pending.PluginId, Provider = pending.Provider, Sections = pending.Provider.Definitions, CodeOptions = pending.CodeOptions,
                    Connections = connections, Secrets = vault?.Vault, DataDir = pending.DataDir, Logger = pending.Logger,
                    DriverConnection = id => services.GetService<QdConfigRegistry>()?.Find(id) is QdStoredConfigProvider driver ? driver.Text("connection") : null,
                    Existed = existed,
                    LegacySource = pending.Provider.LegacySource,
                    Sources = builder.PluginServices.Get<Qodalis.Server.DataSources.DataExplorerSourceManager>(Qodalis.Server.Abstractions.DataExplorer.DataExplorerSourceConstants.ServiceId),
                })) failed = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed = true;
                pending.Logger.LogWarning("connections: the settings of {Plugin} were not upgraded: {Error}", pending.PluginId, QdLogSafe.Message(ex));
            }
        }
        await SettleAsync(connections, failed);
    }

    /// <summary>
    /// After the upgrade of every plugin of this start: the connections the upgrade made give their kinds a default (none of them was promoted before, so no plugin that still waited for its
    /// upgrade could resolve to one). Not when an upgrade failed: that plugin has no explicit value yet, the next start tries again.
    /// </summary>
    private async Task SettleAsync(QdConnections connections, bool failed)
    {
        var logger = (ILogger?)services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Connections") ?? new Qodalis.Server.Plugins.QdPluginLogger("Qodalis.Server.Connections");
        if (failed)
        {
            logger.LogWarning("connections: an upgrade of plugin settings failed: no default connection is chosen until the next start succeeds");
            return;
        }
        try { await connections.SettleUpgradeAsync(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError("connections: choosing the default connections failed: {Error}", QdLogSafe.Message(ex)); }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

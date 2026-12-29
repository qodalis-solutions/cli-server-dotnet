using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Config;
using Qodalis.Cli.Events;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Connections;

/// <summary>
/// Starts the connections service once the settings store settled and the vault started (secret fields are its managed secrets): picks the store, loads the records, shares the
/// service, applies what was registered before, listens for the other copies' changes.
/// </summary>
internal sealed class CliConnectionsStartup(CliBuilder builder, CliSecretsRuntime secrets, IServiceProvider services) : IHostedService
{
    private IDisposable? _subscription;
    private CliConnections? _connections;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var loggers = services.GetService<ILoggerFactory>();
        var logger = (ILogger?)loggers?.CreateLogger("Qodalis.Cli.Connections") ?? new Qodalis.Cli.Plugins.CliPluginLogger("Qodalis.Cli.Connections");
        if (!secrets.Ready)
        {
            logger.LogError("The connections could not start: the secrets vault is not running");
            return;
        }
        var registry = services.GetRequiredService<CliConfigRegistry>();
        var options = builder.ConnectionsOptions;
        ICliConnectionStore store;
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
                var file = options.File ?? (Environment.GetEnvironmentVariable("QCLI_CONNECTIONS_FILE") is { Length: > 0 } env ? env.Trim() : Path.Combine(secrets.DataDir, "connections.json"));
                store = new JsonFileConnectionStore(file, logger);
            }
            var instance = services.GetService<CliServerInstance>()?.InstanceId;
            var bus = services.GetService<CliEventBus>()?.SystemView("core");
            var connections = new CliConnections(new CliConnectionsOptions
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
                _subscription = bus.Subscribe(CliConnectionConstants.ChangedEvent, async (e, ct) =>
                {
                    // another copy changed a connection: read the records again (the event holds the name, never a value)
                    if (e.Data.TryGetValue("origin", out var origin) && string.Equals(origin?.ToString(), instance, StringComparison.Ordinal)) return;
                    try { await connections.RefreshAsync(); }
                    catch (Exception ex) { logger.LogWarning("connections: refresh failed: {Error}", CliLogSafe.MessageWith(ex, secrets.Vault)); }
                });
            builder.PluginServices.Set(CliConnectionConstants.ServiceId, connections);
            builder.ConnectionHook = new CliConnectionHook(connections);
            connections.AddUsageProvider(name => CliConnectionSettings.SettingsUsing(registry, connections, name));
            secrets.Vault.AddUsageProvider(name => connections.SecretUsage(name));
            secrets.Vault.AddRenameRewriter(renames => connections.RewriteSecretRefsAsync(renames));
            builder.SetConnections(connections);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A settings store that cannot be reached is reported by the config entry of the health list; the connections stay down and the server starts all the same
            logger.LogError("The connections could not start: {Error}", CliLogSafe.MessageWith(ex, secrets.Vault));
        }
    }

    private static async Task PublishQuietly(Qodalis.Cli.Abstractions.Events.ICliEventBus bus, Dictionary<string, object?> data)
    {
        try { await bus.PublishAsync(CliConnectionConstants.ChangedEvent, data); }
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
/// Runs the per-plugin upgrade step (<see cref="CliConnectionUpgrade"/>) for every plugin that declares an old form to convert, after the settings providers attached their
/// stores and the connections service started. A plugin registers while the server is built and reads its settings then (before this service exists), so for that first run it
/// uses the old settings it finds under their old keys; this step turns them into a connection and a <c>connection</c> setting, and the next start reads those.
/// </summary>
internal sealed class CliConnectionsUpgradeStartup(CliBuilder builder, IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var connections = builder.Connections;
        if (connections == null) return;
        var vault = services.GetService<CliSecretsRuntime>() ?? builder.SecretsRuntime;
        // Driver plugins first (they register at their order): a driver's connection is what an EF store with an empty connection string of its dialect resolves to
        // Decided once for the whole server: before the feature (every plugin of this start keeps what it used) or fresh / a plugin installed later
        var existed = connections.DecideEra(builder.ServerPlugins.ServerExisted);
        var failed = false;
        foreach (var pending in builder.PendingUpgrades)
        {
            try
            {
                await pending.Provider.ReadyAsync();
                if (!await CliConnectionUpgrade.RunAsync(new CliUpgradeArgs
                {
                    PluginId = pending.PluginId, Provider = pending.Provider, Sections = pending.Provider.Definitions, CodeOptions = pending.CodeOptions,
                    Connections = connections, Secrets = vault?.Vault, DataDir = pending.DataDir, Logger = pending.Logger,
                    DriverConnection = id => services.GetService<CliConfigRegistry>()?.Find(id) is CliStoredConfigProvider driver ? driver.Text("connection") : null,
                    Existed = existed,
                    LegacySource = pending.Provider.LegacySource,
                    Sources = builder.PluginServices.Get<Qodalis.Cli.DataSources.DataExplorerSourceManager>(Qodalis.Cli.Abstractions.DataExplorer.DataExplorerSourceConstants.ServiceId),
                })) failed = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed = true;
                pending.Logger.LogWarning("connections: the settings of {Plugin} were not upgraded: {Error}", pending.PluginId, CliLogSafe.Message(ex));
            }
        }
        await SettleAsync(connections, failed);
    }

    /// <summary>
    /// After the upgrade of every plugin of this start: the connections the upgrade made give their kinds a default (none of them was promoted before, so no plugin that still waited for its
    /// upgrade could resolve to one). Not when an upgrade failed: that plugin has no explicit value yet, the next start tries again.
    /// </summary>
    private async Task SettleAsync(CliConnections connections, bool failed)
    {
        var logger = (ILogger?)services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Connections") ?? new Qodalis.Cli.Plugins.CliPluginLogger("Qodalis.Cli.Connections");
        if (failed)
        {
            logger.LogWarning("connections: an upgrade of plugin settings failed: no default connection is chosen until the next start succeeds");
            return;
        }
        try { await connections.SettleUpgradeAsync(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError("connections: choosing the default connections failed: {Error}", CliLogSafe.Message(ex)); }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

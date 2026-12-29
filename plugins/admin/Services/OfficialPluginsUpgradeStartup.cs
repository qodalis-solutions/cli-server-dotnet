using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Plugins;
using Qodalis.Server.Upgrade;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>
/// The first start after the upgrade from 3.0.0: the official server plugins installed at run time (<c>Qodalis.Cli.Plugin.&lt;X&gt;</c>) were taken out of the installed
/// list by <see cref="QdPluginUpgrade.Prepare"/>; each is installed again from the plugin store under its new package name (<c>Qodalis.Server.Plugin.&lt;X&gt;</c>, 3.1.0), its
/// settings kept (they are keyed by the plugin's id). A registry that cannot be reached leaves the list for the next start (one log line); a restart loads the
/// reinstalled plugins.
/// </summary>
public sealed class OfficialPluginsUpgradeStartup(QdServerPlugins plugins, IOfficialPluginInstaller? installer, IQdNotifications? notifications = null,
    ILogger<OfficialPluginsUpgradeStartup>? logger = null) : IHostedService
{
    private readonly CancellationTokenSource _stop = new();

    /// <summary>The reinstall in the background (completed at once when there is nothing to do).</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (installer is not { Enabled: true } || plugins.PendingUpgrades.Count == 0) return Task.CompletedTask;
        // In the background: a registry that is slow must not hold the server's start
        Completion = Task.Run(() => ReinstallAsync(_stop.Token));
        return Task.CompletedTask;
    }

    private async Task ReinstallAsync(CancellationToken ct)
    {
        var pending = plugins.PendingUpgrades.ToList();
        var done = new List<QdPendingPluginUpgrade>();
        foreach (var upgrade in pending)
        {
            try
            {
                var (package, version) = await installer!.InstallAsync(upgrade.Name, ct);
                logger?.LogInformation("[qd-upgrade] reinstalled the official plugin {Name} as {Package} {Version}; restart the server to load it", upgrade.Name, package, version);
                done.Add(upgrade);
                notifications?.Resolve(QdNotificationKeys.PluginFailedPrefix + upgrade.Name);
            }
            catch (ConsoleMarketplaceException ex) when (ex.Status == 409)
            {
                // Already installed under the new package: nothing left to do
                done.Add(upgrade);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning("[qd-upgrade] could not reinstall the official plugin {Name} as {Package}: {Error}. It is tried again at the next start", upgrade.Name, upgrade.NewPackage, ex.Message);
                notifications?.Notify(new QdNotificationInput
                {
                    Key = QdNotificationKeys.PluginFailedPrefix + upgrade.Name,
                    Kind = "plugin",
                    Severity = QdNotificationSeverities.Error,
                    Title = $"Plugin {upgrade.Name} was not reinstalled",
                    Message = $"{upgrade.OldPackage} is now {upgrade.NewPackage}: {ex.Message}. It is tried again at the next start.",
                    Link = $"/plugins/{Uri.EscapeDataString(upgrade.NewPackage)}",
                    RequiredPermission = Qodalis.Server.Security.QdRoutePolicy.AdminAccess,
                });
            }
        }
        try
        {
            QdPluginUpgrade.WritePending(plugins.Dir, QdPluginUpgrade.ReadPending(plugins.Dir).Where(p => !done.Any(d => d.Name == p.Name)).ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning("[qd-upgrade] could not update the pending list: {Error}", ex.Message);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stop.CancelAsync();
        await Task.WhenAny(Completion, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken));
    }
}

/// <summary>Installs an official plugin from the plugin store under its current package (the newest compatible version).</summary>
public interface IOfficialPluginInstaller
{
    /// <summary>False when the server marketplace is off.</summary>
    bool Enabled { get; }

    /// <summary>Installs the plugin <paramref name="name"/>; answers its package and version.</summary>
    Task<(string Package, string Version)> InstallAsync(string name, CancellationToken cancellationToken);
}

internal sealed class MarketplaceOfficialPluginInstaller(ServerPluginMarketplace marketplace) : IOfficialPluginInstaller
{
    public bool Enabled => marketplace.PluginsEnabled;

    public async Task<(string Package, string Version)> InstallAsync(string name, CancellationToken cancellationToken)
    {
        var installed = await marketplace.InstallPluginAsync(name, null, new ConsoleMarketplaceActor(null, "upgrade"), cancellationToken);
        return (installed.Package, installed.Version);
    }
}

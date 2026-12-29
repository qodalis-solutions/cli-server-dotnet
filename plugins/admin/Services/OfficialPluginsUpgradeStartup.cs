using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Plugins;
using Qodalis.Server.Upgrade;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>
/// The first start after the upgrade from 3.0.0: the official server plugins installed at run time (<c>Qodalis.Cli.Plugin.&lt;X&gt;</c>) were taken out of the installed
/// list by <see cref="QdPluginUpgrade.Prepare"/>; each is installed again from the plugin store under its new package name (<c>Qodalis.Server.Plugin.&lt;X&gt;</c>, 3.1.0), its
/// settings kept (they are keyed by the plugin's id). A registry that cannot be reached leaves the list for the next start (one log line); a restart loads the
/// reinstalled plugins.
/// </summary>
internal sealed class OfficialPluginsUpgradeStartup(QdServerPlugins plugins, ServerPluginMarketplace? marketplace, ILogger<OfficialPluginsUpgradeStartup>? logger = null) : IHostedService
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _work;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (marketplace is not { PluginsEnabled: true } || plugins.PendingUpgrades.Count == 0) return Task.CompletedTask;
        // In the background: a registry that is slow must not hold the server's start
        _work = Task.Run(() => ReinstallAsync(_stop.Token));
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
                var installed = await marketplace!.InstallPluginAsync(upgrade.Name, null, new ConsoleMarketplaceActor(null, "upgrade"), ct);
                logger?.LogInformation("[qd-upgrade] reinstalled the official plugin {Name} as {Package} {Version}; restart the server to load it", upgrade.Name, installed.Package, installed.Version);
                done.Add(upgrade);
            }
            catch (ConsoleMarketplaceException ex) when (ex.Status == 409)
            {
                // Already installed under the new package: nothing left to do
                done.Add(upgrade);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning("[qd-upgrade] could not reinstall the official plugin {Name} as {Package}: {Error}. It is tried again at the next start", upgrade.Name, upgrade.NewPackage, ex.Message);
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
        if (_work != null) await Task.WhenAny(_work, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken));
    }
}

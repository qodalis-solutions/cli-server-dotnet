using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Cli.Config;

namespace Qodalis.Cli.Plugin.Admin.Services;

/// <summary>
/// Loads the installed marketplace plugins when the server starts and registers the <c>console-plugins</c> config
/// provider (their settings, also found under the old id <c>dashboard-plugins</c>; its store: the host's store for either
/// id, else the default store), unless the marketplace is off or the host registered a provider with that id.
/// </summary>
internal sealed class ConsoleMarketplaceStartup(
    ConsoleMarketplace marketplace,
    CliConfigRegistry? registry,
    ServerPluginMarketplace? serverMarketplace = null,
    ILogger? logger = null,
    Qodalis.Cli.Abstractions.Events.ICliEventBus? bus = null,
    Qodalis.Cli.Config.CliConfigReloader? reloader = null) : IHostedService
{
    private IDisposable? _reload;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        marketplace.Load();
        // The Console plugins' settings saved on another copy are read again here (contract 35.2)
        if (bus != null && reloader != null && marketplace.Enabled)
            _reload = bus.Subscribe(Qodalis.Cli.Abstractions.Config.CliConfigConstants.ChangedEvent, reloader.Handler(ConfigReloadSource),
                new Qodalis.Cli.Abstractions.Events.CliEventSubscribeOptions { Title = Qodalis.Cli.Config.CliConfigReloader.Title, System = true });
        if (logger != null) marketplace.Config.Logger = logger;
        if (marketplace.Enabled && registry != null && !registry.Has(marketplace.Config.Id)
            && !marketplace.Config.Aliases.Any(registry.Has))
            registry.Add(marketplace.Config);
        WarnIfUnwritable();
        return Task.CompletedTask;
    }

    /// <summary>One WARNING when installing would fail: a plugins folder that cannot be created or written.</summary>
    private void WarnIfUnwritable()
    {
        var folders = new List<(string Dir, string Hint)>();
        if (marketplace.Enabled && marketplace.Install != "off") folders.Add((marketplace.Dir, marketplace.FolderHint));
        if (serverMarketplace is { PluginsEnabled: true } server && server.Install != "off") folders.Add((server.Dir, server.FolderHint));
        if (PluginsFolder.UnwritableWarning(folders) is { } warning)
            (logger ?? NullLogger.Instance).LogWarning("[qcli-admin] WARNING: {Warning}", warning);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _reload?.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>What the provider's <c>ReloadSource</c> says.</summary>
    private const string ConfigReloadSource = "admin";
}

/// <summary>
/// Serves the marketplace plugins' files at <c>/qcli/modules/&lt;id&gt;/</c> before the rest of the pipeline, to anyone
/// (the Console's <c>import()</c> sends no token), like the built-in Console modules.
/// </summary>
internal sealed class ConsoleMarketplaceAssets : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var cliRoutes = app.ApplicationServices.GetService<Qodalis.Cli.Security.CliServerOptions>()?.CliRoutes != false;
        var marketplace = app.ApplicationServices.GetService<ConsoleMarketplace>();
        if (cliRoutes && marketplace is { Enabled: true })
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (!await marketplace.TryServeAsync(context)) await nextMiddleware();
            });
        }
        next(app);
    };
}

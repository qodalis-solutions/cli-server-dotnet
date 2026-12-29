using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Config;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>
/// Loads the installed marketplace plugins when the server starts and registers the <c>console-plugins</c> config
/// provider (their settings; its store: the host's store for either
/// id, else the default store), unless the marketplace is off or the host registered a provider with that id.
/// </summary>
internal sealed class ConsoleMarketplaceStartup(
    ConsoleMarketplace marketplace,
    QdConfigRegistry? registry,
    ServerPluginMarketplace? serverMarketplace = null,
    ILogger? logger = null,
    Qodalis.Server.Abstractions.Events.IQdEventBus? bus = null,
    Qodalis.Server.Config.QdConfigReloader? reloader = null) : IHostedService
{
    private IDisposable? _reload;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        marketplace.Load();
        // The Console plugins' settings saved on another copy are read again here (contract 35.2)
        if (bus != null && reloader != null && marketplace.Enabled)
            _reload = bus.Subscribe(Qodalis.Server.Abstractions.Config.QdConfigConstants.ChangedEvent, reloader.Handler(ConfigReloadSource),
                new Qodalis.Server.Abstractions.Events.QdEventSubscribeOptions { Title = Qodalis.Server.Config.QdConfigReloader.Title, System = true });
        if (logger != null) marketplace.Config.Logger = logger;
        if (marketplace.Enabled && registry != null && !registry.Has(marketplace.Config.Id))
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
            (logger ?? NullLogger.Instance).LogWarning("[qd-admin] WARNING: {Warning}", warning);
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
/// Serves the marketplace plugins' files at <c>/qd/modules/&lt;id&gt;/</c> before the rest of the pipeline, to anyone
/// (the Console's <c>import()</c> sends no token), like the built-in Console modules.
/// </summary>
internal sealed class ConsoleMarketplaceAssets : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var qdRoutes = app.ApplicationServices.GetService<Qodalis.Server.Security.QdServerOptions>()?.QdRoutes != false;
        var marketplace = app.ApplicationServices.GetService<ConsoleMarketplace>();
        if (qdRoutes && marketplace is { Enabled: true })
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (!await marketplace.TryServeAsync(context)) await nextMiddleware();
            });
        }
        next(app);
    };
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Secrets;
using Qodalis.Server.Services;

namespace Qodalis.Server.DataSources;

/// <summary>
/// Creates the manager of the stored data explorer sources once the connections service runs and the settings store settled (before the per-plugin upgrade, which
/// stores the sources of the provider plugins' old settings through it) and shares it as <see cref="DataExplorerSourceConstants.ServiceId"/>.
/// </summary>
internal sealed class DataExplorerSourcesCreateStartup(QdBuilder builder, QdSecretsRuntime secrets, IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var logger = (ILogger?)services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.DataExplorer") ?? new Qodalis.Server.Plugins.QdPluginLogger("Qodalis.Server.DataExplorer");
        var connections = builder.Connections;
        if (connections == null) return;
        try
        {
            var registry = services.GetRequiredService<QdConfigRegistry>();
            var host = builder.DataExplorerSourcesOptions;
            IDataExplorerSourceStore store;
            if (host.Store != null) store = host.Store;
            else if (registry.HasDefaultStore && string.Equals(registry.DefaultStore.Source, "database", StringComparison.Ordinal))
            {
                await registry.DefaultStore.ReadyAsync(cancellationToken);
                store = new ConfigStoreDataExplorerSourceStore(registry.DefaultStore);
            }
            else store = new JsonFileDataExplorerSourceStore(host.File ?? Path.Combine(secrets.DataDir, "data-explorer", "sources.json"), logger);
            var manager = new DataExplorerSourceManager(new DataExplorerSourceManagerOptions
            {
                Registry = () => services.GetRequiredService<DataExplorerRegistry>(),
                Store = store,
                Connections = connections,
                Types = () => builder.DataExplorerSourceTypes,
                Policies = () => [.. services.GetServices<DataExplorerSourcePolicy>()],
                CancelRunning = source => services.GetService<IDataExplorerWorkbench>()?.Running.CancelSource(source),
                Logger = logger,
            }).Attach();
            builder.PluginServices.Set(DataExplorerSourceConstants.ServiceId, manager);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("The data explorer sources could not start: {Error}", QdLogSafe.Message(ex));
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        builder.PluginServices.Get<DataExplorerSourceManager>(DataExplorerSourceConstants.ServiceId)?.Stop();
        return Task.CompletedTask;
    }
}

/// <summary>Opens every stored source, once the upgrade step stored the ones the plugins' old settings became.</summary>
internal sealed class DataExplorerSourcesOpenStartup(QdBuilder builder, IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (builder.PluginServices.Get<DataExplorerSourceManager>(DataExplorerSourceConstants.ServiceId) is not { } manager) return;
        try
        {
            await manager.StartAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            (services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.DataExplorer"))?.LogError("The data explorer sources could not be opened: {Error}", QdLogSafe.Message(ex));
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

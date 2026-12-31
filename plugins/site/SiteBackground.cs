using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Jobs;

namespace Qodalis.Server.Plugin.Site;

/// <summary>The job <c>site-purge-submissions</c>: removes the form submissions older than the retention of their form.</summary>
internal sealed class SitePurgeJob(SiteService service) : IQdJob
{
    public async Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken)
    {
        var removed = await service.PurgeSubmissionsAsync(cancellationToken);
        context.Properties["removed"] = removed;
        if (removed == 0) context.Discard();
    }
}

/// <summary>
/// Starts the plugin's work: the other copies' <c>site:changed</c> events drop this copy's routing table, and the purge of old submissions runs as a job of the jobs plugin
/// when it is mounted, else on a timer every hour (a process that must not purge sets <see cref="SiteOptions.Background"/> to false).
/// </summary>
internal sealed class SiteBackground(SiteService service, SiteOptions options, IServiceProvider services, ILogger<SiteBackground> logger) : IHostedService
{
    private readonly CancellationTokenSource _stop = new();
    private IDisposable? _subscription;
    private IDisposable? _dataSubscription;
    private IDisposable? _fileUsage;
    private Task? _loop;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // A live site at the root wins over the Console redirect of "/" (the plugin service server.root), whatever order the plugins are mounted in
        services.GetService<Qodalis.Server.Plugins.QdPluginServices>()?.Get<Qodalis.Server.Plugins.QdServerRoot>(Qodalis.Server.Plugins.QdServerRoot.Name)?.AddOwner(async context =>
            SiteServing.PickSite(await service.RoutingTableAsync(context.RequestAborted), SiteServing.HostnameOf(await SiteServing.ResolveHostAsync(context)), "/") != null);
        // The root site's own 404 for what no route serves: the server runs its not-found owners after every route (the plugin service server.errorPages)
        services.GetService<Qodalis.Server.Plugins.QdPluginServices>()?.Get<Qodalis.Server.ErrorPages.QdErrorPages>(Qodalis.Server.ErrorPages.QdErrorPages.Name)?.AddNotFoundOwner(SiteServing.NotFoundOwner(service));
        // The files of Files the sites link to: the filesystem plugin asks this provider where a file is used and tells it when a file moves or changes
        _fileUsage = services.GetService<Qodalis.Server.Plugins.QdPluginServices>()?.Get<Qodalis.Server.Plugin.FileSystem.FileUsageRegistry>(Qodalis.Server.Plugin.FileSystem.FileUsageRegistry.ServiceName)
            ?.Register(new SiteFileUsage(service, logger));
        // The bundled themes are installed when missing or older (in the background; every theme read waits for it)
        _ = service.StartBundledThemesAsync();
        // Another copy of the server changed something: the routing table is read again
        _subscription = services.GetService<IQdEventBus>()?.Subscribe(SiteConstants.ChangedEvent, (_, _) =>
        {
            service.InvalidateRouting();
            return Task.CompletedTask;
        });
        // Rows of a source changed on this or another copy: the kept rows are dropped (all of them when the event names no source)
        _dataSubscription = services.GetService<IQdEventBus>()?.Subscribe(Qodalis.Server.Abstractions.Site.SiteDataConstants.DataChangedEvent, (e, _) =>
        {
            var source = e.Data.GetValueOrDefault("source") as string;
            var collection = e.Data.GetValueOrDefault("collection") as string;
            service.Data.Invalidate(string.IsNullOrEmpty(source) ? null : source, string.IsNullOrEmpty(source) ? null : collection);
            return Task.CompletedTask;
        });
        if (!options.Background) return Task.CompletedTask;
        // The trust the Plugin store gave is checked again at start and every 10 minutes (a copy that does not run the background work leaves it to the one that does)
        service.ThemeStore.Start(service.StartBundledThemesAsync());
        if (services.GetService<IQdJobRegistry>() is { } registry)
        {
            try
            {
                if (!registry.IsRegistered(SiteConstants.PurgeJobId))
                    registry.Register(new SitePurgeJob(service), new QdJobOptions
                    {
                        Id = SiteConstants.PurgeJobId, Name = "Site: purge old submissions", Description = "Removes the form submissions older than the retention of their form",
                        Group = "site", Tags = ["site"], Interval = TimeSpan.FromHours(1), MaxRetries = 0,
                    });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                logger.LogWarning("site: job {Id} was not registered: {Message}", SiteConstants.PurgeJobId, ex.Message);
            }
        }
        else
        {
            _loop = Task.Run(() => LoopAsync(_stop.Token));
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _dataSubscription?.Dispose();
        _fileUsage?.Dispose();
        service.ThemeStore.Stop();
        // the refusals counted in the last second are written (best effort)
        try { await service.FlushRefusalsAsync(); } catch (Exception) { }
        try
        {
            await _stop.CancelAsync();
            if (_loop != null) await _loop.WaitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await service.PurgeSubmissionsAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("site: purging submissions failed: {Message}", ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

/// <summary>
/// The site plugin's registration with the filesystem plugin (<c>filesystem.usage</c>, id <c>site</c>): where a file is linked by a site, and the hooks that keep a link at its file
/// (<c>OnMoved</c> patches the path, <c>OnChanged</c> refreshes the link; a removed file leaves the link, which then reads <c>missing</c>). A hook never throws: a failure is logged.
/// </summary>
internal sealed class SiteFileUsage(SiteService service, ILogger logger) : Qodalis.Server.Plugin.FileSystem.IFileUsageProvider
{
    public string Plugin => "site";

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<Qodalis.Server.Plugin.FileSystem.FileUsage>>> UsagesAsync(IReadOnlyList<string> paths, CancellationToken ct = default) =>
        await service.FileUsagesAsync([.. paths.Select(SiteService.NormalizeFilePath)]);

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<Qodalis.Server.Plugin.FileSystem.FileUsage>>?> UsagesUnderAsync(string folder, CancellationToken ct = default) =>
        await service.FileUsagesUnderAsync(SiteService.NormalizeFilePath(folder));

    public async Task OnMovedAsync(string from, string to, CancellationToken ct = default)
    {
        try { await service.FileMovedAsync(from, to); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning("site: following the move of {From} failed: {Message}", from, ex.Message); }
    }

    public Task OnRemovedAsync(string path, CancellationToken ct = default) => Task.CompletedTask;

    public async Task OnChangedAsync(string path, CancellationToken ct = default)
    {
        try { await service.FileChangedAsync(path); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning("site: refreshing the links of {Path} failed: {Message}", path, ex.Message); }
    }
}

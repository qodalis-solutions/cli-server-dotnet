using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Jobs;

namespace Qodalis.Cli.Plugin.Content;

/// <summary>The scheduled-publish job (<c>content-publish-scheduled</c>, every minute).</summary>
internal sealed class ContentPublishScheduledJob(ContentService service) : ICliJob
{
    public const string JobId = "content-publish-scheduled";

    public async Task ExecuteAsync(ICliJobExecutionContext context, CancellationToken cancellationToken)
    {
        var count = await service.PublishDueAsync(cancellationToken);
        context.Properties["published"] = count;
        if (count > 0) context.Logger.Info($"published {count} scheduled article(s)");
    }
}

/// <summary>A source's job (<c>content-import:&lt;sourceId&gt;</c>): returns <c>{ fetched, added, skipped }</c> as the run's properties.</summary>
internal sealed class ContentImportJob(ContentService service, ContentImporter importer, string sourceId) : ICliJob
{
    public static string JobId(string sourceId) => $"content-import:{sourceId}";

    public async Task ExecuteAsync(ICliJobExecutionContext context, CancellationToken cancellationToken)
    {
        var source = await service.Store.GetSourceAsync(sourceId, cancellationToken);
        if (source is not { Enabled: true })
        {
            context.Logger.Info($"source {sourceId} is {(source == null ? "gone" : "disabled")}: nothing to fetch");
            return;
        }
        var result = await importer.ImportAsync(source, cancellationToken);
        context.Properties["fetched"] = result.Fetched;
        context.Properties["added"] = result.Added;
        context.Properties["skipped"] = result.Skipped;
        context.Logger.Info($"fetched {result.Fetched}, added {result.Added}, skipped {result.Skipped}");
        if (result.Error != null) throw new InvalidOperationException(result.Error);
    }
}

/// <summary>
/// Starts the plugin's work: puts the code's sources in the store and schedules the publish job and a job per source on the
/// jobs plugin when it is mounted; without it a timer runs both (the fetch endpoint works either way).
/// </summary>
internal sealed class ContentBackground(ContentService service, ContentImporter importer, IServiceProvider services, ILogger<ContentBackground> logger)
    : IHostedService, IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await service.UpsertCodeSourcesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning("content: the sources of the code were not stored: {Message}", ex.Message);
        }
        // another process with the same store runs the jobs and the timer
        if (!service.Options.Background) return;
        var registry = services.GetService<ICliJobRegistry>();
        if (registry != null)
        {
            Register(registry, new ContentPublishScheduledJob(service), new CliJobOptions
            {
                Id = ContentPublishScheduledJob.JobId, Name = "Content: publish scheduled articles", Description = "Publishes the scheduled articles that are due",
                Group = "content", Tags = ["content"], Interval = service.Options.PublishPollInterval, MaxRetries = 0,
            });
            try
            {
                foreach (var source in await service.Store.ListSourcesAsync(cancellationToken)) await SourceChangedAsync(registry, source);
            }
            catch (Exception ex)
            {
                logger.LogWarning("content: the import jobs were not registered: {Message}", ex.Message);
            }
            service.SourceChanged += source => _ = SourceChangedAsync(registry, source);
            service.SourceDeleted += id => _ = SourceDeletedAsync(id);
        }
        else
        {
            _loop = Task.Run(() => LoopAsync(_stop.Token));
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _stop.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            return; // disposed before it was stopped (a host torn down twice)
        }
        if (_loop != null)
        {
            try
            {
                await _loop.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public void Dispose()
    {
        _stop.Dispose();
        importer.Dispose();
    }

    private void Register(ICliJobRegistry registry, ICliJob job, CliJobOptions options)
    {
        try
        {
            if (!registry.IsRegistered(options.Id!)) registry.Register(job, options);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            logger.LogWarning("content: job {Id} was not registered: {Message}", options.Id, ex.Message);
        }
    }

    private void RegisterSource(ICliJobRegistry registry, ContentSource source) =>
        Register(registry, new ContentImportJob(service, importer, source.Id), new CliJobOptions
        {
            Id = ContentImportJob.JobId(source.Id), Name = $"Content: import {source.Name}", Description = $"Fetches {source.FeedUrl}", Group = "content",
            Tags = ["content", "import"], Interval = TimeSpan.FromMinutes(source.IntervalMinutes), MaxRetries = 0, RunOnStart = service.Options.ImportOnStart,
        });

    private async Task SourceChangedAsync(ICliJobRegistry registry, ContentSource source)
    {
        try
        {
            var id = ContentImportJob.JobId(source.Id);
            var registered = registry.IsRegistered(id);
            if (!registered) RegisterSource(registry, source);
            using var scope = services.CreateScope();
            if (scope.ServiceProvider.GetService<ICliJobManager>() is not { } manager) return;
            if (registered)
                await manager.UpdateAsync(id, o =>
                {
                    o.Name = $"Content: import {source.Name}";
                    o.Description = $"Fetches {source.FeedUrl}";
                    o.Interval = TimeSpan.FromMinutes(source.IntervalMinutes);
                }, CancellationToken.None);
            // a disabled source is not scheduled; enabling it resumes the job
            var job = await manager.GetJobAsync(id, CancellationToken.None);
            if (!source.Enabled && job is { Status: not JobStatus.Paused and not JobStatus.Stopped }) await manager.PauseAsync(id, CancellationToken.None);
            else if (source.Enabled && job is { Status: JobStatus.Paused or JobStatus.Stopped }) await manager.ResumeAsync(id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning("content: the job of source {Id} was not updated: {Message}", source.Id, ex.Message);
        }
    }

    /// <summary>A deleted source's job is unregistered (its history stays); creating the source again registers it anew.</summary>
    private async Task SourceDeletedAsync(string sourceId)
    {
        try
        {
            services.GetService<ICliJobRegistry>()?.Unregister(ContentImportJob.JobId(sourceId));
            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            logger.LogWarning("content: the job of source {Id} was not stopped: {Message}", sourceId, ex.Message);
        }
    }

    /// <summary>The fallback without the jobs plugin: publishes what is due, imports the sources that are due.</summary>
    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(service.Options.PublishPollInterval);
        try
        {
            // the first run is one period after the start (an import at once would race whatever the host does right after starting),
            // unless ImportOnStart asks for it
            var first = service.Options.ImportOnStart;
            while (first || await timer.WaitForNextTickAsync(ct))
            {
                first = false;
                try
                {
                    await service.PublishDueAsync(ct);
                    foreach (var source in await service.Store.ListSourcesAsync(ct))
                    {
                        var due = source.LastFetchedAt == null || service.Now - source.LastFetchedAt >= TimeSpan.FromMinutes(source.IntervalMinutes);
                        if (source.Enabled && due) await importer.ImportAsync(source, ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("content: the background run failed: {Message}", ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Jobs;

namespace Qodalis.Server.Plugin.Messaging;

/// <summary>The daily cleanup of old messages (<c>messaging-cleanup</c>, on the jobs plugin when it is mounted).</summary>
internal sealed class MessagingCleanupJob(MessagingService service) : IQdJob
{
    public const string JobId = "messaging-cleanup";

    public async Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken)
    {
        var deleted = await service.CleanupAsync(cancellationToken);
        context.Properties["deleted"] = deleted;
        context.Logger.Info($"deleted {deleted} old message(s)");
    }
}

/// <summary>
/// Starts the plugin's work: the stored providers, then the delivery worker (a tick every <see cref="MessagingOptions.TickInterval"/>
/// and at once after a send) and the daily cleanup (a job when the jobs plugin is mounted, else a timer).
/// </summary>
internal sealed class MessagingBackground(MessagingService service, IServiceProvider services, ILogger<MessagingBackground> logger) : IHostedService, IDisposable
{
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private Task? _requeue;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        try
        {
            await service.StartAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning("messaging: the providers did not start: {Message}", ex.Message);
        }
        var registry = services.GetService<IQdJobRegistry>();
        var cleanupByJob = false;
        if (registry != null)
        {
            try
            {
                if (!registry.IsRegistered(MessagingCleanupJob.JobId))
                    registry.Register(new MessagingCleanupJob(service), new QdJobOptions
                    {
                        Id = MessagingCleanupJob.JobId, Name = "Messaging: clean up the log", Description = "Deletes delivered, sent and failed messages past the retention", Group = "messaging",
                        Tags = ["messaging"], Interval = TimeSpan.FromDays(1), MaxRetries = 0,
                    });
                cleanupByJob = true;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                logger.LogWarning("messaging: the cleanup job was not registered: {Message}", ex.Message);
            }
        }
        if (service.Options.TickInterval > TimeSpan.Zero || !cleanupByJob) _loop = Task.Run(() => LoopAsync(cleanupByJob, _stop.Token));
        // beside the delivery loop, so a long send never holds the requeue of expired leases back
        if (service.Options.TickInterval > TimeSpan.Zero) _requeue = Task.Run(() => RequeueLoopAsync(_stop.Token));
    }

    private async Task LoopAsync(bool cleanupByJob, CancellationToken ct)
    {
        var lastCleanup = service.Now;
        var tick = service.Options.TickInterval > TimeSpan.Zero ? service.Options.TickInterval : TimeSpan.FromMinutes(1);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (service.Options.TickInterval > TimeSpan.Zero) await service.TickAsync(ct);
                    if (!cleanupByJob && service.Now - lastCleanup >= TimeSpan.FromDays(1))
                    {
                        lastCleanup = service.Now;
                        await service.CleanupAsync(ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("messaging: the delivery tick failed: {Message}", ex.Message);
                }
                try
                {
                    // a send wakes the worker at once
                    await service.WaitForWakeAsync(tick, ct);
                }
                catch (TimeoutException)
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RequeueLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
                try
                {
                    await service.RequeueStuckAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("messaging: the requeue failed: {Message}", ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Stops claiming at once and lets the sends in flight finish (up to 30 s); it does not cancel them.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // The providers leave the health list with the plugin (contract 38)
        service.ClearHealth();
        // StopAsync after Dispose (a host stopped twice, or disposed first) is a stop that already happened
        try
        {
            if (_stop != null) await _stop.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
        }
        if (_loop != null)
        {
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
            }
        }
    }

    public void Dispose() => _stop?.Dispose();
}

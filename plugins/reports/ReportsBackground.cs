using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>
/// Starts the plugin's work: waits for the store, adds the reports other plugins ship, registers the schedule jobs, cleans up old runs
/// (at start and hourly) and reloads the schedules on <c>reports.schedules.changed</c> and every 5 minutes. With <c>Background = false</c> it
/// only prepares the store and the reports (an API process whose worker runs the schedules). With the jobs plugin it also keeps the workers' heartbeat
/// (a background process writes its row every minute; every process reads the others' every 30 seconds) and, in a background process, looks every
/// 5 seconds for the work other processes handed over (exports and run-now it can do; contract section 18).
/// </summary>
internal sealed class ReportsBackground(ReportsService service, IServiceProvider services, ReportsOptions options, ILogger<ReportsBackground> logger) : IHostedService, IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private IDisposable? _subscription;
    private Task? _loop;
    private Task? _workersLoop;
    private Task? _workLoop;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await service.Store.EnsureReadyAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError("reports: the store is not ready: {Message}: {Failure}", ex.Message, QdLogSafe.Failure(ex));
            return;
        }
        service.ResolveLinkSecret();
        service.AddContributedReports();
        // a fault in a definition source stops the start (its failOnError): the exception is not caught here
        await service.StartDefinitionSourcesAsync(cancellationToken);
        if (service.HasScheduler)
        {
            try
            {
                await service.HeartbeatAsync(cancellationToken);
                await service.LiveWorkerFormatsAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("reports: the workers' heartbeat failed: {Message}", ex.Message);
            }
            _workersLoop = Task.Run(() => WorkersLoopAsync(_stop.Token));
            if (service.IsWorker && options.WorkPollMilliseconds > 0) _workLoop = Task.Run(() => WorkLoopAsync(_stop.Token));
        }
        if (!options.Background) return;
        if (services.GetService<IQdEventBus>() is { } bus) _subscription = service.SubscribeSchedules(bus);
        _loop = Task.Run(() => LoopAsync(_stop.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var lastCleanup = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await service.SyncJobsAsync(ct);
                if (DateTimeOffset.UtcNow - lastCleanup >= TimeSpan.FromHours(1))
                {
                    lastCleanup = DateTimeOffset.UtcNow;
                    var removed = await service.CleanupAsync(ct);
                    if (removed > 0) logger.LogInformation("reports: removed {Count} old run(s)", removed);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning("reports: background work failed: {Message}", ex.Message);
            }
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task WorkersLoopAsync(CancellationToken ct)
    {
        var lastBeat = DateTimeOffset.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ReportsService.WorkersRefreshEvery, ct);
                await service.LiveWorkerFormatsAsync(ct);
                if (DateTimeOffset.UtcNow - lastBeat >= ReportsService.HeartbeatEvery - TimeSpan.FromSeconds(1))
                {
                    lastBeat = DateTimeOffset.UtcNow;
                    await service.HeartbeatAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning("reports: the workers' heartbeat failed: {Message}", ex.Message);
            }
        }
    }

    private async Task WorkLoopAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromMilliseconds(options.WorkPollMilliseconds);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, ct);
                await service.ProcessWorkAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning("reports: looking for handed-off work failed: {Message}", ex.Message);
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        _subscription?.Dispose();
        service.StopDefinitionSources();
        foreach (var loop in new[] { _loop, _workersLoop, _workLoop })
        {
            if (loop == null) continue;
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
        }
        await service.LeaveAsync();
    }

    public void Dispose() => _stop.Dispose();
}

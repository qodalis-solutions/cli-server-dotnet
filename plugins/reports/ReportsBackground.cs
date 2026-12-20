using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Plugin.Reports;

/// <summary>
/// Starts the plugin's work: waits for the store, adds the reports other plugins ship, registers the schedule jobs, cleans up old runs
/// (at start and hourly) and reloads the schedules on <c>reports.schedules.changed</c> and every 5 minutes. With <c>Background = false</c> it
/// only prepares the store and the reports (an API process whose worker runs the schedules).
/// </summary>
internal sealed class ReportsBackground(ReportsService service, IServiceProvider services, ReportsOptions options, ILogger<ReportsBackground> logger) : IHostedService, IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private IDisposable? _subscription;
    private Task? _loop;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await service.Store.EnsureReadyAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "reports: the store is not ready: {Message}", ex.Message);
            return;
        }
        service.AddContributedReports();
        // a fault in a definition source stops the start (its failOnError): the exception is not caught here
        await service.StartDefinitionSourcesAsync(cancellationToken);
        if (!options.Background) return;
        if (services.GetService<ICliEventBus>() is { } bus) _subscription = service.SubscribeSchedules(bus);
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
        if (_loop != null)
        {
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
        }
    }

    public void Dispose() => _stop.Dispose();
}

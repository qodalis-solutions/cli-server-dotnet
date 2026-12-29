using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Jobs;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>The daily prune of finished runs older than <c>runRetentionDays</c> as a job of the jobs plugin (<c>flows:prune-runs</c>).</summary>
internal sealed class FlowsPruneJob(FlowsService flows, FlowsServiceSettings settings) : IQdJob
{
    public async Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken)
    {
        var removed = await flows.PruneRunsAsync(FlowsService.SystemCaller, FlowsBackground.Retention(settings), cancellationToken);
        context.Properties["removed"] = removed;
        context.Logger.Info($"deleted {removed} old flow run(s)");
    }
}

/// <summary>
/// Starts the plugin's daily work: the prune of old runs, a job of the jobs plugin when it is mounted (<c>0 3 * * *</c>), else a timer. The
/// service does it as the system caller (and audits it).
/// </summary>
internal sealed class FlowsBackground(FlowsService flows, FlowsServiceSettings settings, IQdJobRegistry? jobs, TimeProvider time, ILogger? logger = null) : IHostedService
{
    public const string PruneJobId = "flows:prune-runs";

    private CancellationTokenSource? _stop;
    private Task? _loop;
    private bool _registered;

    public static TimeSpan Retention(FlowsServiceSettings settings) =>
        TimeSpan.FromDays(settings.RunRetentionDays is > 0 and var days ? days : FlowsServiceSettings.DefaultRunRetentionDays);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (jobs != null)
        {
            try
            {
                if (!jobs.IsRegistered(PruneJobId))
                    jobs.Register(new FlowsPruneJob(flows, settings), new QdJobOptions
                    {
                        Id = PruneJobId, Name = "Flows: prune runs", Description = "Deletes finished flow runs older than the retention", Group = "flows", Tags = ["flows"],
                        Schedule = "0 3 * * *", MaxRetries = 0, OverlapPolicy = JobOverlapPolicy.Skip, Enabled = true,
                    });
                _registered = true;
                return Task.CompletedTask;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                logger?.LogWarning("flows: the prune job was not registered: {Message}", ex.Message);
            }
        }
        _stop = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_stop.Token));
        return Task.CompletedTask;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromDays(1), time, ct);
                try
                {
                    await flows.PruneRunsAsync(FlowsService.SystemCaller, Retention(settings), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning("flows: pruning runs: {Message}", ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_registered)
        {
            try
            {
                jobs?.Unregister(PruneJobId);
            }
            catch (Exception ex)
            {
                logger?.LogWarning("flows: unregistering the prune job: {Message}", ex.Message);
            }
            _registered = false;
        }
        if (_stop == null) return;
        _stop.Cancel();
        try
        {
            if (_loop != null) await _loop.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        _stop.Dispose();
        _stop = null;
    }
}

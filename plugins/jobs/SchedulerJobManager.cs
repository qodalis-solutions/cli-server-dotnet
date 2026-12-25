using Qodalis.Cli.Abstractions.Jobs;

namespace Qodalis.Cli.Plugin.Jobs;

/// <summary>
/// The default <see cref="ICliJobManager"/>: the jobs registered with <c>AddJob</c>, run in this process by
/// <see cref="CliJobScheduler"/>, with their history in the <see cref="ICliJobStorageProvider"/>.
/// </summary>
public sealed class SchedulerJobManager : ICliJobManager
{
    private readonly ICliJobScheduler _scheduler;
    private readonly ICliJobStorageProvider _storage;

    /// <summary>
    /// Initializes a new instance of the <see cref="SchedulerJobManager"/> class.
    /// </summary>
    public SchedulerJobManager(ICliJobScheduler scheduler, ICliJobStorageProvider storage)
    {
        _scheduler = scheduler;
        _storage = storage;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<CliJobInfo>> GetJobsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CliJobInfo>>(_scheduler.Jobs.Values.Select(r => ToInfo(r, _scheduler.GetHistoryRetention(r))).ToList());

    /// <inheritdoc />
    public Task<CliJobInfo?> GetJobAsync(string jobId, CancellationToken cancellationToken) =>
        Task.FromResult(_scheduler.Jobs.TryGetValue(jobId, out var reg) ? ToInfo(reg, _scheduler.GetHistoryRetention(reg)) : null);

    /// <inheritdoc />
    public Task TriggerAsync(string jobId, CancellationToken cancellationToken) =>
        _scheduler.TriggerAsync(jobId, cancellationToken);

    /// <inheritdoc />
    public Task<CliJobTriggerOutcome> TriggerWithOutcomeAsync(string jobId, CancellationToken cancellationToken) =>
        _scheduler.TriggerWithOutcomeAsync(jobId, cancellationToken);

    /// <inheritdoc />
    public Task<CliJobTriggerOutcome> TriggerWithOutcomeAsync(string jobId, System.Text.Json.Nodes.JsonObject? paramValues, CancellationToken cancellationToken) =>
        _scheduler.TriggerWithOutcomeAsync(jobId, paramValues, cancellationToken);

    /// <inheritdoc />
    public Task PauseAsync(string jobId, CancellationToken cancellationToken) =>
        _scheduler.PauseAsync(jobId, cancellationToken);

    /// <inheritdoc />
    public Task ResumeAsync(string jobId, CancellationToken cancellationToken) =>
        _scheduler.ResumeAsync(jobId, cancellationToken);

    /// <inheritdoc />
    public Task StopAsync(string jobId, CancellationToken cancellationToken) =>
        _scheduler.StopJobAsync(jobId, cancellationToken);

    /// <inheritdoc />
    public Task CancelAsync(string jobId, CancellationToken cancellationToken) =>
        _scheduler.CancelCurrentAsync(jobId, cancellationToken);

    /// <inheritdoc />
    public Task UpdateAsync(string jobId, Action<CliJobOptions> update, CancellationToken cancellationToken) =>
        _scheduler.UpdateOptionsAsync(jobId, update, cancellationToken);

    /// <inheritdoc />
    public async Task<(IReadOnlyList<JobExecution> Items, int Total)> GetExecutionsAsync(
        string jobId, int limit, int offset, string? status, CancellationToken cancellationToken)
    {
        var (items, total) = await _storage.GetExecutionsAsync(jobId, limit, offset, status, cancellationToken);
        return (items, total);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Without job ids the query names this scheduler's jobs, so a store without its own query (the default merges
    /// the per-job listings) still answers.
    /// </remarks>
    public Task<(IReadOnlyList<JobExecution> Items, int Total)> QueryExecutionsAsync(
        JobExecutionQuery query, CancellationToken cancellationToken)
    {
        query.JobIds ??= [.. _scheduler.Jobs.Keys];
        return _storage.QueryExecutionsAsync(query, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<JobExecution?> GetExecutionAsync(string jobId, string executionId, CancellationToken cancellationToken)
    {
        var execution = await _storage.GetExecutionAsync(executionId, cancellationToken);
        return execution?.JobId == jobId ? execution : null;
    }

    /// <inheritdoc />
    public async Task DeleteExecutionAsync(string jobId, string executionId, CancellationToken cancellationToken)
    {
        if (!_scheduler.Jobs.ContainsKey(jobId)) throw new KeyNotFoundException($"Job '{jobId}' not found");
        var execution = await _storage.GetExecutionAsync(executionId, cancellationToken);
        if (execution?.JobId != jobId) throw new KeyNotFoundException($"Run '{executionId}' not found");
        if (execution.Status == JobExecutionStatus.Running) throw new InvalidOperationException("The run is still running");
        if (!await _storage.DeleteExecutionAsync(executionId, cancellationToken))
            throw new NotSupportedException("The job store does not delete runs");
    }

    internal static CliJobInfo ToInfo(JobRegistration r, CliJobHistoryRetentionInfo? historyRetention = null)
    {
        IReadOnlyList<string> running;
        bool queued;
        int active;
        lock (r.Gate)
        {
            running = [.. r.Runs.Where(run => run.ExecutionId != null).Select(run => run.ExecutionId!)];
            active = r.Runs.Count;
            queued = r.Pending;
        }

        return new()
        {
            Id = r.Id,
            Name = r.Options.Name ?? r.Id,
            Description = r.Options.Description,
            Group = r.Options.Group,
            Tags = [.. r.Options.Tags],
            Status = r.Status,
            Schedule = r.Options.Schedule,
            TimeZone = r.Options.Schedule != null ? r.Options.TimeZone : null,
            Interval = r.Options.Interval,
            MaxRetries = r.Options.MaxRetries,
            RetryDelay = r.Options.RetryDelay,
            RetryStrategy = r.Options.RetryStrategy,
            Timeout = r.Options.Timeout,
            OverlapPolicy = r.Options.OverlapPolicy,
            MaxConcurrentRuns = r.Options.MaxConcurrentRuns,
            CurrentExecutionId = running.Count == 0 ? null : running[^1],
            RunningExecutionIds = running,
            ActiveRuns = active,
            Queued = queued,
            NextRunAt = r.NextRunAt,
            LastRunAt = r.LastRunAt,
            LastRunStatus = r.LastRunStatus,
            LastRunDuration = r.LastRunDuration,
            HistoryRetention = historyRetention,
            Params = r.Job.Params?.DeepClone() as System.Text.Json.Nodes.JsonArray,
            Origin = r.Job is Definitions.RuntimeJob runtime ? runtime.Origin : Definitions.JobOrigins.Code,
            Kind = (r.Job as Definitions.RuntimeJob)?.Kind,
            DefinitionVersion = (r.Job as Definitions.RuntimeJob)?.DefinitionVersion,
        };
    }
}

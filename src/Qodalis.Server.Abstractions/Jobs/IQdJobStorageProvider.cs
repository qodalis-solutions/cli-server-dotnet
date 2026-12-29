namespace Qodalis.Server.Abstractions.Jobs;

/// <summary>
/// Provides persistent storage for job execution history and job state.
/// Implement this interface to use a database or other durable store instead of in-memory storage.
/// </summary>
public interface IQdJobStorageProvider
{
    /// <summary>
    /// Persists a job execution record (insert or update).
    /// </summary>
    /// <param name="execution">The execution record to save.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task SaveExecutionAsync(JobExecution execution, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves a paginated list of executions for a specific job. A store may leave the logs out (setting
    /// <see cref="JobExecution.LogCount"/>); <see cref="GetExecutionAsync"/> returns a run with its logs.
    /// </summary>
    /// <param name="jobId">The job identifier.</param>
    /// <param name="limit">Maximum number of records to return.</param>
    /// <param name="offset">Number of records to skip.</param>
    /// <param name="statusFilter">Optional status filter (e.g., "Running", "Failed").</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A tuple of the matching executions and the total count.</returns>
    Task<(List<JobExecution> Items, int Total)> GetExecutionsAsync(string jobId, int limit = 20, int offset = 0, string? statusFilter = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves the executions of several jobs (or of every job), newest first. The default merges
    /// <see cref="GetExecutionsAsync"/> per job and needs <see cref="JobExecutionQuery.JobIds"/>; override it to query
    /// the store once. Without job ids the default throws <see cref="NotSupportedException"/> (the store does not
    /// know the jobs); the scheduler's manager always names them.
    /// </summary>
    async Task<(IReadOnlyList<JobExecution> Items, int Total)> QueryExecutionsAsync(JobExecutionQuery query, CancellationToken cancellationToken = default)
    {
        if (query.JobIds == null)
            throw new NotSupportedException("Listing the executions of every job is not supported by this store");

        return await query.MergeAsync(query.JobIds, async (jobId, limit, status) =>
        {
            var (items, total) = await GetExecutionsAsync(jobId, limit, 0, status, cancellationToken);
            return (items, total);
        });
    }

    /// <summary>
    /// Per job and status, how many runs started at or after <paramref name="since"/> and when the newest one started
    /// ("last success per job", "runs in the last 24 hours") without loading the runs. Only the jobs of
    /// <paramref name="jobIds"/>, or every job when null. The default pages through <see cref="QueryExecutionsAsync"/>
    /// (without logs) and groups in memory; database stores override it with a <c>GROUP BY</c>.
    /// </summary>
    async Task<IReadOnlyList<JobExecutionSummary>> SummarizeExecutionsAsync(DateTime since,
        IReadOnlyCollection<string>? jobIds = null, CancellationToken cancellationToken = default)
    {
        const int pageSize = 500;
        var runs = new List<JobExecution>();
        for (var offset = 0; ; offset += pageSize)
        {
            var (items, total) = await QueryExecutionsAsync(new JobExecutionQuery
            {
                JobIds = jobIds,
                Since = JobExecutionQuery.AsUtc(since),
                Limit = pageSize,
                Offset = offset,
            }, cancellationToken);
            runs.AddRange(items);
            if (items.Count < pageSize || offset + items.Count >= total) break;
        }

        return JobExecutionSummary.Of(runs);
    }

    /// <summary>
    /// Deletes the executions (and their logs) that started before <paramref name="before"/>; returns how many. Run
    /// it on a schedule to keep the history bounded. The default keeps everything and returns 0.
    /// </summary>
    Task<int> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default) => Task.FromResult(0);

    /// <summary>
    /// Deletes the runs of job <paramref name="jobId"/> (and their logs) that break <paramref name="retention"/> at
    /// <paramref name="now"/>; returns how many. Running executions and the job's newest run are never deleted. The
    /// jobs plugin's <c>jobs:prune-history</c> job calls it for every job with limits. The default reads the job's
    /// runs a page at a time and deletes the expired ones with <see cref="DeleteExecutionAsync"/> (so a store that
    /// does not delete runs keeps them); override it with a set-based delete.
    /// </summary>
    async Task<int> PruneAsync(string jobId, JobHistoryRetention retention, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (!retention.HasLimits) return 0;

        const int pageSize = 500;
        var runs = new List<(string Id, JobExecutionStatus Status, DateTime StartedAt)>();
        for (var offset = 0; ; offset += pageSize)
        {
            var (items, _) = await GetExecutionsAsync(jobId, pageSize, offset, null, cancellationToken);
            runs.AddRange(items.Select(e => (e.Id, e.Status, e.StartedAt)));
            if (items.Count < pageSize) break;
        }

        var deleted = 0;
        foreach (var run in retention.SelectExpired(runs, r => r.Status, r => r.StartedAt, now).ToList())
        {
            if (await DeleteExecutionAsync(run.Id, cancellationToken)) deleted++;
        }
        return deleted;
    }

    /// <summary>
    /// The ids of the jobs that have executions in the store, so the history retention also prunes the runs of jobs
    /// that are no longer registered (with the global limits). The default knows none, so those runs are kept.
    /// </summary>
    Task<IReadOnlyList<string>> GetExecutionJobIdsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// Deletes an execution (a run the job discarded, see <see cref="IQdJobExecutionContext.Discard"/>); returns
    /// whether it was deleted. The default keeps every execution and returns <c>false</c>.
    /// </summary>
    Task<bool> DeleteExecutionAsync(string executionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Retrieves a single execution by its unique identifier, with its logs.
    /// </summary>
    /// <param name="executionId">The execution identifier.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The execution record, or <c>null</c> if not found.</returns>
    Task<JobExecution?> GetExecutionAsync(string executionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists the current state (active, paused, stopped) for a job.
    /// </summary>
    /// <param name="jobId">The job identifier.</param>
    /// <param name="state">The state to save.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task SaveJobStateAsync(string jobId, JobState state, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves the current state for a specific job.
    /// </summary>
    /// <param name="jobId">The job identifier.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The job state, or <c>null</c> if no state has been saved.</returns>
    Task<JobState?> GetJobStateAsync(string jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves the current state for all known jobs.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A dictionary mapping job identifiers to their current state.</returns>
    Task<Dictionary<string, JobState>> GetAllJobStatesAsync(CancellationToken cancellationToken = default);
}

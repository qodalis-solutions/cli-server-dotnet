namespace Qodalis.Server.Abstractions.Jobs;

/// <summary>
/// Which executions to list across jobs (<c>GET /api/v1/qd/jobs/executions</c>), newest first.
/// </summary>
public class JobExecutionQuery
{
    /// <summary>Only the executions of these jobs; null for every job.</summary>
    public IReadOnlyCollection<string>? JobIds { get; set; }

    /// <summary>Only executions with this status (e.g. <c>failed</c>), case-insensitive; null for any.</summary>
    public string? Status { get; set; }

    /// <summary>Only executions with one of these statuses (case-insensitive); null or empty for any. Combines with <see cref="Status"/>.</summary>
    /// <remarks>A custom storage implementing <c>QueryExecutionsAsync</c> must honour this, or paged <c>/jobs/executions</c> results and <c>byStatus</c> are unfiltered.</remarks>
    public IReadOnlyCollection<string>? Statuses { get; set; }

    /// <summary>Only executions started at or after this time (UTC; see <see cref="AsUtc"/>); null for any.</summary>
    public DateTime? Since { get; set; }

    /// <summary>Only executions started before this time (UTC; see <see cref="AsUtc"/>); null for any.</summary>
    /// <remarks>A custom storage implementing <c>QueryExecutionsAsync</c> must honour this, or paged <c>/jobs/executions</c> results and <c>byStatus</c> are unfiltered.</remarks>
    public DateTime? Until { get; set; }

    /// <summary>Maximum number of executions to return.</summary>
    public int Limit { get; set; } = 20;

    /// <summary>Number of executions to skip.</summary>
    public int Offset { get; set; }

    /// <summary>
    /// Load each execution's log entries. Lists leave them out by default (a database store then sets
    /// <see cref="JobExecution.LogCount"/> instead); a single run read with <c>GetExecutionAsync</c> always has them.
    /// </summary>
    public bool IncludeLogs { get; set; }

    /// <summary>
    /// Lists the executions of several jobs from a per-job listing: reads the first <c>Offset + Limit</c> of each job
    /// and merges them newest first. The default for stores and managers without a query of their own.
    /// </summary>
    public async Task<(IReadOnlyList<JobExecution> Items, int Total)> MergeAsync(
        IEnumerable<string> jobIds,
        Func<string, int, string?, Task<(IReadOnlyList<JobExecution> Items, int Total)>> listJob)
    {
        var all = new List<JobExecution>();
        var total = 0;
        foreach (var jobId in jobIds.Distinct())
        {
            var narrowed = Since != null || Until != null || Statuses is { Count: > 0 };
            var (items, count) = await listJob(jobId, narrowed ? int.MaxValue : Offset + Limit, Status);
            var matching = items.Where(e => (Since is not { } since || e.StartedAt >= AsUtc(since)) && (Until is not { } until || e.StartedAt < AsUtc(until))
                && (Statuses is not { Count: > 0 } || Statuses.Any(x => JobExecutionStatusNames.TryParse(x, out var st) && st == e.Status))).ToList();
            all.AddRange(matching);
            total += narrowed ? matching.Count : count;
        }

        return ([.. all.OrderByDescending(e => e.StartedAt).Skip(Offset).Take(Limit)], total);
    }

    /// <summary>
    /// A time as UTC: one without a kind (parsed without an offset, or read from a database) is taken as UTC, a
    /// local one is converted. Stores compare execution times, which are UTC, against it.
    /// </summary>
    public static DateTime AsUtc(DateTime time) => time.Kind switch
    {
        DateTimeKind.Utc => time,
        DateTimeKind.Local => time.ToUniversalTime(),
        _ => DateTime.SpecifyKind(time, DateTimeKind.Utc),
    };
}

using Qodalis.Server.Abstractions.Jobs;

namespace Qodalis.Server.Plugin.Jobs;

/// <summary>
/// The job filters of <c>GET /jobs/stats</c> and <c>GET /jobs/executions</c> (announced as <c>jobs.filters</c> in
/// <c>/capabilities</c>): <c>search</c> (a case-insensitive substring of the id, name, description group or a tag),
/// <c>status</c> (the job state the Console's status filter uses), <c>group</c> and every <c>tag</c>. They combine with AND
/// and with the <c>job</c> ids.
/// </summary>
internal sealed class QdJobFilter
{
    /// <summary>The job states of the Console's status filter (<c>all</c> is no filter).</summary>
    private static readonly string[] JobStates = ["all", "active", "running", "paused", "stopped", "failing"];

    public string? Search { get; init; }

    /// <summary>A job state; null for any.</summary>
    public string? Status { get; init; }

    public string? Group { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Whether any filter is set.</summary>
    public bool Any => !string.IsNullOrWhiteSpace(Search) || Status != null || !string.IsNullOrWhiteSpace(Group) || Tags.Count > 0;

    /// <summary>
    /// Whether <paramref name="status"/> is a job state (<c>active</c>, <c>paused</c>, <c>stopped</c>, <c>failing</c>,
    /// <c>scheduled</c>, <c>all</c>). On <c>/executions</c>, where <c>status</c> is the run's status, only these words
    /// (not <c>running</c>, which is also a run status) select jobs.
    /// </summary>
    public static bool IsExclusiveJobState(string? status) =>
        status?.Trim().ToLowerInvariant() is "all" or "active" or "paused" or "stopped" or "failing";

    /// <summary>Whether <paramref name="status"/> is one of the job states (<c>all</c>, <c>active</c>, <c>running</c>, <c>paused</c>, <c>stopped</c>, <c>failing</c>).</summary>
    public static bool IsJobState(string? status) => status != null && JobStates.Contains(status.Trim().ToLowerInvariant());

    /// <summary>The state a <c>status</c> parameter names: null for <c>all</c> or empty.</summary>
    public static string? NormalizeStatus(string? status)
    {
        var value = status?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(value) || value == "all" ? null : value;
    }

    public static QdJobFilter From(string? search, string? status, string? group, IReadOnlyList<string> tags) => new()
    {
        Search = string.IsNullOrWhiteSpace(search) ? null : search.Trim(),
        Status = NormalizeStatus(status),
        Group = string.IsNullOrWhiteSpace(group) ? null : group.Trim(),
        Tags = tags,
    };

    public bool Matches(QdJobInfo job)
    {
        if (Group != null && !string.Equals(job.Group, Group, StringComparison.OrdinalIgnoreCase)) return false;
        if (!QdJobTags.HasAll(job.Tags, [.. Tags])) return false;
        if (Search != null && !new[] { job.Id, job.Name, job.Description, job.Group }.Concat(job.Tags ?? [])
                .Any(v => v != null && v.Contains(Search, StringComparison.OrdinalIgnoreCase))) return false;
        return Status == null || MatchesStatus(job, Status);
    }

    private static bool MatchesStatus(QdJobInfo job, string status)
    {
        var state = job.Status.ToString().ToLowerInvariant();
        return status switch
        {
            "active" => state is "active" or "scheduled" or "running",
            "running" => state == "running" || job.CurrentExecutionId != null || job.RunningExecutionIds.Count > 0 || job.ActiveRuns > 0,
            "failing" => job.LastRunStatus != null && JobStatistics.Outcome(job.LastRunStatus) == "failed",
            _ => state == status,
        };
    }
}

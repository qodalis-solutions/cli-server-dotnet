namespace Qodalis.Cli.Abstractions.Jobs;

/// <summary>
/// What the jobs plugin announces in <c>GET /api/v1/qcli/capabilities</c> (<c>jobs.filters</c>): the filters
/// <c>GET /jobs/stats</c> and <c>GET /jobs/executions</c> apply on the server, so a client sends them instead of an id
/// list. Registered by the jobs plugin.
/// </summary>
/// <param name="Filters">The filter parameters: <c>search</c>, <c>status</c>, <c>tag</c>, <c>group</c>.</param>
public sealed record CliJobsCapabilities(IReadOnlyList<string> Filters)
{
    /// <summary>The filters of the jobs plugin.</summary>
    public static readonly CliJobsCapabilities Default = new(["search", "status", "tag", "group", "runStatus", "jobState"]);
}

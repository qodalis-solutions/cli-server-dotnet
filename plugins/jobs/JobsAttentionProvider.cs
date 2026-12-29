using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Abstractions.Insights;
using Qodalis.Server.Abstractions.Jobs;

namespace Qodalis.Server.Plugin.Jobs;

/// <summary>
/// "Needs attention" from the jobs: one warning per job with failed runs in the last 24 hours (the Console jobs
/// module's rule), worst first; count is the failed runs, path the job's Console page.
/// </summary>
internal sealed class JobsAttentionProvider(IServiceProvider services) : IQdAttentionProvider
{
    /// <summary>Jobs listed, as in the Console.</summary>
    internal const int MaxJobs = 5;

    /// <summary>Runs read at most (the newest), as the Node and Python servers: a large execution table is never loaded whole.</summary>
    internal const int MaxRuns = 5000;

    public string Source => "jobs";

    public async Task<IReadOnlyList<QdAttentionItem>> GetAsync(CancellationToken cancellationToken)
    {
        // The job manager may be scoped (SetJobManager<T>()): read it in a scope of its own
        await using var scope = services.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetService<IQdJobManager>();
        if (jobs == null) return [];

        var now = DateTime.UtcNow;
        var range = new TimeBuckets(now - TimeBuckets.DefaultSpan, now.AddSeconds(1), 1);
        List<JobExecution> runs;
        try
        {
            runs = await JobStatistics.CollectAsync(jobs, null, range, cancellationToken, MaxRuns);
        }
        catch (NotSupportedException)
        {
            return [];
        }

        var failing = runs
            .GroupBy(r => r.JobId)
            .Select(g => (JobId: g.Key, Total: g.Count(r => JobStatistics.Outcome(r) is "succeeded" or "failed"),
                Failed: g.Where(r => JobStatistics.Outcome(r) == "failed").ToList()))
            .Where(g => g.Failed.Count > 0)
            .OrderByDescending(g => (double)g.Failed.Count / Math.Max(1, g.Total))
            .ThenByDescending(g => g.Failed.Count)
            .Take(MaxJobs)
            .ToList();
        if (failing.Count == 0) return [];

        var names = (await jobs.GetJobsAsync(cancellationToken)).ToDictionary(j => j.Id, j => j.Name, StringComparer.Ordinal);
        return failing.Select(g => new QdAttentionItem
        {
            Id = $"jobs:{g.JobId}",
            Level = QdAttentionLevels.Warning,
            Title = names.TryGetValue(g.JobId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : g.JobId,
            Detail = $"{g.Failed.Count} failed {(g.Failed.Count == 1 ? "run" : "runs")} in the last 24 hours",
            Count = g.Failed.Count,
            Time = new DateTimeOffset(TimeBuckets.AsUtc(g.Failed.Max(r => r.StartedAt)), TimeSpan.Zero),
            Path = $"/jobs/{Uri.EscapeDataString(g.JobId)}",
            Source = Source,
        }).ToList();
    }
}

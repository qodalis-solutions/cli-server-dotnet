using Qodalis.Server.Abstractions.Jobs;

namespace Qodalis.Server.Plugin.Jobs;

/// <summary>
/// The system job <c>jobs:prune-history</c>: deletes the runs that break the history retention (global or per job).
/// Each run sets the property <c>deleted</c> to how many executions it deleted.
/// </summary>
internal sealed class PruneHistoryJob(QdJobScheduler scheduler) : IQdJob
{
    /// <summary>The job's id and name.</summary>
    public const string JobId = "jobs:prune-history";

    public async Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken)
    {
        var deleted = await scheduler.PruneHistoryAsync(cancellationToken);
        context.Properties["deleted"] = deleted;
        context.Logger.Info($"Deleted {deleted} execution(s)");
    }
}

using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Jobs;

namespace Qodalis.Server.Plugin.Jobs;

/// <summary>
/// Options of the jobs plugin as a whole (<see cref="QdBuilderJobExtensions.ConfigureJobs"/>, configuration section
/// <c>Jobs</c>).
/// </summary>
public class QdJobsOptions
{
    /// <summary>The configuration section the options are read from (<c>Jobs:History:MaxAge</c>, ...).</summary>
    public const string SectionName = "Jobs";

    /// <summary>
    /// History retention for every job, off by default (every run is kept). With a limit set here or on a job
    /// (<see cref="QdJobOptions.History"/>), the system job <c>jobs:prune-history</c> deletes the expired runs every
    /// <see cref="QdJobsHistoryOptions.PruneInterval"/>.
    /// </summary>
    public QdJobsHistoryOptions History { get; set; } = new();

    /// <summary>
    /// Keeps the <c>jobs</c> config provider's changes in this store (its own) instead of the server's default one; the
    /// host's store for the provider's id (<c>qd.SetConfigStore(store, "jobs")</c>) still wins. Set in code only.
    /// </summary>
    public IQdConfigStore? ConfigStore { get; set; }

    /// <summary>
    /// The server's data directory: the definitions of jobs defined at runtime are kept in <c>&lt;dataDir&gt;/jobs/definitions.json</c> (the plugin entry sets it). Without it, and without
    /// <c>AddEfCoreJobStorage</c>, they are kept in memory.
    /// </summary>
    public string? DataDir { get; set; }

    /// <summary>The hosts an HTTP job may call (entries may start with <c>*.</c>); empty: any public host. Read at every run.</summary>
    public Func<IReadOnlyList<string>>? HttpAllowedHosts { get; set; }

    /// <summary>What the HTTP kind sends through (tests reach a local server with it); default: the guarded client.</summary>
    public Qodalis.Server.Abstractions.Actions.HttpActionDeps? HttpAction { get; set; }

    /// <summary>How long the file sources wait after a change before reloading (default 500 ms).</summary>
    public TimeSpan? SourceDebounce { get; set; }
}

/// <summary>The global history retention (<see cref="QdJobsOptions.History"/>) and how often it is applied.</summary>
public class QdJobsHistoryOptions : JobHistoryRetention
{
    /// <summary>How often the <c>jobs:prune-history</c> job runs. Default 1 day.</summary>
    public TimeSpan PruneInterval { get; set; } = TimeSpan.FromDays(1);
}

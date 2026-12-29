using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;

namespace Qodalis.Server.Plugin.Jobs;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class JobsEvents
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(JobsEvents).Assembly.GetName().Name!;

    public static void Declare(QdEventCatalogBuilder e) => e
        .Add("job:started", "A job run started", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup","executionId":"e1"}"""))
        .Add("job:completed", "A job run completed", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup","executionId":"e1","duration":1520}"""))
        .Add("job:failed", "A job run failed", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup","executionId":"e1","error":"boom"}"""))
        .Add("job:cancelled", "A job run was cancelled", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup","executionId":"e1"}"""))
        .Add("job:timed_out", "A job run exceeded its time limit", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup","executionId":"e1"}"""))
        .Add("job:retrying", "A failed job run will be retried", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup","executionId":"e1","attempt":1,"maxRetries":3,"delayMs":1000}"""))
        .Add("job:paused", "A job was paused", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup","status":"paused"}"""))
        .Add("job:resumed", "A job was resumed", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup","status":"active"}"""))
        .Add("job:stopped", "A job was stopped", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup","status":"stopped"}"""))
        .Add("job:triggered", "A job was started by hand (API or MCP)", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup"}"""))
        .Add("job:updated", "A job's settings were changed", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup"}"""))
        .Add("job:runs-deleted", "One run or several runs of a job were deleted", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup","count":4}"""))
        .Add("job:unregistered", "A job was removed from the scheduler", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"cleanup"}"""))
        .Add("job:created", "A job was defined at runtime (the Console, API, terminal or an import)", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"def:prune-flow-runs","name":"prune-flow-runs","kind":"command"}"""))
        .Add("job:deleted", "A job defined at runtime was deleted", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:read"), schema: Schema, sample: Sample("""{"jobId":"def:prune-flow-runs","name":"prune-flow-runs"}"""))
        .Add("job:source-error", "A job definition source (job files) failed to load", "Jobs", audience: QdEventAudienceSpec.WithPermission("jobs:manage"), schema: Schema, sample: Sample("""{"source":"files","message":"Jobs: source files: a.job.yaml: line 3, column 1: ...","startup":false}"""));

    private static readonly JsonObject Schema = QdEventPolicy.Fields("jobId", "executionId", "duration", "error", "attempt", "maxRetries", "delayMs", "status", "count", "name", "kind", "version", "actor", "source", "message", "startup");

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}

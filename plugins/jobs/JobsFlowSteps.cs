using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Jobs;

namespace Qodalis.Server.Plugin.Jobs;

/// <summary>
/// The flow step <c>jobs.trigger</c>, shared with the flows plugin as an <see cref="IFlowStepProvider"/> (the jobs plugin does not reference flows): starts a job
/// now (by id or name), with the values of its parameters (<c>params</c>, checked against the job's own list; the defaults fill the rest), and answers the id of the
/// execution it started (<c>runId</c>; null, with <c>queued: true</c>, while the run is only queued). With <c>wait</c> the step ends when the run does (<c>status</c>) and
/// fails when the job fails or the step's time limit passes.
/// </summary>
public sealed class JobsFlowSteps(IQdJobScheduler scheduler, IQdJobStorageProvider storage, TimeProvider? time = null) : IFlowStepProvider
{
    // 10 s of looks at 25 ms: the step ends at once when the run is seen, so the limit only matters when the scheduler is slow to start it (a busy host)
    private const int Looks = 400;
    private const int DefaultWaitMs = 300_000;
    private static readonly TimeSpan WaitEvery = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan LookEvery = TimeSpan.FromMilliseconds(25);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string PluginId => "jobs";

    public IEnumerable<FlowStepType> Steps => [Trigger];

    private FlowStepType Trigger => new()
    {
        Type = "jobs.trigger",
        Title = "Trigger a job",
        Group = "Jobs",
        Icon = "⏱️",
        Description = "Starts a job of the jobs plugin now. With \"Wait for the run\" the step ends when the job run does and fails when the job fails.",
        Ports = ["out"],
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                // `format: job`: the Console offers the server's jobs (GET /api/v1/qd/jobs, ids and names), so jobs added at runtime are listed too
                ["job"] = new JsonObject { ["type"] = "string", ["title"] = "Job", ["description"] = "The job to start (its id or name)", ["format"] = "job", ["choices"] = Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("jobs") },
                ["params"] = new JsonObject { ["type"] = "object", ["title"] = "Parameters", ["description"] = "The values of the job's parameters (templates are rendered); the defaults fill the rest" },
                ["wait"] = new JsonObject { ["type"] = "boolean", ["title"] = "Wait for the run", ["description"] = "End when the job run has finished; fail when it fails", ["default"] = false },
            },
            ["required"] = new JsonArray("job"),
        },
        OutputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["runId"] = new JsonObject { ["type"] = "string" }, ["status"] = new JsonObject { ["type"] = "string" } } },
        RequiredPermissions = [Qodalis.Server.Security.QdRoutePolicy.JobsManage],
        Execute = ExecuteAsync,
    };

    private async Task<HashSet<string>> ExecutionIdsAsync(string jobId, CancellationToken ct) =>
        [.. (await storage.QueryExecutionsAsync(new JobExecutionQuery { JobIds = [jobId], Limit = 5 }, ct)).Items.Select(e => e.Id)];

    private async Task<FlowStepResult> ExecuteAsync(FlowStepContext ctx, CancellationToken ct)
    {
        var wanted = ctx.Config["job"] switch
        {
            null => "",
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            var other => other.ToJsonString(),
        };
        var wait = ctx.Config["wait"] is JsonValue w && w.TryGetValue<bool>(out var on) && on;
        var job = scheduler.Jobs.TryGetValue(wanted, out var byId) ? byId : scheduler.Jobs.Values.FirstOrDefault(j => j.Options.Name == wanted);
        if (job == null) throw new FlowStepException("config_error", $"unknown job: {wanted}");
        var known = await ExecutionIdsAsync(job.Id, ct);
        bool queued;
        try
        {
            queued = await scheduler.TriggerWithOutcomeAsync(job.Id, ctx.Config["params"] as JsonObject, ct) == QdJobTriggerOutcome.Queued;
        }
        catch (Qodalis.Server.Parameters.ParameterValuesException ex)
        {
            throw new FlowStepException("config_error", ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new FlowStepException("step_error", ex.Message);
        }
        if (queued && !wait) return FlowStepResult.Next("out", new JsonObject { ["runId"] = null, ["queued"] = true });

        // The step's own time limit (a waiting step gives the run the node's timeout, else five minutes), on the injected clock
        using var limit = new CancellationTokenSource(wait ? TimeSpan.FromMilliseconds(ctx.TimeoutMs ?? DefaultWaitMs) : TimeSpan.FromMilliseconds(Looks * LookEvery.TotalMilliseconds), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);

        // The execution is saved as the run starts (a queued one when the one before it ends): look for the one that is new
        string? runId = null;
        try
        {
            while (runId == null)
            {
                if (!queued && job.CurrentExecutionId is { } current && !known.Contains(current)) runId = current;
                else runId = (await storage.QueryExecutionsAsync(new JobExecutionQuery { JobIds = [job.Id], Limit = 5 }, linked.Token)).Items.FirstOrDefault(e => !known.Contains(e.Id))?.Id;
                if (runId == null) await Task.Delay(LookEvery, _time, linked.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // the look ran out of time
        }
        if (!wait) return FlowStepResult.Next("out", new JsonObject { ["runId"] = runId });
        if (runId == null) throw new FlowStepException("step_error", $"the run of {job.Options.Name} did not start in time");

        try
        {
            while (true)
            {
                var run = (await storage.QueryExecutionsAsync(new JobExecutionQuery { JobIds = [job.Id], Limit = 20 }, linked.Token)).Items.FirstOrDefault(e => e.Id == runId);
                if (run != null && run.Status != JobExecutionStatus.Running)
                {
                    var status = run.Status.ToWire();
                    if (run.Status == JobExecutionStatus.Completed) return FlowStepResult.Next("out", new JsonObject { ["runId"] = runId, ["status"] = status });
                    throw new FlowStepException("step_error", $"the job {job.Options.Name} {status}{(string.IsNullOrEmpty(run.Error) ? "" : $": {run.Error}")}", new JsonObject { ["runId"] = runId, ["status"] = status });
                }
                await Task.Delay(WaitEvery, _time, linked.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new FlowStepException("step_error", $"the run of {job.Options.Name} did not finish in time", new JsonObject { ["runId"] = runId });
        }
    }
}

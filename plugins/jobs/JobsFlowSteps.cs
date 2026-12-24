using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Abstractions.Jobs;

namespace Qodalis.Cli.Plugin.Jobs;

/// <summary>
/// The flow step <c>jobs.trigger</c>, shared with the flows plugin as an <see cref="IFlowStepProvider"/> (the jobs plugin does not reference flows): starts a job
/// now (by id or name) and answers the id of the execution it started (<c>runId</c>; null, with <c>queued: true</c>, while the run is only queued).
/// </summary>
public sealed class JobsFlowSteps(ICliJobScheduler scheduler, ICliJobStorageProvider storage, TimeProvider? time = null) : IFlowStepProvider
{
    private const int Looks = 40;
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
        Description = "Starts a job of the jobs plugin now",
        Ports = ["out"],
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                // `format: job`: the Console offers the server's jobs (GET /api/v1/qcli/jobs, ids and names), so jobs added at runtime are listed too
                ["job"] = new JsonObject { ["type"] = "string", ["title"] = "Job", ["description"] = "The job to start (its id or name)", ["format"] = "job" },
            },
            ["required"] = new JsonArray("job"),
        },
        OutputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["runId"] = new JsonObject { ["type"] = "string" } } },
        RequiredPermissions = [Qodalis.Cli.Security.CliRoutePolicy.JobsManage],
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
        var job = scheduler.Jobs.TryGetValue(wanted, out var byId) ? byId : scheduler.Jobs.Values.FirstOrDefault(j => j.Options.Name == wanted);
        if (job == null) throw new FlowStepException("config_error", $"unknown job: {wanted}");
        var known = await ExecutionIdsAsync(job.Id, ct);
        bool queued;
        try
        {
            queued = await scheduler.TriggerWithOutcomeAsync(job.Id, ct) == CliJobTriggerOutcome.Queued;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new FlowStepException("step_error", ex.Message);
        }
        if (queued) return FlowStepResult.Next("out", new JsonObject { ["runId"] = null, ["queued"] = true });

        // The execution is saved as the run starts: look for the one that is new
        string? runId = null;
        for (var look = 0; look < Looks && runId == null; look++)
        {
            if (job.CurrentExecutionId is { } current && !known.Contains(current)) runId = current;
            else runId = (await storage.QueryExecutionsAsync(new JobExecutionQuery { JobIds = [job.Id], Limit = 5 }, ct)).Items.FirstOrDefault(e => !known.Contains(e.Id))?.Id;
            if (runId == null) await Task.Delay(LookEvery, _time, ct);
        }
        return FlowStepResult.Next("out", new JsonObject { ["runId"] = runId });
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Mcp;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Jobs;

/// <summary>
/// MCP tools of the jobs plugin: <c>jobs_list</c>, <c>jobs_get</c>, <c>jobs_history</c> (<c>jobs:read</c>) and
/// <c>jobs_trigger</c>, <c>jobs_pause</c>, <c>jobs_resume</c>, <c>jobs_stop</c>, <c>jobs_cancel</c>, <c>jobs_delete_runs</c>
/// (<c>jobs:manage</c>).
/// They use the same <see cref="IQdJobManager"/> as <c>/api/v1/qd/jobs</c>.
/// </summary>
public sealed class JobsMcpToolProvider : IMcpToolProvider
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IServiceScopeFactory _scopes;

    public JobsMcpToolProvider(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    public string? Feature => "jobs";

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        var id = new JsonObject { ["id"] = McpSchema.Property("string", "Job id or unique job name (see jobs_list)") };
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "jobs_list",
                Description = "List the scheduled jobs with their status and last run, optionally only those with every given tag",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["tags"] = McpSchema.Property("array", "Only jobs that have every one of these tags (ignoring case)"),
                }),
                RequiredPermissions = [QdRoutePolicy.JobsRead],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Scoped((jobs, args, ct) => ListAsync(jobs, args, ct)),
            },
            new()
            {
                Name = "jobs_get",
                Description = "Show a job's configuration and status",
                InputSchema = McpSchema.Object((JsonObject)id.DeepClone(), "id"),
                RequiredPermissions = [QdRoutePolicy.JobsRead],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Scoped((jobs, args, ct) => GetAsync(jobs, McpSchema.GetString(args, "id")!, ct)),
            },
            new()
            {
                Name = "jobs_history",
                Description = "Recent runs, newest first: of one job, or of every job when none is given; status filters them (for example failed)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["id"] = McpSchema.Property("string", "Job id or unique job name; leave it out for the runs of every job"),
                    ["status"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. RunStatuses.Select(x => (JsonNode)x)]), ["description"] = "Only runs with this status (for example failed)" },
                    ["limit"] = McpSchema.Property("integer", "Maximum number of executions (at most 100)", 20),
                }),
                RequiredPermissions = [QdRoutePolicy.JobsRead],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Scoped(HistoryAsync),
            },
            new()
            {
                Name = "jobs_trigger",
                Description = "Run a job now (queued when every slot is taken and the overlap policy is queue); params gives the values of its parameters (the defaults fill the rest)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["id"] = McpSchema.Property("string", "Job id or unique job name (see jobs_list)"),
                    ["params"] = McpSchema.Property("object", "The values of the job's parameters (defaults fill the rest)"),
                }, "id"),
                RequiredPermissions = [QdRoutePolicy.JobsManage],
                CallAsync = Scoped(TriggerAsync),
            },
            Action("jobs_pause", "Pause a job's schedule", "Job paused", (jobs, jid, ct) => jobs.PauseAsync(jid, ct)),
            Action("jobs_resume", "Resume a paused job", "Job resumed", (jobs, jid, ct) => jobs.ResumeAsync(jid, ct)),
            Action("jobs_stop", "Stop a job (cancels a running execution and disables its schedule)", "Job stopped",
                (jobs, jid, ct) => jobs.StopAsync(jid, ct), McpToolAnnotations.Destructive),
            Action("jobs_cancel", "Cancel a job's running execution", "Execution cancelled",
                (jobs, jid, ct) => jobs.CancelAsync(jid, ct), McpToolAnnotations.Destructive),
            new()
            {
                Name = "jobs_delete_runs",
                Description = "Delete a job's finished runs and their logs: one run (executionId), the runs with a status (e.g. failed), or all of them",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["id"] = McpSchema.Property("string", "Job id or unique job name (see jobs_list)"),
                    ["executionId"] = McpSchema.Property("string", "Delete only this run (see jobs_history)"),
                    ["status"] = McpSchema.Property("string", "Delete only the runs with this status: completed, failed, cancelled or timed_out"),
                }, "id"),
                RequiredPermissions = [QdRoutePolicy.JobsManage],
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = Scoped(DeleteRunsAsync),
            },
        ];
        return Task.FromResult(tools);
    }

    private McpToolDefinition Action(string name, string description, string done,
        Func<IQdJobManager, string, CancellationToken, Task> run, McpToolAnnotations? annotations = null,
        Func<JobEvents, string, Task>? published = null) =>
        Action(name, description, async (jobs, jid, ct) =>
        {
            await run(jobs, jid, ct);
            return done;
        }, annotations, published);

    /// <summary>A job action whose answer (<c>"{answer}: {jobId}"</c>) comes from the action.</summary>
    private McpToolDefinition Action(string name, string description,
        Func<IQdJobManager, string, CancellationToken, Task<string>> run, McpToolAnnotations? annotations = null,
        Func<JobEvents, string, Task>? published = null) => new()
    {
        Name = name,
        Description = description,
        InputSchema = McpSchema.Object(new JsonObject { ["id"] = McpSchema.Property("string", "Job id or unique job name (see jobs_list)") }, "id"),
        RequiredPermissions = [QdRoutePolicy.JobsManage],
        Annotations = annotations,
        CallAsync = Scoped(async (jobs, events, args, ct) =>
        {
            var (jobId, error) = await ResolveAsync(jobs, McpSchema.GetString(args, "id")!, ct);
            if (error != null) return error;
            try
            {
                var done = await run(jobs, jobId!, ct);
                if (published != null) await published(events, jobId!);
                return McpToolResult.Ok($"{done}: {jobId}");
            }
            catch (KeyNotFoundException)
            {
                return McpToolResult.Error($"Job not found: {jobId}");
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
            {
                return McpToolResult.Error(ex.Message);
            }
        }),
    };

    private static async Task<McpToolResult> TriggerAsync(IQdJobManager jobs, JobEvents events, JsonObject args, CancellationToken ct)
    {
        var (jobId, error) = await ResolveAsync(jobs, McpSchema.GetString(args, "id")!, ct);
        if (error != null) return error;
        if (args["params"] != null && args["params"] is not JsonObject) return McpToolResult.Error("params must be an object");
        try
        {
            var outcome = await jobs.TriggerWithOutcomeAsync(jobId!, args["params"] as JsonObject, ct);
            await events.TriggeredAsync(jobId!);
            return McpToolResult.Ok($"{(outcome == QdJobTriggerOutcome.Queued ? "Job queued" : "Job triggered")}: {jobId}");
        }
        catch (KeyNotFoundException)
        {
            return McpToolResult.Error($"Job not found: {jobId}");
        }
        catch (Qodalis.Server.Parameters.ParameterValuesException ex)
        {
            return McpToolResult.Error(ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return McpToolResult.Error(ex.Message);
        }
    }

    private static async Task<McpToolResult> DeleteRunsAsync(IQdJobManager jobs, JobEvents events, JsonObject args,
        CancellationToken ct)
    {
        var (jobId, error) = await ResolveAsync(jobs, McpSchema.GetString(args, "id")!, ct);
        if (error != null) return error;
        var executionId = McpSchema.GetString(args, "executionId");
        try
        {
            if (!string.IsNullOrEmpty(executionId))
            {
                await jobs.DeleteExecutionAsync(jobId!, executionId, ct);
                await events.RunDeletedAsync(jobId!, executionId);
                return McpToolResult.Ok($"Run deleted: {executionId}");
            }
            var status = McpSchema.GetString(args, "status");
            if (!string.IsNullOrWhiteSpace(status) && !JobExecutionStatusNames.TryParse(status, out _))
                return McpToolResult.Error($"status must be one of: {string.Join(", ", Enum.GetNames<JobExecutionStatus>().Select(n => Enum.Parse<JobExecutionStatus>(n).ToWire()))}");
            var deleted = await jobs.DeleteExecutionsAsync(jobId!, string.IsNullOrWhiteSpace(status) ? null : status, ct);
            await events.RunsDeletedAsync(jobId!, deleted);
            return McpToolResult.Ok($"Deleted {deleted} run(s) of {jobId}");
        }
        catch (KeyNotFoundException)
        {
            return McpToolResult.Error(string.IsNullOrEmpty(executionId) ? $"Job not found: {jobId}" : $"Run not found: {executionId}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return McpToolResult.Error(ex.Message);
        }
    }

    /// <summary>Runs a tool call with the job manager of a new scope (the manager may be scoped).</summary>
    private Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Scoped(
        Func<IQdJobManager, JsonObject, CancellationToken, Task<McpToolResult>> call) =>
        Scoped((jobs, _, args, ct) => call(jobs, args, ct));

    /// <summary>Runs a tool call with the job manager of a new scope and the job events of the caller.</summary>
    private Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Scoped(
        Func<IQdJobManager, JobEvents, JsonObject, CancellationToken, Task<McpToolResult>> call) => async (args, context, ct) =>
    {
        await using var scope = _scopes.CreateAsyncScope();
        var events = new JobEvents(scope.ServiceProvider.GetService<IQdEventBus>(), context.Principal?.UserName);
        return await call(scope.ServiceProvider.GetRequiredService<IQdJobManager>(), events, args, ct);
    };

    private static async Task<McpToolResult> ListAsync(IQdJobManager jobManager, JsonObject args, CancellationToken ct)
    {
        var tags = (args["tags"] as JsonArray ?? [])
            .Select(t => t?.GetValue<string>().Trim())
            .Where(t => !string.IsNullOrEmpty(t))
            .Select(t => t!)
            .ToList();
        var jobs = (await jobManager.GetJobsAsync(ct)).Where(j => QdJobTags.HasAll(j.Tags, tags)).ToList();
        var node = JsonSerializer.SerializeToNode(jobs.Select(QdJobsController.MapJobDto).ToList(), Json)!;
        var text = jobs.Count == 0
            ? "(no jobs)"
            : string.Join('\n', jobs.Select(j =>
                $"{j.Id} | {j.Name} | {j.Status.ToString().ToLowerInvariant()} | last run: {j.LastRunStatus ?? "-"}"
                + (j.Tags.Count > 0 ? $" | tags: {string.Join(", ", j.Tags)}" : "")));
        return McpToolResult.Ok(text, new JsonObject { ["jobs"] = node });
    }

    /// <summary>Resolves a job id, or a job name matching exactly one job (case-insensitive).</summary>
    private static async Task<(string? Id, McpToolResult? Error)> ResolveAsync(IQdJobManager jobManager, string idOrName,
        CancellationToken ct)
    {
        var jobs = await jobManager.GetJobsAsync(ct);
        if (jobs.Any(j => j.Id == idOrName)) return (idOrName, null);
        var matches = jobs
            .Where(j => string.Equals(j.Name, idOrName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return matches.Count switch
        {
            1 => (matches[0].Id, null),
            0 => (null, McpToolResult.Error($"Job not found: {idOrName}")),
            _ => (null, McpToolResult.Error($"Job name '{idOrName}' is ambiguous: use the job id")),
        };
    }

    private static async Task<McpToolResult> GetAsync(IQdJobManager jobs, string idOrName, CancellationToken ct)
    {
        var (id, error) = await ResolveAsync(jobs, idOrName, ct);
        if (error != null) return error;
        var job = await jobs.GetJobAsync(id!, ct);
        if (job == null) return McpToolResult.Error($"Job not found: {id}");
        var node = (JsonObject)JsonSerializer.SerializeToNode(QdJobsController.MapJobDto(job), Json)!;
        return McpToolResult.Ok(node.ToJsonString(Json), node);
    }

    /// <summary>The statuses of a job run.</summary>
    private static readonly string[] RunStatuses = ["running", "completed", "failed", "cancelled", "timed_out"];

    private static async Task<McpToolResult> HistoryAsync(IQdJobManager jobs, JsonObject args, CancellationToken ct)
    {
        var status = McpSchema.GetString(args, "status")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(status)) status = null;
        if (status is not null && !RunStatuses.Contains(status)) return McpToolResult.Error($"Invalid status \"{McpSchema.GetString(args, "status")}\"; statuses: {string.Join(", ", RunStatuses)}");
        var limit = (int)Math.Clamp(McpSchema.GetInt64(args, "limit") ?? 20, 1, 100);
        var named = McpSchema.GetString(args, "id");
        IReadOnlyList<JobExecution> items;
        int total;
        if (!string.IsNullOrEmpty(named))
        {
            var (id, error) = await ResolveAsync(jobs, named, ct);
            if (error != null) return error;
            (items, total) = await jobs.GetExecutionsAsync(id!, limit, 0, status, ct);
        }
        else
        {
            (items, total) = await jobs.QueryExecutionsAsync(new JobExecutionQuery { Status = status, Limit = limit }, ct);
        }
        var executions = items.Select(e => new
        {
            jobId = e.JobId,
            jobName = e.JobName,
            id = e.Id,
            status = e.Status.ToWire(),
            startedAt = e.StartedAt,
            completedAt = e.CompletedAt,
            duration = e.Duration,
            error = e.Error,
            retryAttempt = e.RetryAttempt,
            properties = e.Properties,
        }).ToList();
        var text = executions.Count == 0
            ? "(no executions)"
            : string.Join('\n', executions.Select(e =>
                $"{e.startedAt:O} | {(string.IsNullOrEmpty(named) ? e.jobName + " | " : "")}{e.status} | {e.duration?.ToString() ?? "-"} ms{(e.error != null ? $" | {e.error}" : "")}"));
        return McpToolResult.Ok(text, new JsonObject
        {
            ["items"] = JsonSerializer.SerializeToNode(executions, Json),
            ["total"] = total,
        });
    }
}

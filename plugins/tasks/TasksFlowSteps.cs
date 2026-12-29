using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>The steps and the trigger of the tasks plugin, shared with the flows plugin as the step provider <c>tasks</c> (no reference between the two plugins: the contract types are in the abstractions).</summary>
public sealed class TasksFlowStepProvider(TasksService service, TasksActions actions) : IFlowStepProvider
{
    private IReadOnlyList<FlowStepType>? _steps;

    public string PluginId => "tasks";

    public IEnumerable<FlowStepType> Steps => _steps ??= TasksFlowSteps.Create(service, actions);
}

/// <summary>
/// The flow steps and the flow trigger of the tasks plugin (spec sections 9 and 19): <c>tasks.create</c>, <c>tasks.update</c>, <c>tasks.move</c>, <c>tasks.comment</c>, <c>tasks.wait</c> and
/// <c>trigger.task</c>. A step acts as the flow: the permissions the flow was granted (without <c>tasks:use</c> it fails with <c>forbidden</c>), in the projects the flow is a member of.
/// Neither plugin references the other: the flows plugin gives the steps their context (<see cref="FlowStepContext"/>), and this file reads only the contract types of the abstractions.
/// </summary>
public static class TasksFlowSteps
{
    private const string Group = "Tasks";
    private const string Permission = "tasks:use";

    private static bool HasTemplate(JsonNode? v) => v is JsonValue j && j.TryGetValue<string>(out var s) && s.Contains("{{", StringComparison.Ordinal);

    private static JsonObject Clone(JsonObject o) => (JsonObject)o.DeepClone();

    /// <summary>The caller a step of a run is: the flow, with the permissions it was granted and where the run is in a chain of flows.</summary>
    public static TasksCaller FlowCaller(FlowIdentity flow, IReadOnlyList<string> permissions, string? runId = null, int? hops = null, string? correlationId = null, string? key = null)
    {
        var held = permissions.ToList();
        return new TasksCaller
        {
            UserName = $"flow:{flow.Name}", Permissions = held, Can = p => QdPermissionMatcher.HasPermission(held, p),
            Flow = new TasksCallerFlow(flow.Id, flow.Name, runId, hops, correlationId, key),
        };
    }

    private static TasksCaller CallerOf(FlowStepContext ctx) =>
        FlowCaller(new FlowIdentity(ctx.Flow.Id, ctx.Flow.Name), ctx.Caller.Permissions, ctx.RunId, ctx.Context.Run.Hops, ctx.Context.Run.CorrelationId, ctx.IdempotencyKey);

    /// <summary>A step whose run was stopped (its timeout, a cancel) writes nothing.</summary>
    private static void NotStopped(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) throw new FlowStepException("aborted", "the step was stopped before it wrote");
    }

    /// <summary>A failure of the tasks service is the failure of the step, with its code (<c>not_found</c>, <c>forbidden</c>, <c>invalid_field</c>, <c>conflict</c>, <c>project_archived</c>, ...).</summary>
    private static FlowStepException StepError(TasksException err)
    {
        var output = new JsonObject { ["status"] = err.Status };
        if (!string.IsNullOrEmpty(err.Field)) output["field"] = err.Field;
        return new FlowStepException(err.Code, err.Message, output);
    }

    private static async Task<T> Guarded<T>(Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (TasksException err)
        {
            throw StepError(err);
        }
    }

    /// <summary>A write on the task's current version: a version conflict is tried once more, and the second one fails the step with <c>conflict</c>.</summary>
    private static Task<T> WithOneRetry<T>(Func<Task<T>> work) => Guarded(async () =>
    {
        try
        {
            return await work();
        }
        catch (TasksException err) when (err.Code == "conflict")
        {
            return await work();
        }
    });

    private static string? TextOf(JsonNode? v) => v switch
    {
        null => null,
        JsonValue j when j.TryGetValue<string>(out var s) => s,
        JsonValue j => j.ToJsonString(),
        _ => v.ToJsonString(),
    };

    private static string? Trimmed(JsonNode? v) => TextOf(v)?.Trim() is { Length: > 0 } t ? t : null;

    /// <summary>A list as the builder writes it (a list), or as a text of names (<c>ann, bob</c>); null when it was not given.</summary>
    private static List<string>? ListOf(JsonNode? v)
    {
        if (v == null || (v is JsonValue j && j.TryGetValue<string>(out var s0) && s0.Length == 0)) return null;
        var items = v is JsonArray a ? a.Select(x => TextOf(x) ?? "").ToList() : (TextOf(v) ?? "").Split(',').ToList();
        return [.. items.Select(x => x.Trim()).Where(x => x.Length > 0)];
    }

    private static string RequireText(JsonObject config, string field) =>
        Trimmed(config[field]) ?? throw new FlowStepException("invalid_field", $"{field} is required", new JsonObject { ["field"] = field });

    private static JsonObject Str(string title, string? description = null, string? format = null, JsonObject? choices = null)
    {
        var o = new JsonObject { ["type"] = "string", ["title"] = title };
        if (description != null) o["description"] = description;
        if (format != null) o["format"] = format;
        if (choices != null) o["choices"] = choices;
        return o;
    }

    private static readonly Dictionary<string, string> OfProject = new() { ["project"] = "project" };

    /// <summary>The picker of a status name of the project the step names (any text is still accepted: a status name is matched loosely).</summary>
    private static JsonObject StatusChoices() => Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("tasks.statuses", allowCustom: true, paramsFrom: OfProject);

    private static JsonObject Project() => Str("Project", "The key of the project (the flow must be a member of it)", "task-project", Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("tasks.projects"));

    private static JsonObject Ref() => Str("Task", "The task, such as RB-42 (usually a template like {{ trigger.input.task.ref }})", "task-ref", Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("tasks.tasks", allowCustom: true, paramsFrom: OfProject));

    private static JsonObject Due() => Str("Due", "A day (2026-12-30) or a word: today, tomorrow, a weekday, +3d, +2w", "task-due");

    private static JsonObject Start() => Str("Start", "A day or a word, as the due day", "task-due");

    private static JsonObject Priority() => new() { ["type"] = "string", ["title"] = "Priority", ["enum"] = new JsonArray([.. TasksKinds.Priorities.Select(p => (JsonNode?)p)]) };

    private static JsonObject People(string title) => new() { ["type"] = "array", ["title"] = title, ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Names or ids of accounts that can see the project", ["format"] = "task-people", ["choices"] = Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("tasks.people", allowCustom: true, paramsFrom: OfProject) };

    private static JsonObject Labels(string title) => new() { ["type"] = "array", ["title"] = title, ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Names of labels of the project", ["format"] = "task-labels", ["choices"] = Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("tasks.labels", allowCustom: true, paramsFrom: OfProject) };

    private static JsonObject TaskOutput() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["ref"] = new JsonObject { ["type"] = "string" },
            ["id"] = new JsonObject { ["type"] = "string" },
            ["projectKey"] = new JsonObject { ["type"] = "string" },
            ["title"] = new JsonObject { ["type"] = "string" },
            ["status"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "string" }, ["name"] = new JsonObject { ["type"] = "string" }, ["category"] = new JsonObject { ["type"] = "string" } } },
            ["priority"] = new JsonObject { ["type"] = "string" },
            ["assignees"] = new JsonObject { ["type"] = "array" },
            ["dueAt"] = new JsonObject { ["type"] = "string" },
            ["version"] = new JsonObject { ["type"] = "integer" },
            ["source"] = new JsonObject { ["type"] = "string" },
            ["sourceRef"] = new JsonObject { ["type"] = "string" },
        },
    };

    private static JsonObject Schema(JsonObject properties, params string[] required) => new()
    {
        ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray([.. required.Select(r => (JsonNode?)r)]),
    };

    /// <summary>The task as a step's output and a trigger's input: the view without what is the viewer's own (<c>watching</c>).</summary>
    private static JsonObject TaskOf(JsonObject view)
    {
        var task = Clone(view);
        task.Remove("watching");
        return task;
    }

    /// <summary>The wait's time as a duration text (<c>30s</c>, <c>5m</c>, <c>2d</c>; default 7 days, at most 30).</summary>
    private static long WaitMs(JsonNode? value)
    {
        var (ms, error) = FlowRules.ParseWaitTimeout(value);
        if (error != null) throw new FlowStepException("config_error", error, new JsonObject { ["field"] = "timeout" });
        return ms!.Value;
    }

    private static string Name(JsonObject task) => task["status"]?["name"]?.GetValue<string>() ?? "";

    private static string CategoryOf(JsonObject task) => task["status"]?["category"]?.GetValue<string>() ?? "";

    private static JsonObject WithoutTemplates(JsonObject config)
    {
        var plain = new JsonObject();
        foreach (var (k, v) in config) if (!HasTemplate(v)) plain[k] = v?.DeepClone();
        return plain;
    }

    /// <summary>
    /// The steps and the trigger of the tasks plugin. <paramref name="actions"/> is the plugin's own command layer (names of statuses, labels and people are matched as the commands do); steps
    /// call it with a caller of kind <c>flow</c>, so every rule of the service (roles, archived projects, versions, mentions) applies.
    /// </summary>
    public static IReadOnlyList<FlowStepType> Create(TasksService service, TasksActions actions)
    {
        var create = new FlowStepType
        {
            Type = "tasks.create", Title = "Create a task", Group = Group, Icon = "✅",
            Description = "Creates a task in a project the flow is a member of. The task is marked as made by this run (source flows).",
            Ports = ["out"],
            ConfigSchema = Schema(new JsonObject
            {
                ["project"] = Project(),
                ["title"] = Str("Title", "At most 300 characters; a template is rendered"),
                ["description"] = Str("Description", "Markdown; a template is rendered"),
                ["status"] = Str("Status", "The name of a status of the project (default: the first todo status)", "task-status", StatusChoices()),
                ["priority"] = Priority(),
                ["assignees"] = People("Assignees"),
                ["labels"] = Labels("Labels"),
                ["due"] = Due(),
                ["start"] = Start(),
                ["parent"] = Str("Parent task", "Makes this a subtask of the task", "task-ref").Also(p => p["description"] = "Makes this a subtask of the task"),
            }, "project", "title"),
            OutputSchema = TaskOutput(),
            RequiredPermissions = [Permission],
            Execute = async (ctx, ct) =>
            {
                NotStopped(ct);
                var c = ctx.Config;
                var view = await Guarded(() => actions.CreateAsync(CallerOf(ctx), new CreateInput
                {
                    Project = RequireText(c, "project"), Title = RequireText(c, "title"), Description = TextOf(c["description"]), Status = Trimmed(c["status"]), Priority = Trimmed(c["priority"]),
                    Assignees = ListOf(c["assignees"]) ?? [], Labels = ListOf(c["labels"]) ?? [], Due = Trimmed(c["due"]), Start = Trimmed(c["start"]), Parent = Trimmed(c["parent"]),
                }));
                return FlowStepResult.Next("out", view);
            },
        };

        var update = new FlowStepType
        {
            Type = "tasks.update", Title = "Update a task", Group = Group, Icon = "✏️",
            Description = "Changes fields of a task on its current version (to change its status use \"Move a task\"). Fields left empty are not changed.",
            Ports = ["out"],
            ConfigSchema = Schema(new JsonObject
            {
                ["ref"] = Ref(),
                ["title"] = new JsonObject { ["type"] = "string", ["title"] = "Title" },
                ["description"] = new JsonObject { ["type"] = "string", ["title"] = "Description" },
                ["priority"] = Priority(),
                ["due"] = Due(),
                ["clearDue"] = new JsonObject { ["type"] = "boolean", ["title"] = "Clear the due day" },
                ["start"] = Start(),
                ["clearStart"] = new JsonObject { ["type"] = "boolean", ["title"] = "Clear the start" },
                ["assignees"] = People("Assignees (replace)"),
                ["addAssignees"] = People("Add assignees"),
                ["removeAssignees"] = People("Remove assignees"),
                ["addLabels"] = Labels("Add labels"),
                ["removeLabels"] = Labels("Remove labels"),
            }, "ref"),
            OutputSchema = TaskOutput(),
            RequiredPermissions = [Permission],
            CheckConfig = c => HasTemplate(c["due"]) || HasTemplate(c["priority"]) ? []
                : c.ContainsKey("priority") && !(c["priority"] is JsonValue { } p && p.TryGetValue<string>(out var word) && (word.Length == 0 || TasksKinds.Priorities.Contains(word)))
                    ? [new FlowConfigProblem("priority", $"priority must be one of {string.Join(", ", TasksKinds.Priorities)}")] : [],
            Execute = async (ctx, ct) =>
            {
                NotStopped(ct);
                var c = ctx.Config;
                var reference = RequireText(c, "ref");
                var clearDue = c["clearDue"] is JsonValue d && d.TryGetValue<bool>(out var dueFlag) && dueFlag;
                var clearStart = c["clearStart"] is JsonValue s && s.TryGetValue<bool>(out var startFlag) && startFlag;
                var input = new EditInput
                {
                    Title = Trimmed(c["title"]), Description = TextOf(c["description"]), Priority = Trimmed(c["priority"]),
                    ClearDue = clearDue, Due = clearDue ? null : Trimmed(c["due"]), ClearStart = clearStart, Start = clearStart ? null : Trimmed(c["start"]),
                    Assignees = ListOf(c["assignees"]), AddAssignees = ListOf(c["addAssignees"]), RemoveAssignees = ListOf(c["removeAssignees"]), AddLabels = ListOf(c["addLabels"]), RemoveLabels = ListOf(c["removeLabels"]),
                };
                var view = await WithOneRetry(() => actions.EditAsync(CallerOf(ctx), reference, input));
                return FlowStepResult.Next("out", view);
            },
        };

        var move = new FlowStepType
        {
            Type = "tasks.move", Title = "Move a task", Group = Group, Icon = "➡️",
            Description = "Moves a task to a status of its project, to the end of its column (a board move: the last move wins).",
            Ports = ["out"],
            ConfigSchema = Schema(new JsonObject
            {
                ["ref"] = Ref(),
                ["status"] = Str("Status", "The name of a status of the task's project, matched ignoring case, spaces, dashes and underscores", "task-status", StatusChoices()),
            }, "ref", "status"),
            OutputSchema = TaskOutput(),
            RequiredPermissions = [Permission],
            Execute = async (ctx, ct) =>
            {
                NotStopped(ct);
                var reference = RequireText(ctx.Config, "ref");
                var status = RequireText(ctx.Config, "status");
                var view = await WithOneRetry(() => actions.MoveAsync(CallerOf(ctx), reference, status));
                return FlowStepResult.Next("out", view);
            },
        };

        var comment = new FlowStepType
        {
            Type = "tasks.comment", Title = "Comment on a task", Group = Group, Icon = "💬",
            Description = "Adds a comment, written by the flow, to a task. Mentions (@name) tell people who can see the project.",
            Ports = ["out"],
            ConfigSchema = Schema(new JsonObject
            {
                ["ref"] = Ref(),
                ["body"] = Str("Comment", "Markdown, at most 50,000 characters; a template is rendered"),
            }, "ref", "body"),
            OutputSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject { ["type"] = "string" }, ["taskId"] = new JsonObject { ["type"] = "string" }, ["ref"] = new JsonObject { ["type"] = "string" },
                    ["body"] = new JsonObject { ["type"] = "string" }, ["author"] = new JsonObject { ["type"] = "object" },
                },
            },
            RequiredPermissions = [Permission],
            Execute = async (ctx, ct) =>
            {
                NotStopped(ct);
                var reference = RequireText(ctx.Config, "ref");
                var body = TextOf(ctx.Config["body"]) ?? "";
                var made = await Guarded(() => actions.CommentAsync(CallerOf(ctx), reference, body));
                var output = Clone(made);
                output["ref"] = reference;
                return FlowStepResult.Next("out", output);
            },
        };

        // The task for a wait: read as the flow (a failure of the service is the wait's own: not_found means the flow cannot see the task)
        Task<JsonObject> ReadTask(TasksCaller caller, string reference) => service.GetTaskAsync(caller, reference);

        var wait = new FlowStepType
        {
            Type = "tasks.wait", Title = "Wait for a task", Group = Group, Icon = "⏳",
            Description = "Waits, without polling, until the task reaches a status (by name) or a category (default done), it is deleted, or the time is over. A task that is already there passes at once.",
            Ports = ["out", "timeout", "deleted"],
            ConfigSchema = Schema(new JsonObject
            {
                ["ref"] = Ref(),
                ["status"] = Str("Until the status", "A status name of the task's project; or leave it and choose a category", "task-status", StatusChoices()),
                ["category"] = new JsonObject { ["type"] = "string", ["title"] = "Or until the category", ["enum"] = new JsonArray([.. TasksKinds.Categories.Select(k => (JsonNode?)k)]), ["default"] = "done" },
                ["timeout"] = Str("Give up after", "A duration such as 30m, 2d (at most 30 days, by default 7); then the step leaves by timeout", "duration"),
            }, "ref"),
            OutputSchema = TaskOutput(),
            RequiredPermissions = [Permission],
            ParksOnEvents = true,
            CheckConfig = c => [.. FlowRules.WaitConfigProblems(WithoutTemplates(c)).Select(p => new FlowConfigProblem(p.Field, p.Message))],
            Execute = async (ctx, ct) =>
            {
                NotStopped(ct);
                var caller = CallerOf(ctx);
                var reference = RequireText(ctx.Config, "ref");
                if (FlowRules.WaitConfigProblems(ctx.Config) is { Count: > 0 } problems)
                    throw new FlowStepException("config_error", problems[0].Message, new JsonObject { ["field"] = problems[0].Field });
                var ms = WaitMs(ctx.Config["timeout"]);
                var target = FlowRules.WaitTargetOf(ctx.Config);
                var task = await Guarded(() => ReadTask(caller, reference));
                if (FlowRules.WaitReached(target, Name(task), CategoryOf(task))) return FlowStepResult.Next("out", TaskOf(task));
                if (ctx.Events == null) throw new FlowStepException("step_unavailable", "this host has no event waits");
                var until = ctx.Now().AddMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
                var id = task["id"]!.GetValue<string>();
                var taskRef = task["ref"]!.GetValue<string>();
                JsonObject Match() => new() { ["data.taskId"] = id };
                var targetJson = new JsonObject();
                if (target.Status != null) targetJson["status"] = target.Status;
                if (target.Category != null) targetJson["category"] = target.Category;
                await ctx.Events.WaitAsync([new FlowEventWaitSpec("task:moved", Match()), new FlowEventWaitSpec("task:updated", Match()), new FlowEventWaitSpec("task:deleted", Match())], until,
                    new JsonObject { ["taskId"] = id, ["ref"] = taskRef, ["target"] = targetJson }, ct);
                // An event published between the read and the registration is not seen by the wait: look once more now that it listens
                JsonObject again;
                try
                {
                    again = await ReadTask(caller, id);
                }
                catch (TasksException err) when (err.Status is 404 or 403)
                {
                    await ctx.Events.ClearAsync(ct);
                    // Gone is `deleted`; a task that is still there and no longer readable is the flow's access lost
                    if (await service.TaskExistsAsync(id)) throw new FlowStepException("forbidden", $"the flow can no longer read the task {taskRef}");
                    return FlowStepResult.Next("deleted", new JsonObject { ["ref"] = taskRef, ["id"] = id, ["deleted"] = true });
                }
                if (FlowRules.WaitReached(target, Name(again), CategoryOf(again)))
                {
                    await ctx.Events.ClearAsync(ct);
                    return FlowStepResult.Next("out", TaskOf(again));
                }
                var note = new JsonObject { ["event"] = "task:moved", ["match"] = new JsonObject { ["ref"] = taskRef }, ["until"] = target.Status != null ? new JsonObject { ["status"] = target.Status } : new JsonObject { ["category"] = target.Category } };
                return FlowStepResult.WaitForSignal(until, note);
            },
            ResolveWait = async (e, parked, ct) =>
            {
                var data = parked.Data as JsonObject;
                var taskId = TextOf(data?["taskId"]);
                if (taskId == null || data?["target"] is not JsonObject targetJson) return null;
                var target = new WaitTarget(TextOf(targetJson["status"]), TextOf(targetJson["category"]));
                var taskRef = TextOf(data["ref"]);
                var caller = FlowCaller(parked.Flow, parked.Permissions);
                // The task as it is now, read as the flow: the event says something changed, not what. A task the flow cannot read any more is `forbidden` when it still exists, `deleted` when it is gone
                JsonObject? current = null;
                var forbidden = false;
                if (e.Type != "task:deleted")
                {
                    try
                    {
                        current = await ReadTask(caller, taskId);
                    }
                    catch (TasksException err) when (err.Status is 404 or 403)
                    {
                        if (await service.TaskExistsAsync(taskId)) forbidden = true;
                    }
                }
                // Where a move went comes from the event (the status by its id), so a task reopened before this is judged does not miss its moment
                MovedTo? moved = null;
                if (e.Type == "task:moved" && current != null)
                {
                    var eventData = TaskEventLike.Of(e);
                    var statusId = current["status"]?["id"]?.GetValue<string>();
                    string? toName = null;
                    var nameKnown = false;
                    if (eventData.ToStatusId != null && eventData.ToStatusId == statusId)
                    {
                        toName = Name(current);
                        nameKnown = true;
                    }
                    else if (target.Status != null && eventData.ToStatusId != null)
                    {
                        var statuses = await service.ListStatusesAsync(caller, current["projectKey"]!.GetValue<string>());
                        toName = (statuses["items"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(s => s["id"]?.GetValue<string>() == eventData.ToStatusId)?["name"]?.GetValue<string>();
                        nameKnown = true;
                    }
                    moved = new MovedTo(eventData.ToCategory, toName, nameKnown);
                }
                var decided = FlowRules.ResolveWait(target, e.Type, current == null ? null : new TaskNow(Name(current), CategoryOf(current)), forbidden, moved);
                if (!decided.Resolved) return null;
                if (decided.Error != null) return new FlowSignalResult("out", Error: new FlowStepErrorInfo("forbidden", $"the flow can no longer read the task {taskRef ?? taskId}"));
                return new FlowSignalResult(decided.Port, current != null ? TaskOf(current) : new JsonObject { ["ref"] = taskRef, ["id"] = taskId, ["deleted"] = true });
            },
        };

        var trigger = new FlowStepType
        {
            Type = "trigger.task", Title = "Task", Group = "trigger", Icon = "✅",
            Description = "Starts when a task of a project is created, moved or commented. The flow must be a member of the project; a change made by a step of this flow never starts it again, and a chain of flows started by task events stops at depth 5. The run's input is { event, task, comment?, actor }.",
            Ports = ["out"],
            ConfigSchema = Schema(new JsonObject
            {
                ["on"] = new JsonObject
                {
                    ["type"] = "array", ["title"] = "On", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. FlowRules.TriggerOn.Select(o => (JsonNode?)o)]) },
                    ["description"] = "created, moved (a status change) and commented (a comment was added)",
                },
                ["project"] = Str("Project", "The key of the project; the flow must be a member of it", "task-project", Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("tasks.projects")),
                ["toStatus"] = Str("Moved to the status", "For moved: a status name (ignoring case, spaces, dashes and underscores)", "task-status", StatusChoices()),
                ["toCategory"] = new JsonObject { ["type"] = "string", ["title"] = "Or to the category", ["enum"] = new JsonArray([.. TasksKinds.Categories.Select(k => (JsonNode?)k)]) },
            }, "on", "project"),
            OutputSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["event"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. FlowRules.TriggerOn.Select(o => (JsonNode?)o)]) },
                    ["task"] = TaskOutput(),
                    ["comment"] = new JsonObject { ["type"] = "object" },
                    ["actor"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["id"] = new JsonObject { ["type"] = "string" }, ["name"] = new JsonObject { ["type"] = "string" },
                            ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("user", "flow") },
                            ["flowId"] = new JsonObject { ["type"] = "string" }, ["runId"] = new JsonObject { ["type"] = "string" },
                        },
                    },
                },
            },
            // The trigger's settings are read as written, never rendered (there is no run yet): a template in one never fires
            CheckConfig = c =>
            [
                .. c.Where(p => HasTemplate(p.Value)).Select(p => new FlowConfigProblem(p.Key, $"{p.Key} cannot be a template: a trigger is read as written, before any run exists")),
                .. FlowRules.TriggerConfigProblems(WithoutTemplates(c)).Select(p => new FlowConfigProblem(p.Field, p.Message)),
            ],
            EventTrigger = new FlowEventTriggerSpec
            {
                Events = config => FlowRules.TriggerConfigProblems(config).Count > 0 ? [] : FlowRules.TriggerEventTypes(FlowRules.ReadTriggerConfig(config).On),
                MaxHops = FlowRules.FlowTriggerMaxDepth,
                Matches = (e, config, flow) => FlowRules.TriggerConfigProblems(config).Count == 0 && FlowRules.TaskTriggerPrefilter(FlowRules.ReadTriggerConfig(config), flow.Id, TaskEventLike.Of(e)),
                Accept = async (e, config, flow, ct) =>
                {
                    var cfg = FlowRules.ReadTriggerConfig(config);
                    var like = TaskEventLike.Of(e);
                    // The cheap rules first: an event of another project costs nothing
                    if (FlowRules.TriggerConfigProblems(config).Count > 0 || !FlowRules.TaskTriggerPrefilter(cfg, flow.Id, like)) return null;
                    var caller = FlowCaller(new FlowIdentity(flow.Id, flow.Name), flow.Permissions);
                    // The flow acts only where it is a member (a project it cannot see, or only sees, starts nothing); a flow without tasks:use is a member of nothing.
                    // What its owner must fix is answered as a refusal, shown on the flow
                    var grantsUse = QdPermissionMatcher.HasPermission(flow.Permissions, "tasks:use") || QdPermissionMatcher.HasPermission(flow.Permissions, "tasks:admin");
                    var member = false;
                    if (grantsUse)
                    {
                        try
                        {
                            member = await service.FlowMemberRoleAsync(caller, cfg.Project) != null;
                        }
                        catch (TasksException err) when (err.Status is 401 or 403 or 404)
                        {
                        }
                    }
                    if (FlowRules.TaskTriggerRefusal(grantsUse, member, cfg.Project) is { } refused) return FlowTriggerStart.Refusal(refused.Code, refused.Message);
                    var named = cfg.ToStatus != null && e.Type == "task:moved";
                    var statuses = new List<(string Id, string Name)>();
                    if (named)
                        statuses = [.. ((await service.ListStatusesAsync(caller, cfg.Project))["items"] as JsonArray ?? []).OfType<JsonObject>().Select(s => (s["id"]!.GetValue<string>(), s["name"]!.GetValue<string>()))];
                    if (!FlowRules.DecideTaskTrigger(cfg, flow.Id, like, statuses).Start) return null;
                    var data = System.Text.Json.JsonSerializer.SerializeToNode(e.Data, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) as JsonObject ?? new JsonObject();
                    var reference = TextOf(data["ref"]);
                    if (string.IsNullOrEmpty(reference)) return null;
                    JsonObject task;
                    try
                    {
                        task = await service.GetTaskAsync(caller, reference);
                    }
                    catch (TasksException err) when (err.Status == 404)
                    {
                        // Deleted since, or no longer visible: nothing to start
                        return null;
                    }
                    var kind = e.Type["task:".Length..];
                    JsonObject? commentView = null;
                    if (kind == "commented" && TextOf(data["commentId"]) is { Length: > 0 } commentId)
                    {
                        try
                        {
                            commentView = await service.GetCommentAsync(caller, reference, commentId);
                        }
                        catch (TasksException err) when (err.Status == 404)
                        {
                            return null;
                        }
                    }
                    var actorData = data["actor"] as JsonObject;
                    var flowId = TextOf(actorData?["flowId"]);
                    var actor = new JsonObject { ["id"] = actorData?["id"]?.DeepClone(), ["name"] = actorData?["name"]?.DeepClone(), ["kind"] = flowId != null ? "flow" : "user" };
                    if (flowId != null)
                    {
                        actor["flowId"] = flowId;
                        if (TextOf(actorData?["runId"]) is { Length: > 0 } runId) actor["runId"] = runId;
                    }
                    var input = new JsonObject { ["event"] = kind, ["task"] = TaskOf(task) };
                    if (commentView != null) input["comment"] = commentView;
                    input["actor"] = actor;
                    return new FlowTriggerStart(input);
                },
            },
        };

        return [create, update, move, comment, wait, trigger];
    }

    private static T Also<T>(this T value, Action<T> change)
    {
        change(value);
        return value;
    }
}

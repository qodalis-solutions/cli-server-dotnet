using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Mcp;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>
/// The tasks tools: the same service as the routes and the <c>todo</c> commands, with the same permissions and project roles (the service decides, so a tool never
/// sees a project the caller cannot). The four reads are annotated read-only; the four writes are not, so the server's read-only switch hides and refuses them.
/// </summary>
public sealed class TasksMcpToolProvider(IServiceProvider services) : IMcpToolProvider
{
    public string? Feature => "tasks";

    private TasksActions Actions => services.GetRequiredService<TasksActions>();

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static McpToolResult Ok(JsonObject value) => McpToolResult.Ok(value.ToJsonString(Pretty), value);

    private static JsonObject Schema(JsonObject properties, params string[] required) => McpSchema.Object(properties, required);

    private static JsonObject Paging() => new()
    {
        ["page"] = new JsonObject { ["type"] = "integer", ["description"] = "Page, from 1", ["default"] = 1, ["minimum"] = 1 },
        ["size"] = new JsonObject { ["type"] = "integer", ["description"] = "Rows per page (1-100)", ["default"] = 20, ["minimum"] = 1, ["maximum"] = 100 },
    };

    private static JsonObject With(JsonObject first, JsonObject? more = null)
    {
        var all = new JsonObject();
        foreach (var (k, v) in first) all[k] = v?.DeepClone();
        if (more != null) foreach (var (k, v) in more) all[k] = v?.DeepClone();
        return all;
    }

    private static JsonObject Prop(string type, string? description = null, Action<JsonObject>? more = null)
    {
        var p = new JsonObject { ["type"] = type };
        if (type == "array") p["items"] = new JsonObject { ["type"] = "string" };
        if (description != null) p["description"] = description;
        more?.Invoke(p);
        return p;
    }

    private static JsonObject Ref() => Prop("string", "The task: its ref (RB-42) or id", p => p["maxLength"] = 64);

    private static JsonObject PriorityProp() => Prop("string", "none, low, medium, high or urgent", p => p["enum"] = new JsonArray([.. TasksKinds.Priorities.Select(x => (JsonNode?)x)]));

    private static JsonObject DateText(string what) => Prop("string", $"{what}: an ISO date or time (2026-12-30, 2026-12-30T08:15Z), today, tomorrow, a weekday (fri), +3d, -2d or +2w", p => p["maxLength"] = 40);

    private static string? Str(JsonObject args, string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) && s != "" ? s : null;

    private static string? Raw(JsonObject args, string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static List<string>? List(JsonObject args, string key) => args[key] is JsonArray a ? [.. a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>()] : null;

    private static string? Scalar(JsonNode? node) => node switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<long>(out var n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
        JsonValue v when v.TryGetValue<double>(out var d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
        JsonValue v when v.TryGetValue<bool>(out var b) => b ? "true" : "false",
        _ => node.ToJsonString(),
    };

    private static Dictionary<string, string?> PageOf(JsonObject args)
    {
        var q = new Dictionary<string, string?>();
        if (args["page"] != null) q["page"] = Scalar(args["page"]);
        if (args["size"] != null) q["size"] = Scalar(args["size"]);
        return q;
    }

    private static Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Guarded(Func<JsonObject, TasksCaller, Task<McpToolResult>> fn) =>
        async (args, context, _) =>
        {
            try
            {
                return await fn(args, TasksCaller.Of(context.Principal));
            }
            catch (TasksException ex)
            {
                var body = ex.ToBody();
                return new McpToolResult { Text = body.ToJsonString(), Structured = body, IsError = true };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return McpToolResult.Error(ex.Message);
            }
        };

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        var a = Actions;
        var s = a.Service;
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "tasks_my_work",
                Description = "My work: what is waiting on the caller, newest and most urgent first: tasks assigned to them, due within 3 days or overdue, unread mentions, tasks they watch, and what other plugins add (flow approvals). Counts per kind in totals",
                InputSchema = Schema(With(new JsonObject { ["kind"] = Prop("string", "assigned, due, mentioned, watching, or a kind another plugin adds") }, Paging())),
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var q = PageOf(args);
                    if (Str(args, "kind") is { } kind) q["kind"] = kind;
                    return Ok(await s.MyWorkListAsync(caller, q));
                }),
            },
            new()
            {
                Name = "tasks_list",
                Description = "Lists tasks across the projects the caller sees, filtered. Each task has ref, title, status (name and category), priority, assignees, labels, dueAt, version. assignee \"me\" is the caller",
                InputSchema = Schema(With(new JsonObject
                {
                    ["project"] = Prop("string", "A project key (RB)", p => p["maxLength"] = 10),
                    ["status"] = Prop("string", "A status name or id"),
                    ["category"] = Prop("string", "open: every status that is not done", p => p["enum"] = new JsonArray("todo", "active", "done", "open")),
                    ["assignee"] = Prop("string", "me, a user name or id"),
                    ["reporter"] = Prop("string", "me, a user name or id"),
                    ["label"] = Prop("string", "A label name or id"),
                    ["priority"] = PriorityProp(),
                    ["due"] = Prop("string", null, p => p["enum"] = new JsonArray("overdue", "today", "week", "none")),
                    ["parent"] = Prop("string", "A parent task, or none for top-level tasks"),
                    ["q"] = Prop("string", "Text in the title or description, or a ref", p => p["maxLength"] = 200),
                    ["sort"] = Prop("string", "created, updated, due, priority, title or number; a leading - is descending (default -updated)"),
                }, Paging())),
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var q = new Dictionary<string, string?>();
                    foreach (var key in new[] { "project", "status", "category", "assignee", "reporter", "label", "priority", "due", "parent", "q", "sort", "page", "size" })
                    {
                        if (args[key] == null) continue;
                        var value = Scalar(args[key]);
                        q[key] = key == "project" ? TasksActions.NormalizeKey(value) : key is "assignee" or "reporter" ? TasksActions.PersonName(value) : value;
                    }
                    return Ok(await s.ListTasksAsync(caller, q));
                }),
            },
            new()
            {
                Name = "tasks_get",
                Description = "One task with its description, subtask count, watching flag and its first 20 comments",
                InputSchema = Schema(new JsonObject { ["ref"] = Ref() }, "ref"),
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var task = await a.GetAsync(caller, Raw(args, "ref") ?? "");
                    task["comments"] = await s.ListCommentsAsync(caller, task["ref"]!.GetValue<string>(), new Dictionary<string, string?> { ["size"] = "20" });
                    return Ok(task);
                }),
            },
            new()
            {
                Name = "tasks_create",
                Description = "Creates a task in a project (needs the project role member). People are user names (@ is dropped), labels and the status are names of the project",
                InputSchema = Schema(new JsonObject
                {
                    ["project"] = Prop("string", "The project key (RB)", p => p["maxLength"] = 10),
                    ["title"] = Prop("string", "The title", p => { p["minLength"] = 1; p["maxLength"] = TasksLimits.Title; }),
                    ["description"] = Prop("string", "The description (markdown); a @name in it mentions that person", p => p["maxLength"] = TasksLimits.Description),
                    ["status"] = Prop("string", "A status of the project (default: its first todo status)"),
                    ["priority"] = PriorityProp(),
                    ["assignees"] = Prop("array", "User names", p => p["maxItems"] = TasksLimits.AssigneesPerTask),
                    ["labels"] = Prop("array", "Label names of the project", p => p["maxItems"] = TasksLimits.LabelsPerTask),
                    ["dueAt"] = DateText("The due date"),
                    ["startAt"] = DateText("The start date"),
                    ["parent"] = Prop("string", "The parent task (a subtask is one level deep)"),
                }, "project", "title"),
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = false },
                CallAsync = Guarded(async (args, caller) => Ok(await a.CreateAsync(caller, new CreateInput
                {
                    Project = Str(args, "project"), Title = Raw(args, "title") ?? "", Description = Raw(args, "description"), Status = Str(args, "status"), Priority = Str(args, "priority"),
                    Assignees = List(args, "assignees") ?? [], Labels = List(args, "labels") ?? [], Due = Str(args, "dueAt"), Start = Str(args, "startAt"), Parent = Str(args, "parent"),
                }))),
            },
            new()
            {
                Name = "tasks_update",
                Description = "Changes fields of a task (needs the project role member). Only the fields given change. add/remove lists change the assignees or labels relatively, assignees replaces them. A status change is a move. expectedVersion (the version you read) makes it fail with a conflict when someone changed the task meanwhile",
                InputSchema = Schema(new JsonObject
                {
                    ["ref"] = Ref(),
                    ["title"] = Prop("string", null, p => { p["minLength"] = 1; p["maxLength"] = TasksLimits.Title; }),
                    ["description"] = Prop("string", null, p => p["maxLength"] = TasksLimits.Description),
                    ["status"] = Prop("string", "A status of the project (name or id)"),
                    ["priority"] = PriorityProp(),
                    ["dueAt"] = With(DateText("The due date, or null to clear it"), new JsonObject { ["type"] = new JsonArray("string", "null") }),
                    ["startAt"] = With(DateText("The start date, or null to clear it"), new JsonObject { ["type"] = new JsonArray("string", "null") }),
                    ["assignees"] = Prop("array", "Replace the assignees (user names)", p => p["maxItems"] = TasksLimits.AssigneesPerTask),
                    ["addAssignees"] = Prop("array", null, p => p["maxItems"] = TasksLimits.AssigneesPerTask),
                    ["removeAssignees"] = Prop("array", null, p => p["maxItems"] = TasksLimits.AssigneesPerTask),
                    ["addLabels"] = Prop("array", null, p => p["maxItems"] = TasksLimits.LabelsPerTask),
                    ["removeLabels"] = Prop("array", null, p => p["maxItems"] = TasksLimits.LabelsPerTask),
                    ["expectedVersion"] = Prop("integer", "The version of the task you read", p => p["minimum"] = 1),
                }, "ref"),
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true },
                CallAsync = Guarded(async (args, caller) =>
                {
                    if (args["expectedVersion"] is JsonValue ev && ev.TryGetValue<double>(out _))
                    {
                        // The caller holds a version: the same optimistic write as `PUT /tasks/{ref}`
                        var r = TasksActions.NormalizeRef(Raw(args, "ref"));
                        var body = new JsonObject { ["expectedVersion"] = args["expectedVersion"]!.DeepClone() };
                        foreach (var key in new[] { "title", "description", "priority", "assignees", "addAssignees", "removeAssignees", "addLabels", "removeLabels" })
                            if (args[key] != null) body[key] = args[key]!.DeepClone();
                        if (args.ContainsKey("dueAt")) body["dueAt"] = args["dueAt"]?.DeepClone();
                        if (args.ContainsKey("startAt")) body["startAt"] = args["startAt"]?.DeepClone();
                        if (Str(args, "status") != null) body["statusId"] = (await a.StatusOfAsync(caller, await a.ProjectOfAsync(caller, r), Str(args, "status")!)).Id;
                        return Ok(await s.UpdateTaskAsync(caller, r, body));
                    }
                    return Ok(await a.EditAsync(caller, Raw(args, "ref") ?? "", new EditInput
                    {
                        Title = Str(args, "title"), Description = Raw(args, "description"), Status = Str(args, "status"), Priority = Str(args, "priority"), Due = Raw(args, "dueAt"), ClearDue = args.ContainsKey("dueAt") && args["dueAt"] == null,
                        Start = Raw(args, "startAt"), ClearStart = args.ContainsKey("startAt") && args["startAt"] == null,
                        Assignees = List(args, "assignees"), AddAssignees = List(args, "addAssignees"), RemoveAssignees = List(args, "removeAssignees"),
                        AddLabels = List(args, "addLabels"), RemoveLabels = List(args, "removeLabels"),
                    }));
                }),
            },
            new()
            {
                Name = "tasks_move",
                Description = "Moves a task to a status of its project (needs the project role member), to the end of that column, or between two tasks with before/after",
                InputSchema = Schema(new JsonObject
                {
                    ["ref"] = Ref(), ["status"] = Prop("string", "The status: a name of the project (In progress) or an id"),
                    ["before"] = Prop("string", "Put it before this task of the status"), ["after"] = Prop("string", "Put it after this task of the status"),
                }, "ref", "status"),
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true },
                CallAsync = Guarded(async (args, caller) =>
                {
                    if (Str(args, "before") == null && Str(args, "after") == null) return Ok(await a.MoveAsync(caller, Raw(args, "ref") ?? "", Raw(args, "status") ?? ""));
                    var r = TasksActions.NormalizeRef(Raw(args, "ref"));
                    var found = await a.StatusOfAsync(caller, await a.ProjectOfAsync(caller, r), Raw(args, "status") ?? "");
                    var body = new JsonObject { ["statusId"] = found.Id };
                    if (Str(args, "before") is { } before) body["before"] = TasksActions.NormalizeRef(before);
                    if (Str(args, "after") is { } after) body["after"] = TasksActions.NormalizeRef(after);
                    return Ok(await s.MoveTaskAsync(caller, r, body));
                }),
            },
            new()
            {
                Name = "tasks_comment",
                Description = "Adds a comment to a task (needs the project role member); a @name in it mentions that person and notifies them",
                InputSchema = Schema(new JsonObject { ["ref"] = Ref(), ["body"] = Prop("string", "The comment (markdown)", p => { p["minLength"] = 1; p["maxLength"] = TasksLimits.Comment; }) }, "ref", "body"),
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = false },
                CallAsync = Guarded(async (args, caller) => Ok(await a.CommentAsync(caller, Raw(args, "ref") ?? "", Raw(args, "body") ?? ""))),
            },
            new()
            {
                Name = "tasks_projects",
                Description = "The projects the caller sees: key, name, their role, open and all task counts, and the statuses and labels of each (use them for status and label names)",
                InputSchema = Schema(With(new JsonObject { ["archived"] = Prop("boolean", "Include archived projects"), ["q"] = Prop("string", null, p => p["maxLength"] = 200) }, Paging())),
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var q = new Dictionary<string, string?> { ["size"] = "20" };
                    if (args["archived"] is JsonValue ar && ar.TryGetValue<bool>(out var archived) && archived) q["archived"] = "all";
                    if (Str(args, "q") is { } text) q["q"] = text;
                    foreach (var (k, v) in PageOf(args)) q[k] = v;
                    var page = await s.ListProjectsAsync(caller, q);
                    var items = new JsonArray();
                    foreach (var p in (JsonArray)page["items"]!)
                    {
                        var project = (JsonObject)p!.DeepClone();
                        var key = project["key"]!.GetValue<string>();
                        // The workflow of each project, for the names a write takes
                        project["statuses"] = new JsonArray([.. ((JsonArray)(await s.ListStatusesAsync(caller, key))["items"]!).Select(x => (JsonNode?)new JsonObject { ["name"] = x!["name"]!.DeepClone(), ["category"] = x["category"]!.DeepClone() })]);
                        project["labels"] = new JsonArray([.. ((JsonArray)(await s.ListLabelsAsync(caller, key))["items"]!).Select(l => (JsonNode?)l!["name"]!.DeepClone())]);
                        items.Add(project);
                    }
                    return Ok(new JsonObject { ["total"] = page["total"]!.DeepClone(), ["items"] = items });
                }),
            },
        ];
        return Task.FromResult(tools);
    }
}

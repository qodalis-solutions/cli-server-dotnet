using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Plugin.Tasks;

/// <summary>A status as the verbs pick among them.</summary>
public sealed record StatusLike(string Id, string Name, string Category, int Position);

/// <summary>What <c>todo ls</c> and <c>tasks_list</c> ask for.</summary>
public sealed class ListOptions
{
    public string? Project, Status, Label, Assignee, Priority, Q, Sort, Page, Size;

    /// <summary>Every task of the projects the caller sees (not only theirs, not only open ones).</summary>
    public bool All, Pending, Completed, Overdue;
}

public sealed class CreateInput
{
    public string? Project, Title, Description, Status, Priority, Due, Start, Parent;
    public List<string> Assignees { get; set; } = [];
    public List<string> Labels { get; set; } = [];
}

public sealed class EditInput
{
    public string? Title, Description, Due, Priority, Status;

    /// <summary>Clear the due date (JSON null); <see cref="Due"/> is the text as typed, resolved by the service.</summary>
    public bool ClearDue;
    public List<string>? AddAssignees, RemoveAssignees, AddLabels, RemoveLabels, Assignees;
}

/// <summary>
/// The verbs of the <c>todo</c> commands and the MCP tools: one place that turns what a person types (a ref in lower case, <c>@ann</c>, a status or a label by
/// name, <c>tomorrow</c>) into what the service takes, then calls the SAME service methods the routes call. There is no permission or visibility check here: the
/// service makes every one of them, so a command, a tool and a route can never differ.
/// </summary>
public sealed class TasksActions(TasksService service, Func<DateTimeOffset>? clock = null)
{
    private static readonly Regex RefPattern = new(@"\A[A-Za-z][A-Za-z0-9]{1,9}-[0-9]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex Spaces = new(@"[\s_-]+", RegexOptions.CultureInvariant);

    public TasksService Service { get; } = service;

    // ---- pure helpers

    /// <summary><c>rb-42</c> as <c>RB-42</c>; an id and anything else are left as they are (the service answers 404 for what is not a task).</summary>
    public static string NormalizeRef(string? text)
    {
        var t = (text ?? "").Trim();
        return RefPattern.IsMatch(t) ? t.ToUpperInvariant() : t;
    }

    /// <summary>A project key as typed (<c>rb</c>).</summary>
    public static string NormalizeKey(string? text) => (text ?? "").Trim().ToUpperInvariant();

    /// <summary>A person as typed: <c>@ann</c> and <c>ann</c> are <c>ann</c>.</summary>
    public static string PersonName(string? text)
    {
        var t = (text ?? "").Trim();
        return t.StartsWith('@') ? t[1..] : t;
    }

    /// <summary>A name compared loosely: case, and spaces, <c>-</c> and <c>_</c> count alike (<c>in-progress</c> is <c>In progress</c>).</summary>
    public static string LooseName(string? text) => Spaces.Replace((text ?? "").Trim().ToLowerInvariant(), " ");

    /// <summary>A status by id or by name (loosely).</summary>
    public static StatusLike? PickStatus(IEnumerable<StatusLike> statuses, string? text)
    {
        var t = (text ?? "").Trim();
        var list = statuses.ToList();
        return list.FirstOrDefault(s => s.Id == t) ?? list.OrderBy(s => s.Position).FirstOrDefault(s => LooseName(s.Name) == LooseName(t));
    }

    /// <summary>The first status of a category, in the order of the workflow.</summary>
    public static StatusLike? FirstOfCategory(IEnumerable<StatusLike> statuses, string category) => statuses.OrderBy(s => s.Position).FirstOrDefault(s => s.Category == category);

    /// <summary>Where <c>todo toggle</c> sends a task: a done task goes back to the first <c>todo</c> status, any other one to the first <c>done</c> status.</summary>
    public static StatusLike? ToggleTarget(IEnumerable<StatusLike> statuses, string current) => FirstOfCategory(statuses, current == "done" ? "todo" : "done");

    /// <summary>
    /// The query of <c>todo ls</c>, for <c>GET /tasks</c>: my open tasks by default (<c>assignee=me</c>, <c>category=open</c>), by due date, soonest first. <c>--all</c> drops
    /// "mine" and "open"; <c>--assignee</c> names someone else (or <c>me</c>); <c>--pending</c> is <c>category=open</c>, <c>--completed</c> <c>category=done</c> (they exclude each
    /// other); <c>--status</c> names one status, so the default "open" is not added; <c>--overdue</c> is <c>due=overdue</c>.
    /// </summary>
    public static Dictionary<string, string?> ListQueryOf(ListOptions o)
    {
        if (o.Pending && o.Completed) throw TasksException.InvalidRequest("--pending and --completed exclude each other");
        var q = new Dictionary<string, string?>();
        if (!string.IsNullOrEmpty(o.Project)) q["project"] = NormalizeKey(o.Project);
        if (!string.IsNullOrEmpty(o.Status)) q["status"] = o.Status;
        if (!string.IsNullOrEmpty(o.Label)) q["label"] = o.Label;
        if (!string.IsNullOrEmpty(o.Priority)) q["priority"] = o.Priority;
        if (!string.IsNullOrEmpty(o.Q)) q["q"] = o.Q;
        if (!string.IsNullOrEmpty(o.Assignee)) q["assignee"] = PersonName(o.Assignee);
        else if (!o.All) q["assignee"] = "me";
        if (o.Completed) q["category"] = "done";
        else if (o.Pending || (!o.All && string.IsNullOrEmpty(o.Status))) q["category"] = "open";
        if (o.Overdue) q["due"] = "overdue";
        q["sort"] = string.IsNullOrEmpty(o.Sort) ? "due" : o.Sort;
        if (!string.IsNullOrEmpty(o.Page)) q["page"] = o.Page;
        if (!string.IsNullOrEmpty(o.Size)) q["size"] = o.Size;
        return q;
    }

    // ---- the verbs

    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    /// <summary>A start text as the API's <c>startAt</c>: a date or time, or <c>null</c> (cleared). Words are counted here; the due date's are resolved by the service.</summary>
    public string? Start(string text)
    {
        var parsed = TasksWhen.ParseDueText(text, Now, Service.TimeZone, allowClear: true);
        return parsed.Ok ? parsed.Value : throw TasksException.InvalidField("start", parsed.Message ?? "not a date");
    }

    private static readonly Dictionary<string, string> PriorityAliases = new()
    {
        ["med"] = "medium", ["normal"] = "medium", ["crit"] = "urgent", ["critical"] = "urgent", ["p1"] = "urgent", ["p2"] = "high", ["p3"] = "medium", ["p4"] = "low",
        ["0"] = "none", ["1"] = "low", ["2"] = "medium", ["3"] = "high", ["4"] = "urgent",
    };

    public static string Priority(string? text)
    {
        var t = (text ?? "").Trim().ToLowerInvariant();
        if (TasksKinds.Priorities.Contains(t)) return t;
        return PriorityAliases.TryGetValue(t, out var p) ? p : throw TasksException.InvalidField("priority", $"priority must be one of {string.Join(", ", TasksKinds.Priorities)}");
    }

    private async Task<string> ProjectKeyOfAsync(TasksCaller caller, string reference)
    {
        var parsed = TasksRules.ParseTaskRef(reference);
        if (parsed is { IsRef: true } r) return r.Key!;
        return (await Service.GetTaskAsync(caller, reference))["projectKey"]!.GetValue<string>();
    }

    private static IEnumerable<JsonNode?> Items(JsonObject list) => (JsonArray)list["items"]!;

    private static StatusLike StatusOf(JsonNode? s) => new(s!["id"]!.GetValue<string>(), s["name"]!.GetValue<string>(), s["category"]!.GetValue<string>(), s["position"]?.GetValue<int>() ?? 0);

    /// <summary>The statuses of a project, in the order of its workflow.</summary>
    public async Task<List<StatusLike>> StatusesAsync(TasksCaller caller, string projectKey) => [.. Items(await Service.ListStatusesAsync(caller, projectKey)).Select(StatusOf)];

    /// <summary>A status of a project by id or by name (ignoring case, spaces, dashes and underscores): the one matcher of every command and tool.</summary>
    public async Task<StatusLike> StatusOfAsync(TasksCaller caller, string projectKey, string text)
    {
        var statuses = await StatusesAsync(caller, projectKey);
        return PickStatus(statuses, text) ?? throw TasksException.InvalidField("status", $"{text} is not a status of {projectKey} ({string.Join(", ", statuses.Select(s => s.Name))})");
    }

    private async Task<List<string>> LabelIdsAsync(TasksCaller caller, string projectKey, IReadOnlyList<string> names)
    {
        if (names.Count == 0) return [];
        var labels = Items(await Service.ListLabelsAsync(caller, projectKey)).ToList();
        return [.. names.Select(n => labels.FirstOrDefault(l => l!["id"]!.GetValue<string>() == n || LooseName(l["name"]!.GetValue<string>()) == LooseName(n))?["id"]?.GetValue<string>() ?? n)];
    }

    /// <summary>The project key of a ref or an id, for a tool that names the project of a task.</summary>
    public Task<string> ProjectOfAsync(TasksCaller caller, string reference) => ProjectKeyOfAsync(caller, NormalizeRef(reference));

    /// <summary>Without <c>-p</c>: the caller's only active project they can write to (role member or admin); with several or none, a clear message.</summary>
    public async Task<string> DefaultProjectAsync(TasksCaller caller)
    {
        var projects = new List<string>();
        for (var page = 1; page <= 10; page++)
        {
            var found = await Service.ListProjectsAsync(caller, new Dictionary<string, string?> { ["page"] = page.ToString(), ["size"] = "100" });
            projects.AddRange(Items(found).Where(p => p!["archived"]!.GetValue<bool>() == false && TasksKinds.RoleAtLeast(p["role"]!.GetValue<string>(), "member")).Select(p => p!["key"]!.GetValue<string>()));
            if (page * 100 >= found["total"]!.GetValue<int>()) break;
        }
        if (projects.Count == 1) return projects[0];
        throw TasksException.InvalidRequest(projects.Count > 0 ? $"name the project with -p KEY ({string.Join(", ", projects)})" : "there is no project to add the task to: create one first");
    }

    public Task<JsonObject> ListAsync(TasksCaller caller, ListOptions options) => Service.ListTasksAsync(caller, ListQueryOf(options));

    public Task<JsonObject> GetAsync(TasksCaller caller, string reference) => Service.GetTaskAsync(caller, NormalizeRef(reference));

    public async Task<JsonObject> CreateAsync(TasksCaller caller, CreateInput input)
    {
        var project = !string.IsNullOrEmpty(input.Project) ? NormalizeKey(input.Project) : await DefaultProjectAsync(caller);
        var body = new JsonObject { ["project"] = project, ["title"] = input.Title };
        if (input.Description != null) body["description"] = input.Description;
        if (!string.IsNullOrEmpty(input.Priority)) body["priority"] = Priority(input.Priority);
        if (input.Assignees.Count > 0) body["assignees"] = new JsonArray([.. input.Assignees.Select(a => (JsonNode?)PersonName(a))]);
        if (input.Labels.Count > 0) body["labels"] = new JsonArray([.. (await LabelIdsAsync(caller, project, input.Labels)).Select(a => (JsonNode?)a)]);
        if (!string.IsNullOrEmpty(input.Status)) body["statusId"] = (await StatusOfAsync(caller, project, input.Status)).Id;
        if (!string.IsNullOrEmpty(input.Due)) body["dueAt"] = input.Due;
        if (!string.IsNullOrEmpty(input.Start)) body["startAt"] = Start(input.Start);
        if (!string.IsNullOrEmpty(input.Parent)) body["parentId"] = NormalizeRef(input.Parent);
        return await Service.CreateTaskAsync(caller, body);
    }

    private static JsonArray Strings(IEnumerable<string> list) => new([.. list.Select(x => (JsonNode?)x)]);

    public async Task<JsonObject> EditAsync(TasksCaller caller, string reference, EditInput input)
    {
        var r = NormalizeRef(reference);
        var body = new JsonObject();
        if (input.Title != null) body["title"] = input.Title;
        if (input.Description != null) body["description"] = input.Description;
        if (!string.IsNullOrEmpty(input.Priority)) body["priority"] = Priority(input.Priority);
        if (input.ClearDue) body["dueAt"] = null;
        else if (input.Due != null) body["dueAt"] = input.Due;
        if (input.Assignees != null) body["assignees"] = Strings(input.Assignees.Select(PersonName));
        if (input.AddAssignees is { Count: > 0 }) body["addAssignees"] = Strings(input.AddAssignees.Select(PersonName));
        if (input.RemoveAssignees is { Count: > 0 }) body["removeAssignees"] = Strings(input.RemoveAssignees.Select(PersonName));
        if (input.AddLabels is { Count: > 0 } || input.RemoveLabels is { Count: > 0 })
        {
            var key = await ProjectKeyOfAsync(caller, r);
            if (input.AddLabels is { Count: > 0 }) body["addLabels"] = Strings(await LabelIdsAsync(caller, key, input.AddLabels));
            if (input.RemoveLabels is { Count: > 0 }) body["removeLabels"] = Strings(await LabelIdsAsync(caller, key, input.RemoveLabels));
        }
        if (!string.IsNullOrEmpty(input.Status)) body["statusId"] = (await StatusOfAsync(caller, await ProjectKeyOfAsync(caller, r), input.Status)).Id;
        if (body.Count == 0) throw TasksException.InvalidRequest("nothing to change: give a title, --due, --priority, -l or -a");
        return await Service.UpdateTaskLatestAsync(caller, r, body);
    }

    /// <summary>Moves a task to a status of its project (by name or id), to the end of its column.</summary>
    public async Task<JsonObject> MoveAsync(TasksCaller caller, string reference, string status)
    {
        var r = NormalizeRef(reference);
        var target = await StatusOfAsync(caller, await ProjectKeyOfAsync(caller, r), status);
        return await Service.MoveTaskAsync(caller, r, new JsonObject { ["statusId"] = target.Id });
    }

    /// <summary>Done: the first <c>done</c> status of the project.</summary>
    public async Task<JsonObject> DoneAsync(TasksCaller caller, string reference)
    {
        var r = NormalizeRef(reference);
        var target = FirstOfCategory(await StatusesAsync(caller, await ProjectKeyOfAsync(caller, r)), "done") ?? throw TasksException.InvalidField("status", "the project has no done status");
        return await Service.MoveTaskAsync(caller, r, new JsonObject { ["statusId"] = target.Id });
    }

    /// <summary>Done, or back to the first <c>todo</c> status when it already is done.</summary>
    public async Task<JsonObject> ToggleAsync(TasksCaller caller, string reference)
    {
        var r = NormalizeRef(reference);
        var task = await Service.GetTaskAsync(caller, r);
        var target = ToggleTarget(await StatusesAsync(caller, task["projectKey"]!.GetValue<string>()), task["status"]!["category"]!.GetValue<string>())
            ?? throw TasksException.InvalidField("status", "the project has no status to toggle to");
        return await Service.MoveTaskAsync(caller, r, new JsonObject { ["statusId"] = target.Id });
    }

    /// <summary>Adds people as assignees (<paramref name="only"/>: they become the only ones).</summary>
    public async Task<JsonObject> AssignAsync(TasksCaller caller, string reference, IEnumerable<string> people, bool only = false)
    {
        var names = people.Select(PersonName).Where(n => n.Length > 0).ToList();
        if (names.Count == 0) throw TasksException.InvalidRequest("name who: todo assign <ref> @user");
        return await Service.UpdateTaskLatestAsync(caller, NormalizeRef(reference), new JsonObject { [only ? "assignees" : "addAssignees"] = Strings(names) });
    }

    public Task<JsonObject> CommentAsync(TasksCaller caller, string reference, string text) =>
        Service.AddCommentAsync(caller, NormalizeRef(reference), new JsonObject { ["body"] = text });

    public Task RemoveAsync(TasksCaller caller, string reference) => Service.DeleteTaskLatestAsync(caller, NormalizeRef(reference));

    public Task<JsonObject> ProjectsAsync(TasksCaller caller, bool archived = false, string? page = null, string? size = null)
    {
        var q = new Dictionary<string, string?> { ["size"] = size ?? "100" };
        if (archived) q["archived"] = "all";
        if (page != null) q["page"] = page;
        return Service.ListProjectsAsync(caller, q);
    }

    /// <summary>The project of a board: the given key, or the caller's only active project.</summary>
    public async Task<JsonObject> BoardAsync(TasksCaller caller, string? key = null) =>
        await Service.BoardAsync(caller, !string.IsNullOrEmpty(key) ? NormalizeKey(key) : await DefaultProjectAsync(caller));
}

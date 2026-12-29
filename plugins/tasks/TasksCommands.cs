using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>
/// <c>todo</c>: the verbs of the tasks plugin on the server (<c>ls</c>, <c>add</c>, <c>edit</c>, <c>done</c>, <c>toggle</c>, <c>rm</c>, <c>show</c>, <c>move</c>, <c>assign</c>,
/// <c>comment</c>, <c>board</c>, <c>projects</c>), through the same service the routes use, as the calling principal (a server without sign-in: the system). Every one takes
/// <c>--json</c>; a refused or failed command is one <c>Error:</c> line and exit code 1.
/// </summary>
public sealed class TasksCommands : CliCommandProcessor, ICliOutputCommandProcessor
{
    private readonly TodoList _list;

    public TasksCommands(IServiceProvider services)
    {
        _list = new TodoList(services);
        Processors =
        [
            _list, new TodoAdd(services), new TodoEdit(services), new TodoDone(services), new TodoToggle(services), new TodoRm(services), new TodoShow(services),
            new TodoMove(services), new TodoAssign(services), new TodoComment(services), new TodoBoard(services), new TodoProjects(services),
        ];
    }

    public override string Command { get; set; } = "todo";

    public override string Description { get; set; } = "Tasks: your open tasks, and add, edit, finish, move and comment on the tasks of the projects you work in";

    public override string? Module { get; set; } = "tasks";

    public override string? Icon { get; set; } = "✅";

    /// <summary>The MCP tools <c>tasks_*</c> do the same work (and there is no delete among them): the commands are not offered twice.</summary>
    public override bool? ExposeToMcp { get; set; } = false;

    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => _list.HandleOutputAsync(command, output, cancellationToken);
}

internal abstract class TodoProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    protected static readonly Dictionary<string, string> PriorityTones = new() { ["urgent"] = CliTones.Error, ["high"] = CliTones.Warning, ["medium"] = CliTones.Info, ["low"] = CliTones.Muted, ["none"] = CliTones.Muted };

    /// <summary>The short forms the commands know: <c>-p KEY</c>, <c>-a @user</c>, <c>-l label</c>, <c>-d date</c>.</summary>
    protected static readonly Dictionary<string, string> ShortForms = new() { ["p"] = "project", ["a"] = "assignee", ["l"] = "label", ["d"] = "due" };

    protected static LineSpec Spec(string[] values, string[] lists, string[] bools, Dictionary<string, string>? shorts = null) => new(values, lists, bools, shorts ?? []);

    protected TodoProcessor(IServiceProvider services, string command, string description, string[]? aliases = null)
    {
        Services = services;
        Command = command;
        Description = description;
        Aliases = aliases;
        AcceptsRawInput = true;
    }

    protected IServiceProvider Services { get; }

    public override string Command { get; set; }

    public override string Description { get; set; }

    protected abstract LineSpec LineSpec { get; }

    protected TasksActions Actions => Services.GetRequiredService<TasksActions>();

    protected TasksService Service => Actions.Service;

    protected IEnumerable<string> Names => [Command, .. Aliases ?? []];

    /// <summary>The caller of the terminal command being run: the signed-in user, or (a server without sign-in) the system.</summary>
    private TasksCaller Caller => TasksCaller.Of(Services.GetService<IHttpContextAccessor>().GetQdPrincipal());

    /// <summary>
    /// What the line says: parsed from the raw line (repeated and signed values survive), and for a caller that sent only structured <c>args</c> and <c>positionals</c>
    /// (a script, another plugin), read from those.
    /// </summary>
    private ParsedLine Read(CliProcessCommand command)
    {
        var words = TasksLine.WordsAfter(command.RawCommand, [.. Names]);
        if (words.Count > 0 || (command.Args.Count == 0 && (command.Positionals == null || command.Positionals.Count == 0))) return TasksLine.Parse(words, LineSpec);
        var parsed = new ParsedLine();
        parsed.Positionals.AddRange(QdValueHelpers.GetPositionals(command));
        foreach (var (key, raw) in command.Args)
        {
            var name = LineSpec.Short.TryGetValue(key, out var full) ? full : key;
            if (LineSpec.Bools.Contains(name))
            {
                if (Truthy(raw)) parsed.Bools.Add(name);
            }
            else if (LineSpec.Lists.Contains(name)) parsed.Lists[name] = [.. AsList(raw)];
            else if (LineSpec.Values.Contains(name))
            {
                if (raw is not (bool or null)) parsed.Values[name] = Text(raw);
            }
            else parsed.Unknown.Add($"--{key}");
        }
        return parsed;
    }

    private static bool Truthy(object? v) => v is true || Text(v) == "true";

    private static string Text(object? v) => v switch { string s => s, JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? "", JsonElement e => e.ToString(), null => "", _ => v.ToString() ?? "" };

    private static IEnumerable<string> AsList(object? v) => v switch
    {
        string s => [s],
        JsonElement { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Select(e => e.ToString()),
        System.Collections.IEnumerable list when v is not string => list.Cast<object?>().Select(x => Text(x)),
        _ => [Text(v)],
    };

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var line = Read(command);
            // An option the command does not know is a mistake (`--asignee`), never ignored: it would list or change something else than was asked
            if (line.Unknown.Count > 0) throw TasksException.InvalidRequest($"unknown option {string.Join(", ", line.Unknown.Distinct())}");
            return await RunAsync(line, output, Caller);
        }
        catch (TasksException ex)
        {
            output.Error($"Error: {ex.Message}{(string.IsNullOrEmpty(ex.Field) ? "" : $" ({ex.Field})")}");
            return 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Anything else (a database error, a project deleted meanwhile) is an error line and an exit code, as in the other servers
            output.Error($"Error: {ex.Message}");
            return 1;
        }
    }

    protected abstract Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller);

    /// <summary>The command line's words for no date: the API takes null for it.</summary>
    protected static bool IsClearWord(string text) => text.Trim().ToLowerInvariant() is "none" or "clear" or "-";

    protected static string Ref(ParsedLine line, string usage) => line.Positionals.Count > 0 ? line.Positionals[0] : throw TasksException.InvalidRequest($"name the task: {usage}");

    protected static int Json(ICliOutput output, JsonNode value)
    {
        output.Text(value.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return 0;
    }

    protected static string Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    protected static string People(JsonNode? list) => string.Join(", ", ((JsonArray?)list ?? []).Select(p => Str(p?["name"])));

    protected static CliCommandParameterDescriptor Param(string name, string description, string[]? aliases = null, CommandParameterType type = CommandParameterType.String) =>
        new() { Name = name, Description = description, Aliases = aliases, Type = type };

    protected static CliCommandParameterDescriptor Flag(string name, string description) => Param(name, description, null, CommandParameterType.Boolean);

    protected static readonly CliCommandParameterDescriptor JsonParam = Param("json", "Print the result as JSON", null, CommandParameterType.Boolean);

    protected static IEnumerable<CliCommandParameterDescriptor> PageParams() => [Param("page", "Page, from 1", null, CommandParameterType.Number), Param("size", "Rows per page (1-100)", null, CommandParameterType.Number)];

    protected static object?[] TaskRow(JsonNode t) =>
        [Str(t["ref"]), Str(t["title"]), Str(t["status"]?["name"]), Str(t["priority"]), People(t["assignees"]), ((JsonArray)t["labels"]!).Select(l => Str(l?["name"])).ToArray(), t["dueAt"] is { } d ? Str(d) : null];

    protected static List<CliColumn> TaskColumns() =>
        [Col.Code("Ref"), Col.Text("Title"), Col.Text("Status"), Col.Status("Priority", PriorityTones), Col.Text("Assignees"), Col.Tags("Labels"), Col.DateTime("Due")];
}

internal sealed class TodoList : TodoProcessor
{
    public TodoList(IServiceProvider services) : base(services, "ls", "My open tasks (--all: every task of the projects you see); filters: --project KEY, --status, --label, --assignee @user, --pending, --completed, --overdue", ["list"])
    {
        Parameters =
        [
            Param("project", "Only this project (its key)", ["p"]), Param("status", "Only this status (a name)"), Param("label", "Only tasks with this label", ["l"]),
            Param("assignee", "Assigned to @user (or me); default: me", ["a"]), Param("priority", "none, low, medium, high or urgent"), Param("q", "Text in the title or description, or a ref"),
            Param("sort", "created, updated, due, priority, title or number, with a leading - for descending (default: due)"),
            Flag("all", "Every task of the projects you see, not only yours and the open ones"), Flag("pending", "Only tasks that are not done"), Flag("completed", "Only done tasks"),
            Flag("overdue", "Only open tasks past their due date"), .. PageParams(), JsonParam,
        ];
        Examples = [new CliCommandExample("todo ls --project RB --overdue"), new CliCommandExample("todo ls --all --completed")];
    }

    protected override LineSpec LineSpec { get; } = Spec(["project", "status", "assignee", "label", "priority", "q", "sort", "page", "size"], [], ["all", "pending", "completed", "overdue", "json"], ShortForms);

    protected override async Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller)
    {
        string? V(string k) => line.Values.TryGetValue(k, out var s) ? s : null;
        var result = await Actions.ListAsync(caller, new ListOptions
        {
            Project = V("project"), Status = V("status"), Label = V("label"), Assignee = V("assignee"), Priority = V("priority"),
            Q = !string.IsNullOrEmpty(V("q")) ? V("q") : line.Positionals.Count > 0 ? string.Join(' ', line.Positionals) : null,
            Sort = V("sort"), Page = V("page"), Size = V("size"),
            All = line.Bools.Contains("all"), Pending = line.Bools.Contains("pending"), Completed = line.Bools.Contains("completed"), Overdue = line.Bools.Contains("overdue"),
        });
        if (line.Bools.Contains("json")) return Json(output, result);
        var items = (JsonArray)result["items"]!;
        if (items.Count == 0)
        {
            output.Info("No tasks.");
            return 0;
        }
        var size = double.TryParse(V("size"), out var s) && s > 0 ? (int)Math.Min(s, 100) : 20;
        var page = double.TryParse(V("page"), out var p) && p > 0 ? (int)p : 1;
        output.Table(items.Select(t => TaskRow(t!)).ToList(), TaskColumns(),
            new CliTableOptions { Page = new QdPageRequest((page - 1) * size, size), Total = result["total"]!.GetValue<int>(), RowCommand = row => $"todo show {((object?[])row)[0]}" });
        return 0;
    }
}

internal sealed class TodoAdd : TodoProcessor
{
    public TodoAdd(IServiceProvider services) : base(services, "add", "Adds a task: todo add \"title\" [-p KEY] [-a @user] [-l label] [--due tomorrow] [--priority high]")
    {
        Parameters =
        [
            Param("project", "The project key (default: your only project)", ["p"]), Param("assignee", "Assign to @user (repeat or separate with commas)", ["a"]),
            Param("label", "A label of the project (repeat or separate with commas)", ["l"]), Param("due", "ISO date or time, today, tomorrow, a weekday (fri), +3d, -2d or +2w", ["d"]),
            Param("start", "Start date or time (as --due)"), Param("priority", "none, low, medium, high or urgent"), Param("status", "A status of the project (default: the first todo status)"),
            Param("description", "The description (markdown)"), Param("parent", "The parent task (a subtask is one level deep)"), JsonParam,
        ];
        Examples = [new CliCommandExample("todo add \"Fix the login\" -p RB -a @ann -l bug --due fri --priority high")];
    }

    protected override LineSpec LineSpec { get; } = Spec(["project", "due", "start", "priority", "status", "description", "parent"], ["assignee", "label"], ["json"], ShortForms);

    protected override async Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller)
    {
        var title = string.Join(' ', line.Positionals).Trim();
        if (title.Length == 0) throw TasksException.InvalidRequest("give a title: todo add \"title\"");
        string? V(string k) => line.Values.TryGetValue(k, out var s) ? s : null;
        var task = await Actions.CreateAsync(caller, new CreateInput
        {
            Project = V("project"), Title = title, Description = V("description"), Status = V("status"), Priority = V("priority"),
            Assignees = TasksLine.SplitList(line.Lists.GetValueOrDefault("assignee")), Labels = TasksLine.SplitList(line.Lists.GetValueOrDefault("label")),
            Due = V("due") is { } due && !IsClearWord(due) ? due : null, Start = V("start") is { } start && !IsClearWord(start) ? start : null, Parent = V("parent"),
        });
        if (line.Bools.Contains("json")) return Json(output, task);
        output.Success($"Created {Str(task["ref"])}: {Str(task["title"])}{(task["dueAt"] != null ? $" (due {Str(task["dueAt"])[..10]})" : "")}");
        return 0;
    }
}

internal sealed class TodoEdit : TodoProcessor
{
    public TodoEdit(IServiceProvider services) : base(services, "edit", "Changes a task: todo edit <ref> [\"new title\"] [--due fri|none] [--priority high] [-l +label -label] [-a +@user -@user]")
    {
        Parameters =
        [
            Param("due", "ISO date or time, today, tomorrow, a weekday, +3d, or none to clear", ["d"]), Param("start", "Start date or time (as --due), or none to clear"), Param("priority", "none, low, medium, high or urgent"),
            Param("label", "Labels to add (+name or name) or remove (-name)", ["l"]), Param("assignee", "People to add (+@user or @user) or remove (-@user)", ["a"]),
            Param("status", "Move to a status of the project"), Param("description", "Replace the description"), JsonParam,
        ];
        Examples = [new CliCommandExample("todo edit RB-12 \"Better title\" --due +3d -l +ui -bug -a +@ann")];
    }

    protected override LineSpec LineSpec { get; } = Spec(["due", "start", "priority", "status", "description"], ["assignee", "label"], ["json"], ShortForms);

    protected override async Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller)
    {
        var reference = Ref(line, "todo edit <ref> [\"new title\"]");
        var title = string.Join(' ', line.Positionals.Skip(1)).Trim();
        var labels = TasksLine.SignedOf(line.Lists.GetValueOrDefault("label"));
        var assignees = TasksLine.SignedOf(line.Lists.GetValueOrDefault("assignee"), true);
        string? V(string k) => line.Values.TryGetValue(k, out var s) ? s : null;
        var task = await Actions.EditAsync(caller, reference, new EditInput
        {
            Title = title.Length > 0 ? title : null, Description = V("description"), Due = V("due") is { } due && !IsClearWord(due) ? due : null, ClearDue = V("due") is { } clear && IsClearWord(clear),
            Start = V("start") is { } start && !IsClearWord(start) ? start : null, ClearStart = V("start") is { } clearStart && IsClearWord(clearStart), Priority = V("priority"), Status = V("status"),
            AddLabels = labels.Add, RemoveLabels = labels.Remove, AddAssignees = assignees.Add, RemoveAssignees = assignees.Remove,
        });
        if (line.Bools.Contains("json")) return Json(output, task);
        output.Success($"Updated {Str(task["ref"])}: {Str(task["title"])}");
        return 0;
    }
}

internal sealed class TodoDone : TodoProcessor
{
    public TodoDone(IServiceProvider services) : base(services, "done", "Marks a task done: moves it to the project's first done status") => Parameters = [JsonParam];

    protected override LineSpec LineSpec { get; } = Spec([], [], ["json", "yes"]);

    protected override async Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller)
    {
        var task = await Actions.DoneAsync(caller, Ref(line, "todo done <ref>"));
        if (line.Bools.Contains("json")) return Json(output, task);
        output.Success($"{Str(task["ref"])} is done ({Str(task["status"]?["name"])})");
        return 0;
    }
}

internal sealed class TodoToggle : TodoProcessor
{
    public TodoToggle(IServiceProvider services) : base(services, "toggle", "Done to the project's first todo status, anything else to done") => Parameters = [JsonParam];

    protected override LineSpec LineSpec { get; } = Spec([], [], ["json", "yes"]);

    protected override async Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller)
    {
        var task = await Actions.ToggleAsync(caller, Ref(line, "todo toggle <ref>"));
        if (line.Bools.Contains("json")) return Json(output, task);
        output.Success($"{Str(task["ref"])} is now {Str(task["status"]?["name"])}");
        return 0;
    }
}

internal sealed class TodoRm : TodoProcessor
{
    public TodoRm(IServiceProvider services) : base(services, "rm", "Deletes a task (kept 30 days, then removed); needs --yes and the project role admin", ["delete", "remove"]) =>
        Parameters = [Flag("yes", "Confirm the action"), JsonParam];

    protected override LineSpec LineSpec { get; } = Spec([], [], ["json", "yes"]);

    protected override async Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller)
    {
        var reference = Ref(line, "todo rm <ref> --yes");
        if (!line.Bools.Contains("yes")) throw TasksException.InvalidRequest($"this deletes {reference}: add --yes to confirm");
        await Actions.RemoveAsync(caller, reference);
        if (line.Bools.Contains("json")) return Json(output, new JsonObject { ["deleted"] = TasksActions.NormalizeRef(reference) });
        output.Success($"{reference} is deleted.");
        return 0;
    }
}

internal sealed class TodoShow : TodoProcessor
{
    public TodoShow(IServiceProvider services) : base(services, "show", "One task: its fields, description and comments", ["get"]) => Parameters = [JsonParam];

    protected override LineSpec LineSpec { get; } = Spec([], [], ["json", "yes"]);

    protected override async Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller)
    {
        var task = await Actions.GetAsync(caller, Ref(line, "todo show <ref>"));
        var comments = await Service.ListCommentsAsync(caller, Str(task["ref"]), new Dictionary<string, string?> { ["size"] = "20" });
        if (line.Bools.Contains("json"))
        {
            task["comments"] = comments;
            return Json(output, task);
        }
        output.Heading($"{Str(task["ref"])}  {Str(task["title"])}", icon: "file");
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Project", Str(task["projectKey"])), new("Status", Str(task["status"]?["name"])), new("Priority", Str(task["priority"])), new("Assignees", People(task["assignees"])),
            new("Reporter", Str(task["reporter"]?["name"])), new("Labels", string.Join(", ", ((JsonArray)task["labels"]!).Select(l => Str(l?["name"])))),
            new("Due", task["dueAt"] != null ? new CliTyped(Str(task["dueAt"]), CliColumnTypes.DateTime) : ""), new("Parent", Str(task["parentRef"])),
            new("Subtasks", task["subtaskCount"]!.GetValue<int>().ToString()), new("Watching", task["watching"]?.GetValue<bool>() == true ? "yes" : "no"),
            new("Created", new CliTyped(Str(task["createdAt"]), CliColumnTypes.DateTime)), new("Updated", new CliTyped(Str(task["updatedAt"]), CliColumnTypes.DateTime)),
        });
        if (Str(task["description"]).Length > 0) output.Text(Str(task["description"]));
        var items = (JsonArray)comments["items"]!;
        if (items.Count > 0)
            output.Table(items.Select(c => (object?[])[Str(c!["author"]?["name"]), Str(c["createdAt"]), c["body"] != null ? Str(c["body"]) : "(deleted)"]).ToList(), [Col.Text("Author"), Col.DateTime("When"), Col.Text("Comment")]);
        return 0;
    }
}

internal sealed class TodoMove : TodoProcessor
{
    public TodoMove(IServiceProvider services) : base(services, "move", "Moves a task to a status of its project: todo move <ref> <status>") => Parameters = [JsonParam];

    protected override LineSpec LineSpec { get; } = Spec([], [], ["json", "yes"]);

    protected override async Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller)
    {
        var reference = Ref(line, "todo move <ref> <status>");
        var status = string.Join(' ', line.Positionals.Skip(1)).Trim();
        if (status.Length == 0) throw TasksException.InvalidRequest("name the status: todo move <ref> <status>");
        var task = await Actions.MoveAsync(caller, reference, status);
        if (line.Bools.Contains("json")) return Json(output, task);
        output.Success($"{Str(task["ref"])} moved to {Str(task["status"]?["name"])}");
        return 0;
    }
}

internal sealed class TodoAssign : TodoProcessor
{
    public TodoAssign(IServiceProvider services) : base(services, "assign", "Adds people to a task: todo assign <ref> @user [@user ...] (--only: they become the only assignees)") =>
        Parameters = [Flag("only", "Replace the assignees with these people"), JsonParam];

    protected override LineSpec LineSpec { get; } = Spec([], [], ["json", "only"]);

    protected override async Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller)
    {
        var reference = Ref(line, "todo assign <ref> @user");
        var task = await Actions.AssignAsync(caller, reference, line.Positionals.Skip(1).SelectMany(p => p.Split(',')), line.Bools.Contains("only"));
        if (line.Bools.Contains("json")) return Json(output, task);
        var names = ((JsonArray)task["assignees"]!).Select(p => Str(p?["name"])).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        output.Success($"{Str(task["ref"])} is assigned to {(names.Count > 0 ? string.Join(", ", names) : "nobody")}");
        return 0;
    }
}

internal sealed class TodoComment : TodoProcessor
{
    public TodoComment(IServiceProvider services) : base(services, "comment", "Adds a comment (a @name in it mentions that person): todo comment <ref> \"text\"") => Parameters = [JsonParam];

    protected override LineSpec LineSpec { get; } = Spec([], [], ["json", "yes"]);

    protected override async Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller)
    {
        var reference = Ref(line, "todo comment <ref> \"text\"");
        var text = string.Join(' ', line.Positionals.Skip(1)).Trim();
        if (text.Length == 0) throw TasksException.InvalidRequest("give the comment: todo comment <ref> \"text\"");
        var comment = await Actions.CommentAsync(caller, reference, text);
        if (line.Bools.Contains("json")) return Json(output, comment);
        output.Success($"Commented on {reference}");
        return 0;
    }
}

internal sealed class TodoBoard : TodoProcessor
{
    public TodoBoard(IServiceProvider services) : base(services, "board", "The board of a project, a table per status (the first 50 tasks of each): todo board [KEY]") =>
        Parameters = [Param("project", "The project key (default: your only project)", ["p"]), JsonParam];

    protected override LineSpec LineSpec { get; } = Spec(["project"], [], ["json"], ShortForms);

    protected override async Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller)
    {
        var board = await Actions.BoardAsync(caller, line.Positionals.Count > 0 ? line.Positionals[0] : line.Values.GetValueOrDefault("project"));
        if (line.Bools.Contains("json")) return Json(output, board);
        output.Heading($"{Str(board["project"]!["key"])}  {Str(board["project"]!["name"])}", icon: "file");
        foreach (var status in (JsonArray)board["statuses"]!)
        {
            output.Heading($"{Str(status!["name"])} ({status["total"]})", level: 2);
            var items = (JsonArray)status["items"]!;
            if (items.Count == 0)
            {
                output.Info("Nothing here.");
                continue;
            }
            output.Table(items.Select(t => (object?[])[Str(t!["ref"]), Str(t["title"]), Str(t["priority"]), People(t["assignees"]), t["dueAt"] is { } d ? Str(d) : null]).ToList(),
                [Col.Code("Ref"), Col.Text("Title"), Col.Status("Priority", PriorityTones), Col.Text("Assignees"), Col.DateTime("Due")],
                new CliTableOptions { Total = status["total"]!.GetValue<int>(), RowCommand = row => $"todo show {((object?[])row)[0]}" });
        }
        return 0;
    }
}

internal sealed class TodoProjects : TodoProcessor
{
    public TodoProjects(IServiceProvider services) : base(services, "projects", "The projects you see: key, name, your role, open and all tasks") =>
        Parameters = [Flag("archived", "Include archived projects"), .. PageParams(), JsonParam];

    protected override LineSpec LineSpec { get; } = Spec(["page", "size"], [], ["json", "archived"]);

    protected override async Task<int> RunAsync(ParsedLine line, ICliOutput output, TasksCaller caller)
    {
        var result = await Actions.ProjectsAsync(caller, line.Bools.Contains("archived"), line.Values.GetValueOrDefault("page"), line.Values.GetValueOrDefault("size"));
        if (line.Bools.Contains("json")) return Json(output, result);
        var items = (JsonArray)result["items"]!;
        if (items.Count == 0)
        {
            output.Info("No projects.");
            return 0;
        }
        output.Table(items.Select(p => (object?[])[Str(p!["key"]), Str(p["name"]), Str(p["role"]), p["openCount"]?.GetValue<int>() ?? 0, p["taskCount"]?.GetValue<int>() ?? 0,
                p["private"]!.GetValue<bool>() ? "private" : "public", p["archived"]!.GetValue<bool>() ? "archived" : "active"]).ToList(),
            [Col.Code("Key"), Col.Text("Name"), Col.Text("Role"), Col.Number("Open"), Col.Number("Tasks"), Col.Text("Visibility"), Col.Status("State", new() { ["active"] = CliTones.Success, ["archived"] = CliTones.Muted })],
            new CliTableOptions { Total = result["total"]!.GetValue<int>(), RowCommand = row => $"todo board {((object?[])row)[0]}" });
        return 0;
    }
}

using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Expressions;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

internal abstract class FlowTasksProcessor : FlowsProcessor
{
    protected FlowTasksProcessor(IServiceProvider services, string command, string description) : base(services, command, description)
    {
    }

    protected FlowTasksService Tasks => Services.GetRequiredService<FlowTasksService>();

    protected static string IdOf(CliProcessCommand command, string usage) =>
        Positionals(command).FirstOrDefault() ?? throw new FlowsException(400, "invalid_input", $"name the task: {usage}");
}

/// <summary><c>flows tasks [--all] | show | claim | release | complete</c>: tasks for people in flows.</summary>
internal sealed class FlowsTasksCommand : FlowTasksProcessor
{
    public FlowsTasksCommand(IServiceProvider services) : base(services, "tasks", "Tasks for people in flows: your open tasks (default), show, claim, release, complete")
    {
        RequiredPermissions = [FlowTasks.Permission];
        Parameters = [Param("all", "Every task (flows:admin)", CommandParameterType.Boolean), JsonParam()];
        Processors = [new TasksList(services), new TasksShow(services), new TasksClaim(services, "claim"), new TasksClaim(services, "release"), new TasksComplete(services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct) =>
        new TasksList(Services).HandleOutputAsync(command, output, ct);

    private sealed class TasksList : FlowTasksProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public TasksList(IServiceProvider services) : base(services, "list", "Your open tasks (those for you and those you claimed); --all lists every task (flows:admin); --status open|completed|cancelled|expired")
        {
            RequiredPermissions = [FlowTasks.Permission];
            Parameters =
            [
                Param("all", "Every task of every flow (flows:admin)", CommandParameterType.Boolean), Param("status", "open, completed, cancelled or expired (a list with commas)"), JsonParam(), .. QdPaging.Parameters(),
            ];
        }

        protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
        {
            var page = QdPaging.From(command);
            var (p, s) = PageQuery(page);
            var result = await Tasks.ListAsync(caller, new FlowQuery { Page = p, Size = s, Scope = Flag(command, "all") ? "all" : null, Status = Text(command, "status") }, ct);
            if (Flag(command, "json")) return Json(output, result);
            if (result.Items.Count == 0)
            {
                output.Info("No tasks.");
                return 0;
            }
            output.Table(
                result.Items.Select(t => new object?[] { t.Id, t.Title, t.FlowName, t.Status, t.ClaimedBy?.Name ?? "", t.DueAt ?? "" }).ToList(),
                [Col.Code("Id"), Col.Text("Title"), Col.Text("Flow"), Col.Text("Status"), Col.Text("Claimed by"), Col.DateTime("Due")],
                new CliTableOptions { Page = page, Total = result.Total, RowCommand = row => $"flows tasks show {((object?[])row)[0]}" });
            return 0;
        }
    }

    private sealed class TasksShow : FlowTasksProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public TasksShow(IServiceProvider services) : base(services, "show", "Shows a task: its description, form and outcomes")
        {
            TakesValue();
            RequiredPermissions = [FlowTasks.Permission];
            Parameters = [JsonParam()];
        }

        protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
        {
            var task = await Tasks.GetAsync(caller, IdOf(command, "flows tasks show <id>"), ct);
            if (Flag(command, "json")) return Json(output, task);
            var rows = new List<KeyValuePair<string, object?>>
            {
                new("Id", task.Id), new("Title", task.Title), new("Flow", $"{task.FlowName} (run {task.RunId})"), new("Status", task.Status), new("Actors", task.Actors.ToJson().ToJsonString()),
                new("Outcomes", string.Join(", ", task.Outcomes.Select(o => FlowExpression.ToText((o as JsonObject)?["name"])))),
            };
            if (task.ClaimedBy != null) rows.Add(new("Claimed by", task.ClaimedBy.Name));
            if (task.DueAt != null) rows.Add(new("Due", task.DueAt));
            output.KeyValue(rows);
            if (!string.IsNullOrEmpty(task.Description)) output.Text(task.Description);
            if (task.Form.Count > 0)
                output.Text($"Form: {string.Join(", ", task.Form.OfType<JsonObject>().Select(f => $"{FlowExpression.ToText(f["name"])} ({FlowExpression.ToText(f["type"])}{(f["required"] is JsonValue r && r.TryGetValue<bool>(out var req) && req ? ", required" : "")})"))}");
            return 0;
        }
    }

    private sealed class TasksClaim : FlowTasksProcessor
    {
        private readonly string _verb;

        public TasksClaim(IServiceProvider services, string verb) : base(services, verb, verb == "claim" ? "Takes a task: nobody else can complete it until you release it" : "Gives your claim on a task up")
        {
            _verb = verb;
            TakesValue();
            RequiredPermissions = [FlowTasks.Permission];
            Parameters = [JsonParam()];
        }

        protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
        {
            var id = IdOf(command, $"flows tasks {_verb} <id>");
            var task = _verb == "claim" ? await Tasks.ClaimAsync(caller, id, ct) : await Tasks.ReleaseAsync(caller, id, ct);
            if (Flag(command, "json")) return Json(output, task);
            output.Success($"{task.Title}: {(_verb == "claim" ? "claimed" : "released")}.");
            return 0;
        }
    }

    private sealed class TasksComplete : FlowTasksProcessor
    {
        public TasksComplete(IServiceProvider services) : base(services, "complete", "Completes a task with an outcome: --outcome <name> [--values <json>] [--comment <text>]")
        {
            TakesValue();
            RequiredPermissions = [FlowTasks.Permission];
            Parameters =
            [
                Param("outcome", "The outcome (a button of the task)", CommandParameterType.String, required: true), Param("values", "The form values as JSON"), Param("comment", "A note"), JsonParam(),
            ];
        }

        protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
        {
            var id = IdOf(command, "flows tasks complete <id> --outcome <name>");
            var body = new JsonObject();
            if (Text(command, "outcome") is { } outcome) body["outcome"] = outcome;
            if (Text(command, "values") is { } text)
            {
                try
                {
                    body["values"] = JsonNode.Parse(text);
                }
                catch (System.Text.Json.JsonException)
                {
                    throw new FlowsException(400, "invalid_input", "--values must be JSON", "values");
                }
            }
            if (Text(command, "comment") is { } comment) body["comment"] = comment;
            var task = await Tasks.CompleteAsync(caller, id, body, ct);
            if (Flag(command, "json")) return Json(output, task);
            output.Success($"{task.Title}: {task.Outcome}.");
            return 0;
        }
    }
}

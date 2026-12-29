using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>The step <c>human.task</c> (contract section 7c): creates a task for people and waits for it to be completed.</summary>
public static class FlowTaskStep
{
    public const string StepType = "human.task";

    private static JsonObject Property(string type, string? title = null, string? description = null, string? format = null)
    {
        var o = new JsonObject { ["type"] = type };
        if (format != null) o["format"] = format;
        if (title != null) o["title"] = title;
        if (description != null) o["description"] = description;
        return o;
    }

    private static JsonObject StringList() => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } };

    /// <summary>The metadata of the step: its ports are the outcomes of the config (and <c>timeout</c> with <c>due</c>); <paramref name="execute"/> runs it.</summary>
    public static FlowStepType Create(Func<FlowStepContext, CancellationToken, Task<FlowStepResult>>? execute = null) => new()
    {
        Type = StepType, Title = "Ask a person", Group = "People", Icon = "🙋",
        Description = "Creates a task for people (users, groups or a permission) and waits until one of them completes it; the run leaves by the port of the outcome they choose.",
        Ports = ["approve", "reject"],
        PortsOf = config => FlowTasks.Ports(config),
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["title"] = Property("string", "Title", "What the person is asked; a template"),
                ["description"] = Property("string", "Description", "Details, a template", "multiline"),
                ["actors"] = new JsonObject
                {
                    ["type"] = "object", ["title"] = "Who may act",
                    ["description"] = "users (ids or names), groups (roles of the users plugin) and permission; each text may be a template",
                    ["properties"] = new JsonObject { ["users"] = StringList(), ["groups"] = StringList(), ["permission"] = Property("string", format: "permission") },
                },
                ["form"] = new JsonObject
                {
                    ["type"] = "array", ["title"] = "Form", ["description"] = "What the person fills in: a parameter list",
                    ["items"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true },
                },
                ["outcomes"] = new JsonObject
                {
                    ["type"] = "array", ["title"] = "Outcomes", ["description"] = "The buttons: name, title, style (default: approve, reject)",
                    ["items"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true },
                },
                ["due"] = Property("string", "Due", "After this the task expires and the run leaves by the port timeout (at most 30 days)", "duration"),
                ["remind"] = Property("string", "Remind after", "A reminder notification to the actors", "duration"),
            },
            ["required"] = new JsonArray("title"),
        },
        OutputSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["outcome"] = Property("string"), ["values"] = Property("object"), ["comment"] = Property("string"), ["completedBy"] = Property("object"), ["completedAt"] = Property("string"),
            },
        },
        Execute = execute,
    };

    /// <summary>The step with its executor: creates the task and parks the run until the task is completed (or, with <c>due</c>, until then).</summary>
    public static FlowStepType Create(FlowTasksService tasks) => Create(async (ctx, ct) =>
    {
        var task = await tasks.CreateForStepAsync(ctx, ct);
        return FlowStepResult.WaitForSignal(task.DueAt, new JsonObject { ["taskId"] = task.Id, ["title"] = task.Title, ["actors"] = System.Text.Json.JsonSerializer.SerializeToNode(task.Actors) });
    });
}

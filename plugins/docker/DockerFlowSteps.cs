using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.Docker;

/// <summary>
/// The flow step <c>docker.container</c>, shared with the flows plugin as an <see cref="IFlowStepProvider"/> (the docker plugin does not reference flows): starts, stops
/// or restarts a container as the flow, through the plugin's own rules (hidden, protected and locked containers, read-only mode, the audit log).
/// </summary>
public sealed class DockerFlowSteps(Func<DockerService> service) : IFlowStepProvider
{
    private static readonly string[] Actions = ["start", "stop", "restart"];

    public string PluginId => "docker";

    public IEnumerable<FlowStepType> Steps => [Container];

    private FlowStepType Container => new()
    {
        Type = "docker.container",
        Title = "Start, stop or restart a container",
        Group = "Docker",
        Icon = "🐳",
        Description = "Starts, stops or restarts a container. The plugin's rules apply: a protected, locked or hidden container, or a read-only plugin, fail the step.",
        Ports = ["out"],
        RequiredPermissions = [DockerPermissions.Manage],
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["container"] = new JsonObject { ["type"] = "string", ["title"] = "Container", ["description"] = "Its name or id", ["format"] = "docker-container", ["choices"] = Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("docker.containers", allowCustom: true, paramsFrom: new Dictionary<string, string> { ["host"] = "host" }) },
                ["action"] = new JsonObject { ["type"] = "string", ["title"] = "Action", ["enum"] = new JsonArray([.. Actions.Select(a => (JsonNode?)JsonValue.Create(a))]), ["default"] = "restart" },
                ["host"] = new JsonObject { ["type"] = "string", ["title"] = "Docker host", ["description"] = "A host of the plugin (default: the local one)", ["choices"] = Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("docker.hosts") },
            },
            ["required"] = new JsonArray("container", "action"),
        },
        OutputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["state"] = new JsonObject { ["type"] = "string" } } },
        Execute = ExecuteAsync,
    };

    private static string Text(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        var other => other.ToJsonString(),
    };

    private async Task<FlowStepResult> ExecuteAsync(FlowStepContext ctx, CancellationToken ct)
    {
        var action = Text(ctx.Config["action"]);
        if (!Actions.Contains(action)) throw new FlowStepException("config_error", $"action must be {string.Join(", ", Actions)}");
        if (!ctx.Caller.Can(DockerPermissions.Manage)) throw new FlowStepException("permission_denied", $"needs {DockerPermissions.Manage}");
        var caller = new DockerCaller(ctx.Caller.UserName, true, ctx.Caller.Can(DockerPermissions.Admin));
        var host = Text(ctx.Config["host"]) is { Length: > 0 } h ? h : null;
        try
        {
            var result = await service().ContainerActionAsync(host, Text(ctx.Config["container"]), action, caller, ct);
            return FlowStepResult.Next("out", new JsonObject { ["state"] = result.Container.State });
        }
        catch (DockerEngineException ex)
        {
            throw new FlowStepException(ex.Status == 403 ? "permission_denied" : ex.Status == 404 ? "config_error" : "step_error", ex.Message);
        }
    }
}

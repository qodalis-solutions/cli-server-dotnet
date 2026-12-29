using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Actions;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Expressions;
using Qodalis.Server.Parameters;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>The flows the <c>flow</c> kind of a custom action starts and follows (the flows service).</summary>
public interface IFlowActionFlows
{
    /// <summary>Starts a run of <paramref name="flow"/> with <paramref name="input"/> as <paramref name="caller"/>; answers the run's id.</summary>
    Task<string> StartAsync(string flow, JsonObject input, QdPrincipal caller, CancellationToken ct, bool openRunnersOnly = false);

    /// <summary>Follows the run until it finishes (or <paramref name="ct"/> is cancelled).</summary>
    Task<FlowActionRunOutcome> WaitAsync(string runId, CancellationToken ct);

    Task CancelAsync(string runId);
}

/// <summary>How a started run ended.</summary>
public sealed record FlowActionRunOutcome(string Status, JsonNode? Output, string? ErrorMessage);

/// <summary>What the step of a custom action needs, asked at every run (each may come and go).</summary>
public sealed class FlowActionStepDeps
{
    public Func<ICliPluginCommandExecutor?> Executor { get; init; } = () => null;

    public Func<FlowHttpDeps?> Http { get; init; } = () => null;

    public Func<IFlowActionFlows?> Flows { get; init; } = () => null;

    /// <summary>The host's parse caches (default: the shared ones).</summary>
    public Func<FlowExpressionCache?> Expressions { get; init; } = () => null;
}

/// <summary>The step type <c>custom.&lt;name&gt;</c> of a definition: its settings are the inputs, its <c>Execute</c> renders <c>run</c> and calls the shared actions.</summary>
public static class FlowActionStep
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The inputs a run sees: the rendered settings with the defaults of the definition filled in (an input without either is null).</summary>
    private static JsonObject InputOf(JsonObject definition, JsonObject config)
    {
        var input = new JsonObject();
        foreach (var p in ParameterDefinition.ListFrom(definition["inputs"]))
        {
            var given = config[p.Name];
            var empty = given == null || (FlowExpression.IsString(given, out var s) && s.Length == 0);
            input[p.Name] = empty ? p.Default?.DeepClone() : given!.DeepClone();
        }
        return input;
    }

    public static FlowStepType Create(JsonObject definition, FlowActionStepDeps deps)
    {
        var name = FlowExpression.ToText(definition["name"]);
        var type = FlowActionModel.TypeOf(name);
        return new FlowStepType
        {
            Type = type,
            Title = FlowActionModel.Title(definition, name),
            Group = FlowActionModel.Group(definition),
            Icon = FlowExpression.IsString(definition["icon"], out var icon) && icon.Length > 0 ? icon : "🧩",
            Description = FlowExpression.IsString(definition["description"], out var d) && d.Length > 0 ? d : null,
            Ports = ["out"],
            ConfigSchema = FlowActionModel.ConfigSchema(definition),
            RequiredPermissions = [.. FlowActionModel.RequiredPermissions(definition)],
            ActionPermissions = FlowActionModel.PermissionsOf(definition),
            Execute = (ctx, ct) => ExecuteAsync(definition, name, deps, ctx, ct),
        };
    }

    /// <summary>The commands of a run are command lines: split into words before a value goes in (contract section 22.3).</summary>
    private static readonly JsonObject CommandRunSchema = new() { ["properties"] = new JsonObject { ["commands"] = new JsonObject { ["items"] = new JsonObject { ["format"] = "command" } } } };

    private static async Task<FlowStepResult> ExecuteAsync(JsonObject definition, string name, FlowActionStepDeps deps, FlowStepContext ctx, CancellationToken ct)
    {
        var input = InputOf(definition, ctx.Config);
        var json = ctx.Context.ToJson();
        var options = new FlowEvalOptions { Now = ctx.Now, Cache = deps.Expressions(), SecretResolver = ctx.Secrets ?? (_ => null) };
        JsonObject run;
        try
        {
            var context = new JsonObject { ["input"] = input.DeepClone(), ["run"] = json["run"]!.DeepClone(), ["flow"] = json["flow"]!.DeepClone() };
            run = FlowExpression.RenderConfig(definition["run"], CommandRunSchema, context, options) as JsonObject ?? new JsonObject();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new FlowStepException("config_error", $"the action {name}: {error.Message}");
        }
        // Inside the action only what the flow (or job) and the action's own list both hold is held
        var effective = new QdPrincipal(ctx.Caller.UserId, ctx.Caller.UserName, FlowActionModel.EffectivePermissions(ctx.Caller.Permissions, FlowActionModel.PermissionsOf(definition)), ctx.Caller.SessionId, ctx.Caller.TokenId) { Flow = ctx.Caller.Flow };
        var result = await RunAsync(definition, run, ctx.With(effective), deps, ct);
        JsonNode? output = result;
        var spec = definition["output"];
        if (spec is JsonObject or JsonArray)
        {
            try
            {
                output = FlowExpression.RenderConfig(spec, null, new JsonObject { ["input"] = input, ["result"] = result?.DeepClone() }, options);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                throw new FlowStepException("step_error", $"the action {name}: output: {error.Message}");
            }
        }
        else if (FlowExpression.IsString(spec, out var expression) && expression.Trim().Length > 0)
        {
            try
            {
                output = FlowExpression.Evaluate(expression, new JsonObject { ["input"] = input, ["result"] = result?.DeepClone() }, options)?.DeepClone();
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                throw new FlowStepException("step_error", $"the action {name}: output: {error.Message}");
            }
        }
        return FlowStepResult.Next("out", output);
    }

    private static async Task<JsonNode?> RunAsync(JsonObject definition, JsonObject run, FlowStepContext ctx, FlowActionStepDeps deps, CancellationToken ct)
    {
        switch (FlowActionModel.KindOf(definition))
        {
            case "command":
            {
                var executor = deps.Executor() ?? throw new FlowStepException("step_unavailable", "the server has no command executor (commands.executor)");
                var commands = (run["commands"] as JsonArray ?? []).Select(c => FlowExpression.ToText(c)).ToList();
                foreach (var command in commands)
                {
                    var missing = QdPermissionMatcher.Missing(ctx.Caller.Permissions, executor.RequiredPermissions(command));
                    if (missing.Count > 0) throw new FlowStepException("permission_denied", $"the flow does not grant {string.Join(", ", missing)}, which the command needs");
                }
                var result = await CommandAction.RunAsync(executor, new CommandActionInput { Commands = commands, ContinueOnError = FlowExpression.IsBool(run["continueOnError"], out var c) && c }, ctx.Caller, ct);
                var output = new JsonObject
                {
                    ["exitCode"] = result.ExitCode,
                    ["outputs"] = JsonSerializer.SerializeToNode<IReadOnlyList<Qodalis.Server.Models.CliServerOutput>>(result.Outputs, Web),
                    ["text"] = result.Text,
                };
                if (result.ExitCode != 0)
                    throw new FlowStepException("command_failed", result.Text.Length == 0 ? $"the command exited with {result.ExitCode}" : result.Text[..Math.Min(FlowActionSteps.MaxMessage, result.Text.Length)], output);
                return output;
            }
            case "http":
            {
                var http = deps.Http() ?? throw new FlowStepException("step_unavailable", "the HTTP step is not configured");
                if (!QdPermissionMatcher.HasPermission(ctx.Caller.Permissions, "http:request")) throw new FlowStepException("permission_denied", "the flow and the action together do not grant http:request");
                var inner = new FlowStepContext
                {
                    Config = run, Context = ctx.Context, IdempotencyKey = ctx.IdempotencyKey, TimeoutMs = ctx.TimeoutMs, Caller = ctx.Caller, Logger = ctx.Logger, Now = ctx.Now,
                    Flow = ctx.Flow, RunId = ctx.RunId, NodeId = ctx.NodeId, Secrets = ctx.Secrets,
                };
                var result = await FlowActionSteps.Http(http)(inner, ct);
                return result is FlowStepNext next ? next.Output : null;
            }
            case "flow":
            {
                var flows = deps.Flows() ?? throw new FlowStepException("step_unavailable", "the flows service is not available");
                if (!QdPermissionMatcher.HasPermission(ctx.Caller.Permissions, "flows:run")) throw new FlowStepException("permission_denied", "the flow does not grant flows:run");
                var flow = FlowExpression.ToText(run["flow"]);
                string runId;
                try
                {
                    runId = await flows.StartAsync(flow, run["input"] as JsonObject ?? new JsonObject(), ctx.Caller, ct, FlowSubflowService.IsTemplated((definition["run"] as JsonObject)?["flow"]));
                }
                catch (FlowsException error) when (error.Code is "permission_denied" or "not_runner" or "forbidden")
                {
                    throw new FlowStepException(error.Code, error.Message);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    throw new FlowStepException("step_error", error.Message);
                }
                if (FlowExpression.IsBool(run["wait"], out var wait) && !wait) return new JsonObject { ["runId"] = runId, ["status"] = "started" };
                using var registration = ct.Register(() => _ = flows.CancelAsync(runId).ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted));
                var done = await flows.WaitAsync(runId, ct);
                var output = new JsonObject { ["runId"] = runId, ["status"] = done.Status, ["output"] = done.Output?.DeepClone() };
                if (done.Status != FlowRunStatuses.Completed)
                    throw new FlowStepException("step_error", $"the flow {flow} {done.Status}{(done.ErrorMessage != null ? $": {done.ErrorMessage}" : "")}", output);
                return output;
            }
            default:
                throw new FlowStepException("config_error", $"the action kind {FlowActionModel.KindOf(definition)} is not known");
        }
    }
}

using Qodalis.Server.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Actions;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>What <c>action.http</c> sends its requests through: the shared action's dependencies, and the plugin setting <c>httpAllowedHosts</c> (empty: any public host).</summary>
public sealed class FlowHttpDeps
{
    /// <summary>The handler, the loopback switch and the resolver of the guarded client; tests reach a local server through them.</summary>
    public HttpActionDeps Action { get; init; } = new();

    /// <summary>The hosts the step may call, read at every call.</summary>
    public Func<IReadOnlyList<string>> AllowedHosts { get; init; } = () => [];
}

/// <summary>
/// What the built-in action steps need. A type whose dependency is missing is unavailable, with the reason; a registry made only to validate
/// definitions (no deps at all) keeps the action types as available metadata.
/// </summary>
public sealed class FlowStepDeps
{
    public ICliPluginCommandExecutor? Executor { get; init; }

    public FlowHttpDeps? Http { get; init; }

    public IQdEventBus? EventBus { get; init; }

    /// <summary>A declared event type gets its entry's permission as the audience.</summary>
    public IQdEventCatalog? Catalog { get; init; }

    /// <summary>The notifications service, asked at every use (the type follows it as it comes and goes).</summary>
    public Func<IQdNotifications?>? Notifications { get; init; }

    /// <summary>The view of the cache namespace <c>flows.steps</c> that keeps step results (the <c>cache</c> option of <c>action.http</c> and <c>action.command</c>); null: the option is ignored.</summary>
    public Func<Qodalis.Server.Abstractions.Cache.IQdCache?>? StepCache { get; init; }

    /// <summary>The key the step cache's entry keys are keyed with (contract 39); null: the <c>cache</c> option is ignored.</summary>
    public Func<Task<byte[]?>>? StepCacheKey { get; init; }

    /// <summary>The server's cache service for the <c>cache.invalidate</c> step; the type is unavailable without it.</summary>
    public Func<Qodalis.Server.Abstractions.Cache.IQdCache?>? CacheService { get; init; }

    /// <summary>The plugin option <c>cacheNamespaces</c>.</summary>
    public Func<IReadOnlyList<string>>? CacheNamespaces { get; init; }
}

/// <summary>The executors of the <c>action.*</c> steps.</summary>
public static class FlowActionSteps
{
    /// <summary>The text of a failed command kept in the error message.</summary>
    public const int MaxMessage = 2000;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly Regex EventType = new(@"^[A-Za-z][A-Za-z0-9_.-]*:[A-Za-z0-9_.:-]+$", RegexOptions.CultureInvariant);

    private static string Text(JsonNode? node) => node == null ? "" : FlowExpression.IsString(node, out var s) ? s : FlowExpression.ToText(node);

    private static string? NonEmpty(JsonNode? node) => FlowExpression.IsString(node, out var s) && s.Length > 0 ? s : null;

    /// <summary><c>action.command</c>: runs a terminal command as the flow through the shared command action.</summary>
    public static Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Command(ICliPluginCommandExecutor executor) => async (ctx, ct) =>
    {
        var command = Text(ctx.Config["command"]);
        // The executor refuses too, but with a text; the step names the missing permissions as the error they are
        var missing = QdPermissionMatcher.Missing(ctx.Caller.Permissions, executor.RequiredPermissions(command));
        if (missing.Count > 0) throw new FlowStepException("permission_denied", $"the flow does not grant {string.Join(", ", missing)}, which the command needs");
        var result = await CommandAction.RunAsync(executor, new CommandActionInput { Commands = [command] }, ctx.Caller, ct);
        var output = new JsonObject
        {
            ["exitCode"] = result.ExitCode,
            ["outputs"] = JsonSerializer.SerializeToNode<IReadOnlyList<Qodalis.Server.Models.CliServerOutput>>(result.Outputs, Web),
            ["text"] = result.Text,
        };
        if (result.ExitCode != 0)
            throw new FlowStepException("command_failed", result.Text.Length == 0 ? $"the command exited with {result.ExitCode}" : result.Text[..Math.Min(MaxMessage, result.Text.Length)], output);
        return FlowStepResult.Next("out", output);
    };

    /// <summary><c>action.http</c>: one call through the shared, SSRF-guarded HTTP action; its errors keep their codes.</summary>
    public static Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Http(FlowHttpDeps deps) => async (ctx, ct) =>
    {
        var c = ctx.Config;
        var headers = new Dictionary<string, string>();
        if (c["headers"] is JsonObject given)
            foreach (var (name, value) in given)
                if (value != null) headers[name] = FlowExpression.IsString(value, out var s) ? s : value.ToJsonString();
        var input = new HttpActionInput
        {
            Method = NonEmpty(c["method"]) ?? "GET",
            Url = Text(c["url"]),
            Headers = headers,
            Body = c["body"]?.DeepClone(),
            ExpectStatus = c["expectStatus"] is JsonArray expect ? [.. expect.Where(x => x != null).Select(x => (object)x!.DeepClone())] : null,
            AllowedHosts = deps.AllowedHosts(),
            IdempotencyKey = ctx.IdempotencyKey,
            TimeoutMs = ctx.TimeoutMs ?? HttpAction.DefaultTimeoutMs,
        };
        try
        {
            var result = await HttpAction.RunAsync(deps.Action, input, ct);
            return FlowStepResult.Next("out", HttpOutput(result));
        }
        catch (QdActionException ex)
        {
            throw new FlowStepException(ex.Code, ex.Message, ex.Output is HttpActionResult answer ? HttpOutput(answer) : ex.Output == null ? null : JsonSerializer.SerializeToNode(ex.Output, Web));
        }
    };

    private static JsonObject HttpOutput(HttpActionResult result)
    {
        var headers = new JsonObject();
        foreach (var (name, value) in result.Headers) headers[name] = value;
        var output = new JsonObject { ["status"] = result.Status, ["headers"] = headers, ["body"] = result.Body?.DeepClone() };
        if (result.Truncated) output["truncated"] = true;
        return output;
    }

    /// <summary><c>action.publishEvent</c>: publishes an event in the run's chain (its correlation id, the trigger event as cause, one hop deeper).</summary>
    public static Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> PublishEvent(IQdEventBus bus, IQdEventCatalog? catalog) => async (ctx, ct) =>
    {
        var type = Text(ctx.Config["event"]);
        if (!EventType.IsMatch(type)) throw new FlowStepException("config_error", $"event must be a type such as namespace:name, not \"{type}\"");
        var data = new Dictionary<string, object?>();
        if (ctx.Config["data"] is JsonObject given)
            foreach (var (key, value) in given) data[key] = value == null ? null : JsonSerializer.SerializeToElement(value);
        var declared = catalog?.Find(type);
        // A type another plugin declares is its own: a flow cannot forge it (a literal one is refused when saving as well)
        if (declared is { Publishable: false }) throw new FlowStepException("config_error", $"the event type {type} is reserved: only the plugin that declares it publishes it");
        var trigger = ctx.Context.Trigger as JsonObject;
        var causedBy = trigger != null && FlowExpression.IsString(trigger["kind"], out var kind) && kind == "event" && FlowExpression.IsString(trigger["id"], out var id) ? id : null;
        var eventId = Guid.NewGuid().ToString();
        // A job that runs the action is the source jobs, a flow is flows; the run's id is the correlation id either way
        var source = trigger != null && FlowExpression.IsString(trigger["kind"], out var triggerKind) && triggerKind == "job" ? "jobs" : FlowsEvents.Source;
        // The server's time, whatever a data field named timestamp says; and a refusal fails the step instead of answering with an id that was never published
        var problem = QdEventPolicy.LimitProblem(type, JsonSerializer.SerializeToNode(data) as JsonObject, eventId, source);
        if (problem != null) throw new FlowStepException("invalid_event", problem);
        // `delaySeconds` (a number, 0 to 7 days) becomes the absolute time the event is due; the publish then waits in the scheduled events store (contract 28.1)
        var rawDelay = ctx.Config["delaySeconds"];
        if (rawDelay is JsonValue textDelay && textDelay.TryGetValue<string>(out var delayText))
            rawDelay = string.IsNullOrWhiteSpace(delayText) ? null : double.TryParse(delayText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? JsonValue.Create(parsed) : rawDelay;
        var delay = QdScheduledEvents.ResolveDelay(null, rawDelay, DateTimeOffset.UtcNow);
        if (!delay.Ok) throw new FlowStepException("config_error", delay.Message!);
        var options = new QdEventPublishOptions(eventId, source, ctx.Context.Run.CorrelationId, causedBy, ctx.Context.Run.Hops + 1, ServerTime: true, NotBefore: delay.NotBefore);
        if (delay.NotBefore == null)
            await bus.PublishAsync(type, data, null, options, ct);
        else
        {
            // A delayed publish the server refuses (no store for it, too many scheduled) fails the step: it never reports a publish that cannot happen
            try
            {
                await bus.PublishCheckedAsync(type, data, null, options, ct);
            }
            catch (QdEventScheduleException ex)
            {
                throw new FlowStepException(ex.Code, ex.Message);
            }
        }
        var output = new JsonObject { ["id"] = eventId };
        if (delay.NotBefore is { } due) output["notBefore"] = QdScheduledEvents.Iso(due);
        return FlowStepResult.Next("out", output);
    };

    /// <summary><c>action.notify</c>: a system notification with the key <c>flows:&lt;flowId&gt;:&lt;nodeId&gt;</c>, so a second run updates it instead of adding one.</summary>
    public static Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Notify(Func<IQdNotifications?> notifications) => (ctx, _) =>
    {
        // A failure is a faulted task like the other steps', not an exception thrown while the step is started
        try
        {
            return Task.FromResult(NotifyNow(notifications, ctx));
        }
        catch (FlowStepException ex)
        {
            return Task.FromException<FlowStepResult>(ex);
        }
    };

    private static FlowStepResult NotifyNow(Func<IQdNotifications?> notifications, FlowStepContext ctx)
    {
        if (notifications() is not { } service) throw new FlowStepException("step_unavailable", "the server has no notifications service");
        var c = ctx.Config;
        var key = $"flows:{ctx.Flow.Id}:{ctx.NodeId}";
        try
        {
            service.Notify(new QdNotificationInput
            {
                Key = key,
                Kind = "flows.notify",
                Severity = NonEmpty(c["severity"]) ?? QdNotificationSeverities.Info,
                Title = Text(c["title"]),
                Message = Text(c["message"]),
                Link = NonEmpty(c["link"]),
                RequiredPermission = NonEmpty(c["requiredPermission"]),
                Data = new JsonObject { ["flowId"] = ctx.Flow.Id, ["flowName"] = ctx.Flow.Name, ["runId"] = ctx.RunId, ["nodeId"] = ctx.NodeId },
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new FlowStepException("step_error", ex.Message);
        }
        return FlowStepResult.Next("out", new JsonObject { ["key"] = key });
    }
}

using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Security;

namespace Qodalis.Server.Abstractions.Flows;

/// <summary>Where a step writes its log lines (the flows plugin gives it the run's logger).</summary>
public interface IFlowStepLogger
{
    /// <summary>Logs <paramref name="message"/> at <paramref name="level"/> (<c>debug</c>, <c>info</c>, <c>warn</c> or <c>error</c>).</summary>
    void Log(string level, string message);
}

/// <summary>The flow a step runs in.</summary>
/// <param name="Id">The flow's id.</param>
/// <param name="Name">The flow's name.</param>
/// <param name="Version">The published version the run executes.</param>
public sealed record FlowRef(string Id, string Name, int Version);

/// <summary>The run a step belongs to.</summary>
/// <param name="Id">The run's id.</param>
/// <param name="CorrelationId">The run's correlation id.</param>
/// <param name="Hops">How many events caused the run (0 for a manual or scheduled run).</param>
/// <param name="StartedAt">When the run started (ISO 8601 UTC), when known.</param>
public sealed record FlowRunRef(string Id, string CorrelationId, int Hops = 0, string? StartedAt = null);

/// <summary>
/// What expressions and templates read while a flow runs (<c>trigger</c>, <c>steps</c>, <c>vars</c>, <c>run</c>, <c>flow</c>, and
/// <c>secrets</c> only while a step's config is rendered). The expression language reads the same shape from <see cref="ToJson"/>.
/// </summary>
public sealed class FlowContext
{
    /// <summary>The trigger's data: <c>{ kind: "manual" | "event" | "schedule", ... }</c>.</summary>
    public JsonNode? Trigger { get; set; }

    /// <summary><c>steps.&lt;nodeId&gt;.output</c> and <c>.error</c> of the nodes that ran.</summary>
    public JsonObject Steps { get; set; } = new();

    /// <summary>The flow's variables and what <c>control.set</c> wrote.</summary>
    public JsonObject Vars { get; set; } = new();

    public required FlowRunRef Run { get; init; }

    public required FlowRef Flow { get; init; }

    /// <summary>Only while a step's config is rendered.</summary>
    public JsonObject? Secrets { get; set; }

    /// <summary>
    /// The last failure that was routed on (an error branch or <c>continue</c>) as <c>{ step, code, message }</c>: <c>run.error</c> in the expressions, so one shared handler can
    /// say what went wrong. Null until a failure was routed on; it stays after a later success and is not set when the failure ends the run.
    /// </summary>
    public JsonObject? Error { get; set; }

    /// <summary>When set (by the engine, for the steps it runs inline), the object the expressions read: <see cref="ToJson"/> returns it instead of building a copy.</summary>
    public JsonObject? EvaluationRoot { get; init; }

    /// <summary>The context as the JSON object the expressions read.</summary>
    public JsonObject ToJson()
    {
        if (EvaluationRoot != null) return EvaluationRoot;
        var run = new JsonObject { ["id"] = Run.Id, ["correlationId"] = Run.CorrelationId, ["hops"] = Run.Hops };
        if (Run.StartedAt != null) run["startedAt"] = Run.StartedAt;
        if (Error != null) run["error"] = Error.DeepClone();
        var root = new JsonObject
        {
            ["trigger"] = Trigger?.DeepClone(),
            ["steps"] = Steps.DeepClone(),
            ["vars"] = Vars.DeepClone(),
            ["run"] = run,
            ["flow"] = new JsonObject { ["id"] = Flow.Id, ["name"] = Flow.Name, ["version"] = Flow.Version },
        };
        if (Secrets != null) root["secrets"] = Secrets.DeepClone();
        return root;
    }
}

/// <summary>What a step is given when it runs.</summary>
public sealed class FlowStepContext
{
    /// <summary>The node's config, templates already rendered and checked against the schema.</summary>
    public required JsonObject Config { get; init; }

    /// <summary>The node's config as written, before the templates were rendered (null where it is not known): what tells a step that a value came from a template.</summary>
    public JsonObject? SourceConfig { get; init; }

    public required FlowContext Context { get; init; }

    /// <summary><c>&lt;runId&gt;:&lt;nodeId&gt;:&lt;visit&gt;</c>: the same on a retry or a resume.</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>The policy timeout of the node in milliseconds (a step that makes a call passes it on).</summary>
    public int? TimeoutMs { get; init; }

    /// <summary>The flow's identity: <c>flow:&lt;name&gt;</c> with the permissions of the definition.</summary>
    public required QdPrincipal Caller { get; init; }

    public IFlowStepLogger? Logger { get; init; }

    /// <summary>The engine clock.</summary>
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    public required FlowRef Flow { get; init; }

    public required string RunId { get; init; }

    public required string NodeId { get; init; }

    /// <summary>The visit of the node this run is on (<see cref="IdempotencyKey"/> ends with it); what <c>FlowsService.SignalAsync</c> addresses.</summary>
    public int Visit { get; init; }

    /// <summary>For a <c>control.loop</c> only: the token comes back from the loop's own body (follow the cursor). False: the loop was entered from outside and starts over with the items rendered now. Null for other steps.</summary>
    public bool? FromBody { get; init; }

    /// <summary>
    /// Reads a secret of the server by name (null: there is none); every value read is masked as <c>***</c> in the run's rows, errors and logs. For steps that
    /// render texts of their own at run time (a custom action's <c>run</c>); the step's <see cref="Config"/> is already rendered.
    /// </summary>
    public Func<string, string?>? Secrets { get; init; }

    /// <summary>True in a debug run: a step that keeps results in the cache reads them there but never stores.</summary>
    public bool Debug { get; init; }

    /// <summary>Event waits of this visit; set when the host has them (the flows plugin) for a step type with <see cref="FlowStepType.ParksOnEvents"/>.</summary>
    public IFlowStepEvents? Events { get; init; }

    /// <summary>The same context for another caller (a custom action runs as the flow cut down to its own permission list).</summary>
    public FlowStepContext With(QdPrincipal caller) => new()
    {
        Config = Config, SourceConfig = SourceConfig, Context = Context, IdempotencyKey = IdempotencyKey, TimeoutMs = TimeoutMs, Caller = caller, Logger = Logger, Now = Now,
        Flow = Flow, RunId = RunId, NodeId = NodeId, Visit = Visit, FromBody = FromBody, Secrets = Secrets, Debug = Debug, Events = Events,
    };
}

/// <summary>What a step answers: follow a port, wait, or end the run. Build one with <see cref="Next"/>, <see cref="Wait"/> or <see cref="End"/>.</summary>
public abstract record FlowStepResult
{
    /// <summary>Follow <paramref name="port"/>; <paramref name="vars"/> are merged into the run's variables.</summary>
    public static FlowStepResult Next(string port, JsonNode? output = null, JsonObject? vars = null) => new FlowStepNext(port, output, vars);

    /// <summary>Wait until <paramref name="until"/> (ISO 8601 UTC).</summary>
    public static FlowStepResult Wait(string until) => new FlowStepWait(until);

    /// <summary>
    /// Park the run until <c>FlowsService.SignalAsync</c> delivers a <see cref="FlowSignalResult"/> to this node: it then completes by the result's port. When
    /// <paramref name="until"/> (ISO 8601 UTC) passes first the node completes by the port <c>timeout</c> with the output <c>{ timedOut: true }</c>; without it the wait lasts
    /// until the signal (or the end of the run). <paramref name="note"/> is shown as the output of the waiting step row (what the run waits for).
    /// </summary>
    public static FlowStepResult WaitForSignal(string? until = null, JsonNode? note = null) => new FlowStepWait(until, true, note);

    /// <summary>End the run as <c>completed</c> with <paramref name="output"/>.</summary>
    public static FlowStepResult Complete(JsonNode? output = null) => new FlowStepEnd(true, output, null);

    /// <summary>End the run as <c>failed</c> with <paramref name="error"/>.</summary>
    public static FlowStepResult Fail(string code, string message) => new FlowStepEnd(false, null, new FlowStepErrorInfo(code, message));

    /// <summary>End the run.</summary>
    public static FlowStepResult End(bool completed, JsonNode? output = null, FlowStepErrorInfo? error = null) => new FlowStepEnd(completed, output, error);
}

/// <summary>The step finished and the run follows <see cref="Port"/>.</summary>
public sealed record FlowStepNext(string Port, JsonNode? Output, JsonObject? Vars) : FlowStepResult;

/// <summary>The step waits until <see cref="Until"/> (a time wait), or for a signal (<see cref="Signal"/>, with <see cref="Until"/> as its deadline when set).</summary>
public sealed record FlowStepWait(string? Until, bool Signal = false, JsonNode? Note = null) : FlowStepResult;

/// <summary>What a signal delivers to a waiting step: the port it leaves by, its output and variables, or the error it fails with.</summary>
/// <param name="Port">The port the node completes by (ignored when <paramref name="Error"/> is set).</param>
/// <param name="Output">The node's output.</param>
/// <param name="Vars">Variables merged into the run's.</param>
/// <param name="Error">The wait failed (a task was cancelled): the node fails with this error, so its <c>on_error</c> decides.</param>
public sealed record FlowSignalResult(string? Port = null, JsonNode? Output = null, JsonObject? Vars = null, FlowStepErrorInfo? Error = null);

/// <summary>The step ends the run (<see cref="Completed"/> or failed).</summary>
public sealed record FlowStepEnd(bool Completed, JsonNode? Output, FlowStepErrorInfo? Error) : FlowStepResult;

/// <summary>A step error as stored on a run.</summary>
public sealed record FlowStepErrorInfo(string Code, string Message);

/// <summary>A step fails by throwing this (any other exception is the code <c>step_error</c>).</summary>
public sealed class FlowStepException(string code, string message, JsonNode? output = null) : Exception(message)
{
    public string Code { get; } = code;

    /// <summary>What the step had so far (the HTTP answer of an unexpected status), left in <c>steps.&lt;nodeId&gt;.output</c> for an error branch.</summary>
    public JsonNode? Output { get; } = output;
}

/// <summary>
/// A step type of the flow registry: the built-in ones and those plugins add (<c>&lt;pluginId&gt;.&lt;name&gt;</c>). The configuration
/// schema is the JSON Schema subset of the flows contract (section 7).
/// </summary>
public sealed record FlowStepType
{
    /// <summary><c>&lt;group&gt;.&lt;name&gt;</c>, e.g. <c>action.http</c>, <c>messaging.send</c>.</summary>
    public required string Type { get; init; }

    public required string Title { get; init; }

    /// <summary><c>trigger</c>, <c>control</c>, <c>action</c> or a plugin's own heading.</summary>
    public required string Group { get; init; }

    public string? Icon { get; init; }

    public string? Description { get; init; }

    /// <summary>The output ports; <see cref="PortsOf"/> reads the node's config (<c>control.switch</c>).</summary>
    public IReadOnlyList<string> Ports { get; init; } = ["out"];

    /// <summary>The output ports for a config, when they depend on it; null: <see cref="Ports"/>.</summary>
    public Func<JsonObject, IReadOnlyList<string>>? PortsOf { get; init; }

    public required JsonObject ConfigSchema { get; init; }

    public JsonObject? OutputSchema { get; init; }

    /// <summary>Permissions a flow using the step must grant (<c>permissions</c> of the definition).</summary>
    public IReadOnlyList<string> RequiredPermissions { get; init; } = [];

    /// <summary>False hides the type from new flows (a plugin that is gone, a trigger that needs the jobs plugin); null: available.</summary>
    public Func<bool>? Available { get; init; }

    /// <summary>Why the type is not available (shown by the catalog).</summary>
    public Func<string?>? UnavailableReason { get; init; }

    /// <summary>Pure: no side effect, so the engine may run it again without a round trip.</summary>
    public bool Inline { get; init; }

    /// <summary>The root <c>secrets</c> exists while this type's settings are rendered (contract 22.2): only the steps that send a value out of the process (HTTP, command, message, database query).</summary>
    public bool Secrets { get; init; }

    /// <summary>A custom action's own permission list: inside the action only what the flow or job and this list both hold is held. Null for other types.</summary>
    public IReadOnlyList<string>? ActionPermissions { get; init; }

    /// <summary>
    /// The step parks the run on events (<see cref="FlowStepContext.Events"/>): the run's end drops its waits, and the run page reads "waiting for an event". A cycle
    /// through such a step is not a busy loop.
    /// </summary>
    public bool ParksOnEvents { get; init; }

    /// <summary>
    /// Extra checks of a node's config when a flow is validated (after the schema): the problems of the values as written (a field whose text has a <c>{{ }}</c> template
    /// is for the step to skip). Each is reported as <c>invalid_field</c> on the node.
    /// </summary>
    public Func<JsonObject, IReadOnlyList<FlowConfigProblem>>? CheckConfig { get; init; }

    /// <summary>
    /// For a step that parks on events with <see cref="IFlowStepEvents.WaitAsync"/>: judges an event that reached one of its waits (after the wait's <c>match</c> and <c>filter</c>).
    /// Returns the result that resumes the run (its port and output), or null to keep waiting. It is looked up by the step type when the event arrives, so a wait survives a
    /// restart of the server.
    /// </summary>
    public Func<QdEvent, FlowParkedWait, CancellationToken, Task<FlowSignalResult?>>? ResolveWait { get; init; }

    /// <summary>
    /// For a trigger type (group <c>trigger</c>) a plugin adds: starts runs from events. The type name may be <c>trigger.&lt;name&gt;</c> (the one place a plugin uses that
    /// prefix). The flows plugin keeps its index of the published flows by the event types <see cref="FlowEventTriggerSpec.Events"/> gives.
    /// </summary>
    public FlowEventTriggerSpec? EventTrigger { get; init; }

    /// <summary>Runs the step; null for a trigger.</summary>
    public Func<FlowStepContext, CancellationToken, Task<FlowStepResult>>? Execute { get; init; }
}

/// <summary>A problem <see cref="FlowStepType.CheckConfig"/> finds in a node's config.</summary>
public sealed record FlowConfigProblem(string Field, string Message);

/// <summary>A flow by id and name.</summary>
public sealed record FlowIdentity(string Id, string Name);

/// <summary>What a parked step stored for an event wait, handed back to <see cref="FlowStepType.ResolveWait"/>.</summary>
/// <param name="RunId">The run.</param>
/// <param name="NodeId">The node of the step.</param>
/// <param name="Visit">The visit of the node.</param>
/// <param name="Flow">The run's flow.</param>
/// <param name="Permissions">The permissions the run's flow holds.</param>
/// <param name="Data">What the step gave <see cref="IFlowStepEvents.WaitAsync"/> as data.</param>
public sealed record FlowParkedWait(string RunId, string NodeId, int Visit, FlowIdentity Flow, IReadOnlyList<string> Permissions, JsonNode? Data);

/// <summary>One event a parked step waits for: one exact event type (not a pattern), with the <c>match</c> and <c>filter</c> of <c>control.waitForEvent</c>.</summary>
public sealed record FlowEventWaitSpec(string Event, JsonObject? Match = null, string? Filter = null);

/// <summary>Event waits for the visit of the step that is running (a step that returns <see cref="FlowStepResult.WaitForSignal"/> afterwards).</summary>
public interface IFlowStepEvents
{
    /// <summary>
    /// Registers the waits of this visit, replacing those it registered before. They are rows of the store, so they survive a restart and any copy of the server delivers.
    /// After <paramref name="until"/> (ISO 8601 UTC) an event no longer resumes the run (the step's own deadline does, by the port <c>timeout</c>).
    /// </summary>
    Task WaitAsync(IReadOnlyList<FlowEventWaitSpec> specs, string until, JsonNode? data = null, CancellationToken cancellationToken = default);

    /// <summary>Drops the waits of this visit (the step found its condition true after registering them).</summary>
    Task ClearAsync(CancellationToken cancellationToken = default);
}

/// <summary>The flow a plugin trigger judges an event for, with the permissions its published version holds.</summary>
public sealed record FlowTriggerFlow(string Id, string Name, IReadOnlyList<string> Permissions);

/// <summary>The answer of <see cref="FlowEventTriggerSpec.Accept"/>: the event starts a run whose input is <see cref="Input"/>.</summary>
public sealed record FlowTriggerStart(JsonNode? Input)
{
    /// <summary>Set instead of an input when the trigger refuses an event for a reason the flow's owner must fix (<c>forbidden</c> for a missing permission, <c>not_member</c> for a project the flow is not a member of): nothing starts and the flow shows it as its last trigger error. The message names only what the flow's own config names, never data of the event.</summary>
    public FlowTriggerRefusal? Refused { get; init; }

    public static FlowTriggerStart Refusal(string code, string message) => new((JsonNode?)null) { Refused = new FlowTriggerRefusal(code, message) };
}

/// <summary>Why a plugin trigger refused an event: a code (<c>forbidden</c>, <c>not_member</c>) and a message for the flow's owner.</summary>
public sealed record FlowTriggerRefusal(string Code, string Message);

/// <summary>What a plugin's trigger type says about the events that start its flows.</summary>
public sealed class FlowEventTriggerSpec
{
    /// <summary>The event types (exact, or <c>ns:*</c>) a flow with this trigger config listens to; an empty list: none.</summary>
    public required Func<JsonObject, IReadOnlyList<string>> Events { get; init; }

    /// <summary>The most events deep (<see cref="QdEvent.Hops"/>) that may still start a run; an event as deep or deeper is dropped and logged. Default: the flows plugin's limit.</summary>
    public int? MaxHops { get; init; }

    /// <summary>
    /// Decides whether one event (of a type <see cref="Events"/> gave) starts a run of the flow, and with which input; null: it does not. May read what it needs (a store); a
    /// failure starts nothing for that flow and is logged, and never fails the batch of the other flows.
    /// </summary>
    public required Func<QdEvent, JsonObject, FlowTriggerFlow, CancellationToken, Task<FlowTriggerStart?>> Accept { get; init; }

    /// <summary>
    /// A synchronous, pure test of the event against the flow's config, called before the flow is counted or admitted (overlap, queue limits, depth): an event of another
    /// project never uses up the flow's slots. False: the event is none of this flow's business. Null: every event of <see cref="Events"/> goes on to admission.
    /// </summary>
    public Func<QdEvent, JsonObject, FlowIdentity, bool>? Matches { get; init; }
}

/// <summary>
/// Where a flow's <c>secrets.&lt;NAME&gt;</c> may come from besides the host's settings and the environment: a plugin that keeps secrets registers
/// this service and the flows engine asks it (a missing secret is null). Secret values are masked as <c>***</c> in step rows, run errors, logs and the saved state.
/// </summary>
public interface IFlowSecretService
{
    /// <summary>The value of the secret <paramref name="name"/> (<c>a/b#field</c> reads one field), or null when there is none. <paramref name="flow"/> is the flow that reads it.</summary>
    string? Get(string name, FlowSecretReader? flow = null);
}

/// <summary>The flow that reads a secret: the vault counts the use as <c>flow:&lt;id&gt;</c>.</summary>
public sealed record FlowSecretReader(string Id, string? Name = null);

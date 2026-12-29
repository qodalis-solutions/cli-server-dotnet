using Qodalis.Server.Expressions;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>Runs a step (the scripted executor of a test, or a type's <c>Execute</c>).</summary>
public delegate Task<FlowStepResult> FlowStepExecutor(FlowStepContext context, CancellationToken ct);

public sealed class FlowEngineOptions
{
    public required IFlowsStore Store { get; init; }
    public required FlowStepRegistry Registry { get; init; }
    public required CompiledCache Compiled { get; init; }
    public required IQdEventBus EventBus { get; init; }

    /// <summary>The clock of every time the engine reads or writes, and of the step timeouts and lease renewals.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public ILogger? Logger { get; init; }
    public FlowsServiceSettings Settings { get; init; } = new();

    /// <summary>Resolves <c>secrets.&lt;NAME&gt;</c> while a step's config is rendered.</summary>
    public FlowSecretResolver? Secrets { get; init; }

    /// <summary>Test hook: a scripted executor for a node id, used instead of its step type's <c>Execute</c>.</summary>
    public IReadOnlyDictionary<string, FlowStepExecutor>? Executors { get; init; }

    /// <summary>Called with the delay when a run waits for a time due within the worker interval.</summary>
    public Action<TimeSpan>? Wake { get; init; }

    /// <summary>
    /// A run is about to end (contract 22.5, ending a run is repeatable): awaited before the final save, only for runs that can have something to clean up (a graph with a task or
    /// subflow step, or a run another run started), with the run as it will be saved. It closes tasks, cancels children and tells the parent; idempotent, so a crash before the save repeats it.
    /// </summary>
    public Func<FlowRunRecord, FlowRunEndFlags, Task>? BeforeRunEnd { get; init; }

    /// <summary>A run ended and was saved: told for the same runs, never awaited. Catches what a step still running (abandoned by a cancel) made after the first pass.</summary>
    public Action<FlowRunRecord, FlowRunEndFlags>? OnRunEnd { get; init; }

    /// <summary>The event waits of a step that parks on events (<see cref="FlowStepContext.Events"/>): the flows plugin's <see cref="FlowEventWaiters.EventsFor"/>.</summary>
    public Func<string, string, int, string, FlowIdentity, IReadOnlyList<string>, Func<DateTimeOffset>, IFlowStepEvents>? EventWaits { get; init; }

    /// <summary>True when a guard of another plugin may hide the data of this flow's runs: the events of its runs then carry no error texts (anyone with <c>flows:read</c> gets them).</summary>
    public Func<FlowIdentity, Task<bool>>? Restricts { get; init; }
}

/// <summary>What a finished run's graph holds that needs cleaning up when the run ends.</summary>
/// <param name="Task">The graph has a <c>human.task</c> step: its open tasks are cancelled.</param>
/// <param name="Subflow">The graph has a <c>control.subflow</c> step: the runs it waits for are cancelled.</param>
/// <param name="EventWait">The graph has a <c>control.waitForEvent</c> step: the rows of its waits are deleted by run id.</param>
public sealed record FlowRunEndFlags(bool Task, bool Subflow = false, bool EventWait = false);

/// <summary>A token of a run: where it is, which visit of that node, which attempt, and whether it waits.</summary>
/// <param name="Signal">The wait is for a signal: resuming by time is the port <c>timeout</c>.</param>
/// <param name="Result">What <c>IFlowsStore.SignalRunAsync</c> delivered (<c>{ port?, output?, vars?, error? }</c>): the node completes with it when the run resumes.</param>
internal sealed record FlowToken(string Id, string NodeId, int Visit, int Attempt, bool Wait = false, bool Signal = false, JsonObject? Result = null, string? From = null, string? Via = null, bool Pause = false);

/// <summary>The engine's view of <c>FlowRunRecord.State</c>: <c>{ tokens, vars, steps, visits, stepCount }</c>.</summary>
internal sealed class FlowRunState
{
    public List<FlowToken> Tokens { get; set; } = [];
    public JsonObject Vars { get; set; } = new();
    public JsonObject Steps { get; set; } = new();
    public Dictionary<string, int> Visits { get; } = new(StringComparer.Ordinal);
    public int StepCount { get; set; }

    /// <summary>The active time (milliseconds) the run used in earlier claims: <c>maxRunSeconds</c> counts it, so a reclaimed run does not get a new budget.</summary>
    public long ActiveMs { get; set; }

    /// <summary>Debug runs only: the pause rules, breakpoints and mocks (contract 23.3).</summary>
    public FlowDebugState? Debug { get; set; }

    /// <summary>The last failure that was routed on (an error branch or <c>continue</c>): <c>{ step, code, message }</c>, <c>run.error</c> in the context.</summary>
    public JsonObject? LastError { get; set; }

    public int VisitsOf(string nodeId) => Visits.GetValueOrDefault(nodeId);

    public static FlowRunState Parse(JsonObject json)
    {
        var state = new FlowRunState
        {
            Vars = json["vars"] is JsonObject vars ? (JsonObject)vars.DeepClone() : new JsonObject(),
            Steps = json["steps"] is JsonObject steps ? (JsonObject)steps.DeepClone() : new JsonObject(),
            StepCount = FlowExpression.IsNumber(json["stepCount"], out var count) ? (int)count : 0,
            ActiveMs = FlowExpression.IsNumber(json["activeMs"], out var active) ? (long)active : 0,
            Debug = json["debug"] is JsonObject debug ? FlowDebugState.Parse(debug) : null,
            LastError = json["lastError"] is JsonObject lastError ? (JsonObject)lastError.DeepClone() : null,
        };
        foreach (var token in (json["tokens"] as JsonArray ?? []).OfType<JsonObject>())
        {
            state.Tokens.Add(new FlowToken(
                FlowModel.Text(token, "id") ?? "", FlowModel.Text(token, "nodeId") ?? "",
                FlowExpression.IsNumber(token["visit"], out var visit) ? (int)visit : 1,
                FlowExpression.IsNumber(token["attempt"], out var attempt) ? (int)attempt : 1,
                FlowExpression.IsBool(token["wait"], out var wait) && wait,
                FlowExpression.IsBool(token["signal"], out var signal) && signal,
                token["result"] is JsonObject result ? (JsonObject)result.DeepClone() : null,
                FlowModel.Text(token, "from"), FlowModel.Text(token, "via"),
                FlowExpression.IsBool(token["pause"], out var pause) && pause));
        }
        if (json["visits"] is JsonObject visits)
            foreach (var (key, value) in visits)
                if (FlowExpression.IsNumber(value, out var n)) state.Visits[key] = (int)n;
        return state;
    }

    public JsonObject ToJson()
    {
        var visits = new JsonObject();
        foreach (var (key, value) in Visits) visits[key] = value;
        var json = new JsonObject
        {
            ["tokens"] = new JsonArray([.. Tokens.Select(t =>
            {
                var o = new JsonObject { ["id"] = t.Id, ["nodeId"] = t.NodeId, ["visit"] = t.Visit, ["attempt"] = t.Attempt };
                if (t.Wait) o["wait"] = true;
                if (t.Signal) o["signal"] = true;
                if (t.Result != null) o["result"] = t.Result.DeepClone();
                if (t.From != null) { o["from"] = t.From; o["via"] = t.Via; }
                if (t.Pause) o["pause"] = true;
                return (JsonNode?)o;
            })]),
            ["vars"] = Vars.DeepClone(),
            ["steps"] = Steps.DeepClone(),
            ["visits"] = visits,
            ["stepCount"] = StepCount,
        };
        if (ActiveMs > 0) json["activeMs"] = ActiveMs;
        if (Debug != null) json["debug"] = Debug.ToJson();
        if (LastError != null) json["lastError"] = LastError.DeepClone();
        return json;
    }
}

/// <summary>
/// Advances a claimed run (contract section 9): moves its token until the run waits or ends, writes checkpoints as in section 9a (pure steps in memory,
/// rows buffered; one transaction before a step with side effects, one after it, one at a wait and one at the end), and never writes after its claim is lost.
/// Time comes only from the <see cref="TimeProvider"/>.
/// </summary>
public sealed class FlowEngine
{
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan LeaseRenew = TimeSpan.FromSeconds(20);

    /// <summary>How often the worker looks for a cancel of the run while a step that is not inline executes.</summary>
    public static readonly TimeSpan CancelPoll = TimeSpan.FromSeconds(2);

    /// <summary>The wake time of a wait for a signal that has no deadline: far enough never to be due.</summary>
    /// <summary>How often a parent that waits on a child looks at it (the signal that normally wakes it may have been lost).</summary>
    public static readonly TimeSpan ChildLook = TimeSpan.FromMinutes(5);

    public const string NoDeadline = "9999-12-31T23:59:59.999Z";

    public const int MaxRowBytes = 256 * 1024;
    public const int RowPreviewChars = 4096;
    public const int MaxOutputBytes = 1024 * 1024;
    public const int MaxStateBytes = 4 * 1024 * 1024;
    public const long MaxRetryDelayMs = 3_600_000;

    /// <summary>Failures a retry cannot change.</summary>
    private static readonly HashSet<string> NeverRetried = new(["config_error", "permission_denied", "step_unavailable"], StringComparer.Ordinal);

    private static readonly JsonSerializerOptions SizeOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly FlowEngineOptions _options;
    private readonly IFlowsStore _store;
    private readonly IQdEventBus _bus;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, TaskCompletionSource<CompiledGraph?>> _compiling = new(StringComparer.Ordinal);
    private CompiledGraph? _empty;

    public FlowEngine(FlowEngineOptions options)
    {
        _options = options;
        _store = options.Store;
        _bus = options.EventBus.ForSource("flows");
        _time = options.TimeProvider;
    }

    private sealed class RunAbortedException : Exception;

    /// <summary>The run's cancel was requested while a step executed: the step's token is cancelled and its result discarded.</summary>
    private sealed class StepCancelledException : Exception;

    private sealed class StepFailure(string code, string message, JsonNode? output = null)
    {
        public string Code { get; } = code;
        public string Message { get; } = message;

        /// <summary>What the step had when it failed (a command's exit code and text, an HTTP answer): kept on the row.</summary>
        public JsonNode? Output { get; } = output;
    }

    /// <summary>A step row the engine is working on (written to the store as a <see cref="FlowRunStepRecord"/>).</summary>
    private sealed class StepRow
    {
        public required int Seq { get; init; }
        public required string NodeId { get; init; }
        public required string Type { get; init; }
        public int Visit { get; init; }
        public string Status { get; set; } = FlowRunStepStatuses.Running;
        public int Attempt { get; set; }
        public string? Port { get; set; }
        public JsonNode? Input { get; set; }
        public JsonNode? Output { get; set; }
        public JsonObject? Error { get; set; }
        public string StartedAt { get; set; } = "";
        public string? CompletedAt { get; set; }

        /// <summary>Only a debug run's row has one (contract 23.2).</summary>
        public JsonObject? Trace { get; set; }

        public FlowRunStepRecord ToRecord(string runId) => new()
        {
            RunId = runId, Seq = Seq, NodeId = NodeId, Type = Type, Status = Status, Visit = Visit, Attempt = Attempt, Port = Port, Input = Input?.DeepClone(), Output = Output?.DeepClone(),
            Error = (JsonObject?)Error?.DeepClone(), StartedAt = StartedAt, CompletedAt = CompletedAt, Trace = Trace == null ? null : FlowTrace.Seal(Trace),
        };

        public static StepRow From(FlowRunStepRecord r) => new()
        {
            Seq = r.Seq, NodeId = r.NodeId, Type = r.Type, Visit = r.Visit, Status = r.Status, Attempt = r.Attempt, Port = r.Port, Input = r.Input?.DeepClone(), Output = r.Output?.DeepClone(),
            Error = (JsonObject?)r.Error?.DeepClone(), StartedAt = r.StartedAt, CompletedAt = r.CompletedAt, Trace = (JsonObject?)r.Trace?.DeepClone(),
        };
    }

    /// <summary>What one advance of a run holds.</summary>
    private sealed class Work
    {
        public required FlowRunRecord Run { get; set; }
        public required string Token { get; init; }
        public required CompiledGraph Graph { get; init; }
        public required FlowRunState State { get; init; }
        public required CancellationToken Ct { get; init; }
        public SecretMasker Masker { get; } = new();
        public Dictionary<int, StepRow> Rows { get; } = [];
        public SortedSet<int> Dirty { get; } = [];
        public HashSet<int> Persisted { get; } = [];
        public bool Cancel { get; set; }
        public bool Lost { get; set; }
        public bool AnnounceStart { get; set; }
        public bool Trimmed { get; set; }

        /// <summary>The object the expressions read, built once and kept: <c>steps</c>, <c>vars</c> and the last error in it are the live state objects, not copies.</summary>
        public JsonObject? EvalRoot { get; set; }

        public JsonObject? EvalRun { get; set; }

        /// <summary>When this server picked the run up (a start or a resume after a wait): <c>maxRunSeconds</c> counts from here.</summary>
        public required DateTimeOffset ResumedAt { get; init; }

        /// <summary>The active time of the earlier claims, as the state said when this one began.</summary>
        public long BaseActiveMs { get; set; }
    }

    private DateTimeOffset Now() => _time.GetUtcNow();

    private string Iso(DateTimeOffset? at = null) => FlowTime.Iso(at ?? Now());

    private static long SizeOf(JsonNode? value) => value == null ? 4 : Encoding.UTF8.GetByteCount(value.ToJsonString(SizeOptions));

    /// <summary>A row's input or output over 256 KB as JSON is replaced by a preview.</summary>
    private static JsonNode? LimitRow(JsonNode? value)
    {
        if (value == null) return null;
        var text = value.ToJsonString(SizeOptions);
        if (Encoding.UTF8.GetByteCount(text) <= MaxRowBytes) return value;
        return new JsonObject { ["truncated"] = true, ["preview"] = text.Length > RowPreviewChars ? text[..RowPreviewChars] : text };
    }

    /// <summary>The delay before retry number <paramref name="attempt"/> (1 for the first retry) of a policy, at most one hour.</summary>
    public static long RetryDelayMs(string strategy, long delayMs, int attempt)
    {
        var ms = strategy == "linear" ? delayMs * attempt : strategy == "exponential" ? (long)Math.Min(delayMs * Math.Pow(2, attempt - 1), long.MaxValue / 2d) : delayMs;
        return Math.Min(ms, MaxRetryDelayMs);
    }

    public async Task AdvanceAsync(FlowRunRecord run, string claimToken, CancellationToken ct)
    {
        var key = CompiledCache.Key(run.FlowId, run.FlowVersion, run.Id);
        var graph = await GraphFor(key, run);
        var missing = graph == null;
        _empty ??= FlowCompiler.Compile(new JsonObject { ["schema"] = 1, ["nodes"] = new JsonArray(), ["edges"] = new JsonArray() }, _options.Registry);
        var w = new Work
        {
            Run = run with { StartedAt = run.StartedAt ?? Iso() },
            Token = claimToken,
            Graph = graph ?? _empty,
            State = FlowRunState.Parse(run.State),
            Ct = ct,
            Cancel = run.CancelRequested,
            AnnounceStart = run.StartedAt == null,
            ResumedAt = Now(),
        };
        w.BaseActiveMs = w.State.ActiveMs;
        // A run created without reading the definition (event and schedule starts) begins with its initial variables
        if (w.State.StepCount == 0 && w.State.Tokens.Count > 0 && w.State.Tokens[0].NodeId == FlowModel.TriggerNodeId && w.State.Vars.Count == 0)
            w.State.Vars = (JsonObject)w.Graph.Variables.DeepClone();
        try
        {
            if (missing) await FinishAsync(w, FlowRunStatuses.Failed, null, Error("definition_missing", $"the definition of version {run.FlowVersion} of flow {run.FlowName} is gone"));
            else await LoopAsync(w);
        }
        finally
        {
            if (run.FlowVersion == 0 && FlowRunStatuses.Finished.Contains(w.Run.Status)) _options.Compiled.Drop(key);
        }
    }

    private static JsonObject Error(string code, string message, string? nodeId = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (nodeId != null) error["nodeId"] = nodeId;
        return error;
    }

    /// <summary>The compiled graph of the run's version: from the cache, else compiled once however many runs ask at the same time.</summary>
    private async Task<CompiledGraph?> GraphFor(string key, FlowRunRecord run)
    {
        if (_options.Compiled.Peek(key) is { } hit) return hit;
        TaskCompletionSource<CompiledGraph?>? pending;
        var owner = false;
        lock (_compiling)
        {
            if (!_compiling.TryGetValue(key, out pending))
            {
                pending = new TaskCompletionSource<CompiledGraph?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _compiling[key] = pending;
                owner = true;
            }
        }
        if (!owner) return await pending.Task;
        try
        {
            var definition = run.FlowVersion == 0 ? run.DraftDefinition : (await _store.GetVersionAsync(run.FlowId, run.FlowVersion))?.Definition;
            var graph = definition == null ? null : _options.Compiled.Compile(key, run.FlowId, definition);
            pending.SetResult(graph);
            return graph;
        }
        catch (Exception error)
        {
            pending.SetException(error);
            throw;
        }
        finally
        {
            lock (_compiling) _compiling.Remove(key);
        }
    }

    // ------------------------------------------------------------------ the loop

    private async Task LoopAsync(Work w)
    {
        var graph = w.Graph;
        var state = w.State;
        while (true)
        {
            if (w.Ct.IsCancellationRequested || w.Lost) return;
            if (state.Tokens.Count == 0)
            {
                await FinishAsync(w, FlowRunStatuses.Completed, null, null);
                return;
            }
            var tok = state.Tokens[0];
            if (w.Cancel)
            {
                await FinishAsync(w, FlowRunStatuses.Cancelled, null, null);
                return;
            }
            if (TimedOut(w) is { } late)
            {
                await FinishAsync(w, FlowRunStatuses.TimedOut, null, Error("run_timeout", late == "life"
                    ? $"the run is older than {MaxRunDays} days"
                    : $"the run was active for more than {MaxRunSeconds} seconds"));
                return;
            }
            if (tok.NodeId == FlowModel.TriggerNodeId)
            {
                Move(w, tok, FlowModel.TriggerNodeId, "out");
                continue;
            }
            if (!graph.Nodes.TryGetValue(tok.NodeId, out var node))
            {
                await FinishAsync(w, FlowRunStatuses.Failed, null, Error("step_error", $"the node {tok.NodeId} is not in the definition", tok.NodeId));
                return;
            }
            var entered = state.VisitsOf(node.Id) >= tok.Visit;
            if (entered && tok.Wait)
            {
                if (!await ResumeWaitAsync(w, node, tok)) return;
                continue;
            }
            if (!node.Inline && !w.Cancel && await _store.IsCancelRequestedAsync(w.Run.Id))
            {
                w.Cancel = true;
                continue;
            }
            var maxSteps = MaxRunSteps;
            if (!entered && state.StepCount >= maxSteps)
            {
                await FinishAsync(w, FlowRunStatuses.Failed, null, Error("step_limit", $"a run may enter at most {maxSteps} steps", node.Id));
                return;
            }
            if (w.Run.Debug && !entered && !await DebugGateAsync(w, node, tok)) return;
            // a gate that released the pause changed the token (it is no longer a wait)
            tok = state.Tokens.Count > 0 ? state.Tokens[0] : tok;
            if (!await RunNodeAsync(w, node, tok, entered)) return;
        }
    }

    /// <summary>
    /// A debug run before a step (contract 23.3): a token that was paused here is released by the debugger's answer (<c>step</c>, <c>continue</c> or <c>stop</c>; silence for an hour
    /// cancels the run with <c>debug_timeout</c>), and a run that should pause (first, each, a breakpoint, after a <c>step</c>) parks as a signal wait with the step not yet run.
    /// False when the run stopped here.
    /// </summary>
    private async Task<bool> DebugGateAsync(Work w, CompiledNode node, FlowToken tok)
    {
        var debug = w.State.Debug ??= new FlowDebugState();
        if (tok.Pause)
        {
            var answer = tok.Result;
            if (answer == null)
            {
                await FinishAsync(w, FlowRunStatuses.Cancelled, null, Error("debug_timeout", "the run stood paused for more than an hour", node.Id));
                return false;
            }
            var output = answer["output"] as JsonObject;
            var action = FlowModel.Text(output, "action");
            if (output?["breakpoints"] is JsonArray breakpoints) debug.Breakpoints = [.. breakpoints.Select(b => FlowExpression.ToText(b))];
            if (output?["mocks"] is JsonObject mocks) debug.Mocks = (JsonObject)mocks.DeepClone();
            w.State.Tokens = [new FlowToken(tok.Id, tok.NodeId, tok.Visit, tok.Attempt, From: tok.From, Via: tok.Via)];
            if (action == "stop")
            {
                w.State.Tokens = [];
                await FinishAsync(w, FlowRunStatuses.Cancelled, null, null);
                return false;
            }
            if (action == "continue")
            {
                debug.Pause = null;
                debug.Stepping = false;
            }
            else debug.Stepping = true;
            debug.Released = $"{node.Id}:{tok.Visit}";
            return true;
        }
        if (debug.Released == $"{node.Id}:{tok.Visit}") return true;
        var pause = debug.Stepping || debug.Pause == "each" || (debug.Pause == "first" && w.State.StepCount == 0) || debug.Breakpoints.Contains(node.Id);
        if (!pause) return true;
        w.State.Tokens = [new FlowToken(tok.Id, tok.NodeId, tok.Visit, tok.Attempt, true, true, From: tok.From, Via: tok.Via, Pause: true)];
        await ParkAsync(w, Iso(Now() + FlowTrace.PauseTimeout));
        return false;
    }

    private JsonObject? TraceOf(Work w, StepRow row) => w.Run.Debug ? row.Trace ??= FlowTrace.New() : null;

    private void TraceEvent(Work w, StepRow row, string what, string? detail = null)
    {
        if (TraceOf(w, row)?["events"] is not JsonArray events) return;
        var item = new JsonObject { ["at"] = Iso(), ["what"] = what };
        if (detail != null) item["detail"] = w.Masker.Text(detail);
        events.Add(item);
    }

    /// <summary>What a step decided (23.2): the test of an <c>if</c>, the value a <c>switch</c> read, a loop's turn.</summary>
    private void Decide(Work w, CompiledNode node, StepRow row, string port, JsonNode? output)
    {
        var trace = TraceOf(w, row)!;
        string Source(string key) => FlowExpression.ToText(node.Config[key]);
        if (node.Type == "control.if") trace["decision"] = new JsonObject { ["expression"] = Source("condition"), ["value"] = (output as JsonObject)?["result"]?.DeepClone(), ["port"] = port };
        else if (node.Type == "control.switch") trace["decision"] = new JsonObject { ["expression"] = Source("value"), ["value"] = (row.Input as JsonObject)?["value"]?.DeepClone(), ["port"] = port };
        else if (node.Type == "control.loop") trace["decision"] = new JsonObject { ["expression"] = "items", ["value"] = output?.DeepClone(), ["port"] = port };
    }

    private int MaxRunSeconds => _options.Settings.MaxRunSeconds ?? FlowsServiceSettings.DefaultMaxRunSeconds;

    private int MaxRunDays => _options.Settings.MaxRunDays ?? FlowsServiceSettings.DefaultMaxRunDays;

    private int MaxRunSteps => _options.Settings.MaxRunSteps ?? FlowsServiceSettings.DefaultMaxRunSteps;

    /// <summary>
    /// <c>maxRunSeconds</c> bounds the time since the run started or was last picked up (waits and tasks do not use it up: <c>"active"</c>); <c>maxRunDays</c> bounds the whole
    /// life (<c>"life"</c>). Null: within both.
    /// </summary>
    private string? TimedOut(Work w)
    {
        var now = Now();
        var started = w.Run.StartedAt != null ? ParseIso(w.Run.StartedAt) : now;
        if ((now - started).TotalMilliseconds > MaxRunDays * 86_400_000d) return "life";
        return w.BaseActiveMs + (now - w.ResumedAt).TotalMilliseconds > MaxRunSeconds * 1000d ? "active" : null;
    }

    internal static DateTimeOffset ParseIso(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    /// <summary>
    /// Whether the token of a loop comes back from the loop's own body. Not when it comes from outside it, nor over the <c>each</c> port of another loop (the loop is
    /// then inside that one, and starts over with each of its iterations).
    /// </summary>
    private static bool FromBody(Work w, CompiledNode node)
    {
        var tok = w.State.Tokens.FirstOrDefault();
        if (tok?.From == null || node.Body == null || !node.Body.Contains(tok.From)) return false;
        return !(tok.Via == "each" && tok.From != node.Id && w.Graph.Nodes.TryGetValue(tok.From, out var source) && source.Type == "control.loop");
    }

    private static void Move(Work w, FlowToken tok, string nodeId, string port)
    {
        var next = w.Graph.Next(nodeId, port);
        w.State.Tokens = next == null ? [] : [new FlowToken(tok.Id, next, w.State.VisitsOf(next) + 1, 1, From: nodeId, Via: port)];
    }

    // ------------------------------------------------------------------ rows

    private StepRow NewRow(Work w, int seq, CompiledNode node, int attempt) => new()
    {
        Seq = seq, NodeId = node.Id, Type = node.Type, Visit = w.State.Visits.TryGetValue(node.Id, out var v) ? v : 1, Attempt = attempt, StartedAt = Iso(),
    };

    private async Task<StepRow> LoadRowAsync(Work w, int seq, CompiledNode node, int attempt)
    {
        if (w.Rows.TryGetValue(seq, out var cached)) return cached;
        var page = await _store.ListStepsAsync(w.Run.Id, new FlowPageRequest(seq, 1));
        var found = page.Items.FirstOrDefault();
        return found != null && found.Seq == seq && found.NodeId == node.Id ? StepRow.From(found) : NewRow(w, seq, node, attempt);
    }

    private static void SetRow(Work w, StepRow row)
    {
        w.Rows[row.Seq] = row;
        w.Dirty.Add(row.Seq);
    }

    // ------------------------------------------------------------------ one node

    /// <summary>
    /// The context a step sees, built from references to the run's live state (<c>steps</c> and <c>vars</c> are not copied: a copy per step makes a long loop quadratic).
    /// Used for the rendering of a config and for an inline step, which run to the end before anything else touches the state. The rendered config handed to a step
    /// is its own copy (<c>Own</c> in the compiler clones whatever it takes out of the state).
    /// </summary>
    private FlowContext ContextOf(Work w)
    {
        var state = w.State;
        var root = w.EvalRoot ??= new JsonObject { ["trigger"] = w.Run.Trigger?.DeepClone() };
        var run = w.EvalRun ??= new JsonObject();
        run["id"] = w.Run.Id;
        run["correlationId"] = w.Run.CorrelationId;
        run["hops"] = w.Run.Hops;
        if (w.Run.StartedAt != null) run["startedAt"] = w.Run.StartedAt;
        if (state.LastError == null) run.Remove("error");
        else if (!ReferenceEquals(run["error"], state.LastError)) run["error"] = state.LastError;
        if (!ReferenceEquals(root["steps"], state.Steps)) root["steps"] = state.Steps;
        if (!ReferenceEquals(root["vars"], state.Vars)) root["vars"] = state.Vars;
        if (!ReferenceEquals(root["run"], run)) root["run"] = run;
        root["flow"] = new JsonObject { ["id"] = w.Run.FlowId, ["name"] = w.Run.FlowName, ["version"] = w.Run.FlowVersion };
        return new FlowContext
        {
            Trigger = root["trigger"],
            Steps = state.Steps,
            Vars = state.Vars,
            Run = new FlowRunRef(w.Run.Id, w.Run.CorrelationId, w.Run.Hops, w.Run.StartedAt),
            Flow = new FlowRef(w.Run.FlowId, w.Run.FlowName, w.Run.FlowVersion),
            Error = state.LastError,
            EvaluationRoot = root,
        };
    }

    /// <summary>
    /// A private copy of the context for a step that runs apart from the engine (a step with side effects can outlive its timeout while the run goes on and changes
    /// the state): it is already checkpointed around, so the copy costs little there.
    /// </summary>
    private static FlowContext SnapshotOf(Work w) => new()
    {
        Trigger = w.Run.Trigger?.DeepClone(),
        Steps = (JsonObject)w.State.Steps.DeepClone(),
        Vars = (JsonObject)w.State.Vars.DeepClone(),
        Run = new FlowRunRef(w.Run.Id, w.Run.CorrelationId, w.Run.Hops, w.Run.StartedAt),
        Flow = new FlowRef(w.Run.FlowId, w.Run.FlowName, w.Run.FlowVersion),
        Error = (JsonObject?)w.State.LastError?.DeepClone(),
    };

    /// <summary>Returns false when the run stopped here (finished, waiting, aborted or claim lost).</summary>
    private async Task<bool> RunNodeAsync(Work w, CompiledNode node, FlowToken tok, bool entered)
    {
        var state = w.State;
        StepRow row;
        if (!entered)
        {
            state.Visits[node.Id] = tok.Visit;
            var seq = ++state.StepCount;
            row = NewRow(w, seq, node, tok.Attempt);
        }
        else
        {
            row = await LoadRowAsync(w, state.StepCount, node, tok.Attempt);
            row.Status = FlowRunStepStatuses.Running;
            row.Attempt = tok.Attempt;
            row.Port = null;
            row.Error = null;
            row.CompletedAt = null;
        }

        if (w.Run.Debug)
        {
            var trace = TraceOf(w, row)!;
            if (trace["vars"] == null) trace["vars"] = FlowTrace.Vars(w.State.Vars, v => w.Masker.Value(v));
            TraceEvent(w, row, "started", tok.Attempt > 1 ? $"attempt {tok.Attempt}" : null);
            if (w.State.Debug?.Mocks[node.Id] is JsonObject mock)
            {
                trace["mocked"] = true;
                var mockPort = FlowModel.Text(mock, "port") ?? "out";
                TraceEvent(w, row, "mocked", $"port {mockPort}");
                row.Input = null;
                SetRow(w, row);
                return await ApplyResultAsync(w, node, tok, row, FlowStepResult.Next(mockPort, mock["output"]?.DeepClone()));
            }
        }
        var step = _options.Registry.Get(node.Type);
        FlowStepExecutor? scripted = null;
        _options.Executors?.TryGetValue(node.Id, out scripted);
        var execute = scripted ?? (step?.Execute is { } real ? new FlowStepExecutor(real) : null);
        JsonObject? rendered = null;
        FlowContext? renderContext = null;
        StepFailure? failure = null;
        var missing = step != null ? QdPermissionMatcher.Missing(w.Graph.Permissions, step.RequiredPermissions) : [];
        if (step == null || (scripted == null && !_options.Registry.IsAvailable(node.Type)) || execute == null)
        {
            var why = step?.UnavailableReason?.Invoke();
            failure = new StepFailure("step_unavailable", $"the step type {node.Type} is not available{(why != null ? $": {why}" : "")}");
        }
        else if (missing.Count > 0)
        {
            // The flow must grant what its steps need, checked again at run time (the definition may predate a type's new requirement)
            failure = new StepFailure("permission_denied", $"the flow does not grant {string.Join(", ", missing)}, which {node.Type} needs");
        }
        else
        {
            try
            {
                var context = renderContext = ContextOf(w);
                var looping = node.RenderWhileLooping != null && FromBody(w, node) && w.State.Vars[$"_loop_{node.Id}"] is JsonObject { } cursor && cursor["items"] is JsonArray;
                rendered = (looping ? node.RenderWhileLooping! : node.Render)(context.EvaluationRoot!, new FlowEvalOptions { Now = Now, Cache = _options.Registry.Expressions, SecretResolver = node.Secrets ? w.Masker.Reader(_options.Secrets, new FlowSecretReader(w.Run.FlowId, w.Run.FlowName)) : null }) as JsonObject ?? new JsonObject();
                var problems = node.Schema != null ? FlowConfigCheck.CheckRendered(node.Schema, rendered).Where(i => i.Severity == "error").ToList() : [];
                if (problems.Count > 0) failure = new StepFailure("config_error", string.Join("; ", problems.Select(p => p.Message)));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                failure = new StepFailure("config_error", error.Message);
            }
        }
        row.Input = LimitRow(w.Masker.Value(rendered));
        if (w.Run.Debug && rendered != null && failure == null) TraceOf(w, row)!["evaluations"] = FlowTrace.Evaluations(node.Config, rendered, node.Schema, v => w.Masker.Value(v));
        SetRow(w, row);

        if (failure != null) return await FailStepAsync(w, node, tok, row, failure);

        if (!node.Inline && !await CheckpointAsync(w, null)) return false;

        FlowStepResult result;
        try
        {
            result = node.Inline
                ? await RunInlineAsync(w, node, execute!, StepContext(w, node, rendered!, renderContext))
                : await RunStepAsync(w, node, execute!, rendered!);
        }
        catch (Exception error)
        {
            if (error is RunAbortedException || w.Lost || w.Ct.IsCancellationRequested) return false;
            if (error is StepCancelledException)
            {
                // The step ends cancelled (what it returns is discarded); the loop then ends the run cancelled
                TraceEvent(w, row, "aborted", "the run was cancelled");
                row.Status = FlowRunStepStatuses.Cancelled;
                row.CompletedAt = Iso();
                row.Error = null;
                SetRow(w, row);
                return true;
            }
            return await FailStepAsync(w, node, tok, row, ToFailure(error));
        }
        return await ApplyResultAsync(w, node, tok, row, result);
    }

    /// <summary>
    /// An <c>inline</c> step shares the checkpoint of the steps around it (no lease loop and no cancel look-out of its own), but has the step timeout and the abort signal like any
    /// other. A step that answers at once costs no timer.
    /// </summary>
    private async Task<FlowStepResult> RunInlineAsync(Work w, CompiledNode node, FlowStepExecutor execute, FlowStepContext context)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(w.Ct);
        Task<FlowStepResult> pending;
        try
        {
            pending = execute(context, step.Token);
        }
        catch (Exception error)
        {
            pending = Task.FromException<FlowStepResult>(error);
        }
        if (pending.IsCompleted) return await pending;
        using var finished = new CancellationTokenSource();
        var timeout = Task.Delay(TimeSpan.FromMilliseconds(Math.Min(node.Policy.TimeoutMs, int.MaxValue)), _time, finished.Token);
        try
        {
            if (await Task.WhenAny(pending, timeout) == timeout && !pending.IsCompleted)
            {
                step.Cancel();
                Observe(pending);
                throw new FlowStepException("step_timeout", $"the step did not finish within {(node.Policy.TimeoutMs / 1000d).ToString(CultureInfo.InvariantCulture)} seconds");
            }
            try
            {
                return await pending;
            }
            catch when (w.Ct.IsCancellationRequested)
            {
                throw new RunAbortedException();
            }
        }
        finally
        {
            await finished.CancelAsync();
            try
            {
                await timeout;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private static StepFailure ToFailure(Exception error) =>
        error is FlowStepException step ? new StepFailure(step.Code, step.Message, step.Output) : new StepFailure("step_error", error.Message);

    /// <param name="context">The context the config was rendered with, reused by an inline step (nothing changes the state between the two, and copying a big state twice per step is what makes a long loop slow).</param>
    private FlowStepContext StepContext(Work w, CompiledNode node, JsonObject config, FlowContext? context = null)
    {
        var name = $"flow:{w.Run.FlowName}";
        var logger = _options.Logger;
        var masker = w.Masker;
        return new FlowStepContext
        {
            Config = config,
            SourceConfig = node.Config,
            Context = context ?? (node.Inline ? ContextOf(w) : SnapshotOf(w)),
            IdempotencyKey = $"{w.Run.Id}:{node.Id}:{w.State.VisitsOf(node.Id)}",
            TimeoutMs = (int)Math.Min(node.Policy.TimeoutMs, int.MaxValue),
            // `Flow` says that a command or a tool this step runs acts as the flow (plugins that know flows, tasks among them, check its memberships and count one more level of depth)
            Caller = new QdPrincipal(name, name, [.. w.Graph.Permissions]) { Flow = new QdPrincipalFlow(w.Run.FlowId, w.Run.FlowName, w.Run.Id, w.Run.Hops, w.Run.CorrelationId) },
            Logger = logger == null ? null : new MaskedStepLogger(logger, masker),
            Now = Now,
            Flow = new FlowRef(w.Run.FlowId, w.Run.FlowName, w.Run.FlowVersion),
            RunId = w.Run.Id,
            NodeId = node.Id,
            Visit = w.State.VisitsOf(node.Id),
            FromBody = node.Body != null ? FromBody(w, node) : null,
            Secrets = masker.Reader(_options.Secrets, new FlowSecretReader(w.Run.FlowId, w.Run.FlowName)),
            Debug = w.Run.Debug,
            Events = _options.EventWaits != null && _options.Registry.Get(node.Type)?.ParksOnEvents == true
                ? _options.EventWaits(w.Run.Id, node.Id, w.State.VisitsOf(node.Id), node.Type, new FlowIdentity(w.Run.FlowId, w.Run.FlowName), [.. w.Graph.Permissions], Now)
                : null,
        };
    }

    private sealed class MaskedStepLogger(ILogger logger, SecretMasker masker) : IFlowStepLogger
    {
        public void Log(string level, string message)
        {
            var mapped = level switch { "debug" => LogLevel.Debug, "warn" => LogLevel.Warning, "error" => LogLevel.Error, _ => LogLevel.Information };
            logger.Log(mapped, "{Message}", masker.Text(message));
        }
    }

    /// <summary>
    /// Runs a step with its timeout, renewing the lease while it works and looking for a cancel of the run every <see cref="CancelPoll"/>; throws when the engine is stopped
    /// or the claim is lost, and <see cref="StepCancelledException"/> when the run was cancelled meanwhile (the step's token is cancelled and whatever it returns is discarded).
    /// </summary>
    private async Task<FlowStepResult> RunStepAsync(Work w, CompiledNode node, FlowStepExecutor execute, JsonObject config)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(w.Ct);
        using var finished = new CancellationTokenSource();
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = step.Token.Register(() => aborted.TrySetResult());
        var timeout = Task.Delay(TimeSpan.FromMilliseconds(Math.Min(node.Policy.TimeoutMs, int.MaxValue)), _time, finished.Token);
        var lease = RenewLeaseLoopAsync(w, step, finished.Token);
        var lookout = CancelLookoutAsync(w, cancelled, finished.Token);
        Task<FlowStepResult> pending;
        try
        {
            pending = execute(StepContext(w, node, config), step.Token);
        }
        catch (Exception error)
        {
            pending = Task.FromException<FlowStepResult>(error);
        }
        try
        {
            var winner = await Task.WhenAny(pending, timeout, aborted.Task, cancelled.Task);
            if (cancelled.Task.IsCompleted)
            {
                // Whatever the step returns from now on is discarded
                await step.CancelAsync();
                Observe(pending);
                throw new StepCancelledException();
            }
            if (winner == timeout && !pending.IsCompleted)
            {
                step.Cancel();
                Observe(pending);
                throw new FlowStepException("step_timeout", $"the step did not finish within {(node.Policy.TimeoutMs / 1000d).ToString(CultureInfo.InvariantCulture)} seconds");
            }
            if (winner == aborted.Task && !pending.IsCompleted)
            {
                Observe(pending);
                throw new RunAbortedException();
            }
            try
            {
                return await pending;
            }
            catch when (step.IsCancellationRequested)
            {
                throw new RunAbortedException();
            }
        }
        finally
        {
            await finished.CancelAsync();
            foreach (var loop in new[] { lease, lookout })
            {
                try
                {
                    await loop;
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    /// <summary>Looks for a cancel of the run every <see cref="CancelPoll"/> while a step works; completes <paramref name="cancelled"/> when there is one.</summary>
    private async Task CancelLookoutAsync(Work w, TaskCompletionSource cancelled, CancellationToken stop)
    {
        while (true)
        {
            await Task.Delay(CancelPoll, _time, stop);
            try
            {
                if (await _store.IsCancelRequestedAsync(w.Run.Id, stop))
                {
                    w.Cancel = true;
                    cancelled.TrySetResult();
                    return;
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _options.Logger?.LogWarning("flows: looking for a cancel of run {RunId} failed: {Message}", w.Run.Id, error.Message);
            }
        }
    }

    private static void Observe(Task task) => task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>Renews the lease every 20 seconds while a step works; a lost claim cancels the step.</summary>
    private async Task RenewLeaseLoopAsync(Work w, CancellationTokenSource step, CancellationToken stop)
    {
        while (true)
        {
            await Task.Delay(LeaseRenew, _time, stop);
            try
            {
                if (!await _store.RenewLeaseAsync(w.Run.Id, w.Token, Iso(Now() + Lease)))
                {
                    w.Lost = true;
                    await step.CancelAsync();
                    return;
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _options.Logger?.LogWarning("flows: renewing the lease of run {RunId} failed: {Message}", w.Run.Id, error.Message);
            }
        }
    }

    private async Task<bool> ApplyResultAsync(Work w, CompiledNode node, FlowToken tok, StepRow row, FlowStepResult result)
    {
        var state = w.State;
        result = NormalizeNumbers(result);

        if (result is FlowStepWait wait)
        {
            // A signal wait without a deadline lasts until the signal (the claim query never sees a far date as due)
            var wakeAt = wait.Until ?? NoDeadline;
            // A parent that waits on a child also looks at it now and then: a child that ended unseen (a crash after its end) still lets the parent go on
            if (wait.Signal && node.Type == "control.subflow" && string.CompareOrdinal(Iso(Now() + ChildLook), wakeAt) < 0) wakeAt = Iso(Now() + ChildLook);
            row.Status = FlowRunStepStatuses.Waiting;
            row.CompletedAt = null;
            row.Error = null;
            if (wait.Note != null) row.Output = LimitRow(w.Masker.Value(wait.Note));
            if (w.Run.Debug)
                TraceEvent(w, row, "parked", wait.Note is JsonObject { } parkNote && FlowExpression.IsString(parkNote["event"], out var parkEvent) ? $"event {parkEvent}"
                    : wait.Signal ? $"signal{(wait.Until != null ? $", until {wait.Until}" : "")}" : $"until {wakeAt}");
            SetRow(w, row);
            state.Tokens = [new FlowToken(tok.Id, node.Id, tok.Visit, tok.Attempt, true, wait.Signal, From: tok.From, Via: tok.Via)];
            return await ParkAsync(w, wakeAt);
        }

        if (result is FlowStepEnd end)
        {
            if (end.Completed)
            {
                row.Status = FlowRunStepStatuses.Completed;
                row.Port = null;
                row.Output = LimitRow(w.Masker.Value(end.Output));
                row.CompletedAt = Iso();
                SetRow(w, row);
                state.Steps[node.Id] = new JsonObject { ["output"] = end.Output?.DeepClone() };
                state.Tokens = [];
                await FinishAsync(w, FlowRunStatuses.Completed, end.Output, null);
                return false;
            }
            return await FailStepAsync(w, node, tok, row, new StepFailure(end.Error?.Code ?? "failed", end.Error?.Message ?? "failed"), true);
        }

        var next = (FlowStepNext)result;
        var output = next.Output;
        if (SizeOf(output) > MaxOutputBytes) return await FailStepAsync(w, node, tok, row, new StepFailure("step_error", "the step output is larger than 1 MB"));
        row.Status = FlowRunStepStatuses.Completed;
        row.Port = next.Port;
        row.Output = LimitRow(w.Masker.Value(output));
        row.Error = null;
        row.CompletedAt = Iso();
        // A step with the `cache` option that answered from the cache (contract 35.6)
        if (node.Config["cache"] is JsonObject && output is JsonObject { } cachedOutput && cachedOutput["cached"] is JsonValue cachedFlag && cachedFlag.TryGetValue<bool>(out var fromCache) && fromCache) TraceEvent(w, row, "from cache");
        if (w.Run.Debug && !(row.Trace?["mocked"] is JsonValue m && m.TryGetValue<bool>(out var wasMocked) && wasMocked)) Decide(w, node, row, next.Port, output);
        SetRow(w, row);
        state.Steps[node.Id] = new JsonObject { ["output"] = output?.DeepClone() };
        if (next.Vars != null)
            foreach (var (key, value) in next.Vars) state.Vars[key] = value?.DeepClone();
        Move(w, tok, node.Id, next.Port);
        // The result of a step with side effects is durable before the next one starts
        if (!node.Inline && !await CheckpointAsync(w, null)) return false;
        return true;
    }

    /// <summary>A step failed: retry later, or end the row <c>failed</c> and let <c>onError</c> decide (<paramref name="endRun"/>: <c>control.fail</c> always fails the run).</summary>
    private async Task<bool> FailStepAsync(Work w, CompiledNode node, FlowToken tok, StepRow row, StepFailure failure, bool endRun = false)
    {
        var error = new JsonObject { ["code"] = failure.Code, ["message"] = w.Masker.Text(failure.Message) };
        row.Error = error;
        if (failure.Code == "step_timeout") TraceEvent(w, row, "timed out", FlowExpression.ToText(error["message"]));
        if (failure.Output != null) row.Output = LimitRow(w.Masker.Value(failure.Output));
        var policy = node.Policy;
        if (!endRun && !NeverRetried.Contains(failure.Code) && tok.Attempt <= policy.Retries)
        {
            row.Status = FlowRunStepStatuses.Waiting;
            row.CompletedAt = null;
            var delay = RetryDelayMs(policy.RetryStrategy, policy.RetryDelayMs, tok.Attempt);
            TraceEvent(w, row, "retry scheduled", $"{FlowExpression.ToText(error["message"])}; next attempt at {Iso(Now().AddMilliseconds(delay))}");
            SetRow(w, row);
            w.State.Tokens = [new FlowToken(tok.Id, node.Id, tok.Visit, tok.Attempt + 1, From: tok.From, Via: tok.Via)];
            return await ParkAsync(w, Iso(Now().AddMilliseconds(delay)));
        }
        row.Status = FlowRunStepStatuses.Failed;
        row.Port = null;
        row.CompletedAt = Iso();
        SetRow(w, row);
        // What the step had when it failed (an HTTP answer, a command's text) is readable by the error branch; over 1 MB only a preview is kept
        JsonNode? kept = failure.Output == null ? null
            : SizeOf(failure.Output) > MaxOutputBytes
                ? new JsonObject { ["truncated"] = true, ["preview"] = Truncate(failure.Output.ToJsonString(SizeOptions)) }
                : failure.Output.DeepClone();
        var entry = new JsonObject { ["error"] = error.DeepClone() };
        if (kept != null) entry["output"] = kept;
        w.State.Steps[node.Id] = entry;
        if (endRun || policy.OnError == "fail")
        {
            w.State.Tokens = [];
            var withNode = (JsonObject)error.DeepClone();
            withNode["nodeId"] = node.Id;
            await FinishAsync(w, FlowRunStatuses.Failed, null, withNode);
            return false;
        }
        w.State.LastError = new JsonObject { ["step"] = node.Id, ["code"] = error["code"]!.DeepClone(), ["message"] = error["message"]!.DeepClone() };
        Move(w, tok, node.Id, policy.OnError == "continue" ? "out" : "error");
        if (!node.Inline && !await CheckpointAsync(w, null)) return false;
        return true;
    }

    /// <summary>A step's output, note and variables leave with whole numbers without a fraction (see <see cref="FlowExpression.WholeNumbers"/>).</summary>
    private static FlowStepResult NormalizeNumbers(FlowStepResult result) => result switch
    {
        FlowStepNext next => next with { Output = FlowExpression.WholeNumbers(next.Output?.DeepClone()), Vars = next.Vars == null ? null : (JsonObject?)FlowExpression.WholeNumbers(next.Vars.DeepClone()) },
        FlowStepEnd end => end with { Output = FlowExpression.WholeNumbers(end.Output?.DeepClone()) },
        FlowStepWait wait => wait with { Note = FlowExpression.WholeNumbers(wait.Note?.DeepClone()) },
        _ => result,
    };

    private static string Truncate(string text) => text.Length > RowPreviewChars ? text[..RowPreviewChars] : text;

    /// <summary>Completes the node that waited; false when the run ended instead (a failed wait with no branch) or waits again (a retry).</summary>
    private async Task<bool> ResumeWaitAsync(Work w, CompiledNode node, FlowToken tok)
    {
        var row = await LoadRowAsync(w, w.State.StepCount, node, tok.Attempt);
        if (tok.Signal)
        {
            var delivered = FlowExpression.WholeNumbers(tok.Result) as JsonObject;
            if (delivered == null && node.Type == "control.subflow")
            {
                // Woken by the look at the child (no signal came): leave by its result if it ended, else look again later
                var childId = row.Output is JsonObject note && FlowExpression.IsString(note["runId"], out var id) ? id : null;
                var child = childId == null ? null : await _store.GetRunAsync(childId);
                if (childId != null && child == null)
                {
                    // The child was pruned or deleted: there is nothing left to wait for, and the step fails (by its error port when it has one)
                    delivered = new JsonObject { ["error"] = new JsonObject { ["code"] = "subflow_failed", ["message"] = "the flow it started is gone" } };
                }
                else if (child == null || !FlowRunStatuses.Finished.Contains(child.Status)) return await ParkAsync(w, Iso(Now() + ChildLook));
                else
                {
                    var found = FlowSubflowService.ResultOf(child);
                    delivered = new JsonObject { ["port"] = found.Port, ["output"] = found.Output?.DeepClone() };
                    if (found.Error != null) delivered["error"] = new JsonObject { ["code"] = found.Error.Code, ["message"] = found.Error.Message };
                }
            }
            if (delivered?["error"] is JsonObject failed)
                return await FailStepAsync(w, node, tok, row, new StepFailure(FlowModel.Text(failed, "code") ?? "step_error", FlowModel.Text(failed, "message") ?? "the wait failed"));
            // Woken by a signal: its result decides the port; woken by the clock: the step timed out
            var port = delivered != null ? FlowModel.Text(delivered, "port") ?? "out" : "timeout";
            var signalled = delivered != null ? delivered["output"]?.DeepClone() : new JsonObject { ["timedOut"] = true };
            // The step left by its timeout: its wait row is of no use, and stays only until the run ends otherwise
            if (delivered == null && (node.Type == "control.waitForEvent" || _options.Registry.Get(node.Type)?.ParksOnEvents == true)) await DeleteEventWaitsAsync(w.Run.Id, node.Id, tok.Visit);
            if (w.Run.Debug)
            {
                TraceEvent(w, row, "resumed", delivered != null ? $"signal: {port}" : "timer");
                if (delivered == null) TraceEvent(w, row, "timed out", "no signal came before the deadline");
                if (node.Type == "human.task") TraceOf(w, row)!["decision"] = new JsonObject { ["expression"] = "outcome", ["value"] = port, ["port"] = port };
            }
            row.Status = FlowRunStepStatuses.Completed;
            row.Port = port;
            row.Output = LimitRow(w.Masker.Value(signalled));
            row.Error = null;
            row.CompletedAt = Iso();
            SetRow(w, row);
            w.State.Steps[node.Id] = new JsonObject { ["output"] = signalled?.DeepClone() };
            if (delivered?["vars"] is JsonObject vars)
                foreach (var (key, value) in vars) w.State.Vars[key] = value?.DeepClone();
            Move(w, tok, node.Id, port);
            return true;
        }
        var resumedAt = Iso();
        TraceEvent(w, row, "resumed", "timer");
        var output = new JsonObject { ["resumedAt"] = resumedAt };
        row.Status = FlowRunStepStatuses.Completed;
        row.Port = "out";
        row.Output = output;
        row.Error = null;
        row.CompletedAt = resumedAt;
        SetRow(w, row);
        w.State.Steps[node.Id] = new JsonObject { ["output"] = output.DeepClone() };
        Move(w, tok, node.Id, "out");
        return true;
    }

    /// <summary>The run waits: one checkpoint with the buffered rows, the claim released, and a wake-up when it is due soon.</summary>
    private async Task<bool> ParkAsync(Work w, string wakeAt)
    {
        // maxRunDays bounds every wait: a run is due at the latest the moment it is older than the days it may live (then it ends timed_out)
        var lifeEnd = Iso((w.Run.StartedAt != null ? ParseIso(w.Run.StartedAt) : Now()).AddMilliseconds(MaxRunDays * 86_400_000d + 1));
        if (string.CompareOrdinal(lifeEnd, wakeAt) < 0) wakeAt = lifeEnd;
        // What it waits for, written with the park and cleared by the claim that resumes it (contract 23.1)
        var tok = w.State.Tokens.FirstOrDefault();
        var waitNode = tok != null && w.Graph.Nodes.TryGetValue(tok.NodeId, out var found) ? found : null;
        var kind = tok == null ? FlowWaitKinds.Timer
            : tok.Pause ? FlowWaitKinds.Debugger
            : !tok.Wait ? FlowWaitKinds.Retry
            : waitNode?.Type switch { "human.task" => FlowWaitKinds.Task, "control.waitForEvent" => FlowWaitKinds.Event, "control.subflow" => FlowWaitKinds.Subflow, { } t when _options.Registry.Get(t)?.ParksOnEvents == true => FlowWaitKinds.Event, _ => FlowWaitKinds.Timer };
        var stepName = tok == null ? "" : (w.Graph.Definition["nodes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(n => FlowModel.Text(n, "id") == tok.NodeId) is { } definitionNode && FlowModel.Text(definitionNode, "title") is { Length: > 0 } title ? title : tok?.NodeId ?? "";
        var row = tok != null && w.Rows.TryGetValue(w.State.StepCount, out var parked) ? parked : null;
        var (waitRef, waitDetail) = FlowWaiting.Describe(kind, row?.Output, row?.Error, tok != null ? tok.Attempt - 1 : 0, waitNode?.Policy.Retries, wakeAt, stepName);
        var waitData = FlowWaiting.DataOf(kind, row?.Output, row?.Error, tok != null ? tok.Attempt - 1 : 0, waitNode?.Policy.Retries, stepName);
        var waitSince = Iso();
        if (!await CheckpointAsync(w, n => n with
            {
                Status = FlowRunStatuses.Waiting, WakeAt = wakeAt, ClaimToken = null, LeaseUntil = null, WaitKind = kind, WaitNodeId = tok?.NodeId, WaitSince = waitSince, WaitRef = waitRef, WaitDetail = waitDetail, WaitData = waitData,
            })) return false;
        await EmitAsync(w, "flow:run-waiting");
        var delay = ParseIso(wakeAt) - Now();
        // A signal wait may have been handed a signal that came before the park (the store did it in the checkpoint): look at once
        var signalWait = w.State.Tokens.Count > 0 && w.State.Tokens[0].Signal;
        if (_options.Wake != null && (signalWait || delay.TotalMilliseconds <= (_options.Settings.WorkerIntervalMs ?? FlowsServiceSettings.DefaultWorkerIntervalMs)))
            _options.Wake(signalWait || delay < TimeSpan.Zero ? TimeSpan.Zero : delay);
        return false;
    }

    // ------------------------------------------------------------------ the end

    private async Task FinishAsync(Work w, string status, JsonNode? output, JsonObject? error)
    {
        var masked = error == null ? null : (JsonObject)error.DeepClone();
        if (masked != null && FlowExpression.IsString(masked["message"], out var message)) masked["message"] = w.Masker.Text(message);
        if (status is FlowRunStatuses.Cancelled or FlowRunStatuses.TimedOut) await CloseWaitingRowAsync(w, status, masked);
        var maskedOutput = w.Masker.Size > 0 ? w.Masker.Value(output) : output?.DeepClone();
        var completedAt = Iso();
        Func<FlowRunRecord, FlowRunRecord> ending = n => n with
        {
            Status = status, Output = maskedOutput, Error = masked, CompletedAt = completedAt, WakeAt = null, ClaimToken = null, LeaseUntil = null, WaitKind = null, WaitNodeId = null, WaitSince = null, WaitRef = null, WaitDetail = null, WaitData = null,
        };
        var flags = new FlowRunEndFlags(w.Graph.Nodes.Values.Any(n => n.Type == FlowTaskStep.StepType), w.Graph.Nodes.Values.Any(n => n.Type == "control.subflow"), w.Graph.Nodes.Values.Any(n => n.Type == "control.waitForEvent" || _options.Registry.Get(n.Type)?.ParksOnEvents == true));
        // The waits of a run that ends are deleted by run id, by whichever process ends it (before the final save, so a crash in between repeats it)
        if (flags.EventWait && !w.Lost) await DeleteEventWaitsAsync(w.Run.Id);
        var child = w.Run.Trigger is JsonObject trigger && FlowModel.Text(trigger, "kind") == "flow";
        var cleanUp = flags.Task || flags.Subflow || child;
        // Closing tasks, cancelling children and telling the parent come before the final save, so a crash in between repeats them when the run is reclaimed
        if (cleanUp && _options.BeforeRunEnd != null && !w.Lost)
        {
            try
            {
                await _options.BeforeRunEnd(ending(w.Run), flags);
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                _options.Logger?.LogWarning("flows: closing up run {RunId} before its end failed: {Message}", w.Run.Id, failure.Message);
            }
        }
        var ok = await CheckpointAsync(w, n => ending(n));
        // A step abandoned by a cancel may have parked after the first pass
        if (ok && flags.EventWait) await DeleteEventWaitsAsync(w.Run.Id);
        if (ok) await EmitAsync(w, status == FlowRunStatuses.TimedOut ? "flow:run-failed" : $"flow:run-{status}");
        if (ok && cleanUp) _options.OnRunEnd?.Invoke(w.Run, flags);
    }

    private async Task DeleteEventWaitsAsync(string runId, string? stepId = null, int? visit = null)
    {
        try
        {
            await _store.DeleteEventWaitsOfRunAsync(runId, stepId, default, visit?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            _options.Logger?.LogWarning("flows: deleting the event waits of run {RunId} failed: {Message}", runId, failure.Message);
        }
    }

    /// <summary>A run that ends while a step waits (for a signal, a time or a retry) closes that step with it: <c>cancelled</c> for a cancelled run, <c>timed_out</c> (with the run's error) for a run limit.</summary>
    private async Task CloseWaitingRowAsync(Work w, string status, JsonObject? error)
    {
        var tok = w.State.Tokens.FirstOrDefault();
        // A step waiting for a signal or a time, or for its next attempt (a retry token does not wait, its row does)
        if (tok == null || !w.Graph.Nodes.TryGetValue(tok.NodeId, out var node)) return;
        var row = await LoadRowAsync(w, w.State.StepCount, node, tok.Attempt);
        if (row.Status != FlowRunStepStatuses.Waiting || row.NodeId != node.Id) return;
        row.Status = status == FlowRunStatuses.Cancelled ? FlowRunStepStatuses.Cancelled : FlowRunStepStatuses.TimedOut;
        row.CompletedAt = Iso();
        if (status == FlowRunStatuses.TimedOut && error != null) row.Error = new JsonObject { ["code"] = error["code"]?.DeepClone(), ["message"] = error["message"]?.DeepClone() };
        SetRow(w, row);
    }

    // ------------------------------------------------------------------ checkpoints

    /// <summary>One transaction: the run, the buffered rows and the state, on the claim. False when the claim was lost (nothing was written).</summary>
    private async Task<bool> CheckpointAsync(Work w, Func<FlowRunRecord, FlowRunRecord>? patch)
    {
        if (w.Lost) return false;
        JsonObject? stateJson = null;
        w.State.ActiveMs = w.BaseActiveMs + (long)Math.Max(0, (Now() - w.ResumedAt).TotalMilliseconds);
        if (!w.Trimmed && SizeOf(stateJson = w.State.ToJson()) > MaxStateBytes)
        {
            w.Trimmed = true;
            w.State.Steps = new JsonObject();
            w.State.Vars = new JsonObject();
            w.State.Tokens = [];
            await FinishAsync(w, FlowRunStatuses.Failed, null, Error("state_too_large", "the run state is larger than 4 MB"));
            return false;
        }
        // Secret values read during the run leave the state and the output before they are saved. The working state is masked too, so a later step that
        // reads an earlier step's output or a variable sees *** where the secret was (the same as after a resume): a flow passes a secret on through
        // secrets.<NAME> in the config that needs it.
        if (w.Masker.Size > 0)
        {
            w.State.Vars = (JsonObject)w.Masker.Value(w.State.Vars)!;
            w.State.Steps = (JsonObject)w.Masker.Value(w.State.Steps)!;
            stateJson = null;
        }
        var insert = new List<FlowRunStepRecord>();
        var update = new List<FlowRunStepRecord>();
        foreach (var seq in w.Dirty) (w.Persisted.Contains(seq) ? update : insert).Add(w.Rows[seq].ToRecord(w.Run.Id));
        var next = w.Run with
        {
            Status = FlowRunStatuses.Running, State = stateJson ?? w.State.ToJson(), WakeAt = null, ClaimToken = w.Token, LeaseUntil = Iso(Now() + Lease),
            WaitKind = null, WaitNodeId = null, WaitSince = null, WaitRef = null, WaitDetail = null, WaitData = null,
        };
        if (patch != null) next = patch(next);
        if (!await _store.SaveRunAsync(next, w.Token, new FlowStepWrites(insert, update)))
        {
            w.Lost = true;
            return false;
        }
        foreach (var seq in w.Dirty) w.Persisted.Add(seq);
        w.Dirty.Clear();
        w.Run = next;
        if (w.AnnounceStart)
        {
            w.AnnounceStart = false;
            await EmitAsync(w, "flow:run-started", FlowRunStatuses.Running);
        }
        return true;
    }

    /// <summary>True when a guard of another plugin may hide the data of this flow's runs; a guard that fails restricts.</summary>
    private async Task<bool> RestrictedAsync(Work w)
    {
        if (_options.Restricts == null) return false;
        try
        {
            return await _options.Restricts(new FlowIdentity(w.Run.FlowId, w.Run.FlowName));
        }
        catch
        {
            return true;
        }
    }

    private async Task EmitAsync(Work w, string type, string? status = null)
    {
        try
        {
            var data = new Dictionary<string, object?>
            {
                ["flowId"] = w.Run.FlowId, ["name"] = w.Run.FlowName, ["runId"] = w.Run.Id, ["status"] = status ?? w.Run.Status,
            };
            if (w.Run.Error != null)
            {
                var error = (JsonObject)w.Run.Error.DeepClone();
                // A guard of another plugin may hide what a run holds from some who read the events: the error text stays out of them
                if (await RestrictedAsync(w)) error["message"] = "[hidden]";
                data["error"] = error;
            }
            await _bus.PublishAsync(type, data, QdEventAudience.WithPermission(FlowsPermissions.Read), new QdEventPublishOptions(CorrelationId: w.Run.CorrelationId, Hops: w.Run.Hops));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _options.Logger?.LogWarning("flows: publishing {Type} failed: {Message}", type, error.Message);
        }
    }
}

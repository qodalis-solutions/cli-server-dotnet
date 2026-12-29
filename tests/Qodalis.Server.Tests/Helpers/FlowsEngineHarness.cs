using Qodalis.Server.Expressions;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests.Helpers;

/// <summary>One event the bus saw.</summary>
public sealed record RecordedFlowEvent(string Type, JsonObject Data, QdEventAudience? Audience, QdEventPublishOptions? Options);

/// <summary>An event bus that records what is published.</summary>
public sealed class RecordingBus : IQdEventBus
{
    private readonly List<RecordedFlowEvent> _events = [];

    public List<RecordedFlowEvent> Events
    {
        get
        {
            lock (_events) return [.. _events];
        }
    }

    public Task PublishAsync(string type, object? data = null, QdEventAudience? audience = null, CancellationToken cancellationToken = default) =>
        PublishAsync(type, data, audience, null, cancellationToken);

    /// <summary>When set, every publish throws it (nothing is recorded).</summary>
    public Exception? Fail { get; set; }

    public Task PublishAsync(string type, object? data, QdEventAudience? audience, QdEventPublishOptions? options, CancellationToken cancellationToken = default)
    {
        if (Fail != null) return Task.FromException(Fail);
        var json = data == null ? new JsonObject() : JsonSerializer.SerializeToNode(data) as JsonObject ?? new JsonObject();
        lock (_events) _events.Add(new RecordedFlowEvent(type, json, audience, options));
        return Task.CompletedTask;
    }

    public IDisposable Subscribe(string pattern, Func<QdEvent, CancellationToken, Task> handler) => new Nothing();

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

/// <summary>A logger that keeps the formatted messages.</summary>
public sealed class RecordingLogger : ILogger
{
    private readonly List<(LogLevel Level, string Message)> _entries = [];

    public List<(LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (_entries) return [.. _entries];
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_entries) _entries.Add((logLevel, formatter(state, exception)));
    }
}

public sealed class FlowsEnvOptions
{
    public DateTimeOffset Start { get; init; } = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
    public int MaxRunSeconds { get; init; } = 86_400;
    public int? MaxRunDays { get; init; }
    public int? MaxRunSteps { get; init; }
    public int MaxParallelRuns { get; init; } = 10;
    public Dictionary<string, string>? Secrets { get; init; }
    public Dictionary<string, FlowStepExecutor>? Executors { get; init; }

    /// <summary>The store to run on (default: a new memory store).</summary>
    public IFlowsStore? Store { get; init; }

    public Action<FlowStepRegistry>? Register { get; init; }

    /// <summary>An existing clock (two instances of one server share nothing, but a test may want one clock).</summary>
    public FakeTimeProvider? Time { get; init; }
}

/// <summary>
/// The engine test environment (the port of Node's <c>env()</c>): a fake clock, a store that counts its calls, a recording bus, the registry with the
/// built-in steps, the engine and a worker that is not hosted. <see cref="Drive"/> gives the clock a push only when the run is quiescent.
/// </summary>
public sealed class FlowsEnv
{
    public readonly FakeTimeProvider Time;
    public readonly IFlowsStore Raw;
    public readonly CountingFlowsStore Store;
    public readonly FlowStepRegistry Registry = new();
    public readonly CompiledCache Compiled;
    public readonly RecordingBus Bus = new();
    public readonly RecordingLogger Logger = new();
    public readonly Dictionary<string, FlowStepExecutor> Executors;
    public readonly FlowEngine Engine;
    public readonly FlowWorker Worker;
    public readonly FlowsServiceSettings Settings;
    private int _seq;

    public FlowsEnv(FlowsEnvOptions? options = null)
    {
        options ??= new FlowsEnvOptions();
        Time = options.Time ?? new FakeTimeProvider(options.Start);
        Raw = options.Store ?? new InMemoryFlowsStore();
        Store = new CountingFlowsStore(Raw);
        FlowBuiltInSteps.Register(Registry);
        options.Register?.Invoke(Registry);
        Compiled = new CompiledCache(Registry);
        Executors = options.Executors ?? [];
        Settings = new FlowsServiceSettings { MaxRunSeconds = options.MaxRunSeconds, MaxRunDays = options.MaxRunDays, MaxRunSteps = options.MaxRunSteps, WorkerIntervalMs = 2000, MaxParallelRuns = options.MaxParallelRuns };
        FlowWorker? worker = null;
        FlowSecretResolver? secrets = null;
        if (options.Secrets != null)
        {
            var map = options.Secrets;
            secrets = FlowSecrets.CreateResolver(new FlowSecretSources { Host = n => map.GetValueOrDefault(n), Env = new Dictionary<string, string?>() });
        }
        Engine = new FlowEngine(new FlowEngineOptions
        {
            Store = Store, Registry = Registry, Compiled = Compiled, EventBus = Bus, TimeProvider = Time, Logger = Logger, Settings = Settings, Secrets = secrets, Executors = Executors,
            Wake = after => worker?.Wake(after),
        });
        Worker = worker = new FlowWorker(new FlowWorkerOptions
        {
            Store = Store, Engine = Engine, TimeProvider = Time, Settings = Settings, Limits = Compiled.MaxConcurrentRuns, Logger = Logger,
        });
    }

    public List<RecordedFlowEvent> Events => Bus.Events;

    public string Iso(DateTimeOffset at) => FlowTime.Iso(at);

    public string NowIso => FlowTime.Iso(Time.Peek);

    public async Task<FlowRecord> AddFlowAsync(JsonObject definition, string? name = null)
    {
        name ??= $"flow{Interlocked.Increment(ref _seq)}";
        var flow = new FlowRecord
        {
            Id = $"id-{name}", Name = name, Title = name, Enabled = true, PublishedVersion = 1, HasDraftChanges = false,
            Trigger = new FlowTrigger(FlowModel.Text(((JsonArray)definition["nodes"]!)[0], "type") ?? "trigger.manual"),
            CreatedAt = NowIso, UpdatedAt = NowIso, Draft = (JsonObject)definition.DeepClone(),
        };
        await Raw.InsertFlowAsync(flow);
        await Raw.InsertVersionAsync(new FlowVersionRecord { FlowId = flow.Id, Version = 1, Definition = (JsonObject)definition.DeepClone(), PublishedAt = flow.CreatedAt });
        return flow;
    }

    public async Task<FlowRunRecord> AddRunAsync(FlowRecord flow, Func<FlowRunRecord, FlowRunRecord>? over = null)
    {
        var id = $"run-{Interlocked.Increment(ref _seq)}";
        var run = new FlowRunRecord
        {
            Id = id, FlowId = flow.Id, FlowName = flow.Name, FlowVersion = 1, CorrelationId = $"corr-{id}", CreatedAt = NowIso,
            Trigger = new JsonObject { ["kind"] = "manual", ["input"] = new JsonObject(), ["data"] = new JsonObject() }, Input = new JsonObject(),
        };
        run = over?.Invoke(run) ?? run;
        var definition = run.FlowVersion == 0 ? run.DraftDefinition ?? flow.Draft : (await Raw.GetVersionAsync(flow.Id, run.FlowVersion))?.Definition ?? flow.Draft;
        var state = FlowRunRecord.EmptyState();
        state["tokens"] = new JsonArray(new JsonObject { ["id"] = "t1", ["nodeId"] = "trigger", ["visit"] = 1, ["attempt"] = 1 });
        state["vars"] = definition["variables"]?.DeepClone() ?? new JsonObject();
        run = run with { State = state };
        await Raw.InsertRunAsync(run);
        return run;
    }

    public async Task<FlowRunRecord> GetRunAsync(string id) => (await Raw.GetRunAsync(id))!;

    public async Task<List<FlowRunStepRecord>> StepsAsync(string runId) => [.. (await Raw.ListStepsAsync(runId, new FlowPageRequest(1, 1000))).Items];

    /// <summary>Ticks and lets the run advance until it is finished (advancing the clock to each wake-up).</summary>
    public async Task<FlowRunRecord> RunToEndAsync(string runId, int max = 200)
    {
        for (var i = 0; i < max; i++)
        {
            await Worker.TickAsync();
            await Drive(Worker.SettleAsync());
            var run = await GetRunAsync(runId);
            if (FlowRunStatuses.Finished.Contains(run.Status)) return run;
            if (run.Status == FlowRunStatuses.Waiting && run.WakeAt != null)
            {
                var wake = FlowEngine.ParseIso(run.WakeAt);
                if (wake > Time.Peek) Time.SetUtcNow(wake);
            }
        }
        throw new InvalidOperationException("the run did not finish");
    }

    /// <summary>
    /// False: <see cref="Drive"/> never pushes the fake clock to the next timer. For a test that counts what the engine reads while a step works and has no wait of its own:
    /// a quiet moment of a slow machine is then not mistaken for a step that is waiting on a timer (the cancel lookout's poll would fire).
    /// </summary>
    public bool AdvanceClock { get; set; } = true;

    private long Progress() => Store.Calls.Count + Bus.Events.Count + Logger.Entries.Count;

    /// <summary>
    /// Waits for <paramref name="task"/>. The fake clock is only pushed to its next timer when the run is quiescent: no store call, event or log line for a few
    /// real milliseconds, so a step that is merely slow is never timed out by the test.
    /// </summary>
    public async Task Drive(Task task, int timeoutMs = 30_000)
    {
        var watch = Stopwatch.StartNew();
        var last = Progress();
        var quiet = 0;
        while (!task.IsCompleted)
        {
            await Task.Delay(1);
            if (task.IsCompleted) break;
            var now = Progress();
            if (now != last)
            {
                last = now;
                quiet = 0;
                continue;
            }
            if (++quiet < 15) continue;
            quiet = 0;
            if (AdvanceClock && Time.NextDue is { } due) Time.Advance(due > Time.Peek ? due - Time.Peek : TimeSpan.Zero);
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("stuck: the task did not settle");
        }
        await task;
    }

    public async Task WaitUntil(Func<bool> condition, int timeoutMs = 10_000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("the condition did not become true");
            await Task.Delay(2);
        }
    }

    public async Task WaitUntil(Func<Task<bool>> condition, int timeoutMs = 10_000)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("the condition did not become true");
            await Task.Delay(2);
        }
    }
}

/// <summary>Builders and executors the engine tests share.</summary>
public static class FlowsTestKit
{
    public static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    public static JsonObject Chain(params (string Id, string Type, JsonObject? Config)[] steps) => ChainWith(null, steps);

    /// <summary>A definition: the manual trigger then the steps in a line (port <c>out</c>); <paramref name="extra"/> members (permissions, limits, variables) are added.</summary>
    public static JsonObject ChainWith(JsonObject? extra, params (string Id, string Type, JsonObject? Config)[] steps)
    {
        var nodes = new JsonArray(new JsonObject { ["id"] = "trigger", ["type"] = "trigger.manual", ["config"] = new JsonObject() });
        var edges = new JsonArray();
        for (var i = 0; i < steps.Length; i++)
        {
            nodes.Add(new JsonObject { ["id"] = steps[i].Id, ["type"] = steps[i].Type, ["config"] = steps[i].Config?.DeepClone() ?? new JsonObject() });
            edges.Add(new JsonObject { ["id"] = $"e{i + 1}", ["from"] = i == 0 ? "trigger" : steps[i - 1].Id, ["to"] = steps[i].Id, ["port"] = "out" });
        }
        var definition = new JsonObject { ["schema"] = 1, ["nodes"] = nodes, ["edges"] = edges };
        if (extra != null) foreach (var (key, value) in extra) definition[key] = value?.DeepClone();
        return definition;
    }

    public static (string, string, JsonObject?) S(string id, string type, string? config = null) => (id, type, config == null ? null : J(config));

    public static JsonObject Commands => J("""{"permissions":["commands:execute"]}""");

    /// <summary>An executor that answers <c>out</c> with <paramref name="output"/>.</summary>
    public static FlowStepExecutor Cmd(string output = """{"exitCode":0,"outputs":[],"text":"ok"}""") =>
        (_, _) => Task.FromResult(FlowStepResult.Next("out", J(output)));

    /// <summary>An executor that never answers; it ends with the cancellation of its token.</summary>
    public static FlowStepExecutor Hang() => async (_, ct) =>
    {
        await Task.Delay(Timeout.Infinite, ct);
        return FlowStepResult.Next("out");
    };

    public static void SetPolicy(JsonObject definition, int nodeIndex, string policy) => ((JsonObject)((JsonArray)definition["nodes"]!)[nodeIndex]!)["policy"] = J(policy);

    public static bool Same(JsonNode? a, JsonNode? b) => FlowVectors.Same(a, b);

    public static string Text(JsonNode? n) => FlowExpression.CompactJson(n);
}

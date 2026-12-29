using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.EfCore;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests;

/// <summary>
/// The service, the engine, the worker and the triggers together, on the real clock with short intervals (the memory store and EF Core on SQLite). The
/// objects are composed by hand because the steps that reach outside (a command, publishing an event with the run's chain) are scripted executors.
/// </summary>
public class FlowsTriggersEndToEndTests
{
    private sealed class Live : IAsyncDisposable
    {
        private readonly ServiceProvider? _provider;
        private readonly string? _file;
        public readonly IFlowsStore Store;
        public readonly QdEventBus Bus = new();
        public readonly FlowStepRegistry Registry = new();
        public readonly List<AuditEntry> Audits = [];
        public readonly FlowTriggers Triggers;
        public readonly FlowWorker Worker;
        public readonly FlowsService Service;
        public readonly Dictionary<string, FlowStepExecutor> Executors = [];

        public Live(string kind)
        {
            if (kind == "sqlite")
            {
                _file = Path.Combine(Path.GetTempPath(), $"qd-flows-e2e-{Guid.NewGuid():N}.db");
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddControllers().AddQd(qd => qd.AddFlowsEfCore(o => o.UseSqlite($"Data Source={_file}")));
                _provider = services.BuildServiceProvider();
                Store = _provider.GetRequiredService<IFlowsStore>();
            }
            else
            {
                Store = new InMemoryFlowsStore();
            }
            FlowBuiltInSteps.Register(Registry);
            var compiled = new CompiledCache(Registry);
            var settings = new FlowsServiceSettings { MaxRunSeconds = 60, WorkerIntervalMs = 20, MaxParallelRuns = 10 };
            FlowWorker? worker = null;
            var engine = new FlowEngine(new FlowEngineOptions
            {
                Store = Store, Registry = Registry, Compiled = compiled, EventBus = Bus, Settings = settings, Executors = Executors, Wake = after => worker?.Wake(after),
            });
            Triggers = new FlowTriggers(new FlowTriggersOptions
            {
                Store = Store, EventBus = Bus, IndexCheck = TimeSpan.FromMilliseconds(200), FullReconcile = TimeSpan.FromSeconds(5), WriterCoalesce = TimeSpan.FromMilliseconds(2),
                Audit = (entry, _) =>
                {
                    lock (Audits) Audits.Add(entry);
                    return Task.CompletedTask;
                },
                Wake = () => worker?.Wake(),
            });
            Worker = worker = new FlowWorker(new FlowWorkerOptions
            {
                Store = Store, Engine = engine, Settings = settings, Limits = id => Triggers.Index.Limits(id) ?? compiled.MaxConcurrentRuns(id),
            });
            Service = new FlowsService(new FlowsServiceOptions
            {
                Store = Store, Registry = Registry, EventBus = Bus, HasPermission = _ => true, Settings = settings, OnRunQueued = () => Worker.Wake(),
            });
        }

        public async Task StartAsync()
        {
            await Store.ReadyAsync();
            await Triggers.StartAsync();
            await Worker.StartAsync(CancellationToken.None);
        }

        public async Task<List<FlowRunListRow>> RunsAsync(string flowId) => [.. (await Store.ListRunsAsync(new FlowRunQuery { FlowId = flowId, Paging = new FlowPageRequest(1, 100) })).Items];

        public int Refusals
        {
            get
            {
                lock (Audits) return Audits.Count(a => a.Event == "flows.trigger.refused");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Triggers.DisposeAsync();
            await Worker.StopAsync(CancellationToken.None);
            Worker.Dispose();
            if (_provider != null) await _provider.DisposeAsync();
            if (_file != null)
            {
                SqliteConnection.ClearAllPools();
                File.Delete(_file);
            }
        }
    }

    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static async Task WaitUntil(Func<Task<bool>> condition, int timeoutMs = 15_000)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(watch.ElapsedMilliseconds < timeoutMs, "the condition did not become true");
            await Task.Delay(10);
        }
    }

    private static async Task<FlowView> CreateAsync(Live live, string name, JsonObject definition)
    {
        var flow = await live.Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = name, Definition = definition });
        await live.Service.PublishAsync(FlowsService.SystemCaller, flow.Id);
        await live.Service.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
        return flow;
    }

    /// <summary>The flow's events re-sync the index in the background: wait until it holds the flow, as an event published at once would be missed.</summary>
    private static Task IndexedAsync(Live live) => WaitUntil(() => Task.FromResult(live.Triggers.Index.Size > 0));

    private static JsonObject Definition(JsonObject trigger, params (string Id, string Type, JsonObject Config)[] steps) => DefinitionWith(null, trigger, steps);

    /// <summary>The trigger, then the steps in a line (port <c>out</c>); a <c>control.if</c> follows its <c>true</c> port.</summary>
    private static JsonObject DefinitionWith(JsonObject? extra, JsonObject trigger, (string Id, string Type, JsonObject Config)[] steps)
    {
        var nodes = new JsonArray(trigger);
        var edges = new JsonArray();
        var previous = "trigger";
        var port = "out";
        for (var i = 0; i < steps.Length; i++)
        {
            nodes.Add(new JsonObject { ["id"] = steps[i].Id, ["type"] = steps[i].Type, ["config"] = steps[i].Config });
            edges.Add(new JsonObject { ["id"] = $"e{i + 1}", ["from"] = previous, ["to"] = steps[i].Id, ["port"] = port });
            previous = steps[i].Id;
            port = steps[i].Type == "control.if" ? "true" : "out";
        }
        var definition = new JsonObject { ["schema"] = 1, ["nodes"] = nodes, ["edges"] = edges };
        if (extra != null) foreach (var (key, value) in extra) definition[key] = value?.DeepClone();
        return definition;
    }

    private static JsonObject Trigger(string type, JsonObject config) => new() { ["id"] = "trigger", ["type"] = type, ["config"] = config };

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task AHelloFlow_ManualTrigger_Set_End_CompletesThroughTheServiceAndTheWorker(string store)
    {
        await using var live = new Live(store);
        await live.StartAsync();
        var flow = await CreateAsync(live, "hello", Definition(Trigger("trigger.manual", new JsonObject()), ("greet", "control.set", J("""{"values":{"greeting":"hello"}}""")), ("done", "control.end", J("""{"output":"{{ vars.greeting }}"}"""))));
        var runId = await live.Service.StartRunAsync(flow.Id, new FlowRunRequest { Input = J("""{"who":"world"}""") }, FlowsService.SystemCaller);
        var run = await live.Service.WaitForRunAsync(FlowsService.SystemCaller, runId, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(15), Poll = TimeSpan.FromMilliseconds(20) });
        Assert.Equal(FlowRunStatuses.Completed, run.Status);
        Assert.Equal("hello", (string?)run.Output);
        var nodes = (await live.Store.ListStepsAsync(runId, new FlowPageRequest(1, 100))).Items.Select(s => s.NodeId).ToList();
        Assert.Contains("greet", nodes);
        Assert.Contains("done", nodes);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task AnEventFlow_Trigger_If_Command_PublishEvent_KeepsTheCorrelationIdAndSetsTheCausationIdAndTheHops(string store)
    {
        await using var live = new Live(store);
        var published = new EventRecorder(live.Bus, "e2e:done");
        var commands = 0;
        live.Executors["cmd"] = (_, _) =>
        {
            Interlocked.Increment(ref commands);
            return Task.FromResult(FlowStepResult.Next("out", J("""{"exitCode":0,"outputs":[],"text":"ok"}""")));
        };
        live.Executors["pub"] = async (context, ct) =>
        {
            var run = context.Context.Run;
            var causedBy = (string?)context.Context.Trigger?["id"];
            await live.Bus.PublishAsync("e2e:done", new Dictionary<string, object?> { ["ok"] = true }, null, new QdEventPublishOptions(null, FlowsEvents.Source, run.CorrelationId, causedBy, run.Hops + 1), ct);
            return FlowStepResult.Next("out");
        };
        await live.StartAsync();
        var flow = await CreateAsync(live, "vip-orders", DefinitionWith(J("""{"permissions":["commands:execute","events:publish"]}"""), Trigger("trigger.event", J("""{"event":"e2e:order","filter":"data.total > 100"}""")),
            [("check", "control.if", J("""{"condition":"trigger.data.vip == true"}""")), ("cmd", "action.command", J("""{"command":"echo vip"}""")), ("pub", "action.publishEvent", J("""{"event":"e2e:done"}""")), ("done", "control.end", new JsonObject())]));
        await IndexedAsync(live);
        await live.Bus.PublishAsync("e2e:order", new Dictionary<string, object?> { ["total"] = 50, ["vip"] = true }, null, new QdEventPublishOptions("evt-small", null, "chain-7", null, 2));
        await live.Bus.PublishAsync("e2e:order", new Dictionary<string, object?> { ["total"] = 150, ["vip"] = false }, null, new QdEventPublishOptions("evt-plain", null, null, null, 0));
        await live.Bus.PublishAsync("e2e:order", new Dictionary<string, object?> { ["total"] = 150, ["vip"] = true }, null, new QdEventPublishOptions("evt-vip", null, "chain-7", null, 2));
        await WaitUntil(async () =>
        {
            var runs = await live.RunsAsync(flow.Id);
            return runs.Count == 2 && runs.All(r => FlowRunStatuses.Finished.Contains(r.Status));
        });
        var all = await live.RunsAsync(flow.Id);
        Assert.All(all, r => Assert.Equal(FlowRunStatuses.Completed, r.Status));
        // The plain order took the false port (no command, no event); the vip order ran the command and published once
        Assert.Equal(1, commands);
        var done = Assert.Single(published.OfType("e2e:done"));
        Assert.Equal("chain-7", done.CorrelationId);
        Assert.Equal("evt-vip", done.CausationId);
        Assert.Equal(3, done.Hops);
        Assert.Equal(FlowsEvents.Source, done.Source);
        var vipRun = all.Single(r => r.CorrelationId == "chain-7");
        Assert.Equal(2, vipRun.Hops);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task AFlowThatPublishesTheEventThatTriggersItselfLoopsUntilTheHopsLimitRefusesIt(string store)
    {
        await using var live = new Live(store);
        live.Executors["pub"] = async (context, ct) =>
        {
            var run = context.Context.Run;
            var causedBy = (string?)context.Context.Trigger?["id"];
            await live.Bus.PublishAsync("loop:go", new Dictionary<string, object?>(), null, new QdEventPublishOptions(null, FlowsEvents.Source, run.CorrelationId, causedBy, run.Hops + 1), ct);
            return FlowStepResult.Next("out");
        };
        await live.StartAsync();
        var flow = await CreateAsync(live, "looper", DefinitionWith(J("""{"permissions":["events:publish"]}"""), Trigger("trigger.event", J("""{"event":"loop:go"}""")),
            [("pub", "action.publishEvent", J("""{"event":"loop:go"}""")), ("done", "control.end", new JsonObject())]));
        await IndexedAsync(live);
        await live.Bus.PublishAsync("loop:go", new Dictionary<string, object?>(), null, new QdEventPublishOptions(null, "manual", null, null, 0));
        await WaitUntil(async () => live.Refusals == 1 && (await live.RunsAsync(flow.Id)) is { Count: 8 } runs && runs.All(r => FlowRunStatuses.Finished.Contains(r.Status)));
        // No more runs follow: the chain ended at the refused event
        await Task.Delay(300);
        var all = await live.RunsAsync(flow.Id);
        Assert.Equal(8, all.Count);
        Assert.Equal(Enumerable.Range(0, 8), all.Select(r => r.Hops).Order());
        Assert.Equal(1, live.Refusals);
        Assert.All(all, r => Assert.Equal(FlowRunStatuses.Completed, r.Status));
    }
}

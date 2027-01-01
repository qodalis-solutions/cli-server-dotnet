using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.EfCore;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests;

/// <summary>
/// The service, the engine and the worker on EF Core over a SQLite file, with the statements of one store recorded and a second store (no recorder) on the same
/// file for reading, so the counts hold only what the flows code sends. The poll interval is long: the worker is woken by the service, as in a server.
/// </summary>
internal sealed class PerfRig : IAsyncDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-flows-perf-{Guid.NewGuid():N}.db");
    private readonly ServiceProvider _writer;
    private readonly ServiceProvider _reader;
    public readonly SqlRecorder Recorder = new();
    public readonly IFlowsStore Store;
    public readonly IFlowsStore Reader;
    public readonly QdEventBus Bus = new();
    public readonly FlowStepRegistry Registry = new();
    public readonly FlowWorker Worker;
    public readonly FlowTriggers? Triggers;
    public readonly FlowsService Service;
    public readonly Dictionary<string, FlowStepExecutor> Executors = [];
    public readonly FlowsServiceSettings Settings;

    public PerfRig(int workerIntervalMs = 60_000, int maxParallelRuns = 10, Action<FlowStepRegistry>? register = null, bool triggers = false, bool keepStatements = true)
    {
        ServiceProvider Open(SqlRecorder? recorder)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllers().AddQd(qd => qd.AddFlowsEfCore(o =>
            {
                o.UseSqlite($"Data Source={_file}");
                if (recorder != null) o.AddInterceptors(recorder);
            }));
            return services.BuildServiceProvider();
        }
        Recorder.Keep = keepStatements;
        _writer = Open(Recorder);
        _reader = Open(null);
        Store = _writer.GetRequiredService<IFlowsStore>();
        Reader = _reader.GetRequiredService<IFlowsStore>();
        FlowBuiltInSteps.Register(Registry);
        register?.Invoke(Registry);
        var compiled = new CompiledCache(Registry);
        Settings = new FlowsServiceSettings { MaxRunSeconds = 60, WorkerIntervalMs = workerIntervalMs, MaxParallelRuns = maxParallelRuns };
        FlowWorker? worker = null;
        var engine = new FlowEngine(new FlowEngineOptions
        {
            Store = Store, Registry = Registry, Compiled = compiled, EventBus = Bus, Settings = Settings, Executors = Executors, Wake = after => worker?.Wake(after),
        });
        if (triggers)
        {
            Triggers = new FlowTriggers(new FlowTriggersOptions
            {
                Store = Store, EventBus = Bus, IndexCheck = TimeSpan.FromMilliseconds(200), FullReconcile = TimeSpan.FromSeconds(5), WriterCoalesce = TimeSpan.FromMilliseconds(2),
                Wake = () => worker?.Wake(),
            });
        }
        Worker = worker = new FlowWorker(new FlowWorkerOptions
        {
            Store = Store, Engine = engine, Settings = Settings, Limits = id => Triggers?.Index.Limits(id) ?? compiled.MaxConcurrentRuns(id),
        });
        Service = new FlowsService(new FlowsServiceOptions
        {
            Store = Store, Registry = Registry, EventBus = Bus, HasPermission = _ => true, Settings = Settings, OnRunQueued = () => Worker.Wake(),
        });
    }

    public async Task StartAsync()
    {
        await Store.ReadyAsync();
        if (Triggers != null) await Triggers.StartAsync();
        await Worker.StartAsync(CancellationToken.None);
    }

    public async Task<FlowView> PublishAsync(string name, JsonObject definition)
    {
        await Store.ReadyAsync();
        var flow = await Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = name, Definition = definition });
        await Service.PublishAsync(FlowsService.SystemCaller, flow.Id);
        return flow;
    }

    public async Task<int> CountAsync(params string[] statuses) =>
        (await Reader.ListRunsAsync(new FlowRunQuery { Status = statuses.Length == 0 ? null : statuses, Paging = new FlowPageRequest(1, 1) })).Total;

    /// <summary>Waits until every run is finished (nothing queued, running or waiting).</summary>
    public async Task IdleAsync(int timeoutMs = 60_000)
    {
        var watch = Stopwatch.StartNew();
        while (await CountAsync(FlowRunStatuses.Active.ToArray()) > 0)
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("the runs did not finish");
            await Task.Delay(5);
        }
        await Worker.SettleAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Triggers != null) await Triggers.DisposeAsync();
        await Worker.StopAsync(CancellationToken.None);
        Worker.Dispose();
        await _writer.DisposeAsync();
        await _reader.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_file)) File.Delete(_file);
    }
}

/// <summary>Port of Node's flows-performance.test.ts (contract section 9a), plus the checks of the .NET store's statements that the Node suite makes in flows-store.test.ts.</summary>
public class FlowsPerformanceTests
{
    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static string Kind(string sql) => sql.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToUpperInvariant();

    private static FlowStepType Touch(string type = "perf.touch", bool inline = false) => new()
    {
        Type = type, Title = "Touch", Group = "perf", Ports = ["out"], ConfigSchema = J("""{"type":"object","properties":{}}"""), Inline = inline,
        Execute = (_, _) => Task.FromResult(FlowStepResult.Next("out", J("""{"ok":true}"""))),
    };

    private static JsonObject Chain(string type, int count, JsonObject? trigger = null, JsonObject? extra = null)
    {
        var nodes = new JsonArray(trigger ?? new JsonObject { ["id"] = "trigger", ["type"] = "trigger.manual", ["config"] = new JsonObject() });
        var edges = new JsonArray();
        var previous = "trigger";
        for (var i = 0; i < count; i++)
        {
            nodes.Add(new JsonObject { ["id"] = $"s{i}", ["type"] = type, ["config"] = new JsonObject() });
            edges.Add(new JsonObject { ["id"] = $"e{i}", ["from"] = previous, ["to"] = $"s{i}", ["port"] = "out" });
            previous = $"s{i}";
        }
        nodes.Add(new JsonObject { ["id"] = "done", ["type"] = "control.end", ["config"] = new JsonObject() });
        edges.Add(new JsonObject { ["id"] = "last", ["from"] = previous, ["to"] = "done", ["port"] = "out" });
        var definition = new JsonObject { ["schema"] = 1, ["nodes"] = nodes, ["edges"] = edges };
        if (extra != null) foreach (var (key, value) in extra) definition[key] = value?.DeepClone();
        return definition;
    }

    private static async Task<List<string>> RunOnceAsync(PerfRig rig, string flowId)
    {
        rig.Recorder.Reset();
        var runId = await rig.Service.StartRunAsync(flowId, new FlowRunRequest(), FlowsService.SystemCaller);
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var run = await rig.Reader.GetRunAsync(runId);
            if (run != null && FlowRunStatuses.Finished.Contains(run.Status))
            {
                Assert.Equal(FlowRunStatuses.Completed, run.Status);
                break;
            }
            Assert.True(watch.ElapsedMilliseconds < 20_000, "the run did not finish");
            await Task.Delay(5);
        }
        // The worker may still be finishing its last write
        await Task.Delay(100);
        return rig.Recorder.Statements;
    }

    [Fact]
    public async Task StatementsPerRun_50InlineStepsAreOneCheckpointTransaction_10StepsWithSideEffectsACheckpointBeforeAndAfterEach()
    {
        await using var rig = new PerfRig(register: r =>
        {
            r.Register(Touch(), "perf");
            r.Register(Touch("perf.pure", inline: true), "perf");
        });
        await rig.StartAsync();
        var pure = await rig.PublishAsync("pure", Chain("perf.pure", 50));
        var slow = await rig.PublishAsync("slow", Chain("perf.touch", 10));
        var pureStatements = await RunOnceAsync(rig, pure.Id);
        var slowStatements = await RunOnceAsync(rig, slow.Id);
        static int Begins(List<string> list) => list.Count(s => s == "BEGIN");
        // The start of the run and the checkpoint at the end (a claim is one conditional update, no transaction): the 50 pure steps cost no round trip of their own
        Assert.Equal(2, Begins(pureStatements));
        Assert.True(pureStatements.Count <= 36, string.Join("\n", pureStatements));
        // The 51 step rows are written in multi-row inserts of 10
        Assert.Equal(6, pureStatements.Count(s => s.StartsWith("INSERT INTO \"QdFlowRunSteps\"", StringComparison.Ordinal)));
        // A step with side effects: a checkpoint before it (its running row) and one when it finishes, the last two merge with the end
        Assert.True(Begins(slowStatements) >= 10, string.Join("\n", slowStatements));
        Assert.True(Begins(slowStatements) <= 2 * 10 + 3);
        Assert.True(Begins(slowStatements) > Begins(pureStatements) + 8);
    }

    [Fact]
    public async Task ClaimingABatchIsOneUpdateHoweverManyRunsItTakes()
    {
        await using var rig = new PerfRig();
        var flow = await rig.PublishAsync("batch", Chain("control.set", 0));
        for (var i = 0; i < 10; i++) await rig.Service.StartRunAsync(flow.Id, new FlowRunRequest(), FlowsService.SystemCaller);
        rig.Recorder.Reset();
        var now = DateTimeOffset.UtcNow;
        var claimed = await rig.Store.ClaimRunsAsync(FlowTime.Iso(now), 10, new FlowClaim("t", FlowTime.Iso(now.AddMinutes(1))), _ => 100);
        Assert.Equal(10, claimed.Count);
        Assert.Single(rig.Recorder.Statements.Where(s => Kind(s) == "UPDATE"));
        Assert.Empty(rig.Recorder.Statements.Where(s => Kind(s) == "BEGIN"));
    }

    [Fact]
    public async Task TheTriggerPathReadsNoDocument_MatchingEventsCostOneDedupReadOneInsertAndOneCounterUpdatePerBatch()
    {
        var recorder = new SqlRecorder();
        var file = Path.Combine(Path.GetTempPath(), $"qd-flows-perf-trig-{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd => qd.AddFlowsEfCore(o => o.UseSqlite($"Data Source={file}").AddInterceptors(recorder)));
        await using var provider = services.BuildServiceProvider();
        try
        {
            var store = provider.GetRequiredService<IFlowsStore>();
            await store.ReadyAsync();
            await using var e = new TriggersEnv(new TriggersEnvOptions { Store = store });
            for (var i = 0; i < 5; i++) await e.EventFlow("perf:ping", name: $"on-ping-{i}");
            await e.Triggers.StartAsync();
            await e.Settle();
            recorder.Reset();
            for (var i = 0; i < 100; i++) await e.Emit("perf:ping", TriggersEnv.D(("i", i)));
            await e.Settle();
            Assert.Equal(0, e.Triggers.Dropped);
            var statements = recorder.Statements;
            Assert.Equal(500, (await store.ListRunsAsync(new FlowRunQuery { Paging = new FlowPageRequest(1, 1) })).Total);
            // Reads: the dedup keys of a batch, and the grouped counters of the flows it touched; never a flow, version or run row
            var reads = statements.Where(s => Kind(s) == "SELECT").ToList();
            foreach (var sql in reads) Assert.Matches(@"^SELECT ""q""\.""DedupKey""|COUNT\(", sql);
            // The group handler writes the starts of every batch it is given before it returns: one dedup read, one counter read and one insert (or two, the driver limit) per delivered batch
            var begins = statements.Count(s => s == "BEGIN");
            Assert.True(begins is >= 1 and <= 100, $"{begins} batches for 100 events published one by one");
            Assert.True(reads.Count <= 2 * begins, $"reads {reads.Count}, begins {begins}, inserts {statements.Count(s => s.StartsWith("INSERT INTO \"QdFlowRuns\"", StringComparison.Ordinal))}");
            Assert.True(statements.Count(s => s.StartsWith("INSERT INTO \"QdFlowRuns\"", StringComparison.Ordinal)) <= 2 * begins);
            Assert.DoesNotContain("QdFlowVersions", string.Join("\n", statements));
            Assert.True(statements.Count(s => s.StartsWith("UPDATE \"QdFlows\"", StringComparison.Ordinal)) <= 5 * begins);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    /// <summary>The 10,500 events: scale by purpose (55 s on CI), run by <c>--filter Category=Heavy</c>; <see cref="ABurstOf250Events_IsStoredInBatchesOfAtMost100_WithoutAStartDropped"/> is the same check on every pull request.</summary>
    [Fact]
    [Trait("Category", "Heavy")]
    public Task ABurstOf10500Events_IsStoredInBatchesOfAtMost100_WithoutAStartDropped() => ABurstIsStoredInBatchesOfAtMost100(10_500);

    [Fact]
    public Task ABurstOf250Events_IsStoredInBatchesOfAtMost100_WithoutAStartDropped() => ABurstIsStoredInBatchesOfAtMost100(250);

    private static async Task ABurstIsStoredInBatchesOfAtMost100(int events)
    {
        Assert.Equal(10_000, FlowTriggers.MaxPendingStarts);
        Assert.Equal(100, FlowTriggers.InsertBatchSize);
        await using var e = new TriggersEnv();
        await e.EventFlow("perf:burst", limits: TriggersEnv.J("""{"maxQueued":100000}"""), name: "burst");
        await e.Triggers.StartAsync();
        await e.Settle();
        var sizes = new List<int>();
        e.Store.OnInsertRuns = runs =>
        {
            lock (sizes) sizes.Add(runs.Count);
            return Task.CompletedTask;
        };
        // The group handler writes the starts of its batch before it returns, so the queue (which protects the schedule writer) never fills
        for (var i = 0; i < events; i++) await e.Emit("perf:burst", TriggersEnv.D(("i", i)));
        await e.Settle();
        Assert.Equal(0, e.Triggers.Dropped);
        lock (sizes)
        {
            Assert.True(sizes.Max() <= 100);
            Assert.Equal(events, sizes.Sum());
        }
    }

    [Fact]
    public async Task ABacklogIsDrainedWithoutWaitingForThePoll_200QueuedRunsFinishWhileThePollIntervalIsAMinute()
    {
        await using var rig = new PerfRig(workerIntervalMs: 60_000, maxParallelRuns: 10);
        var flow = await rig.PublishAsync("backlog", Chain("control.set", 0));
        for (var i = 0; i < 200; i++) await rig.Service.StartRunAsync(flow.Id, new FlowRunRequest(), FlowsService.SystemCaller);
        var started = Stopwatch.StartNew();
        await rig.Worker.StartAsync(CancellationToken.None);
        rig.Worker.Wake();
        await rig.IdleAsync(50_000);
        // what is claimed is that the backlog does not wait for the 60 s poll; how fast a loaded machine runs 200 runs is not
        Assert.True(started.ElapsedMilliseconds < 45_000, $"{started.ElapsedMilliseconds} ms");
        Assert.Equal(200, await rig.CountAsync(FlowRunStatuses.Completed));
    }

    [Fact]
    public async Task TheStepCatalogIsBuiltOncePerRegistrySignature_AndAgainAfterARegistryChange()
    {
        await using var rig = new PerfRig();
        var before = rig.Registry.CatalogBuilds;
        var first = rig.Service.StepCatalog(FlowsService.SystemCaller);
        for (var i = 0; i < 5; i++) rig.Service.StepCatalog(FlowsService.SystemCaller);
        Assert.True(rig.Registry.CatalogBuilds - before <= 1);
        Assert.Same(first, rig.Service.StepCatalog(FlowsService.SystemCaller));
        var afterFirst = rig.Registry.CatalogBuilds;
        // A registry change builds it again, once
        rig.Registry.Register(Touch(), "perf");
        Assert.Contains(rig.Service.StepCatalog(FlowsService.SystemCaller), s => s.Type == "perf.touch");
        rig.Service.StepCatalog(FlowsService.SystemCaller);
        Assert.Equal(afterFirst + 1, rig.Registry.CatalogBuilds);
        rig.Registry.Unregister("perf.touch");
        Assert.DoesNotContain(rig.Service.StepCatalog(FlowsService.SystemCaller), s => s.Type == "perf.touch");
        Assert.Equal(afterFirst + 2, rig.Registry.CatalogBuilds);
    }

    [Fact]
    public async Task TheCatalogFollowsTheAvailabilityOfAType()
    {
        var available = true;
        await using var rig = new PerfRig(register: r => r.Register(Touch() with { Available = () => available }, "perf"));
        Assert.True(rig.Service.StepCatalog(FlowsService.SystemCaller).First(s => s.Type == "perf.touch").Available);
        available = false;
        Assert.False(rig.Service.StepCatalog(FlowsService.SystemCaller).First(s => s.Type == "perf.touch").Available);
    }

    [Fact]
    public async Task TheListsOfFlowsAndRunsReadNoDefinitionStateTriggerInputOrOutputColumn()
    {
        await using var rig = new PerfRig();
        await rig.StartAsync();
        var flow = await rig.PublishAsync("listed", Chain("control.set", 0));
        await rig.Service.StartRunAsync(flow.Id, new FlowRunRequest(), FlowsService.SystemCaller);
        await rig.IdleAsync();
        await Task.Delay(300);
        rig.Recorder.Reset();
        await rig.Service.ListAsync(FlowsService.SystemCaller, new FlowQuery { Size = "50" });
        await rig.Service.RunsAsync(FlowsService.SystemCaller, new FlowQuery { Size = "50" });
        var listing = string.Join("\n", rig.Recorder.Statements);
        foreach (var column in new[] { "DraftJson", "DraftDefinitionJson", "DefinitionJson", "StateJson", "TriggerJson", "InputJson", "OutputJson" }) Assert.DoesNotContain(column, listing);
        Assert.True(rig.Recorder.Statements.Count(s => Kind(s) == "SELECT") <= 6, listing);
    }
}

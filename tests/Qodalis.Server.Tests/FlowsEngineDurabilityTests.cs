using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.EfCore;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.Helpers.FlowsTestKit;

namespace Qodalis.Server.Tests;

/// <summary>A flows database for a test: the memory store (one instance for everybody) or SQLite through EF Core (a store instance per opener, one file).</summary>
public sealed class FlowsBackend : IAsyncDisposable
{
    private readonly string _kind;
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-flows-engine-{Guid.NewGuid():N}.db");
    private readonly List<ServiceProvider> _providers = [];
    private readonly InMemoryFlowsStore _memory = new();

    public FlowsBackend(string kind) => _kind = kind;

    public IFlowsStore Open(SqlRecorder? recorder = null)
    {
        if (_kind == "memory") return _memory;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd => qd.AddFlowsEfCore(o =>
        {
            o.UseSqlite($"Data Source={_file}");
            if (recorder != null) o.AddInterceptors(recorder);
        }));
        var sp = services.BuildServiceProvider();
        _providers.Add(sp);
        return sp.GetRequiredService<IFlowsStore>();
    }

    public async Task<IFlowsStore> OpenReadyAsync(SqlRecorder? recorder = null)
    {
        var store = Open(recorder);
        await store.ReadyAsync();
        return store;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var sp in _providers) await sp.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_file)) File.Delete(_file);
    }
}

/// <summary>Crash resume, several workers on one database, and counted statements (new in the .NET port; the Node suite has the same ideas on its memory store).</summary>
public class FlowsEngineDurabilityTests
{
    private static FlowStepType Pure(ConcurrentQueue<string> log) => new()
    {
        Type = "demo.pure", Title = "Pure", Group = "demo", Ports = ["out"], ConfigSchema = J("""{"type":"object"}"""), Inline = true,
        Execute = (ctx, _) =>
        {
            log.Enqueue(ctx.IdempotencyKey);
            return Task.FromResult(FlowStepResult.Next("out", new JsonObject()));
        },
    };

    private static JsonObject FourStepDefinition() => ChainWith(Commands,
        S("p1", "demo.pure"), S("c1", "action.command", """{"command":"one"}"""), S("p2", "demo.pure"), S("c2", "action.command", """{"command":"two"}"""), S("done", "control.end"));

    private sealed class Crash
    {
        public readonly ConcurrentQueue<string> Pure = new();
        public readonly ConcurrentQueue<string> Sides = new();
        public readonly TaskCompletionSource Entered = new();
        public FlowsEnv A = null!;
        public FlowsEnv B = null!;
        public FlowRunRecord Run = null!;
    }

    private static async Task<Crash> PrepareAsync(FlowsBackend backend, bool crashInsideC2)
    {
        var crash = new Crash();
        var time = new FakeTimeProvider();
        FlowsEnv Make(bool crashing)
        {
            var env = new FlowsEnv(new FlowsEnvOptions { Store = backend.Open(), Time = time, Register = r => r.Register(Pure(crash.Pure), "demo") });
            env.Executors["c1"] = (ctx, _) =>
            {
                crash.Sides.Enqueue(ctx.IdempotencyKey);
                return Task.FromResult(FlowStepResult.Next("out", J("""{"text":"one"}""")));
            };
            env.Executors["c2"] = (ctx, _) =>
            {
                crash.Sides.Enqueue(ctx.IdempotencyKey);
                if (crashing && crashInsideC2)
                {
                    crash.Entered.TrySetResult();
                    return new TaskCompletionSource<FlowStepResult>().Task; // the instance dies in the middle of the step
                }
                return Task.FromResult(FlowStepResult.Next("out", J("""{"text":"two"}""")));
            };
            return env;
        }
        crash.A = Make(true);
        crash.B = Make(false);
        await crash.A.Raw.ReadyAsync();
        await crash.B.Raw.ReadyAsync();
        var flow = await crash.A.AddFlowAsync(FourStepDefinition(), "crashy");
        crash.Run = await crash.A.AddRunAsync(flow);
        return crash;
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task ACrashInsideASideEffectStep_IsResumedByAnotherWorkerFromTheCheckpoint_TheStepRunsAgainWithTheSameIdempotencyKey(string kind)
    {
        await using var backend = new FlowsBackend(kind);
        var crash = await PrepareAsync(backend, crashInsideC2: true);
        var run = crash.Run;
        // Worker A claims the run and gets as far as the second command
        var claimed = (await crash.A.Raw.ClaimRunsAsync(crash.A.NowIso, 5, new FlowClaim("worker-a", crash.A.Iso(crash.A.Time.Peek.AddSeconds(60))), _ => 10)).Single();
        using var cts = new CancellationTokenSource();
        var advancing = crash.A.Engine.AdvanceAsync(claimed, "worker-a", cts.Token);
        await crash.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // What is durable: the pure steps and the first command are done, the second command has its running row
        var rows = await crash.A.StepsAsync(run.Id);
        Assert.Equal(["p1:completed", "c1:completed", "p2:completed", "c2:running"], rows.Select(r => $"{r.NodeId}:{r.Status}"));
        // Worker A is gone (no release, no write), its lease runs out
        await cts.CancelAsync();
        await advancing;
        var parked = await crash.A.GetRunAsync(run.Id);
        Assert.Equal("running", parked.Status);
        Assert.Equal("worker-a", parked.ClaimToken);
        Assert.Equal(0, await crash.B.Worker.TickAsync());
        crash.A.Time.Advance(TimeSpan.FromSeconds(61));
        var done = await crash.B.RunToEndAsync(run.Id);
        Assert.Equal("completed", done.Status);
        // Each side-effect step ran once per idempotency key, except the one that was interrupted: it ran again with the same key
        Assert.Equal([$"{run.Id}:c1:1", $"{run.Id}:c2:1", $"{run.Id}:c2:1"], crash.Sides.ToArray());
        // The pure steps ran once: they were checkpointed before the commands
        Assert.Equal([$"{run.Id}:p1:1", $"{run.Id}:p2:1"], crash.Pure.ToArray());
        Assert.Equal(["p1:completed", "c1:completed", "p2:completed", "c2:completed", "done:completed"], (await crash.B.StepsAsync(run.Id)).Select(r => $"{r.NodeId}:{r.Status}"));
        Assert.Equal(["1:1", "2:1", "3:1", "4:1", "5:1"], (await crash.B.StepsAsync(run.Id)).Select(r => $"{r.Seq}:{r.Attempt}"));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task ACrashBeforeACheckpoint_ResumesFromTheLastOne_PureStepsRunAgainSafely_SideEffectStepsRunOncePerKey(string kind)
    {
        await using var backend = new FlowsBackend(kind);
        var crash = await PrepareAsync(backend, crashInsideC2: false);
        var run = crash.Run;
        // A's third checkpoint (before c2: p2 existed only in memory) fails and the engine of A dies there
        crash.A.Store.FailSaveNumber = 3;
        var claimed = (await crash.A.Raw.ClaimRunsAsync(crash.A.NowIso, 5, new FlowClaim("worker-a", crash.A.Iso(crash.A.Time.Peek.AddSeconds(60))), _ => 10)).Single();
        await Assert.ThrowsAsync<InvalidOperationException>(() => crash.A.Engine.AdvanceAsync(claimed, "worker-a", CancellationToken.None));
        var rows = await crash.A.StepsAsync(run.Id);
        Assert.Equal(["p1:completed", "c1:completed"], rows.Select(r => $"{r.NodeId}:{r.Status}"));
        crash.A.Time.Advance(TimeSpan.FromSeconds(61));
        var done = await crash.B.RunToEndAsync(run.Id);
        Assert.Equal("completed", done.Status);
        Assert.Equal([$"{run.Id}:c1:1", $"{run.Id}:c2:1"], crash.Sides.ToArray());
        Assert.Equal([$"{run.Id}:p1:1", $"{run.Id}:p2:1", $"{run.Id}:p2:1"], crash.Pure.ToArray());
        Assert.Equal(["p1:completed", "c1:completed", "p2:completed", "c2:completed", "done:completed"], (await crash.B.StepsAsync(run.Id)).Select(r => $"{r.NodeId}:{r.Status}"));
        Assert.Equal(1, (int)done.State["visits"]!["p2"]!);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task TwoWorkersOnOneDatabaseDraining50Runs_EachRunIsExecutedOnce(string kind)
    {
        await using var backend = new FlowsBackend(kind);
        var executions = new ConcurrentDictionary<string, int>();
        var settings = new FlowsServiceSettings { WorkerIntervalMs = 20, MaxParallelRuns = 5, MaxRunSeconds = 86_400 };
        var workers = new List<FlowWorker>();
        var seed = new FlowsEnv(new FlowsEnvOptions { Store = await backend.OpenReadyAsync() });
        var flow = await seed.AddFlowAsync(ChainWith(J("""{"permissions":["commands:execute"],"limits":{"maxConcurrentRuns":100}}"""), S("c", "action.command", """{"command":"x"}""")), "drained");
        var ids = new List<string>();
        for (var i = 0; i < 50; i++) ids.Add((await seed.AddRunAsync(flow)).Id);
        for (var w = 0; w < 2; w++)
        {
            var store = await backend.OpenReadyAsync();
            var registry = new FlowStepRegistry();
            FlowBuiltInSteps.Register(registry);
            var compiled = new CompiledCache(registry);
            var engine = new FlowEngine(new FlowEngineOptions
            {
                Store = store, Registry = registry, Compiled = compiled, EventBus = new RecordingBus(), Settings = settings,
                Executors = new Dictionary<string, FlowStepExecutor>
                {
                    ["c"] = async (ctx, _) =>
                    {
                        executions.AddOrUpdate(ctx.RunId, 1, (_, n) => n + 1);
                        await Task.Delay(2);
                        return FlowStepResult.Next("out", J("""{"exitCode":0,"outputs":[],"text":"ok"}"""));
                    },
                },
            });
            workers.Add(new FlowWorker(new FlowWorkerOptions { Store = store, Engine = engine, Settings = settings, Limits = compiled.MaxConcurrentRuns }));
        }
        foreach (var worker in workers) await worker.StartAsync(CancellationToken.None);
        try
        {
            await seed.WaitUntil(async () => (await seed.Raw.ListRunsAsync(new FlowRunQuery { Status = ["completed"], Paging = new(1, 1) })).Total == 50, timeoutMs: 60_000);
        }
        finally
        {
            foreach (var worker in workers) await worker.StopAsync(CancellationToken.None);
        }
        Assert.Equal(50, executions.Count);
        Assert.All(executions, kv => Assert.Equal(1, kv.Value));
        Assert.Equal(0, (await seed.Raw.ListRunsAsync(new FlowRunQuery { Status = ["failed", "queued", "running"], Paging = new(1, 1) })).Total);
        Assert.Equal(ids.Order(), executions.Keys.Order());
    }

    // ------------------------------------------------------------------ counted statements (EF Core on SQLite)

    /// <summary>The narrow read of the cancel flag (the claim's read of candidates has more columns).</summary>
    private static bool IsCancelCheck(string sql) => sql.StartsWith("SELECT \"q\".\"CancelRequested\"", StringComparison.Ordinal);

    private static string Verb(string sql) => sql.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToUpperInvariant();

    private static JsonObject MixedDefinition() => J("""
        {"schema":1,"permissions":["commands:execute"],
         "nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"check","type":"control.if","config":{"condition":"true"}},{"id":"set","type":"control.set","config":{"values":{"a":1}}},
                  {"id":"run","type":"action.command","config":{"command":"echo hi"}},{"id":"end","type":"control.end","config":{}}],
         "edges":[{"id":"e1","from":"trigger","to":"check","port":"out"},{"id":"e2","from":"check","to":"set","port":"true"},{"id":"e3","from":"set","to":"run","port":"out"},{"id":"e4","from":"run","to":"end","port":"out"}]}
        """);

    [Fact]
    public async Task OnSqlite_ARunOfTriggerIfSetCommandEnd_IsThreeTransactions_InlineStepsAddNoStatement()
    {
        await using var backend = new FlowsBackend("sqlite");
        var recorder = new SqlRecorder();
        var e = new FlowsEnv(new FlowsEnvOptions { Store = await backend.OpenReadyAsync(recorder) }) { AdvanceClock = false }; // no wait in this run: a quiet moment of a slow process must not push the clock into a lease renewal
        e.Executors["run"] = Cmd();
        var flow = await e.AddFlowAsync(MixedDefinition());
        var run = await e.AddRunAsync(flow);
        recorder.Reset();
        var done = await e.RunToEndAsync(run.Id);
        Assert.Equal("completed", done.Status);
        var statements = recorder.Statements;
        Assert.Equal(3, statements.Count(s => s == "BEGIN"));
        Assert.Equal(3, statements.Count(s => s == "COMMIT"));
        Assert.DoesNotContain("ROLLBACK", statements);
        // The only reads outside the checkpoints: the claim (3 reads and its update), the version, the cancel flag before the one step with side effects, and the final read of the test
        Assert.Single(statements.Where(IsCancelCheck));
        // Every write is inside a transaction except the claim's conditional update
        var outside = new List<string>();
        var depth = 0;
        foreach (var s in statements)
        {
            if (s == "BEGIN") depth++;
            else if (s == "COMMIT") depth--;
            else if (depth == 0 && Verb(s) is "INSERT" or "UPDATE" or "DELETE") outside.Add(s);
        }
        Assert.Single(outside);
        Assert.Contains("ClaimToken", outside[0]);
    }

    [Fact]
    public async Task OnSqlite_ARunOfOnlyPureSteps_IsOneTransaction()
    {
        await using var backend = new FlowsBackend("sqlite");
        var recorder = new SqlRecorder();
        var e = new FlowsEnv(new FlowsEnvOptions { Store = await backend.OpenReadyAsync(recorder) }) { AdvanceClock = false }; // no wait in this run: a quiet moment of a slow process must not push the clock into a lease renewal
        var flow = await e.AddFlowAsync(Chain(S("a", "control.set", """{"values":{"a":1}}"""), S("b", "control.set", """{"values":{"b":2}}"""), S("done", "control.end")));
        var run = await e.AddRunAsync(flow);
        recorder.Reset();
        await e.RunToEndAsync(run.Id);
        Assert.Single(recorder.Statements.Where(s => s == "BEGIN"));
        Assert.DoesNotContain(recorder.Statements, IsCancelCheck);
    }

    [Fact]
    public async Task OnSqlite_AClaimTickWithNothingDue_IsOneStatement()
    {
        await using var backend = new FlowsBackend("sqlite");
        var recorder = new SqlRecorder();
        var e = new FlowsEnv(new FlowsEnvOptions { Store = await backend.OpenReadyAsync(recorder) });
        recorder.Reset();
        Assert.Equal(0, await e.Worker.TickAsync());
        Assert.Single(recorder.Statements);
    }

    // ------------------------------------------------------------------ the counting store in the engine

    [Fact]
    public async Task APureRunDoesNotReadTheCancelFlag_ARunWithOneCommandReadsItOnce()
    {
        var e = new FlowsEnv { AdvanceClock = false }; // no wait in these runs: the fake clock must not move, or a slow step would meet the cancel lookout's poll
        e.Executors["run"] = Cmd();
        var pure = await e.AddFlowAsync(Chain(S("a", "control.set", """{"values":{"a":1}}"""), S("done", "control.end")));
        e.Store.ResetCalls();
        await e.RunToEndAsync((await e.AddRunAsync(pure)).Id);
        Assert.Equal(0, e.Store.Count("IsCancelRequestedAsync"));
        var mixed = await e.AddFlowAsync(MixedDefinition());
        e.Store.ResetCalls();
        await e.RunToEndAsync((await e.AddRunAsync(mixed)).Id);
        Assert.Equal(1, e.Store.Count("IsCancelRequestedAsync"));
        Assert.Equal(1, e.Store.Count("GetVersionAsync"));
    }

    [Fact]
    public async Task TheStoreIsNeverCalledForARunThatIsAlreadyCompiled_ExceptToClaimAndSave()
    {
        var e = new FlowsEnv();
        var flow = await e.AddFlowAsync(Chain(S("a", "control.set", """{"values":{"a":1}}"""), S("done", "control.end")));
        await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        var second = await e.AddRunAsync(flow);
        e.Store.ResetCalls();
        await e.RunToEndAsync(second.Id);
        Assert.Equal(["ClaimRunsAsync", "SaveRunAsync"], e.Store.Calls);
    }
}

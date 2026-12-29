using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.Helpers.FlowsTestKit;

namespace Qodalis.Server.Tests;

/// <summary>The flow engine and worker (port of Node's flows-engine.test.ts; the vectors are in <see cref="FlowsEngineVectorTests"/>).</summary>
public class FlowsEngineTests
{
    private static string[] Types(IEnumerable<RecordedFlowEvent> events) => [.. events.Select(x => x.Type)];

    private static async Task<(int Total, List<FlowRunStepRecord> Items)> Rows(FlowsEnv e, string runId)
    {
        var page = await e.Raw.ListStepsAsync(runId, new FlowPageRequest(1, 1000));
        return (page.Total, [.. page.Items]);
    }

    // ------------------------------------------------------------------ durability

    [Fact]
    public async Task ARunKeepsTheVersionItStartedWith_AfterANewerPublish()
    {
        var e = new FlowsEnv();
        var flow = await e.AddFlowAsync(Chain(S("s", "control.set", """{"values":{"v":1}}""")));
        var run = await e.AddRunAsync(flow);
        var v2 = Chain(S("s", "control.set", """{"values":{"v":2}}"""));
        await e.Raw.InsertVersionAsync(new FlowVersionRecord { FlowId = flow.Id, Version = 2, Definition = v2, PublishedAt = "2026-12-24T10:00:00.000Z" });
        await e.Raw.SetFlowStateAsync(flow.Id, new FlowStatePatch { PublishedVersion = new FlowSet<int?>(2) }, new FlowStamp("2026-12-24T10:00:01.000Z"));
        var later = await e.AddRunAsync(flow, r => r with { FlowVersion = 2 });
        Assert.True(Same(J("""{"v":1}"""), (await e.RunToEndAsync(run.Id)).State["vars"]));
        Assert.True(Same(J("""{"v":2}"""), (await e.RunToEndAsync(later.Id)).State["vars"]));
    }

    [Fact]
    public async Task ADraftRunExecutesItsCopyOfTheDraft_AndItsGraphIsDroppedWhenItEnds()
    {
        var e = new FlowsEnv();
        var flow = await e.AddFlowAsync(Chain(S("s", "control.set", """{"values":{"v":"published"}}""")));
        var draft = Chain(S("s", "control.set", """{"values":{"v":"draft"}}"""));
        var run = await e.AddRunAsync(flow, r => r with { FlowVersion = 0, DraftDefinition = draft });
        Assert.True(Same(J("""{"v":"draft"}"""), (await e.RunToEndAsync(run.Id)).State["vars"]));
        Assert.Null(e.Compiled.Peek($"draft:{run.Id}"));
        Assert.Equal(0, e.Compiled.Size);
    }

    [Fact]
    public async Task ResumesARunWhoseLeaseExpired_AndPassesTheSameIdempotencyKey()
    {
        var e = new FlowsEnv();
        var keys = new ConcurrentQueue<string>();
        var entered = new TaskCompletionSource();
        var first = true;
        e.Executors["a"] = (ctx, _) =>
        {
            keys.Enqueue(ctx.IdempotencyKey);
            if (first)
            {
                first = false;
                entered.TrySetResult();
                return new TaskCompletionSource<FlowStepResult>().Task; // the instance "crashes" here
            }
            return Task.FromResult(FlowStepResult.Next("out", J("""{"text":"ok"}""")));
        };
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("a", "action.command", """{"command":"echo"}"""), S("done", "control.end")));
        var run = await e.AddRunAsync(flow);
        var claimed = (await e.Raw.ClaimRunsAsync(e.NowIso, 5, new FlowClaim("dead", e.Iso(e.Time.Peek.AddSeconds(60))), _ => 10)).Single();
        using var crash = new CancellationTokenSource();
        var crashed = e.Engine.AdvanceAsync(claimed, "dead", crash.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("running", (await e.GetRunAsync(run.Id)).Status);
        e.Time.SetUtcNow(e.Time.Peek.AddSeconds(61));
        var done = await e.RunToEndAsync(run.Id);
        Assert.Equal("completed", done.Status);
        Assert.Equal([$"{run.Id}:a:1", $"{run.Id}:a:1"], keys.ToArray());
        await crash.CancelAsync();
        await crashed;
        Assert.Equal(["a:completed", "done:completed"], (await Rows(e, run.Id)).Items.Select(r => $"{r.NodeId}:{r.Status}"));
    }

    [Fact]
    public async Task AWaitDueWhileTheWorkerWasStopped_ResumesOnTheNextTick()
    {
        // No step of this flow waits on a timer but the wait itself, which the test moves by hand: a quiet moment of a slow process must not push the clock
        var e = new FlowsEnv { AdvanceClock = false };
        var flow = await e.AddFlowAsync(Chain(S("w", "control.wait", """{"duration":"5m"}"""), S("done", "control.end", """{"output":"{{ steps.w.output.resumedAt }}"}""")));
        var run = await e.AddRunAsync(flow);
        await e.Worker.TickAsync();
        await e.Drive(e.Worker.SettleAsync());
        var waiting = await e.GetRunAsync(run.Id);
        Assert.Equal("waiting", waiting.Status);
        Assert.Equal("2026-12-24T10:05:00.000Z", waiting.WakeAt);
        Assert.Null(waiting.ClaimToken);
        Assert.Null(waiting.LeaseUntil);
        e.Time.SetUtcNow(e.Time.Peek.AddHours(1));
        await e.Worker.TickAsync();
        await e.Drive(e.Worker.SettleAsync());
        var done = await e.GetRunAsync(run.Id);
        Assert.Equal("completed", done.Status);
        Assert.Equal("2026-12-24T11:00:00.000Z", done.Output!.GetValue<string>());
    }

    [Fact]
    public async Task CancelStopsBeforeTheNextStep_AndWritesNoRowForIt()
    {
        var e = new FlowsEnv();
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("a", "action.command", """{"command":"x"}"""), S("b", "action.command", """{"command":"y"}""")));
        var run = await e.AddRunAsync(flow);
        e.Executors["a"] = async (_, _) =>
        {
            await e.Raw.RequestCancelAsync(run.Id);
            return FlowStepResult.Next("out", new JsonObject());
        };
        e.Executors["b"] = Cmd();
        var done = await e.RunToEndAsync(run.Id);
        Assert.Equal("cancelled", done.Status);
        Assert.Equal(["a"], (await Rows(e, run.Id)).Items.Select(r => r.NodeId));
        Assert.Equal(["flow:run-started", "flow:run-cancelled"], Types(e.Events));
    }

    [Fact]
    public async Task ARunCancelledWhileQueued_EndsCancelledWithoutARow()
    {
        var e = new FlowsEnv();
        var flow = await e.AddFlowAsync(Chain(S("s", "control.set", """{"values":{"a":1}}""")));
        var run = await e.AddRunAsync(flow);
        await e.Raw.RequestCancelAsync(run.Id);
        var done = await e.RunToEndAsync(run.Id);
        Assert.Equal("cancelled", done.Status);
        Assert.Equal(0, (await Rows(e, run.Id)).Total);
    }

    [Fact]
    public async Task ARunThatWasActivePastMaxRunSeconds_EndsTimedOut_AndIsAnnouncedAsFailed()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { MaxRunSeconds = 100 });
        e.Executors["a"] = (_, _) =>
        {
            e.Time.Advance(TimeSpan.FromSeconds(200));
            return Task.FromResult(FlowStepResult.Next("out", new JsonObject()));
        };
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("a", "action.command", """{"command":"x"}"""), S("s", "control.set", """{"values":{"a":1}}""")));
        var done = await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        Assert.Equal("timed_out", done.Status);
        Assert.Equal("run_timeout", (string)done.Error!["code"]!);
        Assert.Equal("the run was active for more than 100 seconds", (string)done.Error["message"]!);
        var last = e.Events[^1];
        Assert.Equal("flow:run-failed", last.Type);
        Assert.Equal("timed_out", (string)last.Data["status"]!);
        Assert.Equal("run_timeout", (string)last.Data["error"]!["code"]!);
    }

    [Fact]
    public async Task AWaitDoesNotUseUpMaxRunSeconds_ARunThatWaited3DaysWithA1DayLimitCompletes()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { MaxRunSeconds = 86_400 });
        var flow = await e.AddFlowAsync(Chain(S("w", "control.wait", """{"duration":"3d"}"""), S("s", "control.set", """{"values":{"a":1}}""")));
        var done = await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        Assert.Equal("completed", done.Status);
        Assert.True(FlowEngine.ParseIso(done.CompletedAt!) - FlowEngine.ParseIso(done.StartedAt!) >= TimeSpan.FromDays(3));
    }

    [Fact]
    public async Task MaxRunDaysBoundsTheWholeLifeWaitsIncluded_ARunAlive31DaysEndsTimedOut()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { MaxRunDays = 30 });
        var flow = await e.AddFlowAsync(Chain(S("w1", "control.wait", """{"duration":"16d"}"""), S("w2", "control.wait", """{"duration":"16d"}"""), S("s", "control.set", """{"values":{"a":1}}""")));
        var done = await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        Assert.Equal("timed_out", done.Status);
        Assert.Equal("run_timeout", (string)done.Error!["code"]!);
        Assert.Equal("the run is older than 30 days", (string)done.Error["message"]!);
        var ok = new FlowsEnv(new FlowsEnvOptions { MaxRunDays = 30 });
        var fine = await ok.AddFlowAsync(Chain(S("w1", "control.wait", """{"duration":"14d"}"""), S("w2", "control.wait", """{"duration":"14d"}"""), S("s", "control.set", """{"values":{"a":1}}""")));
        Assert.Equal("completed", (await ok.RunToEndAsync((await ok.AddRunAsync(fine)).Id)).Status);
    }

    [Fact]
    public async Task ARunThatEndsWhileAStepWaits_ClosesThatStepWithIt_TimedOutCarriesTheRunsError()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { MaxRunDays = 30 });
        var flow = await e.AddFlowAsync(Chain(S("w1", "control.wait", """{"duration":"16d"}"""), S("w2", "control.wait", """{"duration":"16d"}""")));
        var run = await e.AddRunAsync(flow);
        await e.RunToEndAsync(run.Id);
        var rows = (await Rows(e, run.Id)).Items;
        Assert.Equal(["w1:completed", "w2:timed_out"], rows.Select(r => $"{r.NodeId}:{r.Status}"));
        Assert.Equal("run_timeout", (string)rows[1].Error!["code"]!);
        Assert.NotNull(rows[1].CompletedAt);
    }

    [Fact]
    public async Task RunError_IsTheFailureThatLedToAnErrorBranch_AndStaysTheLastFailureOfTheRun()
    {
        var e = new FlowsEnv();
        e.Executors["a"] = (_, _) => throw new FlowStepException("http_status", "the server said 500");
        var def = J("""
            {"schema":1,"permissions":["commands:execute"],
             "nodes":[{"id":"trigger","type":"trigger.manual","config":{}},
               {"id":"before","type":"control.set","config":{"values":{"seen":"{{ run.error }}"}}},
               {"id":"a","type":"action.command","config":{"command":"x"}},
               {"id":"alert","type":"control.set","config":{"values":{"says":"{{ run.error.step }}: {{ run.error.code }}: {{ run.error.message }}"}}},
               {"id":"done","type":"control.end","config":{"output":{"says":"{{ vars.says }}","later":"{{ run.error.step }}"}}}],
             "edges":[{"id":"e1","from":"trigger","to":"before","port":"out"},{"id":"e2","from":"before","to":"a","port":"out"},{"id":"e3","from":"a","to":"alert","port":"error"},{"id":"e4","from":"alert","to":"done","port":"out"}]}
            """);
        var done = await e.RunToEndAsync((await e.AddRunAsync(await e.AddFlowAsync(def))).Id);
        Assert.Equal("completed", done.Status);
        Assert.True(Same(J("""{"says":"a: http_status: the server said 500","later":"a"}"""), done.Output));
        Assert.Null(((JsonObject)done.State["vars"]!)["seen"]);
    }

    [Fact]
    public async Task StepLimit_FailsALoopAtMaxRunSteps_Default10000()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { MaxRunSteps = 1000 });
        var def = J("""
            {"schema":1,"variables":{"n":0},
             "nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"a","type":"control.set","config":{"values":{"n":"{{ vars.n + 1 }}"}}},{"id":"b","type":"control.set","config":{"values":{"m":1}}}],
             "edges":[{"id":"e1","from":"trigger","to":"a","port":"out"},{"id":"e2","from":"a","to":"b","port":"out"},{"id":"e3","from":"b","to":"a","port":"out"}]}
            """);
        var flow = await e.AddFlowAsync(def);
        var run = await e.AddRunAsync(flow);
        var done = await e.RunToEndAsync(run.Id);
        Assert.Equal("failed", done.Status);
        Assert.Equal("step_limit", (string)done.Error!["code"]!);
        Assert.Equal(1000, (int)done.State["stepCount"]!);
        Assert.Equal(1000, (await e.Raw.ListStepsAsync(run.Id, new FlowPageRequest(1, 1))).Total);
        Assert.Equal("a run may enter at most 1000 steps", (string)done.Error["message"]!);
        Assert.Equal(10_000, FlowsServiceSettings.DefaultMaxRunSteps);
    }

    [Fact]
    public async Task InlineStepsBufferedBeforeACrash_AreWrittenAgainOnResume_WithoutDuplicatingRows()
    {
        var e = new FlowsEnv();
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("s1", "control.set", """{"values":{"a":1}}"""), S("s2", "control.set", """{"values":{"b":2}}"""), S("c", "action.command", """{"command":"x"}"""), S("done", "control.end")));
        e.Executors["c"] = Cmd();
        var run = await e.AddRunAsync(flow);
        // The first checkpoint (before c) fails: s1 and s2 only existed in memory
        e.Store.FailSaves = 1;
        var claimed = (await e.Raw.ClaimRunsAsync(e.NowIso, 5, new FlowClaim("t1", e.Iso(e.Time.Peek.AddSeconds(60))), _ => 10)).Single();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => e.Engine.AdvanceAsync(claimed, "t1", CancellationToken.None));
        Assert.Equal("database went away", failure.Message);
        Assert.Equal(0, (int)(await e.GetRunAsync(run.Id)).State["stepCount"]!);
        Assert.Equal(0, (await Rows(e, run.Id)).Total);
        e.Time.SetUtcNow(e.Time.Peek.AddSeconds(61));
        var done = await e.RunToEndAsync(run.Id);
        Assert.Equal("completed", done.Status);
        Assert.Equal(["1:s1:completed", "2:s2:completed", "3:c:completed", "4:done:completed"], (await Rows(e, run.Id)).Items.Select(r => $"{r.Seq}:{r.NodeId}:{r.Status}"));
    }

    [Fact]
    public async Task AStepInterruptedAfterItsRunningRowWasSaved_IsRunAgainOnTheSameRow()
    {
        var e = new FlowsEnv();
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("s", "control.set", """{"values":{"a":1}}"""), S("c", "action.command", """{"command":"x"}"""), S("done", "control.end")));
        var run = await e.AddRunAsync(flow);
        var calls = 0;
        Task? draining = null;
        FlowStepExecutor c = async (ctx, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                // The server stops while the step runs
                draining = e.Worker.DrainAsync();
                return await Hang()(ctx, ct);
            }
            return FlowStepResult.Next("out", J("""{"text":"ok"}"""));
        };
        e.Executors["c"] = c;
        await e.Worker.TickAsync();
        await e.Drive(e.Worker.SettleAsync());
        await draining!;
        var parked = await e.GetRunAsync(run.Id);
        Assert.Equal("running", parked.Status);
        Assert.Null(parked.ClaimToken);
        Assert.Null(parked.LeaseUntil);
        Assert.Equal(["s:completed", "c:running"], (await Rows(e, run.Id)).Items.Select(r => $"{r.NodeId}:{r.Status}"));
        var fresh = new FlowsEnv(new FlowsEnvOptions { Store = e.Raw, Executors = new() { ["c"] = c }, Start = e.Time.Peek });
        var done = await fresh.RunToEndAsync(run.Id);
        Assert.Equal("completed", done.Status);
        Assert.Equal(2, calls);
        Assert.Equal(["1:s:completed:1", "2:c:completed:1", "3:done:completed:1"], (await Rows(e, run.Id)).Items.Select(r => $"{r.Seq}:{r.NodeId}:{r.Status}:{r.Attempt}"));
    }

    // ------------------------------------------------------------------ checkpoints and counted calls

    [Fact]
    public async Task ARunOfTriggerIfSetCommandEnd_MakesThreeTransactions()
    {
        var e = new FlowsEnv();
        var def = J("""
            {"schema":1,"permissions":["commands:execute"],
             "nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"check","type":"control.if","config":{"condition":"true"}},{"id":"set","type":"control.set","config":{"values":{"a":1}}},
                      {"id":"run","type":"action.command","config":{"command":"echo hi"}},{"id":"end","type":"control.end","config":{}}],
             "edges":[{"id":"e1","from":"trigger","to":"check","port":"out"},{"id":"e2","from":"check","to":"set","port":"true"},{"id":"e3","from":"set","to":"run","port":"out"},{"id":"e4","from":"run","to":"end","port":"out"}]}
            """);
        e.Executors["run"] = Cmd();
        var flow = await e.AddFlowAsync(def);
        var run = await e.AddRunAsync(flow);
        e.Store.ResetCalls();
        var done = await e.RunToEndAsync(run.Id);
        Assert.Equal("completed", done.Status);
        Assert.Equal(3, e.Store.Count("SaveRunAsync"));
        Assert.Equal(["check:completed", "set:completed", "run:completed", "end:completed"], (await Rows(e, run.Id)).Items.Select(r => $"{r.NodeId}:{r.Status}"));
    }

    [Fact]
    public async Task ARunOfOnlyPureSteps_IsOneTransaction()
    {
        var e = new FlowsEnv();
        var flow = await e.AddFlowAsync(Chain(S("a", "control.set", """{"values":{"a":1}}"""), S("b", "control.set", """{"values":{"b":2}}"""), S("done", "control.end")));
        var run = await e.AddRunAsync(flow);
        e.Store.ResetCalls();
        await e.RunToEndAsync(run.Id);
        Assert.Equal(1, e.Store.Count("SaveRunAsync"));
    }

    [Fact]
    public async Task AStepTypeDeclaredInline_RunsInMemoryLikeTheControlSteps()
    {
        var e = new FlowsEnv(new FlowsEnvOptions
        {
            Register = r => r.Register(new FlowStepType
            {
                Type = "demo.pure", Title = "Pure", Group = "demo", Ports = ["out"], ConfigSchema = J("""{"type":"object"}"""), Inline = true,
                Execute = (_, _) => Task.FromResult(FlowStepResult.Next("out", J("""{"pure":true}"""))),
            }, "demo"),
        });
        var flow = await e.AddFlowAsync(Chain(S("p", "demo.pure"), S("done", "control.end")));
        var run = await e.AddRunAsync(flow);
        e.Store.ResetCalls();
        var done = await e.RunToEndAsync(run.Id);
        Assert.True(Same(J("""{"output":{"pure":true}}"""), done.State["steps"]!["p"]));
        Assert.Equal(1, e.Store.Count("SaveRunAsync"));
    }

    [Fact]
    public async Task AClaimTickWithNothingDue_MakesOneClaimCallAndNothingElse()
    {
        var e = new FlowsEnv();
        e.Store.ResetCalls();
        Assert.Equal(0, await e.Worker.TickAsync());
        Assert.Equal(["ClaimRunsAsync"], e.Store.Calls);
    }

    [Fact]
    public async Task ACompiledVersionIsParsedOnceFor100Runs()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { MaxParallelRuns = 100 });
        var flow = await e.AddFlowAsync(ChainWith(J("""{"limits":{"maxConcurrentRuns":100}}"""), S("s", "control.set", """{"values":{"a":"{{ trigger.input.n * 2 }}"}}"""), S("done", "control.end", """{"output":"{{ vars.a }}"}""")));
        var runs = new List<FlowRunRecord>();
        for (var i = 0; i < 100; i++)
        {
            var n = i;
            runs.Add(await e.AddRunAsync(flow, r => r with { Trigger = J("{\"kind\":\"manual\",\"input\":{\"n\":" + n + "},\"data\":{\"n\":" + n + "}}") }));
        }
        for (var i = 0; i < 40; i++)
        {
            await e.Worker.TickAsync();
            await e.Drive(e.Worker.SettleAsync());
            if ((await e.Raw.ListRunsAsync(new FlowRunQuery { Status = ["queued", "running"], Paging = new(1, 1) })).Total == 0) break;
        }
        Assert.Equal(1, e.Compiled.Compiles);
        Assert.True(Same(JsonValue.Create(14), (await e.GetRunAsync(runs[7].Id)).Output));
        Assert.Equal(100, (await e.Raw.ListRunsAsync(new FlowRunQuery { Status = ["completed"], Paging = new(1, 1) })).Total);
    }

    // ------------------------------------------------------------------ timing, retries and leases

    [Fact]
    public void RetryDelays_FixedD_LinearDxAttempt_ExponentialDx2PowAttemptMinus1_AtMostOneHour()
    {
        Assert.Equal([30_000L, 30_000, 30_000], new[] { 1, 2, 3 }.Select(a => FlowEngine.RetryDelayMs("fixed", 30_000, a)));
        Assert.Equal([10_000L, 20_000, 30_000], new[] { 1, 2, 3 }.Select(a => FlowEngine.RetryDelayMs("linear", 10_000, a)));
        Assert.Equal([10_000L, 20_000, 40_000, 80_000], new[] { 1, 2, 3, 4 }.Select(a => FlowEngine.RetryDelayMs("exponential", 10_000, a)));
        Assert.Equal(3_600_000, FlowEngine.RetryDelayMs("exponential", 3_600_000, 3));
        Assert.Equal(3_600_000, FlowEngine.RetryDelayMs("linear", 1_800_000, 3));
    }

    [Theory]
    [InlineData("fixed", null, new long[] { 30_000, 30_000, 30_000 })]
    [InlineData("linear", "10s", new long[] { 10_000, 20_000, 30_000 })]
    [InlineData("exponential", "10s", new long[] { 10_000, 20_000, 40_000 })]
    [InlineData("exponential", "1h", new long[] { 3_600_000, 3_600_000, 3_600_000 })]
    public async Task TheStrategyWithDelayWaitsTheExpectedTimeBetweenAttempts_AssertedThroughWakeAt(string strategy, string? delay, long[] expected)
    {
        var e = new FlowsEnv();
        var wakes = new List<long>();
        e.Executors["a"] = (_, _) => throw new FlowStepException("command_failed", "nope");
        var def = ChainWith(Commands, S("a", "action.command", """{"command":"x"}"""));
        SetPolicy(def, 1, $$"""{"retries":3,"retryStrategy":"{{strategy}}"{{(delay != null ? $",\"retryDelay\":\"{delay}\"" : "")}}}""");
        var flow = await e.AddFlowAsync(def);
        await e.Raw.InsertVersionAsync(new FlowVersionRecord { FlowId = flow.Id, Version = 2, Definition = def, PublishedAt = e.NowIso });
        var run = await e.AddRunAsync(flow, r => r with { FlowVersion = 2 });
        for (var i = 0; i < 4; i++)
        {
            await e.Worker.TickAsync();
            await e.Drive(e.Worker.SettleAsync());
            var current = await e.GetRunAsync(run.Id);
            if (current.Status != "waiting") break;
            var wake = FlowEngine.ParseIso(current.WakeAt!);
            wakes.Add((long)(wake - e.Time.Peek).TotalMilliseconds);
            var row = (await Rows(e, run.Id)).Items[0];
            Assert.Equal("waiting", row.Status);
            Assert.Equal(i + 1, row.Attempt);
            e.Time.SetUtcNow(wake);
        }
        Assert.Equal(expected, wakes);
        var done = await e.GetRunAsync(run.Id);
        Assert.Equal("failed", done.Status);
        Assert.Equal("command_failed", (string)done.Error!["code"]!);
        Assert.Equal("a", (string)done.Error["nodeId"]!);
        var rows = (await Rows(e, run.Id)).Items;
        Assert.Single(rows);
        Assert.Equal("failed", rows[0].Status);
        Assert.Equal(4, rows[0].Attempt);
    }

    [Fact]
    public async Task AStepThatOutlivesItsTimeout_GetsTheCancellationAndFailsWithStepTimeout()
    {
        var e = new FlowsEnv();
        var token = CancellationToken.None;
        e.Executors["a"] = (ctx, ct) =>
        {
            token = ct;
            return Hang()(ctx, ct);
        };
        var def = ChainWith(Commands, S("a", "action.command", """{"command":"x"}"""));
        SetPolicy(def, 1, """{"timeout":"5s"}""");
        var flow = await e.AddFlowAsync(def);
        var run = await e.AddRunAsync(flow);
        var done = await e.RunToEndAsync(run.Id);
        Assert.True(token.IsCancellationRequested);
        Assert.Equal("failed", done.Status);
        Assert.Equal("step_timeout", (string)done.Error!["code"]!);
        Assert.Equal("a", (string)done.Error["nodeId"]!);
    }

    [Fact]
    public async Task TheLeaseIsRenewedEvery20SecondsWhileALongStepRuns_AndTheTimersAreClearedAfterwards()
    {
        var e = new FlowsEnv();
        var release = new TaskCompletionSource<FlowStepResult>();
        var entered = new TaskCompletionSource();
        e.Executors["a"] = (_, _) =>
        {
            entered.TrySetResult();
            return release.Task;
        };
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("a", "action.command", """{"command":"x"}""")));
        var run = await e.AddRunAsync(flow);
        await e.Worker.TickAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, e.Store.Count("RenewLeaseAsync"));
        var startedAt = e.Time.Peek;
        e.Time.Advance(TimeSpan.FromSeconds(20));
        await e.WaitUntil(() => e.Store.Count("RenewLeaseAsync") == 1);
        await e.WaitUntil(() => e.Time.ActiveTimers >= 2);
        e.Time.Advance(TimeSpan.FromSeconds(20));
        await e.WaitUntil(() => e.Store.Count("RenewLeaseAsync") == 2);
        Assert.Equal(e.Iso(startedAt.AddSeconds(40 + 60)), (await e.GetRunAsync(run.Id)).LeaseUntil);
        release.SetResult(FlowStepResult.Next("out", new JsonObject()));
        await e.Drive(e.Worker.SettleAsync());
        Assert.Equal("completed", (await e.GetRunAsync(run.Id)).Status);
        Assert.Equal(0, e.Time.ActiveTimers);
    }

    [Fact]
    public async Task ALostClaimStopsWithoutWriting_TheNextStepDoesNotRunAndNothingIsSaved()
    {
        var e = new FlowsEnv();
        var ran = new ConcurrentQueue<string>();
        FlowRunRecord? run = null;
        e.Executors["a"] = async (_, _) =>
        {
            ran.Enqueue("a");
            // Another instance took the run over
            await e.Raw.ReleaseClaimAsync(run!.Id, (await e.GetRunAsync(run.Id)).ClaimToken!);
            return FlowStepResult.Next("out", J("""{"text":"a"}"""));
        };
        e.Executors["b"] = (_, _) =>
        {
            ran.Enqueue("b");
            return Task.FromResult(FlowStepResult.Next("out", new JsonObject()));
        };
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("a", "action.command", """{"command":"x"}"""), S("b", "action.command", """{"command":"y"}""")));
        run = await e.AddRunAsync(flow);
        await e.Worker.TickAsync();
        await e.Drive(e.Worker.SettleAsync());
        Assert.Equal(["a"], ran.ToArray());
        var after = await e.GetRunAsync(run.Id);
        Assert.Equal("running", after.Status);
        Assert.Null(after.State["steps"]!["a"]);
        Assert.Equal(["a:running"], (await Rows(e, run.Id)).Items.Select(r => $"{r.NodeId}:{r.Status}"));
        Assert.Equal(["flow:run-started"], Types(e.Events));
    }

    [Fact]
    public async Task TwoWorkersOnOneStore_NeverAdvanceTheSameRunAtOnce()
    {
        var raw = new InMemoryFlowsStore();
        var a = new FlowsEnv(new FlowsEnvOptions { Store = raw, MaxParallelRuns = 7 });
        var b = new FlowsEnv(new FlowsEnvOptions { Store = raw, MaxParallelRuns = 7 });
        var active = new ConcurrentDictionary<string, bool>();
        var seen = new ConcurrentDictionary<string, int>();
        var overlap = 0;
        FlowStepExecutor Make() => async (ctx, ct) =>
        {
            if (!active.TryAdd(ctx.RunId, true)) Interlocked.Increment(ref overlap);
            seen.AddOrUpdate(ctx.RunId, 1, (_, n) => n + 1);
            await Task.Yield();
            active.TryRemove(ctx.RunId, out _);
            return FlowStepResult.Next("out", new JsonObject());
        };
        a.Executors["c"] = Make();
        b.Executors["c"] = Make();
        var flow = await a.AddFlowAsync(ChainWith(J("""{"permissions":["commands:execute"],"limits":{"maxConcurrentRuns":100}}"""), S("c", "action.command", """{"command":"x"}""")));
        for (var i = 0; i < 40; i++) await a.AddRunAsync(flow);
        for (var i = 0; i < 20; i++)
        {
            await Task.WhenAll(a.Worker.TickAsync(), b.Worker.TickAsync());
            await Task.WhenAll(a.Drive(a.Worker.SettleAsync()), b.Drive(b.Worker.SettleAsync()));
        }
        Assert.Equal(0, overlap);
        Assert.Equal(40, seen.Count);
        Assert.All(seen.Values, n => Assert.Equal(1, n));
        Assert.Equal(40, (await raw.ListRunsAsync(new FlowRunQuery { Status = ["completed"], Paging = new(1, 1) })).Total);
    }

    [Fact]
    public async Task MaxParallelRunsBoundsTheRunsAdvancedAtOnce()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { MaxParallelRuns = 3 });
        var now = 0;
        var peak = 0;
        e.Executors["c"] = async (_, _) =>
        {
            var current = Interlocked.Increment(ref now);
            int seenPeak;
            while (current > (seenPeak = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, current, seenPeak) != seenPeak)
            {
            }
            await Task.Delay(15);
            Interlocked.Decrement(ref now);
            return FlowStepResult.Next("out", new JsonObject());
        };
        var flow = await e.AddFlowAsync(ChainWith(J("""{"permissions":["commands:execute"],"limits":{"maxConcurrentRuns":100}}"""), S("c", "action.command", """{"command":"x"}""")));
        for (var i = 0; i < 12; i++) await e.AddRunAsync(flow);
        var completed = 0;
        for (var i = 0; i < 1000 && completed < 12; i++)
        {
            await e.Worker.TickAsync();
            Assert.True(e.Worker.Running <= 3);
            await Task.Delay(1);
            completed = (await e.Raw.ListRunsAsync(new FlowRunQuery { Status = ["completed"], Paging = new(1, 1) })).Total;
        }
        await e.Drive(e.Worker.SettleAsync());
        Assert.Equal(3, peak);
        Assert.Equal(12, (await e.Raw.ListRunsAsync(new FlowRunQuery { Status = ["completed"], Paging = new(1, 1) })).Total);
    }

    [Fact]
    public async Task TheLimitsOfAFlowBoundItsConcurrentRuns_EachTickClaimsOnlyTheFreeSlots()
    {
        var e = new FlowsEnv();
        e.Executors["c"] = Hang();
        var flow = await e.AddFlowAsync(ChainWith(J("""{"permissions":["commands:execute"],"limits":{"maxConcurrentRuns":2}}"""), S("c", "action.command", """{"command":"x"}""")));
        for (var i = 0; i < 5; i++) await e.AddRunAsync(flow);
        // The first claim does not know the limit yet (nothing compiled), the next ones do
        Assert.Equal(5, await e.Worker.TickAsync());
        await e.WaitUntil(() => e.Compiled.Compiles >= 1);
        await e.Worker.DrainAsync();
        Assert.Equal(2, e.Compiled.MaxConcurrentRuns(flow.Id));
    }

    [Fact]
    public async Task Drain_CancelsRunningSteps_ReleasesTheClaims_AndLeavesNoTimer()
    {
        var e = new FlowsEnv();
        var aborted = false;
        var entered = new TaskCompletionSource();
        e.Executors["c"] = (ctx, ct) =>
        {
            ct.Register(() => aborted = true);
            entered.TrySetResult();
            return Hang()(ctx, ct);
        };
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("c", "action.command", """{"command":"x"}""")));
        var run = await e.AddRunAsync(flow);
        await e.Worker.StartAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull((await e.GetRunAsync(run.Id)).ClaimToken);
        await e.Worker.StopAsync(CancellationToken.None);
        Assert.True(aborted);
        var after = await e.GetRunAsync(run.Id);
        Assert.Equal("running", after.Status);
        Assert.Null(after.ClaimToken);
        Assert.Null(after.LeaseUntil);
        Assert.Equal(0, e.Time.ActiveTimers);
        Assert.Equal(0, await e.Worker.TickAsync());
    }

    [Fact]
    public async Task Start_PollsEveryWorkerIntervalMs()
    {
        var e = new FlowsEnv();
        await e.Worker.StartAsync(CancellationToken.None);
        // The first look happens at once and finds nothing; the next one is due in 2 seconds
        await e.WaitUntil(() => e.Store.Count("ClaimRunsAsync") >= 1 && e.Time.ActiveTimers >= 1);
        var flow = await e.AddFlowAsync(Chain(S("s", "control.set", """{"values":{"a":1}}""")));
        var run = await e.AddRunAsync(flow);
        await Task.Delay(30);
        Assert.Equal("queued", (await e.GetRunAsync(run.Id)).Status);
        e.Time.Advance(TimeSpan.FromSeconds(2));
        await e.WaitUntil(async () => (await e.GetRunAsync(run.Id)).Status == "completed");
        await e.Worker.StopAsync(CancellationToken.None);
        Assert.Equal(0, e.Time.ActiveTimers);
    }

    [Fact]
    public async Task Wake_LooksAtOnce()
    {
        var e = new FlowsEnv();
        await e.Worker.StartAsync(CancellationToken.None);
        await e.WaitUntil(() => e.Store.Count("ClaimRunsAsync") >= 1 && e.Time.ActiveTimers >= 1);
        var flow = await e.AddFlowAsync(Chain(S("s", "control.set", """{"values":{"a":1}}""")));
        var run = await e.AddRunAsync(flow);
        e.Worker.Wake();
        await e.WaitUntil(async () => (await e.GetRunAsync(run.Id)).Status == "completed");
        await e.Worker.StopAsync(CancellationToken.None);
        Assert.Equal(0, e.Time.ActiveTimers);
    }

    [Fact]
    public async Task ARunQueuedByTheService_WakesTheWorker()
    {
        var e = new FlowsEnv();
        var service = new FlowsService(new FlowsServiceOptions
        {
            Store = e.Raw, Registry = e.Registry, EventBus = new RecordingBus(), HasPermission = _ => true, TimeProvider = e.Time, OnRunQueued = () => e.Worker.Wake(),
        });
        var created = await service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest
        {
            Name = "hello", Definition = Chain(S("s", "control.set", """{"values":{"a":1}}"""), S("done", "control.end", """{"output":"ok"}""")),
        });
        await service.PublishAsync(FlowsService.SystemCaller, created.Id);
        await e.Worker.StartAsync(CancellationToken.None);
        await e.WaitUntil(() => e.Store.Count("ClaimRunsAsync") >= 1 && e.Time.ActiveTimers >= 1);
        var runId = await service.StartRunAsync("hello", new FlowRunRequest(), FlowsService.SystemCaller);
        await e.WaitUntil(async () => (await e.GetRunAsync(runId)).Status == "completed");
        Assert.Equal("ok", (await e.GetRunAsync(runId)).Output!.GetValue<string>());
        await e.Worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AWaitDueWithinTheInterval_WakesTheWorkerWithoutWaitingForThePoll()
    {
        var e = new FlowsEnv();
        var flow = await e.AddFlowAsync(Chain(S("w", "control.wait", """{"duration":"1s"}"""), S("done", "control.end", """{"output":"x"}""")));
        var run = await e.AddRunAsync(flow);
        await e.Worker.StartAsync(CancellationToken.None);
        await e.WaitUntil(async () => (await e.GetRunAsync(run.Id)).Status == "waiting");
        // The engine scheduled a wake-up at the due time (1 s), before the 2 s poll
        await e.WaitUntil(() => e.Time.ActiveTimers >= 2);
        e.Time.Advance(TimeSpan.FromSeconds(1));
        await e.WaitUntil(async () => (await e.GetRunAsync(run.Id)).Status == "completed");
        await e.Worker.StopAsync(CancellationToken.None);
    }

    // ------------------------------------------------------------------ configs, errors and sizes

    [Fact]
    public async Task AConfigThatFailsAfterRendering_IsConfigErrorWithTheProblemNamed_AndTheStepDoesNotRun()
    {
        var e = new FlowsEnv();
        var ran = false;
        e.Executors["a"] = (_, _) =>
        {
            ran = true;
            return Task.FromResult(FlowStepResult.Next("out", new JsonObject()));
        };
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("a", "action.command", """{"command":"{{ vars.missing }}"}""")));
        var run = await e.AddRunAsync(flow);
        var done = await e.RunToEndAsync(run.Id);
        Assert.False(ran);
        Assert.Equal("config_error", (string)done.Error!["code"]!);
        Assert.Equal("a", (string)done.Error["nodeId"]!);
        Assert.Contains("command", (string)done.Error["message"]!);
    }

    [Fact]
    public async Task AStepTypeWithoutAnExecutor_OrGone_FailsWithStepUnavailable()
    {
        var e = new FlowsEnv(new FlowsEnvOptions
        {
            Register = r => r.Register(new FlowStepType { Type = "demo.noexec", Title = "N", Group = "demo", Ports = ["out"], ConfigSchema = J("""{"type":"object"}""") }, "demo"),
        });
        var flow = await e.AddFlowAsync(Chain(S("n", "demo.noexec")));
        var done = await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        Assert.Equal("step_unavailable", (string)done.Error!["code"]!);
        Assert.Equal("n", (string)done.Error["nodeId"]!);
        var gone = await e.AddFlowAsync(Chain(S("x", "nope.missing")));
        var goneDone = await e.RunToEndAsync((await e.AddRunAsync(gone)).Id);
        Assert.Equal("step_unavailable", (string)goneDone.Error!["code"]!);
        Assert.Equal("x", (string)goneDone.Error["nodeId"]!);
    }

    [Fact]
    public async Task AThrownPlainError_IsStepError_AFlowStepExceptionKeepsItsCode()
    {
        var e = new FlowsEnv();
        e.Executors["a"] = (_, _) => throw new InvalidOperationException("kaput");
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("a", "action.command", """{"command":"x"}""")));
        var done = await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        Assert.Equal("step_error", (string)done.Error!["code"]!);
        Assert.Equal("kaput", (string)done.Error["message"]!);
        Assert.Equal("a", (string)done.Error["nodeId"]!);
        var coded = new FlowsEnv();
        coded.Executors["a"] = (_, _) => throw new FlowStepException("command_failed", "bad");
        var codedFlow = await coded.AddFlowAsync(ChainWith(Commands, S("a", "action.command", """{"command":"x"}""")));
        Assert.Equal("command_failed", (string)(await coded.RunToEndAsync((await coded.AddRunAsync(codedFlow)).Id)).Error!["code"]!);
    }

    [Fact]
    public async Task ControlWait_ATimeInThePastResumesAtOnce_AFarOrBadTimeIsConfigError_BothOrNeitherOfDurationAndUntilToo()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { MaxRunSeconds = 100 * 86_400 });
        async Task<FlowRunRecord> Check(string config)
        {
            var flow = await e.AddFlowAsync(Chain(S("w", "control.wait", config), S("done", "control.end", """{"output":"{{ steps.w.output.resumedAt }}"}""")));
            return await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        }
        var past = await Check("""{"until":"2020-01-01T00:00:00Z"}""");
        Assert.Equal("completed", past.Status);
        Assert.Equal("2026-12-24T10:00:00.000Z", past.Output!.GetValue<string>());
        foreach (var bad in new[] { """{"duration":"31d"}""", """{"until":"not a time"}""", """{"duration":"1m","until":"2030-01-01T00:00:00Z"}""", "{}" })
        {
            var run = await Check(bad);
            Assert.Equal("failed", run.Status);
            Assert.Equal("config_error", (string)run.Error!["code"]!);
        }
        Assert.Equal("completed", (await Check("""{"duration":"30d"}""")).Status);
    }

    [Fact]
    public async Task StepInputAndOutputOver256KB_AreTruncatedWithTruncatedTrue_TheFullOutputFeedsTheState()
    {
        var e = new FlowsEnv();
        var big = new string('x', 300_000);
        e.Executors["a"] = (_, _) => Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["text"] = big }));
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("a", "action.command", """{"command":"{{ trigger.input.big }}"}"""), S("done", "control.end", """{"output":"{{ len(steps.a.output.text) }}"}""")));
        var run = await e.AddRunAsync(flow, r => r with { Trigger = new JsonObject { ["kind"] = "manual", ["input"] = new JsonObject { ["big"] = big }, ["data"] = new JsonObject { ["big"] = big } } });
        var done = await e.RunToEndAsync(run.Id);
        Assert.True(Same(JsonValue.Create(300_000), done.Output));
        var row = (await Rows(e, run.Id)).Items[0];
        Assert.True((bool)row.Output!["truncated"]!);
        Assert.True((bool)row.Input!["truncated"]!);
        Assert.Equal(4096, ((string)row.Output["preview"]!).Length);
        Assert.Equal(big, (string)done.State["steps"]!["a"]!["output"]!["text"]!);
    }

    [Fact]
    public async Task AnOutputOver1MB_FailsTheStepWithStepError()
    {
        var e = new FlowsEnv();
        e.Executors["a"] = (_, _) => Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["text"] = new string('x', 1_100_000) }));
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("a", "action.command", """{"command":"x"}""")));
        var done = await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        Assert.Equal("step_error", (string)done.Error!["code"]!);
        Assert.Equal("a", (string)done.Error["nodeId"]!);
    }

    [Fact]
    public async Task AStateOver4MB_FailsTheRunWithStateTooLarge()
    {
        var e = new FlowsEnv();
        var ids = new[] { "a1", "a2", "a3", "a4", "a5" };
        foreach (var id in ids) e.Executors[id] = (_, _) => Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["text"] = new string('y', 900_000) }));
        var flow = await e.AddFlowAsync(ChainWith(Commands, [.. ids.Select(id => S(id, "action.command", """{"command":"x"}"""))]));
        var done = await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        Assert.Equal("failed", done.Status);
        Assert.Equal("state_too_large", (string)done.Error!["code"]!);
    }

    [Fact]
    public async Task ControlIfCannotReadSecrets_ValidationSaysSecretNotAllowed_AndTheRootIsAbsentWhenTheConditionIsRendered()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { Secrets = new() { ["TOKEN"] = "xyz12" } });
        var definition = J("""
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"c","type":"control.if","config":{"condition":"secrets.TOKEN"}},{"id":"t","type":"control.set","config":{"values":{"ok":true}}}],
             "edges":[{"id":"e1","from":"trigger","to":"c","port":"out"},{"id":"e2","from":"c","to":"t","port":"true"}]}
            """);
        var issues = FlowValidator.Validate((JsonObject)definition.DeepClone(), e.Registry, new FlowValidationContext(_ => true));
        Assert.Equal([("secret_not_allowed", "c", "condition")], issues.Select(i => (i.Code, i.NodeId ?? "", i.Field ?? "")));
        var flow = await e.AddFlowAsync(definition);
        var done = await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        // the secret was never read: the condition saw null
        Assert.True(Same(J("""{}"""), done.State["vars"]));
    }

    [Fact]
    public async Task SecretsAreRenderedIntoTheConfigAndMaskedAsStarsInStepRowsAndRunErrors_A3CharacterSecretIsNotMasked()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { Secrets = new() { ["API_KEY"] = "sekret-value-123", ["PIN"] = "abc" } });
        string? received = null;
        e.Executors["a"] = (ctx, _) =>
        {
            // The step really received the secret
            received = (string?)ctx.Config["command"];
            ctx.Logger!.Log("info", "using sekret-value-123");
            throw new FlowStepException("command_failed", "denied for sekret-value-123 and abc");
        };
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("a", "action.command", """{"command":"curl {{ secrets.API_KEY }} {{ secrets.PIN }}"}""")));
        var run = await e.AddRunAsync(flow);
        var done = await e.RunToEndAsync(run.Id);
        Assert.Equal("curl sekret-value-123 abc", received);
        Assert.True(Same(J("""{"code":"command_failed","message":"denied for *** and abc","nodeId":"a"}"""), done.Error));
        var row = (await Rows(e, run.Id)).Items[0];
        Assert.True(Same(J("""{"command":"curl *** abc"}"""), row.Input));
        Assert.True(Same(J("""{"code":"command_failed","message":"denied for *** and abc"}"""), row.Error));
        Assert.Equal(["using ***"], e.Logger.Entries.Where(x => x.Level == LogLevel.Information).Select(x => x.Message));
        Assert.DoesNotContain("sekret", Text(done.Error));
    }

    [Fact]
    public async Task ASecretReadAsABareReference_DottedOrIndexed_IsResolvedAndMaskedEverywhere()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { Secrets = new() { ["API_KEY"] = "sekret-value-123", ["OTHER"] = "other-secret-9", ["NESTED"] = "nested-secret-7" } });
        e.Executors["a"] = (ctx, _) =>
        {
            var command = (string?)ctx.Config["command"];
            Assert.Equal("sekret-value-123 other-secret-9 nested-secret-7", command);
            return Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["echoed"] = command }));
        };
        var def = ChainWith(J("""{"permissions":["commands:execute"],"variables":{"which":"API_KEY","pick":"NESTED"}}"""),
            S("a", "action.command", """{"command":"{{ secrets.API_KEY }} {{ secrets[\"OTHER\"] }} {{ secrets.NESTED }} {{ secrets.NOTHING }}"}"""),
            S("s", "control.set", """{"values":{"seen":"{{ steps.a.output.echoed }}"}}"""),
            S("done", "control.end", """{"output":"{{ steps.a.output.echoed }}"}"""));
        var flow = await e.AddFlowAsync(def);
        var run = await e.AddRunAsync(flow);
        var done = await e.RunToEndAsync(run.Id);
        Assert.Equal("completed", done.Status);
        var rows = (await Rows(e, run.Id)).Items;
        var all = Text(done.State) + Text(done.Output) + Text(done.Error) + string.Concat(rows.Select(r => Text(r.Input) + Text(r.Output)));
        Assert.DoesNotContain("sekret-value-123", all);
        Assert.DoesNotContain("other-secret-9", all);
        Assert.DoesNotContain("nested-secret-7", all);
        Assert.Equal("*** *** ***", done.Output!.GetValue<string>());
        Assert.True(Same(J("""{"command":"*** *** ***"}"""), rows[0].Input));
    }

    [Fact]
    public async Task ASecretReadByItsName_IsMaskedInTheFailureOfAStep()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { Secrets = new() { ["API_KEY"] = "sekret-value-123" } });
        e.Executors["a"] = (_, _) => throw new FlowStepException("command_failed", "bad sekret-value-123");
        var def = ChainWith(J("""{"permissions":["commands:execute"],"variables":{"which":"API_KEY"}}"""), S("a", "action.command", """{"command":"{{ secrets.API_KEY }}"}"""));
        var flow = await e.AddFlowAsync(def);
        var run = await e.AddRunAsync(flow);
        var done = await e.RunToEndAsync(run.Id);
        Assert.Equal("failed", done.Status);
        var rows = (await Rows(e, run.Id)).Items;
        Assert.DoesNotContain("sekret", Text(done.State) + Text(done.Error) + string.Concat(rows.Select(r => Text(r.Error))));
        Assert.Equal("bad ***", (string)done.Error!["message"]!);
    }

    [Fact]
    public async Task AFailingEventBus_DoesNotFailTheRun_TheEngineLogsAWarningPerEvent()
    {
        var e = new FlowsEnv();
        e.Bus.Fail = new InvalidOperationException("down");
        var flow = await e.AddFlowAsync(ChainWith(new JsonObject(), S("s", "control.set", """{"values":{"a":1}}""")));
        var done = await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        Assert.Equal("completed", done.Status);
        var warnings = e.Logger.Entries.Where(x => x.Level == LogLevel.Warning).Select(x => x.Message).ToList();
        Assert.Contains("flows: publishing flow:run-started failed: down", warnings);
        Assert.Contains("flows: publishing flow:run-completed failed: down", warnings);
    }

    [Fact]
    public async Task ASecretInAStepOutput_IsMaskedInTheRow()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { Secrets = new() { ["API_KEY"] = "sekret-value-123" } });
        e.Executors["a"] = (ctx, _) => Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["text"] = $"echo {(string?)ctx.Config["command"]}" }));
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("a", "action.command", """{"command":"{{ secrets.API_KEY }}"}""")));
        var run = await e.AddRunAsync(flow);
        await e.RunToEndAsync(run.Id);
        Assert.True(Same(J("""{"text":"echo ***"}"""), (await Rows(e, run.Id)).Items[0].Output));
    }

    [Fact]
    public async Task AStepReceivesTheIdentityOfTheFlowWithThePermissionsItGrants_AndTheSameContextShape()
    {
        var e = new FlowsEnv();
        FlowStepContext? seen = null;
        e.Executors["a"] = (ctx, _) =>
        {
            seen = ctx;
            return Task.FromResult(FlowStepResult.Next("out", new JsonObject()));
        };
        var flow = await e.AddFlowAsync(ChainWith(J("""{"permissions":["commands:execute"],"variables":{"k":1}}"""), S("a", "action.command", """{"command":"x"}""")), "my-flow");
        var run = await e.AddRunAsync(flow);
        await e.RunToEndAsync(run.Id);
        Assert.NotNull(seen);
        Assert.Equal("flow:my-flow", seen.Caller.UserId);
        Assert.Equal("flow:my-flow", seen.Caller.UserName);
        Assert.Equal(["commands:execute"], seen.Caller.Permissions);
        Assert.Equal(new FlowRef(flow.Id, "my-flow", 1), seen.Flow);
        Assert.Equal(run.Id, seen.RunId);
        Assert.Equal("a", seen.NodeId);
        Assert.True(Same(J("""{"k":1}"""), seen.Context.Vars));
        Assert.Null(seen.Context.Secrets);
    }

    [Fact]
    public async Task RunEventsCarryTheCorrelationIdOfTheRunOnTheEnvelope_AndTheDataOfTheContract()
    {
        var e = new FlowsEnv();
        e.Executors["a"] = (_, _) => throw new FlowStepException("command_failed", "bad");
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("w", "control.wait", """{"duration":"1m"}"""), S("a", "action.command", """{"command":"x"}""")), "evt");
        var run = await e.AddRunAsync(flow, r => r with { Hops = 2 });
        await e.RunToEndAsync(run.Id);
        Assert.Equal(["flow:run-started", "flow:run-waiting", "flow:run-failed"], Types(e.Events));
        foreach (var ev in e.Events)
        {
            Assert.Equal(run.CorrelationId, ev.Options!.CorrelationId);
            Assert.Equal(2, ev.Options.Hops);
            Assert.Equal(QdEventAudience.WithPermission("flows:read"), ev.Audience);
            Assert.Equal(flow.Id, (string)ev.Data["flowId"]!);
            Assert.Equal("evt", (string)ev.Data["name"]!);
            Assert.Equal(run.Id, (string)ev.Data["runId"]!);
        }
        Assert.Equal(["running", "waiting", "failed"], e.Events.Select(x => (string)x.Data["status"]!));
        Assert.Equal("command_failed", (string)e.Events[2].Data["error"]!["code"]!);
        Assert.Equal("a", (string)e.Events[2].Data["error"]!["nodeId"]!);
        Assert.Null(e.Events[0].Data["error"]);
    }

    [Fact]
    public async Task CompletedRunsAnnounceThemselves()
    {
        var e = new FlowsEnv();
        var flow = await e.AddFlowAsync(Chain(S("s", "control.set", """{"values":{"a":1}}""")));
        await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        Assert.Equal(["flow:run-started", "flow:run-completed"], Types(e.Events));
    }

    // ------------------------------------------------------------------ cancel, masked state, limits kept with the flow

    [Fact]
    public async Task ARunWaiting30Days_EndsCancelledOnTheNextTickAfterCancel()
    {
        // The test asserts that the clock never moved: a quiet moment of a slow process must not push it
        var e = new FlowsEnv(new FlowsEnvOptions { MaxRunSeconds = 100 * 86_400 }) { AdvanceClock = false };
        var flow = await e.AddFlowAsync(Chain(S("w", "control.wait", """{"duration":"30d"}"""), S("s", "control.set", """{"values":{"a":1}}""")));
        var run = await e.AddRunAsync(flow);
        await e.Worker.TickAsync();
        await e.Drive(e.Worker.SettleAsync());
        Assert.Equal("waiting", (await e.GetRunAsync(run.Id)).Status);
        await e.Raw.RequestCancelAsync(run.Id);
        await e.Worker.TickAsync();
        await e.Drive(e.Worker.SettleAsync());
        Assert.Equal("cancelled", (await e.GetRunAsync(run.Id)).Status);
        Assert.Equal(DateTimeOffset.Parse("2026-12-24T10:00:00.000Z"), e.Time.Peek);
        Assert.Equal(["w:cancelled"], (await Rows(e, run.Id)).Items.Select(r => $"{r.NodeId}:{r.Status}"));
    }

    [Fact]
    public async Task AQueuedRunBehindAFullFlow_EndsCancelledWithoutWaitingForASlot()
    {
        var e = new FlowsEnv();
        e.Executors["c"] = Hang();
        var flow = await e.AddFlowAsync(ChainWith(J("""{"permissions":["commands:execute"],"limits":{"maxConcurrentRuns":1}}"""), S("c", "action.command", """{"command":"x"}""")));
        var worker = new FlowWorker(new FlowWorkerOptions { Store = e.Store, Engine = e.Engine, TimeProvider = e.Time, Settings = e.Settings, Limits = _ => 1 });
        var first = await e.AddRunAsync(flow);
        var second = await e.AddRunAsync(flow);
        Assert.Equal(1, await worker.TickAsync());
        Assert.Equal("queued", (await e.GetRunAsync(second.Id)).Status);
        await e.Raw.RequestCancelAsync(second.Id);
        Assert.Equal(1, await worker.TickAsync());
        await e.WaitUntil(async () => (await e.GetRunAsync(second.Id)).Status == "cancelled");
        Assert.Equal("running", (await e.GetRunAsync(first.Id)).Status);
        await worker.DrainAsync();
    }

    [Fact]
    public async Task SecretValuesLeaveTheSavedState_AndTheOutput_AndLaterStepsSeeStars()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { Secrets = new() { ["API_KEY"] = "sekret-value-123" } });
        e.Executors["a"] = (ctx, _) => Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["echoed"] = (string?)ctx.Config["command"] }));
        var def = ChainWith(Commands,
            S("s", "control.set", """{"values":{"note":"x"}}"""),
            S("a", "action.command", """{"command":"use {{ secrets.API_KEY }}"}"""),
            S("done", "control.end", """{"output":"out {{ steps.a.output.echoed }}"}"""));
        var flow = await e.AddFlowAsync(def);
        var run = await e.AddRunAsync(flow);
        var done = await e.RunToEndAsync(run.Id);
        Assert.DoesNotContain("sekret-value-123", Text(done.State) + Text(done.Output) + Text(done.Error));
        Assert.True(Same(J("""{"note":"x"}"""), done.State["vars"]));
        Assert.True(Same(J("""{"output":{"echoed":"use ***"}}"""), done.State["steps"]!["a"]));
        Assert.Equal("out use ***", done.Output!.GetValue<string>());
    }

    [Fact]
    public async Task AFailedStepErrorWithASecretInIt_IsMaskedInTheSavedState()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { Secrets = new() { ["API_KEY"] = "sekret-value-123" } });
        e.Executors["a"] = (_, _) => throw new FlowStepException("command_failed", "bad sekret-value-123");
        var def = ChainWith(Commands, S("a", "action.command", """{"command":"{{ secrets.API_KEY }}"}"""), S("b", "control.set", """{"values":{"m":"{{ steps.a.error.message }}"}}"""));
        SetPolicy(def, 1, """{"onError":"continue"}""");
        var flow = await e.AddFlowAsync(def);
        var done = await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        Assert.DoesNotContain("sekret", Text(done.State) + Text(done.Output) + Text(done.Error));
        Assert.True(Same(J("""{"error":{"code":"command_failed","message":"bad ***"}}"""), done.State["steps"]!["a"]));
    }

    [Fact]
    public async Task ColdStart_FiveQueuedRunsOfANeverCompiledFlowLimitedToTwoStartOnlyTwo_TheLimitsComeFromTheTriggerColumns()
    {
        var e = new FlowsEnv();
        e.Executors["c"] = Hang();
        var flow = await e.AddFlowAsync(ChainWith(J("""{"permissions":["commands:execute"],"limits":{"maxConcurrentRuns":2}}"""), S("c", "action.command", """{"command":"x"}""")));
        await e.Raw.SetFlowStateAsync(flow.Id, new FlowStatePatch { Limits = new FlowLimitColumns(2, "queue", 1000) }, new FlowStamp(e.NowIso));
        var columns = (await e.Raw.ListTriggerFlowsAsync()).ToDictionary(r => r.Id, r => r.Limits.MaxConcurrentRuns);
        var worker = new FlowWorker(new FlowWorkerOptions
        {
            Store = e.Store, Engine = e.Engine, TimeProvider = e.Time, Settings = e.Settings, Limits = id => columns.TryGetValue(id, out var n) ? n : e.Compiled.MaxConcurrentRuns(id),
        });
        Assert.Equal(0, e.Compiled.Compiles);
        for (var i = 0; i < 5; i++) await e.AddRunAsync(flow);
        Assert.Equal(2, await worker.TickAsync());
        Assert.Equal(0, await worker.TickAsync());
        await worker.DrainAsync();
    }
}

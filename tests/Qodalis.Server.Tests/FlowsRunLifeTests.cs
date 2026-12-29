using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.Helpers.FlowsTestKit;

namespace Qodalis.Server.Tests;

/// <summary>How long a run lives on a controlled clock (spec 7c): <c>maxRunSeconds</c> counts active time only, <c>maxRunDays</c> the whole life, and a run that ends closes its waiting step and its task.</summary>
public class FlowsRunLifeEngineTests
{
    private static async Task<List<FlowRunStepRecord>> Rows(FlowsEnv e, string runId) => await e.StepsAsync(runId);

    [Fact]
    public async Task MaxRunSecondsCountsFromTheResume_ASlowStepAfterA3DayWaitTimesOutAsActive_TheNextStepNeverRuns()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { MaxRunSeconds = 100 });
        e.Executors["slow"] = (_, _) =>
        {
            e.Time.Advance(TimeSpan.FromSeconds(200));
            return Task.FromResult(FlowStepResult.Next("out", new JsonObject()));
        };
        var flow = await e.AddFlowAsync(ChainWith(Commands, S("w", "control.wait", """{"duration":"3d"}"""), S("slow", "action.command", """{"command":"x"}"""), S("after", "control.set", """{"values":{"a":1}}""")));
        var run = await e.AddRunAsync(flow);
        var done = await e.RunToEndAsync(run.Id);
        Assert.Equal("timed_out", done.Status);
        Assert.Equal(("run_timeout", "the run was active for more than 100 seconds"), ((string)done.Error!["code"]!, (string)done.Error["message"]!));
        // the 3 days of waiting did not count; the step after the slow one never started
        Assert.Equal(["w:completed", "slow:completed"], (await Rows(e, run.Id)).Select(r => $"{r.NodeId}:{r.Status}"));
    }

    [Fact]
    public async Task ManyLongWaits_NeverUseUpMaxRunSeconds_OnlyMaxRunDaysBoundsTheirSum()
    {
        var e = new FlowsEnv(new FlowsEnvOptions { MaxRunSeconds = 86_400, MaxRunDays = 30 });
        var waits = Enumerable.Range(1, 5).Select(i => S($"w{i}", "control.wait", """{"duration":"20h"}""")).Append(S("s", "control.set", """{"values":{"a":1}}""")).ToArray();
        var flow = await e.AddFlowAsync(Chain(waits));
        var done = await e.RunToEndAsync((await e.AddRunAsync(flow)).Id);
        Assert.Equal("completed", done.Status);
        Assert.True(FlowEngine.ParseIso(done.CompletedAt!) - FlowEngine.ParseIso(done.StartedAt!) >= TimeSpan.FromHours(100));
        // the same waits against a life of 4 days: the fifth wait is past it
        var short_ = new FlowsEnv(new FlowsEnvOptions { MaxRunSeconds = 86_400, MaxRunDays = 4 });
        var cut = await short_.AddFlowAsync(Chain(waits));
        var timedOut = await short_.RunToEndAsync((await short_.AddRunAsync(cut)).Id);
        Assert.Equal(("timed_out", "the run is older than 4 days"), (timedOut.Status, (string)timedOut.Error!["message"]!));
    }

    [Fact]
    public async Task ARunAliveExactlyMaxRunDays_StillRuns_OneSecondMoreTimesItOut()
    {
        FlowsEnv Env() => new(new FlowsEnvOptions { MaxRunDays = 30 });
        var edge = Env();
        var ok = await edge.AddFlowAsync(Chain(S("w", "control.wait", """{"duration":"30d"}"""), S("s", "control.set", """{"values":{"a":1}}""")));
        Assert.Equal("completed", (await edge.RunToEndAsync((await edge.AddRunAsync(ok)).Id)).Status);
        var over = Env();
        var late = await over.AddFlowAsync(Chain(S("w", "control.wait", """{"duration":"30d"}"""), S("w2", "control.wait", """{"duration":"1s"}"""), S("s", "control.set", """{"values":{"a":1}}""")));
        var done = await over.RunToEndAsync((await over.AddRunAsync(late)).Id);
        Assert.Equal("timed_out", done.Status);
        Assert.Equal("timed_out", (await Rows(over, done.Id)).Single(r => r.NodeId == "w2").Status);
    }
}

public sealed partial class FlowsTasksTests
{
    private static JsonObject WaitThenTask(string waitFor, JsonObject task)
    {
        var def = FlowOf(task);
        var nodes = def["nodes"]!.AsArray();
        nodes.Add(JsonNode.Parse("""{"id":"hold","type":"control.wait","config":{"duration":"@@"}}""".Replace("@@", waitFor)));
        var edges = def["edges"]!.AsArray();
        edges.Single(e => e!["from"]!.GetValue<string>() == "trigger")!["to"] = "hold";
        edges.Add(JsonNode.Parse("""{"id":"e0","from":"hold","to":"ask","port":"out"}"""));
        return def;
    }

    private async Task<string> MakeWaitThenTaskAsync(Rig t, string name, string waitFor, JsonObject task)
    {
        var flow = await t.Flows.CreateAsync(Sys, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = WaitThenTask(waitFor, task) });
        await t.Flows.PublishAsync(Sys, flow.Id);
        return flow.Id;
    }

    [Fact]
    public async Task MaxRunDays_ARunThatReachesItsLifeWhileATaskWaits_IsTimedOut_TheWaitingStepIsClosed_TheTaskIsClosedAndNoActorSeesItAnyMore()
    {
        await using var t = await Rig.StartAsync(configure: f => f.SetSettings(() => new FlowsRuntimeSettings { MaxRunSeconds = 86_400, MaxRunDays = 30 }));
        // 16 days of waiting, then a task that may stay open for 16 more: the run is older than 30 days before the task is due
        await MakeWaitThenTaskAsync(t, "long-life", "16d", Obj("""{"due":"16d","form":[]}"""));
        var runId = await t.StartRunAsync("long-life");
        await t.WaitFor(async () => (await t.Flows.RunAsync(Sys, runId)).Status == "waiting" ? "ok" : null);
        t.Time.Skew = TimeSpan.FromDays(16) + TimeSpan.FromMinutes(1);
        var task = await t.WaitFor<JsonNode>(async () => (await t.Get("/tasks", "ann")).Body!["items"]!.AsArray().FirstOrDefault());
        var id = task["id"]!.GetValue<string>();
        Assert.Equal(1, (await t.Get("/tasks/count", "ann")).Body!["open"]!.GetValue<int>());
        Assert.NotNull(t.Notifications.Get($"flows:task:{id}"));

        t.Time.Skew = TimeSpan.FromDays(33);
        var run = await t.RunDone(runId);
        Assert.Equal("timed_out", run.Status);
        Assert.Equal(("run_timeout", "the run is older than 30 days"), (run.Error!["code"]!.GetValue<string>(), run.Error["message"]!.GetValue<string>()));
        // the step that waited is closed with the run, carrying its error
        var step = (await t.Flows.StepsAsync(Sys, runId)).Items.Single(s => s.NodeId == "ask");
        Assert.Equal("timed_out", step.Status);
        Assert.Equal("run_timeout", step.Error!["code"]!.GetValue<string>());
        // the task is closed too (its due time had passed, so it expired), and nobody has it open any more
        await t.WaitFor(async () => (await t.Get($"/tasks/{id}", "cara")).Body!["status"]!.GetValue<string>() != "open" ? "ok" : null);
        Assert.Equal("expired", (await t.Get($"/tasks/{id}", "cara"))["status"]!.GetValue<string>());
        Assert.Equal(0, (await t.Get("/tasks", "ann")).Body!["total"]!.GetValue<int>());
        Assert.Equal("""{"open":0,"claimedByMe":0}""", (await t.Get("/tasks/count", "ann")).Body!.ToJsonString());
        Assert.Null(t.Notifications.Get($"flows:task:{id}"));
        Assert.Equal("task_closed", Code(await t.Post($"/tasks/{id}/complete", "ann", new { outcome = "approve" })));
        Assert.NotEmpty(t.Events.OfType("flow:task-expired"));
        Assert.Equal("timed_out", t.Events.OfType("flow:run-failed").Select(e => (string)e.Data["status"]!).Last());
    }

    [Fact]
    public async Task MaxRunDays_ATaskWithoutADueTimeHasNoWakeUp_ItIsAnsweredAfterTheLife_TheRunIsTimedOutAndTheStepRowSaysSo()
    {
        // The worker's poll never fires in this test (an hour): a run due at the end of its life is woken by the poll, so with the poll running the "still parked" look below would only hold
        // while no poll lands in it (a slow machine made one land). The test moves the worker by hand where it needs it, and a signal wakes it by itself.
        await using var t = await Rig.StartAsync(configure: f => f.SetSettings(() => new FlowsRuntimeSettings { MaxRunSeconds = 86_400, MaxRunDays = 30, WorkerIntervalMs = 3_600_000 }));
        var worker = t.H.Service<FlowWorker>();
        await MakeWaitThenTaskAsync(t, "no-due", "16d", Obj("""{"form":[]}"""));
        var runId = await t.StartRunAsync("no-due");
        await t.WaitFor(async () => (await t.Flows.RunAsync(Sys, runId)).Status == "waiting" ? "ok" : null);
        t.Time.Skew = TimeSpan.FromDays(16) + TimeSpan.FromMinutes(1);
        var id = (await t.WaitFor<JsonNode>(async () =>
        {
            await worker.TickAsync();
            return (await t.Get("/tasks", "ann")).Body!["items"]!.AsArray().FirstOrDefault();
        }))["id"]!.GetValue<string>();
        // The run must be parked on the task, and the worker must have answered the wake-up that parking asks for, before the clock moves on: a pass that reads the clock after the move
        // finds the run older than its life and ends it. The step row says "waiting" before that wake-up is requested (FlowEngine.ParkAsync saves the row, then calls Wake), so it proves
        // nothing; the worker is idle once the run has left its flights (which is after Wake) and every wake-up asked for has been answered by a finished pass.
        await t.WaitFor(async () => (await t.Flows.StepsAsync(Sys, runId)).Items.Any(s => s.NodeId == "ask" && s.Status == "waiting") && worker.IsIdle ? "ok" : null);
        t.Time.Skew = TimeSpan.FromDays(40);
        // The life end is a wake-up like the others (the engine parks every wait no later than that), and nothing asks the worker for one here: the poll is an hour and no signal came,
        // so the run is still parked and its task still open. This holds because the worker is idle, not because of a pause, so there is no delay.
        Assert.Equal("waiting", (await t.Flows.RunAsync(Sys, runId)).Status);
        Assert.Equal("open", (await t.Get($"/tasks/{id}", "ann"))["status"]!.GetValue<string>());
        // the answer resumes it, and the life check ends it before the next step
        Assert.Equal(200, (await t.Post($"/tasks/{id}/complete", "ann", new { outcome = "approve" })).Code);
        var run = await t.RunDone(runId);
        Assert.Equal(("timed_out", "run_timeout"), (run.Status, run.Error!["code"]!.GetValue<string>()));
        Assert.Equal("timed_out", (await t.Flows.StepsAsync(Sys, runId)).Items.Single(s => s.NodeId == "ask").Status);
        Assert.Equal("completed", (await t.Get($"/tasks/{id}", "cara"))["status"]!.GetValue<string>());
        Assert.Equal(0, (await t.Get("/tasks", "ann")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task ATaskAndAWaitLongerThanMaxRunDays_AreRefusedAtPublishThroughTheApi_ExactlyMaxRunDaysIsAccepted()
    {
        await using var t = await Rig.StartAsync(configure: f => f.SetSettings(() => new FlowsRuntimeSettings { MaxRunSeconds = 86_400, MaxRunDays = 10 }));
        async Task<FlowsReply> Publish(string name, JsonObject def)
        {
            var made = await t.Post("", "cara", new { name, definition = def });
            Assert.Equal(201, made.Code);
            return await t.Post($"/{made["id"]!.GetValue<string>()}/publish", "cara");
        }
        var wait = await Publish("wait-11d", Chain(S("w", "control.wait", """{"duration":"11d"}""")));
        Assert.Equal((400, "invalid_definition"), (wait.Code, Code(wait)));
        Assert.Contains(wait["issues"]!.AsArray(), i => i!["nodeId"]!.GetValue<string>() == "w" && i["field"]!.GetValue<string>() == "duration" && i["message"]!.GetValue<string>().Contains("maxRunDays"));
        var task = await Publish("task-11d", FlowOf(Obj("""{"due":"11d","form":[]}""")));
        Assert.Equal((400, "invalid_definition"), (task.Code, Code(task)));
        Assert.Contains(task["issues"]!.AsArray(), i => i!["nodeId"]!.GetValue<string>() == "ask" && i["field"]!.GetValue<string>() == "due");
        Assert.Equal(200, (await Publish("wait-10d", Chain(S("w", "control.wait", """{"duration":"10d"}""")))).Code);
        Assert.Equal(200, (await Publish("task-10d", FlowOf(Obj("""{"due":"10d","form":[]}""")))).Code);
    }
}

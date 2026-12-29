using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Plugin.Tasks.EfCore;
using Qodalis.Server.Security;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The cases of the tasks steps that the Node suite has and the first .NET port left out: what a step costs in statements, the one retry on a version conflict, a stopped step that
/// writes nothing, people in a step's config, the steps and the trigger in YAML, a wait delivered by a copy that never saw the step, and a task reopened before its event is judged.
/// </summary>
public class TasksFlowsStepCasesTests
{
    private static JsonObject Cfg(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static FlowStepType Step(FlowTasksHost h, string type) => h.Host.Services.GetServices<IFlowStepProvider>().SelectMany(p => p.Steps).First(s => s.Type == type);

    private static FlowStepContext Ctx(string flowId, string flowName, JsonObject config, string key = "run-1:s:1", IFlowStepEvents? events = null, string[]? permissions = null)
    {
        var flow = new FlowRef(flowId, flowName, 1);
        return new FlowStepContext
        {
            Config = config, Context = new FlowContext { Run = new FlowRunRef("run-1", "c"), Flow = flow }, IdempotencyKey = key, Flow = flow, RunId = "run-1", NodeId = "s", Visit = 1, Events = events,
            Caller = new QdPrincipal($"flow:{flowName}", $"flow:{flowName}", permissions ?? ["tasks:use"]),
        };
    }

    private static async Task<JsonNode?> RunAsync(FlowTasksHost h, string type, string flowId, JsonObject config, string key = "run-1:s:1", CancellationToken ct = default)
    {
        var result = await Step(h, type).Execute!(Ctx(flowId, "unit", config, key), ct);
        return Assert.IsType<FlowStepNext>(result).Output;
    }

    private static Task<string> NoopFlowAsync(FlowTasksHost h, string name = "unit") => h.MakeFlowAsync(name, [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("end", "control.end")]);

    /// <summary>The actions of the steps, with a version conflict thrown by the first <see cref="Conflicts"/> writes, as when someone else changed the task between the read and the write.</summary>
    private sealed class FlakyActions(TasksService service) : TasksActions(service)
    {
        public int Conflicts { get; set; }
        public int Calls { get; set; }

        private void Maybe()
        {
            Calls++;
            if (Conflicts <= 0) return;
            Conflicts--;
            throw TasksException.Conflict(new JsonObject { ["task"] = new JsonObject() });
        }

        public override Task<JsonObject> EditAsync(TasksCaller caller, string reference, EditInput input)
        {
            Maybe();
            return base.EditAsync(caller, reference, input);
        }

        public override Task<JsonObject> MoveAsync(TasksCaller caller, string reference, string status)
        {
            Maybe();
            return base.MoveAsync(caller, reference, status);
        }
    }

    [Fact]
    public async Task UpdateAndMove_RetryOnceOnAVersionConflict_OneIsAbsorbed_TwoFailTheStepWithConflict()
    {
        await using var h = await FlowTasksHost.StartAsync();
        await h.ProjectAsync("RB");
        var flowId = await NoopFlowAsync(h);
        await h.AddFlowMemberAsync("RB", flowId);
        await h.CreateTaskAsync("RB", "one");
        var flaky = new FlakyActions(h.Tasks);
        var steps = new TasksFlowStepProvider(h.Tasks, flaky).Steps.ToDictionary(s => s.Type);
        async Task<JsonNode?> Run(string type, string json)
        {
            flaky.Calls = 0;
            return Assert.IsType<FlowStepNext>(await steps[type].Execute!(Ctx(flowId, "unit", Cfg(json)), default)).Output;
        }

        flaky.Conflicts = 1;
        Assert.Equal("two", (await Run("tasks.update", """{"ref":"RB-1","title":"two"}"""))!["title"]!.GetValue<string>());
        Assert.Equal(2, flaky.Calls);

        flaky.Conflicts = 2;
        flaky.Calls = 0;
        var failed = await Assert.ThrowsAsync<FlowStepException>(() => Run("tasks.update", """{"ref":"RB-1","title":"three"}"""));
        Assert.Equal("conflict", failed.Code);
        Assert.Equal(2, flaky.Calls);
        Assert.Equal("two", (await h.TaskAsync("RB-1"))["title"]!.GetValue<string>());

        flaky.Conflicts = 1;
        var moved = await Run("tasks.move", """{"ref":"RB-1","status":"In progress"}""");
        Assert.Equal("In progress", moved!["status"]!["name"]!.GetValue<string>());
        Assert.Equal(2, flaky.Calls);

        flaky.Conflicts = 2;
        Assert.Equal("conflict", (await Assert.ThrowsAsync<FlowStepException>(() => Run("tasks.move", """{"ref":"RB-1","status":"Done"}"""))).Code);
        Assert.Equal(2, flaky.Calls);
        Assert.Equal("In progress", (await h.TaskAsync("RB-1"))["status"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task AStoppedStep_WritesNothing_ACreateAndACommentLeaveNoRow()
    {
        await using var h = await FlowTasksHost.StartAsync();
        await h.ProjectAsync("RB");
        var flowId = await NoopFlowAsync(h);
        await h.AddFlowMemberAsync("RB", flowId);
        var made = await RunAsync(h, "tasks.create", flowId, Cfg("""{"project":"RB","title":"First"}"""), "run-1:a:1");
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        var create = await Assert.ThrowsAsync<FlowStepException>(() => RunAsync(h, "tasks.create", flowId, Cfg("""{"project":"RB","title":"Never"}"""), "run-1:z:1", stopped.Token));
        Assert.Equal("aborted", create.Code);
        var comment = await Assert.ThrowsAsync<FlowStepException>(() => RunAsync(h, "tasks.comment", flowId, Cfg("{\"ref\":\"" + made!["ref"] + "\",\"body\":\"never\"}"), "run-1:y:1", stopped.Token));
        Assert.Equal("aborted", comment.Code);
        var tasks = (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/tasks?project=RB")))["items"]!.AsArray();
        Assert.Equal(["First"], tasks.Select(t => t!["title"]!.GetValue<string>()));
        Assert.Empty((await h.OkAsync(h.TasksApi(HttpMethod.Get, "/tasks/RB-1/comments")))["items"]!.AsArray());
    }

    [Fact]
    public async Task People_InTheConfigOfCreateAndUpdate_AreIdsOrNamesWithOrWithoutAt_AndAnUnknownNameIsAnInvalidField()
    {
        await using var h = await FlowTasksHost.StartAsync(accounts: a => a.Add("cy", [], ["tasks:use"]));
        await h.ProjectAsync("RB");
        var flowId = await NoopFlowAsync(h);
        await h.AddFlowMemberAsync("RB", flowId);
        var bob = TestTasksDirectory.IdOf("bob");
        var cy = TestTasksDirectory.IdOf("cy");
        static string[] Ids(JsonNode? view) => [.. view!["assignees"]!.AsArray().Select(a => a!["id"]!.GetValue<string>()).Order()];
        var byId = await RunAsync(h, "tasks.create", flowId, Cfg($$"""{"project":"RB","title":"ids","assignees":["{{bob}}"]}"""), "r:a:1");
        Assert.Equal([bob], Ids(byId));
        var byName = await RunAsync(h, "tasks.create", flowId, Cfg("""{"project":"RB","title":"names","assignees":["@bob","cy"]}"""), "r:a:2");
        Assert.Equal([bob, cy], Ids(byName));
        await RunAsync(h, "tasks.update", flowId, Cfg($$"""{"ref":"RB-1","assignees":["{{cy}}"]}"""), "r:u:1");
        var updated = await RunAsync(h, "tasks.update", flowId, Cfg("""{"ref":"RB-1","addAssignees":["bob"]}"""), "r:u:2");
        Assert.Equal([bob, cy], Ids(updated));
        var unknown = await Assert.ThrowsAsync<FlowStepException>(() => RunAsync(h, "tasks.create", flowId, Cfg("""{"project":"RB","title":"x","assignees":["nobody"]}"""), "r:a:3"));
        Assert.Equal("invalid_field", unknown.Code);
    }

    [Fact]
    public async Task ATaskReopenedBeforeTheMovedEventIsJudged_StillCounts_TheMoveIsJudgedByWhereItWent()
    {
        await using var h = await FlowTasksHost.StartAsync();
        await h.ProjectAsync("RB");
        await h.CreateTaskAsync("RB", "one");
        var flowId = await NoopFlowAsync(h);
        await h.AddFlowMemberAsync("RB", flowId);
        var done = await h.StatusIdAsync("RB", "Done");
        await h.MoveAsync("RB-1", "Done");
        await h.MoveAsync("RB-1", "In progress");
        var task = await h.TaskAsync("RB-1");
        var e = new QdEvent { Type = "task:moved", Source = "tasks", Data = new Dictionary<string, object?> { ["taskId"] = task["id"]!.GetValue<string>(), ["ref"] = "RB-1", ["projectKey"] = "RB", ["toStatusId"] = done, ["toCategory"] = "done" } };
        var parked = new FlowParkedWait("r", "hold", 1, new FlowIdentity(flowId, "unit"), ["tasks:use"], Cfg("{\"taskId\":\"" + task["id"] + "\",\"ref\":\"RB-1\",\"target\":{\"category\":\"done\"}}"));
        var result = await Step(h, "tasks.wait").ResolveWait!(e, parked, default);
        Assert.NotNull(result);
        Assert.Equal("out", result!.Port);
    }

    private static async Task<string> WaitingFlowAsync(FlowTasksHost h, string name) =>
        await h.MakeFlowAsync(name, [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("hold", "tasks.wait", Cfg("""{"ref":"RB-1","status":"Review","timeout":"1m"}"""))]);

    [Fact]
    public async Task AWaitIsRowsOfTheStore_ACopyThatNeverSawTheStepDeliversTheEvent_AnEventForAnotherTaskOrStatusKeepsTheRunWaiting()
    {
        await using var h = await FlowTasksHost.StartAsync();
        await h.ProjectAsync("RB");
        await h.CreateTaskAsync("RB", "one");
        await h.CreateTaskAsync("RB", "two");
        var flowId = await WaitingFlowAsync(h, "waiter");
        await h.AddFlowMemberAsync("RB", flowId);
        var started = await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{flowId}/run", "root", new { input = new { } }));
        var runId = started["runId"]?.GetValue<string>() ?? started["id"]!.GetValue<string>();
        await h.FinishedAsync(runId, "root", "waiting");
        // another task, another status: still waiting
        await h.MoveAsync("RB-2", "Review");
        await h.MoveAsync("RB-1", "In progress");
        await Task.Delay(400);
        Assert.Equal("waiting", (await h.FinishedAsync(runId, "root", "waiting"))["status"]!.GetValue<string>());
        // a waiter built now over the same store (a restarted server, another copy) judges the event
        var services = h.Host.Services;
        var fresh = new FlowEventWaiters(() => services.GetRequiredService<FlowsService>(), services.GetRequiredService<IFlowsStore>(), services.GetRequiredService<IQdEventBus>(),
            services.GetRequiredService<TimeProvider>(), null, null, null, () => services.GetRequiredService<FlowStepRegistry>());
        await h.MoveAsync("RB-1", "Review");
        var task = await h.TaskAsync("RB-1");
        var e = new QdEvent { Type = "task:moved", Source = "tasks", Data = new Dictionary<string, object?> { ["taskId"] = task["id"]!.GetValue<string>(), ["ref"] = "RB-1", ["projectKey"] = "RB", ["toCategory"] = "in_review" } };
        await (Task)typeof(FlowEventWaiters).GetMethod("OnEventsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(fresh, [new List<QdEvent> { e }, default(CancellationToken)])!;
        Assert.Equal("completed", (await h.FinishedAsync(runId))["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheCanonicalExample_TaskFollowUp_ChecksAndWritesBack_WithTheTasksPluginMounted()
    {
        await using var h = await FlowTasksHost.StartAsync();
        using var stream = typeof(TasksFlowsStepCasesTests).Assembly.GetManifestResourceStream("flows-vectors.examples.task-follow-up.flow.yaml") ?? throw new FileNotFoundException("task-follow-up");
        var yaml = new StreamReader(stream).ReadToEnd();
        var checkedYaml = await h.Flows.YamlCheckAsync(FlowsService.SystemCaller, JsonValue.Create(yaml));
        Assert.True(checkedYaml.Errors.Count == 0, string.Join("; ", checkedYaml.Errors.Select(e => $"{e.Line}:{e.Column} {e.Code} {e.Message}")));
        Assert.Equal("follow-up", Assert.Single(checkedYaml.Flows).Name);
        var imported = await h.Flows.ImportYamlAsync(FlowsService.SystemCaller, JsonValue.Create(yaml));
        var exported = await h.Flows.ToYamlAsync(FlowsService.SystemCaller, new FlowYamlExportRequest { Ids = new JsonArray(imported.Flows[0].Name) });
        Assert.Contains("type: trigger.task", exported.Yaml);
        Assert.Empty((await h.Flows.YamlCheckAsync(FlowsService.SystemCaller, JsonValue.Create(exported.Yaml))).Errors);
    }

    [Fact]
    public async Task TheStepsAndTheTrigger_WriteAndReadBackInYaml_TheTriggerFlat_TheSettingsUnderWith_ThePortsAsOnTimeoutAndOnDeleted()
    {
        await using var h = await FlowTasksHost.StartAsync();
        await h.ProjectAsync("RB");
        var id = await h.MakeFlowAsync("yamlish",
            [
                FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["moved"],"project":"RB","toCategory":"done"}""")),
                FlowTasksHost.Node("hold", "tasks.wait", Cfg("""{"ref":"{{ trigger.input.task.ref }}","status":"Review","timeout":"1m"}""")),
                FlowTasksHost.Node("go", "tasks.move", Cfg("""{"ref":"{{ trigger.input.task.ref }}","status":"Done"}""")),
                FlowTasksHost.Node("late", "control.end"),
            ],
            enable: false, extra: [("trigger", "hold", "out"), ("hold", "late", "timeout"), ("hold", "go", "deleted"), ("hold", "go", "out"), ("go", "late", "out")]);
        var yaml = (await h.Flows.ToYamlAsync(FlowsService.SystemCaller, new FlowYamlExportRequest { Ids = new JsonArray(id) })).Yaml;
        Assert.Contains("type: trigger.task", yaml);
        Assert.Matches(@"on_timeout: late\s+on_deleted: go", yaml);
        var back = await h.Flows.YamlCheckAsync(FlowsService.SystemCaller, JsonValue.Create(yaml));
        Assert.Empty(back.Errors);
        var definition = back.Flows[0].Definition;
        var trigger = definition["nodes"]!.AsArray().First(n => n!["id"]!.GetValue<string>() == "trigger")!;
        Assert.Equal("trigger.task", trigger["type"]!.GetValue<string>());
        Assert.Equal("RB", trigger["config"]!["project"]!.GetValue<string>());
        Assert.Equal("done", trigger["config"]!["toCategory"]!.GetValue<string>());
        Assert.Equal("moved", trigger["config"]!["on"]![0]!.GetValue<string>());
        var edges = definition["edges"]!.AsArray().Where(e => e!["from"]!.GetValue<string>() == "hold").Select(e => $"{e!["port"]}>{e["to"]}").Order().ToList();
        Assert.Equal(["deleted>go", "out>go", "timeout>late"], edges);
    }

    // ---------------------------------------------------------------------------------------------------- what a step costs

    private sealed class Rig : IAsyncDisposable
    {
        public required FlowTasksHost Host { get; init; }
        public required SqlRecorder Recorder { get; init; }
        public required string FlowId { get; init; }
        public required string File { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            SqliteConnection.ClearAllPools();
            System.IO.File.Delete(File);
        }
    }

    private static async Task<Rig> RigAsync(int extraUsers)
    {
        var file = Path.Combine(Path.GetTempPath(), $"tfd-cost-{Guid.NewGuid():N}.db");
        var recorder = new SqlRecorder();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd => qd.AddTasksEfCore(o => o.UseSqlite($"Data Source={file}").AddInterceptors(recorder)));
        var store = services.BuildServiceProvider().GetRequiredService<ITasksStore>();
        var h = await FlowTasksHost.StartAsync(tasks: t => t.UseStore(store), accounts: a =>
        {
            for (var i = 0; i < extraUsers; i++) a.Add($"user{i}", [], ["tasks:use"]);
        });
        await h.ProjectAsync("RB");
        var flowId = await NoopFlowAsync(h, "perf");
        await h.AddFlowMemberAsync("RB", flowId);
        for (var i = 0; i < 12; i++) await h.CreateTaskAsync("RB", $"task {i}");
        return new Rig { Host = h, Recorder = recorder, FlowId = flowId, File = file };
    }

    private static async Task<List<string>> CostAsync(Rig w, string type, JsonObject config)
    {
        await w.Host.Tasks.WhenNotifiedAsync();
        w.Recorder.Reset();
        await RunAsync(w.Host, type, w.FlowId, config, "run-1:s:1");
        await w.Host.Tasks.WhenNotifiedAsync();
        return [.. w.Recorder.Statements];
    }

    [Fact]
    public async Task TheStatementsOfAStep_AreTheSameFromTheSecondToTheTenth_AndTheSameWith3AccountsAsWith60_TheDirectoryIsReadAtMostAFewTimes()
    {
        await using var small = await RigAsync(2);
        await using var big = await RigAsync(60);
        var readsBefore = big.Host.Directory.UserReads;
        var steps = new (string Type, Func<int, string> Config)[]
        {
            ("tasks.move", n => "{\"ref\":\"RB-" + n + "\",\"status\":\"" + (n % 2 == 1 ? "Done" : "In progress") + "\"}"),
            ("tasks.comment", n => "{\"ref\":\"RB-" + n + "\",\"body\":\"note " + n + "\"}"),
            ("tasks.update", n => "{\"ref\":\"RB-" + n + "\",\"title\":\"renamed " + n + "\",\"priority\":\"high\"}"),
            ("tasks.create", n => "{\"project\":\"RB\",\"title\":\"new " + n + "\"}"),
        };
        foreach (var (type, config) in steps)
        {
            var onSmall = new List<int>();
            var onBig = new List<int>();
            List<string> sample = [];
            for (var n = 1; n <= 10; n++)
            {
                onSmall.Add((await CostAsync(small, type, Cfg(config(n)))).Count);
                var statements = await CostAsync(big, type, Cfg(config(n)));
                onBig.Add(statements.Count);
                if (n == 6) sample = statements;
            }
            // warm after the first step: the first one reads the cached directory and the project
            Assert.True(onSmall.Skip(1).Distinct().Count() == 1, $"{type} on 3 accounts: {string.Join(',', onSmall)}");
            Assert.True(onBig.Skip(1).Distinct().Count() == 1, $"{type} on 60 accounts: {string.Join(',', onBig)}");
            Assert.True(onBig[5] == onSmall[5], $"{type} reads more with more accounts: {onBig[5]} against {onSmall[5]}");
            Assert.True(onBig[5] <= 40, type + " statements: " + string.Join(" | ", sample.Select(sql => sql.Split(' ')[0])));
        }
        // the 60 accounts were read at most a few times over 40 steps (the cached directory), not once per step
        Assert.InRange(big.Host.Directory.UserReads - readsBefore, 0, 3);
    }

    // ---------------------------------------------------------------------------------------------------- refusals shown on the flow, and the menu badge

    [Fact]
    public async Task TheConsoleModule_DeclaresTheMenuWidget()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tfd-console-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "extension.js"), "export default {};");
            using var files = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(dir);
            QdBuilder? captured = null;
            await using var h = await TasksApiHost.StartAsync(qd: c =>
            {
                captured = c;
                c.ConfigureConsoleModule("tasks", files);
            });
            var extension = Assert.Single(captured!.ConsoleExtensions, e => e.Id == "tasks");
            Assert.Equal(["menu"], extension.Widgets);
            Assert.Equal(("operations", "tasks:use"), (extension.Group, extension.Permission));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task TriggerTask_RefusalsAreShownOnTheFlow_ForbiddenWithoutTasksUse_NotMemberWithTheKeyOfItsOwnConfig_AStartClearsThem()
    {
        await using var h = await FlowTasksHost.StartAsync();
        await h.ProjectAsync("RB");
        JsonObject Trigger() => FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["created"],"project":"RB"}"""));
        var noGrant = await h.MakeFlowAsync("nogrant", [Trigger(), FlowTasksHost.Node("end", "control.end")], permissions: []);
        await h.AddFlowMemberAsync("RB", noGrant);
        var lonely = await h.MakeFlowAsync("lonely", [Trigger(), FlowTasksHost.Node("end", "control.end")]);
        var fine = await h.MakeFlowAsync("fine", [Trigger(), FlowTasksHost.Node("end", "control.end")]);
        await h.AddFlowMemberAsync("RB", fine);
        var triggers = h.Host.Services.GetRequiredService<FlowTriggers>();
        for (var i = 0; i < 200 && triggers.Index.Match("task:created").Count < 3; i++) await Task.Delay(20);
        await h.CreateTaskAsync("RB", "a secret title");
        await h.RunOfAsync(fine, "completed");
        async Task<JsonNode> Read(string id)
        {
            for (var i = 0; i < 200; i++)
            {
                if ((await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/{id}")))["lastTriggerError"] is { } e) return e;
                await Task.Delay(20);
            }
            throw new TimeoutException("no last trigger error");
        }
        var forbidden = await Read(noGrant);
        Assert.Equal(("forbidden", "the flow is not granted tasks:use"), (forbidden["code"]!.GetValue<string>(), forbidden["message"]!.GetValue<string>()));
        var notMember = await Read(lonely);
        Assert.Equal(("not_member", "the flow is not a member of the project RB"), (notMember["code"]!.GetValue<string>(), notMember["message"]!.GetValue<string>()));
        Assert.DoesNotContain("secret", notMember.ToJsonString());
        Assert.Null((await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/{fine}")))["lastTriggerError"]);
        // the list answers it too
        var listed = (await h.OkAsync(h.FlowsApi(HttpMethod.Get, "?size=100")))["items"]!.AsArray().First(f => f!["name"]!.GetValue<string>() == "lonely")!;
        Assert.Equal("not_member", listed["lastTriggerError"]!["code"]!.GetValue<string>());
        // a member, and the next event starts it: the error goes
        await h.AddFlowMemberAsync("RB", lonely);
        await h.CreateTaskAsync("RB", "another");
        await h.RunOfAsync(lonely, "completed");
        for (var i = 0; i < 200 && (await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/{lonely}")))["lastTriggerError"] != null; i++) await Task.Delay(20);
        Assert.Null((await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/{lonely}")))["lastTriggerError"]);
    }

    [Fact]
    public async Task TriggerTask_AdminIsNoMembership_AndAccept_AnswersTheRefusalInsteadOfNothing()
    {
        await using var h = await FlowTasksHost.StartAsync();
        await h.ProjectAsync("RB");
        var trigger = Step(h, "trigger.task").EventTrigger!;
        var e = new QdEvent { Type = "task:created", Source = "tasks", Data = new Dictionary<string, object?> { ["projectKey"] = "RB", ["ref"] = "RB-1" } };
        var none = await trigger.Accept(e, Cfg("""{"on":["created"],"project":"RB"}"""), new FlowTriggerFlow("f1", "nogrant", []), default);
        Assert.Equal(("forbidden", "the flow is not granted tasks:use"), (none!.Refused!.Code, none.Refused.Message));
        var admin = await trigger.Accept(e, Cfg("""{"on":["created"],"project":"RB"}"""), new FlowTriggerFlow("f1", "adminflow", ["tasks:admin"]), default);
        Assert.Equal("not_member", admin!.Refused!.Code);
    }
}

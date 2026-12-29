using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Mcp;
using Qodalis.Server.Notifications;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>Tasks for people (contract section 7c), as the Node plugin's flows-tasks tests: the step, actors, claim and complete, the API, commands, MCP, YAML, runners and lanes.</summary>
public sealed partial class FlowsTasksTests
{
    private static readonly QdPrincipal Sys = FlowsService.SystemCaller;

    private static readonly Dictionary<string, string[]> Perms = new()
    {
        ["ann"] = ["flows:read", "flows:tasks", "commands:execute"],
        ["bob"] = ["flows:tasks"],
        ["cara"] = ["flows:read", "flows:tasks", "flows:admin", "flows:run", "flows:edit", "flows:publish"],
        ["dave"] = ["flows:read"],
        ["eve"] = ["flows:tasks"],
        ["root"] = ["*"],
    };

    private static string Header(string who) => FlowsApiHost.User(who, Perms[who]);

    /// <summary>The users of the case: ann is in the group anns, the others in none (their id is their name).</summary>
    private sealed class People : IFlowTaskDirectory
    {
        public static readonly Dictionary<string, string[]> Groups = new() { ["ann"] = ["anns"], ["bob"] = [], ["cara"] = [], ["dave"] = [], ["eve"] = [], ["root"] = [] };

        public Task<IReadOnlyList<string>> GroupsOfAsync(string userIdOrName, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Groups.TryGetValue(userIdOrName, out var g) ? g : []);

        public Task<IReadOnlyList<string>> ResolvePeopleAsync(IReadOnlyList<string> users, IReadOnlyList<string> groups, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. Groups.Keys.Where(u => users.Contains(u) || Groups[u].Any(groups.Contains))]);
    }

    /// <summary>The real time plus an offset the test moves (timers stay real).</summary>
    private sealed class Skewed : TimeProvider
    {
        public TimeSpan Skew { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Skew;
    }

    private sealed class Rig : IAsyncDisposable
    {
        public required FlowsApiHost H { get; init; }
        public required Skewed Time { get; init; }
        public required EventRecorder Events { get; init; }
        public FlowsService Flows => H.Service<FlowsService>();
        public FlowTasksService Tasks => H.Service<FlowTasksService>();
        public QdNotificationService Notifications => (QdNotificationService)H.Service<IQdNotifications>();

        public static async Task<Rig> StartAsync(bool sweep = false, Action<QdFlowsBuilder>? configure = null)
        {
            var time = new Skewed();
            var audited = new List<string>();
            var h = await FlowsApiHost.StartAsync(f =>
            {
                f.SetTimeProvider(time).SetTaskDirectory(() => new People()).SetTaskSweep(sweep ? TimeSpan.FromMilliseconds(100) : TimeSpan.Zero).SetAudit((e, _) =>
                {
                    lock (audited) audited.Add(e.Event);
                    return Task.CompletedTask;
                });
                configure?.Invoke(f);
            }, c => c.AddMcp());
            var rig = new Rig { H = h, Time = time, Events = new EventRecorder(h.Service<IQdEventBus>(), "flow:*") };
            rig._audited = audited;
            return rig;
        }

        private List<string> _audited = [];

        public List<string> TaskAudits() { lock (_audited) return [.. _audited.Where(e => e.StartsWith("flows.task."))]; }

        public async Task<FlowsReply> Api(HttpMethod method, string path, string who, string? body = null) => await H.SendAsync(method, path, Header(who), body);
        public Task<FlowsReply> Get(string path, string who) => Api(HttpMethod.Get, path, who);
        public Task<FlowsReply> Post(string path, string who, object? body = null) => Api(HttpMethod.Post, path, who, body is string s ? s : System.Text.Json.JsonSerializer.Serialize(body ?? new { }));

        public async Task<string> MakeAsync(string name, JsonObject? task = null, JsonObject? extra = null)
        {
            var def = FlowOf(task);
            if (extra != null) foreach (var (k, v) in extra) def[k] = v?.DeepClone();
            var flow = await Flows.CreateAsync(Sys, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = def });
            await Flows.PublishAsync(Sys, flow.Id);
            return flow.Id;
        }

        public Task<string> StartRunAsync(string name, object? input = null) =>
            Flows.StartRunAsync(name, new FlowRunRequest { Input = JsonSerializer(input ?? new { }) }, Sys);

        private static JsonNode JsonSerializer(object o) => System.Text.Json.JsonSerializer.SerializeToNode(o)!;

        public async Task<T> WaitFor<T>(Func<Task<T?>> read, int ms = 8000) where T : class
        {
            var until = DateTime.UtcNow.AddMilliseconds(ms);
            while (true)
            {
                if (await read() is { } v) return v;
                if (DateTime.UtcNow > until) throw new TimeoutException("timed out waiting");
                await Task.Delay(15);
            }
        }

        public async Task<FlowRunView> RunDone(string runId) => await WaitFor(async () =>
        {
            var run = await Flows.RunAsync(Sys, runId);
            return run.Status is "completed" or "failed" or "cancelled" or "timed_out" ? run : null;
        });

        public async Task<JsonNode> FirstTask(string who = "cara") => await WaitFor<JsonNode>(async () => (await Get("/tasks?scope=all", who)).Body?["items"]?.AsArray().FirstOrDefault());

        public async ValueTask DisposeAsync()
        {
            Events.Dispose();
            await H.DisposeAsync();
        }
    }

    private static JsonObject FlowOf(JsonObject? task = null)
    {
        var config = JsonNode.Parse("""{"title":"Approve {{ trigger.input.amount }}","description":"Please look","actors":{"groups":["anns"]},"form":[{"name":"note","type":"text","required":true}]}""")!.AsObject();
        if (task != null) foreach (var (k, v) in task) config[k] = v?.DeepClone();
        var def = JsonNode.Parse("""
            {"schema":1,"nodes":[
              {"id":"trigger","type":"trigger.manual","config":{"params":[{"name":"amount","type":"number","default":5},{"name":"manager","type":"string","default":"ann"}]}},
              {"id":"ask","type":"human.task","config":{}},
              {"id":"yes","type":"control.end","config":{"output":{"result":"approved","note":"{{ steps.ask.output.values.note }}","by":"{{ steps.ask.output.completedBy.name }}"}}},
              {"id":"no","type":"control.end","config":{"output":{"result":"rejected"}}},
              {"id":"late","type":"control.end","config":{"output":{"result":"late"}}}],
             "edges":[{"id":"e1","from":"trigger","to":"ask","port":"out"},{"id":"e2","from":"ask","to":"yes","port":"approve"},{"id":"e3","from":"ask","to":"no","port":"reject"}]}
            """)!.AsObject();
        def["nodes"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == "ask")!["config"] = config;
        if (config.ContainsKey("due")) def["edges"]!.AsArray().Add(JsonNode.Parse("""{"id":"e4","from":"ask","to":"late","port":"timeout"}"""));
        return def;
    }

    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    // ------------------------------------------------------------------ the step and the lists

    [Fact]
    public async Task CreatesOneTaskPerRun_ParksTheRun_ListsItForItsActorsOnly_CountsItAndNotifies()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds");
        var runId = await t.StartRunAsync("refunds", new { amount = 120 });
        var task = await t.FirstTask();
        Assert.Equal("open", task["status"]!.GetValue<string>());
        Assert.Equal("Approve 120", task["title"]!.GetValue<string>());
        Assert.Equal((runId, "refunds", "ask", 1), (task["runId"]!.GetValue<string>(), task["flowName"]!.GetValue<string>(), task["nodeId"]!.GetValue<string>(), task["visit"]!.GetValue<int>()));
        Assert.Equal("""{"groups":["anns"]}""", task["actors"]!.ToJsonString());
        Assert.Equal(["approve", "reject"], task["outcomes"]!.AsArray().Select(o => o!["name"]!.GetValue<string>()));
        var waiting = (await t.Flows.RunAsync(Sys, runId)).WaitingFor!;
        Assert.Equal("task", waiting.Kind);
        Assert.Equal("""{"title":"Approve 120","actors":{"users":[],"groups":["anns"]}}""", waiting.Data!.ToJsonString());
        Assert.Equal("waiting", (await t.Flows.RunAsync(Sys, runId)).Status);
        var id = task["id"]!.GetValue<string>();
        var mine = (await t.Get("/tasks", "ann")).Body!;
        Assert.Equal(1, mine["total"]!.GetValue<int>());
        Assert.Equal(id, mine["items"]![0]!["id"]!.GetValue<string>());
        foreach (var other in new[] { "bob", "eve" }) Assert.Equal(0, (await t.Get("/tasks", other)).Body!["total"]!.GetValue<int>());
        Assert.Equal("""{"open":1,"claimedByMe":0}""", (await t.Get("/tasks/count", "ann")).Body!.ToJsonString());
        Assert.Equal("""{"open":0,"claimedByMe":0}""", (await t.Get("/tasks/count", "bob")).Body!.ToJsonString());
        Assert.Equal(id, (await t.Get($"/tasks/{id}", "ann"))["id"]!.GetValue<string>());
        Assert.Equal(404, (await t.Get($"/tasks/{id}", "bob")).Code);
        Assert.Equal(id, (await t.Get($"/tasks/{id}", "cara"))["id"]!.GetValue<string>());
        var note = t.Notifications.Get($"flows:task:{id}")!;
        Assert.Equal(("Approve 120", $"/x/flows/tasks/{id}", "flows:tasks", "flows.task"), (note.Title, note.Link, note.RequiredPermission, note.Kind));
        Assert.Equal(["ann"], note.AudienceUsers);
        Assert.NotEmpty(t.Events.OfType("flow:task-created"));
    }

    [Fact]
    public async Task TheNotificationReachesTheUsersNamedAndTheMembersOfTheGroupsNamed_AndNobodyElse_APermissionActorKeepsThePermissionAudience()
    {
        await using var t = await Rig.StartAsync();
        const string title = "Approve 424242";
        List<string> Listed(string name, params string[] perms) => [.. t.Notifications
            .List(new QdNotificationViewer(name, p => (perms.Length == 0 ? ["flows:tasks"] : perms).Contains(p))).Items.Where(n => n.Kind == "flows.task" && n.Title == title).Select(n => n.Title)];
        await t.MakeAsync("people", Obj("""{"actors":{"users":["bob"],"groups":["anns"]},"form":[]}"""));
        await t.StartRunAsync("people", new { amount = 424242 });
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        // bob by name, ann through her group; eve holds flows:tasks too and neither sees it nor counts it
        Assert.Equal([title], Listed("bob"));
        Assert.Equal([title], Listed("ann"));
        Assert.Empty(Listed("eve"));
        Assert.Empty(t.Notifications.List(new QdNotificationViewer("eve", _ => true), unread: true).Items.Where(n => n.Title == title));
        Assert.Single(t.Notifications.List(new QdNotificationViewer("bob", _ => true), unread: true).Items.Where(n => n.Title == title));
        // reassigned to eve only: bob and ann lose it
        await t.Post($"/tasks/{id}/reassign", "cara", new { actors = new { users = new[] { "eve" } } });
        Assert.Equal([title], Listed("eve"));
        Assert.Empty(Listed("bob"));
        Assert.Empty(Listed("ann"));
        // a permission actor: everyone who holds the permission sees it
        await t.Post($"/tasks/{id}/reassign", "cara", new { actors = new { permission = "flows:read" } });
        Assert.Equal([title], Listed("ann", "flows:tasks", "flows:read"));
        Assert.Empty(Listed("eve"));
        Assert.Equal("flows:read", t.Notifications.Get($"flows:task:{id}:permission")!.RequiredPermission);
        Assert.Null(t.Notifications.Get($"flows:task:{id}"));
        // answering removes every notification of the task
        Assert.Equal(200, (await t.Post($"/tasks/{id}/complete", "cara", new { outcome = "approve" })).Code);
        Assert.Null(t.Notifications.Get($"flows:task:{id}:permission"));
    }

    [Fact]
    public async Task TheRunFilterListsTheTasksOfOneRunOnly_TotalIncluded_WithStatusScopeAndPaging()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds");
        await t.MakeAsync("other-refunds");
        var first = await t.StartRunAsync("refunds", new { amount = 1 });
        var second = await t.StartRunAsync("other-refunds", new { amount = 2 });
        await t.StartRunAsync("refunds", new { amount = 3 });
        await t.WaitFor(async () => (await t.Get("/tasks?scope=all", "cara")).Body!["total"]!.GetValue<int>() >= 3 ? "ok" : null);
        var mine = (await t.Get($"/tasks?scope=all&run={first}&status=open", "cara")).Body!;
        Assert.Equal(1, mine["total"]!.GetValue<int>());
        Assert.Equal([first], mine["items"]!.AsArray().Select(x => x!["runId"]!.GetValue<string>()));
        Assert.Equal(["other-refunds"], (await t.Get($"/tasks?scope=all&run={second}", "cara")).Body!["items"]!.AsArray().Select(x => x!["flowName"]!.GetValue<string>()));
        var none = (await t.Get("/tasks?scope=all&run=nope", "cara")).Body!;
        Assert.Equal((0, 0), (none["total"]!.GetValue<int>(), none["items"]!.AsArray().Count));
        // the run filter works for an actor's own list too, and with paging
        Assert.Equal(1, (await t.Get($"/tasks?run={first}&page=1&size=1", "ann")).Body!["total"]!.GetValue<int>());
        var page2 = (await t.Get($"/tasks?run={first}&page=2&size=1", "ann")).Body!;
        Assert.Equal((1, 0), (page2["total"]!.GetValue<int>(), page2["items"]!.AsArray().Count));
        Assert.Equal(0, (await t.Get("/tasks?scope=all&status=completed", "cara")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task ScopeAllAndTheFlowAndStatusFilters_ScopeAllNeedsFlowsAdmin()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds");
        await t.MakeAsync("other");
        await t.StartRunAsync("refunds");
        await t.StartRunAsync("other");
        await t.WaitFor(async () => (await t.Get("/tasks?scope=all", "cara")).Body!["total"]!.GetValue<int>() == 2 ? "ok" : null);
        Assert.Equal(1, (await t.Get("/tasks?scope=all&flow=other", "cara")).Body!["total"]!.GetValue<int>());
        Assert.Equal(0, (await t.Get("/tasks?scope=all&status=completed", "cara")).Body!["total"]!.GetValue<int>());
        Assert.Equal(403, (await t.Get("/tasks?scope=all", "ann")).Code);
        Assert.Equal(400, (await t.Get("/tasks?status=nonsense", "ann")).Code);
        Assert.Equal(2, (await t.Get("/tasks?scope=all&size=1", "cara")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task ActorsMayComeFromTheRun_UsersByNameOrId_OrAPermission_AWildcardHolderMatches()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("by-user", Obj("""{"actors":{"users":["{{ trigger.input.manager }}"]}}"""));
        await t.MakeAsync("by-perm", Obj("""{"actors":{"permission":"flows:admin"}}"""));
        await t.StartRunAsync("by-user", new { manager = "bob" });
        await t.StartRunAsync("by-perm");
        await t.WaitFor(async () => (await t.Get("/tasks?scope=all", "cara")).Body!["total"]!.GetValue<int>() == 2 ? "ok" : null);
        string[] Flows(JsonNode body) => [.. body["items"]!.AsArray().Select(x => x!["flowName"]!.GetValue<string>())];
        Assert.Equal(["by-user"], Flows((await t.Get("/tasks", "bob")).Body!));
        Assert.Equal(0, (await t.Get("/tasks", "ann")).Body!["total"]!.GetValue<int>());
        Assert.Equal(["by-perm"], Flows((await t.Get("/tasks", "cara")).Body!));
        Assert.Equal(["by-perm"], Flows((await t.Get("/tasks", "root")).Body!));
    }

    [Fact]
    public async Task TheStepCreatesItsTaskOncePerVisit_ASecondCreateForTheSameRunNodeAndVisitAnswersTheFirst()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds");
        var runId = await t.StartRunAsync("refunds");
        var task = await t.FirstTask();
        var flow = new FlowRef(task["flowId"]!.GetValue<string>(), "refunds", 1);
        var context = new FlowStepContext
        {
            Config = Obj("""{"title":"x","actors":{"groups":["anns"]}}"""), RunId = runId, NodeId = "ask", Visit = 1, Flow = flow, IdempotencyKey = $"{runId}:ask:1",
            Context = new FlowContext { Run = new FlowRunRef(runId, runId), Flow = flow }, Caller = Sys,
        };
        var again = await t.Tasks.CreateForStepAsync(context);
        Assert.Equal(task["id"]!.GetValue<string>(), again.Id);
    }

    // ------------------------------------------------------------------ how long a run may live

    [Fact]
    public async Task ATaskAnsweredAfter3DaysCompletesWithTheDefaultMaxRunSeconds_WaitsDoNotUseItUp_ARunAlivePastMaxRunDaysTimesOut()
    {
        await using var t = await Rig.StartAsync(configure: f => f.SetSettings(() => new FlowsRuntimeSettings { MaxRunSeconds = 86_400, MaxRunDays = 30 }));
        await t.MakeAsync("slow", Obj("""{"due":"10d"}"""));
        var runId = await t.StartRunAsync("slow", new { amount = 3 });
        var task = await t.WaitFor<JsonNode>(async () => (await t.Get("/tasks", "ann")).Body!["items"]!.AsArray().FirstOrDefault());
        t.Time.Skew = TimeSpan.FromDays(3);
        var done = await t.Post($"/tasks/{task["id"]!.GetValue<string>()}/complete", "ann", new { outcome = "approve", values = new { note = "ok" } });
        Assert.Equal(200, done.Code);
        var run = await t.Flows.WaitForRunAsync(Sys, runId, new FlowWaitOptions { Poll = TimeSpan.FromMilliseconds(20), Timeout = TimeSpan.FromSeconds(60) });
        Assert.Equal("completed", run.Status);
        Assert.Equal("""{"result":"approved","note":"ok","by":"ann"}""", run.Output!.ToJsonString());

        var second = await t.StartRunAsync("slow", new { amount = 4 });
        var task2 = await t.WaitFor<JsonNode>(async () => (await t.Get("/tasks", "ann")).Body!["items"]!.AsArray().FirstOrDefault(x => x!["runId"]!.GetValue<string>() == second));
        t.Time.Skew = TimeSpan.FromDays(40);
        await t.Post($"/tasks/{task2["id"]!.GetValue<string>()}/complete", "ann", new { outcome = "approve", values = new { note = "too late" } });
        var late = await t.Flows.WaitForRunAsync(Sys, second, new FlowWaitOptions { Poll = TimeSpan.FromMilliseconds(20), Timeout = TimeSpan.FromSeconds(60) });
        Assert.Equal("timed_out", late.Status);
        Assert.Equal(("run_timeout", "the run is older than 30 days"), (late.Error!["code"]!.GetValue<string>(), late.Error["message"]!.GetValue<string>()));
    }

    // ------------------------------------------------------------------ claim, release and complete

    [Fact]
    public async Task Claim_OnlyAnActor_OneClaimer_ReleaseByTheClaimerOrAnAdmin_CompleteByTheClaimerOnly()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds");
        await t.StartRunAsync("refunds");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        Assert.Equal(403, (await t.Post($"/tasks/{id}/claim", "bob")).Code);
        Assert.Equal(403, (await t.Post($"/tasks/{id}/claim", "dave")).Code);
        var claimed = await t.Post($"/tasks/{id}/claim", "ann");
        Assert.Equal("ann", claimed["claimedBy"]!["name"]!.GetValue<string>());
        Assert.Equal(200, (await t.Post($"/tasks/{id}/claim", "ann")).Code);
        Assert.Equal("""{"open":1,"claimedByMe":1}""", (await t.Get("/tasks/count", "ann")).Body!.ToJsonString());
        Assert.Equal(409, (await t.Post($"/tasks/{id}/release", "bob")).Code);
        Assert.Null((await t.Post($"/tasks/{id}/release", "cara"))["claimedBy"]);
        await t.Post($"/tasks/{id}/claim", "ann");
        // another actor cannot take a claimed task nor complete it
        await t.Post($"/tasks/{id}/reassign", "cara", new { actors = new { groups = new[] { "anns" }, users = new[] { "bob" } } });
        Assert.Null((await t.Get($"/tasks/{id}", "ann"))["claimedBy"]);
        await t.Post($"/tasks/{id}/claim", "ann");
        Assert.Equal(409, (await t.Post($"/tasks/{id}/complete", "bob", new { outcome = "approve", values = new { note = "x" } })).Code);
        Assert.Equal(409, (await t.Post($"/tasks/{id}/claim", "bob")).Code);
    }

    [Fact]
    public async Task CompleteChecksTheOutcomeAndTheForm_ResumesTheRunByTheOutcomeWithTheOutput_AndIsRefusedTheSecondTime()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds");
        var runId = await t.StartRunAsync("refunds", new { amount = 7 });
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        Task<FlowsReply> Complete(string who, object body) => t.Post($"/tasks/{id}/complete", who, body);
        var bad = await Complete("ann", new { outcome = "maybe", values = new { note = "n" } });
        Assert.Equal(("invalid_input", "outcome"), (bad["error"]!.GetValue<string>(), bad["field"]!.GetValue<string>()));
        var missing = await Complete("ann", new { outcome = "approve" });
        Assert.Equal(("invalid_input", "values.note"), (missing["error"]!.GetValue<string>(), missing["field"]!.GetValue<string>()));
        Assert.Equal("values.note", (await Complete("ann", new { outcome = "approve", values = new { note = 1 } }))["field"]!.GetValue<string>());
        Assert.Equal("values.extra", (await Complete("ann", new { outcome = "approve", values = new { note = "n", extra = 1 } }))["field"]!.GetValue<string>());
        Assert.Equal(403, (await Complete("bob", new { outcome = "approve", values = new { note = "n" } })).Code);
        var done = await Complete("ann", new { outcome = "approve", values = new { note = "looks fine" }, comment = "ok by me" });
        Assert.Equal(200, done.Code);
        Assert.Equal(("completed", "approve", "ok by me", "ann"), (done["status"]!.GetValue<string>(), done["outcome"]!.GetValue<string>(), done["comment"]!.GetValue<string>(), done["completedBy"]!["name"]!.GetValue<string>()));
        Assert.Equal("looks fine", done["values"]!["note"]!.GetValue<string>());
        var run = await t.RunDone(runId);
        Assert.Equal("completed", run.Status);
        Assert.Equal("""{"result":"approved","note":"looks fine","by":"ann"}""", run.Output!.ToJsonString());
        var step = (await t.Flows.StepsAsync(Sys, runId)).Items.Single(s => s.NodeId == "ask");
        Assert.Equal(("completed", "approve"), (step.Status, step.Port));
        Assert.Equal(("approve", "ok by me", "ann"), (step.Output!["outcome"]!.GetValue<string>(), step.Output["comment"]!.GetValue<string>(), step.Output["completedBy"]!["name"]!.GetValue<string>()));
        var again = await Complete("ann", new { outcome = "reject", values = new { note = "n" } });
        Assert.Equal(("task_closed", "completed"), (again["error"]!.GetValue<string>(), again["status"]!.GetValue<string>()));
        Assert.Null(t.Notifications.Get($"flows:task:{id}"));
        Assert.NotEmpty(t.Events.OfType("flow:task-created"));
        Assert.NotEmpty(t.Events.OfType("flow:task-completed"));
    }

    [Fact]
    public async Task TwoPeopleCompletingAtOnce_OneWins_TheOtherGetsAConflict()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds", Obj("""{"actors":{"groups":["anns"],"users":["bob"]},"form":[]}"""));
        await t.StartRunAsync("refunds");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        var both = await Task.WhenAll(t.Post($"/tasks/{id}/complete", "ann", new { outcome = "approve" }), t.Post($"/tasks/{id}/complete", "bob", new { outcome = "reject" }));
        Assert.Equal([200, 409], both.Select(r => r.Code).Order());
    }

    [Fact]
    public async Task CustomOutcomesArethePorts_AFlowWiredByThemRunsTheRightBranch()
    {
        await using var t = await Rig.StartAsync();
        var def = FlowOf(Obj("""{"outcomes":[{"name":"refund"},{"name":"escalate","style":"danger"}],"form":[]}"""));
        def["nodes"]!.AsArray().Add(JsonNode.Parse("""{"id":"esc","type":"control.end","config":{"output":{"result":"escalated"}}}"""));
        def["edges"] = JsonNode.Parse("""[{"id":"e1","from":"trigger","to":"ask","port":"out"},{"id":"e2","from":"ask","to":"yes","port":"refund"},{"id":"e3","from":"ask","to":"esc","port":"escalate"}]""");
        var flow = await t.Flows.CreateAsync(Sys, new FlowCreateRequest { Name = JsonValue.Create("custom"), Definition = def });
        await t.Flows.PublishAsync(Sys, flow.Id);
        var runId = await t.StartRunAsync("custom");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        await t.Post($"/tasks/{id}/complete", "ann", new { outcome = "escalate" });
        Assert.Equal("""{"result":"escalated"}""", (await t.RunDone(runId)).Output!.ToJsonString());
    }

    // ------------------------------------------------------------------ administrators, due times, reminders and the end of runs

    [Fact]
    public async Task ReassignReplacesTheActors_CancelFailsTheStepWithTaskCancelled_BothNeedFlowsAdmin()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds");
        await t.StartRunAsync("refunds");
        var task = await t.FirstTask();
        var id = task["id"]!.GetValue<string>();
        Assert.Equal(403, (await t.Post($"/tasks/{id}/reassign", "ann", new { actors = new { users = new[] { "bob" } } })).Code);
        Assert.Equal(400, (await t.Post($"/tasks/{id}/reassign", "cara", new { actors = new { } })).Code);
        Assert.Equal("""{"users":["bob"]}""", (await t.Post($"/tasks/{id}/reassign", "cara", new { actors = new { users = new[] { "bob" } } }))["actors"]!.ToJsonString());
        Assert.Equal(0, (await t.Get("/tasks", "ann")).Body!["total"]!.GetValue<int>());
        Assert.Equal(1, (await t.Get("/tasks", "bob")).Body!["total"]!.GetValue<int>());
        Assert.Equal(403, (await t.Post($"/tasks/{id}/cancel", "bob")).Code);
        Assert.Equal("cancelled", (await t.Post($"/tasks/{id}/cancel", "cara"))["status"]!.GetValue<string>());
        var run = await t.RunDone(task["runId"]!.GetValue<string>());
        Assert.Equal("failed", run.Status);
        Assert.Equal(("task_cancelled", "ask"), (run.Error!["code"]!.GetValue<string>(), run.Error["nodeId"]!.GetValue<string>()));
        Assert.NotEmpty(t.Events.OfType("flow:task-cancelled"));
        Assert.Equal("task_closed", (await t.Post($"/tasks/{id}/cancel", "cara"))["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task ATaskWithDue_TheRunLeavesByTimeout_TheSweepExpiresTheTask_CompletingAfterTheDueTimeIsRefused()
    {
        await using var t = await Rig.StartAsync(sweep: true);
        await t.MakeAsync("timed", Obj("""{"due":"1s","form":[]}"""));
        var first = await t.StartRunAsync("timed");
        var task = await t.FirstTask();
        var id = task["id"]!.GetValue<string>();
        t.Time.Skew = TimeSpan.FromSeconds(2);
        var run = await t.RunDone(first);
        Assert.Equal("""{"result":"late"}""", run.Output!.ToJsonString());
        // the run ended by its timeout port: its task expired (not cancelled) with it
        await t.WaitFor(async () => (await t.Get($"/tasks/{id}", "ann")).Body!["status"]!.GetValue<string>() == "expired" ? "ok" : null);
        Assert.NotEmpty(t.Events.OfType("flow:task-expired"));
        Assert.Equal(0, (await t.Tasks.SweepAsync()).Expired);
        Assert.Equal("task_closed", (await t.Post($"/tasks/{id}/complete", "ann", new { outcome = "approve" }))["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task CompletingPastTheDueTimeBeforeTheSweepExpiresTheTask_AndAnswersTaskClosed()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("timed2", Obj("""{"due":"1h","form":[]}"""));
        await t.StartRunAsync("timed2");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        t.Time.Skew = TimeSpan.FromHours(2);
        var refused = await t.Post($"/tasks/{id}/complete", "ann", new { outcome = "approve" });
        Assert.Equal(("task_closed", "expired"), (refused["error"]!.GetValue<string>(), refused["status"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ClaimingPastTheDueTimeBeforeAnythingExpiresTheTask_ClosesItAsExpired_AndTheRunAdvancesOnItsNextTick()
    {
        // No worker, no sweep: only the claim and the ticks the test makes touch the task, so nothing can expire it first
        await using var t = await Rig.StartAsync(configure: f => f.Background(false));
        var worker = t.H.Service<FlowWorker>();
        await t.MakeAsync("timed3", Obj("""{"due":"1h","form":[]}"""));
        var runId = await t.StartRunAsync("timed3");
        await worker.TickAsync();
        await worker.SettleAsync();
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        Assert.Equal("open", (await t.Get($"/tasks/{id}", "ann")).Body!["status"]!.GetValue<string>());

        t.Time.Skew = TimeSpan.FromHours(2);
        var refused = await t.Post($"/tasks/{id}/claim", "ann");
        Assert.Equal((409, "task_closed", "expired"), (refused.Code, refused["error"]!.GetValue<string>(), refused["status"]!.GetValue<string>()));
        Assert.Equal("expired", (await t.Get($"/tasks/{id}", "ann")).Body!["status"]!.GetValue<string>());
        Assert.NotEmpty(t.Events.OfType("flow:task-expired"));

        await worker.TickAsync();
        await worker.SettleAsync();
        var run = await t.RunDone(runId);
        Assert.Equal("""{"result":"late"}""", run.Output!.ToJsonString());
    }

    [Fact]
    public async Task ATaskPastItsDueTimeIsClosedToEveryAction_ListsAndTheCount_EvenBeforeTheWorkerTicked_TheRunLeavesByTimeoutOnce()
    {
        // No worker ticking in the background and no sweep: only the action, and the ticks the test makes, can touch the task
        await using var t = await Rig.StartAsync(configure: f => f.Background(false));
        var worker = t.H.Service<FlowWorker>();
        await t.MakeAsync("overdue", Obj("""{"due":"1h","form":[]}"""));
        var actions = new (string Action, string Who, object Body)[]
        {
            ("claim", "ann", new { }), ("release", "ann", new { }), ("complete", "ann", new { outcome = "approve" }),
            ("reassign", "cara", new { actors = new { users = new[] { "bob" } } }), ("cancel", "cara", new { }),
        };
        foreach (var (action, who, body) in actions)
        {
            var runId = await t.StartRunAsync("overdue", new { amount = 1 });
            await worker.TickAsync();
            await worker.SettleAsync();
            var id = (await t.WaitFor<JsonNode>(async () => (await t.Get($"/tasks?scope=all&run={runId}", "cara")).Body!["items"]!.AsArray().FirstOrDefault()))["id"]!.GetValue<string>();
            t.Time.Skew += TimeSpan.FromHours(2);
            // the due time passed and nobody swept: the action expires the task and is refused
            var answer = await t.Post($"/tasks/{id}/{action}", who, body);
            Assert.Equal((action, 409, "task_closed", "expired"), (action, answer.Code, answer["error"]!.GetValue<string>(), answer["status"]!.GetValue<string>()));
            Assert.Equal("expired", (await t.Get($"/tasks/{id}", "cara")).Body!["status"]!.GetValue<string>());
            // the run is taken out of its wait by its timeout, once
            await worker.TickAsync();
            await worker.SettleAsync();
            Assert.Equal("""{"result":"late"}""", (await t.RunDone(runId)).Output!.ToJsonString());
        }
        Assert.Equal(actions.Length, t.Events.OfType("flow:task-expired").Count());
        Assert.Equal(0, (await t.Tasks.SweepAsync()).Expired);

        // reads never write: a past-due open task is listed and counted as expired, and the stored row stays open
        var late = await t.StartRunAsync("overdue", new { amount = 2 });
        await worker.TickAsync();
        await worker.SettleAsync();
        var lateId = (await t.WaitFor<JsonNode>(async () => (await t.Get($"/tasks?scope=all&run={late}", "cara")).Body!["items"]!.AsArray().FirstOrDefault()))["id"]!.GetValue<string>();
        Assert.Equal(1, (await t.Get("/tasks/count", "ann")).Body!["open"]!.GetValue<int>());
        t.Time.Skew += TimeSpan.FromHours(2);
        Assert.Equal(0, (await t.Get("/tasks/count", "ann")).Body!["open"]!.GetValue<int>());
        Assert.Equal(0, (await t.Get("/tasks?status=open", "ann")).Body!["total"]!.GetValue<int>());
        var expired = (await t.Get($"/tasks?scope=all&status=expired&run={late}", "cara")).Body!["items"]!.AsArray();
        Assert.Equal(["expired"], expired.Select(x => x!["status"]!.GetValue<string>()));
        Assert.Equal("expired", (await t.Get($"/tasks?scope=all&status=open,expired&run={late}", "cara")).Body!["items"]![0]!["status"]!.GetValue<string>());
        Assert.Equal("expired", (await t.Get($"/tasks/{lateId}", "cara")).Body!["status"]!.GetValue<string>());
        var before = t.Events.OfType("flow:task-expired").Count();
        Assert.Equal("open", (await t.H.Service<IFlowsStore>().GetTaskAsync(lateId))!.Status);
        Assert.Equal(before, t.Events.OfType("flow:task-expired").Count());
        Assert.Equal(1, (await t.Tasks.SweepAsync()).Expired);
        Assert.Equal(before + 1, t.Events.OfType("flow:task-expired").Count());
        Assert.Equal("expired", (await t.H.Service<IFlowsStore>().GetTaskAsync(lateId))!.Status);
    }

    [Fact]
    public async Task AReminderNotifiesAgain_AsAWarning_OnceAtTheRemindTime()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("remind", Obj("""{"due":"1h","remind":"1s","form":[]}"""));
        await t.StartRunAsync("remind");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        Assert.Equal("info", t.Notifications.Get($"flows:task:{id}")!.Severity);
        t.Time.Skew = TimeSpan.FromSeconds(2);
        Assert.Equal(1, (await t.Tasks.SweepAsync()).Reminded);
        var note = t.Notifications.Get($"flows:task:{id}")!;
        Assert.Equal(("warning", "Reminder: Approve 5"), (note.Severity, note.Title));
        Assert.Equal(0, (await t.Tasks.SweepAsync()).Reminded);
    }

    [Fact]
    public async Task CancellingTheRunCancelsItsOpenTasks_ARunThatEndsElsewhereDoesToo()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds");
        var runId = await t.StartRunAsync("refunds");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        await t.Flows.CancelAsync(Sys, runId);
        await t.RunDone(runId);
        await t.WaitFor(async () => (await t.Get($"/tasks/{id}", "cara")).Body!["status"]!.GetValue<string>() == "cancelled" ? "ok" : null);
        // the notification is resolved a moment after the store write that closes the task
        await t.WaitFor(async () => t.Notifications.Get($"flows:task:{id}") == null ? "ok" : null);
    }

    [Fact]
    public async Task ATaskCreatedForARunThatEndedMeanwhile_IsClosedAtOnce_AndItsNotificationToo()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds");
        var runId = await t.StartRunAsync("refunds");
        await t.FirstTask();
        await t.Flows.CancelAsync(Sys, runId);
        await t.RunDone(runId);
        // the run's end closed the tasks it had; a step that was still making its task when the run ended finishes now
        await t.WaitFor(async () => (await t.Tasks.CancelForRunAsync(runId)) == 0 ? "ok" : null);
        var run = await t.Flows.RunAsync(Sys, runId);
        var flow = new Qodalis.Server.Abstractions.Flows.FlowRef(run.FlowId, "refunds", 1);
        var ctx = new Qodalis.Server.Abstractions.Flows.FlowStepContext
        {
            Config = new JsonObject { ["title"] = "Late", ["actors"] = new JsonObject { ["users"] = new JsonArray("cara") } },
            Context = new Qodalis.Server.Abstractions.Flows.FlowContext { Run = new Qodalis.Server.Abstractions.Flows.FlowRunRef(runId, "c"), Flow = flow },
            IdempotencyKey = $"{runId}:late:1", Caller = Sys, Flow = flow, RunId = runId, NodeId = "late", Visit = 1,
        };
        var late = await t.Tasks.CreateForStepAsync(ctx);
        var stored = (await t.Get($"/tasks/{late.Id}", "cara")).Body!;
        Assert.Equal("cancelled", stored["status"]!.GetValue<string>());
        Assert.Null(t.Notifications.Get($"flows:task:{late.Id}"));
    }

    [Fact]
    public async Task Audit_ClaimReleaseCompleteReassignAndCancelAreRecorded()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds", Obj("""{"form":[]}"""));
        await t.StartRunAsync("refunds");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        await t.Post($"/tasks/{id}/claim", "ann");
        await t.Post($"/tasks/{id}/release", "ann");
        await t.Post($"/tasks/{id}/reassign", "cara", new { actors = new { groups = new[] { "anns" } } });
        await t.Post($"/tasks/{id}/complete", "ann", new { outcome = "reject" });
        Assert.Equal(["flows.task.claim", "flows.task.release", "flows.task.reassign", "flows.task.complete"], t.TaskAudits());
    }

    // ------------------------------------------------------------------ permissions

    [Fact]
    public async Task EveryTaskRouteAnswers403WithoutFlowsTasks_AndAPersonWithOnlyFlowsTasksReachesThem_TheGateHasItsOwnEntry()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds");
        await t.StartRunAsync("refunds");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        (HttpMethod, string)[] routes =
        [
            (HttpMethod.Get, "/tasks"), (HttpMethod.Get, "/tasks/count"), (HttpMethod.Get, $"/tasks/{id}"), (HttpMethod.Post, $"/tasks/{id}/claim"), (HttpMethod.Post, $"/tasks/{id}/release"),
            (HttpMethod.Post, $"/tasks/{id}/complete"), (HttpMethod.Post, $"/tasks/{id}/reassign"), (HttpMethod.Post, $"/tasks/{id}/cancel"),
        ];
        foreach (var (method, path) in routes)
            Assert.Equal((method, path, 403), (method, path, (await t.Api(method, path, "dave", method == HttpMethod.Post ? "{}" : null)).Code));
        // bob holds only flows:tasks: no flows:read, yet the task routes work
        Assert.Equal(200, (await t.Get("/tasks", "bob")).Code);
    }

    [Fact]
    public async Task EveryReservedFlowNameIsRefusedByTheService_TasksIncluded()
    {
        Assert.Equal(["actions", "hooks", "import", "runs", "schema", "sources", "stats", "steps", "tasks", "validate", "yaml"], FlowModel.ReservedFlowNames.Order());
        await using var t = await Rig.StartAsync();
        foreach (var name in FlowModel.ReservedFlowNames)
        {
            var made = await t.Post("", "cara", new { name, definition = new { schema = 1, nodes = new[] { new { id = "trigger", type = "trigger.manual", config = new { } } }, edges = Array.Empty<object>() } });
            Assert.Equal((name, 400), (name, made.Code));
            Assert.Contains("reserved", made["message"]!.GetValue<string>());
        }
    }

    // ------------------------------------------------------------------ validation of the step

    [Fact]
    public async Task Validation_ActorsOutcomesFormDueAndRemindAreChecked()
    {
        await using var t = await Rig.StartAsync();
        var n = 0;
        async Task<string[]> Issues(string task)
        {
            var flow = await t.Flows.CreateAsync(Sys, new FlowCreateRequest { Name = JsonValue.Create($"v{n++}"), Definition = FlowOf(Obj(task)) });
            return [.. (await t.Flows.ValidateAsync(Sys, flow.Id)).Issues.Where(i => i.NodeId == "ask").Select(i => i.Field ?? "")];
        }
        Assert.Empty(await Issues("{}"));
        Assert.Equal(["actors"], await Issues("""{"actors":{}}"""));
        Assert.Equal(["actors"], await Issues("""{"actors":{"groups":[]}}"""));
        Assert.Contains("actors.nobody", await Issues("""{"actors":{"nobody":["x"]}}"""));
        Assert.Equal(["outcomes.0.name"], await Issues("""{"outcomes":[{"name":"Bad"}]}"""));
        Assert.Equal(["outcomes.0.name"], await Issues("""{"outcomes":[{"name":"timeout"}]}"""));
        Assert.Equal(["outcomes.0.name"], await Issues("""{"outcomes":[{"name":"error"}]}"""));
        // names of keys of a step are fine now
        Assert.Empty(await Issues("""{"outcomes":[{"name":"retry"},{"name":"next"},{"name":"title"}]}"""));
        Assert.Equal(["outcomes.1.name"], await Issues("""{"outcomes":[{"name":"a"},{"name":"a"}]}"""));
        Assert.Equal(["form.0.name"], await Issues("""{"form":[{"name":"Bad","type":"string"}]}"""));
        Assert.Equal(["due"], await Issues("""{"due":"soon"}"""));
        Assert.Equal(["due"], await Issues("""{"due":"31d"}"""));
        Assert.Equal(["remind"], await Issues("""{"remind":"x"}"""));
    }

    // ------------------------------------------------------------------ terminal and MCP

    private static async Task<(int Status, int ExitCode, string Text)> Run(Rig t, string line, string who)
    {
        t.H.Client.DefaultRequestHeaders.Remove("X-Test-User");
        t.H.Client.DefaultRequestHeaders.Add("X-Test-User", Header(who));
        var (status, text, body) = await ConfigCommands.RunAsync(t.H.Client, t.H.Service<ICliCommandRegistry>(), line);
        var exit = body.ValueKind == System.Text.Json.JsonValueKind.Object && body.TryGetProperty("exitCode", out var e) ? e.GetInt32() : -1;
        return (status, exit, text);
    }

    [Fact]
    public async Task FlowsTasks_ListsShowsClaimsCompletesWithOutcomeValuesComment_AndReleases()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds");
        await t.StartRunAsync("refunds");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        Assert.Contains("Approve 5", (await Run(t, "flows tasks", "ann")).Text);
        Assert.Equal(1, JsonNode.Parse((await Run(t, "flows tasks --json", "ann")).Text)!["total"]!.GetValue<int>());
        Assert.Equal(1, (await Run(t, "flows tasks --all", "ann")).ExitCode);
        Assert.Contains("Please look", (await Run(t, $"flows tasks show {id}", "ann")).Text);
        Assert.Equal(0, (await Run(t, $"flows tasks claim {id}", "ann")).ExitCode);
        Assert.Equal(0, (await Run(t, $"flows tasks release {id}", "ann")).ExitCode);
        Assert.Equal(1, (await Run(t, $"flows tasks complete {id} --outcome nope", "ann")).ExitCode);
        Assert.Contains("\"completed\"", (await Run(t, $$"""flows tasks complete {{id}} --outcome approve --values '{"note":"n"}' --comment hi --json""", "ann")).Text);
        Assert.Equal(403, (await Run(t, "flows tasks", "dave")).Status);
    }

    [Fact]
    public async Task Mcp_FlowsTasks_TaskGetAndTaskCompleteUseTheCaller()
    {
        await using var t = await Rig.StartAsync();
        await t.MakeAsync("refunds");
        await t.StartRunAsync("refunds");
        var id = (await t.FirstTask())["id"]!.GetValue<string>();
        var provider = t.H.Host.Services.GetServices<IMcpToolProvider>().OfType<FlowsMcpToolProvider>().Single();
        var tools = await provider.GetToolsAsync(new McpToolContext(new QdPrincipal("u", "u", ["*"]), t.H.Host.Services), CancellationToken.None);
        McpToolDefinition Tool(string name) => tools.Single(x => x.Name == name);
        Task<McpToolResult> Call(string tool, string who, object args) =>
            Tool(tool).CallAsync(JsonSerializer(args).AsObject(), new McpToolContext(new QdPrincipal(who, who, Perms[who]), t.H.Host.Services), CancellationToken.None);
        Assert.Equal(1, Call("flows_tasks", "ann", new { }).Result.Structured!["total"]!.GetValue<int>());
        Assert.Equal(0, Call("flows_tasks", "bob", new { }).Result.Structured!["total"]!.GetValue<int>());
        Assert.Equal(id, Call("flows_task_get", "ann", new { id }).Result.Structured!["id"]!.GetValue<string>());
        Assert.True(Call("flows_task_complete", "ann", new { id, outcome = "approve" }).Result.IsError);
        Assert.Equal("completed", Call("flows_task_complete", "ann", new { id, outcome = "approve", values = new { note = "n" } }).Result.Structured!["status"]!.GetValue<string>());
        Assert.Equal(["flows:tasks"], Tool("flows_tasks").RequiredPermissions);
    }

    private static JsonNode JsonSerializer(object o) => System.Text.Json.JsonSerializer.SerializeToNode(o)!;

    // ------------------------------------------------------------------ YAML

    private const string TaskYaml = """
        name: refunds-yaml
        trigger:
          type: manual
          params:
            - name: amount
              type: number
        steps:
          - id: approve
            type: task
            title: "Approve {{ trigger.input.amount }}"
            actors:
              groups: [finance]
            form:
              - name: note
                type: text
            outcomes:
              - name: refund
                title: Refund
              - name: reject
                title: Reject
                style: danger
            due: 2d
            refund: pay
            reject: end
            timeout: escalate
          - id: pay
            type: set
            with:
              values: { paid: true }
            next: end
          - id: escalate
            type: set
            with:
              values: { escalated: true }

        """;

    private static JsonObject YamlBody(string yaml) => new() { ["yaml"] = yaml };

    private static string[][] Edges(JsonNode definition, string from) =>
        [.. definition["edges"]!.AsArray().Where(e => e!["from"]!.GetValue<string>() == from).Select(e => new[] { e!["port"]!.GetValue<string>(), e["to"]!.GetValue<string>() }).OrderBy(p => p[0], StringComparer.Ordinal)];

    [Fact]
    public async Task Yaml_ATaskStepReadsWithItsOutcomesAsWiringKeysAndTimeout_AndWritesBackTheSame()
    {
        await using var t = await Rig.StartAsync();
        var read = (await t.H.Post("/yaml/check", YamlBody(TaskYaml).ToJsonString())).Body!;
        Assert.Empty(read["errors"]!.AsArray());
        var def = read["flows"]![0]!["definition"]!;
        var node = def["nodes"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == "approve")!;
        Assert.Equal("human.task", node["type"]!.GetValue<string>());
        Assert.Equal(("Approve {{ trigger.input.amount }}", "2d"), (node["config"]!["title"]!.GetValue<string>(), node["config"]!["due"]!.GetValue<string>()));
        Assert.Equal("""{"groups":["finance"]}""", node["config"]!["actors"]!.ToJsonString());
        Assert.Equal([["refund", "pay"], ["timeout", "escalate"]], Edges(def, "approve"));
        Assert.Equal(200, (await t.H.Post("/import", YamlBody(TaskYaml).ToJsonString())).Code);
        var output = (await t.H.Post("/yaml", """{"ids":["refunds-yaml"]}""")).Body!["yaml"]!.GetValue<string>();
        Assert.Contains("    type: task\n", output);
        // the wiring is written in each outcome (always `next`); the timeout stays a step key
        Assert.Matches(@"- name: refund\n\s+title: Refund\n\s+next: pay\n\s+- name: reject\n\s+title: Reject\n\s+style: danger\n\s+next: end", output);
        Assert.Matches("timeout: escalate", output);
        Assert.DoesNotMatch(@"\n\s+refund: pay", output);
        Assert.Empty((await t.H.Post("/yaml/check", YamlBody(output).ToJsonString())).Body!["errors"]!.AsArray());
        // any outcome name but timeout and error: `title`, `due` or `retry` collide with keys of the step and are wired by next
        const string odd = """
            name: odd
            trigger:
              type: manual
            steps:
              - id: ask
                type: task
                title: T
                actors: { users: [ann] }
                outcomes:
                  - name: retry
                    next: again
                  - name: title
                    next: end
                  - name: due
                    next: ask
                retry: { times: 2 }
              - id: again
                type: set
                with: { values: { a: 1 } }

            """;
        var oddRead = (await t.H.Post("/yaml/check", YamlBody(odd).ToJsonString())).Body!;
        Assert.Empty(oddRead["errors"]!.AsArray());
        var oddDef = oddRead["flows"]![0]!["definition"]!;
        Assert.Equal([["due", "ask"], ["retry", "again"]], Edges(oddDef, "ask"));
        Assert.Equal("""{"retries":2}""", oddDef["nodes"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == "ask")!["policy"]!.ToJsonString());
        // an unknown key is an error at its position
        var wrong = (await t.H.Post("/yaml/check", YamlBody(TaskYaml.Replace("refund: pay", "refnd: pay")).ToJsonString())).Body!;
        Assert.Equal(["unknown_key"], wrong["errors"]!.AsArray().Select(e => e!["code"]!.GetValue<string>()));
        // an outcome wired both ways is an error at the key
        var both = (await t.H.Post("/yaml/check", YamlBody(TaskYaml.Replace("        title: Refund\n", "        title: Refund\n        next: pay\n")).ToJsonString())).Body!;
        Assert.Contains("invalid_field", both["errors"]!.AsArray().Select(e => e!["code"]!.GetValue<string>()));
        // default outcomes: approve and reject
        const string dflt = "name: d\ntrigger:\n  type: manual\nsteps:\n  - id: ask\n    type: task\n    title: T\n    actors: { users: [ann] }\n    approve: end\n    reject: end\n";
        Assert.Empty((await t.H.Post("/yaml/check", YamlBody(dflt).ToJsonString())).Body!["errors"]!.AsArray());
    }

    // ------------------------------------------------------------------ runners and lanes

    private static JsonObject Definition(JsonObject? extra = null, JsonObject? nodeExtra = null)
    {
        var done = Obj("""{"id":"done","type":"control.end","config":{"output":{"ok":true}}}""");
        if (nodeExtra != null) foreach (var (k, v) in nodeExtra) done[k] = v?.DeepClone();
        var def = new JsonObject
        {
            ["schema"] = 1,
            ["nodes"] = new JsonArray(Obj("""{"id":"trigger","type":"trigger.manual","config":{}}"""), done),
            ["edges"] = new JsonArray(Obj("""{"id":"e1","from":"trigger","to":"done","port":"out"}""")),
        };
        if (extra != null) foreach (var (k, v) in extra) def[k] = v?.DeepClone();
        return def;
    }

    private static readonly Dictionary<string, string[]> RunPerms = new()
    {
        ["ann"] = ["flows:read", "flows:run"], ["bob"] = ["flows:read", "flows:run"], ["cara"] = ["flows:read", "flows:run", "flows:admin", "flows:edit", "flows:publish"], ["dave"] = ["flows:read"],
    };

    private static string RunHeader(string who) => FlowsApiHost.User(who, RunPerms[who]);

    private static async Task<FlowsApiHost> GatedAsync(JsonObject? runners)
    {
        var h = await FlowsApiHost.StartAsync(f => f.SetTaskDirectory(() => new GroupsOf(new() { ["bob"] = ["bobs"] })).SetTaskSweep(TimeSpan.Zero));
        var flows = h.Service<FlowsService>();
        var flow = await flows.CreateAsync(Sys, new FlowCreateRequest { Name = JsonValue.Create("gated"), Definition = Definition(runners == null ? null : new JsonObject { ["runners"] = runners }) });
        await flows.PublishAsync(Sys, flow.Id);
        return h;
    }

    private sealed class GroupsOf(Dictionary<string, string[]> groups) : IFlowTaskDirectory
    {
        public Task<IReadOnlyList<string>> GroupsOfAsync(string userIdOrName, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(groups.TryGetValue(userIdOrName, out var g) ? g : []);

        public Task<IReadOnlyList<string>> ResolvePeopleAsync(IReadOnlyList<string> users, IReadOnlyList<string> groups, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    [Fact]
    public async Task WithoutRunnersAnyoneWithFlowsRunStartsIt_WithRunnersOnlyAMatchOrFlowsAdmin_TheListAndViewSayCanRun()
    {
        await using (var open = await GatedAsync(null))
        {
            Assert.Equal(202, (await open.Post("/gated/run", "{}", RunHeader("ann"))).Code);
            Assert.True((await open.Get("/gated", RunHeader("ann")))["canRun"]!.GetValue<bool>());
            Assert.False((await open.Get("/gated", RunHeader("dave")))["canRun"]!.GetValue<bool>());
        }
        await using var t = await GatedAsync(Obj("""{"users":["ann"],"groups":["bobs"]}"""));
        Assert.Equal(202, (await t.Post("/gated/run", "{}", RunHeader("ann"))).Code);
        Assert.Equal(202, (await t.Post("/gated/run", "{}", RunHeader("bob"))).Code);
        Assert.Equal(202, (await t.Post("/gated/run", "{}", RunHeader("cara"))).Code);
        var lists = new Dictionary<string, bool>();
        foreach (var who in new[] { "ann", "bob", "cara", "dave" })
            lists[who] = (await t.Get("", RunHeader(who))).Body!["items"]!.AsArray().Single(f => f!["name"]!.GetValue<string>() == "gated")!["canRun"]!.GetValue<bool>();
        Assert.Equal(new Dictionary<string, bool> { ["ann"] = true, ["bob"] = true, ["cara"] = true, ["dave"] = false }, lists);
    }

    [Fact]
    public async Task ACallerWhoIsNotARunnerIsRefusedWith403NotRunner_AndTheViewSaysSo()
    {
        await using var h = await FlowsApiHost.StartAsync(f => f.SetTaskSweep(TimeSpan.Zero));
        var flows = h.Service<FlowsService>();
        var flow = await flows.CreateAsync(Sys, new FlowCreateRequest { Name = JsonValue.Create("only-bob"), Definition = Definition(new JsonObject { ["runners"] = Obj("""{"users":["bob"]}""") }) });
        await flows.PublishAsync(Sys, flow.Id);
        var ann = FlowsApiHost.User("ann", "flows:read", "flows:run");
        var res = await h.Post("/only-bob/run", "{}", ann);
        Assert.Equal((403, "not_runner"), (res.Code, res["error"]!.GetValue<string>()));
        Assert.False((await h.Get("/only-bob", ann))["canRun"]!.GetValue<bool>());
        // the permission form of runners
        await flows.SaveDraftAsync(Sys, flow.Id, new FlowSaveRequest { Definition = Definition(new JsonObject { ["runners"] = Obj("""{"permission":"flows:run"}""") }), ExpectedRevision = JsonValue.Create(flow.DraftRevision) });
        await flows.PublishAsync(Sys, flow.Id);
        Assert.Equal(202, (await h.Post("/only-bob/run", "{}", ann)).Code);
    }

    [Fact]
    public async Task RunnersAndLanesAreValidated_Canonical_AndSurviveYamlBothWays()
    {
        await using var t = await Rig.StartAsync();
        var bad = await t.Flows.CreateAsync(Sys, new FlowCreateRequest { Name = JsonValue.Create("bad-runners"), Definition = Definition(new JsonObject { ["runners"] = Obj("""{"nobody":[1]}""") }, Obj("""{"lane":""}""")) });
        Assert.Equal(["lane", "runners.nobody"], bad.Issues.Select(i => i.Field ?? "").Order(StringComparer.Ordinal));
        const string yaml = """
            name: laned
            runners:
              groups: [finance]
            trigger:
              type: manual
            steps:
              - id: ask
                lane: Finance
                type: set
                with:
                  values: { a: 1 }
                next: end

            """;
        var read = (await t.H.Post("/yaml/check", YamlBody(yaml).ToJsonString())).Body!;
        Assert.Empty(read["errors"]!.AsArray());
        var def = read["flows"]![0]!["definition"]!;
        Assert.Equal("""{"groups":["finance"]}""", def["runners"]!.ToJsonString());
        Assert.Equal("Finance", def["nodes"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == "ask")!["lane"]!.GetValue<string>());
        Assert.Equal(200, (await t.H.Post("/import", YamlBody(yaml).ToJsonString())).Code);
        var output = (await t.H.Post("/yaml", """{"ids":["laned"]}""")).Body!["yaml"]!.GetValue<string>();
        Assert.Contains("runners:\n  groups: [finance]", output);
        Assert.Matches(@"- id: ask\n\s+lane: Finance\n\s+type: set", output);
        Assert.Empty((await t.H.Post("/yaml/check", YamlBody(output).ToJsonString())).Body!["errors"]!.AsArray());
        // runners: {} is the same as none
        var flow = await t.Flows.CreateAsync(Sys, new FlowCreateRequest { Name = JsonValue.Create("empty-runners"), Definition = Definition(new JsonObject { ["runners"] = new JsonObject() }) });
        Assert.Null(flow.Definition["runners"]);
    }

    [Fact]
    public async Task ALaneChangesNothingAboutARun()
    {
        await using var t = await Rig.StartAsync();
        var flow = await t.Flows.CreateAsync(Sys, new FlowCreateRequest { Name = JsonValue.Create("lane-run"), Definition = Definition(null, Obj("""{"lane":"Warehouse"}""")) });
        await t.Flows.PublishAsync(Sys, flow.Id);
        var runId = await t.StartRunAsync("lane-run");
        var run = await t.RunDone(runId);
        Assert.Equal("completed", run.Status);
        Assert.Equal("""{"ok":true}""", run.Output!.ToJsonString());
    }
}

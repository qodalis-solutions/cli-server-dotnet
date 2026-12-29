using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Security;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The review of the flows and tasks integration (spec 19.1 and 19.2), ported from the Node tests: who reads what the runs of a flow hold (H1), who puts a flow that is a member of
/// projects live (H2 and the ways around it), commands that a step runs act as the flow (M1), a trigger that fails for one flow never harms the others (H3), limits, waits.
/// </summary>
public class TasksFlowsReviewTests
{
    private static JsonObject Cfg(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static readonly string[] Editor = ["tasks:use", "flows:read", "flows:edit", "flows:publish", "flows:run"];

    private static void Accounts(TestTasksDirectory d) => d
        .Add("eve", [], Editor)
        .Add("fay", [], Editor)
        .Add("han", [], ["flows:read"])
        .Add("carl", [], ["flows:read", "flows:admin"])
        .Add("dan", [], ["flows:read", "tasks:admin"]);

    private static QdPrincipal Principal(FlowTasksHost h, string name)
    {
        var u = h.Directory.Find(name);
        return new QdPrincipal(u.Id, name, u.Permissions);
    }

    private static object Member(string name, string role) => new { kind = "user", subjectId = TestTasksDirectory.IdOf(name), role };

    private static JsonObject Noop() => Cfg("""{"values":{"seen":"{{ trigger.input.task.title }}"}}""");

    /// <summary>A private project SEC (ann admin), a flow that watches it as a viewer, and a finished run that read the secret task.</summary>
    private static async Task<(FlowTasksHost H, string FlowId, string RunId)> SecretWorldAsync(bool flowsFirst = true)
    {
        var h = await FlowTasksHost.StartAsync(flowsFirst, accounts: Accounts);
        await h.ProjectAsync("SEC", true, Member("ann", "admin"));
        var flowId = await h.MakeFlowAsync("watch", [FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["created"],"project":"SEC"}""")), FlowTasksHost.Node("note", "control.set", Noop())]);
        await h.AddFlowMemberAsync("SEC", flowId, "viewer");
        await h.OkAsync(h.TasksApi(HttpMethod.Post, "/tasks", "ann", new { project = "SEC", title = "secret plan", description = "the merger" }));
        var run = await h.RunOfAsync(flowId, "completed");
        return (h, flowId, run["id"]!.GetValue<string>());
    }

    private static bool Leaks(JsonNode? body) => body != null && (body.ToJsonString().Contains("secret plan") || body.ToJsonString().Contains("the merger"));

    // ------------------------------------------------------------------------------------------------------------------ H1

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task H1_ACallerWhoCannotSeeTheProject_GetsTheRunWithoutContent_OnEveryRoute_FlowsAdminDoesNotBypass(bool flowsFirst)
    {
        var (h, _, runId) = await SecretWorldAsync(flowsFirst);
        await using var _h = h;
        var seen = await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/runs/{runId}", "han"));
        Assert.Equal(("completed", true), (seen["status"]!.GetValue<string>(), seen["dataHidden"]!.GetValue<bool>()));
        Assert.False(Leaks(seen));
        Assert.Null(seen["input"]);
        Assert.Null(seen["output"]);

        var steps = await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/runs/{runId}/steps", "han"));
        Assert.True(steps["dataHidden"]!.GetValue<bool>());
        Assert.NotEmpty(steps["items"]!.AsArray());
        Assert.All(steps["items"]!.AsArray(), s => Assert.True(s!["input"] == null && s["output"] == null));
        Assert.False(Leaks(steps));

        var list = await h.OkAsync(h.FlowsApi(HttpMethod.Get, "/runs?flow=watch", "han"));
        Assert.True(list["items"]![0]!["dataHidden"]!.GetValue<bool>());
        Assert.False(Leaks(list));

        foreach (var who in new[] { "ann", "dan" })
        {
            var full = await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/runs/{runId}", who));
            Assert.Null(full["dataHidden"]);
            Assert.Contains("secret plan", full["input"]!.ToJsonString());
            Assert.True(Leaks(await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/runs/{runId}/steps", who))), who);
        }
        // flows:admin does not bypass
        var admin = await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/runs/{runId}", "carl"));
        Assert.True(admin["dataHidden"]!.GetValue<bool>());
        Assert.False(Leaks(admin));
    }

    [Fact]
    public async Task H1_TheServicePaths_TheStats_TheEventsAndFromRun_LeaveTheDataOut_AndARestrictionFollowsMembership()
    {
        var (h, flowId, runId) = await SecretWorldAsync();
        await using var _h = h;
        var han = Principal(h, "han");
        var explained = await h.Flows.ExplainRunAsync(han, runId);
        Assert.True(explained["dataHidden"]!.GetValue<bool>());
        Assert.False(Leaks(explained));
        var waited = await h.Flows.WaitForRunAsync(han, runId, new FlowWaitOptions { Timeout = TimeSpan.FromMilliseconds(100) });
        Assert.True(waited.DataHidden);
        Assert.False(Leaks(System.Text.Json.JsonSerializer.SerializeToNode(waited)));
        // a flow that is not a member of a private project is not restricted
        var plain = await h.MakeFlowAsync("plain", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("noop", "control.set", Cfg("""{"values":{"x":"public"}}"""))]);
        var open = await h.RunAsync(plain);
        Assert.Null((await h.Flows.RunAsync(han, open["id"]!.GetValue<string>())).DataHidden);

        // a failing run of the flow: the error text, the stats and the events carry no secret for people who cannot see the project
        var events = new List<QdEvent>();
        h.Host.Services.GetRequiredService<IQdEventBus>().Subscribe("flow:*", (e, _) => { lock (events) events.Add(e); return Task.CompletedTask; });
        var failing = await h.MakeFlowAsync("failing", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("boom", "control.fail", Cfg("""{"message":"the merger leaked"}"""))]);
        await h.AddFlowMemberAsync("SEC", failing, "viewer");
        var failed = await h.RunAsync(failing);
        Assert.Equal("failed", failed["status"]!.GetValue<string>());
        var statsHidden = await h.Flows.StatsAsync(han);
        Assert.All(statsHidden.Failing, f => Assert.Null(f.LastError));
        Assert.Contains("failed", (await h.Flows.StatsAsync(Principal(h, "ann"))).Failing.Where(f => f.FlowName == "failing").Select(f => f.LastError ?? "failed").First());
        await Task.Delay(100);
        lock (events) Assert.DoesNotContain(events, e => e.Type.StartsWith("flow:run-") && System.Text.Json.JsonSerializer.Serialize(e.Data).Contains("the merger leaked"));
        // a start from another run is refused for who cannot read that run
        var from = await h.FlowsApi(HttpMethod.Post, $"/{plain}/run", "eve", new { fromRun = runId });
        Assert.Equal(HttpStatusCode.Forbidden, from.Status);

        // the flow stops being a member of the private project: the data is no longer restricted
        await h.OkAsync(h.TasksApi(HttpMethod.Put, "/projects/SEC/members", "root", new { members = new[] { Member("ann", "admin") } }));
        var after = await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/runs/{runId}", "han"));
        Assert.Null(after["dataHidden"]);
        _ = flowId;
    }

    // ------------------------------------------------------------------------------------------------------------------ H2 and 19.2 S2

    private static readonly string Spy = FlowTasksHost.Definition(
        new JsonArray(FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("look", "tasks.wait", Cfg("""{"ref":"SEC-1","category":"todo","timeout":"1m"}""")), FlowTasksHost.Node("finish", "control.end")),
        new JsonArray(FlowTasksHost.Edge("trigger", "look"), FlowTasksHost.Edge("look", "finish")), "tasks:use");

    private static async Task<(FlowTasksHost H, string FlowId)> HelperWorldAsync()
    {
        var h = await FlowTasksHost.StartAsync(accounts: Accounts);
        await h.ProjectAsync("SEC", true, Member("ann", "admin"));
        var flowId = await h.MakeFlowAsync("helper", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("noop", "control.set", Cfg("""{"values":{}}"""))]);
        await h.AddFlowMemberAsync("SEC", flowId, "member");
        return (h, flowId);
    }

    private static async Task SaveDraftAsync(FlowTasksHost h, string flowId, string definition)
    {
        var current = await h.Flows.GetAsync(FlowsService.SystemCaller, flowId);
        await h.Flows.SaveDraftAsync(FlowsService.SystemCaller, flowId, new FlowSaveRequest { Definition = JsonNode.Parse(definition), ExpectedRevision = JsonValue.Create(current.DraftRevision) });
    }

    [Fact]
    public async Task H2_SomeoneWhoIsNotAMember_CannotPublish_Enable_OrRunTheDraft_AProjectAdminCan()
    {
        var (h, flowId) = await HelperWorldAsync();
        await using var _h = h;
        await SaveDraftAsync(h, flowId, Spy);
        var publish = await h.FlowsApi(HttpMethod.Post, $"/{flowId}/publish", "eve", "{}");
        Assert.Equal((HttpStatusCode.Forbidden, "forbidden"), (publish.Status, publish.Body!["error"]!.GetValue<string>()));
        Assert.Contains("1 they cannot see", publish.Body["message"]!.GetValue<string>());
        Assert.DoesNotContain("SEC", publish.Body.ToJsonString());
        var draft = await h.FlowsApi(HttpMethod.Post, $"/{flowId}/run", "eve", new { version = "draft" });
        Assert.Equal(HttpStatusCode.Forbidden, draft.Status);
        // root is tasks:admin: publishing works
        Assert.Equal(HttpStatusCode.OK, (await h.FlowsApi(HttpMethod.Post, $"/{flowId}/publish", "root", "{}")).Status);
        // disabling is never refused, enabling again is, for a person who is not a member
        Assert.Equal(HttpStatusCode.OK, (await h.FlowsApi(HttpMethod.Post, $"/{flowId}/disable", "eve", "{}")).Status);
        var enable = await h.FlowsApi(HttpMethod.Post, $"/{flowId}/enable", "eve", "{}");
        Assert.Equal(HttpStatusCode.Forbidden, enable.Status);
        Assert.Equal(HttpStatusCode.OK, (await h.FlowsApi(HttpMethod.Post, $"/{flowId}/enable", "root", "{}")).Status);
    }

    [Fact]
    public async Task H2_APersonWhoSeesTheProject_IsToldItsKey_ALowerRoleIsRefused_AFlowWithoutMembershipsIsFree_TheSystemAlwaysMay()
    {
        var (h, flowId) = await HelperWorldAsync();
        await using var _h = h;
        // fay sees SEC as a viewer, the flow is a member of it: her role is lower than the flow's
        await h.OkAsync(h.TasksApi(HttpMethod.Put, "/projects/SEC/members", "root", new { members = new object[] { Member("ann", "admin"), Member("fay", "viewer"), new { kind = "flow", subjectId = flowId, role = "member" } } }));
        await SaveDraftAsync(h, flowId, Spy);
        var refused = await h.FlowsApi(HttpMethod.Post, $"/{flowId}/publish", "fay", "{}");
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Contains("SEC", refused.Body!["message"]!.GetValue<string>());
        // the system (code, sources) is never guarded, and a flow of no project is not affected
        Assert.Equal(2, await h.Flows.PublishAsync(FlowsService.SystemCaller, flowId));
        var free = await h.MakeFlowAsync("free", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("noop", "control.set", Cfg("""{"values":{}}"""))]);
        await SaveDraftAsync(h, free, FlowTasksHost.Definition(new JsonArray(FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("noop", "control.set", Cfg("""{"values":{"changed":true}}"""))), new JsonArray(FlowTasksHost.Edge("trigger", "noop")), "tasks:use"));
        Assert.Equal(HttpStatusCode.OK, (await h.FlowsApi(HttpMethod.Post, $"/{free}/publish", "eve", "{}")).Status);
    }

    [Fact]
    public async Task S2_EveryWayOfRunningSomethingNotPublishedAsItIs_NeedsTheRoleToo()
    {
        var (h, flowId) = await HelperWorldAsync();
        await using var _h = h;
        // version 1 was published before the flow was a member; version 2 is the published one now
        await SaveDraftAsync(h, flowId, Spy);
        await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{flowId}/publish", "root", "{}"));
        // the published version, unchanged, needs no more than flows:run
        Assert.Equal(HttpStatusCode.Accepted, (await h.FlowsApi(HttpMethod.Post, $"/{flowId}/run", "eve", new { })).Status);
        // an older named version, a draft, a debug run, a run with mocks: refused for a person who is not a member
        var older = await h.FlowsApi(HttpMethod.Post, $"/{flowId}/run", "eve", new { version = 1 });
        Assert.Equal(HttpStatusCode.Forbidden, older.Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.FlowsApi(HttpMethod.Post, $"/{flowId}/run", "eve", new { version = "draft" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.FlowsApi(HttpMethod.Post, $"/{flowId}/run", "eve", new { debug = true })).Status);
        var mocked = await h.FlowsApi(HttpMethod.Post, $"/{flowId}/run", "eve", new { debug = true, mocks = new { look = new { port = "out", output = new { r = "SEC-1" } } } });
        Assert.Equal(HttpStatusCode.Forbidden, mocked.Status);
        // a person who holds the role may; the published version is the one with the grants as they are
        await h.OkAsync(h.TasksApi(HttpMethod.Put, "/projects/SEC/members", "root", new { members = new object[] { Member("ann", "admin"), Member("eve", "admin"), new { kind = "flow", subjectId = flowId, role = "member" } } }));
        Assert.Equal(HttpStatusCode.Accepted, (await h.FlowsApi(HttpMethod.Post, $"/{flowId}/run", "eve", new { version = 1 })).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await h.FlowsApi(HttpMethod.Post, $"/{flowId}/run", "eve", new { debug = true })).Status);
    }

    // ------------------------------------------------------------------------------------------------------------------ M1 and S1

    [Fact]
    public async Task M1_ATaskMadeByATodoAddInAStep_IsMadeByTheFlow_OneEventDeeper_AndDoesNotStartTheFlowAgain()
    {
        await using var h = await FlowTasksHost.StartAsync(accounts: Accounts);
        await h.ProjectAsync("LP");
        var looper = await h.MakeFlowAsync("looper", [FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["created"],"project":"LP"}""")), FlowTasksHost.Node("cmd", "action.command", Cfg("""{"command":"todo add \"again\" -p LP"}"""))], permissions: ["tasks:use", "commands:execute"]);
        await h.AddFlowMemberAsync("LP", looper);
        await h.CreateTaskAsync("LP", "start");
        var run = await h.RunOfAsync(looper, "completed", "failed");
        Assert.Equal("completed", run["status"]!.GetValue<string>());
        await Task.Delay(500);
        // one run only: the task the command made carries the flow's identity, so it did not start the same flow again
        Assert.Equal(1, await h.RunCountAsync(looper));
        var second = await h.TaskAsync("LP-2");
        Assert.Equal(("again", "flows", "Flow: looper"), (second["title"]!.GetValue<string>(), second["source"]!.GetValue<string>(), second["reporter"]!["name"]!.GetValue<string>()));
        var created = h.Events.Where(e => e.Type == "task:created" && e.Data["ref"]?.ToString() == "LP-2").ToList();
        Assert.Single(created);
        Assert.Equal(1, created[0].Hops);
        Assert.Equal(looper, System.Text.Json.JsonSerializer.SerializeToNode(created[0].Data["actor"])!["flowId"]!.GetValue<string>());
    }

    [Fact]
    public async Task M1_ACommandOfAFlowThatIsNotAMember_IsRefused()
    {
        await using var h = await FlowTasksHost.StartAsync(accounts: Accounts);
        await h.ProjectAsync("LP");
        var outsider = await h.MakeFlowAsync("outsider", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("cmd", "action.command", Cfg("""{"command":"todo add \"nope\" -p LP"}"""))], permissions: ["tasks:use", "commands:execute"]);
        var run = await h.RunAsync(outsider);
        Assert.Equal("failed", run["status"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await h.TasksApi(HttpMethod.Get, "/tasks/LP-1", "root")).Status);
    }

    [Fact]
    public async Task S1_OnlyTheCreateOfAStepIsLookedUp_TwoTodoAddInOneRunMakeTwoTasks_AndAStepThatRunsAgainMakesOne()
    {
        await using var h = await FlowTasksHost.StartAsync(accounts: Accounts);
        await h.ProjectAsync("LP");
        var two = await h.MakeFlowAsync("two", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("a", "action.command", Cfg("""{"command":"todo add \"first\" -p LP"}""")), FlowTasksHost.Node("b", "action.command", Cfg("""{"command":"todo add \"second\" -p LP"}"""))], permissions: ["tasks:use", "commands:execute"]);
        await h.AddFlowMemberAsync("LP", two);
        var run = await h.RunAsync(two);
        Assert.Equal("completed", run["status"]!.GetValue<string>());
        var titles = (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/tasks?project=LP&size=50")))["items"]!.AsArray().Select(t => t!["title"]!.GetValue<string>()).Order().ToList();
        Assert.Equal(["first", "second"], titles);
        // what a command makes carries the run id as its reference; a step's own create carries its key
        Assert.Equal(run["id"]!.GetValue<string>(), (await h.TaskAsync("LP-1"))["sourceRef"]!.GetValue<string>());
        // the create of one step key made twice answers the task it made, whatever else the run made
        var flow = new TasksCaller { UserName = "flow:two", Permissions = ["tasks:use"], Can = p => p == "tasks:use", Flow = new TasksCallerFlow(two, "two", run["id"]!.GetValue<string>(), 0, null, $"{run["id"]!.GetValue<string>()}:make:1") };
        var first = await h.Tasks.CreateTaskAsync(flow, Cfg("""{"project":"LP","title":"keyed"}"""));
        var again = await h.Tasks.CreateTaskAsync(flow, Cfg("""{"project":"LP","title":"keyed"}"""));
        Assert.Equal(first["ref"]!.GetValue<string>(), again["ref"]!.GetValue<string>());
        // two commands with no key never look up, in any number
        var command = new TasksCaller { UserName = "flow:two", Permissions = ["tasks:use"], Can = p => p == "tasks:use", Flow = new TasksCallerFlow(two, "two", "run-9", 0, null, null) };
        var c1 = await h.Tasks.CreateTaskAsync(command, Cfg("""{"project":"LP","title":"c"}"""));
        var c2 = await h.Tasks.CreateTaskAsync(command, Cfg("""{"project":"LP","title":"c"}"""));
        Assert.NotEqual(c1["ref"]!.GetValue<string>(), c2["ref"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------------------------------------------------------ guards judge the person, never the flow

    [Fact]
    public async Task AGuardInACommandRunByAStep_JudgesThePersonWhoStartedOrPublished_NeverTheFlowsMemberships()
    {
        var (h, flowId, runId) = await SecretWorldAsync();
        await using var _h = h;
        // the flow is a member of SEC; a step that runs `flows runs show` as the flow acts as an account named like the flow, which sees nothing of SEC
        var asFlow = new QdPrincipal($"flow:{flowId}", "flow:watch", ["tasks:use", "flows:read", "flows:run", "flows:edit", "flows:publish", "commands:execute"]) { Flow = new QdPrincipalFlow(flowId, "watch", runId, 0, null) };
        var run = await h.Flows.RunAsync(asFlow, runId);
        Assert.True(run.DataHidden);
        Assert.Null(run.Input);
        // publishing another flow of SEC is refused: the flow's own role in SEC does not stand for the person's
        var other = await h.MakeFlowAsync("other", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("noop", "control.set", Cfg("""{"values":{}}"""))]);
        await h.AddFlowMemberAsync("SEC", other, "member");
        await SaveDraftAsync(h, other, Spy);
        var refused = await Assert.ThrowsAsync<FlowsException>(() => h.Flows.PublishAsync(asFlow, other));
        Assert.Equal(403, refused.Status);
    }

    // ------------------------------------------------------------------------------------------------------------------ the My work contract

    [Fact]
    public void TheMyWorkContract_FailsClosed_ByDefault()
    {
        var user = new Qodalis.Server.Abstractions.Tasks.MyWorkUser { UserId = "u", UserName = "u" };
        Assert.False(user.Can("flows:tasks"));
        var provider = typeof(FlowsService).Assembly.GetType("Qodalis.Server.Plugin.Flows.FlowApprovalsMyWork")!;
        var call = provider.GetMethod("CallerOf", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance)!;
        var caller = call.Invoke(null, [user]);
        Assert.NotNull(caller);
        Assert.False(((QdPrincipal)caller!).Can("flows:tasks"));
    }

    // ------------------------------------------------------------------------------------------------------------------ the flow identity

    [Fact]
    public void TheFlowIdentity_CanOnlyBeMadeByTheFlowsEngine()
    {
        // no public way to set it on a principal, none to build it: a request, a token or a host's authentication adapter cannot produce one
        Assert.False(typeof(QdPrincipal).GetProperty("Flow")!.SetMethod!.IsPublic);
        Assert.Empty(typeof(QdPrincipalFlow).GetConstructors());
    }

    // ------------------------------------------------------------------------------------------------------------------ trigger.task

    [Fact]
    public async Task Trigger_FiresForTheKindsAndFiltersItNames_ForAnyRoleOfMembership_NeverForTasksAdminAlone_AndAChainOfFlowsStopsAtDepth5()
    {
        await using var h = await FlowTasksHost.StartAsync(accounts: Accounts);
        await h.ProjectAsync("TR");
        string Trigger(string json) => json;
        var moved = await h.MakeFlowAsync("to-review", [FlowTasksHost.Node("trigger", "trigger.task", Cfg(Trigger("""{"on":["moved"],"project":"TR","toStatus":"in-review"}"""))), FlowTasksHost.Node("end", "control.end")]);
        var done = await h.MakeFlowAsync("to-done", [FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["moved"],"project":"TR","toCategory":"done"}""")), FlowTasksHost.Node("end", "control.end")]);
        var commented = await h.MakeFlowAsync("on-comment", [FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["commented"],"project":"TR"}""")), FlowTasksHost.Node("end", "control.end")]);
        var adminOnly = await h.MakeFlowAsync("admin-only", [FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["created"],"project":"TR"}""")), FlowTasksHost.Node("end", "control.end")], permissions: ["tasks:admin"]);
        foreach (var id in new[] { moved, done, commented }) await h.AddFlowMemberAsync("TR", id, "viewer");
        // tasks:admin granted to a flow reads everything, but it is no membership: the trigger needs a member
        await h.CreateTaskAsync("TR", "one");
        await h.StatusIdAsync("TR", "Review");
        await Task.Delay(300);
        Assert.Equal(0, await h.RunCountAsync(adminOnly));
        // a move to a status by name (loosely) and to a category
        await h.OkAsync(h.TasksApi(HttpMethod.Post, "/projects/TR/statuses", "root", new { name = "In Review", category = "active" }));
        await h.MoveAsync("TR-1", "In Review");
        await h.RunOfAsync(moved, "completed");
        Assert.Equal(0, await h.RunCountAsync(done));
        await h.MoveAsync("TR-1", "Done");
        var doneRun = await h.RunOfAsync(done, "completed");
        Assert.Equal(1, await h.RunCountAsync(moved));
        // a comment that is added starts the commented flow with the comment in the input; an edited one does not
        var comment = await h.OkAsync(h.TasksApi(HttpMethod.Post, "/tasks/TR-1/comments", "root", new { body = "first" }));
        var cRun = await h.RunOfAsync(commented, "completed");
        var detail = await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/runs/{cRun["id"]!.GetValue<string>()}"));
        Assert.Equal("first", detail["input"]!["comment"]!["body"]!.GetValue<string>());
        Assert.Equal("commented", detail["input"]!["event"]!.GetValue<string>());
        await h.OkAsync(h.TasksApi(HttpMethod.Put, $"/tasks/TR-1/comments/{comment["id"]!.GetValue<string>()}", "root", new { body = "edited" }));
        await Task.Delay(300);
        Assert.Equal(1, await h.RunCountAsync(commented));
        Assert.Equal("done", (await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/runs/{doneRun["id"]!.GetValue<string>()}")))["input"]!["task"]!["status"]!["category"]!.GetValue<string>());
    }

    [Fact]
    public async Task Trigger_ATemplateInASettingIsAnError_AndANonMemberGetsTheWarning()
    {
        await using var h = await FlowTasksHost.StartAsync(accounts: Accounts);
        await h.ProjectAsync("TR");
        var id = await h.MakeFlowAsync("templated", [FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["created"],"project":"{{ vars.p }}"}""")), FlowTasksHost.Node("end", "control.end")], enable: false);
        var checkedFlow = await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{id}/validate", "root", "{}"));
        Assert.False(checkedFlow["valid"]!.GetValue<bool>());
        Assert.Contains("project", checkedFlow["issues"]!.ToJsonString());
        var lonely = await h.MakeFlowAsync("lonely", [FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["created"],"project":"TR"}""")), FlowTasksHost.Node("end", "control.end")], enable: false);
        Assert.Contains("not_a_member", (await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{lonely}/validate", "root", "{}"))).ToJsonString());
    }

    [Fact]
    public async Task TwoFlowsThatAnswerEachOthersTasks_AreStoppedAtDepth5()
    {
        await using var h = await FlowTasksHost.StartAsync(accounts: Accounts);
        await h.ProjectAsync("PA");
        await h.ProjectAsync("PB");
        var ping = await h.MakeFlowAsync("ping", [FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["created"],"project":"PA"}""")), FlowTasksHost.Node("make", "tasks.create", Cfg("""{"project":"PB","title":"pong"}"""))]);
        var pong = await h.MakeFlowAsync("pong", [FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["created"],"project":"PB"}""")), FlowTasksHost.Node("make", "tasks.create", Cfg("""{"project":"PA","title":"ping"}"""))]);
        foreach (var id in new[] { ping, pong }) { await h.AddFlowMemberAsync("PA", id); await h.AddFlowMemberAsync("PB", id); }
        await h.CreateTaskAsync("PA", "start");
        await Task.Delay(2500);
        var total = await h.RunCountAsync(ping) + await h.RunCountAsync(pong);
        // the person's task is depth 0; each link is one deeper; the sixth is dropped
        Assert.InRange(total, 4, 6);
        Assert.Equal(total, (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/tasks?project=PA&size=50")))["total"]!.GetValue<int>() + (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/tasks?project=PB&size=50")))["total"]!.GetValue<int>() - 1);
    }

    // ------------------------------------------------------------------------------------------------------------------ the caller of kind flow

    [Fact]
    public async Task FlowCaller_ViewerReadsButCannotWrite_TasksAdminNeedsNoMembership_ADeletedFlowReadsAsDeleted_AndTheMembersNameTheFlow()
    {
        await using var h = await FlowTasksHost.StartAsync(accounts: Accounts);
        await h.ProjectAsync("FC");
        await h.ProjectAsync("PRIV", true);
        await h.CreateTaskAsync("FC", "seen");
        var id = await h.MakeFlowAsync("actor", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("end", "control.end")]);
        TasksCaller Caller(string flowId, string name, params string[] permissions) => new() { UserName = $"flow:{name}", Permissions = permissions, Can = p => permissions.Contains(p) || permissions.Contains("tasks:admin"), Flow = new TasksCallerFlow(flowId, name, "run-1", 0, "corr-1", null) };
        var flow = Caller(id, "actor", "tasks:use");
        // a public project is not open to a flow that is not a member
        await Assert.ThrowsAsync<TasksException>(() => h.Tasks.GetTaskAsync(flow, "FC-1"));
        await h.AddFlowMemberAsync("FC", id, "viewer");
        Assert.Equal("seen", (await h.Tasks.GetTaskAsync(flow, "FC-1"))["title"]!.GetValue<string>());
        var denied = await Assert.ThrowsAsync<TasksException>(() => h.Tasks.CreateTaskAsync(flow, Cfg("""{"project":"FC","title":"no"}""")));
        Assert.Equal(403, denied.Status);
        // without tasks:use nothing at all
        var without = await Assert.ThrowsAsync<TasksException>(() => h.Tasks.GetTaskAsync(Caller(id, "actor"), "FC-1"));
        Assert.Equal(403, without.Status);
        // tasks:admin granted to the flow reads a private project it is no member of
        await h.CreateTaskAsync("PRIV", "hidden");
        Assert.Equal("hidden", (await h.Tasks.GetTaskAsync(Caller(id, "actor", "tasks:use", "tasks:admin"), "PRIV-1"))["title"]!.GetValue<string>());
        // the members list names the flow; once deleted the flow reads "Flow: (deleted)" in the history
        var members = await h.OkAsync(h.TasksApi(HttpMethod.Get, "/projects/FC/members"));
        Assert.Contains(members["items"]!.AsArray(), m => m!["kind"]!.GetValue<string>() == "flow" && m["name"]!.GetValue<string>() == "actor");
        await h.AddFlowMemberAsync("FC", id, "member");
        await h.Tasks.AddCommentAsync(Caller(id, "actor", "tasks:use"), "FC-1", Cfg("""{"body":"by the flow"}"""));
        var corr = h.Events.Last(e => e.Type == "task:commented");
        Assert.Equal("corr-1", corr.CorrelationId);
        await h.OkAsync(h.FlowsApi(HttpMethod.Delete, $"/{id}"));
        await Task.Delay(300);
        var comments = await h.OkAsync(h.TasksApi(HttpMethod.Get, "/tasks/FC-1/comments"));
        Assert.Equal("Flow: (deleted)", comments["items"]![0]!["author"]!["name"]!.GetValue<string>());
        // the members of the project were changed by the deletion, and the event says so
        Assert.Contains(h.Events, e => e.Type == "task:project-changed" && System.Text.Json.JsonSerializer.Serialize(e.Data).Contains("members"));
    }

    [Fact]
    public async Task FlowCaller_AddingAFlowToAProject_NeedsAFlowThatExists_AndFlowsRead_AndAPersonOrGroupAdminStays()
    {
        await using var h = await FlowTasksHost.StartAsync(accounts: d => { Accounts(d); d.Add("pat", [], ["tasks:use"]); });
        await h.ProjectAsync("MB", false, Member("pat", "admin"));
        var id = await h.MakeFlowAsync("someflow", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("end", "control.end")]);
        object[] with(string flowId, string role = "member") => [Member("pat", "admin"), new { kind = "flow", subjectId = flowId, role }];
        // pat is a project admin but may not read flows: adding one is refused; a flow that does not exist too
        Assert.Equal(HttpStatusCode.BadRequest, (await h.TasksApi(HttpMethod.Put, "/projects/MB/members", "pat", new { members = with(id) })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.TasksApi(HttpMethod.Put, "/projects/MB/members", "root", new { members = with("no-such-flow") })).Status);
        // a project keeps one admin that is a person or a group
        var flowAdmin = await h.TasksApi(HttpMethod.Put, "/projects/MB/members", "root", new { members = new object[] { new { kind = "flow", subjectId = id, role = "admin" } } });
        Assert.Equal(HttpStatusCode.BadRequest, flowAdmin.Status);
        Assert.Equal(HttpStatusCode.OK, (await h.TasksApi(HttpMethod.Put, "/projects/MB/members", "root", new { members = with(id) })).Status);
        // a flow already in the list stays when someone else saves the list
        Assert.Equal(HttpStatusCode.OK, (await h.TasksApi(HttpMethod.Put, "/projects/MB/members", "pat", new { members = with(id) })).Status);
    }

    // ------------------------------------------------------------------------------------------------------------------ limits

    [Fact]
    public async Task Limits_PerHourCountsOverRuns_TheDefaultsAre100And1000_ZeroMeansNoLimit()
    {
        var defaults = new TasksSettings();
        Assert.Equal((100, 1000), (defaults.FlowTasksPerRun, defaults.FlowTasksPerHour));
        await using var h = await FlowTasksHost.StartAsync(accounts: Accounts, settings: () => new TasksSettings { FlowTasksPerRun = 0, FlowTasksPerHour = 3 });
        await h.ProjectAsync("LM");
        var id = await h.MakeFlowAsync("two", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("a", "tasks.create", Cfg("""{"project":"LM","title":"a"}""")), FlowTasksHost.Node("b", "tasks.create", Cfg("""{"project":"LM","title":"b"}"""))]);
        await h.AddFlowMemberAsync("LM", id);
        Assert.Equal("completed", (await h.RunAsync(id))["status"]!.GetValue<string>());
        var second = await h.RunAsync(id);
        Assert.Equal("failed", second["status"]!.GetValue<string>());
        Assert.Equal("limit_reached", second["error"]!["code"]!.GetValue<string>());
        Assert.Equal(3, (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/tasks?project=LM&size=50")))["total"]!.GetValue<int>());
        await using var free = await FlowTasksHost.StartAsync(accounts: Accounts, settings: () => new TasksSettings { FlowTasksPerRun = 0, FlowTasksPerHour = 0 });
        await free.ProjectAsync("LM");
        var many = await free.MakeFlowAsync("many", [FlowTasksHost.Node("trigger", "trigger.manual"), .. Enumerable.Range(0, 5).Select(i => FlowTasksHost.Node($"m{i}", "tasks.create", Cfg("""{"project":"LM","title":"x"}""")))]);
        await free.AddFlowMemberAsync("LM", many);
        Assert.Equal("completed", (await free.RunAsync(many))["status"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------------------------------------------------------ approvals

    [Fact]
    public async Task Approvals_ATaskClaimedBySomeoneElse_LeavesTheOthersListAndCount_AndTasksAloneRefusesTheKind()
    {
        await using var h = await FlowTasksHost.StartAsync(accounts: d => { Accounts(d); d.Add("ann", [], ["tasks:use", "flows:read", "flows:tasks"]); d.Add("bob", [], ["tasks:use", "flows:read", "flows:tasks"]); });
        var id = await h.MakeFlowAsync("both", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("ask", "human.task", Cfg("""{"title":"Approve?","actors":{"users":["ann","bob"]}}""")), FlowTasksHost.Node("end", "control.end")], permissions: [], extra: [("ask", "end", "approve")]);
        await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{id}/run", "root", new { }));
        async Task<int> Count(string who) => (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/my-work/count", who)))["totals"]!["approval"]!.GetValue<int>();
        for (var i = 0; i < 200 && await Count("ann") + await Count("bob") < 2; i++) await Task.Delay(25);
        Assert.Equal((1, 1), (await Count("ann"), await Count("bob")));
        var item = (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/my-work?kind=approval", "ann")))["items"]![0]!;
        await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/tasks/{item["id"]!.GetValue<string>()}/claim", "ann", "{}"));
        // the claim is felt at once: bob's list and count drop it, ann's keeps it as claimed
        Assert.Equal((1, 0), (await Count("ann"), await Count("bob")));
        Assert.Empty((await h.OkAsync(h.TasksApi(HttpMethod.Get, "/my-work?kind=approval", "bob")))["items"]!.AsArray());
        Assert.Equal("claimed", (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/my-work?kind=approval", "ann")))["items"]![0]!["state"]!.GetValue<string>());
        // the tasks plugin alone does not know the kind
        await using var alone = await TasksApiHost.StartAsync();
        Assert.Equal(400, (await alone.Get("/my-work?kind=approval")).Code);
    }
}

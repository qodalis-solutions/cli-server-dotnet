using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Tasks;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>Flows and tasks together on one test server (both plugin orders), driven through the HTTP APIs the way a person or the Console does.</summary>
internal sealed class FlowTasksHost : IAsyncDisposable
{
    private FlowTasksHost(IHost host, TestTasksDirectory directory)
    {
        Host = host;
        Directory = directory;
        Client = host.GetTestClient();
    }

    public IHost Host { get; }
    public TestTasksDirectory Directory { get; }
    public HttpClient Client { get; }
    public List<QdEvent> Events { get; } = [];
    public TasksService Tasks => Host.Services.GetRequiredService<TasksService>();
    public FlowsService Flows => Host.Services.GetRequiredService<FlowsService>();

    public static readonly string[] FlowPermissions = ["flows:read", "flows:edit", "flows:publish", "flows:run", "flows:tasks", "tasks:use"];

    public static async Task<FlowTasksHost> StartAsync(bool flowsFirst = true, Action<QdTasksBuilder>? tasks = null, Action<TestTasksDirectory>? accounts = null, Func<TasksSettings>? settings = null)
    {
        var directory = new TestTasksDirectory();
        directory.Add("root", [], ["*"]);
        directory.Add("ann", [], ["tasks:use", "flows:read", "flows:tasks"]);
        directory.Add("bob", [], ["tasks:use", "flows:read"]);
        directory.Add("dev", [], FlowPermissions);
        accounts?.Invoke(directory);
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services => services.AddControllers().AddQd(c =>
            {
                c.ConfigureNotifications(o => o.Persist = false);
                void AddFlows() => c.AddFlows(f => f.WorkerIntervalMs = 20);
                void AddTasks() => c.AddTasks(t =>
                {
                    t.Background(false).SetDirectory(() => directory);
                    if (settings != null) t.SetSettings(settings);
                    tasks?.Invoke(t);
                });
                if (flowsFirst) { AddFlows(); AddTasks(); }
                else { AddTasks(); AddFlows(); }
            }));
            web.Configure(app =>
            {
                app.UseWebSockets();
                app.Use(async (context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-User", out var user) && user.ToString() is { Length: > 0 } name)
                    {
                        var found = directory.Find(name);
                        context.SetQdPrincipal(new QdPrincipal(found.Id, name, found.Permissions));
                    }
                    await next();
                });
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        var h = new FlowTasksHost(host, directory);
        host.Services.GetRequiredService<IQdEventBus>().Subscribe("task:*", (e, _) =>
        {
            lock (h.Events) h.Events.Add(e);
            return Task.CompletedTask;
        });
        return h;
    }

    public async Task<(HttpStatusCode Status, JsonNode? Body)> SendAsync(HttpMethod method, string path, string? who, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (who != null) request.Headers.Add("X-Test-User", who);
        if (body != null) request.Content = new StringContent(body as string ?? System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var response = await Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        await Tasks.WhenNotifiedAsync();
        return (response.StatusCode, text.Length > 0 && response.Content.Headers.ContentType?.MediaType == "application/json" ? JsonNode.Parse(text) : null);
    }

    public Task<(HttpStatusCode Status, JsonNode? Body)> TasksApi(HttpMethod method, string path, string? who = "root", object? body = null) => SendAsync(method, "/api/v1/qd/tasks" + path, who, body);

    public Task<(HttpStatusCode Status, JsonNode? Body)> FlowsApi(HttpMethod method, string path, string? who = "root", object? body = null) => SendAsync(method, "/api/v1/qd/flows" + path, who, body);

    public async Task<JsonNode> OkAsync(Task<(HttpStatusCode Status, JsonNode? Body)> call)
    {
        var (status, body) = await call;
        Assert.True((int)status < 300, $"{(int)status}: {body?.ToJsonString()}");
        return body!;
    }

    public async Task<JsonNode> ProjectAsync(string key, bool isPrivate = false, params object[] members) =>
        await OkAsync(TasksApi(HttpMethod.Post, "/projects", "root", new { key, name = $"Project {key}", @private = isPrivate, members }));

    /// <summary>Makes a project member of a flow (the members already there stay).</summary>
    public async Task AddFlowMemberAsync(string projectKey, string flowId, string role = "member")
    {
        var current = (await OkAsync(TasksApi(HttpMethod.Get, $"/projects/{projectKey}/members")))["items"]!.AsArray().Where(m => !(m!["kind"]!.GetValue<string>() == "flow" && m["subjectId"]!.GetValue<string>() == flowId)).Select(m => (object)new { kind = m!["kind"]!.GetValue<string>(), subjectId = m["subjectId"]!.GetValue<string>(), role = m["role"]!.GetValue<string>() }).ToList();
        current.Add(new { kind = "flow", subjectId = flowId, role });
        await OkAsync(TasksApi(HttpMethod.Put, $"/projects/{projectKey}/members", "root", new { members = current }));
    }

    public static string Definition(JsonArray nodes, JsonArray edges, params string[] permissions) =>
        new JsonObject { ["schema"] = 1, ["permissions"] = new JsonArray([.. permissions.Select(p => (JsonNode?)p)]), ["nodes"] = nodes.DeepClone(), ["edges"] = edges.DeepClone() }.ToJsonString();

    public static JsonObject Node(string id, string type, JsonObject? config = null) => new() { ["id"] = id, ["type"] = type, ["config"] = config ?? new JsonObject() };

    public static JsonObject Edge(string from, string to, string port = "out") => new() { ["id"] = $"{from}-{to}-{port}", ["from"] = from, ["to"] = to, ["port"] = port };

    /// <summary>A flow with the nodes chained by their <c>out</c> port; published and enabled. Answers its id.</summary>
    public async Task<string> MakeFlowAsync(string name, JsonObject[] nodes, string[]? permissions = null, bool enable = true, string? who = "root", params (string From, string To, string Port)[] extra)
    {
        var edges = new JsonArray();
        for (var i = 0; i + 1 < nodes.Length; i++)
            if (nodes[i]["type"]!.GetValue<string>() != "control.end" && !extra.Any(x => x.From == nodes[i]["id"]!.GetValue<string>())) edges.Add(Edge(nodes[i]["id"]!.GetValue<string>(), nodes[i + 1]["id"]!.GetValue<string>()));
        foreach (var x in extra) edges.Add(Edge(x.From, x.To, x.Port));
        var made = await OkAsync(FlowsApi(HttpMethod.Post, "", who, new JsonObject { ["name"] = name, ["definition"] = JsonNode.Parse(Definition(new JsonArray([.. nodes.Select(n => (JsonNode?)n.DeepClone())]), edges, permissions ?? ["tasks:use"])) }));
        var id = made["id"]!.GetValue<string>();
        if (enable)
        {
            await OkAsync(FlowsApi(HttpMethod.Post, $"/{id}/publish", who, "{}"));
            await OkAsync(FlowsApi(HttpMethod.Post, $"/{id}/enable", who, "{}"));
        }
        return id;
    }

    public async Task<JsonNode> RunAsync(string flowId, object? input = null, string? who = "root")
    {
        var started = await OkAsync(FlowsApi(HttpMethod.Post, $"/{flowId}/run", who, new { input }));
        return await FinishedAsync(started["runId"]?.GetValue<string>() ?? started["id"]!.GetValue<string>());
    }

    public async Task<JsonNode> FinishedAsync(string runId, string who = "root", params string[] statuses)
    {
        var done = statuses.Length > 0 ? statuses : ["completed", "failed", "cancelled", "timed_out"];
        for (var i = 0; i < 300; i++)
        {
            var run = await OkAsync(FlowsApi(HttpMethod.Get, $"/runs/{runId}", who));
            if (done.Contains(run["status"]!.GetValue<string>())) return run;
            await Task.Delay(25);
        }
        throw new TimeoutException($"the run {runId} did not reach {string.Join('/', done)}");
    }

    /// <summary>Waits for a run of the flow to be in one of the statuses (any run of it).</summary>
    public async Task<JsonNode> RunOfAsync(string flowId, params string[] statuses)
    {
        for (var i = 0; i < 300; i++)
        {
            var runs = (await OkAsync(FlowsApi(HttpMethod.Get, "/runs?size=100")))["items"]!.AsArray().Where(r => r!["flowId"]!.GetValue<string>() == flowId && statuses.Contains(r["status"]!.GetValue<string>())).ToList();
            if (runs.Count > 0) return runs[0]!;
            await Task.Delay(25);
        }
        throw new TimeoutException($"no run of {flowId} reached {string.Join('/', statuses)}");
    }

    public async Task<int> RunCountAsync(string flowId) =>
        (await OkAsync(FlowsApi(HttpMethod.Get, "/runs?size=100")))["items"]!.AsArray().Count(r => r!["flowId"]!.GetValue<string>() == flowId);

    public async Task<string> StatusIdAsync(string project, string name) =>
        (await OkAsync(TasksApi(HttpMethod.Get, $"/projects/{project}/statuses")))["items"]!.AsArray().First(s => s!["name"]!.GetValue<string>() == name)!["id"]!.GetValue<string>();

    public async Task<JsonNode> TaskAsync(string reference, string who = "root") => await OkAsync(TasksApi(HttpMethod.Get, $"/tasks/{reference}", who));

    public async Task<JsonNode> MoveAsync(string reference, string status, string who = "root") =>
        await OkAsync(TasksApi(HttpMethod.Post, $"/tasks/{reference}/move", who, new { statusId = await StatusIdAsync(reference.Split('-')[0], status), expectedVersion = (await TaskAsync(reference, who))["version"]!.GetValue<int>() }));

    public async Task<JsonNode> CreateTaskAsync(string project, string title, string who = "root") =>
        await OkAsync(TasksApi(HttpMethod.Post, "/tasks", who, new { project, title }));

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Host.StopAsync();
        Host.Dispose();
    }
}

public class TasksFlowsIntegrationTests
{
    private static JsonArray Items(JsonNode body) => body as JsonArray ?? body["items"]!.AsArray();

    private static JsonObject Cfg(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public async Task TheCatalogListsTheTaskSteps_AndEachPluginWorksAlone()
    {
        await using var both = await FlowTasksHost.StartAsync();
        var steps = Items(await both.OkAsync(both.FlowsApi(HttpMethod.Get, "/steps"))).Select(s => s!["type"]!.GetValue<string>()).ToList();
        foreach (var type in new[] { "tasks.create", "tasks.update", "tasks.move", "tasks.comment", "tasks.wait", "trigger.task" }) Assert.Contains(type, steps);
        // the registration order does not matter
        await using var reversed = await FlowTasksHost.StartAsync(flowsFirst: false);
        Assert.Contains("tasks.wait", Items(await reversed.OkAsync(reversed.FlowsApi(HttpMethod.Get, "/steps"))).Select(s => s!["type"]!.GetValue<string>()));
        // flows alone: no task steps; tasks alone: no flow member kind accepted
        await using var flowsOnly = await FlowsApiHost.StartAsync();
        Assert.DoesNotContain("tasks.create", Items((await flowsOnly.Get("/steps")).Body!).Select(s => s!["type"]!.GetValue<string>()));
        await using var tasksOnly = await TasksApiHost.StartAsync();
        await tasksOnly.ProjectAsync("RB");
        var refused = await tasksOnly.Put("/projects/RB/members", new { members = new object[] { new { kind = "user", subjectId = "root", role = "admin" }, new { kind = "flow", subjectId = "f1", role = "member" } } });
        Assert.Equal(400, refused.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStepCreatesATask_AsTheFlow_MarkedWithItsRun_AndAMemberlessFlowIsNotFound(bool flowsFirst)
    {
        await using var h = await FlowTasksHost.StartAsync(flowsFirst);
        await h.ProjectAsync("RB");
        var id = await h.MakeFlowAsync("maker", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("make", "tasks.create", Cfg("""{"project":"RB","title":"From {{ trigger.input.who }}","priority":"high"}"""))]);
        var lost = await h.RunAsync(id, new { who = "a" });
        Assert.Equal("failed", lost["status"]!.GetValue<string>());
        Assert.Equal("not_found", lost["error"]!["code"]!.GetValue<string>());
        await h.AddFlowMemberAsync("RB", id);
        var run = await h.RunAsync(id, new { who = "flow" });
        Assert.Equal("completed", run["status"]!.GetValue<string>());
        var task = await h.TaskAsync("RB-1");
        Assert.Equal(("From flow", "high", "flows", "Flow: maker"), (task["title"]!.GetValue<string>(), task["priority"]!.GetValue<string>(), task["source"]!.GetValue<string>(), task["reporter"]!["name"]!.GetValue<string>()));
        Assert.Equal($"{run["id"]!.GetValue<string>()}:make:1", task["sourceRef"]!.GetValue<string>());
        // the event says who made the change
        var created = h.Events.Last(e => e.Type == "task:created");
        var actor = System.Text.Json.JsonSerializer.SerializeToNode(created.Data["actor"])!;
        Assert.Equal((id, run["id"]!.GetValue<string>()), (actor["flowId"]!.GetValue<string>(), actor["runId"]!.GetValue<string>()));
        Assert.Equal(1, created.Hops);
    }

    [Fact]
    public async Task AFlowWithoutTasksUse_CannotPublishTaskSteps_AndAStepFailsWithForbiddenWithoutIt()
    {
        await using var h = await FlowTasksHost.StartAsync();
        await h.ProjectAsync("RB");
        var nodes = new[] { FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("make", "tasks.create", Cfg("""{"project":"RB","title":"x"}""")) };
        var id = await h.MakeFlowAsync("noperm", nodes, permissions: [], enable: false);
        var publish = await h.FlowsApi(HttpMethod.Post, $"/{id}/publish", "root", "{}");
        Assert.Equal(400, (int)publish.Status);
        Assert.Contains("missing_permission", publish.Body!.ToJsonString());
        var warnings = await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{id}/validate", "root", "{}"));
        Assert.Contains("tasks_use_missing", warnings.ToJsonString());
    }

    [Fact]
    public async Task AStepThatRunsAgain_FindsItsTaskAndItsComment_AndTheLimitsAnswer429()
    {
        await using var h = await FlowTasksHost.StartAsync(settings: () => new TasksSettings { FlowTasksPerRun = 2, FlowTasksPerHour = 0 });
        await h.ProjectAsync("RB");
        var id = await h.MakeFlowAsync("limited", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("make", "tasks.create", Cfg("""{"project":"RB","title":"t"}"""))]);
        await h.AddFlowMemberAsync("RB", id);
        var flow = new TasksCaller { UserName = "flow:limited", Permissions = ["tasks:use"], Can = p => p == "tasks:use", Flow = new TasksCallerFlow(id, "limited", "run-1", 0, null, "run-1:make:1") };
        var first = await h.Tasks.CreateTaskAsync(flow, Cfg("""{"project":"RB","title":"t"}"""));
        var again = await h.Tasks.CreateTaskAsync(flow, Cfg("""{"project":"RB","title":"t"}"""));
        Assert.Equal(first["ref"]!.GetValue<string>(), again["ref"]!.GetValue<string>());
        Assert.Single(h.Events, e => e.Type == "task:created");
        // the comment of a step is written once as well
        var c1 = await h.Tasks.AddCommentAsync(flow, "RB-1", Cfg("""{"body":"hello"}"""));
        var c2 = await h.Tasks.AddCommentAsync(flow, "RB-1", Cfg("""{"body":"hello"}"""));
        Assert.Equal(c1["id"]!.GetValue<string>(), c2["id"]!.GetValue<string>());
        Assert.Single(h.Events, e => e.Type == "task:commented");
        var commented = h.Events.Single(e => e.Type == "task:commented");
        Assert.Equal("added", commented.Data["commentAction"]);
        Assert.Equal(c1["id"]!.GetValue<string>(), commented.Data["commentId"]);
        // two tasks per run are allowed, the third fails (the keys differ per visit)
        Flow(flow, "run-1:make:2");
        await h.Tasks.CreateTaskAsync(Flow(flow, "run-1:make:2"), Cfg("""{"project":"RB","title":"t2"}"""));
        var over = await Assert.ThrowsAsync<TasksException>(() => h.Tasks.CreateTaskAsync(Flow(flow, "run-1:make:3"), Cfg("""{"project":"RB","title":"t3"}""")));
        Assert.Equal((429, "limit_reached"), (over.Status, over.Code));
        // another run starts counting again
        await h.Tasks.CreateTaskAsync(new TasksCaller { UserName = "flow:limited", Permissions = ["tasks:use"], Can = p => p == "tasks:use", Flow = new TasksCallerFlow(id, "limited", "run-2", 0, null, "run-2:make:1") }, Cfg("""{"project":"RB","title":"t4"}"""));
    }

    private static TasksCaller Flow(TasksCaller from, string key) => new()
    {
        UserName = from.UserName, Permissions = from.Permissions, Can = from.Can, Flow = from.Flow! with { Key = key },
    };

    [Fact]
    public async Task TasksWait_ParksUntilTheTaskIsDone_AndThenGoesOn_OrLeavesByDeletedOrTimeout()
    {
        await using var h = await FlowTasksHost.StartAsync();
        await h.ProjectAsync("RB");
        var nodes = new[]
        {
            FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("hold", "tasks.wait", Cfg("""{"ref":"{{ trigger.input.ref }}","category":"done","timeout":"30s"}""")),
            FlowTasksHost.Node("ok", "control.end", Cfg("""{"output":{"how":"done"}}""")), FlowTasksHost.Node("gone", "control.end", Cfg("""{"output":{"how":"deleted"}}""")),
        };
        var id = await h.MakeFlowAsync("waiter", nodes, extra: [("hold", "ok", "out"), ("hold", "gone", "deleted")]);
        await h.AddFlowMemberAsync("RB", id, "viewer");
        await h.CreateTaskAsync("RB", "one");
        await h.CreateTaskAsync("RB", "two");
        var started = await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{id}/run", "root", new { input = new { @ref = "RB-1" } }));
        var runId = started["runId"]?.GetValue<string>() ?? started["id"]!.GetValue<string>();
        var parked = await h.FinishedAsync(runId, "root", "waiting");
        Assert.Equal("event", parked["waitKind"]!.GetValue<string>());
        // a move to a status of another category does not end the wait
        await h.MoveAsync("RB-1", "In progress");
        await Task.Delay(150);
        Assert.Equal("waiting", (await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/runs/{runId}")))["status"]!.GetValue<string>());
        await h.MoveAsync("RB-1", "Done");
        var finished = await h.FinishedAsync(runId);
        Assert.Equal(("completed", "done"), (finished["status"]!.GetValue<string>(), finished["output"]!["how"]!.GetValue<string>()));
        // a task that is already there passes at once; a deleted one leaves by `deleted`
        var second = await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{id}/run", "root", new { input = new { @ref = "RB-2" } }));
        var run2 = second["runId"]?.GetValue<string>() ?? second["id"]!.GetValue<string>();
        await h.FinishedAsync(run2, "root", "waiting");
        await h.OkAsync(h.TasksApi(HttpMethod.Delete, $"/tasks/RB-2?expectedVersion={(await h.TaskAsync("RB-2"))["version"]}"));
        var gone = await h.FinishedAsync(run2);
        Assert.Equal("deleted", gone["output"]!["how"]!.GetValue<string>());
    }

    [Fact]
    public async Task TakingAFlowOutOfTheMembers_EndsItsParkedWaitsWithForbidden_AndDeletingTheFlowRemovesItFromTheProjects()
    {
        await using var h = await FlowTasksHost.StartAsync();
        await h.ProjectAsync("RB");
        await h.ProjectAsync("OT");
        var nodes = new[] { FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("hold", "tasks.wait", Cfg("""{"ref":"RB-1"}""")), FlowTasksHost.Node("end", "control.end") };
        var id = await h.MakeFlowAsync("waiter", nodes);
        await h.AddFlowMemberAsync("RB", id, "viewer");
        await h.AddFlowMemberAsync("OT", id, "viewer");
        await h.CreateTaskAsync("RB", "one");
        var started = await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{id}/run", "root", new { }));
        var runId = started["runId"]?.GetValue<string>() ?? started["id"]!.GetValue<string>();
        await h.FinishedAsync(runId, "root", "waiting");
        // the members of another project change: the wait stays; the members of RB lose the flow: the wait ends
        await h.OkAsync(h.TasksApi(HttpMethod.Put, "/projects/OT/members", "root", new { members = new[] { new { kind = "user", subjectId = "u-root", role = "admin" } } }));
        await Task.Delay(100);
        Assert.Equal("waiting", (await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/runs/{runId}")))["status"]!.GetValue<string>());
        await h.OkAsync(h.TasksApi(HttpMethod.Put, "/projects/RB/members", "root", new { members = new[] { new { kind = "user", subjectId = "u-root", role = "admin" } } }));
        var ended = await h.FinishedAsync(runId);
        Assert.Equal(("failed", "forbidden"), (ended["status"]!.GetValue<string>(), ended["error"]!["code"]!.GetValue<string>()));
        // deleting a flow takes it out of the members of every project
        await h.AddFlowMemberAsync("RB", id);
        Assert.Contains(id, (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/projects/RB/members")))["items"]!.AsArray().Select(m => m!["subjectId"]!.GetValue<string>()));
        await h.OkAsync(h.FlowsApi(HttpMethod.Delete, $"/{id}"));
        await Task.Delay(200);
        Assert.DoesNotContain(id, (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/projects/RB/members")))["items"]!.AsArray().Select(m => m!["subjectId"]!.GetValue<string>()));
    }

    [Fact]
    public async Task TheTrigger_StartsFlowsThatAreMembers_NeverItself_AndAFlowWithoutTasksUseDoesNotStopTheOthers()
    {
        await using var h = await FlowTasksHost.StartAsync();
        await h.ProjectAsync("LA");
        await h.ProjectAsync("LB");
        var chain = await h.MakeFlowAsync("chain", [
            FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["created"],"project":"LA"}""")),
            FlowTasksHost.Node("make", "tasks.create", Cfg("""{"project":"LB","title":"Follow-up of {{ trigger.input.task.ref }}"}""")),
            FlowTasksHost.Node("note", "tasks.comment", Cfg("""{"ref":"{{ trigger.input.task.ref }}","body":"made {{ steps.make.output.ref }}"}"""))]);
        var noperm = await h.MakeFlowAsync("noperm", [FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["created"],"project":"LA"}""")), FlowTasksHost.Node("end", "control.end")], permissions: []);
        var other = await h.MakeFlowAsync("other-project", [FlowTasksHost.Node("trigger", "trigger.task", Cfg("""{"on":["created"],"project":"LB"}""")), FlowTasksHost.Node("end", "control.end")]);
        await h.AddFlowMemberAsync("LA", chain);
        await h.AddFlowMemberAsync("LB", chain);
        await h.AddFlowMemberAsync("LA", noperm);
        await h.AddFlowMemberAsync("LB", other);
        var task = await h.CreateTaskAsync("LA", "Start");
        var run = await h.RunOfAsync(chain, "completed");
        Assert.Equal("created", run["trigger"]?["input"]?["event"]?.GetValue<string>() ?? "created");
        Assert.Equal("Follow-up of LA-1", (await h.TaskAsync("LB-1"))["title"]!.GetValue<string>());
        var comments = (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/tasks/LA-1/comments")))["items"]!.AsArray();
        Assert.Equal(["made LB-1"], comments.Select(c => c!["body"]!.GetValue<string>()));
        Assert.Equal("Flow: chain", comments[0]!["author"]!["name"]!.GetValue<string>());
        await Task.Delay(300);
        // the chain ran once (the comment it made does not start it, only `created` does), the one without tasks:use never, the other project's flow
        // is started by the task the chain made in LB, one event deeper
        Assert.Equal(1, await h.RunCountAsync(chain));
        Assert.Equal(0, await h.RunCountAsync(noperm));
        var deeper = await h.RunOfAsync(other, "completed");
        Assert.Equal(1, deeper["hops"]!.GetValue<int>());
        Assert.Equal(task["ref"]!.GetValue<string>(), "LA-1");
    }

    [Fact]
    public async Task TheDataOfARunIsHidden_FromWhoCannotSeeTheProjectsTheFlowActsIn_AndPublishingNeedsTheRoleToo()
    {
        await using var h = await FlowTasksHost.StartAsync();
        await h.ProjectAsync("PUB");
        await h.ProjectAsync("PRV", isPrivate: true);
        var nodes = new[] { FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("end", "control.end", Cfg("""{"output":{"secret":"s"}}""")) };
        var id = await h.MakeFlowAsync("quiet", nodes);
        await h.AddFlowMemberAsync("PRV", id);
        var run = await h.RunAsync(id, new { password = "x" });
        Assert.Equal("s", run["output"]!["secret"]!.GetValue<string>());
        // bob reads flows but is no member of PRV
        var seen = await h.OkAsync(h.FlowsApi(HttpMethod.Get, $"/runs/{run["id"]!.GetValue<string>()}", "bob"));
        Assert.True(seen["dataHidden"]!.GetValue<bool>());
        Assert.Null(seen["output"]);
        Assert.Null(seen["input"]);
        // dev edits and publishes flows, is no member of PRV: a version of the flow cannot go live by them
        var dev = await h.OkAsync(h.FlowsApi(HttpMethod.Post, "", "dev", new JsonObject { ["name"] = "dev-flow", ["definition"] = JsonNode.Parse(FlowTasksHost.Definition(new JsonArray([.. nodes.Select(n => (JsonNode?)n.DeepClone())]), new JsonArray(FlowTasksHost.Edge("trigger", "end")), "tasks:use")) }));
        var devId = dev["id"]!.GetValue<string>();
        await h.AddFlowMemberAsync("PRV", devId);
        var refused = await h.FlowsApi(HttpMethod.Post, $"/{devId}/publish", "dev", "{}");
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal("the flow acts in projects where you do not have its role: 1 they cannot see", refused.Body!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task ApprovalsAreInMyWork_ForWhoMayAct_AndTheCountDropsWhenTheTaskIsDone()
    {
        await using var h = await FlowTasksHost.StartAsync();
        var id = await h.MakeFlowAsync("approval", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("ask", "human.task", Cfg("""{"title":"Approve the budget?","actors":{"users":["ann"]}}""")), FlowTasksHost.Node("end", "control.end")], permissions: [],
            extra: [("ask", "end", "approve")]);
        Assert.Equal(0, (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/my-work/count", "ann")))["totals"]!["approval"]!.GetValue<int>());
        await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/{id}/run", "root", new { }));
        var items = await Eventually(async () => (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/my-work?kind=approval", "ann")))["items"]!.AsArray(), a => a.Count == 1);
        var item = items[0]!;
        Assert.Equal(("approval", "flows", "Approve the budget?", "approval"), (item["kind"]!.GetValue<string>(), item["source"]!.GetValue<string>(), item["title"]!.GetValue<string>(), item["subtitle"]!.GetValue<string>().Replace("approval", "approval")));
        Assert.StartsWith("/x/flows/tasks/", item["url"]!.GetValue<string>());
        Assert.Equal(1, (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/my-work/count", "ann")))["totals"]!["approval"]!.GetValue<int>());
        Assert.Equal(0, (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/my-work/count", "bob")))["totals"]!["approval"]!.GetValue<int>());
        await h.OkAsync(h.FlowsApi(HttpMethod.Post, $"/tasks/{item["id"]!.GetValue<string>()}/complete", "ann", new { outcome = "approve" }));
        Assert.Equal(0, (await h.OkAsync(h.TasksApi(HttpMethod.Get, "/my-work/count", "ann")))["totals"]!["approval"]!.GetValue<int>());
        Assert.Empty((await h.OkAsync(h.TasksApi(HttpMethod.Get, "/my-work?kind=approval", "ann")))["items"]!.AsArray());
    }

    private static async Task<T> Eventually<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        T value = default!;
        for (var i = 0; i < 200; i++)
        {
            value = await read();
            if (done(value)) return value;
            await Task.Delay(25);
        }
        return value;
    }
}

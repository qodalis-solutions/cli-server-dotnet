using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Tasks;
using Qodalis.Server.Cache;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>Permissions, events, cache, My work, notifications, reminders, commands and MCP of the tasks plugin (ported from the Node tasks tests).</summary>
public sealed class TasksBehaviorTests
{
    private static Task<TasksApiHost> Start(Action<QdTasksBuilder>? tasks = null, DateTimeOffset? now = null) =>
        TasksApiHost.StartAsync(d => d.Add("ann").Add("bob").Add("cy").Add("viewer").Add("nobody", [], []).Add("boss", [], ["tasks:admin"]), tasks, null, now);

    // ---- authorization matrix

    [Fact]
    public async Task EveryRoute_ForAnAccountWithoutTasksUse_Is403()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "One", "ann");
        foreach (var (method, path) in new[]
        {
            ("GET", "/projects"), ("GET", "/projects/RB"), ("GET", "/projects/RB/board"), ("GET", "/projects/RB/statuses"), ("GET", "/projects/RB/labels"), ("GET", "/projects/RB/members"),
            ("GET", "/tasks"), ("GET", "/tasks/RB-1"), ("GET", "/tasks/RB-1/comments"), ("GET", "/tasks/RB-1/activity"), ("GET", "/my-work"), ("GET", "/my-work/count"), ("GET", "/people?project=RB"),
        })
        {
            var reply = await h.SendAsync(new HttpMethod(method), path, "nobody");
            Assert.True(reply.Code == 403, $"{method} {path} answered {reply.Code}");
        }
        foreach (var (method, path, body) in new[] { ("POST", "/projects", "{\"key\":\"ZZ\",\"name\":\"x\"}"), ("POST", "/tasks", "{\"project\":\"RB\",\"title\":\"x\"}"), ("POST", "/tasks/bulk", "{\"refs\":[\"RB-1\"],\"set\":{\"priority\":\"low\"}}"),
            ("POST", "/my-work/mentions/read", "{\"all\":true}") })
            Assert.Equal(403, (await h.SendAsync(new HttpMethod(method), path, "nobody", body)).Code);
    }

    [Fact]
    public async Task APrivateProject_IsNotFoundOnEveryRouteForAnOutsider_TheSameAsOneThatDoesNotExist()
    {
        await using var h = await Start();
        await h.ProjectAsync("SEC", "ann", isPrivate: true);
        await h.TaskAsync("SEC", "Secret", "ann");
        var made = (await h.Get("/tasks/SEC-1", "ann")).Body!;
        var id = made["id"]!.GetValue<string>();
        foreach (var path in new[] { "/projects/SEC", "/projects/SEC/board", "/projects/SEC/statuses", "/projects/SEC/members", "/tasks/SEC-1", $"/tasks/{id}", "/tasks/SEC-1/comments", "/tasks/SEC-1/activity" })
        {
            var hidden = await h.Get(path, "bob");
            var missing = await h.Get(path.Replace("SEC", "NOPE").Replace(id, "00000000-0000-0000-0000-000000000000"), "bob");
            Assert.Equal((404, "not_found"), (hidden.Code, hidden.Error));
            Assert.Equal(missing.Body!.ToJsonString(), hidden.Body!.ToJsonString().Replace("SEC", "NOPE").Replace(id, "00000000-0000-0000-0000-000000000000"));
        }
        Assert.Equal(0, (await h.Get("/tasks", "bob"))["total"]!.GetValue<int>());
        Assert.Equal(1, (await h.Get("/tasks", "boss"))["total"]!.GetValue<int>());
        Assert.Equal(404, (await h.Post("/tasks/SEC-1/comments", new { body = "hi" }, "bob")).Code);
    }

    [Fact]
    public async Task ARoleThatIsTooLow_Is403_AndAViewerReadsButDoesNotWrite()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann", members: new[] { new { kind = "user", subjectId = "viewer", role = "viewer" }, new { kind = "user", subjectId = "bob", role = "member" } });
        await h.TaskAsync("RB", "One", "ann");
        Assert.Equal(200, (await h.Get("/tasks/RB-1", "viewer")).Code);
        Assert.Equal((403, "forbidden"), ((await h.Post("/tasks", new { project = "RB", title = "x" }, "viewer")).Code, (await h.Post("/tasks", new { project = "RB", title = "x" }, "viewer")).Error));
        Assert.Equal(403, (await h.Post("/tasks/RB-1/comments", new { body = "x" }, "viewer")).Code);
        Assert.Equal(201, (await h.Post("/tasks/RB-1/comments", new { body = "x" }, "bob")).Code);
        // a member does not administer the project
        Assert.Equal(403, (await h.Put("/projects/RB", new { name = "New", expectedVersion = 1 }, "bob")).Code);
        Assert.Equal(403, (await h.Delete("/tasks/RB-1?expectedVersion=1", "bob")).Code);
    }

    // ---- events

    [Fact]
    public async Task Events_CarryFieldNamesNeverValues_AndEveryStatusChangeIsAMove()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "Top secret title", "ann");
        var done = await h.StatusIdAsync("RB", "Done");
        await h.Put("/tasks/RB-1", new { title = "Renamed secret", priority = "high", expectedVersion = 1 }, "ann");
        await h.Put("/tasks/RB-1", new { statusId = done, expectedVersion = 2 }, "ann");
        await h.Post("/tasks/RB-1/comments", new { body = "the comment text" }, "ann");
        List<(string Type, JsonNode Data)> events;
        lock (h.Events) events = [.. h.Events.Select(e => (e.Type, (JsonNode)JsonSerializer.SerializeToNode(e.Data)!))];
        Assert.Equal(["task:created", "task:updated", "task:moved", "task:commented"], events.Select(e => e.Type).Where(t => t != "task:project-changed"));
        var updated = events.First(e => e.Type == "task:updated").Data;
        Assert.Equal(["title", "priority"], updated["fields"]!.AsArray().Select(f => f!.GetValue<string>()).Order().Reverse());
        Assert.Equal(("RB", "RB-1", "ann"), (updated["projectKey"]!.GetValue<string>(), updated["ref"]!.GetValue<string>(), updated["actor"]!["name"]!.GetValue<string>()));
        var all = string.Join("|", events.Select(e => e.Data.ToJsonString()));
        Assert.DoesNotContain("Renamed secret", all);
        Assert.DoesNotContain("the comment text", all);
        Assert.DoesNotContain("Top secret title", all);
        var moved = events.First(e => e.Type == "task:moved").Data;
        Assert.Equal(("todo", "done"), (moved["fromCategory"]!.GetValue<string>(), moved["toCategory"]!.GetValue<string>()));
    }

    // ---- cache

    [Fact]
    public async Task TheCacheNamespaceIsPrivate_SoTheCachePageNeverShowsTitlesOfPrivateProjects()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "One", "ann");
        await h.Get("/tasks", "ann");
        var cache = (QdCache)h.Service<Qodalis.Server.Abstractions.Cache.IQdCache>();
        Assert.True(cache.IsPrivate("tasks:lists:anything"));
        Assert.True(cache.IsPrivate("tasks:project:p1:board"));
    }

    [Fact]
    public async Task TheDirectoryIsReadOnceForManyRequests_ThroughTheServerCache()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        for (var i = 0; i < 5; i++) await h.TaskAsync("RB", $"T{i}", "ann", new { assignees = new[] { "bob" } });
        await h.Get("/tasks", "ann");
        await h.Get("/tasks/RB-1", "ann");
        Assert.Equal(1, h.Directory.UserReads);
    }

    [Fact]
    public async Task TheMyWorkCount_IsCachedPerAccount_AnAdministratorGetsHisOwnNotTheOthers()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "Mine", "ann", new { assignees = new[] { "boss" } });
        // two administrators ask in turn: each count is that account's own
        var boss = await h.Get("/my-work/count", "boss");
        var root = await h.Get("/my-work/count", "root");
        var bossAgain = await h.Get("/my-work/count", "boss");
        Assert.Equal((1, 0, 1), (boss["total"]!.GetValue<int>(), root["total"]!.GetValue<int>(), bossAgain["total"]!.GetValue<int>()));
    }

    // ---- My work

    private sealed class FakeProvider(string source, string kind, Func<int>? count = null, bool fail = false) : IMyWorkProvider
    {
        public string Source => source;
        public IReadOnlyList<string> Kinds => [kind];

        public Task<IReadOnlyList<MyWorkItem>> ListAsync(MyWorkUser user, IReadOnlyList<string> kinds, int limit) =>
            fail ? throw new InvalidOperationException("down") : Task.FromResult<IReadOnlyList<MyWorkItem>>([]);

        public Task<IReadOnlyDictionary<string, int>> CountAsync(MyWorkUser user) =>
            fail ? throw new InvalidOperationException("down") : Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int> { [kind] = count?.Invoke() ?? 0 });
    }

    [Fact]
    public async Task MyWork_AProviderThatFailsIsNamedAsUnavailable_TheRestStillAnswers_AndAKindIsNotRegisteredTwice()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "Mine", "ann", new { assignees = new[] { "bob" } });
        h.Tasks.MyWork.Register(new FakeProvider("flows", "approval", () => 3));
        h.Tasks.MyWork.Register(new FakeProvider("broken", "broken-kind", fail: true));
        Assert.Throws<InvalidOperationException>(() => h.Tasks.MyWork.Register(new FakeProvider("flows", "other")));
        Assert.Throws<ArgumentException>(() => h.Tasks.MyWork.Register(new FakeProvider("x", "Bad Kind")));
        var count = await h.Get("/my-work/count", "bob");
        Assert.Equal(4, count["total"]!.GetValue<int>());
        Assert.Equal(["broken"], count["unavailable"]!.AsArray().Select(s => s!.GetValue<string>()));
        var list = await h.Get("/my-work", "bob");
        Assert.Equal(200, list.Code);
        Assert.Contains("broken", list["unavailable"]!.AsArray().Select(s => s!.GetValue<string>()));
    }

    [Fact]
    public async Task Mentions_AreReadOnlyByTheMarkRoute_AReadNeverWrites()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "One", "ann");
        await h.Post("/tasks/RB-1/comments", new { body = "look @bob" }, "ann");
        Assert.Equal(1, (await h.Get("/my-work/count", "bob"))["totals"]!["mentioned"]!.GetValue<int>());
        await h.Get("/tasks/RB-1", "bob");
        await h.Get("/tasks/RB-1/comments", "bob");
        Assert.Equal(1, (await h.Get("/my-work/count", "bob"))["totals"]!["mentioned"]!.GetValue<int>());
        var marked = await h.Post("/my-work/mentions/read", new { refs = new[] { "RB-1", "NOPE-1" } }, "bob");
        Assert.Equal((1, 0), (marked["marked"]!.GetValue<int>(), marked["mentioned"]!.GetValue<int>()));
        Assert.Equal(0, (await h.Post("/my-work/mentions/read", new { all = true }, "bob"))["marked"]!.GetValue<int>());
        Assert.Contains(h.Events, e => e.Type == "task:mentions-read");
    }

    // ---- notifications

    [Fact]
    public async Task Notifications_AssignedMentionedAndComment_NeverForTheOwnActionOrTwiceForOneWrite()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "One", "ann", new { assignees = new[] { "ann", "bob" } });
        Assert.Contains(h.BellOf("bob"), n => n.Kind == "tasks.assigned");
        Assert.DoesNotContain(h.BellOf("ann"), n => n.Kind.StartsWith("tasks."));
        await h.Post("/tasks/RB-1/comments", new { body = "ping @cy and @bob" }, "ann");
        // bob is mentioned and an assignee: one notification, the mention
        Assert.Single(h.BellOf("bob"), n => n.Kind == "tasks.mentioned");
        Assert.DoesNotContain(h.BellOf("bob"), n => n.Kind == "tasks.comment");
        // cy cannot see anything yet: the project is public, so cy does
        Assert.Contains(h.BellOf("cy"), n => n.Kind == "tasks.mentioned");
        Assert.DoesNotContain(h.BellOf("ann"), n => n.Kind == "tasks.comment");
    }

    [Fact]
    public async Task Notifications_ASwitchTurnsAKindOff_ForEveryone()
    {
        await using var h = await Start(t => t.SetSettings(() => new TasksSettings { Notify = new Dictionary<string, bool> { ["assigned"] = false, ["mentioned"] = true, ["comment"] = true, ["status"] = true, ["due"] = true, ["overdue"] = true } }));
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "One", "ann", new { assignees = new[] { "bob" } });
        Assert.DoesNotContain(h.BellOf("bob"), n => n.Kind == "tasks.assigned");
    }

    [Fact]
    public async Task Bulk_TellsEachPersonOnce_NotOncePerTask()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        for (var i = 0; i < 4; i++) await h.TaskAsync("RB", $"T{i}", "ann");
        await h.Post("/tasks/bulk", new { refs = new[] { "RB-1", "RB-2", "RB-3", "RB-4" }, set = new { addAssignees = new[] { "bob" } } }, "ann");
        Assert.Single(h.BellOf("bob"), n => n.Kind == "tasks.assigned");
    }

    // ---- reminders

    [Theory]
    [InlineData("UTC", true, false)]
    [InlineData("America/Los_Angeles", true, false)]
    [InlineData("Europe/Chisinau", false, true)]
    [InlineData("Pacific/Kiritimati", false, true)]
    public async Task Reminders_UseTheCalendarDaysOfTheTasksTimeZone(string zone, bool dueOnThe27th, bool dueOnThe28th)
    {
        // 22:30 UTC on the 26th: the 26th (Los Angeles 14:30), the 26th still in UTC, but already the 27th in Chisinau (00:30) and the 27th in Kiritimati (12:30)
        await using var h = await Start(t => t.SetTimeZone(zone), new DateTimeOffset(2026, 12, 26, 22, 30, 0, TimeSpan.Zero));
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "Due 27th", "ann", new { assignees = new[] { "bob" }, dueAt = "2026-12-27" });
        await h.TaskAsync("RB", "Due 28th", "ann", new { assignees = new[] { "cy" }, dueAt = "2026-12-28" });
        var result = await h.Tasks.SendDueRemindersAsync();
        Assert.False(result.Skipped);
        Assert.Equal(dueOnThe27th, h.BellOf("bob").Any(n => n.Kind == "tasks.reminders"));
        Assert.Equal(dueOnThe28th, h.BellOf("cy").Any(n => n.Kind == "tasks.reminders"));
    }

    [Fact]
    public async Task Reminders_RunOncePerDayPerDeployment_AndTheNextDayWithdrawsTheOldDigest()
    {
        await using var h = await Start(null, new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.Zero));
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "Due tomorrow", "ann", new { assignees = new[] { "bob" }, dueAt = "2026-12-27" });
        Assert.False((await h.Tasks.SendDueRemindersAsync()).Skipped);
        Assert.True((await h.Tasks.SendDueRemindersAsync()).Skipped);
        Assert.Single(h.BellOf("bob"), n => n.Kind == "tasks.reminders");
        // the next day the task is due today (neither tomorrow nor overdue): the digest of the day before is withdrawn, there is nothing to say
        h.TheClock.Value = h.TheClock.Value.AddDays(1);
        Assert.False((await h.Tasks.SendDueRemindersAsync()).Skipped);
        Assert.DoesNotContain(h.BellOf("bob"), n => n.Kind == "tasks.reminders");
    }

    // ---- commands and MCP

    private async Task<JsonNode> RunAsync(TasksApiHost h, string who, string command, params string[] chain)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute");
        request.Headers.Add("X-Test-User", h.As(who));
        request.Content = new StringContent(new JsonObject { ["command"] = "todo", ["chainCommands"] = new JsonArray(chain.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()), ["rawCommand"] = command }.ToJsonString(), Encoding.UTF8, "application/json");
        var response = await h.Client.SendAsync(request);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    [Fact]
    public async Task Todo_ListsAddsAndRefusesAnUnknownOption_WithTheServicesPermissions()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        var added = await RunAsync(h, "ann", "todo add \"Write docs\" --project RB --due tomorrow -a @bob", "add");
        Assert.Equal(0, added["exitCode"]!.GetValue<int>());
        var listed = await RunAsync(h, "bob", "todo ls", "ls");
        Assert.Equal(0, listed["exitCode"]!.GetValue<int>());
        Assert.Contains("Write docs", listed.ToJsonString());
        var bad = await RunAsync(h, "bob", "todo ls --asignee x", "ls");
        Assert.Equal(1, bad["exitCode"]!.GetValue<int>());
        Assert.Contains("unknown option --asignee", bad.ToJsonString());
        var nobody = await RunAsync(h, "nobody", "todo ls", "ls");
        Assert.Equal(1, nobody["exitCode"]!.GetValue<int>());
        Assert.Contains("tasks:use", nobody.ToJsonString());
        Assert.False(new TasksCommands(h.Host.Services).ExposeToMcp ?? true);
    }

    [Fact]
    public async Task McpTools_ReadsAreReadOnly_WritesAreNot_AndTheTodoTreeIsNotOffered()
    {
        await using var h = await Start();
        var provider = new TasksMcpToolProvider(h.Host.Services);
        var tools = await provider.GetToolsAsync(new McpToolContext(new QdPrincipal("u-ann", "ann", ["tasks:use"]), h.Host.Services), default);
        Assert.Equal(["tasks_comment", "tasks_create", "tasks_get", "tasks_list", "tasks_move", "tasks_my_work", "tasks_projects", "tasks_update"], tools.Select(t => t.Name).Order());
        foreach (var t in tools)
            Assert.Equal(t.Name is "tasks_get" or "tasks_list" or "tasks_my_work" or "tasks_projects", t.Annotations?.ReadOnlyHint == true);
        var commands = new CommandsMcpToolProvider(h.Service<Qodalis.Server.Services.ICliCommandRegistry>(), h.Service<Qodalis.Server.Services.ICliCommandExecutorService>(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var all = await commands.GetToolsAsync(new McpToolContext(new QdPrincipal("u-ann", "ann", ["tasks:use", "commands:execute"]), h.Host.Services), default);
        Assert.DoesNotContain(all, t => t.Name.StartsWith("todo"));
    }
}

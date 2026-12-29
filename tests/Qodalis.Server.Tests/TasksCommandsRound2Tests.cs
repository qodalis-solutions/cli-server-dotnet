using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Tasks;
using static Qodalis.Server.Tests.TasksTestSupport;

namespace Qodalis.Server.Tests;

/// <summary>
/// The commands and tools after the second review (spec section 17): an unknown option is an error, one status-name matcher everywhere, <c>task:moved</c> and a version bump from every
/// command and tool that changes a status, the mentions left unread by every read, a scoped token that cannot use the tools, and "your only project". Ported from the Node tests
/// <c>tasks-commands-round2</c>; each runs on the in-memory store and on SQLite.
/// </summary>
public sealed class TasksCommandsRound2Tests
{
    private static readonly string[] Tools = ["tasks_my_work", "tasks_list", "tasks_get", "tasks_create", "tasks_update", "tasks_move", "tasks_comment", "tasks_projects"];

    private static async Task<StoreHost> StartAsync(string store)
    {
        var s = await StoreHost.StartAsync(store, d => d.Add("ann").Add("bob").Add("cy").Add("tad", [], ["tasks:admin"]), t => t.SetTimeZone("UTC"), null, new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero));
        await s.Host.ProjectAsync("RB", "ann", members: new[] { new { kind = "user", subjectId = "ann", role = "admin" }, new { kind = "user", subjectId = "bob", role = "member" } });
        return s;
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task AnUnknownOption_IsAnErrorWithExitCode1_NeverIgnored_AndATitleThatStartsWithADashIsStillATitle(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        await h.TaskAsync("RB", "One", "ann", new { assignees = new[] { "ann" } });
        var ls = await RunAsync(h, "ann", "todo ls --asignee bob");
        Assert.Equal((1, "Error: unknown option --asignee"), (ls.ExitCode, ls.Text));
        var edit = await RunAsync(h, "ann", "todo edit RB-1 --prio high");
        Assert.Equal((1, "Error: unknown option --prio"), (edit.ExitCode, edit.Text));
        var add = await RunAsync(h, "ann", "todo add \"x\" --foo=1 --bar");
        Assert.Equal((1, "Error: unknown option --foo, --bar"), (add.ExitCode, add.Text));
        foreach (var line in new[] { "todo done RB-1 --now", "todo show RB-1 --full", "todo rm RB-1 --force", "todo move RB-1 Done --fast", "todo assign RB-1 @bob --all", "todo comment RB-1 \"hi\" --loud", "todo board RB --wide", "todo projects --all" })
        {
            var r = await RunAsync(h, "ann", line);
            Assert.True(r.ExitCode == 1, line);
            Assert.StartsWith("Error: unknown option --", r.Text);
        }
        // nothing was written by the refused ones
        Assert.Equal(1, (await h.Get("/tasks", "ann"))["total"]!.GetValue<int>());
        Assert.Equal(0, (await RunAsync(h, "ann", "todo ls --all --json")).ExitCode);
        var dash = await RunAsync(h, "ann", "todo add \"-minus one\" -p RB");
        Assert.Equal(0, dash.ExitCode);
        Assert.Equal("-minus one", (await h.Get("/tasks?q=minus", "ann"))["items"]![0]!["title"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task OneStatusNameMatcherInEveryCommand_CaseSpacesDashesAndUnderscoresDoNotMatter(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        await h.TaskAsync("RB", "One", "ann");
        async Task<string> Status() => (await h.Get("/tasks/RB-1", "ann"))["status"]!["name"]!.GetValue<string>();
        foreach (var (line, name) in new[]
        {
            ("todo move RB-1 in-progress", "In progress"), ("todo move RB-1 TO_DO", "To do"), ("todo edit RB-1 --status IN_PROGRESS", "In progress"), ("todo edit RB-1 --status \"to-do\"", "To do"),
        })
        {
            var r = await RunAsync(h, "ann", line);
            Assert.True(r.ExitCode == 0, $"{line}: {r.Text}");
            Assert.True(await Status() == name, line);
        }
        var added = await RunAsync(h, "ann", "todo add two -p RB --status in-progress --json");
        Assert.Equal("In progress", added.Json!["status"]!["name"]!.GetValue<string>());
        Assert.Contains("nowhere is not a status of RB", (await RunAsync(h, "ann", "todo move RB-1 nowhere")).Text);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task TheToolsMatchStatusNamesTheSameWay_WithAndWithoutAVersionAndWithBeforeAfter(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        await h.TaskAsync("RB", "One", "ann");
        await h.TaskAsync("RB", "Two", "ann");
        async Task<string> Status(string reference) => (await h.Get($"/tasks/{reference}", "ann"))["status"]!["name"]!.GetValue<string>();
        var moved = await CallToolAsync(h, "ann", "tasks_move", new { @ref = "RB-1", status = "in-progress" });
        Assert.False(moved.IsError);
        Assert.Equal("In progress", await Status("RB-1"));
        // before/after (it compared the lower-case names before, so `in-progress` failed here)
        var placed = await CallToolAsync(h, "ann", "tasks_move", new { @ref = "RB-2", status = "In_Progress", after = "RB-1" });
        Assert.False(placed.IsError, placed.Text);
        Assert.Equal("In progress", await Status("RB-2"));
        var column = (await h.Get($"/projects/RB/board/{await h.StatusIdAsync("RB", "In progress")}", "ann"))["items"]!.AsArray().Select(x => x!["ref"]!.GetValue<string>());
        Assert.Equal(["RB-1", "RB-2"], column);
        // a version: the same matcher
        var version = (await h.Get("/tasks/RB-1", "ann"))["version"]!.GetValue<int>();
        var updated = await CallToolAsync(h, "ann", "tasks_update", new { @ref = "RB-1", status = "to-do", expectedVersion = version });
        Assert.False(updated.IsError, updated.Text);
        Assert.Equal("To do", await Status("RB-1"));
        // and a status that does not exist is a field error, not a crash
        var bad = await CallToolAsync(h, "ann", "tasks_move", new { @ref = "RB-1", status = "nowhere", after = "RB-2" });
        Assert.True(bad.IsError);
        Assert.Equal(("invalid_field", "status"), (bad.Structured!["error"]!.GetValue<string>(), bad.Structured["field"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task EveryStatusChangeOfACommandOrATool_PublishesTaskMoved_WithTheStatuses_AndRaisesTheVersion(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        string Id(string name) => h.StatusIdAsync("RB", name).GetAwaiter().GetResult();
        await h.TaskAsync("RB", "One", "ann");
        List<Qodalis.Server.Abstractions.Events.QdEvent> Moves()
        {
            lock (h.Events) return [.. h.Events.Where(e => e.Type == "task:moved")];
        }
        async Task<int> Version() => (await h.Get("/tasks/RB-1", "ann"))["version"]!.GetValue<int>();
        async Task Doing(string what, Func<Task> change, string from, string to)
        {
            var before = Moves().Count;
            var v = await Version();
            await change();
            var after = Moves();
            Assert.True(after.Count == before + 1, $"{what}: {after.Count} moves, expected {before + 1}");
            var data = System.Text.Json.JsonSerializer.SerializeToNode(after[^1].Data)!;
            Assert.Equal(("RB-1", Id(from), Id(to)), (data["ref"]!.GetValue<string>(), data["fromStatusId"]!.GetValue<string>(), data["toStatusId"]!.GetValue<string>()));
            Assert.True(await Version() > v, $"{what}: the version did not go up");
        }
        await Doing("todo move", () => RunAsync(h, "ann", "todo move RB-1 \"In progress\""), "Backlog", "In progress");
        await Doing("todo done", () => RunAsync(h, "ann", "todo done RB-1"), "In progress", "Done");
        await Doing("todo toggle (back)", () => RunAsync(h, "ann", "todo toggle RB-1"), "Done", "Backlog");
        await Doing("todo toggle (to done)", () => RunAsync(h, "ann", "todo toggle RB-1"), "Backlog", "Done");
        await Doing("todo edit --status", () => RunAsync(h, "ann", "todo edit RB-1 --status \"To do\""), "Done", "To do");
        await Doing("tasks_update { status }", () => CallToolAsync(h, "ann", "tasks_update", new { @ref = "RB-1", status = "In progress" }), "To do", "In progress");
        await Doing("tasks_update { status, expectedVersion }", async () => await CallToolAsync(h, "ann", "tasks_update", new { @ref = "RB-1", status = "Done", expectedVersion = await Version() }), "In progress", "Done");
        await Doing("tasks_move", () => CallToolAsync(h, "ann", "tasks_move", new { @ref = "RB-1", status = "Backlog" }), "Done", "Backlog");
        await h.TaskAsync("RB", "Two", "ann");
        await Doing("tasks_move with after", () => CallToolAsync(h, "ann", "tasks_move", new { @ref = "RB-1", status = "In progress", after = "RB-2" }), "Backlog", "In progress");
        // a command that does not change the status publishes no move
        var count = Moves().Count;
        await RunAsync(h, "ann", "todo edit RB-1 \"Renamed\"");
        Assert.Equal(count, Moves().Count);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task ReadsThroughTheToolsAndCommands_LeaveTheMentionsUnread_OnlyTheMarkRouteReadsThem(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        await h.TaskAsync("RB", "One", "ann");
        await h.Post("/tasks/RB-1/comments", new { body = "look @bob" }, "ann");
        async Task<int> Unread() => (await h.Get("/my-work/count", "bob"))["totals"]!["mentioned"]!.GetValue<int>();
        Assert.Equal(1, await Unread());
        Assert.False((await CallToolAsync(h, "bob", "tasks_get", new { @ref = "RB-1" })).IsError);
        Assert.Equal(1, await Unread());
        Assert.Equal(0, (await RunAsync(h, "bob", "todo show RB-1")).ExitCode);
        Assert.Equal(1, await Unread());
        Assert.Equal(0, (await RunAsync(h, "bob", "todo toggle RB-1")).ExitCode);
        Assert.Equal(1, await Unread());
        await h.TaskAsync("RB", "Two", "ann");
        Assert.False((await CallToolAsync(h, "bob", "tasks_move", new { @ref = "RB-2", status = "Backlog", after = "RB-1" })).IsError);
        Assert.Equal(1, await Unread());
        Assert.Equal(1, (await h.Post("/my-work/mentions/read", new { all = true }, "bob"))["marked"]!.GetValue<int>());
        Assert.Equal(0, await Unread());
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task AScopedToken_WithoutTasksUse_CannotUseAnyTool_ThoughItsOwnerHoldsTasksUse(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        await h.TaskAsync("RB", "One", "ann");
        Assert.False((await CallToolAsync(h, "ann", "tasks_list")).IsError);
        var args = new Dictionary<string, object>
        {
            ["tasks_my_work"] = new { }, ["tasks_list"] = new { }, ["tasks_get"] = new { @ref = "RB-1" }, ["tasks_create"] = new { project = "RB", title = "x" }, ["tasks_update"] = new { @ref = "RB-1", title = "x" },
            ["tasks_move"] = new { @ref = "RB-1", status = "Done" }, ["tasks_comment"] = new { @ref = "RB-1", body = "x" }, ["tasks_projects"] = new { },
        };
        Assert.Equal(Tools.Order(), args.Keys.Order());
        foreach (var name in Tools)
        {
            // the token carries the owner's identity and only the permission to execute commands
            var r = await CallToolAsync(h, "ann", name, args[name], ["commands:execute"]);
            Assert.True(r.IsError, name);
            Assert.Equal(("forbidden", "tasks:use"), (r.Structured!["error"]!.GetValue<string>(), r.Structured["permission"]!.GetValue<string>()));
        }
        // nothing was written
        Assert.Equal(1, (await h.Get("/tasks", "ann"))["total"]!.GetValue<int>());
        // a token that carries tasks:use works
        Assert.False((await CallToolAsync(h, "ann", "tasks_list", new { }, ["commands:execute", "tasks:use"])).IsError);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task YourOnlyProject_CountsTheProjectsYouCanWriteTo_APublicOneYouOnlyReadDoesNotCount(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        // cy sees RB (public) as a viewer; cy has no project of their own
        Assert.Contains("there is no project to add the task to", (await RunAsync(h, "cy", "todo add \"x\"")).Text);
        await h.ProjectAsync("CY", "cy");
        var added = await RunAsync(h, "cy", "todo add \"Mine\" --json");
        Assert.True(added.ExitCode == 0, added.Text);
        Assert.Equal("CY", added.Json!["projectKey"]!.GetValue<string>());
        // `todo board` without a key takes the same project
        Assert.Equal(0, (await RunAsync(h, "cy", "todo board")).ExitCode);
        // a second project of their own: they must say which
        await h.ProjectAsync("C2", "cy");
        Assert.Contains("name the project with -p KEY (C2, CY)", (await RunAsync(h, "cy", "todo add \"y\"")).Text);
        // an archived one does not count
        Assert.Equal(200, (await h.Post("/projects/C2/archive", null, "cy")).Code);
        Assert.Equal(0, (await RunAsync(h, "cy", "todo add \"z\"")).ExitCode);
    }

    [Fact]
    public async Task ATasksAdminAndAMemberKeepTheSamePermissions_OnTheToolsAsOnTheRoutes()
    {
        await using var s = await StartAsync("memory");
        var h = s.Host;
        // tad holds tasks:admin only: admin counts as use, on the commands and the tools too
        Assert.False((await CallToolAsync(h, "tad", "tasks_projects")).IsError);
        Assert.Equal(0, (await RunAsync(h, "tad", "todo projects")).ExitCode);
    }
}

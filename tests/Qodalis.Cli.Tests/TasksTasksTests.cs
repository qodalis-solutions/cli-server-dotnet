using System.Text.Json.Nodes;

namespace Qodalis.Cli.Tests;

/// <summary>Tasks through the API: create and its limits, update and the version, subtasks, delete and the cleanup, move and the board, bulk, lists, comments, mentions, watching, people.</summary>
public sealed class TasksTasksTests
{
    private static async Task<TasksApiHost> Start(Action<Qodalis.Cli.Plugin.Tasks.CliTasksBuilder>? tasks = null)
    {
        var h = await TasksApiHost.StartAsync(d => d.Add("ann").Add("bob").Add("cy").Add("off", disabled: true), tasks);
        await h.ProjectAsync("RB", "ann");
        await h.Put("/projects/RB/members", new { members = new object[]
        {
            new { kind = "user", subjectId = "ann", role = "admin" }, new { kind = "user", subjectId = "bob", role = "member" }, new { kind = "user", subjectId = "cy", role = "viewer" },
        } }, "ann");
        return h;
    }

    private static string[] Names(JsonNode? list) => list!.AsArray().Select(p => p!["name"]!.GetValue<string>()).Order().ToArray();

    [Fact]
    public async Task Create_Defaults_RefNumbersAndWatchers()
    {
        await using var h = await Start();
        var t = await h.TaskAsync("RB", "First", "bob", new { assignees = new[] { "@ann" == "@ann" ? "ann" : "" }, priority = "high" });
        Assert.Equal(("RB-1", "RB", 1, "First", "Backlog", "todo", "high", 1), (t["ref"]!.GetValue<string>(), t["projectKey"]!.GetValue<string>(), t["number"]!.GetValue<int>(), t["title"]!.GetValue<string>(),
            t["status"]!["name"]!.GetValue<string>(), t["status"]!["category"]!.GetValue<string>(), t["priority"]!.GetValue<string>(), t["version"]!.GetValue<int>()));
        Assert.Equal("bob", t["reporter"]!["name"]!.GetValue<string>());
        Assert.Equal(["ann"], Names(t["assignees"]));
        Assert.Null(t["completedAt"]);
        Assert.Equal(2, (await h.TaskAsync("RB", "Second", "bob"))["number"]!.GetValue<int>());
        Assert.True((await h.Get("/tasks/RB-1", "bob"))["watching"]!.GetValue<bool>());
        Assert.True((await h.Get("/tasks/RB-1", "ann"))["watching"]!.GetValue<bool>(), "an assignee watches");
        Assert.False((await h.Get("/tasks/RB-1", "cy"))["watching"]!.GetValue<bool>());
        // the task is read by id as well
        Assert.Equal("RB-1", (await h.Get($"/tasks/{t["id"]}", "cy"))["ref"]!.GetValue<string>());
    }

    [Fact]
    public async Task Create_Limits_AndInvalidFields()
    {
        await using var h = await Start();
        async Task<(int, string?)> Make(object body)
        {
            var r = await h.Post("/tasks", body, "bob");
            return (r.Code, r["field"]?.GetValue<string>());
        }
        Assert.Equal((400, "title"), await Make(new { project = "RB" }));
        Assert.Equal((400, "title"), await Make(new { project = "RB", title = "  " }));
        Assert.Equal((400, "title"), await Make(new { project = "RB", title = new string('x', 301) }));
        Assert.Equal((201, null), await Make(new { project = "RB", title = new string('x', 300) }));
        Assert.Equal((400, "priority"), await Make(new { project = "RB", title = "x", priority = "huge" }));
        Assert.Equal((400, "dueAt"), await Make(new { project = "RB", title = "x", dueAt = "someday" }));
        Assert.Equal((400, "statusId"), await Make(new { project = "RB", title = "x", statusId = Guid.NewGuid() }));
        Assert.Equal((400, "assignees"), await Make(new { project = "RB", title = "x", assignees = new[] { "ghost" } }));
        Assert.Equal((400, "assignees"), await Make(new { project = "RB", title = "x", assignees = new[] { "off" } }));
        Assert.Equal((400, "labels"), await Make(new { project = "RB", title = "x", labels = new[] { Guid.NewGuid() } }));
        Assert.Equal((400, "parentId"), await Make(new { project = "RB", title = "x", parentId = "RB-99" }));
        Assert.Equal((400, "startAt"), await Make(new { project = "RB", title = "x", startAt = "2026-12-30", dueAt = "2026-12-29" }));
        Assert.Equal(404, (await h.Post("/tasks", new { project = "ZZ", title = "x" }, "bob")).Code);
        Assert.Equal(400, (await h.SendAsync(HttpMethod.Post, "/tasks", "bob", "{not json")).Code);
        var bad = await h.SendAsync(HttpMethod.Post, "/tasks", "bob", "{not json");
        Assert.Equal("invalid_json", bad.Error);
        // a source is for tasks:admin
        Assert.Equal(403, (await h.Post("/tasks", new { project = "RB", title = "x", source = "flows" }, "bob")).Code);
        Assert.Equal(201, (await h.Post("/tasks", new { project = "RB", title = "x", source = "flows", sourceRef = "run-1" }, "root")).Code);
    }

    [Fact]
    public async Task ABodyOverTwoMegabytes_Is413()
    {
        await using var h = await Start();
        var big = await h.SendAsync(HttpMethod.Post, "/tasks", "bob", "{\"project\":\"RB\",\"title\":\"" + new string('x', 2 * 1024 * 1024) + "\"}");
        Assert.Equal((413, "too_large"), (big.Code, big.Error));
    }

    [Fact]
    public async Task Update_NeedsTheVersion_ChangesOnlyWhatIsGiven_AndConflictsOnAStaleOne()
    {
        await using var h = await Start();
        await h.TaskAsync("RB", "One", "bob");
        var up = await h.Put("/tasks/RB-1", new { title = "Renamed", priority = "urgent", dueAt = "2026-12-30T15:20:00Z", expectedVersion = 1 }, "bob");
        Assert.Equal(200, up.Code);
        Assert.Equal((2, "Renamed", "urgent", "2026-12-30T00:00:00.000Z"), (up["version"]!.GetValue<int>(), up["title"]!.GetValue<string>(), up["priority"]!.GetValue<string>(), up["dueAt"]!.GetValue<string>()));
        var stale = await h.Put("/tasks/RB-1", new { title = "Mine", expectedVersion = 1 }, "ann");
        Assert.Equal((409, "conflict"), (stale.Code, stale.Error));
        Assert.Equal("Renamed", stale["task"]!["title"]!.GetValue<string>());
        // nothing changed: nothing written, the version stays
        var same = await h.Put("/tasks/RB-1", new { title = "Renamed", expectedVersion = 2 }, "ann");
        Assert.Equal(2, same["version"]!.GetValue<int>());
        Assert.Equal("expectedVersion", (await h.Put("/tasks/RB-1", new { title = "x" }, "ann"))["field"]!.GetValue<string>());
        Assert.Equal("expectedVersion", (await h.Put("/tasks/RB-1", new { title = "x", expectedVersion = 0 }, "ann"))["field"]!.GetValue<string>());
        // clearing a date
        Assert.Null((await h.Put("/tasks/RB-1", """{"dueAt":null,"expectedVersion":2}""", "ann"))["dueAt"]);
        Assert.Equal(403, (await h.Put("/tasks/RB-1", new { title = "x", expectedVersion = 3 }, "cy")).Code);
        Assert.Equal(["created", "changed"], (await h.Get("/tasks/RB-1/activity", "cy"))["items"]!.AsArray().Select(a => a!["kind"]!.GetValue<string>()).Distinct().Reverse());
    }

    [Fact]
    public async Task Update_RelativeAssigneesAndLabels_AndReplacementLists()
    {
        await using var h = await Start();
        var bug = (await h.Post("/projects/RB/labels", new { name = "bug" }, "ann"))["id"]!.GetValue<string>();
        await h.Post("/projects/RB/labels", new { name = "ui" }, "ann");
        await h.TaskAsync("RB", "One", "bob", new { assignees = new[] { "ann" } });
        var a = await h.Put("/tasks/RB-1", new { addAssignees = new[] { "bob", "cy" }, removeAssignees = new[] { "ann" }, addLabels = new[] { "bug", "UI" }, expectedVersion = 1 }, "bob");
        Assert.Equal(200, a.Code);
        Assert.Equal(["bob", "cy"], Names(a["assignees"]));
        Assert.Equal(["bug", "ui"], Names(a["labels"]));
        var b = await h.Put("/tasks/RB-1", new { assignees = new[] { "ann" }, removeLabels = new[] { bug }, expectedVersion = 2 }, "bob");
        Assert.Equal(["ann"], Names(b["assignees"]));
        Assert.Equal(["ui"], Names(b["labels"]));
        Assert.Equal("addAssignees", (await h.Put("/tasks/RB-1", new { addAssignees = new[] { "ghost" }, expectedVersion = 3 }, "bob"))["field"]!.GetValue<string>());
        Assert.Equal(["created", "changed", "changed"], (await h.Get("/tasks/RB-1/activity", "bob"))["items"]!.AsArray().Select(x => x!["kind"]!.GetValue<string>()).Reverse().Take(3));
    }

    [Fact]
    public async Task Subtasks_AreOneLevelDeep_AndAParentWithSubtasksCannotBecomeOne()
    {
        await using var h = await Start();
        await h.TaskAsync("RB", "Parent", "bob");
        var sub = await h.TaskAsync("RB", "Sub", "bob", new { parentId = "RB-1" });
        Assert.Equal(("RB-1", 1), (sub["parentRef"]!.GetValue<string>(), (await h.Get("/tasks/RB-1", "bob"))["subtaskCount"]!.GetValue<int>()));
        Assert.Equal("parentId", (await h.Post("/tasks", new { project = "RB", title = "x", parentId = "RB-2" }, "bob"))["field"]!.GetValue<string>());
        await h.TaskAsync("RB", "Other", "bob");
        var nest = await h.Put("/tasks/RB-1", new { parentId = "RB-3", expectedVersion = 1 }, "bob");
        Assert.Equal((400, "parentId"), (nest.Code, nest["field"]!.GetValue<string>()));
        Assert.Equal(["RB-2"], (await h.Get("/tasks?parent=RB-1&assignee=&category=", "bob"))["items"]!.AsArray().Select(t => t!["ref"]!.GetValue<string>()));
        Assert.Equal(2, (await h.Get("/tasks?parent=none", "bob"))["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task Delete_NeedsTheVersionAndTheAdminRole_TheCleanupRemovesItForGood()
    {
        await using var h = await Start();
        var t = await h.TaskAsync("RB", "One", "bob");
        Assert.Equal(403, (await h.Delete("/tasks/RB-1?expectedVersion=1", "bob")).Code);
        Assert.Equal(409, (await h.Delete("/tasks/RB-1?expectedVersion=5", "ann")).Code);
        Assert.Equal(400, (await h.Delete("/tasks/RB-1", "ann")).Code);
        Assert.Equal(204, (await h.Delete("/tasks/RB-1?expectedVersion=1", "ann")).Code);
        Assert.Equal(404, (await h.Get("/tasks/RB-1", "ann")).Code);
        Assert.Equal(404, (await h.Get($"/tasks/{t["id"]}", "ann")).Code);
        Assert.Equal(0, (await h.Get("/tasks?project=RB&assignee=&category=", "ann"))["total"]!.GetValue<int>());
        Assert.Contains(h.Events, e => e.Type == "task:deleted");
        // the number is not reused
        Assert.Equal(2, (await h.TaskAsync("RB", "Two", "bob"))["number"]!.GetValue<int>());
        Assert.Equal(0, await h.Tasks.CleanupAsync());
        h.TheClock.Value = h.TheClock.Value.AddDays(31);
        Assert.Equal(1, await h.Tasks.CleanupAsync());
        Assert.Equal(0, await h.Tasks.CleanupAsync());
    }

    [Fact]
    public async Task Move_PutsACardWhereTheCallerSays_AndTheBoardReadsInThatOrder()
    {
        await using var h = await Start();
        for (var i = 1; i <= 4; i++) await h.TaskAsync("RB", $"t{i}", "bob");
        var progress = await h.StatusIdAsync("RB", "In progress");
        foreach (var r in new[] { "RB-1", "RB-2", "RB-3" })
            Assert.Equal(200, (await h.Post($"/tasks/{r}/move", new { statusId = progress }, "bob")).Code);
        // before RB-1: first; after RB-1: second
        await h.Post("/tasks/RB-3/move", new { statusId = progress, before = "RB-1" }, "bob");
        await h.Post("/tasks/RB-4/move", new { statusId = progress, after = "RB-3" }, "bob");
        var board = await h.Get("/projects/RB/board", "cy");
        var column = board["statuses"]!.AsArray().First(s => s!["id"]!.GetValue<string>() == progress)!;
        Assert.Equal(["RB-3", "RB-4", "RB-1", "RB-2"], column["items"]!.AsArray().Select(t => t!["ref"]!.GetValue<string>()));
        Assert.Equal(4, column["total"]!.GetValue<int>());
        var ranks = column["items"]!.AsArray().Select(t => t!["rank"]!.GetValue<string>()).ToList();
        Assert.Equal(ranks.Order(StringComparer.Ordinal), ranks);
        Assert.Equal(404, (await h.Get("/projects/RB/board/" + Guid.NewGuid(), "cy")).Code);
        var page = await h.Get($"/projects/RB/board/{progress}?size=3&page=2", "cy");
        Assert.Equal((4, 1), (page["total"]!.GetValue<int>(), page["items"]!.AsArray().Count));
        Assert.Equal("statusId", (await h.Post("/tasks/RB-1/move", new { statusId = "nope" }, "bob"))["field"]!.GetValue<string>());
        Assert.Equal(403, (await h.Post("/tasks/RB-1/move", new { statusId = progress }, "cy")).Code);
        // a move is an event with where it went
        var moved = h.Events.Where(e => e.Type == "task:moved").Last();
        Assert.Equal(progress, moved.Data["toStatusId"]);
    }

    [Fact]
    public async Task MovingToDone_SetsCompletedAt_AndMovingBackClearsIt()
    {
        await using var h = await Start();
        await h.TaskAsync("RB", "One", "bob");
        var done = await h.StatusIdAsync("RB", "Done");
        var moved = await h.Post("/tasks/RB-1/move", new { statusId = done }, "bob");
        Assert.Equal("2026-12-26T10:00:00.000Z", moved["completedAt"]!.GetValue<string>());
        var back = await h.Post("/tasks/RB-1/move", new { statusId = await h.StatusIdAsync("RB", "To do") }, "bob");
        Assert.Null(back["completedAt"]);
        Assert.Equal(3, back["version"]!.GetValue<int>());
    }

    [Fact]
    public async Task ManyCardsMoved_KeepAStrictOrder_EvenWhenTheRanksNeedARenumbering()
    {
        await using var h = await Start();
        for (var i = 1; i <= 3; i++) await h.TaskAsync("RB", $"t{i}", "bob");
        var progress = await h.StatusIdAsync("RB", "In progress");
        await h.Post("/tasks/RB-1/move", new { statusId = progress }, "bob");
        await h.Post("/tasks/RB-2/move", new { statusId = progress }, "bob");
        // always insert just after RB-1: the gap halves each time
        for (var i = 0; i < 30; i++)
        {
            var t = await h.TaskAsync("RB", $"n{i}", "bob");
            Assert.Equal(200, (await h.Post($"/tasks/{t["ref"]}/move", new { statusId = progress, after = "RB-1" }, "bob")).Code);
        }
        var items = (await h.Get($"/projects/RB/board/{progress}?size=100", "bob"))["items"]!.AsArray().Select(t => (Ref: t!["ref"]!.GetValue<string>(), Rank: t["rank"]!.GetValue<string>())).ToList();
        Assert.Equal(32, items.Count);
        Assert.Equal(items.Select(i => i.Rank).Distinct().Count(), items.Count);
        Assert.Equal(items.Select(i => i.Rank).Order(StringComparer.Ordinal), items.Select(i => i.Rank));
        Assert.Equal("RB-1", items[0].Ref);
        Assert.Equal("RB-2", items[^1].Ref);
    }

    [Fact]
    public async Task Bulk_ChangesEachTaskOnItsOwn_AFailureDoesNotStopTheOthers()
    {
        await using var h = await Start();
        await h.TaskAsync("RB", "One", "bob");
        await h.TaskAsync("RB", "Two", "bob");
        await h.ProjectAsync("OT", "ann", isPrivate: true);
        await h.TaskAsync("OT", "Hidden", "ann");
        var res = await h.Post("/tasks/bulk", new { refs = new[] { "RB-1", "RB-2", "OT-1", "RB-1", "ZZ-9" }, set = new { priority = "high", addAssignees = new[] { "cy" } } }, "bob");
        Assert.Equal(200, res.Code);
        Assert.Equal((2, 2), (res["succeeded"]!.GetValue<int>(), res["failed"]!.GetValue<int>() - 1));
        var results = res["results"]!.AsArray();
        Assert.Equal(4, results.Count);
        Assert.True(results[0]!["ok"]!.GetValue<bool>());
        Assert.Equal("high", results[0]!["task"]!["priority"]!.GetValue<string>());
        Assert.Equal(["not_found", "not_found"], results.Skip(2).Select(r => r!["error"]!.GetValue<string>()));
        Assert.Equal("set", (await h.Post("/tasks/bulk", new { refs = new[] { "RB-1" }, set = new { } }, "bob"))["field"]!.GetValue<string>());
        Assert.Equal("refs", (await h.Post("/tasks/bulk", new { refs = Array.Empty<string>(), set = new { priority = "low" } }, "bob"))["field"]!.GetValue<string>());
        Assert.Equal("refs", (await h.Post("/tasks/bulk", new { refs = Enumerable.Range(1, 201).Select(i => $"RB-{i}"), set = new { priority = "low" } }, "bob"))["field"]!.GetValue<string>());
        // a status change in a bulk is a move
        var done = await h.StatusIdAsync("RB", "Done");
        h.Events.Clear();
        await h.Post("/tasks/bulk", new { refs = new[] { "RB-1", "RB-2" }, set = new { statusId = done } }, "bob");
        Assert.Equal(2, h.Events.Count(e => e.Type == "task:moved"));
    }

    [Fact]
    public async Task Lists_FilterBySortAndPage_EverythingMatchedIsCounted()
    {
        await using var h = await Start();
        var bug = (await h.Post("/projects/RB/labels", new { name = "bug" }, "ann"))["id"]!.GetValue<string>();
        await h.TaskAsync("RB", "Login fails", "bob", new { priority = "high", assignees = new[] { "ann" }, labels = new[] { bug }, dueAt = "2026-12-25" });
        h.TheClock.Value = h.TheClock.Value.AddMinutes(1);
        await h.TaskAsync("RB", "Logout works", "bob", new { priority = "low", assignees = new[] { "bob" }, dueAt = "2026-12-26" });
        h.TheClock.Value = h.TheClock.Value.AddMinutes(1);
        await h.TaskAsync("RB", "Done thing", "bob", new { priority = "medium", dueAt = "2026-12-28", statusId = await h.StatusIdAsync("RB", "Done") });
        async Task<string[]> Refs(string query) => (await h.Get($"/tasks?{query}", "cy"))["items"]!.AsArray().Select(t => t!["ref"]!.GetValue<string>()).ToArray();
        Assert.Equal(["RB-3", "RB-2", "RB-1"], await Refs("sort=-updated"));
        Assert.Equal(["RB-1", "RB-2", "RB-3"], await Refs("sort=due"));
        Assert.Equal(["RB-3", "RB-2", "RB-1"], await Refs("sort=-due"));
        Assert.Equal(["RB-1"], await Refs("assignee=ann"));
        Assert.Equal(["RB-1"], await Refs("label=bug"));
        Assert.Equal(["RB-1"], await Refs("q=login%20fails"));
        Assert.Equal(["RB-1", "RB-2"], (await Refs("q=log")).Order());
        Assert.Equal(["RB-1"], await Refs("q=RB-1"));
        Assert.Equal(["RB-1"], await Refs("due=overdue&category=open"));
        Assert.Equal(["RB-2"], await Refs("due=today"));
        Assert.Equal(["RB-2", "RB-3"], (await Refs("due=week")).Order());
        Assert.Equal(["RB-3"], await Refs("category=done"));
        Assert.Equal(["RB-1", "RB-2"], (await Refs("category=open")).Order());
        Assert.Equal(["RB-1"], await Refs("priority=high"));
        Assert.Equal(["RB-3"], await Refs("status=Done"));
        Assert.Equal(["RB-1"], await Refs("reporter=bob&assignee=ann"));
        Assert.Equal(["RB-2"], await Refs("assignee=bob&due=today"));
        Assert.Empty(await Refs("assignee=ghost"));
        var page = await h.Get("/tasks?size=2&page=2&sort=number", "cy");
        Assert.Equal((3, 1), (page["total"]!.GetValue<int>(), page["items"]!.AsArray().Count));
        foreach (var bad in new[] { "sort=name", "sort=--created", "sort=%2Bcreated", "category=weird", "due=soon", "priority=huge", "size=101" })
            Assert.Equal(("invalid_field", 400), ((await h.Get($"/tasks?{bad}", "cy")).Error, (await h.Get($"/tasks?{bad}", "cy")).Code));
        Assert.Equal(404, (await h.Get("/tasks?project=ZZ", "cy")).Code);
    }

    [Fact]
    public async Task Comments_AreAddedEditedByTheirAuthorAndDeletedByAnAuthorOrAnAdmin_TheActivityRecordsThem()
    {
        await using var h = await Start();
        await h.TaskAsync("RB", "One", "bob");
        var c = await h.Post("/tasks/RB-1/comments", new { body = "First" }, "bob");
        Assert.Equal((201, "bob"), (c.Code, c["author"]!["name"]!.GetValue<string>()));
        var id = c["id"]!.GetValue<string>();
        Assert.Equal(403, (await h.Put($"/tasks/RB-1/comments/{id}", new { body = "Hacked" }, "ann")).Code);
        var edited = await h.Put($"/tasks/RB-1/comments/{id}", new { body = "Edited" }, "bob");
        Assert.Equal("Edited", edited["body"]!.GetValue<string>());
        Assert.NotNull(edited["editedAt"]);
        Assert.Equal(403, (await h.Post("/tasks/RB-1/comments", new { body = "x" }, "cy")).Code);
        Assert.Equal("body", (await h.Post("/tasks/RB-1/comments", new { body = "   " }, "bob"))["field"]!.GetValue<string>());
        Assert.Equal(204, (await h.Delete($"/tasks/RB-1/comments/{id}", "ann")).Code);
        // a deleted comment stays in the thread without its text
        var list = (await h.Get("/tasks/RB-1/comments", "cy")).Body!;
        Assert.Equal((1, null), (list["total"]!.GetValue<int>(), (string?)null));
        Assert.Null(list["items"]![0]!["body"]);
        Assert.NotNull(list["items"]![0]!["deletedAt"]);
        Assert.Equal(404, (await h.Delete($"/tasks/RB-1/comments/{id}", "ann")).Code);
        var kinds = (await h.Get("/tasks/RB-1/activity", "cy"))["items"]!.AsArray().Select(a => a!["kind"]!.GetValue<string>()).ToList();
        Assert.Equal(["comment_deleted", "comment_edited", "commented", "created"], kinds);
    }

    [Fact]
    public async Task Mentions_OnlyAccountsThatCanSeeTheProject_AndOnlyNewOnesAreChecked()
    {
        await using var h = await Start();
        await h.ProjectAsync("PRV", "ann", isPrivate: true);
        await h.TaskAsync("PRV", "secret", "ann");
        // bob is nobody here
        var bad = await h.Post("/tasks/PRV-1/comments", new { body = "hello @bob" }, "ann");
        Assert.Equal((400, "body"), (bad.Code, bad["field"]!.GetValue<string>()));
        // a name that is nobody is plain text
        Assert.Equal(201, (await h.Post("/tasks/PRV-1/comments", new { body = "hello @nobody-here" }, "ann")).Code);
        await h.TaskAsync("RB", "open", "bob");
        Assert.Equal(201, (await h.Post("/tasks/RB-1/comments", new { body = "@ann and @cy: look" }, "bob")).Code);
        Assert.Equal(2, (await h.Get("/my-work?kind=mentioned", "ann")).Body!["total"]!.GetValue<int>() + 1);
        // reading never marks anything read
        await h.Get("/tasks/RB-1", "ann");
        await h.Get("/tasks/RB-1/comments", "ann");
        Assert.Equal(1, (await h.Get("/my-work/count", "ann"))["totals"]!["mentioned"]!.GetValue<int>());
        var marked = await h.Post("/my-work/mentions/read", new { refs = new[] { "RB-1", "PRV-1" } }, "ann");
        Assert.Equal((1, 0), (marked["marked"]!.GetValue<int>(), marked["mentioned"]!.GetValue<int>()));
        Assert.Equal(0, (await h.Post("/my-work/mentions/read", new { all = true }, "ann"))["marked"]!.GetValue<int>());
        Assert.Equal("refs", (await h.Post("/my-work/mentions/read", new { }, "ann"))["field"]!.GetValue<string>());
        // cy still has his
        Assert.Equal(1, (await h.Get("/my-work/count", "cy"))["totals"]!["mentioned"]!.GetValue<int>());
    }

    [Fact]
    public async Task Watching_IsPerPerson_AndAnyReaderMayWatch()
    {
        await using var h = await Start();
        await h.TaskAsync("RB", "One", "bob");
        Assert.True((await h.Put("/tasks/RB-1/watch", new { }, "cy"))["watching"]!.GetValue<bool>());
        Assert.True((await h.Get("/tasks/RB-1", "cy"))["watching"]!.GetValue<bool>());
        Assert.False((await h.Delete("/tasks/RB-1/watch", "cy"))["watching"]!.GetValue<bool>());
        Assert.False((await h.Get("/tasks/RB-1", "cy"))["watching"]!.GetValue<bool>());
        // twice is fine
        Assert.Equal(200, (await h.Put("/tasks/RB-1/watch", new { }, "cy")).Code);
        Assert.Equal(200, (await h.Put("/tasks/RB-1/watch", new { }, "cy")).Code);
    }

    [Fact]
    public async Task People_AreThoseThatCanSeeTheProject_ByNameWithPaging()
    {
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann").Add("bob").Add("anna").Add("off", disabled: true).Add("nouse", [], []));
        await h.ProjectAsync("PRV", "ann", isPrivate: true, members: new[] { new { kind = "user", subjectId = "ann", role = "admin" }, new { kind = "user", subjectId = "anna", role = "viewer" } });
        var people = await h.Get("/people?project=PRV", "ann");
        Assert.Equal(["ann", "anna", "root"], people["items"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()));
        Assert.Equal(["ann", "anna"], (await h.Get("/people?project=PRV&q=AN", "ann"))["items"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()));
        Assert.Equal(404, (await h.Get("/people?project=PRV", "bob")).Code);
        Assert.Equal("project", (await h.Get("/people", "ann"))["field"]!.GetValue<string>());
    }

    [Fact]
    public async Task AServerWithoutSignIn_TheCallerIsTheSystem_WhoMayDoEverything()
    {
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann"));
        var made = await h.Post("/projects", new { key = "SYS", name = "System" }, null);
        Assert.Equal(201, made.Code);
        Assert.Equal(201, (await h.Post("/tasks", new { project = "SYS", title = "by nobody" }, null)).Code);
        Assert.Null((await h.Get("/tasks/SYS-1", null))["reporter"]);
    }
}

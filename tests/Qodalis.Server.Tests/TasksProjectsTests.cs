using System.Text.Json.Nodes;

namespace Qodalis.Server.Tests;

/// <summary>Projects, their members, workflow and labels through the API (ported from the Node <c>tasks-projects</c> tests).</summary>
public sealed class TasksProjectsTests
{
    private static Task<TasksApiHost> Start() => TasksApiHost.StartAsync(d => d.Add("ann").Add("bob").Add("cy").Add("nobody", [], []));

    [Fact]
    public async Task CreateAProject_DefaultStatuses_TheCreatorIsItsAdmin_KeyIsUnique()
    {
        await using var h = await Start();
        var made = await h.Post("/projects", new { key = "RB", name = "RateBell", description = "The app" }, "ann");
        Assert.Equal(201, made.Code);
        Assert.Equal(("RB", "RateBell", "The app", false, "admin", 1), (made["key"]!.GetValue<string>(), made["name"]!.GetValue<string>(), made["description"]!.GetValue<string>(), made["private"]!.GetValue<bool>(), made["role"]!.GetValue<string>(), made["version"]!.GetValue<int>()));
        var statuses = made["statuses"]!.AsArray().Select(s => (s!["name"]!.GetValue<string>(), s["category"]!.GetValue<string>())).ToList();
        Assert.Equal([("Backlog", "todo"), ("To do", "todo"), ("In progress", "active"), ("Review", "active"), ("Done", "done"), ("Cancelled", "done")], statuses);
        var again = await h.Post("/projects", new { key = "RB", name = "Other" }, "bob");
        Assert.Equal(409, again.Code);
        Assert.Equal("key_taken", again.Error);
        Assert.Equal("key", again["field"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("r")]
    [InlineData("rb")]
    [InlineData("1RB")]
    [InlineData("TOOLONGKEY01")]
    [InlineData("R-B")]
    public async Task AnInvalidKey_IsRefused(string key)
    {
        await using var h = await Start();
        var res = await h.Post("/projects", new { key, name = "x" }, "ann");
        Assert.Equal((400, "invalid_field", "key"), (res.Code, res.Error, res["field"]!.GetValue<string>()));
    }

    [Fact]
    public async Task WithoutTasksUse_EveryRouteIs403_AndTheAnswerNamesThePermission()
    {
        await using var h = await Start();
        var res = await h.Get("/projects", "nobody");
        Assert.Equal(403, res.Code);
        Assert.Equal("forbidden", res.Error);
        Assert.Equal("tasks:use", res["permission"]!.GetValue<string>());
    }

    [Fact]
    public async Task APrivateProject_IsNotFoundForThoseOutsideIt_ThePublicOneIsReadableByEveryone()
    {
        await using var h = await Start();
        await h.ProjectAsync("PRV", "ann", isPrivate: true);
        await h.ProjectAsync("PUB", "ann");
        Assert.Equal(404, (await h.Get("/projects/PRV", "bob")).Code);
        Assert.Equal(404, (await h.Get("/projects/ZZ", "bob")).Code);
        Assert.Equal("viewer", (await h.Get("/projects/PUB", "bob"))["role"]!.GetValue<string>());
        // a viewer reads but writes nothing
        var write = await h.Post("/tasks", new { project = "PUB", title = "x" }, "bob");
        Assert.Equal((403, "forbidden"), (write.Code, write.Error));
        // the list shows only what the caller sees
        Assert.Equal(["PUB"], (await h.Get("/projects", "bob"))["items"]!.AsArray().Select(p => p!["key"]!.GetValue<string>()));
        Assert.Equal(["PRV", "PUB"], (await h.Get("/projects", "ann"))["items"]!.AsArray().Select(p => p!["key"]!.GetValue<string>()).Order());
        // tasks:admin sees every project
        Assert.Equal(2, (await h.Get("/projects", "root"))["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task UpdateNeedsTheVersion_AStaleOneIs409WithTheCurrentProject()
    {
        await using var h = await Start();
        var project = await h.ProjectAsync("RB", "ann");
        var ok = await h.Put("/projects/RB", new { name = "New name", expectedVersion = project["version"]!.GetValue<int>() }, "ann");
        Assert.Equal(200, ok.Code);
        Assert.Equal(2, ok["version"]!.GetValue<int>());
        var stale = await h.Put("/projects/RB", new { name = "Again", expectedVersion = 1 }, "ann");
        Assert.Equal((409, "conflict"), (stale.Code, stale.Error));
        Assert.Equal("New name", stale["project"]!["name"]!.GetValue<string>());
        var missing = await h.Put("/projects/RB", new { name = "x" }, "ann");
        Assert.Equal((400, "expectedVersion"), (missing.Code, missing["field"]!.GetValue<string>()));
        Assert.Equal("key", (await h.Put("/projects/RB", new { key = "XX", expectedVersion = 2 }, "ann"))["field"]!.GetValue<string>());
    }

    [Fact]
    public async Task ArchivedProjects_AreReadOnly_UnarchiveBringsThemBack()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        Assert.True((await h.Post("/projects/RB/archive", null, "ann"))["archived"]!.GetValue<bool>());
        var write = await h.Post("/tasks", new { project = "RB", title = "x" }, "ann");
        Assert.Equal((409, "project_archived"), (write.Code, write.Error));
        Assert.Equal(0, (await h.Get("/projects", "ann"))["total"]!.GetValue<int>());
        Assert.Equal(1, (await h.Get("/projects?archived=all", "ann"))["total"]!.GetValue<int>());
        Assert.False((await h.Post("/projects/RB/unarchive", null, "ann"))["archived"]!.GetValue<bool>());
        Assert.Equal(201, (await h.Post("/tasks", new { project = "RB", title = "x" }, "ann")).Code);
        Assert.Equal("invalid_field", (await h.Get("/projects?archived=maybe", "ann")).Error);
    }

    [Fact]
    public async Task DeleteAProject_NeedsTasksAdminAndItsKeyAsConfirmation()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "t", "ann");
        Assert.Equal(403, (await h.Delete("/projects/RB?confirm=RB", "ann")).Code);
        var noConfirm = await h.Delete("/projects/RB", "root");
        Assert.Equal((400, "confirm"), (noConfirm.Code, noConfirm["field"]!.GetValue<string>()));
        Assert.Equal(204, (await h.Delete("/projects/RB?confirm=RB", "root")).Code);
        Assert.Equal(404, (await h.Get("/projects/RB", "ann")).Code);
        Assert.Equal(404, (await h.Get("/tasks/RB-1", "ann")).Code);
    }

    [Fact]
    public async Task Members_AreSetAsAWholeAndNeedAnAdmin_RolesDecideWhatACallerMayDo()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann", isPrivate: true);
        var set = await h.Put("/projects/RB/members", new { members = new object[]
        {
            new { kind = "user", subjectId = "ann", role = "admin" }, new { kind = "user", subjectId = "bob", role = "member" }, new { kind = "user", subjectId = "cy", role = "viewer" },
        } }, "ann");
        Assert.Equal(200, set.Code);
        Assert.Equal(3, set["total"]!.GetValue<int>());
        Assert.Equal("u-bob", set["items"]!.AsArray().First(m => m!["name"]!.GetValue<string>() == "bob")!["subjectId"]!.GetValue<string>());
        Assert.Equal(201, (await h.Post("/tasks", new { project = "RB", title = "by bob" }, "bob")).Code);
        Assert.Equal(403, (await h.Post("/tasks", new { project = "RB", title = "by cy" }, "cy")).Code);
        Assert.Equal(403, (await h.Put("/projects/RB/members", new { members = Array.Empty<object>() }, "bob")).Code);
        // a project keeps one admin
        var none = await h.Put("/projects/RB/members", new { members = new[] { new { kind = "user", subjectId = "bob", role = "member" } } }, "ann");
        Assert.Equal((400, "members"), (none.Code, none["field"]!.GetValue<string>()));
        var unknown = await h.Put("/projects/RB/members", new { members = new[] { new { kind = "user", subjectId = "ghost", role = "admin" } } }, "ann");
        Assert.Equal("members[0].subjectId", unknown["field"]!.GetValue<string>());
        // removed from the members: the project is gone for bob
        await h.Put("/projects/RB/members", new { members = new[] { new { kind = "user", subjectId = "ann", role = "admin" } } }, "ann");
        Assert.Equal(404, (await h.Get("/projects/RB", "bob")).Code);
    }

    [Fact]
    public async Task AGroupMember_GivesItsRoleToTheAccountsOfTheGroup()
    {
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann").Add("dee", ["it"]));
        await h.ProjectAsync("RB", "ann", isPrivate: true);
        await h.Put("/projects/RB/members", new { members = new object[] { new { kind = "user", subjectId = "ann", role = "admin" }, new { kind = "group", subjectId = "it", role = "member" } } }, "ann");
        Assert.Equal(201, (await h.Post("/tasks", new { project = "RB", title = "by dee" }, "dee")).Code);
    }

    [Fact]
    public async Task TheWorkflow_RenameReorderAddAndDeleteStatusesKeepingOneTodoAndOneDone()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        var added = await h.Post("/projects/RB/statuses", new { name = "QA", category = "active", color = "#AABBCC" }, "ann");
        Assert.Equal(201, added.Code);
        Assert.Equal("#aabbcc", added["color"]!.GetValue<string>());
        var taken = await h.Post("/projects/RB/statuses", new { name = "qa", category = "todo" }, "ann");
        Assert.Equal((409, "name_taken"), (taken.Code, taken.Error));
        var id = added["id"]!.GetValue<string>();
        Assert.Equal("Testing", (await h.Put($"/projects/RB/statuses/{id}", new { name = "Testing" }, "ann"))["name"]!.GetValue<string>());
        var all = (await h.Get("/projects/RB/statuses", "ann"))["items"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()).ToList();
        all.Reverse();
        Assert.Equal(all, (await h.Put("/projects/RB/statuses/order", new { ids = all }, "ann"))["items"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()));
        Assert.Equal("invalid_field", (await h.Put("/projects/RB/statuses/order", new { ids = all.Take(2) }, "ann")).Error);
        // not the last of its category
        var done = await h.StatusIdAsync("RB", "Done");
        var cancelled = await h.StatusIdAsync("RB", "Cancelled");
        Assert.Equal(204, (await h.Delete($"/projects/RB/statuses/{cancelled}?moveTo={done}", "ann")).Code);
        var last = await h.Delete($"/projects/RB/statuses/{done}?moveTo={id}", "ann");
        Assert.Equal((409, "last_of_category"), (last.Code, last.Error));
        var noMove = await h.Delete($"/projects/RB/statuses/{id}", "ann");
        Assert.Equal((400, "moveTo"), (noMove.Code, noMove["field"]!.GetValue<string>()));
        // a viewer or a member cannot change the workflow
        await h.ProjectAsync("OT", "bob");
        Assert.Equal(403, (await h.Post("/projects/OT/statuses", new { name = "X", category = "todo" }, "ann")).Code);
    }

    [Fact]
    public async Task DeletingAStatus_MovesItsTasksAndPublishesTheMoves()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        var review = await h.StatusIdAsync("RB", "Review");
        var todo = await h.StatusIdAsync("RB", "To do");
        await h.TaskAsync("RB", "one", "ann", new { statusId = review });
        await h.TaskAsync("RB", "two", "ann", new { statusId = review });
        h.Events.Clear();
        Assert.Equal(204, (await h.Delete($"/projects/RB/statuses/{review}?moveTo={todo}", "ann")).Code);
        var moved = h.Events.Where(e => e.Type == "task:moved").ToList();
        Assert.Equal(2, moved.Count);
        Assert.All(moved, e => Assert.Equal(todo, e.Data["toStatusId"]));
        Assert.Contains(h.Events, e => e.Type == "task:project-changed");
        var task = (await h.Get("/tasks/RB-1", "ann")).Body!;
        Assert.Equal("To do", task["status"]!["name"]!.GetValue<string>());
        Assert.Equal(2, task["version"]!.GetValue<int>());
    }

    [Fact]
    public async Task ChangingACategory_BumpsTheVersionsOfItsTasks_AndDoneSetsAndClearsCompletedAt()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        var progress = await h.StatusIdAsync("RB", "In progress");
        var task = await h.TaskAsync("RB", "one", "ann", new { statusId = progress });
        Assert.Equal(1, task["version"]!.GetValue<int>());
        // active -> todo: a category change that touches neither done nor completedAt still bumps the version (spec section 16)
        await h.Put($"/projects/RB/statuses/{progress}", new { category = "todo" }, "ann");
        Assert.Equal(2, (await h.Get("/tasks/RB-1", "ann"))["version"]!.GetValue<int>());
        // todo -> done sets completedAt
        await h.Put($"/projects/RB/statuses/{progress}", new { category = "done" }, "ann");
        var done = (await h.Get("/tasks/RB-1", "ann")).Body!;
        Assert.Equal(3, done["version"]!.GetValue<int>());
        Assert.NotNull(done["completedAt"]);
        await h.Put($"/projects/RB/statuses/{progress}", new { category = "active" }, "ann");
        var back = (await h.Get("/tasks/RB-1", "ann")).Body!;
        Assert.Equal(4, back["version"]!.GetValue<int>());
        Assert.Null(back["completedAt"]);
    }

    [Fact]
    public async Task Labels_AreAddedRenamedColouredAndDeleted_NamesAreUniqueIgnoringCase()
    {
        await using var h = await Start();
        await h.ProjectAsync("RB", "ann");
        var bug = await h.Post("/projects/RB/labels", new { name = "bug", color = "#FF0000" }, "ann");
        Assert.Equal((201, "#ff0000"), (bug.Code, bug["color"]!.GetValue<string>()));
        Assert.Equal("name_taken", (await h.Post("/projects/RB/labels", new { name = "BUG" }, "ann")).Error);
        Assert.Equal("invalid_field", (await h.Post("/projects/RB/labels", new { name = "x", color = "red" }, "ann")).Error);
        var id = bug["id"]!.GetValue<string>();
        Assert.Equal("defect", (await h.Put($"/projects/RB/labels/{id}", new { name = "defect" }, "ann"))["name"]!.GetValue<string>());
        var task = await h.TaskAsync("RB", "one", "ann", new { labels = new[] { id } });
        Assert.Equal("defect", task["labels"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(204, (await h.Delete($"/projects/RB/labels/{id}", "ann")).Code);
        Assert.Empty((await h.Get("/tasks/RB-1", "ann"))["labels"]!.AsArray());
        Assert.Equal(404, (await h.Delete($"/projects/RB/labels/{id}", "ann")).Code);
    }

    [Fact]
    public async Task ProjectCreationCanBeLimitedToAdmins()
    {
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann"), t => t.SetSettings(() => new Qodalis.Server.Plugin.Tasks.TasksSettings { AllowProjectCreation = "admins" }));
        Assert.Equal(403, (await h.Post("/projects", new { key = "RB", name = "x" }, "ann")).Code);
        Assert.Equal(201, (await h.Post("/projects", new { key = "RB", name = "x" }, "root")).Code);
    }

    [Fact]
    public async Task ListsAreProjectedAsItemsAndTotal_WithPaging()
    {
        await using var h = await Start();
        foreach (var key in new[] { "AA", "BB", "CC" }) await h.ProjectAsync(key, "ann");
        var page = await h.Get("/projects?size=2&page=2", "ann");
        Assert.Equal(3, page["total"]!.GetValue<int>());
        Assert.Single(page["items"]!.AsArray());
        Assert.Equal("invalid_field", (await h.Get("/projects?size=0", "ann")).Error);
        Assert.Equal("invalid_field", (await h.Get("/projects?page=x", "ann")).Error);
    }
}

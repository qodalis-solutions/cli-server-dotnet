using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Tasks;
using static Qodalis.Server.Tests.TasksTestSupport;

namespace Qodalis.Server.Tests;

/// <summary>
/// Spec section 18, second part: <c>startAt</c> takes the same words as <c>dueAt</c> (routes, tools, commands; the shared <c>dueTexts</c> vectors run against it), the status filter matches a
/// name ignoring case, spaces, dashes and underscores (one project and across projects, both stores, the commands' matcher), and every project answer says <c>member</c>.
/// Ported from the Node <c>tasks-s18-start-status-member</c> tests.
/// </summary>
public sealed class TasksStartStatusMemberTests
{
    private static string Marker(string day) => $"{day}T00:00:00.000Z";

    private static JsonArray Cases => TasksVectors.Section("dueTexts")["cases"]!.AsArray();

    // A start is an instant: an ISO date-time keeps its time of day, so those cases answer the instant instead of the day
    private static bool HasTime(string text) => Regex.IsMatch(text, @"^\s*\d{4}-\d{2}-\d{2}[T ]\d");

    [Fact]
    public async Task StartAt_ResolvesEveryDueTextsCaseLikeDueAt_ADateTimeStaysTheInstantItNames()
    {
        foreach (var zone in Cases.Select(c => c!["timeZone"]!.GetValue<string>()).Distinct())
        {
            await using var h = await TasksApiHost.StartAsync(d => d.Add("ann"), t => t.SetTimeZone(zone));
            foreach (var c in Cases.Where(x => x!["timeZone"]!.GetValue<string>() == zone))
            {
                h.TheClock.Value = DateTimeOffset.Parse(c!["now"]!.GetValue<string>(), CultureInfo.InvariantCulture);
                var label = $"{zone} {c["now"]} {c["text"]!.ToJsonString()}";
                var text = c["text"]!.GetValue<string>();
                if (c["error"] != null)
                {
                    var thrown = Assert.Throws<TasksException>(() => h.Tasks.ResolveStartAt(JsonValue.Create(text)));
                    Assert.True(thrown.Code == "invalid_field" && thrown.Field == "startAt", label);
                }
                else if (HasTime(text)) Assert.True(TasksRules.ParseDateText(text.Trim()) == h.Tasks.ResolveStartAt(JsonValue.Create(text)), label);
                else Assert.True(Marker(c["day"]!.GetValue<string>()) == h.Tasks.ResolveStartAt(JsonValue.Create(text)), label);
            }
        }
    }

    [Fact]
    public async Task StartAt_NullClears_AValueThatIsNotTextIsRefused()
    {
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann"));
        Assert.Null(h.Tasks.ResolveStartAt(null));
        foreach (var v in new JsonNode[] { JsonValue.Create(5), JsonValue.Create(true), new JsonObject(), new JsonArray() })
            Assert.Throws<TasksException>(() => h.Tasks.ResolveStartAt(v));
    }

    // 2026-12-27 is a Sunday in UTC
    private static async Task<StoreHost> StartAsync(string store, Action<TestTasksDirectory>? accounts = null)
    {
        var s = await StoreHost.StartAsync(store, accounts ?? (d => d.Add("ann")), t => t.SetTimeZone("UTC"), null, DateTimeOffset.Parse("2026-12-27T10:00:00Z", CultureInfo.InvariantCulture));
        await s.Host.ProjectAsync("RB", "ann");
        return s;
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task PostAndPut_TakeAWord_AnInstantStaysAnInstant_NullClears_NoneIsRefused(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        var created = await h.Post("/tasks", new { project = "RB", title = "a", startAt = " Tomorrow " }, "ann");
        Assert.Equal((201, Marker("2026-12-28")), (created.Code, created["startAt"]!.GetValue<string>()));
        var reference = created["ref"]!.GetValue<string>();
        var put = await h.Put($"/tasks/{reference}", new { expectedVersion = created["version"]!.GetValue<int>(), startAt = "FRI", dueAt = "+2w" }, "ann");
        Assert.Equal(200, put.Code);
        Assert.Equal((Marker("2027-01-01"), Marker("2027-01-10")), (put["startAt"]!.GetValue<string>(), put["dueAt"]!.GetValue<string>()));
        var instant = await h.Put($"/tasks/{reference}", new { expectedVersion = put["version"]!.GetValue<int>(), startAt = "2026-12-30T08:15:00Z" }, "ann");
        Assert.Equal((200, "2026-12-30T08:15:00.000Z"), (instant.Code, instant["startAt"]!.GetValue<string>()));
        var version = instant["version"]!.GetValue<int>();
        foreach (var startAt in new[] { "none", "clear", "-", "someday", "" })
        {
            var bad = await h.Put($"/tasks/{reference}", new { expectedVersion = version, startAt }, "ann");
            Assert.True(bad.Code == 400, startAt);
            Assert.Equal(("invalid_field", "startAt"), (bad.Error, bad["field"]!.GetValue<string>()));
        }
        var cleared = await h.Put($"/tasks/{reference}", "{\"expectedVersion\":" + version + ",\"startAt\":null}", "ann");
        Assert.Equal(200, cleared.Code);
        Assert.Null(cleared["startAt"]);
    }

    [Fact]
    public async Task AStartWordAfterTheDueDay_IsStillRefusedByDay()
    {
        await using var s = await StartAsync("memory");
        var res = await s.Host.Post("/tasks", new { project = "RB", title = "a", startAt = "tomorrow", dueAt = "today" }, "ann");
        Assert.Equal(400, res.Code);
        Assert.Equal("startAt", res["field"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task TasksCreateAndTasksUpdate_TakeAWordAndNull(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        var created = await CallToolAsync(h, "ann", "tasks_create", new { project = "RB", title = "a", startAt = "mon" });
        Assert.False(created.IsError, created.Text);
        Assert.Equal(Marker("2026-12-28"), created.Structured!["startAt"]!.GetValue<string>());
        var reference = created.Structured["ref"]!.GetValue<string>();
        var updated = await CallToolAsync(h, "ann", "tasks_update", new { @ref = reference, startAt = "+3d" });
        Assert.Equal(Marker("2026-12-30"), updated.Structured!["startAt"]!.GetValue<string>());
        var versioned = await CallToolAsync(h, "ann", "tasks_update", new { @ref = reference, startAt = "sat", expectedVersion = updated.Structured["version"]!.GetValue<int>() });
        Assert.Equal(Marker("2027-01-02"), versioned.Structured!["startAt"]!.GetValue<string>());
        var bad = await CallToolAsync(h, "ann", "tasks_update", new { @ref = reference, startAt = "none" });
        Assert.True(bad.IsError);
        Assert.Equal(("invalid_field", "startAt"), (bad.Structured!["error"]!.GetValue<string>(), bad.Structured["field"]!.GetValue<string>()));
        var cleared = await CallToolAsync(h, "ann", "tasks_update", new JsonObject { ["ref"] = reference, ["startAt"] = null });
        Assert.Null(cleared.Structured!["startAt"]);
        var again = await CallToolAsync(h, "ann", "tasks_update", new { @ref = reference, startAt = "2026-12-31", expectedVersion = cleared.Structured["version"]!.GetValue<int>() });
        Assert.Equal(Marker("2026-12-31"), again.Structured!["startAt"]!.GetValue<string>());
        var clearedVersioned = await CallToolAsync(h, "ann", "tasks_update", new JsonObject { ["ref"] = reference, ["startAt"] = null, ["expectedVersion"] = again.Structured["version"]!.GetValue<int>() });
        Assert.Null(clearedVersioned.Structured!["startAt"]);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task TodoAddStartAndTodoEditStart_PassTheTextThrough_TheClearWordsClear(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        var add = await RunAsync(h, "ann", "todo add Plan -p RB --start tomorrow --json");
        Assert.True(add.ExitCode == 0, add.Text);
        var task = add.Json!;
        Assert.Equal(Marker("2026-12-28"), task["startAt"]!.GetValue<string>());
        var reference = task["ref"]!.GetValue<string>();
        var edit = await RunAsync(h, "ann", $"todo edit {reference} --start +3d --json");
        Assert.True(edit.ExitCode == 0, edit.Text);
        Assert.Equal(Marker("2026-12-30"), edit.Json!["startAt"]!.GetValue<string>());
        var cleared = await RunAsync(h, "ann", $"todo edit {reference} --start none --json");
        Assert.True(cleared.ExitCode == 0, cleared.Text);
        Assert.Null(cleared.Json!["startAt"]);
        Assert.Equal(1, (await RunAsync(h, "ann", $"todo edit {reference} --start someday")).ExitCode);
        var noClearOnAdd = await RunAsync(h, "ann", "todo add Other -p RB --start none --json");
        Assert.True(noClearOnAdd.ExitCode == 0, noClearOnAdd.Text);
        Assert.Null(noClearOnAdd.Json!["startAt"]);
    }

    // ---- the status filter

    private static readonly string[] Variants = ["In progress", "in-progress", "IN_PROGRESS", "in  progress", " In - Progress ", "in_progress"];

    private static async Task<StoreHost> StartStatusAsync(string store)
    {
        var s = await StoreHost.StartAsync(store, d => d.Add("ann").Add("bob"), t => t.SetTimeZone("UTC"));
        var h = s.Host;
        await h.ProjectAsync("RB", "ann");
        await h.ProjectAsync("QA", "ann");
        await h.TaskAsync("RB", "rb progress", "ann", new { statusId = await h.StatusIdAsync("RB", "In progress"), assignees = new[] { "ann" } });
        await h.TaskAsync("QA", "qa progress", "ann", new { statusId = await h.StatusIdAsync("QA", "In progress"), assignees = new[] { "ann" } });
        await h.TaskAsync("RB", "rb review", "ann", new { statusId = await h.StatusIdAsync("RB", "Review"), assignees = new[] { "ann" } });
        await h.TaskAsync("QA", "qa todo", "ann", new { assignees = new[] { "ann" } });
        return s;
    }

    private static string[] Titles(JsonNode body) => [.. body["items"]!.AsArray().Select(t => t!["title"]!.GetValue<string>()).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task TheStatusFilter_FindsTheStatusByAnySpelling_AcrossProjectsAndInOne(string store)
    {
        await using var s = await StartStatusAsync(store);
        var h = s.Host;
        foreach (var status in Variants)
        {
            var across = await h.Get($"/tasks?status={Uri.EscapeDataString(status)}", "ann");
            Assert.Equal(200, across.Code);
            Assert.True(new[] { "qa progress", "rb progress" }.SequenceEqual(Titles(across.Body!)), status);
            Assert.True(across["total"]!.GetValue<int>() == 2, status);
            var one = await h.Get($"/tasks?project=RB&status={Uri.EscapeDataString(status)}", "ann");
            Assert.True(new[] { "rb progress" }.SequenceEqual(Titles(one.Body!)), status);
        }
        foreach (var status in new[] { "inprogress", "in-progres" }) Assert.True((await h.Get($"/tasks?status={status}", "ann"))["total"]!.GetValue<int>() == 0, status);
        Assert.Equal(0, (await h.Get("/tasks?status=done", "ann"))["total"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task AStatusId_StillMatchesExactly(string store)
    {
        await using var s = await StartStatusAsync(store);
        var h = s.Host;
        var id = await h.StatusIdAsync("RB", "In progress");
        var res = await h.Get($"/tasks?status={id}", "ann");
        Assert.Equal(["rb progress"], Titles(res.Body!));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task TheToolTasksListAndTheCommandTodoLsStatus_TakeTheSameSpellings(string store)
    {
        await using var s = await StartStatusAsync(store);
        var h = s.Host;
        foreach (var status in Variants)
        {
            var r = await CallToolAsync(h, "ann", "tasks_list", new { status });
            Assert.True(r.Structured!["total"]!.GetValue<int>() == 2, status);
        }
        foreach (var status in new[] { "in-progress", "IN_PROGRESS", "in_progress", "\"In progress\"" })
        {
            var r = await RunAsync(h, "ann", $"todo ls --status {status} --json");
            Assert.True(r.ExitCode == 0, $"{status}: {r.Text}");
            Assert.True(new[] { "qa progress", "rb progress" }.SequenceEqual(Titles(r.Json!)), status);
        }
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task MovesByName_UseTheSameMatcherAsTheFilter(string store)
    {
        await using var s = await StartStatusAsync(store);
        var h = s.Host;
        var r = await RunAsync(h, "ann", "todo move RB-1 TO-DO");
        Assert.True(r.ExitCode == 0, r.Text);
        // `inprogress` is not "In progress" for a command either: one matcher
        Assert.Equal(1, (await RunAsync(h, "ann", "todo move RB-1 inprogress")).ExitCode);
        Assert.Equal("To do", (await h.Get("/tasks/RB-1", "ann"))["status"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void OneMatcher_TheCommandsAndTheStoresShareIt()
    {
        Assert.Equal("in progress", TasksRules.LooseName(" In - Progress "));
        Assert.Equal("in progress", TasksActions.LooseName("IN__PROGRESS"));
        Assert.NotEqual(TasksRules.LooseName("inprogress"), TasksRules.LooseName("In progress"));
    }

    // ---- member

    private static async Task<TasksApiHost> StartMemberAsync()
    {
        var h = await TasksApiHost.StartAsync(d => d.Add("ann").Add("cy").Add("boss", [], ["tasks:admin"]).Add("grp", ["grps"]));
        await h.ProjectAsync("PRIV", "ann", isPrivate: true);
        await h.ProjectAsync("PUB", "ann");
        return h;
    }

    [Fact]
    public async Task Member_IsTrueForAnAccountInTheList_FalseForOneThatOnlySeesTheProject_FalseForTasksAdminOutsideTheList()
    {
        await using var h = await StartMemberAsync();
        async Task<Dictionary<string, string>> Roles(string who) =>
            (await h.Get("/projects", who))["items"]!.AsArray().ToDictionary(p => p!["key"]!.GetValue<string>(), p => $"{p!["role"]!.GetValue<string>()}/{p["member"]!.GetValue<bool>().ToString().ToLowerInvariant()}");
        Assert.Equal(new Dictionary<string, string> { ["PRIV"] = "admin/true", ["PUB"] = "admin/true" }, await Roles("ann"));
        // cy sees only the public one, as a viewer, without being a member
        Assert.Equal(new Dictionary<string, string> { ["PUB"] = "viewer/false" }, await Roles("cy"));
        // tasks:admin has the role admin on everything, is in no list
        Assert.Equal(new Dictionary<string, string> { ["PRIV"] = "admin/false", ["PUB"] = "admin/false" }, await Roles("boss"));
        var boss = await h.Get("/projects/PRIV", "boss");
        Assert.Equal(("admin", false), (boss["role"]!.GetValue<string>(), boss["member"]!.GetValue<bool>()));
        var cy = await h.Get("/projects/PUB", "cy");
        Assert.Equal(("viewer", false), (cy["role"]!.GetValue<string>(), cy["member"]!.GetValue<bool>()));
        var ann = await h.Get("/projects/PRIV", "ann");
        Assert.Equal(("admin", true), (ann["role"]!.GetValue<string>(), ann["member"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task AGroupInTheList_MakesItsAccountsMembers_TheOtherAnswersCarryItToo()
    {
        await using var h = await StartMemberAsync();
        Assert.Equal(200, (await h.Put("/projects/PRIV/members", new { members = new object[] { new { kind = "user", subjectId = "ann", role = "admin" }, new { kind = "group", subjectId = "grps", role = "member" } } }, "ann")).Code);
        var grp = await h.Get("/projects/PRIV", "grp");
        Assert.Equal(("member", true), (grp["role"]!.GetValue<string>(), grp["member"]!.GetValue<bool>()));
        var created = await h.Post("/projects", new { key = "NEW", name = "New" }, "ann");
        Assert.Equal((201, true), (created.Code, created["member"]!.GetValue<bool>()));
        var updated = await h.Put("/projects/NEW", new { expectedVersion = created["version"]!.GetValue<int>(), name = "Newer" }, "boss");
        Assert.Equal((200, "admin", false), (updated.Code, updated["role"]!.GetValue<string>(), updated["member"]!.GetValue<bool>()));
        var archived = await h.Post("/projects/NEW/archive", null, "ann");
        Assert.Equal((200, true), (archived.Code, archived["member"]!.GetValue<bool>()));
        // archive asked again: the project as it is, with member
        Assert.True((await h.Post("/projects/NEW/archive", null, "boss"))["member"]!.GetValue<bool>() == false);
        Assert.True((await h.Post("/projects/NEW/unarchive", null, "ann"))["member"]!.GetValue<bool>());
    }

    [Fact]
    public async Task TheConflictBody_CarriesMemberNextToRole()
    {
        await using var h = await StartMemberAsync();
        var stale = await h.Put("/projects/PUB", new { expectedVersion = 99, name = "x" }, "ann");
        Assert.Equal(409, stale.Code);
        Assert.Equal(("admin", true), (stale["project"]!["role"]!.GetValue<string>(), stale["project"]!["member"]!.GetValue<bool>()));
        var staleBoss = await h.Put("/projects/PUB", new { expectedVersion = 99, name = "x" }, "boss");
        Assert.Equal(409, staleBoss.Code);
        Assert.Equal(("admin", false), (staleBoss["project"]!["role"]!.GetValue<string>(), staleBoss["project"]!["member"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task TheProjectsTool_CarriesMemberNextToRole()
    {
        await using var h = await StartMemberAsync();
        var r = await CallToolAsync(h, "boss", "tasks_projects");
        Assert.False(r.IsError, r.Text);
        var items = r.Structured!["items"]!.AsArray().Select(p => $"{p!["key"]}:{p["role"]}:{p["member"]!.GetValue<bool>().ToString().ToLowerInvariant()}").Order(StringComparer.Ordinal);
        Assert.Equal(["PRIV:admin:false", "PUB:admin:false"], items);
        var ann = await CallToolAsync(h, "ann", "tasks_projects");
        Assert.Equal(["PRIV:admin:true", "PUB:admin:true"], ann.Structured!["items"]!.AsArray().Select(p => $"{p!["key"]}:{p["role"]}:{p["member"]!.GetValue<bool>().ToString().ToLowerInvariant()}").Order(StringComparer.Ordinal));
    }
}

using Qodalis.Server.Plugin.Tasks;

namespace Qodalis.Server.Tests;

/// <summary>The store contract of the tasks plugin, run on the in-memory store and on the EF Core store (SQLite).</summary>
public abstract class TasksStoreContract : IAsyncLifetime
{
    protected ITasksStore Store { get; private set; } = null!;

    protected abstract Task<ITasksStore> MakeAsync();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    public async Task InitializeAsync() => Store = await MakeAsync();

    public async Task DisposeAsync() => await CleanupAsync();

    protected static string At(int minutes) => new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero).AddMinutes(minutes).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    protected static ProjectRecord Project(string key = "RB", bool isPrivate = false) => new() { Id = $"p-{key}", Key = key, Name = $"Project {key}", Private = isPrivate, CreatedAt = At(0), UpdatedAt = At(0) };

    protected static List<StatusRecord> Statuses(string projectId) =>
    [
        new($"{projectId}-todo", projectId, "To do", "todo", 0, null), new($"{projectId}-doing", projectId, "Doing", "active", 1, "#aabbcc"), new($"{projectId}-done", projectId, "Done", "done", 2, null),
    ];

    protected async Task<ProjectRecord> MakeProjectAsync(string key = "RB", bool isPrivate = false, params MemberRecord[] members)
    {
        var p = Project(key, isPrivate);
        await Store.CreateProjectAsync(p, Statuses(p.Id), members);
        return p;
    }

    protected static NewTask NewTask(string projectId, string id, string title = "Task", string? status = null, int minute = 1, Func<TaskRecord, TaskRecord>? more = null)
    {
        var t = new TaskRecord { Id = id, ProjectId = projectId, Title = title, StatusId = status ?? $"{projectId}-todo", CreatedAt = At(minute), UpdatedAt = At(minute), ReporterId = "ann" };
        return new NewTask { Task = more?.Invoke(t) ?? t, Activity = [new ActivityRecord($"a-{id}", id, "ann", At(minute), "created", null, null, null)], Watchers = ["ann"] };
    }

    protected static NewTask Dedupe(NewTask n, bool on) => new() { Task = n.Task, Rank = n.Rank, Activity = n.Activity, Watchers = n.Watchers, Mentions = n.Mentions, DedupeBySourceRef = on };

    protected static TaskChange Change(string now, Action<Func<TaskChange>>? _ = null) => new() { Now = now };

    protected static readonly TasksPageRequest First = new(1, 50);

    [SkippableFact]
    public async Task Projects_KeyIsUnique_VersionGuardsUpdates_DeleteTakesEverythingWithIt()
    {
        var p = await MakeProjectAsync("RB", false, new MemberRecord("p-RB", "user", "ann", "admin"));
        await Assert.ThrowsAsync<KeyTakenException>(() => Store.CreateProjectAsync(Project("RB") with { Id = "other" }, Statuses("other"), []));
        Assert.Equal("RB", (await Store.GetProjectByKeyAsync("RB"))!.Key);
        Assert.Equal(p.Id, (await Store.GetProjectByIdAsync(p.Id))!.Id);
        Assert.Null(await Store.GetProjectByKeyAsync("rb"));
        var changed = await Store.UpdateProjectAsync(p.Id, 1, new ProjectPatch { Name = "New", Private = true }, At(5));
        Assert.True(changed.Ok);
        Assert.Equal((2, "New", true, At(5)), (changed.Value!.Version, changed.Value.Name, changed.Value.Private, changed.Value.UpdatedAt));
        var stale = await Store.UpdateProjectAsync(p.Id, 1, new ProjectPatch { Name = "Late" }, At(6));
        Assert.Equal(("conflict", "New"), (stale.Reason, stale.Current!.Name));
        Assert.Equal("not_found", (await Store.UpdateProjectAsync("zz", 1, new ProjectPatch(), At(6))).Reason);
        await Store.CreateTaskAsync(NewTask(p.Id, "t1"), At(7));
        await Store.DeleteProjectAsync(p.Id);
        Assert.Null(await Store.GetProjectByIdAsync(p.Id));
        Assert.Null(await Store.GetTaskByIdAsync("t1"));
        Assert.Empty(await Store.ListStatusesAsync(p.Id));
        Assert.Empty(await Store.GetMembersAsync(p.Id));
    }

    [SkippableFact]
    public async Task TheStatusNameFilter_IgnoresCase_AndTreatsSpacesDashesAndUnderscoresAsOneSeparator_OnTheStoredNameToo()
    {
        // The commands' matcher (spec section 18): `in-progress`, `IN_PROGRESS` and `in  progress` are "In progress"; `inprogress` is not; one statement on every database
        ProjectRecord Make(string key) => Project(key);
        List<StatusRecord> Named(string projectId, params string[] names) => [.. names.Select((n, i) => new StatusRecord($"{projectId}-{i}", projectId, n, i == 0 ? "todo" : i == names.Length - 1 ? "done" : "active", i, null))];
        var rb = Make("RB");
        var qa = Make("QA");
        await Store.CreateProjectAsync(rb, Named(rb.Id, "To do", "In progress", "Ready-for QA", "Code  review", "Done"), []);
        await Store.CreateProjectAsync(qa, Named(qa.Id, "To do", "In Progress", "Done"), []);
        await Store.CreateTaskAsync(NewTask(rb.Id, "a", minute: 1, status: $"{rb.Id}-1"), At(1));
        await Store.CreateTaskAsync(NewTask(qa.Id, "b", minute: 2, status: $"{qa.Id}-1"), At(2));
        await Store.CreateTaskAsync(NewTask(rb.Id, "c", minute: 3, status: $"{rb.Id}-2"), At(3));
        await Store.CreateTaskAsync(NewTask(rb.Id, "d", minute: 4, status: $"{rb.Id}-3"), At(4));
        await Store.CreateTaskAsync(NewTask(rb.Id, "e", minute: 5, status: $"{rb.Id}-0"), At(5));
        TaskQuery Q(Action<TaskQuery> set)
        {
            var q = new TaskQuery { Scope = AccessScope.Everyone, Sort = new TasksSortSpec("created", false), Paging = new TasksPageRequest(1, 50), StartOfToday = "2026-12-26T00:00:00.000Z", EndOfToday = "2026-12-27T00:00:00.000Z", EndOfWeek = "2027-01-02T00:00:00.000Z" };
            set(q);
            return q;
        }
        static bool Same(string[] expected, string[] actual) => expected.SequenceEqual(actual);
        async Task<string[]> Ids(Action<TaskQuery> set) => [.. (await Store.ListTasksAsync(Q(set))).Items.Select(r => r.Task.Id)];
        foreach (var name in new[] { "In progress", "in-progress", "IN_PROGRESS", "in  progress", " In - Progress ", "in_progress", "IN-_-PROGRESS" })
        {
            Assert.True(Same(new[] { "a", "b" }, await Ids(q => q.StatusName = name)), name);
            Assert.True(Same(new[] { "a" }, await Ids(q => { q.StatusName = name; q.ProjectId = rb.Id; })), name);
        }
        foreach (var name in new[] { "inprogress", "in-progres", "progress", "in progress x", "-" }) Assert.Empty(await Ids(q => q.StatusName = name));
        // the stored name has separators too
        foreach (var name in new[] { "ready for qa", "READY_FOR_QA", "Ready-for-QA" }) Assert.True(Same(new[] { "c" }, await Ids(q => q.StatusName = name)), name);
        foreach (var name in new[] { "code review", "CODE-REVIEW", "code_review" }) Assert.True(Same(new[] { "d" }, await Ids(q => q.StatusName = name)), name);
        Assert.Equal(["e"], await Ids(q => q.StatusName = "to-DO"));
        // an id matches exactly, and not by the name path
        Assert.Equal(["a"], await Ids(q => q.StatusId = $"{rb.Id}-1"));
    }

    [SkippableFact]
    public async Task ListProjects_ShowsWhatTheScopeSees_WithTheirCounts()
    {
        await MakeProjectAsync("PUB");
        await MakeProjectAsync("PRV", true, new MemberRecord("p-PRV", "user", "ann", "member"), new MemberRecord("p-PRV", "group", "it", "viewer"));
        await Store.CreateTaskAsync(NewTask("p-PUB", "t1"), At(1));
        await Store.CreateTaskAsync(NewTask("p-PUB", "t2", status: "p-PUB-done"), At(2));
        ProjectListQuery Q(AccessScope scope, string archived = "false") => new(scope, archived, null, First);
        Assert.Equal(["PRV", "PUB"], (await Store.ListProjectsAsync(Q(AccessScope.Everyone))).Items.Select(r => r.Project.Key));
        Assert.Equal(["PUB"], (await Store.ListProjectsAsync(Q(AccessScope.Of("bob", [])))).Items.Select(r => r.Project.Key));
        Assert.Equal(["PRV", "PUB"], (await Store.ListProjectsAsync(Q(AccessScope.Of("ann", [])))).Items.Select(r => r.Project.Key));
        Assert.Equal(["PRV", "PUB"], (await Store.ListProjectsAsync(Q(AccessScope.Of("bob", ["IT"])))).Items.Select(r => r.Project.Key));
        var pub = (await Store.ListProjectsAsync(Q(AccessScope.Everyone))).Items.First(r => r.Project.Key == "PUB");
        Assert.Equal((2, 1), (pub.TaskCount, pub.OpenCount));
        Assert.Equal(["PUB"], (await Store.ListProjectsAsync(new ProjectListQuery(AccessScope.Everyone, "all", "pub", First))).Items.Select(r => r.Project.Key));
        Assert.Equal(0, (await Store.ListProjectsAsync(Q(AccessScope.Everyone, "true"))).Total);
    }

    [SkippableFact]
    public async Task CreateTask_NumbersAreConsecutive_TheRankIsAtTheEndOfTheColumn_AFailedInsertTakesNoNumber()
    {
        var p = await MakeProjectAsync();
        var a = await Store.CreateTaskAsync(NewTask(p.Id, "a"), At(1));
        var b = await Store.CreateTaskAsync(NewTask(p.Id, "b", minute: 2), At(2));
        Assert.Equal((1, 2, 1), (a.Number, b.Number, a.Version));
        Assert.True(string.CompareOrdinal(a.Rank, b.Rank) < 0);
        await Assert.ThrowsAsync<StatusGoneException>(() => Store.CreateTaskAsync(NewTask(p.Id, "c", status: "nope"), At(3)));
        Assert.Equal(3, (await Store.CreateTaskAsync(NewTask(p.Id, "d", minute: 4), At(4))).Number);
        Assert.Equal(["ann"], await Store.ListWatchersAsync("a"));
        Assert.Equal(1, (await Store.ListActivityAsync("a", First)).Total);
    }

    [SkippableFact]
    public async Task Lists_AreFilteredSortedAndPaged_ByTheScopeToo()
    {
        var p = await MakeProjectAsync("RB");
        var secret = await MakeProjectAsync("SEC", true, new MemberRecord("p-SEC", "user", "ann", "admin"));
        await Store.CreateTaskAsync(NewTask(p.Id, "t1", "Login fails", minute: 1, more: t => t with { Priority = "high", DueAt = "2026-12-25T00:00:00.000Z", Assignees = ["ann"] }), At(1));
        await Store.CreateTaskAsync(NewTask(p.Id, "t2", "Logout works", minute: 2, more: t => t with { Priority = "low", DueAt = "2026-12-27T00:00:00.000Z", Assignees = ["bob"] }), At(2));
        await Store.CreateTaskAsync(NewTask(p.Id, "t3", "Done thing", status: $"{p.Id}-done", minute: 3, more: t => t with { Priority = "medium" }), At(3));
        await Store.CreateTaskAsync(NewTask(secret.Id, "s1", "Secret", minute: 4), At(4));
        TaskQuery Q(AccessScope scope, Action<TaskQuery>? set = null, string sort = "created", bool desc = false, int page = 1, int size = 50)
        {
            var q = new TaskQuery { Scope = scope, Sort = new TasksSortSpec(sort, desc), Paging = new TasksPageRequest(page, size), StartOfToday = "2026-12-26T00:00:00.000Z", EndOfToday = "2026-12-27T00:00:00.000Z", EndOfWeek = "2027-01-02T00:00:00.000Z" };
            set?.Invoke(q);
            return q;
        }
        async Task<string[]> Ids(TaskQuery q) => [.. (await Store.ListTasksAsync(q)).Items.Select(r => r.Task.Id)];
        var all = AccessScope.Everyone;
        Assert.Equal(["t1", "t2", "t3", "s1"], await Ids(Q(all)));
        Assert.Equal(["s1", "t3", "t2", "t1"], await Ids(Q(all, desc: true)));
        Assert.Equal(["t1", "t2", "t3", "s1"], await Ids(Q(AccessScope.Of("ann", []))));
        Assert.Equal(["t1", "t2", "t3"], await Ids(Q(AccessScope.Of("bob", []))));
        Assert.Equal(["t1"], await Ids(Q(all, q => q.AssigneeId = "ann")));
        Assert.Equal(["t1", "t2", "s1"], await Ids(Q(all, q => q.Category = "open")));
        Assert.Equal(["t3"], await Ids(Q(all, q => q.Category = "done")));
        Assert.Equal(["t3"], await Ids(Q(all, q => q.StatusName = "DONE")));
        Assert.Equal(["t1"], await Ids(Q(all, q => q.Due = "overdue")));
        Assert.Equal(["t2"], await Ids(Q(all, q => q.Due = "week")));
        Assert.Equal(["t3", "s1"], await Ids(Q(all, q => q.Due = "none")));
        Assert.Equal(["t1", "t2"], await Ids(Q(all, q => q.Q = "LOG")));
        Assert.Equal(["t1"], await Ids(Q(all, q => { q.Q = "RB-1"; q.QRef = ("RB", 1); })));
        Assert.Empty(await Ids(Q(all, q => q.Q = "100%")));
        Assert.Empty(await Ids(Q(all, q => q.Q = "_ogin")));
        // due: the tasks without a day sort last in both directions
        Assert.Equal(["t1", "t2"], (await Ids(Q(all, sort: "due"))).Take(2));
        Assert.Equal(["t2", "t1"], (await Ids(Q(all, sort: "due", desc: true))).Take(2));
        Assert.Equal("t1", (await Ids(Q(all, sort: "priority", desc: true)))[0]);
        Assert.Equal(["t3", "t1", "t2"], (await Ids(Q(all, q => q.ProjectId = p.Id, sort: "title"))));
        var page = await Store.ListTasksAsync(Q(all, page: 2, size: 3));
        Assert.Equal((4, 1), (page.Total, page.Items.Count));
    }

    [SkippableFact]
    public async Task UpdateTask_IsGuardedByTheVersion_ReplacesTheLists_AndRecordsActivityWatchersAndMentions()
    {
        var p = await MakeProjectAsync();
        await Store.CreateTaskAsync(NewTask(p.Id, "t1", more: t => t with { Assignees = ["ann"], Labels = [] }), At(1));
        var label = new LabelRecord("l1", p.Id, "bug", null);
        await Store.InsertLabelAsync(label, At(2));
        var done = await Store.UpdateTaskAsync("t1", new TaskChange
        {
            ExpectedVersion = 1, Now = At(3), Title = "Renamed", Assignees = ["bob", "cy"], Labels = ["l1"], SetDue = true, DueAt = "2026-12-30T00:00:00.000Z", Watchers = ["bob"],
            Activity = [new ActivityRecord("a2", "t1", "ann", At(3), "changed", "title", System.Text.Json.Nodes.JsonValue.Create("Task"), System.Text.Json.Nodes.JsonValue.Create("Renamed"))],
            Mentions = [new MentionRecord("m1", "t1", null, "bob", "ann", At(3), null)],
        });
        Assert.True(done.Ok);
        Assert.Equal((2, "Renamed", At(3), "2026-12-30T00:00:00.000Z"), (done.Value!.Version, done.Value.Title, done.Value.UpdatedAt, done.Value.DueAt));
        Assert.Equal(["bob", "cy"], done.Value.Assignees);
        Assert.Equal(["l1"], done.Value.Labels);
        Assert.Equal(["ann", "bob"], await Store.ListWatchersAsync("t1"));
        Assert.Equal(["changed", "created"], (await Store.ListActivityAsync("t1", First)).Items.Select(a => a.Kind));
        var stale = await Store.UpdateTaskAsync("t1", new TaskChange { ExpectedVersion = 1, Now = At(4), Title = "Late" });
        Assert.Equal(("conflict", "Renamed"), (stale.Reason, stale.Current!.Title));
        // a move has no version: the last one wins
        Assert.True((await Store.UpdateTaskAsync("t1", new TaskChange { Now = At(5), Priority = "high" })).Ok);
        Assert.Equal("not_found", (await Store.UpdateTaskAsync("zz", new TaskChange { Now = At(5) })).Reason);
        await Assert.ThrowsAsync<StatusGoneException>(() => Store.UpdateTaskAsync("t1", new TaskChange { Now = At(5), StatusId = "gone" }));
        await Assert.ThrowsAsync<StatusGoneException>(() => Store.UpdateTaskAsync("t1", new TaskChange { Now = At(5), Place = new TaskPlace("gone") }));
        // a status of another project is not a status of this one
        var other = await MakeProjectAsync("OT");
        await Assert.ThrowsAsync<StatusGoneException>(() => Store.UpdateTaskAsync("t1", new TaskChange { Now = At(5), StatusId = $"{other.Id}-todo" }));
        Assert.Equal(3, (await Store.GetTaskByIdAsync("t1"))!.Version);
        Assert.Equal(1, (await Store.MyWorkCountsAsync(MyQuery("bob")))["mentioned"]);
    }

    private static MyWorkQuery MyQuery(string user, int limit = 50) => new() { UserId = user, Scope = AccessScope.Of(user, []), Limit = limit, DueBefore = "2026-12-30T00:00:00.000Z" };

    [SkippableFact]
    public async Task Move_PlansTheRankInsideTheWrite_BetweenNeighboursAndRenumbersATie()
    {
        var p = await MakeProjectAsync();
        var ids = new List<string>();
        for (var i = 1; i <= 4; i++)
        {
            ids.Add($"t{i}");
            await Store.CreateTaskAsync(NewTask(p.Id, $"t{i}", minute: i), At(i));
        }
        var todo = $"{p.Id}-todo";
        async Task<string[]> Column() => [.. (await Store.BoardPageAsync(p.Id, todo, First)).Items.Select(r => r.Task.Id)];
        Assert.Equal(["t1", "t2", "t3", "t4"], await Column());
        await Store.UpdateTaskAsync("t4", new TaskChange { Now = At(10), Place = new TaskPlace(todo, Before: "t1") });
        Assert.Equal(["t4", "t1", "t2", "t3"], await Column());
        await Store.UpdateTaskAsync("t4", new TaskChange { Now = At(11), Place = new TaskPlace(todo, After: "t2") });
        Assert.Equal(["t1", "t2", "t4", "t3"], await Column());
        // a neighbour that is not in the column does not count: the card goes to the end
        await Store.UpdateTaskAsync("t1", new TaskChange { Now = At(12), Place = new TaskPlace(todo, Before: "elsewhere") });
        Assert.Equal(["t2", "t4", "t3", "t1"], await Column());
        // the gap between two neighbours halves each time: many inserts after the same card keep a strict order
        for (var i = 0; i < 40; i++)
        {
            var n = $"n{i}";
            await Store.CreateTaskAsync(NewTask(p.Id, n, minute: 20 + i), At(20 + i));
            await Store.UpdateTaskAsync(n, new TaskChange { Now = At(60 + i), Place = new TaskPlace(todo, After: "t2") });
        }
        var column = (await Store.BoardPageAsync(p.Id, todo, new TasksPageRequest(1, 100))).Items.Select(r => (r.Task.Id, r.Task.Rank)).ToList();
        Assert.Equal(44, column.Count);
        Assert.Equal(column.Select(c => c.Rank).Distinct().Count(), column.Count);
        Assert.Equal(column.Select(c => c.Rank).Order(StringComparer.Ordinal), column.Select(c => c.Rank));
        Assert.Equal("t2", column[0].Id);
        Assert.Equal("n0", column[^4].Id.Length > 0 ? "n0" : "");
    }

    [SkippableFact]
    public async Task Ranks_AreComparedByCodeUnit_UpperCaseBeforeLowerCase()
    {
        var p = await MakeProjectAsync();
        await Store.CreateTaskAsync(NewTask(p.Id, "lower", minute: 1, more: t => t), At(1));
        await Store.CreateTaskAsync(NewTask(p.Id, "upper", minute: 2), At(2));
        await Store.CreateTaskAsync(NewTask(p.Id, "mid", minute: 3), At(3));
        // ranks of the upper-case and lower-case digits of base 62 in the same column
        foreach (var (id, rank) in new[] { ("lower", "a0"), ("upper", "Zz"), ("mid", "m1") })
            await Store.UpdateTaskAsync(id, new TaskChange { Now = At(4) });
        await Store.RenumberColumnAsync($"{p.Id}-todo", At(5));
        var column = (await Store.BoardPageAsync(p.Id, $"{p.Id}-todo", First)).Items.Select(r => r.Task.Rank).ToList();
        Assert.Equal(column.Order(StringComparer.Ordinal), column);
        Assert.Equal(3, column.Distinct().Count());
    }

    /// <summary>A task with a rank of its own (the ranks of a board are made of digits and both cases of letters; the database's collation must not reorder them).</summary>
    private async Task SeedAsync(string projectId, string id, string rank, int minute)
    {
        var made = NewTask(projectId, id, minute: minute);
        await Store.CreateTaskAsync(new NewTask { Task = made.Task, Rank = rank, Activity = made.Activity, Watchers = made.Watchers }, At(minute));
    }

    [SkippableFact]
    public async Task TheBoardOrder_IsByCodeUnitOfTheRank_OnEveryPath_AndNewAndMovedCardsAreFirstPlannedInThatOrder()
    {
        var p = await MakeProjectAsync();
        var todo = $"{p.Id}-todo";
        // by code unit: digits, then upper case, then lower case ("5" < "B1" < "a1"); a case-insensitive collation would put "a1" before "B1"
        await SeedAsync(p.Id, "lower", "a1", 1);
        await SeedAsync(p.Id, "upper", "B1", 2);
        await SeedAsync(p.Id, "digit", "5", 3);
        async Task<string[]> Column() => [.. (await Store.BoardPageAsync(p.Id, todo, First)).Items.Select(r => r.Task.Id)];
        Assert.Equal(["digit", "upper", "lower"], await Column());
        Assert.Equal(["digit", "upper", "lower"], (await Store.BoardAsync(p.Id, 10))[0].Items.Select(r => r.Task.Id));
        Assert.Equal("lower", (await Store.LastRankAsync(todo))!.Id);
        // a new card goes after the last one by code unit
        var end = await Store.CreateTaskAsync(NewTask(p.Id, "end", minute: 4), At(4));
        Assert.True(string.CompareOrdinal(end.Rank, "a1") > 0, end.Rank);
        Assert.Equal(["digit", "upper", "lower", "end"], await Column());
        // the neighbours a move reads are those of the board
        var window = await Store.ColumnWindowAsync(todo, null, before: "lower", after: "upper");
        Assert.Equal(("lower", "upper"), (window.Before!.Anchor.Id, window.After!.Anchor.Id));
        Assert.Equal(("upper", "lower"), (window.Before.Prev!.Id, window.After.Next!.Id));
        Assert.Equal("end", window.Last!.Id);
        await Store.UpdateTaskAsync("digit", new TaskChange { Now = At(5), Place = new TaskPlace(todo, After: "upper") });
        Assert.Equal(["upper", "digit", "lower", "end"], await Column());
        await Store.UpdateTaskAsync("end", new TaskChange { Now = At(6), Place = new TaskPlace(todo, Before: "lower") });
        Assert.Equal(["upper", "digit", "end", "lower"], await Column());
        var ranks = (await Store.BoardPageAsync(p.Id, todo, First)).Items.Select(r => r.Task.Rank).ToList();
        Assert.Equal(ranks.Order(StringComparer.Ordinal), ranks);
        Assert.Equal(4, ranks.Distinct().Count());
        // deleting a status moves its tasks after the last card of the target by code unit
        await Store.CreateTaskAsync(NewTask(p.Id, "doing1", status: $"{p.Id}-doing", minute: 7), At(7));
        await Store.DeleteStatusAsync(p.Id, $"{p.Id}-doing", todo, CompletedEffect.Keep, At(8));
        Assert.Equal(["upper", "digit", "end", "lower", "doing1"], await Column());
    }

    [SkippableFact]
    public async Task SoftDelete_TakesTheSubtasksToo_TheNumberIsNotReused_PurgeRemovesForGood()
    {
        var p = await MakeProjectAsync();
        await Store.CreateTaskAsync(NewTask(p.Id, "parent"), At(1));
        await Store.CreateTaskAsync(NewTask(p.Id, "child", minute: 2, more: t => t with { ParentId = "parent" }), At(2));
        await Store.InsertCommentAsync(new CommentRecord("c1", "parent", "ann", "hi", null, null, At(3), At(3)), new ActivityRecord("a9", "parent", "ann", At(3), "commented", null, null, null),
            [new MentionRecord("m9", "parent", "c1", "bob", "ann", At(3), null)], ["bob"]);
        Assert.Equal(1, await Store.CountSubtasksAsync("parent"));
        Assert.Equal("conflict", (await Store.SoftDeleteTaskAsync("parent", 9, new ActivityRecord("d0", "parent", "ann", At(4), "deleted", null, null, null), At(4))).Reason);
        var deleted = await Store.SoftDeleteTaskAsync("parent", 1, new ActivityRecord("d1", "parent", "ann", At(4), "deleted", null, null, null), At(4));
        Assert.True(deleted.Ok);
        Assert.Equal((At(4), 2), (deleted.Value!.DeletedAt, deleted.Value.Version));
        Assert.Null(await Store.GetTaskByIdAsync("parent"));
        Assert.Null(await Store.GetTaskByIdAsync("child"));
        Assert.Null(await Store.GetTaskByNumberAsync(p.Id, 1));
        Assert.Equal("not_found", (await Store.SoftDeleteTaskAsync("parent", null, new ActivityRecord("d2", "parent", "ann", At(5), "deleted", null, null, null), At(5))).Reason);
        Assert.Equal(3, (await Store.CreateTaskAsync(NewTask(p.Id, "next", minute: 6), At(6))).Number);
        Assert.Equal(0, await Store.PurgeDeletedAsync(At(3)));
        Assert.Equal(2, await Store.PurgeDeletedAsync(At(10)));
        Assert.Null((await Store.GetCommentAsync("c1")));
        Assert.Equal(0, (await Store.ListActivityAsync("parent", First)).Total);
        Assert.Empty(await Store.ListWatchersAsync("parent"));
    }

    [SkippableFact]
    public async Task Statuses_ACategoryChangeBumpsTheVersions_DoneSetsAndClearsCompletedAt()
    {
        var p = await MakeProjectAsync();
        var doing = $"{p.Id}-doing";
        await Store.CreateTaskAsync(NewTask(p.Id, "t1", status: doing), At(1));
        var status = (await Store.ListStatusesAsync(p.Id)).First(s => s.Id == doing);
        // a category change that touches neither done nor completedAt still raises the versions (spec section 16)
        await Store.UpdateStatusAsync(status with { Category = "todo" }, CompletedEffect.Bump, At(2));
        var t = (await Store.GetTaskByIdAsync("t1"))!;
        Assert.Equal((2, At(2), null), (t.Version, t.UpdatedAt, t.CompletedAt));
        await Store.UpdateStatusAsync(status with { Category = "done" }, CompletedEffect.Set, At(3));
        t = (await Store.GetTaskByIdAsync("t1"))!;
        Assert.Equal((3, At(3)), (t.Version, t.CompletedAt));
        await Store.UpdateStatusAsync(status with { Category = "active" }, CompletedEffect.Clear, At(4));
        t = (await Store.GetTaskByIdAsync("t1"))!;
        Assert.Equal((4, null), (t.Version, t.CompletedAt));
        // a rename changes nothing about the tasks
        await Store.UpdateStatusAsync(status with { Name = "Busy" }, CompletedEffect.Keep, At(5));
        Assert.Equal(4, (await Store.GetTaskByIdAsync("t1"))!.Version);
        Assert.Equal("Busy", (await Store.ListStatusesAsync(p.Id)).First(s => s.Id == doing).Name);
    }

    [SkippableFact]
    public async Task DeleteStatus_MovesItsTasksAfterTheLastOfTheTarget_ReportsOnlyThoseMoved_AndKeepsPositionsGapless()
    {
        var p = await MakeProjectAsync();
        var (todo, doing, done) = ($"{p.Id}-todo", $"{p.Id}-doing", $"{p.Id}-done");
        await Store.CreateTaskAsync(NewTask(p.Id, "a", status: todo), At(1));
        await Store.CreateTaskAsync(NewTask(p.Id, "b", status: doing, minute: 2), At(2));
        await Store.CreateTaskAsync(NewTask(p.Id, "c", status: doing, minute: 3), At(3));
        await Store.CreateTaskAsync(NewTask(p.Id, "gone", status: doing, minute: 4), At(4));
        await Store.SoftDeleteTaskAsync("gone", null, new ActivityRecord("d", "gone", "ann", At(5), "deleted", null, null, null), At(5));
        var moved = await Store.DeleteStatusAsync(p.Id, doing, done, CompletedEffect.Set, At(6));
        Assert.Equal(["b", "c"], moved.Select(m => m.Id).Order());
        Assert.All(moved, m => Assert.Equal(2, m.Version));
        Assert.Equal((done, At(6), 2), ((await Store.GetTaskByIdAsync("b"))!.StatusId, (await Store.GetTaskByIdAsync("b"))!.CompletedAt, (await Store.GetTaskByIdAsync("b"))!.Version));
        Assert.Equal(["b", "c"], (await Store.BoardPageAsync(p.Id, done, First)).Items.Select(r => r.Task.Id));
        Assert.Equal([0, 1], (await Store.ListStatusesAsync(p.Id)).Select(s => s.Position));
        Assert.Equal(2, (await Store.ListStatusesAsync(p.Id)).Count);
        await Assert.ThrowsAsync<StatusGoneException>(() => Store.DeleteStatusAsync(p.Id, "nope", done, CompletedEffect.Keep, At(7)));
        await Assert.ThrowsAsync<StatusGoneException>(() => Store.DeleteStatusAsync(p.Id, todo, "nope", CompletedEffect.Keep, At(7)));
        Assert.NotNull(await Store.GetTaskByIdAsync("a"));
    }

    [SkippableFact]
    public async Task Board_ListsEveryStatusWithItsTotalAndTheFirstCards()
    {
        var p = await MakeProjectAsync();
        for (var i = 1; i <= 5; i++) await Store.CreateTaskAsync(NewTask(p.Id, $"t{i}", minute: i), At(i));
        await Store.CreateTaskAsync(NewTask(p.Id, "d1", status: $"{p.Id}-done", minute: 9), At(9));
        var board = await Store.BoardAsync(p.Id, 3);
        Assert.Equal([5, 0, 1], board.Select(c => c.Total));
        Assert.Equal(["t1", "t2", "t3"], board[0].Items.Select(r => r.Task.Id));
        var page = await Store.BoardPageAsync(p.Id, $"{p.Id}-todo", new TasksPageRequest(2, 3));
        Assert.Equal((5, 2), (page.Total, page.Items.Count));
        Assert.Equal(0, (await Store.BoardPageAsync(p.Id, "other", First)).Total);
    }

    [SkippableFact]
    public async Task Labels_AreUniquePerProjectName_DeletingOneRemovesItFromTheTasks()
    {
        var p = await MakeProjectAsync();
        await Store.InsertLabelAsync(new LabelRecord("l1", p.Id, "bug", "#ff0000"), At(1));
        await Store.InsertLabelAsync(new LabelRecord("l2", p.Id, "ui", null), At(1));
        await Store.CreateTaskAsync(NewTask(p.Id, "t1", more: t => t with { Labels = ["l1", "l2"] }), At(2));
        Assert.Equal(["bug", "ui"], (await Store.ListLabelsAsync(p.Id)).Select(l => l.Name));
        await Store.UpdateLabelAsync(new LabelRecord("l1", p.Id, "defect", null), At(3));
        Assert.Equal("defect", (await Store.GetLabelsAsync(["l1"]))[0].Name);
        await Store.DeleteLabelAsync(p.Id, "l1");
        Assert.Equal(["l2"], (await Store.GetTaskByIdAsync("t1"))!.Labels);
        await Store.DeleteLabelAsync("other-project", "l2");
        Assert.Single(await Store.ListLabelsAsync(p.Id));
    }

    [SkippableFact]
    public async Task Comments_ActivityAndWatchers()
    {
        var p = await MakeProjectAsync();
        await Store.CreateTaskAsync(NewTask(p.Id, "t1"), At(1));
        for (var i = 1; i <= 3; i++)
            await Store.InsertCommentAsync(new CommentRecord($"c{i}", "t1", "bob", $"text {i}", null, null, At(10 + i), At(10 + i)), new ActivityRecord($"ac{i}", "t1", "bob", At(10 + i), "commented", null, null, null), [], ["bob"]);
        var comments = await Store.ListCommentsAsync("t1", new TasksPageRequest(1, 2));
        Assert.Equal(3, comments.Total);
        Assert.Equal(["c1", "c2"], comments.Items.Select(c => c.Id));
        var edited = await Store.UpdateCommentAsync("c1", new CommentPatch { Body = "x", SetEditedAt = true, EditedAt = At(20) }, new ActivityRecord("ae", "t1", "bob", At(20), "comment_edited", null, null, null), [], At(20));
        Assert.Equal(("x", At(20), At(20)), (edited!.Body, edited.EditedAt, edited.UpdatedAt));
        Assert.Null(await Store.UpdateCommentAsync("zz", new CommentPatch(), new ActivityRecord("af", "t1", "bob", At(20), "x", null, null, null), [], At(20)));
        Assert.Equal(["a-t1", "ac1", "ac2", "ac3", "ae"], (await Store.ListActivityAsync("t1", First)).Items.Select(a => a.Id).Order());
        Assert.Equal("ae", (await Store.ListActivityAsync("t1", First)).Items[0].Id);
        Assert.Equal(["ann", "bob"], await Store.ListWatchersAsync("t1"));
        await Store.AddWatchersAsync("t1", ["bob", "cy", "cy"], At(21));
        Assert.Equal(["ann", "bob", "cy"], await Store.ListWatchersAsync("t1"));
        await Store.RemoveWatcherAsync("t1", "bob");
        await Store.RemoveWatcherAsync("t1", "nobody");
        Assert.Equal(["ann", "cy"], await Store.ListWatchersAsync("t1"));
    }

    [SkippableFact]
    public async Task Mentions_AreMarkedReadByTheRowsThatChanged_InTheCallersScopeOnly()
    {
        var pub = await MakeProjectAsync("PUB");
        var priv = await MakeProjectAsync("PRV", true, new MemberRecord("p-PRV", "user", "ann", "admin"));
        await Store.CreateTaskAsync(NewTask(pub.Id, "t1", more: t => t), At(1));
        await Store.CreateTaskAsync(NewTask(priv.Id, "t2", minute: 2), At(2));
        await Store.UpdateTaskAsync("t1", new TaskChange { Now = At(3), Mentions = [new MentionRecord("m1", "t1", null, "bob", "ann", At(3), null), new MentionRecord("m2", "t1", null, "bob", "ann", At(4), null)] });
        await Store.UpdateTaskAsync("t2", new TaskChange { Now = At(3), Mentions = [new MentionRecord("m3", "t2", null, "bob", "ann", At(3), null)] });
        Assert.Equal(1, (await Store.MyWorkCountsAsync(MyQuery("bob")))["mentioned"]);
        Assert.Equal(["t1"], (await Store.MyWorkAsync("mentioned", MyQuery("bob"))).Select(r => r.Task.Task.Id));
        // bob cannot see t2: its mention counts for nothing and is not marked
        Assert.Equal(0, await Store.MarkMentionsReadAsync("bob", AccessScope.Of("bob", []), At(5), ["t2"]));
        Assert.Equal(2, await Store.MarkMentionsReadAsync("bob", AccessScope.Of("bob", []), At(5)));
        Assert.Equal(0, await Store.MarkMentionsReadAsync("bob", AccessScope.Of("bob", []), At(6)));
        Assert.Equal(0, (await Store.MyWorkCountsAsync(MyQuery("bob")))["mentioned"]);
        Assert.Equal(1, await Store.MarkMentionsReadAsync("bob", AccessScope.Everyone, At(7), ["t2"]));
        // only the caller's own rows
        Assert.Equal(0, await Store.MarkMentionsReadAsync("cy", AccessScope.Everyone, At(8)));
    }

    [SkippableFact]
    public async Task MyWork_AssignedDueWatching_OpenTasksOfActiveProjectsOnly_UrgentFirst()
    {
        var p = await MakeProjectAsync("RB");
        var archived = await MakeProjectAsync("OLD");
        await Store.CreateTaskAsync(NewTask(p.Id, "a1", minute: 1, more: t => t with { Priority = "low", Assignees = ["bob"], DueAt = "2026-12-28T00:00:00.000Z" }), At(1));
        await Store.CreateTaskAsync(NewTask(p.Id, "a2", minute: 2, more: t => t with { Priority = "urgent", Assignees = ["bob"] }), At(2));
        await Store.CreateTaskAsync(NewTask(p.Id, "a3", minute: 3, status: $"{p.Id}-done", more: t => t with { Assignees = ["bob"] }), At(3));
        await Store.CreateTaskAsync(NewTask(archived.Id, "a4", minute: 4, more: t => t with { Assignees = ["bob"] }), At(4));
        await Store.UpdateProjectAsync(archived.Id, null, new ProjectPatch { SetArchivedAt = true, ArchivedAt = At(5) }, At(5));
        await Store.CreateTaskAsync(NewTask(p.Id, "w1", minute: 6), At(6));
        await Store.AddWatchersAsync("w1", ["bob"], At(6));
        Assert.Equal(["a2", "a1"], (await Store.MyWorkAsync("assigned", MyQuery("bob"))).Select(r => r.Task.Task.Id));
        Assert.Equal(["a1"], (await Store.MyWorkAsync("due", MyQuery("bob"))).Select(r => r.Task.Task.Id));
        Assert.Equal(["w1"], (await Store.MyWorkAsync("watching", MyQuery("bob"))).Select(r => r.Task.Task.Id));
        Assert.Equal(new Dictionary<string, int> { ["assigned"] = 2, ["due"] = 1, ["mentioned"] = 0, ["watching"] = 1 }, (await Store.MyWorkCountsAsync(MyQuery("bob"))).ToDictionary(k => k.Key, k => k.Value));
        Assert.Single(await Store.MyWorkAsync("assigned", MyQuery("bob", 1)));
    }

    [SkippableFact]
    public async Task ReminderRuns_AreClaimedOncePerDay_AndPrunedByTime()
    {
        Assert.True(await Store.ClaimReminderRunAsync("2026-12-26", At(0)));
        Assert.False(await Store.ClaimReminderRunAsync("2026-12-26", At(1)));
        Assert.True(await Store.ClaimReminderRunAsync("2026-12-27", At(1500)));
        Assert.Equal(1, await Store.PruneReminderRunsAsync(At(100)));
        Assert.True(await Store.ClaimReminderRunAsync("2026-12-26", At(2000)));
    }

    [SkippableFact]
    public async Task Members_AreReplacedAsAWhole()
    {
        var p = await MakeProjectAsync("RB", false, new MemberRecord("p-RB", "user", "ann", "admin"));
        await Store.ReplaceMembersAsync(p.Id, [new MemberRecord(p.Id, "user", "bob", "member"), new MemberRecord(p.Id, "group", "it", "viewer")], At(1));
        Assert.Equal(["group:it", "user:bob"], (await Store.GetMembersAsync(p.Id)).Select(m => $"{m.Kind}:{m.SubjectId}"));
        Assert.Equal(2, (await Store.GetMembersOfAsync([p.Id, "zz"])).Count);
    }

    // ---- flows (spec 19.1): the memberships of a flow, the tasks and comments of a step found again, the scope of a flow

    [SkippableFact]
    public async Task FlowMembers_AreReadBySubject_AndRemovedWithTheFlow()
    {
        var a = await MakeProjectAsync("AA", false, new MemberRecord("p-AA", "user", "ann", "admin"), new MemberRecord("p-AA", "flow", "f1", "member"));
        var b = await MakeProjectAsync("BB", true, new MemberRecord("p-BB", "user", "ann", "admin"), new MemberRecord("p-BB", "flow", "f1", "viewer"), new MemberRecord("p-BB", "flow", "f2", "member"));
        Assert.Equal(["p-AA:member", "p-BB:viewer"], (await Store.MembershipsOfAsync("flow", "f1")).Select(m => $"{m.ProjectId}:{m.Role}").Order());
        Assert.Equal([a.Id, b.Id], (await Store.RemoveMembersOfAsync("flow", "f1")).Order());
        Assert.Empty(await Store.MembershipsOfAsync("flow", "f1"));
        Assert.Equal(["flow:f2", "user:ann"], (await Store.GetMembersAsync(b.Id)).Select(m => $"{m.Kind}:{m.SubjectId}").Order());
        Assert.Empty(await Store.RemoveMembersOfAsync("flow", "f1"));
    }

    [SkippableFact]
    public async Task AFlowsScope_ListsNothing_ItsRoleIsReadFromTheMembersOfTheProjectItNames()
    {
        await MakeProjectAsync("PUB", false, new MemberRecord("p-PUB", "user", "ann", "admin"));
        await MakeProjectAsync("MINE", false, new MemberRecord("p-MINE", "user", "ann", "admin"), new MemberRecord("p-MINE", "flow", "f1", "member"));
        await MakeProjectAsync("PRV", true, new MemberRecord("p-PRV", "user", "ann", "admin"), new MemberRecord("p-PRV", "flow", "f1", "viewer"));
        ProjectListQuery Q(AccessScope scope) => new(scope, "false", null, First);
        // no list matches a member of kind flow (the plugin reads the flow's role of the one project a step names), public projects included
        Assert.Empty((await Store.ListProjectsAsync(Q(AccessScope.OfFlow("f1")))).Items);
        Assert.Equal(["MINE", "PRV", "PUB"], (await Store.ListProjectsAsync(Q(AccessScope.Everyone))).Items.Select(r => r.Project.Key).ToList());
        // a person called like the flow's actor id is no flow
        Assert.Equal(["MINE", "PUB"], (await Store.ListProjectsAsync(Q(AccessScope.Of("flow:f1", [])))).Items.Select(r => r.Project.Key).ToList());
    }

    [SkippableFact]
    public async Task ATaskOfAStep_IsMadeOnce_PerSourceReferenceAndProject_AndCounted()
    {
        var a = await MakeProjectAsync("AA");
        var b = await MakeProjectAsync("BB");
        NewTask Of(string project, string id, string? sourceRef, string? source = "flows", int minute = 2) => Dedupe(NewTask(project, id, minute: minute, more: t => t with { Source = source, SourceRef = sourceRef, ReporterId = "flow:f1" }), source == "flows");
        var first = await Store.CreateTaskOnceAsync(Of(a.Id, "t1", "run1:make:1"), At(2));
        Assert.False(first.Existed);
        // the step runs again: the same task answers, nothing is written
        var again = await Store.CreateTaskOnceAsync(Of(a.Id, "t2", "run1:make:1"), At(3));
        Assert.True(again.Existed);
        Assert.Equal("t1", again.Task.Id);
        Assert.Null(await Store.GetTaskByIdAsync("t2"));
        // another project, another visit, another source: new tasks
        Assert.False((await Store.CreateTaskOnceAsync(Of(b.Id, "t3", "run1:make:1", minute: 4), At(4))).Existed);
        Assert.False((await Store.CreateTaskOnceAsync(Of(a.Id, "t4", "run1:make:2", minute: 5), At(5))).Existed);
        Assert.False((await Store.CreateTaskOnceAsync(Of(a.Id, "t5", "run1:make:1", "import"), At(6))).Existed);
        Assert.Equal(3, await Store.CountFlowTasksAsync(sourceRefPrefix: "run1"));
        Assert.Equal(0, await Store.CountFlowTasksAsync(sourceRefPrefix: "run"));
        Assert.Equal(3, await Store.CountFlowTasksAsync(reporterId: "flow:f1", since: At(0)));
        Assert.Equal(1, await Store.CountFlowTasksAsync(reporterId: "flow:f1", since: At(5)));
    }

    [SkippableFact]
    public async Task ACommentOfAStep_IsWrittenOnce_PerTaskAndSourceReference()
    {
        var p = await MakeProjectAsync("AA");
        await Store.CreateTaskAsync(NewTask(p.Id, "t1"), At(1));
        await Store.CreateTaskAsync(NewTask(p.Id, "t2"), At(1));
        ActivityRecord Act(string id, string task) => new(id, task, "flow:f1", At(2), "commented", null, null, null);
        Assert.Null(await Store.InsertCommentAsync(new CommentRecord("c1", "t1", "flow:f1", "hi", null, null, At(2), At(2), "run1:note:1"), Act("a1", "t1"), [], []));
        var earlier = await Store.InsertCommentAsync(new CommentRecord("c2", "t1", "flow:f1", "hi again", null, null, At(3), At(3), "run1:note:1"), Act("a2", "t1"), [], []);
        Assert.Equal("c1", earlier!.Id);
        Assert.Equal(1, (await Store.ListCommentsAsync("t1", First)).Total);
        Assert.Null(await Store.InsertCommentAsync(new CommentRecord("c3", "t2", "flow:f1", "hi", null, null, At(4), At(4), "run1:note:1"), Act("a3", "t2"), [], []));
        Assert.Null(await Store.InsertCommentAsync(new CommentRecord("c4", "t1", "ann", "plain", null, null, At(5), At(5)), Act("a4", "t1"), [], []));
        Assert.Equal(2, (await Store.ListCommentsAsync("t1", First)).Total);
    }

    [SkippableFact]
    public async Task OnlyACreateThatAsksForIt_IsLookedUpBySourceReference_TheOthersOfARunAllMakeTheirTask()
    {
        var p = await MakeProjectAsync("AA");
        NewTask Of(string id, bool dedupe, string reference = "run1") => Dedupe(NewTask(p.Id, id, minute: 2, more: t => t with { Source = "flows", SourceRef = reference, ReporterId = "flow:f1" }), dedupe);
        // two commands of one run carry the bare run id and are never looked up
        Assert.False((await Store.CreateTaskOnceAsync(Of("c1", false), At(2))).Existed);
        Assert.False((await Store.CreateTaskOnceAsync(Of("c2", false), At(3))).Existed);
        Assert.Equal(["c1", "c2"], (await Store.ListTasksAsync(new TaskQuery { Scope = AccessScope.Everyone, Sort = new TasksSortSpec("created", true), Paging = First, StartOfToday = "2026-12-26T00:00:00.000Z", EndOfToday = "2026-12-27T00:00:00.000Z", EndOfWeek = "2027-01-02T00:00:00.000Z" })).Items.Select(r => r.Task.Id).Order());
        // and a keyed create of the same reference looks only at what asked to be looked up too
        Assert.False((await Store.CreateTaskOnceAsync(Of("k1", true, "run1:make:1"), At(4))).Existed);
        Assert.True((await Store.CreateTaskOnceAsync(Of("k2", true, "run1:make:1"), At(5))).Existed);
    }

    [SkippableFact]
    public async Task TwoCopiesRetryingTheSameStep_MakeOneTask_TheLookupFollowsTheLockOfTheProjectRow()
    {
        var p = await MakeProjectAsync("AA");
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            Store.CreateTaskOnceAsync(Dedupe(NewTask(p.Id, $"t{i}", minute: 2, more: t => t with { Source = "flows", SourceRef = "run1:make:1", ReporterId = "flow:f1" }), true), At(2)))));
        Assert.Single(results, r => !r.Existed);
        Assert.Equal(1, results.Select(r => r.Task.Id).Distinct().Count());
        Assert.Equal(1, await Store.CountFlowTasksAsync(sourceRefPrefix: "run1"));
        // the numbers of the project went on from the one task that was made
        Assert.Equal(2, (await Store.CreateTaskAsync(NewTask(p.Id, "after", minute: 3), At(3))).Number);
    }

    [SkippableFact]
    public async Task TheCountOfAStepsKey_IsExact_VisitOneIsNotVisitTen_AndARunIdIsNotThePrefixOfAnotherRunId()
    {
        var p = await MakeProjectAsync("AA");
        NewTask Step(string id, string reference) => Dedupe(NewTask(p.Id, id, minute: 2, more: t => t with { Source = "flows", SourceRef = reference, ReporterId = "flow:f1" }), true);
        await Store.CreateTaskOnceAsync(Step("a", "run1:make:10"), At(2));
        await Store.CreateTaskOnceAsync(Step("b", "run12:make:1"), At(3));
        Assert.Equal(0, await Store.CountFlowTasksAsync(sourceRefPrefix: "run1:make:1"));
        Assert.Equal(1, await Store.CountFlowTasksAsync(sourceRefPrefix: "run1:make:10"));
        // `run1` is the run of the first task only: `run12` is another run
        Assert.Equal(1, await Store.CountFlowTasksAsync(sourceRefPrefix: "run1"));
    }

    [SkippableFact]
    public async Task TheSubjectsOfAKind_AreDistinctAcrossProjects_AndListOnlyThatKind()
    {
        await MakeProjectAsync("AA", false, new MemberRecord("p-AA", "user", "ann", "admin"), new MemberRecord("p-AA", "flow", "f2", "member"), new MemberRecord("p-AA", "flow", "f1", "viewer"));
        await MakeProjectAsync("BB", false, new MemberRecord("p-BB", "user", "ann", "admin"), new MemberRecord("p-BB", "flow", "f1", "member"));
        Assert.Equal(["f1", "f2"], await Store.MemberSubjectsAsync("flow"));
        Assert.Equal(["ann"], await Store.MemberSubjectsAsync("user"));
        Assert.Empty(await Store.MemberSubjectsAsync("group"));
    }
}

using Qodalis.Server.Plugin.Reports;

namespace Qodalis.Server.Tests;

/// <summary>
/// What every <see cref="IReportsStore"/> does, written once: the in-memory store, the EF Core store on SQLite and (in the real-databases
/// project) on PostgreSQL, MySQL and SQL Server run the same cases. Every case gets an empty store.
/// </summary>
public static class ReportsStoreContract
{
    public static IEnumerable<object[]> Names => Cases.Select(c => new object[] { c.Key });

    public static Task RunAsync(string name, IReportsStore store) => Cases[name](store);

    public static readonly IReadOnlyDictionary<string, Func<IReportsStore, Task>> Cases = new Dictionary<string, Func<IReportsStore, Task>>
    {
        ["definitions_insert_get_list_delete"] = DefinitionsBasics,
        ["definitions_stale_version_is_refused"] = DefinitionsStale,
        ["definitions_concurrent_writers_one_wins"] = DefinitionsConcurrent,
        ["runs_newest_first_with_paging"] = RunsPaging,
        ["runs_roundtrip_and_update_files_and_data"] = RunsRoundtrip,
        ["runs_delete_by_before_and_report"] = RunsDelete,
        ["schedules_crud_and_order"] = Schedules,
        ["favorites_per_user_and_delete_by_report"] = Favorites,
        ["work_queue_claims_once_lists_oldest_first_replaces_and_keeps_workers"] = WorkQueue,
        ["deleting_a_definition_leaves_its_runs_schedules_and_favorites"] = NoCascade,
    };

    private static ReportDefinition Def(string id, int version = 1, string title = "Sales") => new()
    {
        Id = id, Title = title, Category = "Finance", Description = "ünïcode ✓ \"quoted\"", Version = version, CreatedAt = "2026-12-19T10:00:00.000Z",
        UpdatedAt = "2026-12-19T10:30:00.000Z", UpdatedBy = "ana", Parameters = [new ReportParameter { Key = "from", Label = "From", Type = "date" }],
        Datasets = [new ReportDataset { Id = "d", Source = new ReportDatasetSource { Provider = "sql", Source = "main", Query = "SELECT 1" } }],
        Blocks = [new ReportBlock { Id = "b", Type = "table", Dataset = "d" }],
    };

    private static StoredRun Run(string id, string reportId, string startedAt, bool rows = false) => new()
    {
        Id = id, ReportId = reportId, ReportVersion = 3, Status = "ok", Trigger = "manual", User = "ana", Params = new() { ["n"] = 5L, ["s"] = "x" }, TimeZone = "Europe/Bucharest",
        StartedAt = startedAt, Duration = 1234,
        Summary = new RunSummary
        {
            ReportTitle = "Sales",
            Datasets = new() { ["d"] = new ReportDatasetResult { Columns = [new ReportColumn { Key = "a", Type = "number" }, new ReportColumn { Key = "b" }], RowCount = 2 } },
            Stats = new() { ["s1"] = new ReportStat { Value = 4.5, Compared = true, Previous = 4, Change = 0.125 } },
            Texts = new() { ["t"] = "hello" },
        },
        Data = rows ? new() { ["d"] = [new object?[] { 1L, "x" }, new object?[] { 2L, null }] } : null,
        Files = [new ReportFile { Format = "csv", Name = "a.csv", Size = 10, CreatedAt = startedAt }],
    };

    private static ReportSchedule Schedule(string id, string reportId, string createdAt) => new()
    {
        Id = id, ReportId = reportId, Name = "Daily", Cron = "0 8 * * *", TimeZone = "Europe/Bucharest", Params = new() { ["k"] = "v" }, Formats = ["csv", "html"],
        Delivery = new ScheduleDelivery { Kind = "messaging", Channel = "email", To = ["a@example.com"], Attach = true }, Enabled = true, CreatedAt = createdAt, UpdatedAt = createdAt,
    };

    /// <summary>A number as the run reads it back (a JSON number is a double after <c>ToRun</c>).</summary>
    private static double N(object? value) => Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);

    private static string At(int minute) => $"2026-12-19T10:{minute:00}:00.000Z";

    private static async Task DefinitionsBasics(IReportsStore store)
    {
        await store.EnsureReadyAsync();
        Assert.Null(await store.GetDefinitionAsync("a"));
        Assert.Empty(await store.ListDefinitionsAsync());
        Assert.True(await store.SaveDefinitionAsync(Def("b")));
        Assert.True(await store.SaveDefinitionAsync(Def("a", title: "Other")));
        Assert.False(await store.SaveDefinitionAsync(Def("a"))); // the id is taken
        var a = (await store.GetDefinitionAsync("a"))!;
        Assert.Equal("Other", a.Title);
        Assert.Equal("ünïcode ✓ \"quoted\"", a.Description);
        Assert.Equal("ana", a.UpdatedBy);
        Assert.Equal("From", Assert.Single(a.Parameters).Label);
        Assert.Equal("SELECT 1", Assert.Single(a.Datasets).Source.Query);
        Assert.Equal("table", Assert.Single(a.Blocks).Type);
        Assert.Equal(["a", "b"], (await store.ListDefinitionsAsync()).Select(d => d.Id).Order(StringComparer.Ordinal));
        Assert.True(await store.DeleteDefinitionAsync("a"));
        Assert.False(await store.DeleteDefinitionAsync("a"));
        Assert.Null(await store.GetDefinitionAsync("a"));
    }

    private static async Task DefinitionsStale(IReportsStore store)
    {
        Assert.True(await store.SaveDefinitionAsync(Def("r")));
        Assert.True(await store.SaveDefinitionAsync(Def("r", version: 2, title: "v2"), expectedVersion: 1));
        // a writer that read version 1 is late
        Assert.False(await store.SaveDefinitionAsync(Def("r", version: 2, title: "late"), expectedVersion: 1));
        var current = (await store.GetDefinitionAsync("r"))!;
        Assert.Equal((2, "v2"), (current.Version, current.Title));
        // an update of a definition that does not exist
        Assert.False(await store.SaveDefinitionAsync(Def("missing", version: 2), expectedVersion: 1));
        Assert.Null(await store.GetDefinitionAsync("missing"));
        Assert.True(await store.SaveDefinitionAsync(Def("r", version: 3, title: "v3"), expectedVersion: 2));
        Assert.Equal("v3", (await store.GetDefinitionAsync("r"))!.Title);
    }

    private static async Task DefinitionsConcurrent(IReportsStore store)
    {
        // eight inserts of one id: one wins
        var inserts = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => store.SaveDefinitionAsync(Def("race", title: "w" + i)))));
        Assert.Single(inserts, r => r);
        var stored = (await store.GetDefinitionAsync("race"))!;
        Assert.Equal(1, stored.Version);
        // eight updates of version 1: one wins, the rest are stale
        var updates = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => store.SaveDefinitionAsync(Def("race", version: 2, title: "u" + i), expectedVersion: 1))));
        Assert.Single(updates, r => r);
        var final = (await store.GetDefinitionAsync("race"))!;
        Assert.Equal(2, final.Version);
        Assert.StartsWith("u", final.Title);
    }

    private static async Task RunsPaging(IReportsStore store)
    {
        // saved out of order; another report's run never shows
        foreach (var m in new[] { 3, 1, 5, 2, 4 }) await store.SaveRunAsync(Run("run" + m, "rep", At(m)));
        await store.SaveRunAsync(Run("other", "elsewhere", At(9)));
        var (all, total) = await store.ListRunsAsync("rep", 0, 50);
        Assert.Equal(5, total);
        Assert.Equal(["run5", "run4", "run3", "run2", "run1"], all.Select(r => r.Id));
        var (page, pageTotal) = await store.ListRunsAsync("rep", 1, 2);
        Assert.Equal(5, pageTotal);
        Assert.Equal(["run4", "run3"], page.Select(r => r.Id));
        var (last, _) = await store.ListRunsAsync("rep", 4, 10);
        Assert.Equal(["run1"], last.Select(r => r.Id));
        var (none, noneTotal) = await store.ListRunsAsync("nobody", 0, 10);
        Assert.Empty(none);
        Assert.Equal(0, noneTotal);
    }

    private static async Task RunsRoundtrip(IReportsStore store)
    {
        Assert.Null(await store.GetRunAsync("nope"));
        await store.SaveRunAsync(Run("r1", "rep", At(1)));
        var run = (await store.GetRunAsync("r1"))!;
        Assert.Equal(("rep", 3, "ok", "manual", "ana", "Europe/Bucharest", At(1), 1234L), (run.ReportId, run.ReportVersion, run.Status, run.Trigger, run.User, run.TimeZone, run.StartedAt, run.Duration));
        Assert.Null(run.Data);
        Assert.False(run.ToRun().RowsKept);
        Assert.Equal("hello", run.Summary.Texts["t"]);
        Assert.Equal(4.5, run.Summary.Stats["s1"].Value);
        Assert.Equal(["a", "b"], run.Summary.Datasets["d"].Columns.Select(c => c.Key));
        Assert.Equal("a.csv", Assert.Single(run.Files).Name);
        Assert.Equal(5d, N(run.ToRun().Params["n"]));

        // saving the id again replaces the run
        var again = Run("r1", "rep", At(1));
        again.Status = "error";
        await store.SaveRunAsync(again);
        Assert.Equal("error", (await store.GetRunAsync("r1"))!.Status);
        Assert.Equal(1, (await store.ListRunsAsync("rep", 0, 10)).Total);

        // files only, rows only, both
        await store.UpdateRunAsync("r1", [new ReportFile { Format = "html", Name = "a.html", Size = 20, CreatedAt = At(2) }], null);
        var withFiles = (await store.GetRunAsync("r1"))!;
        Assert.Equal(["a.html"], withFiles.Files.Select(f => f.Name));
        Assert.Null(withFiles.Data);
        await store.UpdateRunAsync("r1", null, new() { ["d"] = [new object?[] { 1L, "x" }, new object?[] { 2L, null }] });
        var withData = (await store.GetRunAsync("r1"))!;
        Assert.Equal(["a.html"], withData.Files.Select(f => f.Name));
        var back = withData.ToRun();
        Assert.True(back.RowsKept);
        var rows = back.Datasets["d"].Rows;
        Assert.Equal(2, rows.Count);
        Assert.Equal(1d, N(rows[0][0]));
        Assert.Equal("x", rows[0][1]);
        Assert.Null(rows[1][1]);
        await store.UpdateRunAsync("r1", [], new() { ["d"] = [new object?[] { 7L, "y" }] });
        var both = (await store.GetRunAsync("r1"))!;
        Assert.Empty(both.Files);
        Assert.Equal(7d, N(both.ToRun().Datasets["d"].Rows.Single()[0]));

        // nothing to change, or no such run
        await store.UpdateRunAsync("r1", null, null);
        await store.UpdateRunAsync("missing", [], null);
        Assert.Null(await store.GetRunAsync("missing"));

        // a run saved with rows keeps them
        await store.SaveRunAsync(Run("r2", "rep", At(3), rows: true));
        Assert.Equal(2, (await store.GetRunAsync("r2"))!.ToRun().Datasets["d"].Rows.Count);
    }

    private static async Task RunsDelete(IReportsStore store)
    {
        foreach (var m in new[] { 1, 2, 3, 4 }) await store.SaveRunAsync(Run("a" + m, "A", At(m)));
        await store.SaveRunAsync(Run("b1", "B", At(1)));
        await store.SaveRunAsync(Run("b5", "B", At(5)));
        await store.SaveRunAsync(Run("c1", "C", At(1)));
        Assert.Empty(await store.DeleteRunsAsync());
        // before: strictly earlier than the instant, any report
        var before = await store.DeleteRunsAsync(before: At(2));
        Assert.Equal(["a1", "b1", "c1"], before.Order(StringComparer.Ordinal));
        Assert.Null(await store.GetRunAsync("a1"));
        Assert.NotNull(await store.GetRunAsync("a2"));
        Assert.Equal(["a2", "a3", "a4"], (await store.ListRunsAsync("A", 0, 10)).Items.Select(r => r.Id).Order(StringComparer.Ordinal));
        // a report's runs
        var ofReport = await store.DeleteRunsAsync(reportId: "A");
        Assert.Equal(["a2", "a3", "a4"], ofReport.Order(StringComparer.Ordinal));
        Assert.Equal(0, (await store.ListRunsAsync("A", 0, 10)).Total);
        Assert.Equal(1, (await store.ListRunsAsync("B", 0, 10)).Total);
        // either condition selects a run
        var either = await store.DeleteRunsAsync(before: At(3), reportId: "B");
        Assert.Equal(["b5"], either);
        Assert.Empty(await store.DeleteRunsAsync(reportId: "nobody"));
    }

    private static async Task Schedules(IReportsStore store)
    {
        Assert.Null(await store.GetScheduleAsync("s1"));
        await store.SaveScheduleAsync(Schedule("s2", "rep", At(2)));
        await store.SaveScheduleAsync(Schedule("s1", "rep", At(1)));
        await store.SaveScheduleAsync(Schedule("s3", "other", At(3)));
        Assert.Equal(["s1", "s2", "s3"], (await store.ListSchedulesAsync()).Select(s => s.Id));
        Assert.Equal(["s1", "s2"], (await store.ListSchedulesAsync("rep")).Select(s => s.Id));
        var s = (await store.GetScheduleAsync("s1"))!;
        Assert.Equal(("Daily", "0 8 * * *", "Europe/Bucharest", true), (s.Name, s.Cron, s.TimeZone, s.Enabled));
        Assert.Equal(["csv", "html"], s.Formats);
        Assert.Equal(("messaging", "email", true), (s.Delivery!.Kind, s.Delivery.Channel, s.Delivery.Attach));
        Assert.Equal(["a@example.com"], s.Delivery.To);
        Assert.Equal("v", Assert.Single(s.Params).Value?.ToString());
        Assert.Null(s.LastRunAt);

        // saving again updates in place (the last run's fields, a disabled schedule, no delivery)
        s.Enabled = false;
        s.Delivery = null;
        s.LastRunAt = At(30);
        s.LastRunId = "run1";
        s.LastStatus = "ok";
        s.UpdatedAt = At(31);
        await store.SaveScheduleAsync(s);
        var updated = (await store.GetScheduleAsync("s1"))!;
        Assert.False(updated.Enabled);
        Assert.Null(updated.Delivery);
        Assert.Equal((At(30), "run1", "ok", At(1), At(31)), (updated.LastRunAt, updated.LastRunId, updated.LastStatus, updated.CreatedAt, updated.UpdatedAt));
        Assert.Equal(3, (await store.ListSchedulesAsync()).Count);

        Assert.True(await store.DeleteScheduleAsync("s1"));
        Assert.False(await store.DeleteScheduleAsync("s1"));
        Assert.Equal(["s2", "s3"], (await store.ListSchedulesAsync()).Select(x => x.Id));
    }

    private static async Task Favorites(IReportsStore store)
    {
        Assert.Empty(await store.ListFavoritesAsync("ana"));
        await store.SetFavoriteAsync("ana", "r2", true);
        await store.SetFavoriteAsync("ana", "r1", true);
        await store.SetFavoriteAsync("ana", "r1", true); // twice: still one
        await store.SetFavoriteAsync("bob", "r1", true);
        Assert.Equal(["r1", "r2"], (await store.ListFavoritesAsync("ana")).Order(StringComparer.Ordinal));
        Assert.Equal(["r1"], await store.ListFavoritesAsync("bob"));
        await store.SetFavoriteAsync("ana", "r2", false);
        await store.SetFavoriteAsync("ana", "never", false);
        Assert.Equal(["r1"], await store.ListFavoritesAsync("ana"));
        // eight users at once set the same favorite: no error, one row each
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => store.SetFavoriteAsync("cy", "r9", true))));
        Assert.Equal(["r9"], await store.ListFavoritesAsync("cy"));
        await store.DeleteFavoritesAsync("r1");
        Assert.Empty(await store.ListFavoritesAsync("ana"));
        Assert.Empty(await store.ListFavoritesAsync("bob"));
        Assert.Equal(["r9"], await store.ListFavoritesAsync("cy"));
    }

    private static async Task NoCascade(IReportsStore store)
    {
        // the service cleans up what belongs to a report (runs and their files, schedules, favorites); the store removes only the definition
        await store.SaveDefinitionAsync(Def("rep"));
        await store.SaveRunAsync(Run("run", "rep", At(1)));
        await store.SaveScheduleAsync(Schedule("sch", "rep", At(1)));
        await store.SetFavoriteAsync("ana", "rep", true);
        Assert.True(await store.DeleteDefinitionAsync("rep"));
        Assert.NotNull(await store.GetRunAsync("run"));
        Assert.NotNull(await store.GetScheduleAsync("sch"));
        Assert.Equal(["rep"], await store.ListFavoritesAsync("ana"));
    }

    private static StoredRun Work(string id, string status, string startedAt) => new()
    {
        Id = id, ReportId = "sales", ReportVersion = 1, Status = status, Trigger = "export", TimeZone = "UTC", StartedAt = startedAt,
        Summary = new RunSummary { ReportTitle = "Sales", Work = new ReportWork { Kind = "export", Format = "pdf", TimeZone = "UTC", QueuedAt = "2026-12-19T10:00:00.000Z" } },
    };

    private static async Task WorkQueue(IReportsStore store)
    {
        await store.SaveRunAsync(Work("r2", "queued", "2026-12-19T10:02:00.000Z"));
        await store.SaveRunAsync(Work("r1", "queued", "2026-12-19T10:01:00.000Z"));
        await store.SaveRunAsync(Work("r0", "completed", "2026-12-19T10:00:00.000Z"));
        Assert.Equal(["r1", "r2"], (await store.ListWorkAsync(["queued", "running"], 10)).Select(r => r.Id));
        Assert.Equal(["r1"], (await store.ListWorkAsync(["queued"], 1)).Select(r => r.Id));
        Assert.Empty(await store.ListWorkAsync([], 10));
        // three workers race for one run: exactly one wins
        var claims = await Task.WhenAll(new[] { "a", "b", "c" }.Select(w => Task.Run(() => store.ClaimRunAsync("r1", w))));
        Assert.Single(claims.Where(c => c));
        Assert.False(await store.ClaimRunAsync("r0", "a"));
        Assert.False(await store.ClaimRunAsync("missing", "a"));
        Assert.Equal("running", (await store.GetRunAsync("r1"))!.Status);
        Assert.Equal(["r2"], (await store.ListWorkAsync(["queued"], 10)).Select(r => r.Id));

        var done = (await store.GetRunAsync("r1"))!;
        done.Status = "completed";
        done.Data = new() { ["daily"] = [new object?[] { 1L }] };
        done.Files = [new ReportFile { Format = "pdf", Name = "a.pdf", Size = 3, CreatedAt = "x" }];
        await store.ReplaceRunAsync(done);
        var replaced = (await store.GetRunAsync("r1"))!;
        Assert.Equal("completed", replaced.Status);
        Assert.Equal("a.pdf", Assert.Single(replaced.Files).Name);
        Assert.NotNull(replaced.Data);
        Assert.Equal("pdf", replaced.Summary.Work!.Format);
        // replacing a run that does not exist creates nothing
        await store.ReplaceRunAsync(Work("ghost", "completed", "2026-12-19T10:09:00.000Z"));
        Assert.Null(await store.GetRunAsync("ghost"));

        await store.SaveWorkerAsync(new ReportWorker { Id = "w1", Formats = ["pdf", "png"], At = "2026-12-19T10:00:00.000Z" });
        await store.SaveWorkerAsync(new ReportWorker { Id = "w1", Formats = ["pdf"], At = "2026-12-19T10:01:00.000Z" });
        await store.SaveWorkerAsync(new ReportWorker { Id = "w2", Formats = ["xlsx"], At = "2026-12-19T10:02:00.000Z" });
        var workers = (await store.ListWorkersAsync()).OrderBy(w => w.Id, StringComparer.Ordinal).ToList();
        Assert.Equal(["w1", "w2"], workers.Select(w => w.Id));
        Assert.Equal(["pdf"], workers[0].Formats);
        Assert.Equal("2026-12-19T10:01:00.000Z", workers[0].At);
        await store.DeleteWorkerAsync("w1");
        await store.DeleteWorkerAsync("never");
        Assert.Equal(["w2"], (await store.ListWorkersAsync()).Select(w => w.Id));
    }
}

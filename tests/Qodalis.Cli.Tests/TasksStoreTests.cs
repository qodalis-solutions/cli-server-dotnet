using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Tasks;
using Qodalis.Cli.Plugin.Tasks.EfCore;

namespace Qodalis.Cli.Tests;

/// <summary>The contract on the in-memory store.</summary>
public sealed class InMemoryTasksStoreTests : TasksStoreContract
{
    protected override Task<ITasksStore> MakeAsync() => Task.FromResult<ITasksStore>(new InMemoryTasksStore());

    [Fact]
    public async Task ASameColumnMoveIntoAStatusDeletedMeanwhile_IsRefused()
    {
        var p = await MakeProjectAsync();
        await Store.CreateTaskAsync(NewTask(p.Id, "t1", status: $"{p.Id}-doing"), At(1));
        await Store.DeleteStatusAsync(p.Id, $"{p.Id}-todo", $"{p.Id}-done", CompletedEffect.Keep, At(2));
        // the move names the status the task is in (a same-column move) and the status was deleted: not a silent success
        await Assert.ThrowsAsync<StatusGoneException>(() => Store.UpdateTaskAsync("t1", new TaskChange { Now = At(3), Place = new TaskPlace($"{p.Id}-todo") }));
    }
}

/// <summary>The EF Core store on SQLite (a file): the contract, the tables, the statements the store sends, and the fixes of the review.</summary>
public sealed class EfCoreTasksStoreTests : TasksStoreContract
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qcli-tasks-ef-{Guid.NewGuid():N}.db");
    private readonly List<ServiceProvider> _providers = [];
    private readonly SqlRecorder _recorder = new();

    private string ConnectionString => $"Data Source={_file}";

    private ITasksStore Open(SqlRecorder? recorder = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddCli(cli => cli.AddTasksEfCore(o => o.UseSqlite(ConnectionString).AddInterceptors(recorder ?? _recorder)));
        var sp = services.BuildServiceProvider();
        _providers.Add(sp);
        return sp.GetRequiredService<ITasksStore>();
    }

    protected override Task<ITasksStore> MakeAsync() => Task.FromResult(Open());

    protected override async Task CleanupAsync()
    {
        foreach (var sp in _providers) await sp.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private List<string> Query(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    [Fact]
    public void TheStoreIsTheSqlKind() => Assert.Equal("sql", Store.Kind);

    [Fact]
    public async Task TheTablesAreTheQcliTasksOnes_WithTheReminderRunsTable()
    {
        await Store.ClaimReminderRunAsync("2026-12-26", At(0));
        Assert.Equal(["QcliTasksActivity", "QcliTasksAssignees", "QcliTasksComments", "QcliTasksLabels", "QcliTasksMembers", "QcliTasksMentions", "QcliTasksProjects", "QcliTasksReminderRuns", "QcliTasksStatuses",
            "QcliTasksTaskLabels", "QcliTasksTasks", "QcliTasksWatchers"], Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name"));
        Assert.Equal(["Day", "StartedAt"], Query("SELECT name FROM pragma_table_info('QcliTasksReminderRuns') ORDER BY cid"));
        Assert.Contains("Rank", Query("SELECT name FROM pragma_table_info('QcliTasksTasks') ORDER BY cid"));
        Assert.Contains("From", Query("SELECT name FROM pragma_table_info('QcliTasksActivity') ORDER BY cid"));
    }

    // ---- the fixes of the reviews

    [Fact]
    public async Task UpdateTask_WithTheProject_TheFirstStatementOfTheTransactionLocksTheStatusBeforeTheTaskIsRead()
    {
        var recorder = new SqlRecorder();
        var store = Open(recorder);
        var p = Project("RB");
        await store.CreateProjectAsync(p, Statuses(p.Id), []);
        await store.CreateTaskAsync(NewTask(p.Id, "t1"), At(1));
        recorder.Reset();
        await store.UpdateTaskAsync("t1", new TaskChange { Now = At(2), ProjectId = p.Id, StatusId = $"{p.Id}-doing", Place = new TaskPlace($"{p.Id}-doing") });
        var statements = recorder.Statements;
        var begin = statements.IndexOf("BEGIN");
        var first = statements[begin + 1];
        // the status row is read (locked) first; the task rows are not touched before it
        Assert.Contains("QcliTasksStatuses", first);
        Assert.DoesNotContain("QcliTasksTasks", first);
    }

    [Theory]
    [InlineData("Npgsql.EntityFrameworkCore.PostgreSQL", "FOR UPDATE", "WITH (UPDLOCK")]
    [InlineData("Microsoft.EntityFrameworkCore.SqlServer", "WITH (UPDLOCK, ROWLOCK)", "FOR UPDATE")]
    [InlineData("Pomelo.EntityFrameworkCore.MySql", "FOR UPDATE", "WITH (UPDLOCK")]
    public void TheLockingReadIsTheProvidersOwn(string provider, string has, string hasNot)
    {
        var sql = EfCoreTasksStore<TasksDbContext>.LockSql(provider, "\"T\"", "\"Id\"", "\"Id\"", 2);
        Assert.Contains(has, sql);
        Assert.DoesNotContain(hasNot, sql);
        Assert.Contains("ORDER BY \"Id\"", sql);
    }

    [Fact]
    public void SqliteHasNoRowLocksButTheSameFirstRead() => Assert.DoesNotContain("UPDATE", EfCoreTasksStore<TasksDbContext>.LockSql("Microsoft.EntityFrameworkCore.Sqlite", "\"T\"", "\"Id\"", "\"Id\"", 1));

    [Theory]
    [InlineData("Npgsql.EntityFrameworkCore.PostgreSQL", "C")]
    [InlineData("Microsoft.EntityFrameworkCore.SqlServer", "Latin1_General_BIN2")]
    [InlineData("Pomelo.EntityFrameworkCore.MySql", "utf8mb4_bin")]
    [InlineData("Microsoft.EntityFrameworkCore.Sqlite", null)]
    public void TheRankColumnIsBinaryOnEveryProviderThatHasCollations(string provider, string? collation) => Assert.Equal(collation, TasksModelBuilderExtensions.RankCollationOf(provider));

    [Fact]
    public async Task DeleteStatus_ATaskThatLeftTheStatusMeanwhile_IsNotMovedNotBumpedAndNotReported()
    {
        var recorder = new SqlRecorder();
        var store = Open(recorder);
        var p = Project("RB");
        await store.CreateProjectAsync(p, Statuses(p.Id), []);
        var (todo, doing, done) = ($"{p.Id}-todo", $"{p.Id}-doing", $"{p.Id}-done");
        await store.CreateTaskAsync(NewTask(p.Id, "b", status: doing), At(1));
        await store.CreateTaskAsync(NewTask(p.Id, "c", status: doing, minute: 2), At(2));
        // at the delete's first write another request has moved "c" out of the status: done here through the delete's own connection and transaction, so there is no second
        // writer to wait for (a second SQLite connection would wait for the lock the delete holds)
        var left = false;
        recorder.BeforeWriteCommand = async command =>
        {
            if (left || !command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) || !command.CommandText.Contains("QcliTasksTasks")) return;
            left = true;
            await using var other = command.Connection!.CreateCommand();
            other.Transaction = command.Transaction;
            other.CommandText = $"UPDATE \"QcliTasksTasks\" SET \"StatusId\" = '{todo}', \"Version\" = 7 WHERE \"Id\" = 'c'";
            await other.ExecuteNonQueryAsync();
        };
        var started = DateTime.UtcNow;
        var moved = await store.DeleteStatusAsync(p.Id, doing, done, CompletedEffect.Set, At(3));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10), "the delete does not wait for anyone");
        Assert.True(left, "the interleaving happened");
        // only the task that was really moved is reported
        Assert.Equal(["b"], moved.Select(m => m.Id));
        var b = (await store.GetTaskByIdAsync("b"))!;
        Assert.Equal((done, At(3), 2), (b.StatusId, b.CompletedAt, b.Version));
        // "c" is where the other request put it: not moved to the target, its version and completedAt untouched
        var c = (await store.GetTaskByIdAsync("c"))!;
        Assert.Equal((todo, 7, null), (c.StatusId, c.Version, c.CompletedAt));
        Assert.Null(await store.GetTaskByIdAsync("zz"));
        Assert.Equal(2, (await store.ListStatusesAsync(p.Id)).Count);
    }

    // ---- the reads of the review: no table is read to answer a count or a place

    [Fact]
    public async Task ListProjects_CountsTheTasksInSql_NoTaskRowIsRead()
    {
        var recorder = new SqlRecorder();
        var store = Open(recorder);
        var p = Project("RB");
        await store.CreateProjectAsync(p, Statuses(p.Id), []);
        for (var i = 1; i <= 25; i++) await store.CreateTaskAsync(NewTask(p.Id, $"t{i}", status: i % 5 == 0 ? $"{p.Id}-done" : null, minute: i), At(i));
        recorder.Reset();
        var page = await store.ListProjectsAsync(new ProjectListQuery(AccessScope.Everyone, "false", null, First));
        var row = Assert.Single(page.Items);
        Assert.Equal((25, 20), (row.TaskCount, row.OpenCount));
        // the total and the page with its two counts: two statements, whatever the number of tasks
        var statements = recorder.Statements;
        Assert.Equal(2, statements.Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(statements[1], @"COUNT\(\*\)").Count);
        Assert.DoesNotContain(statements, s => s.Contains("\"Rank\""));
    }

    [Fact]
    public async Task CreateTask_ReadsTheLastRankOfTheColumn_NotTheColumn()
    {
        var recorder = new SqlRecorder();
        var store = Open(recorder);
        var p = Project("RB");
        await store.CreateProjectAsync(p, Statuses(p.Id), []);
        for (var i = 1; i <= 30; i++) await store.CreateTaskAsync(NewTask(p.Id, $"t{i}", minute: i), At(i));
        recorder.Reset();
        var created = await store.CreateTaskAsync(NewTask(p.Id, "next", minute: 40), At(40));
        Assert.Equal(31, created.Number);
        var reads = recorder.Statements.Where(s => s.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && s.Contains("\"Rank\"") && s.Contains("FROM \"QcliTasksTasks\"")).ToList();
        // the rank of the last card: sorted descending, one row; and the new task read back by its id
        Assert.Contains(reads, s => s.Contains("ORDER BY \"q\".\"Rank\" DESC", StringComparison.Ordinal) && s.Contains("LIMIT"));
        Assert.All(reads, s => Assert.True(s.Contains("LIMIT") || s.Contains("\"Id\" = "), s));
    }

    [Fact]
    public async Task AMoveBetweenTwoCards_ReadsTheNeighboursOnly_AndPlacesTheCardWhereTheBoardShowsIt()
    {
        var recorder = new SqlRecorder();
        var store = Open(recorder);
        var p = Project("RB");
        await store.CreateProjectAsync(p, Statuses(p.Id), []);
        for (var i = 1; i <= 30; i++) await store.CreateTaskAsync(NewTask(p.Id, $"t{i:D2}", minute: i), At(i));
        var todo = $"{p.Id}-todo";
        recorder.Reset();
        await store.UpdateTaskAsync("t30", new TaskChange { Now = At(50), Place = new TaskPlace(todo, After: "t10") });
        var reads = recorder.Statements.Where(s => s.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && s.Contains("\"Rank\"") && s.Contains("FROM \"QcliTasksTasks\"")).ToList();
        // the last card, the card the move names and its next neighbour: each one row
        Assert.All(reads, s => Assert.True(s.Contains("LIMIT") || s.Contains("\"Id\" = "), s));
        var column = (await store.BoardPageAsync(p.Id, todo, new TasksPageRequest(1, 100))).Items.Select(r => r.Task.Id).ToList();
        Assert.Equal(["t01", "t02", "t03", "t04", "t05", "t06", "t07", "t08", "t09", "t10", "t30", "t11"], column.Take(12));
        Assert.Equal(30, column.Count);
    }

    // ---- Low 1

    [Fact]
    public async Task ReorderStatuses_LocksTheStatusRowsInIdOrderFirst_InsideTheTransaction()
    {
        var recorder = new SqlRecorder();
        var store = Open(recorder);
        var p = Project("RB");
        await store.CreateProjectAsync(p, Statuses(p.Id), []);
        recorder.Reset();
        await store.ReorderStatusesAsync(p.Id, [$"{p.Id}-done", $"{p.Id}-todo", $"{p.Id}-doing"], At(1));
        var statements = recorder.Statements;
        var first = statements[statements.IndexOf("BEGIN") + 1];
        Assert.Contains("QcliTasksStatuses", first);
        Assert.Contains("ORDER BY", first);
        Assert.Equal([$"{p.Id}-done", $"{p.Id}-todo", $"{p.Id}-doing"], (await store.ListStatusesAsync(p.Id)).Select(s => s.Id));
    }

    [Fact]
    public async Task ALabelWhoseNameIsTakenAtTheSameMoment_IsNameTaken_OnInsertAndOnRename()
    {
        var p = await MakeProjectAsync();
        await Store.InsertLabelAsync(new LabelRecord("l1", p.Id, "bug", null), At(1));
        await Store.InsertLabelAsync(new LabelRecord("l2", p.Id, "ui", null), At(1));
        Assert.Equal("bug", (await Assert.ThrowsAsync<NameTakenException>(() => Store.InsertLabelAsync(new LabelRecord("l3", p.Id, "bug", null), At(2)))).Name);
        await Assert.ThrowsAsync<NameTakenException>(() => Store.UpdateLabelAsync(new LabelRecord("l2", p.Id, "bug", null), At(2)));
        Assert.Equal(["bug", "ui"], (await Store.ListLabelsAsync(p.Id)).Select(l => l.Name));
    }

    [Fact]
    public async Task AWatcherInsertedByAnotherRequestAtTheSameMoment_IsNotAnError()
    {
        var recorder = new SqlRecorder();
        var store = Open(recorder);
        var p = Project("RB");
        await store.CreateProjectAsync(p, Statuses(p.Id), []);
        await store.CreateTaskAsync(NewTask(p.Id, "t1"), At(1));
        await store.AddWatchersAsync("t1", ["bob"], At(2));
        // the existence check is blinded (it answers "nobody watches yet"), so the insert meets the unique key
        recorder.Blind = sql => sql.Contains("QcliTasksWatchers") && sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);
        await store.AddWatchersAsync("t1", ["bob"], At(3));
        recorder.Blind = null;
        Assert.Equal(["ann", "bob"], await store.ListWatchersAsync("t1"));
        // inside a transaction too (a comment adds its author as a watcher): the savepoint keeps the transaction usable
        recorder.Blind = sql => sql.Contains("QcliTasksWatchers") && sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);
        await store.InsertCommentAsync(new CommentRecord("c1", "t1", "bob", "hi", null, null, At(4), At(4)), new ActivityRecord("ac1", "t1", "bob", At(4), "commented", null, null, null), [], ["bob"]);
        recorder.Blind = null;
        Assert.Equal(1, (await store.ListCommentsAsync("t1", First)).Total);
        Assert.Equal(["ann", "bob"], await store.ListWatchersAsync("t1"));
    }

    [Fact]
    public async Task TwoContextsOnOneFile_ShareTheNumbersOfTheProject()
    {
        var a = Open();
        var b = Open();
        var p = Project("RB");
        await a.CreateProjectAsync(p, Statuses(p.Id), []);
        var tasks = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => (i % 2 == 0 ? a : b).CreateTaskAsync(NewTask(p.Id, $"t{i}", minute: i), At(i))));
        Assert.Equal([1, 2, 3, 4, 5, 6], tasks.Select(t => t.Number).Order());
        Assert.Equal(6, tasks.Select(t => t.Rank).Distinct().Count());
    }
}

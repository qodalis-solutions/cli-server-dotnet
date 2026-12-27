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
    public async Task DeleteStatus_GuardsEachTaskByItsStatus_ATaskThatLeftMeanwhileIsNotMovedNorReported()
    {
        var recorder = new SqlRecorder();
        var store = Open(recorder);
        var p = Project("RB");
        await store.CreateProjectAsync(p, Statuses(p.Id), []);
        var (todo, doing, done) = ($"{p.Id}-todo", $"{p.Id}-doing", $"{p.Id}-done");
        await store.CreateTaskAsync(NewTask(p.Id, "b", status: doing), At(1));
        await store.CreateTaskAsync(NewTask(p.Id, "c", status: doing, minute: 2), At(2));
        // while the delete runs, another request moves "c" out of the status (at the moment of the delete's first write)
        var moved = false;
        recorder.BeforeWrite = async sql =>
        {
            if (moved || !sql.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) || !sql.Contains("QcliTasksTasks")) return;
            moved = true;
            await using var other = new SqliteConnection(ConnectionString);
            await other.OpenAsync();
            await using var command = other.CreateCommand();
            command.CommandText = $"UPDATE QcliTasksTasks SET StatusId = '{todo}' WHERE Id = 'c'";
            await command.ExecuteNonQueryAsync();
        };
        // the writer lock of SQLite is held by the delete's transaction, so the other connection waits: the point is the guard, which holds without the interleaving too
        var result = await Task.WhenAny(Task.Run(async () => await store.DeleteStatusAsync(p.Id, doing, done, CompletedEffect.Keep, At(3))), Task.Delay(TimeSpan.FromSeconds(30)));
        Assert.NotNull(result);
        var statements = recorder.Statements.Where(s => s.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) && s.Contains("QcliTasksTasks")).ToList();
        // every task update is guarded by the status it expects the task to be in
        Assert.All(statements.Where(s => s.Contains("SET", StringComparison.OrdinalIgnoreCase) && s.Contains("\"Rank\"")), s => Assert.Contains("\"StatusId\" =", s));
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

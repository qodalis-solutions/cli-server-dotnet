using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Tasks;
using Qodalis.Cli.Plugin.Tasks.EfCore;

namespace Qodalis.Cli.Tests;

/// <summary>
/// A SQL Server for the tests (connection string of an administrator in <c>QCLI_TEST_MSSQL</c>, e.g. <c>Server=127.0.0.1,1433;User Id=sa;Password=...;TrustServerCertificate=True</c>; the tests
/// are skipped without it). The EF Core SQL Server provider is not referenced by the tests (the host must stay without it: <c>PluginEntriesTests</c>), so it is loaded here from
/// the NuGet cache into a load context of its own, as an installed driver plugin is.
/// </summary>
public static class MssqlTestSupport
{
    public static string? Configured => Environment.GetEnvironmentVariable("QCLI_TEST_MSSQL") is { Length: > 0 } v ? v : null;

    public static void RequireServer() => Skip.If(Configured == null, "QCLI_TEST_MSSQL is not set");

    private static MethodInfo? _use;

    private static MethodInfo UseSqlServer()
    {
        if (_use != null) return _use;
        var root = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } p ? p : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        var package = Path.Combine(root, "microsoft.entityframeworkcore.sqlserver");
        var version = Directory.GetDirectories(package).OrderByDescending(d => d, StringComparer.Ordinal).First();
        var dll = Path.Combine(version, "lib", "net10.0", "Microsoft.EntityFrameworkCore.SqlServer.dll");
        var assembly = new AssemblyLoadContext("tasks-test-mssql").LoadFromAssemblyPath(dll);
        return _use = assembly.GetType("Microsoft.EntityFrameworkCore.SqlServerDbContextOptionsExtensions")!.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == "UseSqlServer" && !m.IsGenericMethod && m.GetParameters() is var ps && ps.Length == 3 && ps[0].ParameterType == typeof(DbContextOptionsBuilder) && ps[1].ParameterType == typeof(string));
    }

    public static void Use(DbContextOptionsBuilder options, string connectionString) => UseSqlServer().Invoke(null, [options, connectionString, null]);

    /// <summary>Creates a database and returns its connection string and a function that drops it.</summary>
    public static async Task<(string ConnectionString, Func<Task> Drop)> NewDatabaseAsync()
    {
        RequireServer();
        var admin = Configured!;
        var name = "qcli_" + Guid.NewGuid().ToString("N");
        await using (var connection = new SqlConnection(admin))
        {
            await connection.OpenAsync();
            await using var create = new SqlCommand($"CREATE DATABASE [{name}]", connection);
            await create.ExecuteNonQueryAsync();
        }
        var own = new SqlConnectionStringBuilder(admin) { InitialCatalog = name }.ConnectionString;
        return (own, async () =>
        {
            SqlConnection.ClearAllPools();
            await using var connection = new SqlConnection(admin);
            await connection.OpenAsync();
            await using var drop = new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE IF EXISTS [{name}]", connection);
            await drop.ExecuteNonQueryAsync();
        });
    }
}

/// <summary>A host's own context with the tasks tables in its model, as the README shows it: the plain <c>ApplyQcliTasks()</c>, so no collation on the rank column.</summary>
public sealed class TasksHostTestContext(DbContextOptions<TasksHostTestContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyQcliTasks();
}

/// <summary>
/// The store contract on a real database, and what only one with row locks and several connections can show: the numbers, the claim of a reminder day, the order of the locks.
/// Subclasses say which database (their tests are skipped when none is configured).
/// </summary>
public abstract class TasksRealDatabaseContract : TasksStoreContract
{
    private readonly List<ServiceProvider> _providers = [];
    private Func<Task>? _drop;

    protected abstract Task<(string ConnectionString, Func<Task> Drop)> NewDatabaseAsync();

    protected abstract ITasksStore Make(string connectionString, SqlRecorder? recorder, List<ServiceProvider> providers);

    private string _connectionString = "";

    protected string ConnectionString => _connectionString;

    protected ITasksStore Open(SqlRecorder? recorder = null) => Make(_connectionString, recorder, _providers);

    protected override async Task<ITasksStore> MakeAsync()
    {
        (_connectionString, _drop) = await NewDatabaseAsync();
        return Open();
    }

    protected override async Task CleanupAsync()
    {
        foreach (var sp in _providers) await sp.DisposeAsync();
        if (_drop != null) await _drop();
    }

    [SkippableFact]
    public async Task TwoReplicasOnOneDatabase_ShareTheNumbersOfTheProject_AndEveryCardHasItsOwnRank()
    {
        var a = Open();
        var b = Open();
        var p = Project("RB");
        await a.CreateProjectAsync(p, Statuses(p.Id), []);
        var tasks = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => (i % 2 == 0 ? a : b).CreateTaskAsync(NewTask(p.Id, $"t{i}", minute: i), At(i)))));
        Assert.Equal(Enumerable.Range(1, 20), tasks.Select(t => t.Number).Order());
        Assert.Equal(20, tasks.Select(t => t.Rank).Distinct().Count());
        var column = (await a.BoardPageAsync(p.Id, $"{p.Id}-todo", new TasksPageRequest(1, 100))).Items.Select(r => r.Task.Rank).ToList();
        Assert.Equal(column.Order(StringComparer.Ordinal), column);
    }

    [SkippableFact]
    public async Task TheClaimOfAReminderDay_IsWonByExactlyOneReplica()
    {
        var a = Open();
        var b = Open();
        for (var round = 0; round < 10; round++)
        {
            var day = $"2026-12-{round + 1:D2}";
            using var gate = new ManualResetEventSlim(false);
            var ta = Task.Run(() => { gate.Wait(); return a.ClaimReminderRunAsync(day, At(round)); });
            var tb = Task.Run(() => { gate.Wait(); return b.ClaimReminderRunAsync(day, At(round)); });
            gate.Set();
            Assert.Single((await Task.WhenAll(ta, tb)).Where(x => x));
        }
    }

    [SkippableFact]
    public async Task ADeleteOfAStatusAndAReorderOfTheStatusesAtOnce_NeitherFails_TheLocksAreTakenInOneOrder()
    {
        var a = Open();
        var b = Open();
        for (var round = 0; round < 6; round++)
        {
            var p = Project($"R{round}");
            await a.CreateProjectAsync(p, Statuses(p.Id), []);
            await a.CreateTaskAsync(NewTask(p.Id, $"x{round}", status: $"{p.Id}-doing"), At(1));
            var (todo, doing, done) = ($"{p.Id}-todo", $"{p.Id}-doing", $"{p.Id}-done");
            using var gate = new ManualResetEventSlim(false);
            var delete = Task.Run(() => { gate.Wait(); return a.DeleteStatusAsync(p.Id, doing, done, CompletedEffect.Keep, At(2)); });
            var reorder = Task.Run(() => { gate.Wait(); return b.ReorderStatusesAsync(p.Id, [done, doing, todo], At(2)); });
            var create = Task.Run(() => { gate.Wait(); return b.CreateTaskAsync(NewTask(p.Id, $"y{round}", status: doing, minute: 3), At(3)); });
            gate.Set();
            await reorder;
            await delete;
            // the create either landed before the delete (and was moved with the others) or found the status gone: both are answers, a 500 is not
            try
            {
                await create;
            }
            catch (StatusGoneException)
            {
            }
            Assert.DoesNotContain(doing, (await a.ListStatusesAsync(p.Id)).Select(s => s.Id));
            Assert.Equal(done, (await a.GetTaskByIdAsync($"x{round}"))!.StatusId);
        }
    }
}

/// <summary>The tasks store on PostgreSQL with the plugin's own context (runs when <c>QCLI_TEST_POSTGRES</c> is set).</summary>
public sealed class EfCorePostgresTasksStoreTests : TasksRealDatabaseContract
{
    protected override Task<(string ConnectionString, Func<Task> Drop)> NewDatabaseAsync() => PostgresTestSupport.NewDatabaseAsync();

    protected override ITasksStore Make(string connectionString, SqlRecorder? recorder, List<ServiceProvider> providers)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddCli(cli => cli.AddTasksEfCore(o =>
        {
            o.UseNpgsql(connectionString);
            if (recorder != null) o.AddInterceptors(recorder);
        }));
        var sp = services.BuildServiceProvider();
        providers.Add(sp);
        return sp.GetRequiredService<ITasksStore>();
    }

    [SkippableFact]
    public async Task TheRankColumnOfThePluginsOwnContext_IsCreatedWithTheBinaryCollationC()
    {
        await Store.ReadyAsync();
        await using var connection = new Npgsql.NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT collation_name FROM information_schema.columns WHERE column_name = 'Rank'", connection);
        Assert.Equal("C", await command.ExecuteScalarAsync());
    }
}

/// <summary>
/// The tasks store on PostgreSQL in a host's own context whose model has no collation on the rank column (the README's plain <c>ApplyQcliTasks()</c>): the order is the same by code
/// unit, because the store sorts with the binary collation itself (runs when <c>QCLI_TEST_POSTGRES</c> is set).
/// </summary>
public sealed class EfCorePostgresHostContextTasksStoreTests : TasksRealDatabaseContract
{
    protected override Task<(string ConnectionString, Func<Task> Drop)> NewDatabaseAsync() => PostgresTestSupport.NewDatabaseAsync();

    protected override ITasksStore Make(string connectionString, SqlRecorder? recorder, List<ServiceProvider> providers)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<TasksHostTestContext>(o =>
        {
            o.UseNpgsql(connectionString);
            if (recorder != null) o.AddInterceptors(recorder);
        });
        services.AddSingleton<ITasksStore>(sp => new EfCoreTasksStore<TasksHostTestContext>(sp, new EfCoreTasksStoreOptions { EnsureCreated = true }));
        var sp = services.BuildServiceProvider();
        providers.Add(sp);
        return sp.GetRequiredService<ITasksStore>();
    }

    [SkippableFact]
    public async Task TheColumnHasTheDatabasesDefaultCollation_YetTheBoardIsInCodeUnitOrder()
    {
        PostgresTestSupport.RequireServer();
        await Store.ReadyAsync();
        var p = await MakeProjectAsync();
        var todo = $"{p.Id}-todo";
        foreach (var (id, rank, minute) in new[] { ("a", "a1", 1), ("b", "B1", 2), ("c", "a2", 3), ("d", "B2", 4), ("e", "Z", 5) })
        {
            var made = NewTask(p.Id, id, minute: minute);
            await Store.CreateTaskAsync(new NewTask { Task = made.Task, Rank = rank, Activity = made.Activity, Watchers = made.Watchers }, At(minute));
        }
        // "B1" < "B2" < "Z" < "a1" < "a2" by code unit; en_US puts every "a" before every "B"
        Assert.Equal(["b", "d", "e", "a", "c"], (await Store.BoardPageAsync(p.Id, todo, First)).Items.Select(r => r.Task.Id));
        Assert.Equal("c", (await Store.LastRankAsync(todo))!.Id);
        var window = await Store.ColumnWindowAsync(todo, null, before: "a", after: "e");
        Assert.Equal(("e", "a"), (window.Before!.Prev!.Id, window.After!.Next!.Id));
    }
}

/// <summary>The tasks store on SQL Server (runs when <c>QCLI_TEST_MSSQL</c> is set).</summary>
public sealed class EfCoreSqlServerTasksStoreTests : TasksRealDatabaseContract
{
    protected override Task<(string ConnectionString, Func<Task> Drop)> NewDatabaseAsync() => MssqlTestSupport.NewDatabaseAsync();

    protected override ITasksStore Make(string connectionString, SqlRecorder? recorder, List<ServiceProvider> providers)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddCli(cli => cli.AddTasksEfCore(o =>
        {
            MssqlTestSupport.Use(o, connectionString);
            if (recorder != null) o.AddInterceptors(recorder);
        }));
        var sp = services.BuildServiceProvider();
        providers.Add(sp);
        return sp.GetRequiredService<ITasksStore>();
    }
}

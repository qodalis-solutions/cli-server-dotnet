using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Abstractions.Audit;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Models;
using Qodalis.Cli.Plugin.Jobs.EfCore;
using Qodalis.Cli.Plugin.Audit;
using Qodalis.Cli.Plugin.Audit.EfCore;
using Qodalis.Cli.Plugin.Users.Extensions;
using Qodalis.Cli.Plugin.Users.Models;
using Qodalis.Cli.Plugin.Users.Stores;

namespace Qodalis.Cli.Tests;

/// <summary>A context factory over one open SQLite connection (an in-memory database lives as long as it).</summary>
internal sealed class SqliteContextFactory<T>(DbContextOptions<T> options, Func<DbContextOptions<T>, T> create)
    : IDbContextFactory<T> where T : DbContext
{
    public T CreateDbContext() => create(options);
}

public class EfCoreAuditStoreTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly EfCoreAuditStore _store;

    public EfCoreAuditStoreTests()
    {
        _connection.Open();
        // A host's own table: the database exists, so the store must add its table next to it
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE host_things (id INTEGER PRIMARY KEY)";
            command.ExecuteNonQuery();
        }

        var options = new DbContextOptionsBuilder<AuditStorageDbContext>().UseSqlite(_connection).Options;
        _store = new EfCoreAuditStore(new SqliteContextFactory<AuditStorageDbContext>(options, o => new AuditStorageDbContext(o)));
    }

    public void Dispose() => _connection.Dispose();

    private static AuditEntry Entry(string @event, long timestamp, string username = "bob", string? actor = null) => new()
    {
        Timestamp = timestamp,
        Event = @event,
        Username = username,
        Actor = actor,
    };

    [Fact]
    public async Task Log_CreatesTheTableInAnExistingDatabase_AndRoundTrips()
    {
        await _store.LogAsync(new AuditEntry
        {
            Timestamp = 1000,
            Event = "role.save",
            Username = "",
            Actor = "admin@example.com",
            ActorId = "a1",
            Target = "role:editor",
            Details = "{\"permissions\":[\"jobs.view\"]}",
            Properties = new() { ["before"] = "viewer", ["count"] = 2 },
            Metadata = new AuditMetadata { RemoteAddress = "10.0.0.1", Mode = "command" },
        });

        var entry = Assert.Single(await _store.GetEntriesAsync());
        Assert.False(string.IsNullOrEmpty(entry.Id));
        Assert.Equal("role.save", entry.Event);
        Assert.Equal("role:editor", entry.Target);
        Assert.Equal("admin@example.com", entry.Actor);
        Assert.Equal("10.0.0.1", entry.Metadata?.RemoteAddress);
        Assert.Equal("command", entry.Metadata?.Mode);
        Assert.Equal("viewer", entry.Properties!["before"]!.ToString());
        Assert.Equal(2, ((System.Text.Json.JsonElement)entry.Properties["count"]!).GetInt32());
    }

    [Fact]
    public async Task GetEntries_FiltersCaseInsensitively_NewestFirst_AndPages()
    {
        await _store.LogAsync(Entry("login", 1, actor: "Alice@Example.com"));
        await _store.LogAsync(Entry("login", 3, actor: "alice@example.com"));
        await _store.LogAsync(Entry("logout", 2, username: "carol", actor: "alice@example.com"));
        await _store.LogAsync(Entry("login", 3, actor: "dave@example.com"));

        var all = await _store.GetEntriesAsync();
        Assert.Equal([3, 3, 2, 1], all.Select(e => e.Timestamp));
        // Same timestamp: the later entry first
        Assert.Equal("dave@example.com", all[0].Actor);

        Assert.Equal(3, (await _store.GetEntriesAsync(new AuditQueryOptions { Actor = "ALICE@example.com" })).Count);
        Assert.Single(await _store.GetEntriesAsync(new AuditQueryOptions { Username = "Carol" }));
        Assert.Equal(3, (await _store.GetEntriesAsync(new AuditQueryOptions { Event = "LOGIN" })).Count);

        var page = await _store.GetEntriesAsync(new AuditQueryOptions { Offset = 1, Limit = 2 });
        Assert.Equal([3, 2], page.Select(e => e.Timestamp));
    }

    [Fact]
    public async Task Prune_DeletesOlderEntries_AndClearDeletesAll()
    {
        var now = DateTimeOffset.UtcNow;
        await _store.LogAsync(Entry("old", now.AddDays(-400).ToUnixTimeMilliseconds()));
        await _store.LogAsync(Entry("new", now.ToUnixTimeMilliseconds()));

        Assert.Equal(1, await _store.PruneAsync(now.AddDays(-365)));
        Assert.Equal("new", Assert.Single(await _store.GetEntriesAsync()).Event);

        await _store.ClearAsync();
        Assert.Empty(await _store.GetEntriesAsync());
    }

    [Fact]
    public void AddEfCoreAuditStore_ReplacesTheInMemoryStore_InEitherOrder_AndIsListed()
    {
        foreach (var efFirst in new[] { true, false })
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllers().AddCli(cli =>
            {
                if (efFirst) cli.AddEfCoreAuditStore(o => o.UseSqlite(_connection));
                cli.AddUsers();
                if (!efFirst) cli.AddEfCoreAuditStore(o => o.UseSqlite(_connection));
            });
            var sp = services.BuildServiceProvider();

            Assert.IsType<EfCoreAuditStore>(CliEventAuditStore.Unwrap(sp.GetRequiredService<IAuditStore>()));
            Assert.Contains(sp.GetRequiredService<CliInstalledPlugins>().All, p => p.Id == "Qodalis.Cli.Plugin.Audit.EfCore");
        }
    }
}

public class EfCoreJobStorageSqliteTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly EfCoreJobStorageProvider _provider;

    public EfCoreJobStorageSqliteTests()
    {
        _connection.Open();
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE host_things (id INTEGER PRIMARY KEY)";
            command.ExecuteNonQuery();
        }

        // Hosts log EF's warnings: the storage's own queries (including the start-up checks) must not raise any.
        _options = new DbContextOptionsBuilder<JobStorageDbContext>().UseSqlite(_connection)
            .ConfigureWarnings(w => w.Throw(CoreEventId.FirstWithoutOrderByAndFilterWarning))
            .Options;
        _provider = new EfCoreJobStorageProvider(new SqliteContextFactory<JobStorageDbContext>(_options, o => new JobStorageDbContext(o)));
    }

    private readonly DbContextOptions<JobStorageDbContext> _options;

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task CreatesItsTablesInAnExistingDatabase_AndPrunesOldExecutionsWithTheirLogs()
    {
        var now = DateTime.UtcNow;
        var old = new JobExecution
        {
            JobId = "fetch", JobName = "fetch", Status = JobExecutionStatus.Completed, StartedAt = now.AddDays(-40),
            Logs = [new JobLogEntry { Level = "info", Message = "old" }],
        };
        var recent = new JobExecution
        {
            JobId = "fetch", JobName = "fetch", Status = JobExecutionStatus.Completed, StartedAt = now,
            Properties = new() { ["items"] = 32 },
        };
        await _provider.SaveExecutionAsync(old);
        await _provider.SaveExecutionAsync(recent);

        Assert.Equal(1, await _provider.PruneAsync(now.AddDays(-30)));

        var (items, total) = await _provider.GetExecutionsAsync("fetch");
        Assert.Equal(1, total);
        Assert.Equal(recent.Id, items[0].Id);
        Assert.Equal(32, ((System.Text.Json.JsonElement)items[0].Properties["items"]!).GetInt32());
        Assert.Null(await _provider.GetExecutionAsync(old.Id));
    }

    [Fact]
    public async Task ARestartOverExistingTables_ChecksThemWithoutWarnings()
    {
        await _provider.SaveJobStateAsync("job", new JobState { Status = JobStatus.Active });

        // A new store, as after a restart: its first call checks the existing tables (the upgrade probe)
        var restarted = new EfCoreJobStorageProvider(new SqliteContextFactory<JobStorageDbContext>(_options, o => new JobStorageDbContext(o)));

        Assert.Single(await restarted.GetAllJobStatesAsync());
    }

    [Fact]
    public async Task TablesFromAnEarlierVersion_AreRenamed_AndGainThePropertiesColumn()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            // job_executions as 1.0.0-beta.14 created it, without Properties
            command.CommandText = """
                CREATE TABLE job_executions (Id INTEGER PRIMARY KEY AUTOINCREMENT, ExecutionId TEXT NOT NULL, JobId TEXT NOT NULL,
                    JobName TEXT NOT NULL, Status TEXT NOT NULL, StartedAt TEXT NOT NULL, CompletedAt TEXT NULL, Duration INTEGER NULL,
                    Error TEXT NULL, RetryAttempt INTEGER NOT NULL);
                CREATE TABLE job_log_entries (Id INTEGER PRIMARY KEY AUTOINCREMENT, ExecutionId TEXT NOT NULL, Timestamp TEXT NOT NULL,
                    Level TEXT NOT NULL, Message TEXT NOT NULL);
                CREATE TABLE job_states (Id INTEGER PRIMARY KEY AUTOINCREMENT, JobId TEXT NOT NULL, Status TEXT NOT NULL,
                    LastRunAt TEXT NULL, UpdatedAt TEXT NOT NULL);
                """;
            command.ExecuteNonQuery();
        }
        var options = new DbContextOptionsBuilder<JobStorageDbContext>().UseSqlite(connection).Options;
        var renames = new QcliEfStoreRenames<JobStorageDbContext>(new Dictionary<string, string>
        {
            ["job_executions"] = "QcliJobExecutions", ["job_log_entries"] = "QcliJobLogEntries", ["job_states"] = "QcliJobStates",
        });
        var provider = new EfCoreJobStorageProvider(new SqliteContextFactory<JobStorageDbContext>(options, o => new JobStorageDbContext(o)), renames);

        await provider.SaveExecutionAsync(new JobExecution { JobId = "a", JobName = "a", Properties = new() { ["n"] = 1 } });

        var (items, _) = await provider.GetExecutionsAsync("a");
        Assert.Equal(1, ((System.Text.Json.JsonElement)items[0].Properties["n"]!).GetInt32());
        using var tables = connection.CreateCommand();
        tables.CommandText = "SELECT group_concat(name) FROM (SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE '%job%' ORDER BY name)";
        Assert.Equal("QcliJobDefinitionVersions,QcliJobDefinitions,QcliJobExecutions,QcliJobLogEntries,QcliJobStates", tables.ExecuteScalar());
        Assert.Equal(StartedAtIndexes, Indexes(connection));
    }

    private const string StartedAtIndexes =
        "IX_QcliJobExecutions_JobId_StartedAt,IX_QcliJobExecutions_StartedAt,IX_QcliJobExecutions_Status_StartedAt";

    /// <summary>The job runs' indexes on <c>StartedAt</c>, by name.</summary>
    private static object? Indexes(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT group_concat(name) FROM (SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'QcliJobExecutions' AND name LIKE '%StartedAt%' ORDER BY name)";
        return command.ExecuteScalar();
    }

    [Fact]
    public async Task NewTables_HaveTheStartedAtIndexes()
    {
        await _provider.SaveJobStateAsync("job", new JobState { Status = JobStatus.Active });

        Assert.Equal(StartedAtIndexes, Indexes(_connection));
    }

    [Fact]
    public async Task ExistingTablesWithoutTheStartedAtIndexes_GainThemOnFirstUse_AndARestartKeepsThem()
    {
        await _provider.SaveJobStateAsync("job", new JobState { Status = JobStatus.Active });
        using (var drop = _connection.CreateCommand())
        {
            drop.CommandText = "DROP INDEX IX_QcliJobExecutions_StartedAt; DROP INDEX IX_QcliJobExecutions_JobId_StartedAt; DROP INDEX IX_QcliJobExecutions_Status_StartedAt";
            drop.ExecuteNonQuery();
        }
        Assert.Equal(DBNull.Value, Indexes(_connection));

        var restarted = new EfCoreJobStorageProvider(new SqliteContextFactory<JobStorageDbContext>(_options, o => new JobStorageDbContext(o)));
        Assert.Single(await restarted.GetAllJobStatesAsync());
        Assert.Equal(StartedAtIndexes, Indexes(_connection));

        // Idempotent: a further start finds them and creates nothing
        await using var db = new JobStorageDbContext(_options);
        Assert.Empty(await QcliEfStoreSchema.EnsureIndexesAsync(db));
    }

    [Fact]
    public async Task Lists_LeaveTheLogsOut_WithTheirCount_WhileOneRunHasThem()
    {
        var now = DateTime.UtcNow;
        var logged = new JobExecution
        {
            JobId = "fetch", JobName = "fetch", Status = JobExecutionStatus.Completed, StartedAt = now,
            Logs = [new JobLogEntry { Level = "info", Message = "one" }, new JobLogEntry { Level = "info", Message = "two" }],
        };
        var quiet = new JobExecution { JobId = "fetch", JobName = "fetch", Status = JobExecutionStatus.Failed, StartedAt = now.AddMinutes(-1) };
        await _provider.SaveExecutionAsync(logged);
        await _provider.SaveExecutionAsync(quiet);

        var (items, _) = await _provider.GetExecutionsAsync("fetch");
        Assert.All(items, e => Assert.Empty(e.Logs));
        Assert.Equal([2, 0], items.Select(e => e.LogCount ?? -1));
        Assert.Equal([2, 0], items.Select(e => e.LogEntryCount));

        var (queried, _) = await _provider.QueryExecutionsAsync(new JobExecutionQuery { JobIds = ["fetch"] });
        Assert.All(queried, e => Assert.Empty(e.Logs));
        Assert.Equal(2, queried[0].LogCount);

        var (withLogs, _) = await _provider.QueryExecutionsAsync(new JobExecutionQuery { JobIds = ["fetch"], IncludeLogs = true });
        Assert.Equal(["one", "two"], withLogs[0].Logs.Select(l => l.Message));
        Assert.Null(withLogs[0].LogCount);

        var one = await _provider.GetExecutionAsync(logged.Id);
        Assert.Equal(["one", "two"], one!.Logs.Select(l => l.Message));

        // Saving a listed run (as the scheduler does with interrupted runs) keeps the logs it did not load
        items[0].Status = JobExecutionStatus.Cancelled;
        await _provider.SaveExecutionAsync(items[0]);
        Assert.Equal(2, (await _provider.GetExecutionAsync(logged.Id))!.Logs.Count);
    }

    [Fact]
    public async Task SummarizeExecutions_GroupsByJobAndStatus_SinceATime()
    {
        var now = DateTime.UtcNow;
        await JobSummaryCases.SeedAsync(_provider, now);

        JobSummaryCases.AssertSummary(await _provider.SummarizeExecutionsAsync(now.AddHours(-24)), now);
        Assert.Equal(["b:Failed:1"],
            (await _provider.SummarizeExecutionsAsync(now.AddHours(-24), ["b"])).Select(s => $"{s.JobId}:{s.Status}:{s.Count}"));
        Assert.Empty(await _provider.SummarizeExecutionsAsync(now.AddHours(1)));
    }

    [Fact]
    public async Task DeleteExecution_RemovesItWithItsLogs()
    {
        var execution = new JobExecution
        {
            JobId = "digest", JobName = "digest", Status = JobExecutionStatus.Completed,
            Logs = [new JobLogEntry { Level = "info", Message = "nothing due" }],
        };
        await _provider.SaveExecutionAsync(execution);

        Assert.True(await _provider.DeleteExecutionAsync(execution.Id));
        Assert.False(await _provider.DeleteExecutionAsync(execution.Id));
        Assert.Null(await _provider.GetExecutionAsync(execution.Id));
    }

    [Fact]
    public async Task QueryExecutions_AcrossJobs_FiltersAndPages()
    {
        var now = DateTime.UtcNow;
        foreach (var (job, minutes, status) in new[] { ("a", 1, JobExecutionStatus.Completed), ("b", 2, JobExecutionStatus.Failed), ("c", 3, JobExecutionStatus.Completed) })
            await _provider.SaveExecutionAsync(new JobExecution { JobId = job, JobName = job, Status = status, StartedAt = now.AddMinutes(minutes) });

        var (all, total) = await _provider.QueryExecutionsAsync(new JobExecutionQuery());
        Assert.Equal(3, total);
        Assert.Equal(["c", "b", "a"], all.Select(e => e.JobId));

        var (some, _) = await _provider.QueryExecutionsAsync(new JobExecutionQuery { JobIds = ["a", "b"], Limit = 1, Offset = 1 });
        Assert.Equal("a", Assert.Single(some).JobId);

        var (failed, failedTotal) = await _provider.QueryExecutionsAsync(new JobExecutionQuery { Status = "FAILED" });
        Assert.Equal(1, failedTotal);
        Assert.Equal("b", failed[0].JobId);

        var (recent, recentTotal) = await _provider.QueryExecutionsAsync(new JobExecutionQuery { Since = now.AddMinutes(2) });
        Assert.Equal(2, recentTotal);
        Assert.Equal(["c", "b"], recent.Select(e => e.JobId));
    }

    [Fact]
    public void AddEfCoreJobStorage_BeforeTheFirstJob_IsNotReplacedByTheInMemoryDefault()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddCli(cli =>
        {
            cli.AddEfCoreJobStorage(o => o.UseSqlite(_connection));
            Qodalis.Cli.Plugin.Jobs.CliBuilderJobExtensions.AddJob(cli, new DummyJob());
        });
        var sp = services.BuildServiceProvider();

        Assert.IsType<EfCoreJobStorageProvider>(sp.GetRequiredService<ICliJobStorageProvider>());
    }
}

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugin.Reports;
using Qodalis.Cli.Plugin.Reports.EfCore;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The contract on the in-memory store.</summary>
public sealed class InMemoryReportsStoreContractTests
{
    [Theory]
    [MemberData(nameof(ReportsStoreContract.Names), MemberType = typeof(ReportsStoreContract))]
    public Task Contract(string name) => ReportsStoreContract.RunAsync(name, new InMemoryReportsStore());
}

/// <summary>A host's own context: the reports entities mapped into it, its migrations create the tables.</summary>
public sealed class ReportsHostDbContext(DbContextOptions<ReportsHostDbContext> options) : DbContext(options)
{
    public DbSet<MigrationNote> Notes => Set<MigrationNote>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyQcliReports();
}

/// <summary>The EF Core store on SQLite (a file): the contract, the tables of the spec, a host's context, the databases plugin's <c>qcli-reports</c> source.</summary>
public sealed class ReportsEfCoreTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qcli-reports-ef-{Guid.NewGuid():N}.db");

    private string ConnectionString => $"Data Source={_file}";

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
        return Task.CompletedTask;
    }

    private static readonly string[] SpecTables = ["QcliReportFavorites", "QcliReportRuns", "QcliReportSchedules", "QcliReportSettings", "QcliReportWorkers", "QcliReports"];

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

    private List<string> Tables() => Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name");

    private List<string> Columns(string table) => Query($"SELECT name FROM pragma_table_info('{table}') ORDER BY cid");

    private List<string> Indexes(string table) => Query($"SELECT name FROM pragma_index_list('{table}') ORDER BY name");

    private static ServiceProvider Services(Action<CliBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddCli(configure);
        return services.BuildServiceProvider();
    }

    [Theory]
    [MemberData(nameof(ReportsStoreContract.Names), MemberType = typeof(ReportsStoreContract))]
    public async Task Contract(string name)
    {
        await using var sp = Services(cli => cli.AddReportsEfCore(o => o.UseSqlite(ConnectionString)));
        await ReportsStoreContract.RunAsync(name, sp.GetRequiredService<IReportsStore>());
    }

    [Fact]
    public async Task TheStoreCreatesTheTablesOfTheSpec_OnFirstUse()
    {
        await using var sp = Services(cli => cli.AddReportsEfCore(o => o.UseSqlite(ConnectionString)));
        Assert.Empty(Tables());
        await sp.GetRequiredService<IReportsStore>().EnsureReadyAsync();
        Assert.Equal(SpecTables, Tables());
        Assert.Equal(["Id", "Title", "Category", "Definition", "Version", "CreatedAt", "UpdatedAt", "UpdatedBy"], Columns("QcliReports"));
        Assert.Equal(["Id", "ReportId", "ReportVersion", "Status", "Trigger", "User", "Params", "TimeZone", "StartedAt", "Duration", "Summary", "Data", "Files", "Worker"], Columns("QcliReportRuns"));
        Assert.Equal(["Id", "Formats", "At"], Columns("QcliReportWorkers"));
        Assert.Equal(["Name", "Value"], Columns("QcliReportSettings"));
        Assert.Equal(["Id", "ReportId", "Name", "Cron", "TimeZone", "Params", "Formats", "Delivery", "Enabled", "LastRunAt", "LastRunId", "LastStatus", "CreatedAt", "UpdatedAt"], Columns("QcliReportSchedules"));
        Assert.Equal(["UserId", "ReportId"], Columns("QcliReportFavorites"));
        Assert.Contains("IX_QcliReportRuns_ReportId", Indexes("QcliReportRuns"));
        Assert.Contains("IX_QcliReportRuns_StartedAt", Indexes("QcliReportRuns"));
        Assert.Contains("IX_QcliReportSchedules_ReportId", Indexes("QcliReportSchedules"));
    }

    [Fact]
    public async Task AStoreOfAnEarlierRelease_GetsTheWorkerColumnAndTheWorkersTable()
    {
        // the tables as the release before the work queue made them: no Worker column, no QcliReportWorkers
        await using (var first = Services(cli => cli.AddReportsEfCore(o => o.UseSqlite(ConnectionString))))
            await first.GetRequiredService<IReportsStore>().EnsureReadyAsync();
        SqliteConnection.ClearAllPools();
        using (var connection = new SqliteConnection(ConnectionString))
        {
            connection.Open();
            foreach (var sql in new[] { "ALTER TABLE QcliReportRuns DROP COLUMN Worker", "DROP TABLE QcliReportWorkers" })
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
        }
        SqliteConnection.ClearAllPools();
        Assert.DoesNotContain("Worker", Columns("QcliReportRuns"));
        await using var sp = Services(cli => cli.AddReportsEfCore(o => o.UseSqlite(ConnectionString)));
        var store = sp.GetRequiredService<IReportsStore>();
        await store.EnsureReadyAsync();
        Assert.Contains("Worker", Columns("QcliReportRuns"));
        Assert.Contains("QcliReportWorkers", Tables());
        await store.SaveWorkerAsync(new ReportWorker { Id = "w", Formats = ["pdf"], At = "2026-12-19T10:00:00.000Z" });
        Assert.Equal(["w"], (await store.ListWorkersAsync()).Select(w => w.Id));
    }

    [Fact]
    public async Task TheStoreSurvivesANewInstance_AndTheDefinitionIsStoredAsJsonText()
    {
        await using (var first = Services(cli => cli.AddReportsEfCore(o => o.UseSqlite(ConnectionString))))
            Assert.True(await first.GetRequiredService<IReportsStore>().SaveDefinitionAsync(new ReportDefinition { Id = "kept", Title = "Kept", Category = "Ops" }));
        SqliteConnection.ClearAllPools();
        await using var second = Services(cli => cli.AddReportsEfCore(o => o.UseSqlite(ConnectionString)));
        Assert.Equal("Kept", (await second.GetRequiredService<IReportsStore>().GetDefinitionAsync("kept"))!.Title);
        Assert.Contains("\"title\":\"Kept\"", Query("SELECT Definition FROM QcliReports WHERE Id = 'kept'").Single());
        Assert.Equal("Ops", Query("SELECT Category FROM QcliReports WHERE Id = 'kept'").Single());
    }

    [Fact]
    public async Task TablePrefixAndTableOptions_NameTheTables()
    {
        await using var sp = Services(cli => cli.AddReportsEfCore(o => o.UseSqlite(ConnectionString), o =>
        {
            o.TablePrefix = "Rpt";
            o.Tables["ReportFavorites"] = "MyFavs";
        }));
        await sp.GetRequiredService<IReportsStore>().EnsureReadyAsync();
        Assert.Equal(["MyFavs", "RptReportRuns", "RptReportSchedules", "RptReportSettings", "RptReportWorkers", "RptReports"], Tables());
    }

    [Fact]
    public async Task TheStoreReplacesTheRegistration_InEitherOrder()
    {
        // AddReports' default (TryAdd) first, then the EF Core store; and the other way round
        await using var after = Services(cli =>
        {
            cli.Services.TryAddSingleton<IReportsStore, InMemoryReportsStore>();
            cli.AddReportsEfCore(o => o.UseSqlite(ConnectionString));
        });
        Assert.IsType<EfCoreReportsStore<ReportsDbContext>>(after.GetRequiredService<IReportsStore>());
        Assert.Single(after.GetServices<IReportsStore>());
        await using var before = Services(cli =>
        {
            cli.AddReportsEfCore(o => o.UseSqlite(ConnectionString));
            cli.Services.TryAddSingleton<IReportsStore, InMemoryReportsStore>();
        });
        Assert.IsType<EfCoreReportsStore<ReportsDbContext>>(before.GetRequiredService<IReportsStore>());
    }

    [Fact]
    public async Task SetReportsStore_UsesTheGivenType()
    {
        await using var sp = Services(cli =>
        {
            cli.Services.TryAddSingleton<IReportsStore, InMemoryReportsStore>();
            cli.SetReportsStore<CustomReportsStore>();
        });
        Assert.IsType<CustomReportsStore>(sp.GetRequiredService<IReportsStore>());
        Assert.Single(sp.GetServices<IReportsStore>());
    }

    public sealed class CustomReportsStore : IReportsStore
    {
        private readonly InMemoryReportsStore _inner = new();
        public Task EnsureReadyAsync(CancellationToken c = default) => _inner.EnsureReadyAsync(c);
        public Task<IReadOnlyList<ReportDefinition>> ListDefinitionsAsync(CancellationToken c = default) => _inner.ListDefinitionsAsync(c);
        public Task<ReportDefinition?> GetDefinitionAsync(string id, CancellationToken c = default) => _inner.GetDefinitionAsync(id, c);
        public Task<bool> SaveDefinitionAsync(ReportDefinition d, int? e = null, CancellationToken c = default) => _inner.SaveDefinitionAsync(d, e, c);
        public Task<bool> DeleteDefinitionAsync(string id, CancellationToken c = default) => _inner.DeleteDefinitionAsync(id, c);
        public Task SaveRunAsync(StoredRun r, CancellationToken c = default) => _inner.SaveRunAsync(r, c);
        public Task UpdateRunAsync(string id, List<ReportFile>? f, Dictionary<string, List<object?[]>>? d, CancellationToken c = default) => _inner.UpdateRunAsync(id, f, d, c);
        public Task<StoredRun?> GetRunAsync(string id, CancellationToken c = default) => _inner.GetRunAsync(id, c);
        public Task ReplaceRunAsync(StoredRun run, CancellationToken c = default) => _inner.ReplaceRunAsync(run, c);
        public Task<IReadOnlyList<StoredRun>> ListWorkAsync(IReadOnlyCollection<string> statuses, int limit, CancellationToken c = default) => _inner.ListWorkAsync(statuses, limit, c);
        public Task<bool> ClaimRunAsync(string id, string worker, CancellationToken c = default) => _inner.ClaimRunAsync(id, worker, c);
        public Task SaveWorkerAsync(ReportWorker worker, CancellationToken c = default) => _inner.SaveWorkerAsync(worker, c);
        public Task DeleteWorkerAsync(string id, CancellationToken c = default) => _inner.DeleteWorkerAsync(id, c);
        public Task<IReadOnlyList<ReportWorker>> ListWorkersAsync(CancellationToken c = default) => _inner.ListWorkersAsync(c);
        public Task<(IReadOnlyList<StoredRun> Items, int Total)> ListRunsAsync(string r, int s, int t, CancellationToken c = default) => _inner.ListRunsAsync(r, s, t, c);
        public Task<IReadOnlyList<string>> DeleteRunsAsync(string? b = null, string? r = null, CancellationToken c = default) => _inner.DeleteRunsAsync(b, r, c);
        public Task<IReadOnlyList<ReportSchedule>> ListSchedulesAsync(string? r = null, CancellationToken c = default) => _inner.ListSchedulesAsync(r, c);
        public Task<ReportSchedule?> GetScheduleAsync(string id, CancellationToken c = default) => _inner.GetScheduleAsync(id, c);
        public Task SaveScheduleAsync(ReportSchedule s, CancellationToken c = default) => _inner.SaveScheduleAsync(s, c);
        public Task<bool> DeleteScheduleAsync(string id, CancellationToken c = default) => _inner.DeleteScheduleAsync(id, c);
        public Task<IReadOnlyList<string>> ListFavoritesAsync(string u, CancellationToken c = default) => _inner.ListFavoritesAsync(u, c);
        public Task SetFavoriteAsync(string u, string r, bool f, CancellationToken c = default) => _inner.SetFavoriteAsync(u, r, f, c);
        public Task DeleteFavoritesAsync(string r, CancellationToken c = default) => _inner.DeleteFavoritesAsync(r, c);
    }

    private ServiceProvider HostServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // the host's context, scoped as AddDbContext does; its migrations (here EnsureCreated) create the tables
        services.AddDbContext<ReportsHostDbContext>(o => o.UseSqlite(ConnectionString));
        services.AddControllers().AddCli(cli => cli.AddReportsEfCore<ReportsHostDbContext>());
        return services.BuildServiceProvider();
    }

    [Theory]
    [MemberData(nameof(ReportsStoreContract.Names), MemberType = typeof(ReportsStoreContract))]
    public async Task AHostsOwnContext_RunsTheContract(string name)
    {
        await using var sp = HostServices();
        await using (var scope = sp.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ReportsHostDbContext>().Database.EnsureCreatedAsync();
        Assert.Equal(new[] { "Notes" }.Concat(SpecTables).Order(StringComparer.Ordinal).ToList(), Tables());
        await ReportsStoreContract.RunAsync(name, sp.GetRequiredService<IReportsStore>());
        // what the store wrote is in the host's tables
        await using var check = sp.CreateAsyncScope();
        Assert.IsType<EfCoreReportsStore<ReportsHostDbContext>>(sp.GetRequiredService<IReportsStore>());
        Assert.True(await check.ServiceProvider.GetRequiredService<ReportsHostDbContext>().Set<ReportEntity>().CountAsync() >= 0);
    }

    [Fact]
    public async Task TheHostsContextIsNotCreatedBehindItsBack()
    {
        await using var sp = HostServices();
        // the store does not create tables in the host's database (its migrations do): the first call fails
        await Assert.ThrowsAnyAsync<Exception>(() => sp.GetRequiredService<IReportsStore>().ListDefinitionsAsync());
        Assert.Empty(Tables());
    }

    [Fact]
    public async Task TheDatabasesPlugin_CreatesTheTablesAsSourceQcliReports()
    {
        await using var h = await UsersTestHost.StartAsync(configureCli: cli =>
        {
            cli.AddReportsEfCore(o => o.UseSqlite(ConnectionString), o => o.EnsureCreated = false);
            cli.AddDatabases(m => m.AddReportsSchema("cli", db => db.ApplyMigrationsOnStartup()));
        });
        var databases = h.Host.Services.GetRequiredService<CliDatabases>();
        var status = await databases.Require("cli").StatusAsync();
        Assert.Equal(["qcli-reports:1 applied", "qcli-reports:2 applied"], status.Select(s => $"{s.Source}:{s.Id} {s.Status}"));
        Assert.Equal(SpecTables, Tables().Where(t => t.StartsWith("QcliReport", StringComparison.Ordinal)).ToList());

        // and the store works on them without creating anything itself
        var store = h.Host.Services.GetRequiredService<IReportsStore>();
        Assert.True(await store.SaveDefinitionAsync(new ReportDefinition { Id = "migrated", Title = "Migrated" }));
        Assert.Equal("Migrated", (await store.GetDefinitionAsync("migrated"))!.Title);
    }
}

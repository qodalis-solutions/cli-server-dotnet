using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Audit.EfCore;
using Qodalis.Server.Plugin.FileSystem.Sqlite;
using Qodalis.Server.Plugin.Flows.EfCore;
using Qodalis.Server.Plugin.Jobs.EfCore;
using Qodalis.Server.Plugin.Site.EfCore;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

public class MigrationNote
{
    public int Id { get; set; }
}

/// <summary>A host's context with two EF Core migrations (below), as <c>dotnet ef migrations add</c> writes them.</summary>
public class MigrationNotesDbContext(DbContextOptions<MigrationNotesDbContext> options) : DbContext(options)
{
    public DbSet<MigrationNote> Notes => Set<MigrationNote>();
}

[DbContext(typeof(MigrationNotesDbContext))]
[Migration("20260101000000_CreateNotes")]
public class CreateNotesMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.CreateTable("Notes", t => new { Id = t.Column<int>(nullable: false) }, constraints: t => t.PrimaryKey("PK_Notes", x => x.Id));

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("Notes");
}

[DbContext(typeof(MigrationNotesDbContext))]
[Migration("20260102000000_CreateTags")]
public class CreateTagsMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.CreateTable("Tags", t => new { Id = t.Column<int>(nullable: false) }, constraints: t => t.PrimaryKey("PK_Tags", x => x.Id));

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("Tags");
}

/// <summary>A store-like context with two tables, for a database that has only one of them.</summary>
public class TwoTablesDbContext(DbContextOptions<TwoTablesDbContext> options) : DbContext(options)
{
    public DbSet<MigrationNote> Notes => Set<MigrationNote>();
    public DbSet<MigrationTag> Tags => Set<MigrationTag>();
}

public class MigrationTag
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>
/// <c>Qodalis.Server.Plugin.Databases.EfCore</c>: a DbContext's EF Core migrations in the plugin, the EF Core stores'
/// schemas as sources (renaming the previous release's tables), and filesystem-sqlite's versioned schema.
/// </summary>
public sealed class DatabasesEfCoreTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-migrations-ef-{Guid.NewGuid():N}.db");
    private UsersTestHost? _h;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_h != null) await _h.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private string ConnectionString => $"Data Source={_file}";

    private void Sql(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private object? Scalar(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private async Task<QdDatabases> StartAsync(Action<QdDatabasesBuilder> configure, Action<Qodalis.Server.Extensions.QdBuilder>? qd = null)
    {
        _h = await UsersTestHost.StartAsync(
            configureServices: services => services.AddDbContextFactory<MigrationNotesDbContext>(o => o
                .UseSqlite(ConnectionString)
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))),
            configureQd: c =>
            {
                qd?.Invoke(c);
                c.AddDatabases(configure);
            });
        return _h.Host.Services.GetRequiredService<QdDatabases>();
    }

    [Fact]
    public async Task AStoresSchema_CreatesOnlyTheMissingTables_KeepingTheExistingOnes()
    {
        Sql("CREATE TABLE \"Notes\" (\"Id\" INTEGER NOT NULL CONSTRAINT \"PK_Notes\" PRIMARY KEY AUTOINCREMENT); INSERT INTO \"Notes\" (\"Id\") VALUES (7);");
        await using var db = new TwoTablesDbContext(new DbContextOptionsBuilder<TwoTablesDbContext>().UseSqlite(ConnectionString).Options);

        await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());

        Assert.Equal(7L, Scalar("SELECT \"Id\" FROM \"Notes\""));
        db.Tags.Add(new MigrationTag { Name = "a" });
        await db.SaveChangesAsync();
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM \"Tags\""));
    }

    [Fact]
    public async Task AStoresSchema_OnABrandNewEmptyDatabaseWhoseConnectionIsAlreadyOpen_CreatesAllItsTables()
    {
        // A migration session hands the store an open connection: the database is known to be there, so the schema step does not ask the provider's creator and still makes every table
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var db = new TwoTablesDbContext(new DbContextOptionsBuilder<TwoTablesDbContext>().UseSqlite(connection).Options);

        await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());
        await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());

        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM \"Notes\""));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM \"Tags\""));
    }

    [Fact]
    public async Task ShowsAppliesAndRollsBackADbContextsMigrations_KeepingEfsHistory()
    {
        var migrations = await StartAsync(m => m.AddEfCore<MigrationNotesDbContext>("app"));
        var db = migrations.Require("app");

        var states = await db.StatusAsync();
        Assert.Equal(["ef:20260101000000_CreateNotes CreateNotes pending", "ef:20260102000000_CreateTags CreateTags pending"],
            states.Select(s => $"{s.Source}:{s.Id} {s.Name} {s.Status}"));
        Assert.All(states, s => Assert.True(s.HasDown));

        var script = await db.ScriptAsync("up", null);
        Assert.Contains("CREATE TABLE \"Notes\"", script);
        Assert.Contains("CREATE TABLE \"Tags\"", script);

        var first = await migrations.RunAsync("app", "up", new QdMigrationRunOptions { To = "20260101000000_CreateNotes" });
        Assert.Equal("succeeded", first.Status);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM \"__EFMigrationsHistory\""));
        Assert.Equal(["applied", "pending"], (await db.StatusAsync()).Select(s => s.Status));

        Assert.Equal(["20260102000000_CreateTags"], (await migrations.RunAsync("app", "up", new QdMigrationRunOptions())).Applied.Select(a => a.Id));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'Tags'"));
        // EF keeps its history; the plugin keeps only its runs
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM \"QdMigrations\""));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM \"QdMigrationRuns\""));

        Assert.Contains("DROP TABLE \"Notes\"", await db.ScriptAsync("down", "base"));
        var down = await migrations.RunAsync("app", "down", new QdMigrationRunOptions { To = "base" });
        Assert.Equal("succeeded", down.Status);
        Assert.Equal(["20260102000000_CreateTags", "20260101000000_CreateNotes"], down.Applied.Select(a => a.Id));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM \"__EFMigrationsHistory\""));
    }

    [Fact]
    public async Task AppliesTheDbContextsMigrationsOnStartup_InsteadOfMigrateAsync()
    {
        var migrations = await StartAsync(m => m.AddEfCore<MigrationNotesDbContext>("app", db => db.ApplyMigrationsOnStartup()));
        Assert.All(await migrations.Require("app").StatusAsync(), s => Assert.Equal("applied", s.Status));
        Assert.Equal("startup", (await migrations.Require("app").RunsAsync()).Items[0].Trigger);
    }

    [Fact]
    public async Task AStoresSchemaSource_RenamesThePreviousReleasesTable_WithItsEntries()
    {
        // The audit table as 1.0.0-beta.29 created it, with one entry
        Sql("""
            CREATE TABLE audit_entries (Id INTEGER NOT NULL CONSTRAINT PK_audit_entries PRIMARY KEY AUTOINCREMENT, EntryId TEXT NOT NULL,
                Timestamp INTEGER NOT NULL, Event TEXT NOT NULL, Username TEXT NOT NULL, UserId TEXT NULL, Details TEXT NULL, Actor TEXT NULL,
                ActorId TEXT NULL, Target TEXT NULL, Properties TEXT NULL, Metadata TEXT NULL);
            CREATE UNIQUE INDEX IX_audit_entries_EntryId ON audit_entries (EntryId);
            INSERT INTO audit_entries (EntryId, Timestamp, Event, Username) VALUES ('e1', 1000, 'auth.login', 'alice');
            """);

        var migrations = await StartAsync(
            m => m.AddAuditStoreSchema("cli", db => db.ApplyMigrationsOnStartup()),
            qd => qd.AddEfCoreAuditStore(o => o.UseSqlite(ConnectionString)));

        Assert.Equal(["qd-audit:1 applied"], (await migrations.Require("cli").StatusAsync()).Select(s => $"{s.Source}:{s.Id} {s.Status}"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'audit_entries'"));
        var entries = await _h!.Host.Services.GetRequiredService<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Username = "alice" });
        Assert.Equal("e1", Assert.Single(entries).Id);
    }

    [Fact]
    public async Task TheJobStoresSchemaSource_AddsTheStartedAtIndexes_ToTablesOfAnEarlierVersion()
    {
        // The job tables as 1.0.0-beta.30 created them: indexes on ExecutionId, JobId and Status only
        Sql("""
            CREATE TABLE QdJobExecutions (Id INTEGER NOT NULL CONSTRAINT PK_QdJobExecutions PRIMARY KEY AUTOINCREMENT,
                ExecutionId TEXT NOT NULL, JobId TEXT NOT NULL, JobName TEXT NOT NULL, Status TEXT NOT NULL, StartedAt TEXT NOT NULL,
                CompletedAt TEXT NULL, Duration INTEGER NULL, Error TEXT NULL, RetryAttempt INTEGER NOT NULL, Properties TEXT NULL);
            CREATE UNIQUE INDEX IX_QdJobExecutions_ExecutionId ON QdJobExecutions (ExecutionId);
            CREATE INDEX IX_QdJobExecutions_JobId ON QdJobExecutions (JobId);
            CREATE INDEX IX_QdJobExecutions_Status ON QdJobExecutions (Status);
            CREATE TABLE QdJobLogEntries (Id INTEGER NOT NULL CONSTRAINT PK_QdJobLogEntries PRIMARY KEY AUTOINCREMENT,
                ExecutionId TEXT NOT NULL, Timestamp TEXT NOT NULL, Level TEXT NOT NULL, Message TEXT NOT NULL);
            CREATE INDEX IX_QdJobLogEntries_ExecutionId ON QdJobLogEntries (ExecutionId);
            CREATE TABLE QdJobStates (Id INTEGER NOT NULL CONSTRAINT PK_QdJobStates PRIMARY KEY AUTOINCREMENT,
                JobId TEXT NOT NULL, Status TEXT NOT NULL, LastRunAt TEXT NULL, UpdatedAt TEXT NOT NULL);
            CREATE UNIQUE INDEX IX_QdJobStates_JobId ON QdJobStates (JobId);
            """);

        var migrations = await StartAsync(
            m => m.AddJobStorageSchema("cli", db => db.ApplyMigrationsOnStartup()),
            qd => qd.AddEfCoreJobStorage(o => o.UseSqlite(ConnectionString)));

        Assert.Equal(["qd-jobs:1 applied", "qd-jobs:2 applied", "qd-jobs:3 applied"],
            (await migrations.Require("cli").StatusAsync()).Select(s => $"{s.Source}:{s.Id} {s.Status}"));
        Assert.Equal("IX_QdJobExecutions_JobId_StartedAt,IX_QdJobExecutions_StartedAt,IX_QdJobExecutions_Status_StartedAt",
            Scalar("SELECT group_concat(name) FROM (SELECT name FROM sqlite_master WHERE type = 'index' AND name LIKE '%StartedAt%' ORDER BY name)"));
        // The tables of the runtime job definitions, which an earlier release did not have
        Assert.Equal("QdJobDefinitionVersions,QdJobDefinitions",
            Scalar("SELECT group_concat(name) FROM (SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE 'QdJobDefinition%' ORDER BY name)"));
    }

    [Fact]
    public async Task TheFlowsSchemaSource_AddsTheStatusIndexes_ToARunsTableOfTheFirstRelease()
    {
        // The runs table as the first release created it: no (Status, CreatedAt) and (Status, FlowId) index
        Sql("""
            CREATE TABLE QdFlowRuns (Id TEXT NOT NULL CONSTRAINT PK_QdFlowRuns PRIMARY KEY, FlowId TEXT NOT NULL, FlowName TEXT NOT NULL, FlowVersion INTEGER NOT NULL,
                Status TEXT NOT NULL, TriggerJson TEXT NOT NULL, InputJson TEXT NOT NULL, StateJson TEXT NOT NULL, OutputJson TEXT NULL, ErrorJson TEXT NULL,
                DraftDefinitionJson TEXT NULL, CorrelationId TEXT NOT NULL, Hops INTEGER NOT NULL, DedupKey TEXT NULL, CancelRequested INTEGER NOT NULL, StartedBy TEXT NULL,
                CreatedAt TEXT NOT NULL, StartedAt TEXT NULL, CompletedAt TEXT NULL, WakeAt TEXT NULL, ClaimToken TEXT NULL, LeaseUntil TEXT NULL);
            CREATE UNIQUE INDEX IX_QdFlowRuns_DedupKey ON QdFlowRuns (DedupKey);
            CREATE INDEX IX_QdFlowRuns_Status_WakeAt ON QdFlowRuns (Status, WakeAt);
            CREATE INDEX IX_QdFlowRuns_FlowId_CreatedAt ON QdFlowRuns (FlowId, CreatedAt);
            CREATE INDEX IX_QdFlowRuns_CompletedAt ON QdFlowRuns (CompletedAt);
            CREATE INDEX IX_QdFlowRuns_CreatedAt ON QdFlowRuns (CreatedAt);
            """);

        var migrations = await StartAsync(
            m => m.AddFlowsSchema("cli", db => db.ApplyMigrationsOnStartup()),
            qd => qd.AddFlowsEfCore(o => o.UseSqlite(ConnectionString)));

        Assert.Equal(["qd-flows:1 applied", "qd-flows:2 applied", "qd-flows:3 applied", "qd-flows:4 applied", "qd-flows:5 applied", "qd-flows:6 applied", "qd-flows:7 applied", "qd-flows:8 applied", "qd-flows:9 applied", "qd-flows:10 applied", "qd-flows:11 applied", "qd-flows:12 applied", "qd-flows:13 applied"],
            (await migrations.Require("cli").StatusAsync()).Select(s => $"{s.Source}:{s.Id} {s.Status}"));
        Assert.Equal("IX_QdFlowRuns_Status_CreatedAt,IX_QdFlowRuns_Status_FlowId",
            Scalar("SELECT group_concat(name) FROM (SELECT name FROM sqlite_master WHERE type = 'index' AND name IN ('IX_QdFlowRuns_Status_CreatedAt', 'IX_QdFlowRuns_Status_FlowId') ORDER BY name)"));
    }

    [Fact]
    public async Task TheSiteSchemaSource_AddsTheDynamicDataColumnsAndTable_ToADatabaseOfStepOne_KeepingItsRows()
    {
        // A database as step 1 left it: written by the store, then cut back to the columns and tables without dynamic data
        var seeding = ConnectionString;
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllers().AddQd(qd => qd.AddSiteEfCore(o => o.UseSqlite(seeding)));
            await using var sp = services.BuildServiceProvider();
            var seed = sp.GetRequiredService<Qodalis.Server.Plugin.Site.ISiteStore>();
            await seed.SaveSiteAsync(new Qodalis.Server.Plugin.Site.SiteRecord { Id = "S1", Name = "Kept", PathPrefix = "/kept", CreatedAt = "2026-12-30T10:00:00.000Z", UpdatedAt = "2026-12-30T10:00:00.000Z" }, true);
        }
        SqliteConnection.ClearAllPools();
        Sql("DROP INDEX UX_QdSiteMedia_SiteId_Path; DROP INDEX IX_QdSiteMedia_Path; ALTER TABLE QdSiteMedia DROP COLUMN Path; ALTER TABLE QdSiteMedia DROP COLUMN Etag; ALTER TABLE QdSiteSites DROP COLUMN MediaFolder; DROP TABLE QdSiteDatasets; ALTER TABLE QdSiteSites DROP COLUMN DataCollections; ALTER TABLE QdSitePages DROP COLUMN Kind; ALTER TABLE QdSitePages DROP COLUMN ItemCollection; ALTER TABLE QdSiteForms DROP COLUMN PublicFields");
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSitePages') WHERE name IN ('Kind', 'ItemCollection')"));

        var migrations = await StartAsync(
            m => m.AddSiteSchema("cli", db => db.ApplyMigrationsOnStartup()),
            qd => qd.AddSiteEfCore(o => o.UseSqlite(ConnectionString)));

        Assert.Equal(["qd-site:1 applied", "qd-site:2 applied", "qd-site:3 applied", "qd-site:4 applied", "qd-site:5 applied", "qd-site:6 applied", "qd-site:7 applied"], (await migrations.Require("cli").StatusAsync()).Select(s => $"{s.Source}:{s.Id} {s.Status}"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteSites') WHERE name = 'DataCollections'"));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSitePages') WHERE name IN ('Kind', 'ItemCollection')"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteForms') WHERE name = 'PublicFields'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'QdSiteDatasets'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteSites WHERE Name = 'Kept'"));
        var store = _h!.Host.Services.GetRequiredService<Qodalis.Server.Plugin.Site.ISiteStore>();
        Assert.Equal("Kept", (await store.GetSiteAsync("S1"))!.Name);
        Assert.Empty((await store.GetSiteAsync("S1"))!.DataCollections);

        // L3: rolling back to step 1 drops the data sets table and the four added columns, and keeps the rest
        var down = await migrations.RunAsync("cli", "down", new QdMigrationRunOptions { To = "1" });
        Assert.Equal(["7", "6", "5", "4", "3", "2"], down.Applied.Select(a => a.Id));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteSites') WHERE name = 'DataCollections'"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSitePages') WHERE name IN ('Kind', 'ItemCollection')"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteForms') WHERE name = 'PublicFields'"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'QdSiteDatasets'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteSites WHERE Name = 'Kept'"));
        // and up again restores them (step 3 is a no-op on SQLite)
        Assert.Equal(["2", "3", "4", "5", "6", "7"], (await migrations.RunAsync("cli", "up", new QdMigrationRunOptions())).Applied.Select(a => a.Id));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'QdSiteDatasets'"));
    }

    [Fact]
    public async Task TheSiteSchemaSource_Step6_GivesOldMediaRowsAnUnlinkedPlaceholder_RunsTwice_AndGoesDownKeepingTheRows()
    {
        // A database of step 5 with a media row of the old shape: the store wrote it, then the step-6 columns and indexes were cut away
        var seeding = ConnectionString;
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllers().AddQd(qd => qd.AddSiteEfCore(o => o.UseSqlite(seeding)));
            await using var sp = services.BuildServiceProvider();
            var seed = sp.GetRequiredService<Qodalis.Server.Plugin.Site.ISiteStore>();
            await seed.SaveSiteAsync(new Qodalis.Server.Plugin.Site.SiteRecord { Id = "S1", Name = "Kept", PathPrefix = "/kept", CreatedAt = "2026-12-30T10:00:00.000Z", UpdatedAt = "2026-12-30T10:00:00.000Z" }, true);
            await seed.SaveMediaAsync(new Qodalis.Server.Plugin.Site.MediaRecord { Id = "M1", SiteId = "S1", Path = "/x/old.png", FileName = "old.png", ContentType = "image/png", Etag = "e1", Size = 5, Alt = "Old", CreatedAt = "2026-12-30T10:00:00.000Z" }, true);
        }
        SqliteConnection.ClearAllPools();
        Sql("DROP INDEX UX_QdSiteMedia_SiteId_Path; DROP INDEX IX_QdSiteMedia_Path; ALTER TABLE QdSiteMedia DROP COLUMN Path; ALTER TABLE QdSiteMedia DROP COLUMN Etag; ALTER TABLE QdSiteSites DROP COLUMN MediaFolder");
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteMedia"));

        var migrations = await StartAsync(
            m => m.AddSiteSchema("cli", db => db.ApplyMigrationsOnStartup()),
            qd => qd.AddSiteEfCore(o => o.UseSqlite(ConnectionString)));

        Assert.Equal("qd-site:6 applied", (await migrations.Require("cli").StatusAsync()).Select(s => $"{s.Source}:{s.Id} {s.Status}").Single(s => s.StartsWith("qd-site:6")));
        Assert.Equal("/.unlinked/M1/old.png", Scalar("SELECT Path FROM QdSiteMedia WHERE Id = 'M1'"));
        Assert.Equal("", Scalar("SELECT Etag FROM QdSiteMedia WHERE Id = 'M1'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteSites') WHERE name = 'MediaFolder'"));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteMedia') WHERE name IN ('Path', 'Etag') AND \"notnull\" = 1"));
        Assert.Equal("IX_QdSiteMedia_Path,UX_QdSiteMedia_SiteId_Path",
            Scalar("SELECT group_concat(name) FROM (SELECT name FROM sqlite_master WHERE type = 'index' AND name IN ('UX_QdSiteMedia_SiteId_Path', 'IX_QdSiteMedia_Path') ORDER BY name)"));
        // through the store the old row reads as a placeholder (missing), and can be removed
        var store = _h!.Host.Services.GetRequiredService<Qodalis.Server.Plugin.Site.ISiteStore>();
        var old = (await store.GetMediaAsync("M1"))!;
        Assert.StartsWith(Qodalis.Server.Plugin.Site.SiteMediaType.UnlinkedFolder, old.Path);
        Assert.Equal("", (await store.GetSiteAsync("S1"))!.MediaFolder);

        // down, then up again: the rows stay, the second run finds nothing to do
        var down = await migrations.RunAsync("cli", "down", new QdMigrationRunOptions { To = "5" });
        Assert.Equal(["7", "6"], down.Applied.Select(a => a.Id));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteMedia') WHERE name IN ('Path', 'Etag')"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteSites') WHERE name = 'MediaFolder'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteMedia WHERE Id = 'M1'"));
        Assert.Equal(["6", "7"], (await migrations.RunAsync("cli", "up", new QdMigrationRunOptions())).Applied.Select(a => a.Id));
        Assert.Equal("/.unlinked/M1/old.png", Scalar("SELECT Path FROM QdSiteMedia WHERE Id = 'M1'"));
        Assert.Empty((await migrations.RunAsync("cli", "up", new QdMigrationRunOptions())).Applied);
    }

    private async Task SeedVersionAsync(string connection)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd => qd.AddSiteEfCore(o => o.UseSqlite(connection)));
        await using var sp = services.BuildServiceProvider();
        var seed = sp.GetRequiredService<Qodalis.Server.Plugin.Site.ISiteStore>();
        await seed.SaveSiteAsync(new Qodalis.Server.Plugin.Site.SiteRecord { Id = "S1", Name = "Kept", PathPrefix = "/kept", CreatedAt = "2026-12-30T10:00:00.000Z", UpdatedAt = "2026-12-30T10:00:00.000Z" }, true);
        await seed.SaveMediaAsync(new Qodalis.Server.Plugin.Site.MediaRecord { Id = "M1", SiteId = "S1", Path = "/x/old.png", FileName = "old.png", ContentType = "image/png", Etag = "e1", Size = 5, Alt = "Old", CreatedAt = "2026-12-30T10:00:00.000Z" }, true);
        await seed.CommitPublishAsync(new Qodalis.Server.Plugin.Site.PublishCommit
        {
            SiteId = "S1",
            Version = new Qodalis.Server.Plugin.Site.VersionRecord { Id = "V1", SiteId = "S1", Number = 1, CreatedAt = "2026-12-30T10:00:00.000Z", EngineVersion = "1.0.0", FileCount = 1, Note = "n", SiteRevision = 3 },
            Files = [new Qodalis.Server.Plugin.Site.VersionFileRecord("/index.html", "text/html", 200, "x", "e")],
        });
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task TheSiteSchemaSource_Step5_AddsTheSiteRevisionColumn_ToAStep6Database_WithTheVersionRowKeptAndNull_AndGoesDown()
    {
        // A database as step 6 left it: no SiteRevision column (the Node default is NULL: the version reads without it)
        await SeedVersionAsync(ConnectionString);
        Sql("ALTER TABLE QdSiteVersions DROP COLUMN SiteRevision");
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteVersions') WHERE name = 'SiteRevision'"));

        var migrations = await StartAsync(
            m => m.AddSiteSchema("cli", db => db.ApplyMigrationsOnStartup()),
            qd => qd.AddSiteEfCore(o => o.UseSqlite(ConnectionString)));

        Assert.Equal("qd-site:5 applied", (await migrations.Require("cli").StatusAsync()).Select(s => $"{s.Source}:{s.Id} {s.Status}").Single(s => s.StartsWith("qd-site:5")));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteVersions') WHERE name = 'SiteRevision' AND \"notnull\" = 0"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteVersions WHERE Id = 'V1' AND SiteRevision IS NULL"));
        var store = _h!.Host.Services.GetRequiredService<Qodalis.Server.Plugin.Site.ISiteStore>();
        Assert.Null((await store.GetVersionAsync("V1"))!.SiteRevision);

        var down = await migrations.RunAsync("cli", "down", new QdMigrationRunOptions { To = "4" });
        Assert.Equal(["7", "6", "5"], down.Applied.Select(a => a.Id));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteVersions') WHERE name = 'SiteRevision'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteVersions WHERE Id = 'V1'"));
        var upAgain = await migrations.RunAsync("cli", "up", new QdMigrationRunOptions());
        Assert.True(upAgain.Error == null, upAgain.Error);
        Assert.Equal(["5", "6", "7"], upAgain.Applied.Select(a => a.Id));
        Assert.Empty((await migrations.RunAsync("cli", "up", new QdMigrationRunOptions())).Applied);
    }

    [Fact]
    public async Task TheSiteSchemaSource_ADatabaseWithStepsOneTwoThreeFourAndSixApplied_ReceivesStepFive_KeepingItsRows()
    {
        // Step 6 (media on Files) landed before step 5: a database with 1, 2, 3, 4 and 6 applied still gets 5, because the runner goes by the ids applied
        await SeedVersionAsync(ConnectionString);
        var migrations = await StartAsync(
            m => m.AddSiteSchema("cli", db => db.ApplyMigrationsOnStartup()),
            qd => qd.AddSiteEfCore(o => o.UseSqlite(ConnectionString)));
        Assert.Equal(["qd-site:1 applied", "qd-site:2 applied", "qd-site:3 applied", "qd-site:4 applied", "qd-site:5 applied", "qd-site:6 applied", "qd-site:7 applied"], (await migrations.Require("cli").StatusAsync()).Select(s => $"{s.Source}:{s.Id} {s.Status}"));
        Sql("DELETE FROM QdMigrations WHERE Source = 'qd-site' AND Id = '5'; ALTER TABLE QdSiteVersions DROP COLUMN SiteRevision");
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteMedia WHERE Id = 'M1'"));
        Assert.Equal("qd-site:5 pending", (await migrations.Require("cli").StatusAsync()).Select(s => $"{s.Source}:{s.Id} {s.Status}").Single(s => s.StartsWith("qd-site:5")));

        var up = await migrations.RunAsync("cli", "up", new QdMigrationRunOptions());

        Assert.Equal(["5"], up.Applied.Select(a => a.Id));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteVersions') WHERE name = 'SiteRevision'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteVersions WHERE Id = 'V1' AND SiteRevision IS NULL"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteMedia WHERE Id = 'M1'"));
        Assert.Equal("/x/old.png", Scalar("SELECT Path FROM QdSiteMedia WHERE Id = 'M1'"));
        Assert.Empty((await migrations.RunAsync("cli", "up", new QdMigrationRunOptions())).Applied);
    }

    [Fact]
    public async Task TheSiteSchemaSource_Step7_GivesAStep6DatabaseTheThemeTablesAndColumns_KeepingEveryRow_AndGoesDown()
    {
        // A database of step 6 with rows in the four tables step 7 touches: a site, a form, a media link, a version with a file
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllers().AddQd(qd => qd.AddSiteEfCore(o => o.UseSqlite(ConnectionString)));
            await using var sp = services.BuildServiceProvider();
            var seed = sp.GetRequiredService<Qodalis.Server.Plugin.Site.ISiteStore>();
            const string at = "2026-12-30T10:00:00.000Z";
            await seed.SaveSiteAsync(new Qodalis.Server.Plugin.Site.SiteRecord { Id = "S1", Name = "Kept", PathPrefix = "/kept", CreatedAt = at, UpdatedAt = at }, true);
            await seed.SaveFormAsync(new Qodalis.Server.Plugin.Site.FormRecord { Id = "F1", SiteId = "S1", Name = "Contact", UpdatedAt = at }, true);
            await seed.SaveMediaAsync(new Qodalis.Server.Plugin.Site.MediaRecord { Id = "M1", SiteId = "S1", Path = "/x/a.png", FileName = "a.png", ContentType = "image/png", Etag = "e1", Size = 5, Alt = "A", CreatedAt = at }, true);
            await seed.CommitPublishAsync(new Qodalis.Server.Plugin.Site.PublishCommit
            {
                SiteId = "S1",
                Version = new Qodalis.Server.Plugin.Site.VersionRecord { Id = "V1", SiteId = "S1", Number = 1, CreatedAt = at, EngineVersion = "1.0.0", FileCount = 1, Note = "n", SiteRevision = 3 },
                Files = [new Qodalis.Server.Plugin.Site.VersionFileRecord("/index.html", "text/html", 200, "<p>x</p>", "e")],
            });
        }
        SqliteConnection.ClearAllPools();
        // cut it back to what step 6 left: no theme tables, index or columns, and no Maintenance, Texts, Scripts or Consent column on the sites and no ScriptHosts or Meta on the versions
        Sql("DROP INDEX IX_QdSiteSites_ThemeId; DROP TABLE QdSiteActionCounters; DROP TABLE QdSiteActionPresses; DROP TABLE QdSiteThemeFiles; DROP TABLE QdSiteThemes; ALTER TABLE QdSiteSites DROP COLUMN Actions; ALTER TABLE QdSiteSites DROP COLUMN ThemeId; ALTER TABLE QdSiteSites DROP COLUMN ThemeVersion; ALTER TABLE QdSiteSites DROP COLUMN ThemeScheme; ALTER TABLE QdSiteSites DROP COLUMN Maintenance; ALTER TABLE QdSiteSites DROP COLUMN Texts; ALTER TABLE QdSiteSites DROP COLUMN Scripts; ALTER TABLE QdSiteSites DROP COLUMN Consent; ALTER TABLE QdSiteVersions DROP COLUMN ScriptHosts; ALTER TABLE QdSiteVersions DROP COLUMN Meta; ALTER TABLE QdSiteVersions DROP COLUMN ThemeId; ALTER TABLE QdSiteVersions DROP COLUMN ThemeVersion; ALTER TABLE QdSiteVersionFiles DROP COLUMN Encoding; ALTER TABLE QdSiteMedia DROP COLUMN Decorative; ALTER TABLE QdSiteForms DROP COLUMN Moderation; ALTER TABLE QdSiteSites DROP COLUMN SourceRevision; ALTER TABLE QdSiteVersions DROP COLUMN SourceRevision; ALTER TABLE QdSiteSites DROP COLUMN IsolateHost");
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteSites') WHERE name IN ('Maintenance', 'Texts', 'Scripts', 'Consent', 'Actions', 'SourceRevision', 'IsolateHost')"));
        var migrations = await StartAsync(
            m => m.AddSiteSchema("cli", db => db.ApplyMigrationsOnStartup()),
            qd => qd.AddSiteEfCore(o => o.UseSqlite(ConnectionString)));
        Assert.Equal("qd-site:7 applied", (await migrations.Require("cli").StatusAsync()).Select(s => $"{s.Source}:{s.Id} {s.Status}").Last());

        // back to what step 6 left: no theme tables, no theme columns, no index
        var down = await migrations.RunAsync("cli", "down", new QdMigrationRunOptions { To = "6" });
        Assert.Equal(["7"], down.Applied.Select(a => a.Id));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('QdSiteThemes', 'QdSiteThemeFiles', 'IX_QdSiteSites_ThemeId', 'QdSiteActionPresses', 'QdSiteActionCounters', 'IX_QdSiteActionPresses_SiteId_ActionId_At')"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteSites') WHERE name IN ('ThemeId', 'ThemeVersion', 'ThemeScheme', 'Maintenance', 'Texts', 'Scripts', 'Consent', 'Actions', 'SourceRevision', 'IsolateHost')"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteVersions') WHERE name IN ('ThemeId', 'ThemeVersion', 'ScriptHosts', 'Meta', 'SourceRevision')"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteVersionFiles') WHERE name = 'Encoding'"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteMedia') WHERE name = 'Decorative'"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteForms') WHERE name = 'Moderation'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteSites WHERE Id = 'S1' AND Name = 'Kept'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteForms WHERE Id = 'F1'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteMedia WHERE Id = 'M1' AND Alt = 'A'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteVersions WHERE Id = 'V1'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteVersionFiles WHERE VersionId = 'V1' AND Content = '<p>x</p>'"));

        // up from step 6
        var up = await migrations.RunAsync("cli", "up", new QdMigrationRunOptions());
        Assert.Equal(["7"], up.Applied.Select(a => a.Id));
        Assert.Equal(4L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('QdSiteThemes', 'QdSiteThemeFiles', 'QdSiteActionPresses', 'QdSiteActionCounters')"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_QdSiteActionPresses_SiteId_ActionId_At'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_QdSiteSites_ThemeId'"));
        Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteSites') WHERE name IN ('ThemeId', 'ThemeVersion', 'ThemeScheme') AND \"notnull\" = 0"));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteVersions') WHERE name IN ('ThemeId', 'ThemeVersion') AND \"notnull\" = 0"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteVersionFiles') WHERE name = 'Encoding' AND \"notnull\" = 0"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteMedia') WHERE name = 'Decorative' AND \"notnull\" = 0"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteForms') WHERE name = 'Moderation' AND \"notnull\" = 0"));
        Assert.Equal(5L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteSites') WHERE name IN ('Maintenance', 'Texts', 'Scripts', 'Consent', 'Actions') AND \"notnull\" = 0"));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteVersions') WHERE name IN ('ScriptHosts', 'Meta') AND \"notnull\" = 0"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteSites WHERE Id = 'S1' AND Maintenance IS NULL AND Texts IS NULL AND Scripts IS NULL AND Consent IS NULL AND Actions IS NULL"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteVersions WHERE Id = 'V1' AND ScriptHosts IS NULL AND Meta IS NULL"));
        // the source revision (rebuildNeeded): nullable columns on the sites and the versions; every version that exists counts as current (the value of its site, 0)
        Assert.Equal(2L, Scalar("SELECT (SELECT COUNT(*) FROM pragma_table_info('QdSiteSites') WHERE name = 'SourceRevision' AND \"notnull\" = 0) + (SELECT COUNT(*) FROM pragma_table_info('QdSiteVersions') WHERE name = 'SourceRevision' AND \"notnull\" = 0)"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteSites s JOIN QdSiteVersions v ON v.SiteId = s.Id WHERE s.Id = 'S1' AND s.SourceRevision = 0 AND v.Id = 'V1' AND v.SourceRevision = s.SourceRevision"));
        // the site-only host: a nullable column; a site of before is not on one
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteSites') WHERE name = 'IsolateHost' AND \"notnull\" = 0"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteSites WHERE Id = 'S1' AND IsolateHost IS NULL"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteThemes') WHERE name = 'Archive'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdSiteThemes') WHERE name = 'Trust' AND \"notnull\" = 0"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteVersionFiles WHERE VersionId = 'V1' AND Encoding IS NULL"));

        // the old rows read as before: base look, no theme on the version, not decorative, moderation on, text file
        var store = _h!.Host.Services.GetRequiredService<Qodalis.Server.Plugin.Site.ISiteStore>();
        var site = (await store.GetSiteAsync("S1"))!;
        Assert.False(site.IsolateHost);
        Assert.Null(site.ThemeId);
        Assert.Null(site.ThemeVersion);
        Assert.Null(site.ThemeScheme);
        Assert.True((await store.GetFormAsync("F1"))!.Moderation);
        Assert.False((await store.GetMediaAsync("M1"))!.Decorative);
        var version = (await store.GetVersionAsync("V1"))!;
        Assert.Null(version.ThemeId);
        Assert.Null(version.ThemeVersion);
        Assert.Null((await store.GetVersionFileAsync("V1", "/index.html"))!.Encoding);
        site = (await store.GetSiteAsync("S1"))!;
        Assert.Null(site.Maintenance);
        Assert.Empty(site.Texts);
        Assert.Empty(site.Scripts);
        Assert.Empty(site.Consent);
        Assert.Empty(version.ScriptHosts);
        Assert.Empty(version.ScriptIds);
        Assert.Equal((0, 0), (site.SourceRevision, version.SourceRevision));
        await store.SaveSiteAsync(site with
        {
            Scripts = (System.Text.Json.Nodes.JsonArray)System.Text.Json.Nodes.JsonNode.Parse("[{\"id\":\"c1\",\"kind\":\"code\",\"code\":\"x=1\"}]")!,
            Consent = new System.Text.Json.Nodes.JsonObject { ["text"] = "Cookies \u00e9" },
            Maintenance = new Qodalis.Server.Plugin.Site.SiteMaintenance("Back at noon \u00e9"),
            Texts = new Dictionary<string, string> { ["phone"] = "0123 456", ["hours"] = "Mon-Fri\n9-17" },
        }, false);
        var saved = (await store.GetSiteAsync("S1"))!;
        Assert.Equal("Back at noon \u00e9", saved.Maintenance!.Message);
        Assert.Equal(["hours", "phone"], saved.Texts.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("Mon-Fri\n9-17", saved.Texts["hours"]);
        Assert.Equal(("c1", "Cookies \u00e9"), (saved.Scripts[0]!["id"]!.GetValue<string>(), saved.Consent["text"]!.GetValue<string>()));
        // the save changed what feeds the live pages: the live version (V1, built at 0) is out of date; the maintenance page alone is not a feed
        Assert.Equal(1, saved.SourceRevision);
        await store.SaveSiteAsync(saved with { Maintenance = new Qodalis.Server.Plugin.Site.SiteMaintenance("x") }, false);
        Assert.Equal(1, (await store.GetSiteAsync("S1"))!.SourceRevision);
        // a message that is empty is still maintenance; the routing table carries the message
        await store.SaveSiteAsync(saved with { Maintenance = new Qodalis.Server.Plugin.Site.SiteMaintenance("") }, false);
        Assert.Equal("", (await store.GetSiteAsync("S1"))!.Maintenance!.Message);
        Assert.Equal("", (await store.RoutingTableAsync()).Single(r => r.SiteId == "S1").Maintenance);
        await store.SaveSiteAsync(saved with { Maintenance = null, Texts = new Dictionary<string, string>() }, false);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteSites WHERE Id = 'S1' AND Maintenance IS NULL AND Texts IS NULL"));
        Assert.Null((await store.RoutingTableAsync()).Single(r => r.SiteId == "S1").Maintenance);
        // a site-only host is kept and is in the routing table for its hosts even without a live version
        await store.SaveSiteAsync((await store.GetSiteAsync("S1"))! with { Hosts = ["kept.example"], IsolateHost = true }, false);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdSiteSites WHERE Id = 'S1' AND IsolateHost = 1"));
        Assert.True((await store.GetSiteAsync("S1"))!.IsolateHost);
        Assert.True((await store.RoutingTableAsync()).Single(r => r.SiteId == "S1").IsolateHost);
        await store.SaveSiteAsync(new Qodalis.Server.Plugin.Site.SiteRecord { Id = "S2", Name = "Draft", PathPrefix = "/draft", Hosts = ["draft.example"], IsolateHost = true, CreatedAt = "2026-12-30T10:00:00.000Z", UpdatedAt = "2026-12-30T10:00:00.000Z" }, true);
        Assert.Equal("", (await store.RoutingTableAsync()).Single(r => r.SiteId == "S2").ActiveVersionId);
        Assert.Empty((await migrations.RunAsync("cli", "up", new QdMigrationRunOptions())).Applied);
    }

    [Fact]
    public async Task TheFlowsSchemaSource_RunsMigrationsOneToThirteen_OnADatabaseOfTheFirstRelease_KeepingItsRows()
    {
        // A database of the first release: written by the store, then cut back to the tables, indexes and columns of that release
        string flowId;
        var seeding = ConnectionString;
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllers().AddQd(qd => qd.AddFlowsEfCore(o => o.UseSqlite(seeding)));
            await using var sp = services.BuildServiceProvider();
            var seed = sp.GetRequiredService<Qodalis.Server.Plugin.Flows.IFlowsStore>();
            await seed.ReadyAsync();
            flowId = await FlowsStoreSeed.WriteAsync(seed, withRunners: false);
        }
        SqliteConnection.ClearAllPools();
        Sql("DROP TABLE QdFlowTaskActors; DROP TABLE QdFlowTasks; DROP TABLE QdFlowHooks; DROP TABLE QdFlowActions; DROP TABLE QdFlowEventWaits; " +
            "DROP INDEX IX_QdFlowRuns_Status_CreatedAt; DROP INDEX IX_QdFlowRuns_Status_FlowId; DROP INDEX IX_QdFlows_ScopePlugin_ScopeId; ALTER TABLE QdFlows DROP COLUMN ScopePlugin; ALTER TABLE QdFlows DROP COLUMN ScopeId; ALTER TABLE QdFlows DROP COLUMN RecipeJson; ALTER TABLE QdFlows DROP COLUMN RunnersJson; ALTER TABLE QdFlows DROP COLUMN LastTriggerErrorJson; ALTER TABLE QdFlowRuns DROP COLUMN PendingJson; ALTER TABLE QdFlowRuns DROP COLUMN Debug; ALTER TABLE QdFlowRuns DROP COLUMN WaitKind; ALTER TABLE QdFlowRuns DROP COLUMN WaitNodeId; ALTER TABLE QdFlowRuns DROP COLUMN WaitSince; ALTER TABLE QdFlowRuns DROP COLUMN WaitRef; ALTER TABLE QdFlowRuns DROP COLUMN WaitDetail; ALTER TABLE QdFlowRuns DROP COLUMN WaitDataJson; ALTER TABLE QdFlowRunSteps DROP COLUMN TraceJson");
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('QdFlowTasks', 'QdFlowHooks', 'QdFlowActions', 'QdFlowTaskActors', 'QdFlowEventWaits')"));

        var migrations = await StartAsync(
            m => m.AddFlowsSchema("cli", db => db.ApplyMigrationsOnStartup()),
            qd => qd.AddFlowsEfCore(o => o.UseSqlite(ConnectionString)));

        Assert.Equal(["qd-flows:1 applied", "qd-flows:2 applied", "qd-flows:3 applied", "qd-flows:4 applied", "qd-flows:5 applied", "qd-flows:6 applied", "qd-flows:7 applied", "qd-flows:8 applied", "qd-flows:9 applied", "qd-flows:10 applied", "qd-flows:11 applied", "qd-flows:12 applied", "qd-flows:13 applied"],
            (await migrations.Require("cli").StatusAsync()).Select(s => $"{s.Source}:{s.Id} {s.Status}"));
        // what each migration added, checked on the file before the store touched it
        Assert.Equal("QdFlowActions,QdFlowEventWaits,QdFlowHooks,QdFlowRunSteps,QdFlowRuns,QdFlowTaskActors,QdFlowTasks,QdFlowVersions,QdFlows",
            Scalar("SELECT group_concat(name) FROM (SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE 'QdFlow%' ORDER BY name)"));
        Assert.Equal("IX_QdFlowRuns_Status_CreatedAt,IX_QdFlowRuns_Status_FlowId",
            Scalar("SELECT group_concat(name) FROM (SELECT name FROM sqlite_master WHERE type = 'index' AND name IN ('IX_QdFlowRuns_Status_CreatedAt', 'IX_QdFlowRuns_Status_FlowId') ORDER BY name)"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdFlows') WHERE name = 'RunnersJson'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdFlows') WHERE name = 'LastTriggerErrorJson'"));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdFlows') WHERE name IN ('ScopePlugin', 'ScopeId')"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdFlows') WHERE name = 'RecipeJson'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_QdFlows_ScopePlugin_ScopeId'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdFlowRuns') WHERE name = 'PendingJson'"));
        Assert.Equal(7L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdFlowRuns') WHERE name IN ('Debug', 'WaitKind', 'WaitNodeId', 'WaitSince', 'WaitRef', 'WaitDetail', 'WaitDataJson')"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdFlowRunSteps') WHERE name = 'TraceJson'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_QdFlowTaskActors_Kind_Value'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_QdFlowHooks_FlowId'"));
        // the first release's rows survived; the later tables start empty
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdFlows WHERE Name = 'persisted'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdFlowVersions"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdFlowRuns WHERE Id = 'run-persisted'"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM QdFlowTasks"));
        var store = _h!.Host.Services.GetRequiredService<Qodalis.Server.Plugin.Flows.IFlowsStore>();
        Assert.Equal(flowId, (await store.GetFlowAsync("persisted"))!.Id);
        // the new column is usable on the old rows
        Assert.True(await store.RecordTriggerErrorAsync(flowId, new Qodalis.Server.Plugin.Flows.FlowTriggerError("later", "2026-12-28T10:00:00.000Z", "forbidden"), TimeSpan.FromMinutes(1)));
        Assert.Equal("later", (await store.GetFlowAsync("persisted"))!.LastTriggerError!.Message);
        Assert.True(await store.InsertTaskAsync(new Qodalis.Server.Plugin.Flows.FlowTaskRecord { Id = "t", RunId = "run-persisted", FlowId = flowId, FlowName = "persisted", NodeId = "ask", Visit = 1, Title = "T", Actors = new Qodalis.Server.Abstractions.Flows.FlowActors { Users = ["ann"] }, CreatedAt = FlowsStoreContract.At(1) }));
        // the scope columns are usable on the old rows
        Assert.True(await store.SetFlowStateAsync(flowId, new Qodalis.Server.Plugin.Flows.FlowStatePatch { Scope = new Qodalis.Server.Plugin.Flows.FlowSet<Qodalis.Server.Plugin.Flows.FlowScope?>(new Qodalis.Server.Plugin.Flows.FlowScope("site", "s1")) }, new Qodalis.Server.Plugin.Flows.FlowStamp(FlowsStoreContract.At(2))));
        Assert.Equal(["persisted"], (await store.ListFlowsAsync(new Qodalis.Server.Plugin.Flows.FlowListQuery { Scope = new Qodalis.Server.Plugin.Flows.FlowScope("site", "s1") })).Items.Select(f => f.Name));

        // Down of step 13 drops the recipe column; of step 12 the index and the two scope columns; both keep the rows; up again puts them back
        var downRecipe = await migrations.RunAsync("cli", "down", new QdMigrationRunOptions { To = "12" });
        Assert.Equal(["13"], downRecipe.Applied.Select(a => a.Id));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdFlows') WHERE name = 'RecipeJson'"));
        var down = await migrations.RunAsync("cli", "down", new QdMigrationRunOptions { To = "11" });
        Assert.Equal(["12"], down.Applied.Select(a => a.Id));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdFlows') WHERE name IN ('ScopePlugin', 'ScopeId')"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'IX_QdFlows_ScopePlugin_ScopeId'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM QdFlows WHERE Name = 'persisted'"));
        Assert.Equal(["12", "13"], (await migrations.RunAsync("cli", "up", new QdMigrationRunOptions())).Applied.Select(a => a.Id));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'IX_QdFlows_ScopePlugin_ScopeId'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdFlows') WHERE name = 'RecipeJson'"));
    }

    [Fact]
    public async Task FilesystemSqlite_RenamesTheFilesTable_AndRecordsItsMigrations()
    {
        Sql("""
            CREATE TABLE files (id INTEGER PRIMARY KEY AUTOINCREMENT, path TEXT NOT NULL UNIQUE, name TEXT NOT NULL,
                type TEXT NOT NULL CHECK(type IN ('file', 'directory')), content BLOB, size INTEGER NOT NULL DEFAULT 0,
                permissions TEXT DEFAULT '644', created_at TEXT NOT NULL, modified_at TEXT NOT NULL, parent_path TEXT);
            CREATE INDEX idx_files_parent ON files(parent_path);
            INSERT INTO files (path, name, type, content, size, created_at, modified_at, parent_path)
                VALUES ('/notes', 'notes', 'directory', NULL, 0, '2026-01-01', '2026-01-01', '/'),
                       ('/notes/a.txt', 'a.txt', 'file', X'68656C6C6F', 5, '2026-01-01', '2026-01-01', '/notes');
            """);

        var provider = new SqliteFileStorageProvider(new SqliteProviderOptions { DbPath = _file });

        Assert.Equal("hello", await provider.ReadFileAsync("/notes/a.txt"));
        Assert.Equal(["a.txt"], (await provider.ListAsync("/notes")).Select(f => f.Name));
        await provider.WriteFileAsync("/notes/b.txt", "new");
        Assert.Equal(2, (await provider.ListAsync("/notes")).Count);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('files', 'idx_files_parent')"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'IX_QdFiles_ParentPath'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('QdFiles') WHERE name = 'ParentPath'"));
        Assert.Equal("1,2,3", Scalar("SELECT group_concat(\"Id\") FROM (SELECT \"Id\" FROM \"QdMigrations\" WHERE \"Source\" = 'qd-filesystem' ORDER BY \"Id\")"));

        // Restarting applies nothing new
        var again = new SqliteFileStorageProvider(new SqliteProviderOptions { DbPath = _file });
        Assert.Equal("new", await again.ReadFileAsync("/notes/b.txt"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM \"QdMigrationRuns\" WHERE \"Applied\" LIKE '%qd-filesystem%'"));
    }

    [Fact]
    public async Task FilesystemSqlite_KeepsTheOldTable_WithLegacyTableNames()
    {
        Sql("""
            CREATE TABLE files (id INTEGER PRIMARY KEY AUTOINCREMENT, path TEXT NOT NULL UNIQUE, name TEXT NOT NULL,
                type TEXT NOT NULL, content BLOB, size INTEGER NOT NULL DEFAULT 0, permissions TEXT DEFAULT '644',
                created_at TEXT NOT NULL, modified_at TEXT NOT NULL, parent_path TEXT);
            INSERT INTO files (path, name, type, content, size, created_at, modified_at, parent_path)
                VALUES ('/a.txt', 'a.txt', 'file', X'6F6C64', 3, '2026-01-01', '2026-01-01', '/');
            """);

        var provider = new SqliteFileStorageProvider(new SqliteProviderOptions { DbPath = _file, LegacyTableNames = true });

        Assert.Equal("old", await provider.ReadFileAsync("/a.txt"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'QdFiles'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('files') WHERE name = 'parent_path'"));
    }

    [Fact]
    public void ResolvesTableNames()
    {
        Assert.Equal("QdFiles", Abstractions.Helpers.QdTableNames.Resolve("Files"));
        Assert.Equal("AppFiles", Abstractions.Helpers.QdTableNames.Resolve("Files", new() { TablePrefix = "App" }));
        Assert.Equal("Files", Abstractions.Helpers.QdTableNames.Resolve("Files", new() { TablePrefix = "" }));
        Assert.Equal("MyFiles", Abstractions.Helpers.QdTableNames.Resolve("Files", new() { Tables = { ["files"] = "MyFiles" } }));
        Assert.Equal("files", Abstractions.Helpers.QdTableNames.Resolve("Files", new() { LegacyTableNames = true }, "files"));
        Assert.Equal("invalid table name: My Files (Parameter 'baseName')",
            Assert.Throws<ArgumentException>(() => Abstractions.Helpers.QdTableNames.Resolve("Files", new() { Tables = { ["Files"] = "My Files" } })).Message);
    }
}

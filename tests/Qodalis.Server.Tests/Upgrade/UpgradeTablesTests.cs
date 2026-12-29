using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugin.Events.EfCore;
using Qodalis.Server.Upgrade;

namespace Qodalis.Server.Tests.Upgrade;

/// <summary>
/// The tables and the migration history of a 3.0.0 database at the first start of 3.1.0 (spec 2026-12-29-qd-rename-design): <c>Qcli*</c> become <c>Qd*</c> with their rows,
/// keys and indexes, a rename that stopped half way resumes, both tables present is an error naming both, a custom prefix and a host that owns the schema are left alone,
/// the history is rewritten so no migration runs again, and the official package names stored in rows follow the mapping.
/// </summary>
public sealed class UpgradeTablesTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private static readonly string[] Bases = [.. EventsModelBuilderExtensions.TableBaseNames];

    public UpgradeTablesTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    /// <summary>The events tables as a context sees them under a prefix.</summary>
    private EventsDbContext Context(string? prefix, bool ownsSchema = false)
    {
        var options = new QdTableNameOptions { OwnsSchema = ownsSchema };
        if (prefix != null) options.TablePrefix = prefix;
        var builder = new DbContextOptionsBuilder<EventsDbContext>().UseSqlite(_connection);
        builder.UseQdTables(QdEfTables.Resolve(options, Bases.ToDictionary(b => b, QdPreviousNames.FirstGenerationTable)));
        return new EventsDbContext(builder.Options);
    }

    /// <summary>A database as 3.0.0 left it: the four tables under <c>Qcli</c> with a row in two of them.</summary>
    private async Task Make30Async()
    {
        await using var db = Context("Qcli");
        await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());
        await Sql("INSERT INTO QcliEvents (Id, Type, Source, Timestamp, DataJson, AudienceJson, Hops, CreatedAt) VALUES ('e1', 'job:done', 'Qodalis.Cli.Plugin.Jobs', '2026-12-01T00:00:00Z', '{}', '{}', 0, '2026-12-01T00:00:00Z')");
        await Sql("INSERT INTO QcliEventGroups (Name, Pattern, Source, Kind, MaxAttempts, SeenAt, DeliveredAt, State) VALUES ('g1', 'job:*', 'Qodalis.Cli.Plugin.Flows', 'handler', 3, '2026-12-01T00:00:00Z', '', 'running')");
    }

    private async Task Sql(string sql)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> Count(string table)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<List<string>> Names(string type, string like)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT name FROM sqlite_master WHERE type = '{type}' AND name LIKE '{like}' ORDER BY name";
        var list = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) list.Add(reader.GetString(0));
        return list;
    }

    [Fact]
    public async Task TheTablesOf30_BecomeQdTables_WithTheirRows_AndTheirIndexesUnderTheNewNames()
    {
        await Make30Async();
        Assert.Equal(["QcliEventDeliveries", "QcliEventGroups", "QcliEvents", "QcliScheduledEvents"], await Names("table", "Qcli%"));
        var indexesBefore = await Names("index", "IX_Qcli%");
        Assert.NotEmpty(indexesBefore);

        await using (var db = Context(null)) await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());

        Assert.Empty(await Names("table", "Qcli%"));
        Assert.Equal(["QdEventDeliveries", "QdEventGroups", "QdEvents", "QdScheduledEvents"], await Names("table", "Qd%"));
        Assert.Equal(1, await Count("QdEvents"));
        Assert.Equal(1, await Count("QdEventGroups"));
        Assert.Empty(await Names("index", "IX_Qcli%"));
        Assert.Equal(indexesBefore.Select(n => n.Replace("IX_Qcli", "IX_Qd")).Order(), (await Names("index", "IX_Qd%")).Order());
    }

    [Fact]
    public async Task ASecondStart_ChangesNothing()
    {
        await Make30Async();
        await using (var db = Context(null)) await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());
        var before = string.Join(",", await Names("table", "%")) + "|" + string.Join(",", await Names("index", "%"));
        await using (var db = Context(null)) await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());
        Assert.Equal(before, string.Join(",", await Names("table", "%")) + "|" + string.Join(",", await Names("index", "%")));
        Assert.Equal(1, await Count("QdEvents"));
    }

    [Fact]
    public async Task ARenameThatStoppedHalfWay_ResumesAtTheNextStart_AllRenamed_RowCountsEqual()
    {
        await Make30Async();
        // Two of the four were renamed before the process died
        await Sql("ALTER TABLE QcliEvents RENAME TO QdEvents");
        await Sql("ALTER TABLE QcliScheduledEvents RENAME TO QdScheduledEvents");
        await using (var db = Context(null)) await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());
        Assert.Empty(await Names("table", "Qcli%"));
        Assert.Equal(4, (await Names("table", "Qd%")).Count);
        Assert.Equal(1, await Count("QdEvents"));
        Assert.Equal(1, await Count("QdEventGroups"));
    }

    [Fact]
    public async Task TheOldAndTheNewTableBothPresent_IsAnErrorNamingBoth_NothingIsMerged()
    {
        await Make30Async();
        await Sql("CREATE TABLE QdEvents (Id TEXT PRIMARY KEY)");
        await using var db = Context(null);
        var error = await Assert.ThrowsAsync<QdUpgradeException>(() => QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>()));
        Assert.Contains("QcliEvents", error.Message);
        Assert.Contains("QdEvents", error.Message);
        Assert.Equal(1, await Count("QcliEvents"));
        Assert.Equal(0, await Count("QdEvents"));
    }

    [Fact]
    public async Task ACustomPrefix_IsLeftAlone_TheQcliTablesStayWhereTheyAre()
    {
        await Make30Async();
        await using (var db = Context("App")) await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());
        Assert.Equal(1, await Count("QcliEvents"));
        Assert.Equal(0, await Count("AppEvents"));
        Assert.Empty(await Names("table", "Qd%"));
    }

    [Fact]
    public async Task AHostThatOwnsTheSchema_GetsNoAutomaticRename()
    {
        await Make30Async();
        await using (var db = Context(null, ownsSchema: true)) await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());
        // Its own migration renames them; the store only creates what is missing
        Assert.Equal(1, await Count("QcliEvents"));
        Assert.Equal(0, await Count("QdEvents"));
    }

    [Fact]
    public async Task TheOfficialPackageNamesStoredInRows_FollowTheMapping_AndOthersStay()
    {
        await Make30Async();
        await Sql("INSERT INTO QcliEvents (Id, Type, Source, Timestamp, DataJson, AudienceJson, Hops, CreatedAt) VALUES ('e2', 'x', 'Acme.Cli.Plugin.Tickets', '2026-12-01T00:00:00Z', '{}', '{}', 0, '2026-12-01T00:00:00Z')");
        await Sql("INSERT INTO QcliEvents (Id, Type, Source, Timestamp, DataJson, AudienceJson, Hops, CreatedAt) VALUES ('e3', 'x', 'Qodalis.Cli', '2026-12-01T00:00:00Z', '{}', '{}', 0, '2026-12-01T00:00:00Z')");
        await using (var db = Context(null))
        {
            await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());
            Assert.Equal(2, await QdEfStoreSchema.RewriteOfficialNamesAsync(db, typeof(EventEntity), nameof(EventEntity.Source)));
            Assert.Equal(1, await QdEfStoreSchema.RewriteOfficialNamesAsync(db, typeof(EventGroupEntity), nameof(EventGroupEntity.Source)));
            // Idempotent
            Assert.Equal(0, await QdEfStoreSchema.RewriteOfficialNamesAsync(db, typeof(EventEntity), nameof(EventEntity.Source)));
        }
        await using var check = _connection.CreateCommand();
        check.CommandText = "SELECT Id, Source FROM QdEvents ORDER BY Id";
        var sources = new List<string>();
        await using (var reader = await check.ExecuteReaderAsync())
            while (await reader.ReadAsync()) sources.Add($"{reader.GetString(0)}={reader.GetString(1)}");
        Assert.Equal(["e1=Qodalis.Server.Plugin.Jobs", "e2=Acme.Cli.Plugin.Tickets", "e3=Qodalis.Server"], sources);
    }

    // ------------------------------------------------------------------------------------------------ the history

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private static QdMigrationRunner Runner(SqliteConnection keep, string tablePrefix, string source, Action count, bool owns = false)
    {
        var options = new QdMigrationDatabaseOptions { Connection = _ => new SqliteConnection(keep.ConnectionString), TablePrefix = tablePrefix, OwnsSchema = owns };
        options.WithSource(new QdCodeMigrationSource(source,
        [
            new QdMigration { Id = "1", Name = "first", Up = QdMigrationStep.FromCode(_ => { count(); return Task.CompletedTask; }), Transaction = false },
            new QdMigration { Id = "2", Name = "second", Up = QdMigrationStep.FromCode(_ => { count(); return Task.CompletedTask; }), Transaction = false },
        ]));
        return new QdMigrationRunner("main", options, new NoServices());
    }

    [Fact]
    public async Task TheHistoryOf30_IsRenamed_ItsSourcesRewritten_AndNoMigrationRunsAgain()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qd-history-{Guid.NewGuid():N}.db");
        var shared = new SqliteConnection($"Data Source={file}");
        try
        {
            var runs = 0;
            // 3.0.0: the history tables under Qcli, the source qcli-things, both migrations applied
            await Runner(shared, "Qcli", "qcli-things", () => runs++).UpAsync(new QdMigrationRunOptions());
            Assert.Equal(2, runs);

            // 3.1.0: default prefix, the source qd-things
            var runner = Runner(shared, "Qd", "qd-things", () => runs++);
            var states = await runner.StatusAsync();
            Assert.All(states, s => Assert.Equal(QdMigrationStatus.Applied, s.Status));
            await runner.UpAsync(new QdMigrationRunOptions());
            Assert.Equal(2, runs);
            await using var connection = new SqliteConnection($"Data Source={file}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT group_concat(name) FROM (SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE 'Q%' ORDER BY name)";
            Assert.Equal("QdMigrationRuns,QdMigrations", (string?)await command.ExecuteScalarAsync());
            command.CommandText = "SELECT group_concat(Source || ':' || Id) FROM (SELECT Source, Id FROM QdMigrations ORDER BY Id)";
            Assert.Equal("qd-things:1,qd-things:2", (string?)await command.ExecuteScalarAsync());
            // The run of 3.0.0 is kept, and the run of this start (nothing pending) is added to it
            command.CommandText = "SELECT COUNT(*) FROM QdMigrationRuns";
            Assert.Equal(2L, await command.ExecuteScalarAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    [Fact]
    public async Task TheHistory_BothTablesPresent_IsAnErrorNamingBoth()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qd-history-{Guid.NewGuid():N}.db");
        var shared = new SqliteConnection($"Data Source={file}");
        try
        {
            await Runner(shared, "Qcli", "qcli-things", () => { }).UpAsync(new QdMigrationRunOptions());
            await Runner(shared, "Qd", "qd-things", () => { }).StatusAsync();
            // Now the old table comes back beside the new one
            await using (var connection = new SqliteConnection($"Data Source={file}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE QcliMigrations (Source TEXT NOT NULL, Id TEXT NOT NULL)";
                await command.ExecuteNonQueryAsync();
            }
            var error = await Assert.ThrowsAsync<QdUpgradeException>(() => Runner(shared, "Qd", "qd-things", () => { }).StatusAsync());
            Assert.Contains("QcliMigrations", error.Message);
            Assert.Contains("QdMigrations", error.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }
}

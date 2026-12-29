using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugin.Events.EfCore;

namespace Qodalis.Server.Tests.Upgrade;

/// <summary>
/// Several copies of a server started together on a database of 3.0.0: the rename of the tables is serialised across them (an advisory lock where the database
/// has one), every start succeeds and the rows are kept once. <see cref="RunAsync"/> is shared with the real PostgreSQL, MySQL and SQL Server runs.
/// </summary>
public sealed class UpgradeTwoStartsTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-two-starts-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _file, _file + "-wal", _file + "-shm" }) try { File.Delete(f); } catch { /* best effort */ }
    }

    private static EventsDbContext Context(DbContextOptionsBuilder<EventsDbContext> builder, string? prefix)
    {
        var options = new QdTableNameOptions();
        if (prefix != null) options.TablePrefix = prefix;
        builder.UseQdTables(QdEfTables.Resolve(options, EventsModelBuilderExtensions.TableBaseNames.ToDictionary(b => b, QdPreviousNames.FirstGenerationTable)));
        return new EventsDbContext(builder.Options);
    }

    /// <summary>
    /// Makes a database of 3.0.0 (<c>QcliEvents</c> and the other events tables, one row in <c>QcliEvents</c>), starts <paramref name="copies"/> copies at once, and answers
    /// the tables left. <paramref name="use"/> gives a builder for the database; <paramref name="sql"/> runs a statement on it.
    /// </summary>
    public static async Task<(IReadOnlyList<Exception> Errors, IReadOnlyList<string> OldTables)> RunAsync(
        Func<DbContextOptionsBuilder<EventsDbContext>> use, Func<string, Task> sql, Func<string, Task<long>> count, Func<Task<IReadOnlyList<string>>> oldTables, int copies)
    {
        await using (var db = Context(use(), "Qcli")) await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());
        await sql("INSERT INTO \"QcliEvents\" (\"Id\", \"Type\", \"Source\", \"Timestamp\", \"DataJson\", \"AudienceJson\", \"Hops\", \"CreatedAt\") VALUES ('e1', 'job:done', 'x', '2026-12-01T00:00:00Z', '{}', '{}', 0, '2026-12-01T00:00:00Z')");

        var gate = new TaskCompletionSource();
        var starts = Enumerable.Range(0, copies).Select(async _ =>
        {
            await gate.Task;
            await using var db = Context(use(), null);
            await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());
        }).ToList();
        gate.SetResult();
        var errors = new List<Exception>();
        foreach (var start in starts)
        {
            try { await start; } catch (Exception ex) { errors.Add(ex); }
        }
        Assert.Equal(1, await count("QdEvents"));
        return (errors, await oldTables());
    }

    [Fact]
    public async Task SeveralStartsAtOnce_AllSucceed_AndTheRowsAreKeptOnce_OnSqlite()
    {
        var connection = $"Data Source={_file};Pooling=False";
        async Task Sql(string statement)
        {
            await using var c = new SqliteConnection(connection);
            await c.OpenAsync();
            await using var command = c.CreateCommand();
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync();
        }
        async Task<long> Count(string table)
        {
            await using var c = new SqliteConnection(connection);
            await c.OpenAsync();
            await using var command = c.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table}";
            return (long)(await command.ExecuteScalarAsync())!;
        }
        async Task<IReadOnlyList<string>> Old()
        {
            await using var c = new SqliteConnection(connection);
            await c.OpenAsync();
            await using var command = c.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE 'Qcli%'";
            var names = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) names.Add(reader.GetString(0));
            return names;
        }

        var (errors, oldTables) = await RunAsync(() => new DbContextOptionsBuilder<EventsDbContext>().UseSqlite(connection), Sql, Count, Old, 4);
        Assert.Empty(errors);
        Assert.Empty(oldTables);
    }
}

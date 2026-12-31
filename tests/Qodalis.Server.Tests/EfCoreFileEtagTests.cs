using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Plugin.FileSystem.EfCore;

namespace Qodalis.Server.Tests;

/// <summary>The etag of the EF Core file storage carries a generation made with the database, so a recreated file or database never repeats one.</summary>
public class EfCoreFileEtagTests : IDisposable
{
    private readonly List<SqliteConnection> _connections = [];

    private (SqliteConnection Connection, EfCoreFileStorageProvider Provider) Open(SqliteConnection? existing = null)
    {
        var connection = existing ?? new SqliteConnection("Data Source=:memory:");
        if (existing == null) { connection.Open(); _connections.Add(connection); }
        var db = new FileStorageDbContext(new DbContextOptionsBuilder<FileStorageDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        return (connection, new EfCoreFileStorageProvider(db));
    }

    public void Dispose() => _connections.ForEach(c => c.Dispose());

    [Fact]
    public async Task ARecreatedDatabaseNeverRepeatsAnEtag()
    {
        var (_, first) = Open();
        var (_, second) = Open();
        var a = await first.WriteFileIfAsync("/a.txt", [1], new WriteCondition { IfNoneMatch = "*" });
        var b = await second.WriteFileIfAsync("/a.txt", [1], new WriteCondition { IfNoneMatch = "*" });
        Assert.NotEqual(a, b);
    }

    [Fact]
    public async Task ADeletedAndRecreatedFileHasAnotherEtag()
    {
        var (_, provider) = Open();
        var a = await provider.WriteFileIfAsync("/a.txt", [1], new WriteCondition { IfNoneMatch = "*" });
        await provider.RemoveAsync("/a.txt");
        var b = await provider.WriteFileIfAsync("/a.txt", [1], new WriteCondition { IfNoneMatch = "*" });
        Assert.NotEqual(a, b);
    }

    [Fact]
    public async Task TheGenerationSurvivesARestartOfTheProvider()
    {
        var (connection, provider) = Open();
        var etag = await provider.WriteFileIfAsync("/a.txt", [1], new WriteCondition { IfNoneMatch = "*" });
        var (_, restarted) = Open(connection);
        Assert.Equal(etag, await restarted.EtagAsync("/a.txt"));
    }

    [Fact]
    public async Task ASchemaFailureSurfacesOnTheFirstOperationAndTheNextOneRetries()
    {
        var dir = Path.Combine(Path.GetTempPath(), "qd-efcore-fs-" + Guid.NewGuid().ToString("N"));
        try
        {
            var db = new FileStorageDbContext(new DbContextOptionsBuilder<FileStorageDbContext>()
                .UseSqlite($"Data Source={Path.Combine(dir, "fs.db")};Pooling=False").Options);
            // the constructor touches nothing, so a database that is not there yet does not fail it
            var provider = new EfCoreFileStorageProvider(db);

            await Assert.ThrowsAnyAsync<Exception>(() => provider.WriteFileAsync("/a.txt", [1]));

            Directory.CreateDirectory(dir); // the database becomes available
            await provider.WriteFileAsync("/a.txt", [1]);
            Assert.True(await provider.ExistsAsync("/a.txt"));
            Assert.NotEmpty(await provider.EtagAsync("/a.txt"));
            provider.Dispose();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TheCollationIsBinaryOnSqlServerAndMySqlOnly()
    {
        Assert.Equal("Latin1_General_100_BIN2_UTF8", FileStorageSchema.CaseSensitiveCollationFor("Microsoft.EntityFrameworkCore.SqlServer"));
        Assert.Equal("utf8mb4_bin", FileStorageSchema.CaseSensitiveCollationFor("MySql.EntityFrameworkCore"));
        Assert.Null(FileStorageSchema.CaseSensitiveCollationFor("Microsoft.EntityFrameworkCore.Sqlite"));
        Assert.Null(FileStorageSchema.CaseSensitiveCollationFor("Npgsql.EntityFrameworkCore.PostgreSQL"));
    }

    [Fact]
    public async Task StepTwoRunsAgainAndDownDropsTheGeneration()
    {
        var (connection, provider) = Open();
        var etag = await provider.WriteFileIfAsync("/a.txt", [1], new WriteCondition { IfNoneMatch = "*" });
        var db = new FileStorageDbContext(new DbContextOptionsBuilder<FileStorageDbContext>().UseSqlite(connection).Options);
        await FileStorageSchema.UpAsync(db);
        await FileStorageSchema.UpAsync(db);
        var (_, same) = Open(connection);
        Assert.Equal(etag, await same.EtagAsync("/a.txt"));

        await FileStorageSchema.DownAsync(db);
        var (_, after) = Open(connection);
        Assert.NotEqual(etag, await after.EtagAsync("/a.txt"));
    }
}

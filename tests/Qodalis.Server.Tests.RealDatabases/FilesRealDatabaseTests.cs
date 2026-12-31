using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Plugin.FileSystem.EfCore;
using Xunit;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// The EF Core file storage on SQL Server and MySQL, whose default collations compare <c>=</c> without case (<c>QD_TEST_MSSQL</c>, <c>QD_TEST_MYSQL</c>; skipped without them): a path that differs only in case
/// is another file, and a database of an earlier release (default collation) is upgraded by the provider and by the databases plugin's step 2.
/// </summary>
public class FilesRealDatabaseTests
{
    private static FileStorageDbContext Context(SiteEngine e, string connection) =>
        new(Configure(e, new DbContextOptionsBuilder<FileStorageDbContext>(), connection).Options);

    private static DbContextOptionsBuilder<FileStorageDbContext> Configure(SiteEngine e, DbContextOptionsBuilder<FileStorageDbContext> builder, string connection)
    {
        SiteRealDb.Use(e, connection)(builder);
        return builder;
    }

    /// <summary>
    /// The provider's constructor prepares the tables and blocks on that (it has no async form). On a pool thread that is fine, as in a host; on the test's own thread it deadlocks when xUnit has one worker
    /// (<c>MaxParallelThreads=1</c>), because the awaited work needs that thread to continue.
    /// </summary>
    private static Task<EfCoreFileStorageProvider> NewProviderAsync(SiteEngine e, string connection) => Task.Run(() => new EfCoreFileStorageProvider(Context(e, connection)));

    private static async Task<string?> CollationOfAsync(SiteEngine e, string connection, string column)
    {
        var sql = e == SiteEngine.MySql
            ? $"SELECT COLLATION_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'QdFiles' AND COLUMN_NAME = '{column}'"
            : $"SELECT COLLATION_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'QdFiles' AND COLUMN_NAME = '{column}'";
        return (await SiteRealDb.RowsAsync(e, connection, sql)).FirstOrDefault()?[0] as string;
    }

    [SkippableTheory]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task PathsThatDifferInCaseAreOtherFiles(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        var (connection, drop) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            using var provider = await NewProviderAsync(e, connection);
            Assert.Contains("bin", (await CollationOfAsync(e, connection, "Path"))!, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("bin", (await CollationOfAsync(e, connection, "ParentPath"))!, StringComparison.OrdinalIgnoreCase);

            await provider.MkdirAsync("/docs");
            await provider.MkdirAsync("/Docs");
            await provider.WriteFileAsync("/docs/a.txt", "lower");
            await provider.WriteFileAsync("/Docs/a.txt", "upper");
            await provider.WriteFileAsync("/a_b", "underscore");
            await provider.WriteFileAsync("/acb", "c");
            await provider.MkdirAsync("/%");
            await provider.WriteFileAsync("/%/x.txt", "percent");
            await provider.WriteFileAsync("/Readme.md", "r");
            await provider.WriteFileAsync("/README.md", "R");

            Assert.Equal("lower", await provider.ReadFileAsync("/docs/a.txt"));
            Assert.Equal("upper", await provider.ReadFileAsync("/Docs/a.txt"));
            Assert.Equal("r", await provider.ReadFileAsync("/Readme.md"));
            Assert.Equal("R", await provider.ReadFileAsync("/README.md"));
            Assert.Equal(["a.txt"], (await provider.ListAsync("/Docs")).Select(x => x.Name));
            await Assert.ThrowsAsync<FileStorageNotFoundError>(() => provider.StatAsync("/DOCS"));

            // a move of /Docs keeps its own children and leaves /docs alone
            await provider.MkdirAsync("/archive");
            await provider.MoveAsync("/Docs", "/archive/Docs");
            Assert.Equal("upper", await provider.ReadFileAsync("/archive/Docs/a.txt"));
            Assert.Equal("lower", await provider.ReadFileAsync("/docs/a.txt"));

            // rm of /A_B-like names is exact (LIKE wildcards are data)
            await provider.RemoveAsync("/a_b", recursive: false);
            Assert.True(await provider.ExistsAsync("/acb"));
            Assert.False(await provider.ExistsAsync("/a_b"));
            await provider.RemoveAsync("/%", recursive: true);
            Assert.True(await provider.ExistsAsync("/docs/a.txt"));

            // rm without recursive of a case variant that does not exist is a 404, and deletes nothing
            await Assert.ThrowsAsync<FileStorageNotFoundError>(() => provider.RemoveAsync("/readme.MD", recursive: false));
            Assert.True(await provider.ExistsAsync("/Readme.md"));
            Assert.True(await provider.ExistsAsync("/README.md"));
        }
        finally
        {
            await drop();
        }
    }

    [SkippableTheory]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task ADatabaseOfAnEarlierReleaseIsUpgradedAndStepTwoGoesBack(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        var (connection, drop) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            string etag;
            using (var first = await NewProviderAsync(e, connection))
            {
                etag = await first.WriteFileIfAsync("/a.txt", [1], new WriteCondition { IfNoneMatch = "*" });
            }

            // Down of step 2: the columns compare as the database does, the generation goes
            await using (var db = Context(e, connection)) await FileStorageSchema.DownAsync(db);
            Assert.DoesNotContain("bin", (await CollationOfAsync(e, connection, "Path"))!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("bin", (await CollationOfAsync(e, connection, "ParentPath"))!, StringComparison.OrdinalIgnoreCase);

            // the provider upgrades it on first use (and again is a no-op): the paths are binary and the generation is new
            using var second = await NewProviderAsync(e, connection);
            Assert.Contains("bin", (await CollationOfAsync(e, connection, "Path"))!, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("bin", (await CollationOfAsync(e, connection, "ParentPath"))!, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(etag, await second.EtagAsync("/a.txt"));
            await second.WriteFileAsync("/A.txt", "other");
            Assert.Equal(2, (await second.ListAsync("/")).Count);
            await using (var db = Context(e, connection)) await FileStorageSchema.UpAsync(db);
        }
        finally
        {
            await drop();
        }
    }

    [Fact]
    public void TheModelGivesThePathColumnsABinaryCollationOnSqlServerAndMySql()
    {
        foreach (var (e, expected) in new[] { (SiteEngine.SqlServer, "Latin1_General_100_BIN2_UTF8"), (SiteEngine.MySql, "utf8mb4_bin") })
        {
            using var db = Context(e, e == SiteEngine.SqlServer ? "Server=x;Database=x" : "Server=x;Database=x;User=x");
            var entity = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Metadata.IDesignTimeModel>(db).Model.FindEntityType(typeof(FileEntity))!;
            Assert.Equal(expected, entity.FindProperty(nameof(FileEntity.Path))!.GetCollation());
            Assert.Equal(expected, entity.FindProperty(nameof(FileEntity.ParentPath))!.GetCollation());
        }
    }
}

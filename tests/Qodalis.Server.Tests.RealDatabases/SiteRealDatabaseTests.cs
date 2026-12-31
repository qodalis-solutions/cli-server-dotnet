using System.Data.Common;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Site.EfCore;
using Xunit;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>The engines the site store is verified on: <c>QD_TEST_POSTGRES</c>, <c>QD_TEST_MYSQL</c> and <c>QD_TEST_MSSQL</c> (see <see cref="SiteRealDb"/>).</summary>
public enum SiteEngine
{
    Postgres,
    MySql,
    SqlServer,
}

/// <summary>
/// Connections, throwaway databases and catalog reads of the site store's real-database tests. Each test makes its own database (so its migration history is its own) and drops it.
/// <c>QD_TEST_POSTGRES</c>: an Npgsql connection string or <c>postgres://user:password@host:port/db</c>; <c>QD_TEST_MYSQL</c>: an ADO.NET connection string or <c>mysql://user:password@host:port/db</c>;
/// <c>QD_TEST_MSSQL</c>: an ADO.NET connection string. The user must be allowed to create databases.
/// </summary>
public static class SiteRealDb
{
    public static SiteEngine Parse(string name) => name switch { "postgres" => SiteEngine.Postgres, "mysql" => SiteEngine.MySql, "mssql" => SiteEngine.SqlServer, _ => throw new ArgumentException(name) };

    public static string Variable(SiteEngine e) => e switch { SiteEngine.Postgres => "QD_TEST_POSTGRES", SiteEngine.MySql => "QD_TEST_MYSQL", _ => "QD_TEST_MSSQL" };

    public static string? Admin(SiteEngine e)
    {
        var value = Environment.GetEnvironmentVariable(Variable(e));
        if (string.IsNullOrWhiteSpace(value)) return null;
        switch (e)
        {
            case SiteEngine.Postgres: return PostgresTestSupport.Configured;
            case SiteEngine.MySql when value.StartsWith("mysql://", StringComparison.OrdinalIgnoreCase):
                var uri = new Uri(value);
                var user = uri.UserInfo.Split(':', 2);
                return new MySql.Data.MySqlClient.MySqlConnectionStringBuilder
                {
                    Server = uri.Host, Port = (uint)(uri.Port > 0 ? uri.Port : 3306), UserID = Uri.UnescapeDataString(user[0]), Password = user.Length > 1 ? Uri.UnescapeDataString(user[1]) : "",
                    Database = uri.AbsolutePath.Trim('/'), AllowPublicKeyRetrieval = true,
                }.ConnectionString;
            default: return value;
        }
    }

    public static void Require(SiteEngine e) => Skip.If(Admin(e) == null, $"{Variable(e)} is not set");

    public static Action<DbContextOptionsBuilder> Use(SiteEngine e, string connection) => e switch
    {
        SiteEngine.Postgres => o => o.UseNpgsql(connection),
        SiteEngine.MySql => o => o.UseMySQL(connection),
        _ => o => o.UseSqlServer(connection),
    };

    public static DbConnection Connect(SiteEngine e, string connection) => e switch
    {
        SiteEngine.Postgres => new Npgsql.NpgsqlConnection(connection),
        SiteEngine.MySql => new MySql.Data.MySqlClient.MySqlConnection(connection),
        _ => new Microsoft.Data.SqlClient.SqlConnection(connection),
    };

    public static string Q(SiteEngine e, string name) => e switch { SiteEngine.MySql => $"`{name}`", SiteEngine.SqlServer => $"[{name}]", _ => $"\"{name}\"" };

    public static async Task<List<object?[]>> RowsAsync(SiteEngine e, string connection, string sql)
    {
        await using var db = Connect(e, connection);
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = await reader.IsDBNullAsync(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    public static async Task ExecAsync(SiteEngine e, string connection, string sql)
    {
        await using var db = Connect(e, connection);
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static void ClearPools(SiteEngine e)
    {
        if (e == SiteEngine.Postgres) Npgsql.NpgsqlConnection.ClearAllPools();
        else if (e == SiteEngine.MySql) MySql.Data.MySqlClient.MySqlConnection.ClearAllPools();
        else Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
    }

    /// <summary>A new, empty database of the engine: its connection string and a function that drops it.</summary>
    public static async Task<(string Connection, Func<Task> Drop)> NewDatabaseAsync(SiteEngine e)
    {
        Require(e);
        var admin = Admin(e)!;
        var name = "qd_" + Guid.NewGuid().ToString("N")[..12];
        string own;
        switch (e)
        {
            case SiteEngine.Postgres:
                await ExecAsync(e, admin, $"CREATE DATABASE \"{name}\"");
                own = new Npgsql.NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
                break;
            case SiteEngine.MySql:
                await ExecAsync(e, admin, $"CREATE DATABASE `{name}` CHARACTER SET utf8mb4");
                own = new MySql.Data.MySqlClient.MySqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
                break;
            default:
                await ExecAsync(e, admin, $"CREATE DATABASE [{name}]");
                own = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(admin) { InitialCatalog = name }.ConnectionString;
                break;
        }
        return (own, async () =>
        {
            ClearPools(e);
            await ExecAsync(e, admin, e switch
            {
                SiteEngine.Postgres => $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)",
                SiteEngine.MySql => $"DROP DATABASE IF EXISTS `{name}`",
                _ => $"IF DB_ID('{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END",
            });
        });
    }

    /// <summary><c>table.column</c> → <c>type(length) collation null|not null</c> of every column of the tables (the length in characters for text), from the catalog.</summary>
    public static async Task<SortedDictionary<string, string>> ColumnsAsync(SiteEngine e, string connection, string prefix = "QdSite")
    {
        var sql = e switch
        {
            SiteEngine.SqlServer => "SELECT t.name, c.name, ty.name, CASE WHEN c.max_length = -1 THEN -1 WHEN ty.name LIKE 'n%' THEN c.max_length / 2 ELSE c.max_length END, c.collation_name, c.is_nullable " +
                                    $"FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.types ty ON ty.user_type_id = c.user_type_id WHERE t.name LIKE '{prefix}%'",
            SiteEngine.MySql => $"SELECT table_name, column_name, data_type, character_maximum_length, collation_name, CASE WHEN is_nullable = 'YES' THEN 1 ELSE 0 END FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name LIKE '{prefix}%'",
            _ => $"SELECT table_name, column_name, data_type, character_maximum_length, collation_name, CASE WHEN is_nullable = 'YES' THEN 1 ELSE 0 END FROM information_schema.columns WHERE table_schema = current_schema() AND table_name LIKE '{prefix}%'",
        };
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in await RowsAsync(e, connection, sql))
            result[$"{r[0]}.{r[1]}"] = $"{r[2]}({r[3] ?? "-"}) {r[4] ?? "default-collation"} {(Convert.ToInt32(r[5]) == 1 ? "NULL" : "NOT NULL")}";
        return result;
    }

    /// <summary>The index names (<c>table.index</c>) of the site tables.</summary>
    public static async Task<List<string>> IndexesAsync(SiteEngine e, string connection, string prefix = "QdSite")
    {
        var sql = e switch
        {
            SiteEngine.SqlServer => $"SELECT DISTINCT t.name, i.name FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id WHERE t.name LIKE '{prefix}%' AND i.name IS NOT NULL",
            SiteEngine.MySql => $"SELECT DISTINCT table_name, index_name FROM information_schema.statistics WHERE table_schema = DATABASE() AND table_name LIKE '{prefix}%'",
            _ => $"SELECT tablename, indexname FROM pg_indexes WHERE schemaname = current_schema() AND tablename LIKE '{prefix}%'",
        };
        return (await RowsAsync(e, connection, sql)).Select(r => $"{r[0]}.{r[1]}").Order(StringComparer.Ordinal).ToList();
    }
}

[CollectionDefinition("site-real-databases", DisableParallelization = true)]
public sealed class SiteRealDatabasesCollection;

/// <summary>
/// The site store (<c>plugins/site-efcore</c>) on a real PostgreSQL 17, MySQL 8.4 and SQL Server 2022, the .NET port of Node's <c>site-real-databases.test.ts</c>: migrations (from nothing, step by step, each
/// run twice, down and up), the SQL Server widths of step 3 from the old narrow widths, case sensitivity, index key lengths, the longest values in multi-byte and astral text through the store and the HTTP path, and one
/// publish end to end. Skipped unless the variable of the engine is set; run one after the other (the SQL Server container is usually emulated).
/// <code>QD_TEST_POSTGRES='postgres://postgres:pw@127.0.0.1:57432/site' QD_TEST_MYSQL='mysql://root:pw@127.0.0.1:57306/site'
/// QD_TEST_MSSQL='Server=127.0.0.1,57433;Database=master;User Id=sa;Password=Verify_Pass1;TrustServerCertificate=true;Encrypt=false'
/// DOTNET_ROLL_FORWARD=LatestMajor dotnet test tests/Qodalis.Server.Tests.RealDatabases --filter "FullyQualifiedName~SiteRealDatabaseTests"</code>
/// </summary>
[Collection("site-real-databases")]
public class SiteRealDatabaseTests
{
    private const string Emoji = "\U0001F600"; // 2 UTF-16 units, 4 bytes in UTF-8, 1 code point
    private const string Kanji = "\u65E5"; // 1 UTF-16 unit, 3 bytes
    private const string Accent = "\u00E9";

    /// <summary>The ids of the migration steps in the order they are registered (2 to 7 follow step 1, the model).</summary>
    private static readonly string[] AllSteps = ["1", "2", "3", "4", "5", "6", "7"];

    private static string Rep(string unit, int n) => string.Concat(Enumerable.Repeat(unit, n));

    private static int CodePoints(string s) => s.EnumerateRunes().Count();

    private static string Id() => Guid.NewGuid().ToString("N")[..26].ToUpperInvariant();

    private const string Now = "2026-12-30T10:00:00.000Z";

    private static async Task<(ServiceProvider Services, QdMigrationRunner Runner)> MigrationsAsync(SiteEngine e, string connection)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd =>
        {
            qd.AddSiteEfCore(SiteRealDb.Use(e, connection), o => o.EnsureCreated = false);
            qd.AddDatabases(m => m.AddSiteSchema("site"));
        });
        var sp = services.BuildServiceProvider();
        return (sp, sp.GetRequiredService<QdDatabases>().Require("site"));
    }

    private static async Task<ISiteStore> OpenStoreAsync(SiteEngine e, string connection, ServiceCollection? into = null)
    {
        var services = into ?? new ServiceCollection();
        services.AddDbContextFactory<SiteDbContext>(o => SiteRealDb.Use(e, connection)(o));
        var sp = services.BuildServiceProvider();
        var store = new EfCoreSiteStore<SiteDbContext>(sp);
        await store.CountSitesAsync(); // creates the tables when missing
        return store;
    }

    private static async Task UpToAsync(QdMigrationRunner runner, string to)
    {
        var run = await runner.UpAsync(new QdMigrationRunOptions { To = to });
        Assert.True(run.Status == "succeeded", $"up to {to}: {run.Status} {run.Error}");
    }

    /// <summary>Forgets that the steps ran, so the next run applies every one of them again on the tables that are there (each step must be safe to run twice).</summary>
    private static Task ForgetHistoryAsync(SiteEngine e, string connection, string? onlyId = null) =>
        SiteRealDb.ExecAsync(e, connection, $"DELETE FROM {SiteRealDb.Q(e, "QdMigrations")}" + (onlyId == null ? "" : $" WHERE {SiteRealDb.Q(e, "Id")} = '{onlyId}'"));

    // ----------------------------------------------------------------------------------------------------------- migrations

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task Migrations_from_nothing_and_step_by_step_each_run_twice_leave_the_same_tables(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        var (allCs, dropAll) = await SiteRealDb.NewDatabaseAsync(e);
        var (stepCs, dropStep) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            var (allSp, all) = await MigrationsAsync(e, allCs);
            var (stepSp, step) = await MigrationsAsync(e, stepCs);
            await using (allSp)
            await using (stepSp)
            {
                Assert.Equal(AllSteps, (await all.StatusAsync()).Select(s => s.Id));
                await UpToAsync(all, "7");
                foreach (var id in AllSteps) await UpToAsync(step, id);
                var a = await SiteRealDb.ColumnsAsync(e, allCs);
                var b = await SiteRealDb.ColumnsAsync(e, stepCs);
                var indexes = await SiteRealDb.IndexesAsync(e, allCs);
                Assert.True(a.Count > 100, $"{a.Count} columns");
                Assert.Equal(a, b);
                Assert.Equal(indexes, await SiteRealDb.IndexesAsync(e, stepCs));
                Assert.Contains(a.Keys, k => k.StartsWith("QdSiteSites.DataCollections"));
                Assert.Contains(a.Keys, k => k.StartsWith("QdSiteDatasets."));

                // every step runs a second time on the tables that are there: nothing changes and nothing fails
                await ForgetHistoryAsync(e, allCs);
                await UpToAsync(all, "7");
                foreach (var id in AllSteps)
                {
                    await ForgetHistoryAsync(e, stepCs);
                    await UpToAsync(step, id);
                }
                Assert.Equal(a, await SiteRealDb.ColumnsAsync(e, allCs));
                Assert.Equal(a, await SiteRealDb.ColumnsAsync(e, stepCs));
                Assert.Equal(indexes, await SiteRealDb.IndexesAsync(e, allCs));
                Assert.Equal(indexes, await SiteRealDb.IndexesAsync(e, stepCs));

                // steps 2 to 7 down (drop their columns, indexes and tables) and up again
                await UpToAsync(all, "7");
                var down = await all.DownAsync(new QdMigrationRunOptions { To = "1" });
                Assert.True(down.Status == "succeeded", $"down: {down.Error}");
                var without = await SiteRealDb.ColumnsAsync(e, allCs);
                Assert.DoesNotContain(without.Keys, k => k.StartsWith("QdSiteDatasets.") || k.StartsWith("QdSiteParts.") || k.StartsWith("QdSiteThemes.") || k.StartsWith("QdSiteThemeFiles.") || k == "QdSiteSites.DataCollections" || k == "QdSiteSites.ThemeId");
                Assert.DoesNotContain(await SiteRealDb.IndexesAsync(e, allCs), i => i.EndsWith(".IX_QdSiteSites_ThemeId"));
                await UpToAsync(all, "7");
                Assert.Equal(a, await SiteRealDb.ColumnsAsync(e, allCs));
            }
        }
        finally
        {
            await dropAll();
            await dropStep();
        }
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task A_database_of_step_one_holding_rows_is_upgraded_to_two_and_three_twice_and_the_rows_read_back(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        var (cs, drop) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            var (sp, runner) = await MigrationsAsync(e, cs);
            await using (sp)
            {
                await UpToAsync(runner, "3");
                var store = await OpenStoreAsync(e, cs);
                var site = new SiteRecord { Id = Id(), Name = "Old" + Emoji, PathPrefix = "/old", HomePageId = Id(), CreatedAt = Now, UpdatedAt = Now };
                await store.SaveSiteAsync(site, true);
                // the database as step 1 left it: the columns and the table of step 2 are gone, the rows stay
                var rolled = await runner.DownAsync(new QdMigrationRunOptions { To = "1" });
                Assert.True(rolled.Status == "succeeded", $"down: {rolled.Error}");
                for (var i = 0; i < 2; i++)
                {
                    await UpToAsync(runner, "3");
                    await ForgetHistoryAsync(e, cs, "2");
                    await ForgetHistoryAsync(e, cs, "3");
                }
                await UpToAsync(runner, "3");
                var back = await (await OpenStoreAsync(e, cs)).GetSiteAsync(site.Id);
                Assert.Equal("Old" + Emoji, back!.Name);
                Assert.Empty(back.DataCollections);
            }
        }
        finally { await drop(); }
    }

    // ----------------------------------------------------------------------------------------------------------- step 7 (site themes)

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task Step_7_up_down_and_up_again_adds_the_theme_tables_columns_and_index_and_takes_them_away_keeping_every_row(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        var (cs, drop) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            var (sp, runner) = await MigrationsAsync(e, cs);
            await using (sp)
            {
                // step 1 creates the tables from the whole model (a fresh database already has step 7's columns), so the schema of step 6 is what step 7 down leaves
                await UpToAsync(runner, "7");
                var cut = await runner.DownAsync(new QdMigrationRunOptions { To = "6" });
                Assert.True(cut.Status == "succeeded", $"down: {cut.Error}");
                var before = await SiteRealDb.ColumnsAsync(e, cs);
                Assert.DoesNotContain(before.Keys, k => k.StartsWith("QdSiteThemes.") || k == "QdSiteSites.ThemeId" || k == "QdSiteForms.Moderation" || k == "QdSiteMedia.Decorative");
                await UpToAsync(runner, "7");
                var after = await SiteRealDb.ColumnsAsync(e, cs);
                foreach (var column in new[] { "QdSiteSites.ThemeId", "QdSiteSites.ThemeVersion", "QdSiteSites.ThemeScheme", "QdSiteVersions.ThemeId", "QdSiteVersions.ThemeVersion", "QdSiteVersionFiles.Encoding", "QdSiteMedia.Decorative", "QdSiteForms.Moderation" })
                    Assert.Contains(after.Keys, k => k == column);
                // every added column is nullable: a row of before is on the built-in look, is not decorative and has moderation on
                foreach (var column in new[] { "QdSiteSites.ThemeId", "QdSiteSites.ThemeVersion", "QdSiteSites.ThemeScheme", "QdSiteVersions.ThemeId", "QdSiteVersions.ThemeVersion", "QdSiteVersionFiles.Encoding", "QdSiteMedia.Decorative", "QdSiteForms.Moderation" })
                    Assert.DoesNotContain("NOT NULL", after[column]);
                // the key of the theme files is (ThemeId 40, Path 160); on MySQL and SQL Server it is binary, so it fits the engine's key limits and tells A from a
                Assert.Contains("(40)", after["QdSiteThemeFiles.ThemeId"]);
                Assert.Contains("(160)", after["QdSiteThemeFiles.Path"]);
                Assert.Contains(await SiteRealDb.IndexesAsync(e, cs), i => i == "QdSiteSites.IX_QdSiteSites_ThemeId");
                Assert.Contains(await SiteRealDb.IndexesAsync(e, cs), i => i.StartsWith("QdSiteThemeFiles."));

                var store = await OpenStoreAsync(e, cs);
                var site = new SiteRecord { Id = Id(), Name = "Themed", PathPrefix = "/t", HomePageId = Id(), CreatedAt = Now, UpdatedAt = Now, ThemeId = Rep("a", 40), ThemeVersion = "1.2.3", ThemeScheme = "pine" };
                await store.SaveSiteAsync(site, true);
                var theme = new ThemeRecord { Id = Rep("a", 40), Version = "1.2.3", Name = "Long" + Emoji, Manifest = new JsonObject { ["id"] = Rep("a", 40) }, InstalledAt = Now };
                var files = new[] { "css/a.css", "css/A.css", $"css/{Rep("z", 156)}" }.Select(p => new ThemeFileRecord(p, "text/css", 1, Rep("0", 64), "eA==")).ToList();
                await store.SaveThemeAsync(theme, files, false);
                Assert.Equal(["css/A.css", "css/a.css", $"css/{Rep("z", 156)}"], (await store.ListThemeFilesAsync(theme.Id)).Select(f => f.Path).Order(StringComparer.Ordinal));
                Assert.Equal("css/A.css", (await store.GetThemeFileAsync(theme.Id, "css/A.css"))!.Path);
                Assert.Equal([site.Id], (await store.SitesUsingThemeAsync(theme.Id)).Select(x => x.Id));
                Assert.False(await store.DeleteThemeAsync(theme.Id, unlessUsed: true));

                // down: the index, the columns and the two tables go; the site row stays
                var down = await runner.DownAsync(new QdMigrationRunOptions { To = "6" });
                Assert.True(down.Status == "succeeded", $"down: {down.Error}");
                Assert.Equal(before.Keys, (await SiteRealDb.ColumnsAsync(e, cs)).Keys);
                Assert.DoesNotContain(await SiteRealDb.IndexesAsync(e, cs), i => i.EndsWith(".IX_QdSiteSites_ThemeId"));
                Assert.Single(await SiteRealDb.RowsAsync(e, cs, $"SELECT 1 FROM {SiteRealDb.Q(e, "QdSiteSites")}"));
                await UpToAsync(runner, "7");
                Assert.Equal(after, await SiteRealDb.ColumnsAsync(e, cs));
            }
        }
        finally { await drop(); }
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task A_database_of_step_six_holding_rows_is_upgraded_to_seven_twice_and_the_rows_read_with_the_defaults_of_before(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        var (cs, drop) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            var (sp, runner) = await MigrationsAsync(e, cs);
            await using (sp)
            {
                await UpToAsync(runner, "7");
                var store = await OpenStoreAsync(e, cs);
                var site = new SiteRecord { Id = Id(), Name = "Old" + Emoji, PathPrefix = "/old", HomePageId = Id(), CreatedAt = Now, UpdatedAt = Now };
                await store.SaveSiteAsync(site, true);
                var form = new FormRecord { Id = Id(), SiteId = site.Id, Name = "Contact", UpdatedAt = Now };
                await store.SaveFormAsync(form, true);
                var media = new MediaRecord { Id = Id(), SiteId = site.Id, Path = "/m/a.png", FileName = "a.png", ContentType = "image/png", Etag = "e", Size = 1, Alt = "a", CreatedAt = Now };
                await store.SaveMediaAsync(media, true);
                // the database as step 6 left it: the rows stay, the columns of step 7 are gone
                var rolled = await runner.DownAsync(new QdMigrationRunOptions { To = "6" });
                Assert.True(rolled.Status == "succeeded", $"down: {rolled.Error}");
                for (var i = 0; i < 2; i++)
                {
                    await UpToAsync(runner, "7");
                    await ForgetHistoryAsync(e, cs, "7");
                }
                await UpToAsync(runner, "7");
                var reopened = await OpenStoreAsync(e, cs);
                var back = await reopened.GetSiteAsync(site.Id);
                Assert.Equal(("Old" + Emoji, null, null), (back!.Name, back.ThemeId, back.ThemeVersion));
                Assert.True((await reopened.GetFormAsync(form.Id))!.Moderation);
                Assert.False((await reopened.GetMediaAsync(media.Id))!.Decorative);
                // and the new columns take values
                await reopened.SaveSiteAsync(back with { ThemeId = "harbor", ThemeVersion = "1.0.0" }, false);
                Assert.Equal("harbor", (await reopened.GetSiteAsync(site.Id))!.ThemeId);
            }
        }
        finally { await drop(); }
    }

    /// <summary>The counters of the site and of its versions and the site-only host flag, from the table (a null stays null), as text: <c>site|version|isolate</c>.</summary>
    private static async Task<string> CountersAsync(SiteEngine e, string connection, string siteId)
    {
        var sites = SiteRealDb.Q(e, "QdSiteSites");
        var versions = SiteRealDb.Q(e, "QdSiteVersions");
        var rows = await SiteRealDb.RowsAsync(e, connection, $"SELECT s.{SiteRealDb.Q(e, "SourceRevision")}, v.{SiteRealDb.Q(e, "SourceRevision")}, s.{SiteRealDb.Q(e, "IsolateHost")} FROM {sites} s JOIN {versions} v ON v.{SiteRealDb.Q(e, "SiteId")} = s.{SiteRealDb.Q(e, "Id")} WHERE s.{SiteRealDb.Q(e, "Id")} = '{siteId}'");
        var r = Assert.Single(rows);
        return string.Join("|", r.Select(x => x == null ? "null" : x is bool b ? (b ? "true" : "false") : Convert.ToString(x)));
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task A_released_database_with_a_site_and_a_version_is_upgraded_to_seven_and_started_twice_counters_read_zero_a_feeding_change_raises_the_source_revision_and_rebuildNeeded_follows(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        var (cs, drop) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            // a site with a live version, as a server of the released schema left it: steps 1 to 6, the columns of step 7 gone
            string siteId, versionId, home;
            await using (var host = await SiteTestHost.StartAsync(qd: c => c.AddSiteEfCore(SiteRealDb.Use(e, cs))))
            {
                var a = new SiteApi(host);
                var site = await a.Site();
                siteId = SiteApi.Id(site);
                home = site["homePageId"]!.GetValue<string>();
                versionId = (await PublishAsync(a, siteId, [home], "released")).Id!;
                Assert.False((await a.Get($"/sites/{siteId}")).Body!["rebuildNeeded"]!.GetValue<bool>());
            }
            var (sp, runner) = await MigrationsAsync(e, cs);
            await using (sp)
            {
                await UpToAsync(runner, "7");
                var down = await runner.DownAsync(new QdMigrationRunOptions { To = "6" });
                Assert.True(down.Status == "succeeded", $"down: {down.Error}");
                var released = await SiteRealDb.ColumnsAsync(e, cs);
                Assert.DoesNotContain(released.Keys, k => k == "QdSiteSites.SourceRevision" || k == "QdSiteVersions.SourceRevision" || k == "QdSiteSites.IsolateHost");
                Assert.Equal(1, (await SiteRealDb.RowsAsync(e, cs, $"SELECT 1 FROM {SiteRealDb.Q(e, "QdSiteVersions")}")).Count);

                // the upgrade, run twice (the second time on the tables that are there)
                await UpToAsync(runner, "7");
                Assert.Equal("0|0|null", await CountersAsync(e, cs, siteId));
                await ForgetHistoryAsync(e, cs, "7");
                await UpToAsync(runner, "7");
                Assert.Equal("0|0|null", await CountersAsync(e, cs, siteId));
                var upgraded = await SiteRealDb.ColumnsAsync(e, cs);
                Assert.Contains("NULL", upgraded["QdSiteSites.SourceRevision"]);
                Assert.DoesNotContain("NOT NULL", upgraded["QdSiteSites.SourceRevision"]);
                Assert.DoesNotContain("NOT NULL", upgraded["QdSiteVersions.SourceRevision"]);
                Assert.DoesNotContain("NOT NULL", upgraded["QdSiteSites.IsolateHost"]);
            }

            // the database is started a first and a second time: the counters read 0 and false, rebuildNeeded is false
            for (var start = 1; start <= 2; start++)
            {
                await using var host = await SiteTestHost.StartAsync(qd: c => c.AddSiteEfCore(SiteRealDb.Use(e, cs)));
                var a = new SiteApi(host);
                var read = (await a.Get($"/sites/{siteId}")).Body!;
                Assert.False(read["rebuildNeeded"]!.GetValue<bool>(), $"start {start}");
                Assert.False(read["isolateHost"]!.GetValue<bool>());
                Assert.Equal(versionId, read["activeVersionId"]!.GetValue<string>());
                var listed = (await a.Get("/sites")).Items.Single(x => SiteApi.Id(x!) == siteId)!;
                Assert.False(listed["rebuildNeeded"]!.GetValue<bool>());
                Assert.Equal(0, (await host.Service.Store.GetSiteAsync(siteId))!.SourceRevision);
                Assert.Equal(0, (await host.Service.Store.GetVersionAsync(versionId))!.SourceRevision);
                Assert.Equal("0|0|null", await CountersAsync(e, cs, siteId));
            }

            // routing and the site-only host are not feeds, a title is
            await using (var host = await SiteTestHost.StartAsync(qd: c => c.AddSiteEfCore(SiteRealDb.Use(e, cs))))
            {
                var a = new SiteApi(host);
                // routing and the site-only host are not feeds: the counter stays
                Assert.Equal(200, (await a.Put($"/sites/{siteId}", new { hosts = new[] { "kept.example" }, isolateHost = true })).Status);
                Assert.Equal("0|0|true", await CountersAsync(e, cs, siteId));
                Assert.False((await a.Get($"/sites/{siteId}")).Body!["rebuildNeeded"]!.GetValue<bool>());
                Assert.Equal(200, (await a.Put($"/sites/{siteId}", new { isolateHost = false, hosts = Array.Empty<string>() })).Status);
                // a feed: the title reaches the live pages
                Assert.Equal(200, (await a.Put($"/sites/{siteId}", new { title = "Another title " + Emoji })).Status);
                Assert.Equal("1|0|false", await CountersAsync(e, cs, siteId));
                Assert.True((await a.Get($"/sites/{siteId}")).Body!["rebuildNeeded"]!.GetValue<bool>());
            }

            // after the change the next start still sees the revision: the live pages are out of date until a version is built for it
            await using (var host = await SiteTestHost.StartAsync(qd: c => c.AddSiteEfCore(SiteRealDb.Use(e, cs))))
            {
                var a = new SiteApi(host);
                Assert.Equal("1|0|false", await CountersAsync(e, cs, siteId));
                Assert.True((await a.Get($"/sites/{siteId}")).Body!["rebuildNeeded"]!.GetValue<bool>());
                Assert.True((await a.Get("/sites")).Items.Single(x => SiteApi.Id(x!) == siteId)!["rebuildNeeded"]!.GetValue<bool>());
                var built = await PublishAsync(a, siteId, [home], "rebuilt");
                Assert.Equal(201, built.Status);
                Assert.False((await a.Get($"/sites/{siteId}")).Body!["rebuildNeeded"]!.GetValue<bool>());
                Assert.Equal(1, (await host.Service.Store.GetVersionAsync(built.Id!))!.SourceRevision);
                // a rollback to the old version makes the pages out of date again
                Assert.Equal(200, (await a.Post($"/versions/{versionId}/activate")).Status);
                Assert.True((await a.Get($"/sites/{siteId}")).Body!["rebuildNeeded"]!.GetValue<bool>());
            }
        }
        finally { await drop(); }
    }

    // ----------------------------------------------------------------------------------------------------------- step 3

    [SkippableFact]
    public async Task Step_3_on_SQL_Server_from_the_old_widths_doubles_the_text_columns_keeps_collation_and_nullability_and_the_long_text_then_fits()
    {
        var e = SiteEngine.SqlServer;
        var (cs, drop) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            var (sp, runner) = await MigrationsAsync(e, cs);
            await using (sp)
            {
                await UpToAsync(runner, "2");
                var wide = await SiteRealDb.ColumnsAsync(e, cs);
                var q = (string n) => SiteRealDb.Q(e, n);
                // age the tables to the widths of before step 3: the validated limit as the width (nvarchar(n) counted as characters), same collation and nullability
                await using var context = sp.GetRequiredService<IDbContextFactory<SiteDbContext>>().CreateDbContext();
                var narrowed = new List<string>();
                foreach (var (entity, name) in SiteModelBuilderExtensions.CodePointColumns)
                {
                    // the tables of steps 4 and 7 never had the old widths: those steps make them at the width of the model, and step 3 leaves them alone
                    if (SiteModelBuilderExtensions.Step4Entities.Contains(entity) || SiteModelBuilderExtensions.Step7Entities.Contains(entity)) continue;
                    var type = context.Model.FindEntityType(entity)!;
                    var property = type.FindProperty(name)!;
                    var table = type.GetTableName()!;
                    var width = property.GetMaxLength()!.Value;
                    Assert.True(wide.ContainsKey($"{table}.{name}"), $"{table}.{name}");
                    Assert.StartsWith($"nvarchar({(width > 4000 ? -1 : width)})", wide[$"{table}.{name}"]);
                    var collation = (await SiteRealDb.RowsAsync(e, cs, $"SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID('{table}') AND name = '{name}'"))[0][0];
                    await SiteRealDb.ExecAsync(e, cs, $"ALTER TABLE {q(table)} ALTER COLUMN {q(name)} nvarchar({width / 2}) COLLATE {collation} {(property.IsNullable ? "NULL" : "NOT NULL")}");
                    narrowed.Add($"{table}.{name}");
                }
                // indexes of their own on two of the columns (growing an nvarchar under an index must work)
                await SiteRealDb.ExecAsync(e, cs, $"CREATE INDEX IX_verify_name ON {q("QdSiteSites")} ({q("Name")})");
                try { await SiteRealDb.ExecAsync(e, cs, $"CREATE INDEX IX_verify_to ON {q("QdSiteRedirects")} ({q("ToPath")})"); } catch (DbException) { /* more than 1700 bytes once widened */ }
                var old = await SiteRealDb.ColumnsAsync(e, cs);
                Assert.StartsWith("nvarchar(200)", old["QdSiteSites.Name"]);
                Assert.StartsWith("nvarchar(700)", old["QdSiteRedirects.ToPath"]);

                await UpToAsync(runner, "3");
                var after = await SiteRealDb.ColumnsAsync(e, cs);
                // twice: step 3 again on the widened tables changes nothing
                await ForgetHistoryAsync(e, cs, "3");
                await UpToAsync(runner, "3");
                Assert.Equal(after, await SiteRealDb.ColumnsAsync(e, cs));

                var report = new List<string>();
                foreach (var (key, before) in old)
                {
                    var now = after[key];
                    report.Add($"{key}: {before} -> {now}");
                    if (!before.StartsWith("nvarchar(")) { Assert.Equal(before, now); continue; }
                    var collationAndNull = (string s) => s[(s.IndexOf(')') + 1)..];
                    Assert.Equal(collationAndNull(before), collationAndNull(now));
                    if (narrowed.Contains(key)) Assert.Equal(wide[key], now);
                    else Assert.Equal(before, now); // slugs, paths, ids and the other single width columns are not touched
                }
                Assert.StartsWith("nvarchar(400)", after["QdSiteSites.Name"]);
                Assert.StartsWith("nvarchar(1000)", after["QdSiteSites.Description"]);
                Assert.StartsWith("nvarchar(1400)", after["QdSiteRedirects.ToPath"]);
                Assert.Equal(old["QdSitePages.Slug"], after["QdSitePages.Slug"]);
                Assert.Contains("Latin1_General_100_BIN2_UTF8", after["QdSitePages.Slug"]);
                Assert.StartsWith("nvarchar(400)", after["QdSiteVersionFiles.Path"]);
                if (Environment.GetEnvironmentVariable("QD_TEST_REPORT") is { Length: > 0 } file) await File.WriteAllLinesAsync(file, report);

                // the long text fits now: 200 emoji are 400 units
                var store = await OpenStoreAsync(e, cs);
                var site = new SiteRecord { Id = Id(), Name = Rep(Emoji, 200), PathPrefix = "/old", Description = Rep(Emoji, 500), HomePageId = Id(), CreatedAt = Now, UpdatedAt = Now };
                await store.SaveSiteAsync(site, true);
                var back = (await store.GetSiteAsync(site.Id))!;
                Assert.Equal((200, 500), (CodePoints(back.Name), CodePoints(back.Description)));
            }
        }
        finally { await drop(); }
    }

    // ----------------------------------------------------------------------------------------------------------- case sensitivity and keys

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task Redirect_sources_version_file_paths_and_page_slugs_differing_only_in_case_are_different_and_a_real_duplicate_is_refused(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        var (cs, drop) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            var (sp, runner) = await MigrationsAsync(e, cs);
            await using (sp)
            {
                await UpToAsync(runner, "7");
                var store = await OpenStoreAsync(e, cs);
                var site = new SiteRecord { Id = Id(), Name = "S", PathPrefix = "/s", HomePageId = Id(), CreatedAt = Now, UpdatedAt = Now };
                await store.SaveSiteAsync(site, true);
                foreach (var from in new[] { "/Old", "/old", "/OLD" })
                    await store.SaveRedirectAsync(new RedirectRecord(Id(), site.Id, from, "/x", false, Now));
                await Assert.ThrowsAnyAsync<Exception>(() => store.SaveRedirectAsync(new RedirectRecord(Id(), site.Id, "/old", "/z", false, Now)));
                Assert.Equal(["/OLD", "/Old", "/old"], (await store.AllRedirectsAsync(site.Id)).Select(r => r.FromPath).Order(StringComparer.Ordinal));
                Assert.Equal("/old", (await store.FindRedirectAsync(site.Id, "/old"))!.FromPath);
                Assert.Equal("/Old", (await store.FindRedirectAsync(site.Id, "/Old"))!.FromPath);
                Assert.Null(await store.FindRedirectAsync(site.Id, "/oLD"));

                // version files, through raw SQL on the table (its key is (VersionId, Path))
                var t = SiteRealDb.Q(e, "QdSiteVersionFiles");
                string Insert(string path) =>
                    $"INSERT INTO {t} ({string.Join(", ", new[] { "VersionId", "Path", "ContentType", "Status", "Content", "ETag" }.Select(c => SiteRealDb.Q(e, c)))}) VALUES ('v1', '{path}', 'text/plain', 200, 'x', 'e')";
                await SiteRealDb.ExecAsync(e, cs, Insert("/Readme.txt"));
                await SiteRealDb.ExecAsync(e, cs, Insert("/readme.txt"));
                await Assert.ThrowsAnyAsync<DbException>(() => SiteRealDb.ExecAsync(e, cs, Insert("/readme.txt")));
                Assert.Empty(await SiteRealDb.RowsAsync(e, cs, $"SELECT 1 FROM {t} WHERE {SiteRealDb.Q(e, "Path")} = '/README.TXT'"));

                // slugs: the unique key (SiteId, ParentId, Slug) is case sensitive too
                foreach (var slug in new[] { "About", "about" })
                    await store.SavePageAsync(new PageRecord { Id = Id(), SiteId = site.Id, Slug = slug, Title = slug, CreatedAt = Now, UpdatedAt = Now }, true, null, 5);
                await Assert.ThrowsAnyAsync<Exception>(() => store.SavePageAsync(new PageRecord { Id = Id(), SiteId = site.Id, Slug = "about", Title = "dup", CreatedAt = Now, UpdatedAt = Now }, true, null, 5));
            }
        }
        finally { await drop(); }
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task Index_keys_take_the_longest_path_and_slug_and_stay_under_the_SQL_Server_limits(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        var (cs, drop) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            var (sp, runner) = await MigrationsAsync(e, cs);
            await using (sp)
            {
                await UpToAsync(runner, "7");
                var store = await OpenStoreAsync(e, cs);
                var site = new SiteRecord { Id = Id(), Name = "S", PathPrefix = "/" + Rep("a", 199), HomePageId = Id(), CreatedAt = Now, UpdatedAt = Now };
                await store.SaveSiteAsync(site, true);
                var longPath = "/" + Rep("a", 399);
                var other = "/" + Rep("b", 399);
                await store.SaveRedirectAsync(new RedirectRecord(Id(), site.Id, longPath, "/x", false, Now));
                await store.SaveRedirectAsync(new RedirectRecord(Id(), site.Id, other, "/x", false, Now));
                await Assert.ThrowsAnyAsync<Exception>(() => store.SaveRedirectAsync(new RedirectRecord(Id(), site.Id, longPath, "/y", false, Now)));
                var pageId = Id();
                await store.SavePageAsync(new PageRecord { Id = pageId, SiteId = site.Id, Slug = Rep("a", 100), Title = "P", CreatedAt = Now, UpdatedAt = Now }, true, null, 5);
                await store.SavePageAsync(new PageRecord { Id = Id(), SiteId = site.Id, ParentId = pageId, Slug = Rep("a", 100), Title = "C", CreatedAt = Now, UpdatedAt = Now }, true, null, 5);
                await Assert.ThrowsAnyAsync<Exception>(() => store.SavePageAsync(new PageRecord { Id = Id(), SiteId = site.Id, Slug = Rep("a", 100), Title = "dup", CreatedAt = Now, UpdatedAt = Now }, true, null, 5));
                var version = new VersionRecord { Id = Id(), SiteId = site.Id, Number = 1, CreatedAt = Now, Routes = [], FileCount = 2 };
                await store.CommitPublishAsync(new PublishCommit
                {
                    SiteId = site.Id, Version = version, KeepVersions = 5,
                    Files = [new VersionFileRecord(longPath, "text/html", 200, "x", "\"e\""), new VersionFileRecord(other, "text/html", 200, "x", "\"e\"")],
                    Publish = [],
                });
                Assert.NotNull(await store.GetVersionFileAsync(version.Id, longPath));
                Assert.NotNull(await store.GetVersionFileAsync(version.Id, other));

                if (e == SiteEngine.SqlServer)
                {
                    var keys = await SiteRealDb.RowsAsync(e, cs,
                        "SELECT i.name, i.is_primary_key, i.is_unique, i.type_desc, SUM(CASE WHEN c.max_length = -1 THEN 9999 ELSE c.max_length END) AS bytes FROM sys.indexes i " +
                        "JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id " +
                        "JOIN sys.tables t ON t.object_id = i.object_id WHERE t.name LIKE 'QdSite%' AND i.index_id > 0 GROUP BY i.name, i.index_id, i.is_primary_key, i.is_unique, i.type_desc");
                    Assert.True(keys.Count > 5);
                    foreach (var k in keys) Assert.True(Convert.ToInt32(k[4]) <= (((string)k[3]!).StartsWith("CLUSTERED") ? 900 : 1700), $"{k[0]} is {k[4]} bytes");
                    Assert.True(keys.Max(k => Convert.ToInt32(k[4])) <= 900, "the largest key is over 900 bytes: " + string.Join(", ", keys.Select(k => $"{k[0]}={k[4]}")));
                }
            }
        }
        finally { await drop(); }
    }

    // ----------------------------------------------------------------------------------------------------------- the longest values through the store

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task Every_free_text_column_takes_its_full_validated_length_in_astral_multi_byte_and_accented_text_through_the_store(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        var (cs, drop) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            var (sp, runner) = await MigrationsAsync(e, cs);
            await using (sp)
            {
                await UpToAsync(runner, "7");
                var store = await OpenStoreAsync(e, cs);
                var n = 0;
                foreach (var ch in new[] { Emoji, Kanji, Accent })
                {
                    var tag = $"{++n}";
                    var siteId = Id();
                    var homeId = Id();
                    var site = new SiteRecord
                    {
                        Id = siteId, Name = Rep(ch, 200), PathPrefix = "/s" + tag, BaseUrl = "https://example.com/" + Rep(ch, 480), Title = Rep(ch, 200), Description = Rep(ch, 500), HomePageId = homeId,
                        CreatedAt = Now, UpdatedAt = Now,
                    };
                    await store.SaveSiteAsync(site, true);
                    var back = (await store.GetSiteAsync(siteId))!;
                    Assert.Equal((site.Name, site.BaseUrl, site.Title, site.Description), (back.Name, back.BaseUrl, back.Title, back.Description));

                    var page = new PageRecord
                    {
                        Id = homeId, SiteId = siteId, Slug = "", Title = Rep(ch, 200), SeoTitle = Rep(ch, 200), SeoDescription = Rep(ch, 500), SeoCanonicalUrl = "https://example.com/" + Rep(ch, 680),
                        ItemCollection = Rep(ch, 100), CreatedBy = Rep(ch, 200), UpdatedBy = Rep(ch, 200), CreatedAt = Now, UpdatedAt = Now,
                        Document = new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray() },
                    };
                    await store.SavePageAsync(page, true, new RevisionRecord(homeId, 1, page.Snapshot(), Now, Rep(ch, 200)), 5);
                    var pageBack = (await store.GetPageAsync(homeId))!;
                    Assert.Equal((page.Title, page.SeoTitle, page.SeoDescription, page.SeoCanonicalUrl, page.ItemCollection, page.CreatedBy, page.UpdatedBy),
                        (pageBack.Title, pageBack.SeoTitle, pageBack.SeoDescription, pageBack.SeoCanonicalUrl, pageBack.ItemCollection, pageBack.CreatedBy, pageBack.UpdatedBy));
                    Assert.Equal(Rep(ch, 200), (await store.GetRevisionAsync(homeId, 1))!.CreatedBy);

                    var menu = new MenuRecord(Id(), siteId, Rep(ch, 100), new JsonArray(), Now);
                    await store.SaveMenuAsync(menu, true);
                    Assert.Equal(menu.Name, (await store.GetMenuAsync(menu.Id))!.Name);

                    var form = new FormRecord { Id = Id(), SiteId = siteId, Name = Rep(ch, 100), SubmitLabel = Rep(ch, 60), SuccessMessage = Rep(ch, 500), ErrorMessage = Rep(ch, 500), ConsentLabel = Rep(ch, 300), UpdatedAt = Now };
                    await store.SaveFormAsync(form, true);
                    var formBack = (await store.GetFormAsync(form.Id))!;
                    Assert.Equal((form.Name, form.SubmitLabel, form.SuccessMessage, form.ErrorMessage, form.ConsentLabel), (formBack.Name, formBack.SubmitLabel, formBack.SuccessMessage, formBack.ErrorMessage, formBack.ConsentLabel));

                    var media = new MediaRecord { Id = Id(), SiteId = siteId, FileName = Rep(ch, 100), ContentType = "image/png", Alt = Rep(ch, 500), CreatedAt = Now, CreatedBy = Rep(ch, 200) };
                    await store.SaveMediaAsync(media, true);
                    var mediaBack = (await store.GetMediaAsync(media.Id))!;
                    Assert.Equal((media.FileName, media.Alt, media.CreatedBy), (mediaBack.FileName, mediaBack.Alt, mediaBack.CreatedBy));

                    var dataset = new DatasetRecord { Id = Rep("d", 31) + tag, Name = Rep(ch, 100), Source = Rep(ch, 100), Query = "select 1", KeyField = Rep(ch, 64), CreatedAt = Now, UpdatedAt = Now };
                    await store.SaveDatasetAsync(dataset, true);
                    var datasetBack = (await store.GetDatasetAsync(dataset.Id))!;
                    Assert.Equal((dataset.Name, dataset.Source, dataset.KeyField), (datasetBack.Name, datasetBack.Source, datasetBack.KeyField));

                    var version = new VersionRecord { Id = Id(), SiteId = siteId, Number = 1, CreatedAt = Now, CreatedBy = Rep(ch, 200), Routes = [new SiteRoute(homeId, "/")], FileCount = 1, Note = Rep(ch, 500) };
                    await store.CommitPublishAsync(new PublishCommit
                    {
                        SiteId = siteId, Version = version, KeepVersions = 5,
                        Files = [new VersionFileRecord("/", "text/html; charset=utf-8", 200, "<p>" + Rep(ch, 50) + "</p>", "\"" + Rep("f", 32) + "\"")],
                        Publish = [new PublishPageChange(homeId, 1, Now)],
                        RedirectsToSave = [new RedirectRecord(Id(), siteId, "/r", "https://example.com/" + Rep(ch, 680), false, Now)],
                    });
                    var versionBack = (await store.GetVersionAsync(version.Id))!;
                    Assert.Equal((version.Note, version.CreatedBy), (versionBack.Note, versionBack.CreatedBy));
                    Assert.Equal("<p>" + Rep(ch, 50) + "</p>", (await store.GetVersionFileAsync(version.Id, "/"))!.Content);
                    Assert.Equal("https://example.com/" + Rep(ch, 680), Assert.Single(await store.AllRedirectsAsync(siteId)).ToPath);
                }
            }
        }
        finally { await drop(); }
    }

    // ----------------------------------------------------------------------------------------------------------- the HTTP path

    private static async Task<(SiteTestHost Host, SiteApi Api, Func<Task> Cleanup)> StartHttpAsync(SiteEngine e)
    {
        var (cs, drop) = await SiteRealDb.NewDatabaseAsync(e);
        var host = await SiteTestHost.StartAsync(qd: c => c.AddSiteEfCore(SiteRealDb.Use(e, cs)));
        return (host, new SiteApi(host), async () =>
        {
            await host.DisposeAsync();
            await drop();
        });
    }

    private static async Task<Res> PublishAsync(SiteApi a, string siteId, string[] pages, string? note = null)
    {
        var made = await a.BundleOf(siteId, pages);
        var (files, routes) = SiteApi.Build(made["bundle"]!);
        var body = new JsonObject { ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(pages.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()), ["files"] = files, ["routes"] = routes };
        if (note != null) body["note"] = note;
        return await a.Post($"/sites/{siteId}/versions", body);
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task The_service_works_from_an_empty_database_pages_forms_redirects_paging_and_one_publish_bundle_version_activate(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        SiteRealDb.Require(e);
        var (host, a, cleanup) = await StartHttpAsync(e);
        try
        {
            var site = await a.Site();
            var siteId = SiteApi.Id(site);
            for (var i = 0; i < 5; i++) await a.Page(siteId, $$"""{ "title": "P{{i}}", "slug": "p{{i}}" }""");
            var list = await a.Get($"/sites/{siteId}/pages");
            Assert.Equal(200, list.Status);
            Assert.True(list.Body is JsonObject o ? o["items"]!.AsArray().Count >= 5 : list.Body!.AsArray().Count >= 5);
            var dup = await a.Post($"/sites/{siteId}/pages", new { title = "dup", slug = "p1" });
            Assert.True(dup.Status == 409 && dup.Code != null, $"{dup.Status} {dup.Text}");

            // bundle -> version -> activate
            var home = site["homePageId"]!.GetValue<string>();
            var v1 = await PublishAsync(a, siteId, [home], "first " + Emoji);
            Assert.Equal(201, v1.Status);
            var v2 = await PublishAsync(a, siteId, [home], "second");
            Assert.Equal(201, v2.Status);
            var activated = await a.Post($"/versions/{v1.Id}/activate");
            Assert.Equal(200, activated.Status);
            Assert.Equal(v1.Id, (await a.Get($"/sites/{siteId}")).Body!["activeVersionId"]!.GetValue<string>());
            var served = await a.Fetch("/demo");
            Assert.Equal(200, served.Status);
            Assert.Contains("<h1>", served.Text);
            Assert.Equal("first " + Emoji, (await a.Get($"/versions/{v1.Id}")).Body!["note"]!.GetValue<string>());

            Assert.Equal(201, (await a.Post($"/sites/{siteId}/redirects", new { fromPath = "/a", toPath = "/b" })).Status);
            var form = await a.Form(siteId);
            var formId = SiteApi.Id(form);
            for (var i = 0; i < 3; i++) Assert.True((await a.PostFormJson(formId, new() { ["a"] = $"v{i}{Emoji}" })).Status < 400);
            var subs = await a.Get($"/forms/{formId}/submissions?page=1&size=2");
            Assert.Equal(3, subs.Body!["total"]!.GetValue<int>());
            Assert.Equal(2, subs.Items.Count);
            var all = await a.Get($"/forms/{formId}/submissions?page=1&size=10");
            Assert.Contains(all.Items, s => s!["data"]!["a"]!.GetValue<string>().EndsWith(Emoji));
        }
        finally { await cleanup(); }
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task Free_text_limits_take_their_full_length_through_the_HTTP_path_in_astral_and_multi_byte_text(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        SiteRealDb.Require(e);
        var (host, a, cleanup) = await StartHttpAsync(e);
        try
        {
            var n = 0;
            foreach (var ch in new[] { Emoji, Kanji, Accent })
            {
                string R(int count) => Rep(ch, count);
                var site = await a.Site(new JsonObject { ["name"] = R(200), ["pathPrefix"] = $"/s{++n}", ["title"] = R(200), ["description"] = R(500) }.ToJsonString());
                var siteId = SiteApi.Id(site);
                var back = (await a.Get($"/sites/{siteId}")).Body!;
                Assert.Equal([R(200), R(200), R(500)], [back["name"]!.GetValue<string>(), back["title"]!.GetValue<string>(), back["description"]!.GetValue<string>()]);
                var put = await a.Put($"/sites/{siteId}", new { name = R(200), baseUrl = "https://example.com/" + Rep("a", 480) });
                Assert.Equal(200, put.Status);

                var page = await a.Page(siteId, new JsonObject
                {
                    ["title"] = R(200),
                    ["seo"] = new JsonObject { ["title"] = R(200), ["description"] = R(500), ["canonicalUrl"] = "https://example.com/" + Rep("b", 680) },
                }.ToJsonString());
                var pageBack = (await a.Get($"/pages/{SiteApi.Id(page)}")).Body!;
                Assert.Equal([R(200), R(200), R(500)], [pageBack["title"]!.GetValue<string>(), pageBack["seo"]!["title"]!.GetValue<string>(), pageBack["seo"]!["description"]!.GetValue<string>()]);

                Assert.Equal(201, (await a.Post($"/sites/{siteId}/menus", new { name = R(100), items = Array.Empty<object>() })).Status);
                var form = await a.Post($"/sites/{siteId}/forms", new
                {
                    name = R(100), fields = new[] { new { name = "a", label = "A", type = "text" } }, submitLabel = R(60), successMessage = R(500), errorMessage = R(500), consentLabel = R(300),
                });
                Assert.Equal(201, form.Status);
                Assert.Equal([R(100), R(60), R(500), R(300)], [form["name"].GetValue<string>(), form["submitLabel"].GetValue<string>(), form["successMessage"].GetValue<string>(), form["consentLabel"].GetValue<string>()]);
                Assert.Equal(201, (await a.Post($"/sites/{siteId}/redirects", new { fromPath = "/" + Rep("c", 399), toPath = "https://example.com/" + R(680) })).Status);
                var home = page["id"]!.GetValue<string>();
                var version = await PublishAsync(a, siteId, [site["homePageId"]!.GetValue<string>()], R(500));
                Assert.Equal((201, R(500)), (version.Status, version["note"].GetValue<string>()));
                var media = await a.Upload(siteId, SiteTestHost.Png, "a.png", new() { ["alt"] = R(500) }, contentType: "image/png");
                Assert.Equal((201, R(500)), (media.Status, media["alt"].GetValue<string>()));
                _ = home;
            }
        }
        finally { await cleanup(); }
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task Path_prefixes_are_lower_case_and_redirect_sources_differing_in_case_coexist_through_the_HTTP_path(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        SiteRealDb.Require(e);
        var (host, a, cleanup) = await StartHttpAsync(e);
        try
        {
            var lower = await a.Site(new JsonObject { ["name"] = "a", ["pathPrefix"] = "/blog" }.ToJsonString());
            var id = SiteApi.Id(lower);
            Assert.Equal(400, (await a.Post("/sites", new { name = "b", pathPrefix = "/Blog" })).Status);
            Assert.Equal(201, (await a.Post($"/sites/{id}/redirects", new { fromPath = "/Old", toPath = "/x" })).Status);
            Assert.Equal(201, (await a.Post($"/sites/{id}/redirects", new { fromPath = "/old", toPath = "/y" })).Status);
            Assert.Equal(409, (await a.Post($"/sites/{id}/redirects", new { fromPath = "/old", toPath = "/z" })).Status);
            Assert.Equal(201, (await a.Post($"/sites/{id}/redirects", new { fromPath = "/OLD", toPath = "/z" })).Status);
            Assert.Equal(409, (await a.Post("/sites", new { name = "c", pathPrefix = "/blog" })).Status);
        }
        finally { await cleanup(); }
    }
}

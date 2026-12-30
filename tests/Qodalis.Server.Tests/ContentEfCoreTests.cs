using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Content;
using Qodalis.Server.Plugin.Content.EfCore;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>A host's own context (RateBell's): the content entities mapped into it, its migrations create the tables.</summary>
public sealed class ContentHostDbContext(DbContextOptions<ContentHostDbContext> options) : DbContext(options)
{
    public DbSet<MigrationNote> Notes => Set<MigrationNote>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyQdContent();
}

/// <summary>The EF Core store: the tables of the spec, a host's context, the databases plugin's <c>qd-content</c> source.</summary>
public sealed class ContentEfCoreTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-content-ef-{Guid.NewGuid():N}.db");

    private string ConnectionString => $"Data Source={_file}";

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
        return Task.CompletedTask;
    }

    private List<string> Tables()
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    private List<string> Columns(string table)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT name FROM pragma_table_info('{table}') ORDER BY cid";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    private static readonly string[] SpecTables =
    [
        "QdContentArticleCategories", "QdContentArticles", "QdContentCategories", "QdContentComments", "QdContentReports", "QdContentRevisions",
        "QdContentSettings", "QdContentSlugs", "QdContentSources", "QdContentTags", "QdContentTerms",
    ];

    [Fact]
    public async Task TheStoreCreatesTheTablesOfTheSpec_OnFirstUse()
    {
        await using var h = await ContentTestHost.StartAsync(sqlite: true);
        await h.CreateAsync(new { title = "First" });
        // the host's file is the test's own: look at the one the host made through the store's context
        var store = Assert.IsType<EfCoreContentStore<ContentDbContext>>(h.Store);
        Assert.NotNull(store);
        await using var db = await h.Host.Services.GetRequiredService<IDbContextFactory<ContentDbContext>>().CreateDbContextAsync();
        var tables = db.Model.GetEntityTypes().Select(e => e.GetTableName()).Order().ToList();
        Assert.Equal(SpecTables, tables);
        Assert.Equal(
            new[] { "Id", "Kind", "Slug", "Title", "Excerpt", "Body", "SourceUrl", "SourceId", "CoverUrl", "Language", "Authors", "Status", "PublishAt", "PublishedAt", "CreatedAt",
                "UpdatedAt", "CreatedBy", "UpdatedBy", "MetaTitle", "MetaDescription", "CanonicalUrl", "OgImageUrl", "CommentsMode", "CommentCount", "Revision" }.Order(StringComparer.Ordinal),
            db.Model.FindEntityType(typeof(ContentArticleEntity))!.GetProperties().Select(p => p.GetColumnName()).Order(StringComparer.Ordinal));
        Assert.Equal(
            new[] { "Id", "ArticleId", "ParentId", "AuthorUserId", "AuthorName", "AuthorEmail", "Body", "Status", "CreatedAt", "EditedAt", "Ip", "ReportCount" }.Order(StringComparer.Ordinal),
            db.Model.FindEntityType(typeof(ContentCommentEntity))!.GetProperties().Select(p => p.GetColumnName()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task EnsureColumns_AddsTheSourceColumns_ATableOfAnEarlierVersionLacks()
    {
        await using var h = await ContentTestHost.StartAsync(sqlite: true);
        await h.PostAsync($"{Admin}/sources", new { id = "s", name = "S", feedUrl = RssUrl, shortName = "S1", excludeUrlPatterns = new[] { "/x/" } });
        await using var db = await h.Host.Services.GetRequiredService<IDbContextFactory<ContentDbContext>>().CreateDbContextAsync();
        var columns = EfCoreContentStore<ContentDbContext>.SourceColumns;
        // an earlier version's table has none of them
        foreach (var column in columns) await db.Database.ExecuteSqlRawAsync($"ALTER TABLE QdContentSources DROP COLUMN {column}");
        Assert.DoesNotContain("GroupKey", await SourceColumnsAsync(db));

        var added = await Qodalis.Server.Plugin.Databases.EfCore.QdEfStoreSchema.EnsureColumnsAsync(db, "QdContentSources", columns);
        Assert.Equal(columns.Order(), added.Order());
        Assert.All(columns, c => Assert.Contains(c, SourceColumnsAsync(db).Result));
        // again: nothing to add
        Assert.Empty(await Qodalis.Server.Plugin.Databases.EfCore.QdEfStoreSchema.EnsureColumnsAsync(db, "QdContentSources", columns));
        // and the store reads the old row with the defaults
        var source = await h.Store.GetSourceAsync("s");
        Assert.Empty(source!.ExcludeUrlPatterns);
        Assert.Null(source.ShortName);
    }

    private static async Task<List<string>> SourceColumnsAsync(DbContext db) =>
        await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('QdContentSources')").ToListAsync();

    private async Task<IHost> StartHostContextAsync(bool migrate = true)
    {
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                // the host's context, scoped as AddDbContext does; its migrations (here EnsureCreated) create the tables
                services.AddDbContext<ContentHostDbContext>(o => o.UseSqlite(ConnectionString));
                services.AddControllers().AddQd(qd => qd.AddContent().AddContentEfCore<ContentHostDbContext>());
            });
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        if (migrate)
        {
            using var scope = host.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ContentHostDbContext>().Database.EnsureCreatedAsync();
        }
        return host;
    }

    [Fact]
    public async Task AHostsOwnContext_HoldsTheTables_UnderTheNamesOfTheSpec()
    {
        using var host = await StartHostContextAsync();
        Assert.Equal(new[] { "Notes" }.Concat(SpecTables).Order(StringComparer.Ordinal).ToList(), Tables());
        Assert.Equal(["ArticleId", "Taxonomy", "Value"], Columns("QdContentTerms").Order(StringComparer.Ordinal));
        Assert.Equal(["Key", "Value"], Columns("QdContentSettings").Order(StringComparer.Ordinal));
        Assert.Equal(["CommentId", "CreatedAt", "Id", "Reason", "ReporterKey", "ReporterUserId"], Columns("QdContentReports").Order(StringComparer.Ordinal));

        var client = host.GetTestClient();
        var created = await client.PostAsync($"{Admin}/articles", new StringContent("""{"title":"In the host","status":"published","tags":["x"],"terms":{"c":["EUR"]}}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var list = await client.GetStringAsync($"{Public}/articles?tag=x&taxonomy.c=EUR");
        Assert.Contains("In the host", list);

        // what the store wrote is in the host's tables, with the old slug and the revision
        using var scope = host.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ContentHostDbContext>();
        Assert.Equal(1, await context.Set<ContentArticleEntity>().CountAsync());
        Assert.Equal(1, await context.Set<ContentRevisionEntity>().CountAsync());
        Assert.Equal(1, await context.Set<ContentTermEntity>().CountAsync());
    }

    [Fact]
    public async Task TheHostsContextIsNotCreatedBehindItsBack()
    {
        using var host = await StartHostContextAsync(migrate: false);
        // the store does not create tables in the host's database (its migrations do): the first call fails
        var client = host.GetTestClient();
        // the unexpected error under /api is the generic 500 (the detail is only logged)
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, (await client.GetAsync($"{Admin}/stats")).StatusCode);
        Assert.Empty(Tables());
    }

    [Fact]
    public async Task TheDatabasesPlugin_CreatesTheTablesAsSourceQdContent()
    {
        await using var h = await UsersTestHost.StartAsync(configureQd: qd =>
        {
            qd.AddContent();
            qd.AddContentEfCore(o => o.UseSqlite(ConnectionString), o => o.EnsureCreated = false);
            qd.AddDatabases(m => m.AddContentSchema("cli", db => db.ApplyMigrationsOnStartup()));
        });
        var databases = h.Host.Services.GetRequiredService<QdDatabases>();
        var status = await databases.Require("cli").StatusAsync();
        Assert.Equal(["qd-content:1 applied", "qd-content:2 applied"], status.Select(s => $"{s.Source}:{s.Id} {s.Status}"));
        Assert.Equal(SpecTables, Tables().Where(t => t.StartsWith("QdContent", StringComparison.Ordinal)).ToList());

        // and the store works on them without creating anything itself
        var content = h.Host.Services.GetRequiredService<ContentService>();
        var article = await content.CreateArticleAsync(new ContentArticleInput { Title = "Migrated", Present = { "title" } }, ContentActor.System());
        Assert.Equal("migrated", article.Slug);
        Assert.Equal("migrated", (await h.Host.Services.GetRequiredService<IContentStore>().GetArticleBySlugAsync("migrated"))!.Slug);
    }

    [Fact]
    public async Task TablePrefixAndSchemaOptions_NameTheTables()
    {
        await using var h = await UsersTestHost.StartAsync(configureQd: qd =>
        {
            qd.AddContent();
            qd.AddContentEfCore(o => o.UseSqlite(ConnectionString), o => o.TablePrefix = "Blog");
        });
        var content = h.Host.Services.GetRequiredService<ContentService>();
        await content.CreateArticleAsync(new ContentArticleInput { Title = "Prefixed", Present = { "title" } }, ContentActor.System());
        Assert.Contains("BlogContentArticles", Tables());
        Assert.DoesNotContain("QdContentArticles", Tables());
    }

    [Fact]
    public async Task TheStore_DoesNotLoseWhatItWrote_AcrossInstances_AndKeepsTheUniqueSourceUrl()
    {
        await using var h = await UsersTestHost.StartAsync(configureQd: qd =>
        {
            qd.AddContent();
            qd.AddContentEfCore(o => o.UseSqlite(ConnectionString));
        });
        var content = h.Host.Services.GetRequiredService<ContentService>();
        var article = await content.CreateArticleAsync(new ContentArticleInput { Kind = "link", Title = "Linked", SourceUrl = "https://x.example/a", Present = { "kind", "title", "sourceUrl" } }, ContentActor.System());
        // two links, no source URL: several NULLs are fine; the same URL twice is refused by the database too
        await content.CreateArticleAsync(new ContentArticleInput { Title = "One", Present = { "title" } }, ContentActor.System());
        await content.CreateArticleAsync(new ContentArticleInput { Title = "Two", Present = { "title" } }, ContentActor.System());
        var store = h.Host.Services.GetRequiredService<IContentStore>();
        var duplicate = new ContentArticle { Id = "dup", Slug = "dup", Title = "Dup", Kind = "link", SourceUrl = "https://x.example/a", Status = "draft", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        // the database refuses it, and the store reports the race as the 409 it stands for
        var conflict = await Assert.ThrowsAsync<ContentException>(() => store.SaveArticleAsync(duplicate, [], null, 5));
        Assert.Equal((409, "sourceUrl"), (conflict.Status, conflict.Field));
        Assert.Equal(article.Id, (await store.GetArticleBySourceUrlAsync("https://x.example/a"))!.Id);
    }
}

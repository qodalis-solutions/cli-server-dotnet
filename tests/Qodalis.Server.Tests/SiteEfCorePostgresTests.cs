using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Site.EfCore;

namespace Qodalis.Server.Tests;

/// <summary>
/// The EF Core site store on a real PostgreSQL (run when <c>QD_TEST_POSTGRES</c> is set; SQLite ignores column lengths, PostgreSQL refuses a value that is too long): every column takes the
/// longest value the service writes into it, and a publish commits (its ETag is 34 characters), saves of the publish state leave it alone.
/// </summary>
public sealed class SiteEfCorePostgresTests : IAsyncLifetime
{
    private string _connection = "";
    private Func<Task>? _drop;
    private ServiceProvider _services = null!;
    private ISiteStore _store = null!;

    public async Task InitializeAsync()
    {
        if (PostgresTestSupport.Configured == null) return;
        (_connection, _drop) = await PostgresTestSupport.NewDatabaseAsync();
        _services = new ServiceCollection().AddDbContextFactory<SiteDbContext>(o => o.UseNpgsql(_connection)).BuildServiceProvider();
        _store = new EfCoreSiteStore<SiteDbContext>(_services);
    }

    public async Task DisposeAsync()
    {
        if (_services != null) await _services.DisposeAsync();
        if (_drop != null) await _drop();
    }

    private static string Long(int n, char c = 'a') => new(c, n);

    private const string Now = "2026-12-14T10:00:00.000Z";

    [SkippableFact]
    public async Task A_publish_with_the_longest_values_every_column_takes_commits_on_PostgreSQL()
    {
        PostgresTestSupport.RequireServer();
        var site = new SiteRecord
        {
            Id = "01ARZ3NDEKTSV4RRFFQ69G5FA1", Name = Long(200), PathPrefix = "/" + Long(199), BaseUrl = "https://" + Long(492), Language = Long(35), Title = Long(200), Description = Long(500),
            HomePageId = "01ARZ3NDEKTSV4RRFFQ69G5FA2", CreatedAt = Now, UpdatedAt = Now,
        };
        await _store.SaveSiteAsync(site, true);
        var page = new PageRecord
        {
            Id = "01ARZ3NDEKTSV4RRFFQ69G5FA2", SiteId = site.Id, Slug = "", Title = Long(200), SeoTitle = Long(200), SeoDescription = Long(500), SeoCanonicalUrl = "https://" + Long(692),
            ItemCollection = Long(100), CreatedBy = Long(200), UpdatedBy = Long(200), CreatedAt = Now, UpdatedAt = Now, Document = new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray() },
        };
        await _store.SavePageAsync(page, true, new RevisionRecord(page.Id, 1, page.Snapshot(), Now, Long(200)), 5);
        var version = new VersionRecord { Id = "01ARZ3NDEKTSV4RRFFQ69G5FA3", SiteId = site.Id, Number = 1, CreatedAt = Now, CreatedBy = Long(200), EngineVersion = Long(32), Routes = [new SiteRoute(page.Id, "/")], FileCount = 1, Note = Long(500) };
        var etag = "\"" + Long(32, 'f') + "\"";
        await _store.CommitPublishAsync(new PublishCommit
        {
            SiteId = site.Id, Version = version, KeepVersions = 5,
            Files = [new VersionFileRecord("/" + Long(399), "text/html; charset=utf-8", 200, "<p>x</p>", etag)],
            Publish = [new PublishPageChange(page.Id, 1, Now)],
            RedirectsToSave = [new RedirectRecord("01ARZ3NDEKTSV4RRFFQ69G5FA4", site.Id, "/" + Long(399), "/" + Long(699), false, Now)],
        });
        var stored = await _store.GetVersionFileAsync(version.Id, "/" + Long(399));
        Assert.Equal(etag, stored!.Etag);
        Assert.Equal(version.Id, (await _store.GetSiteAsync(site.Id))!.ActiveVersionId);
        Assert.Equal("published", (await _store.GetPageAsync(page.Id))!.Status);
        // a form, a menu, a submission, an upload and a data set with the longest values
        await _store.SaveMenuAsync(new MenuRecord("01ARZ3NDEKTSV4RRFFQ69G5FB1", site.Id, Long(100), new JsonArray(), Now), true);
        await _store.SaveFormAsync(new FormRecord { Id = "01ARZ3NDEKTSV4RRFFQ69G5FB2", SiteId = site.Id, Name = Long(100), SubmitLabel = Long(60), SuccessMessage = Long(500), ErrorMessage = Long(500), ConsentLabel = Long(300), UpdatedAt = Now }, true);
        await _store.SaveSubmissionAsync(new SubmissionRecord { Id = "01ARZ3NDEKTSV4RRFFQ69G5FB3", FormId = "01ARZ3NDEKTSV4RRFFQ69G5FB2", SiteId = site.Id, CreatedAt = Now, PagePath = "/" + Long(399), IpHash = Long(32), Status = "approved" });
        await _store.SaveMediaAsync(new MediaRecord { Id = "01ARZ3NDEKTSV4RRFFQ69G5FB4", SiteId = site.Id, FileName = Long(100), ContentType = "image/svg+xml", Alt = Long(500), CreatedAt = Now, CreatedBy = Long(200) }, true);
        await _store.SaveDatasetAsync(new DatasetRecord { Id = Long(32), Name = Long(100), Source = Long(100), Query = "select 1", KeyField = Long(64), CreatedAt = Now, UpdatedAt = Now }, true);
    }

    [SkippableFact]
    public async Task A_save_never_writes_the_publish_state_on_PostgreSQL()
    {
        PostgresTestSupport.RequireServer();
        var site = new SiteRecord { Id = "01ARZ3NDEKTSV4RRFFQ69G5FC1", Name = "S", PathPrefix = "/s", HomePageId = "01ARZ3NDEKTSV4RRFFQ69G5FC2", CreatedAt = Now, UpdatedAt = Now };
        await _store.SaveSiteAsync(site, true);
        var page = new PageRecord { Id = "01ARZ3NDEKTSV4RRFFQ69G5FC2", SiteId = site.Id, Title = "P", CreatedAt = Now, UpdatedAt = Now };
        await _store.SavePageAsync(page, true, new RevisionRecord(page.Id, 1, page.Snapshot(), Now, null), 5);
        var version = new VersionRecord { Id = "01ARZ3NDEKTSV4RRFFQ69G5FC3", SiteId = site.Id, Number = 1, CreatedAt = Now, Routes = [new SiteRoute(page.Id, "/")], FileCount = 1 };
        await _store.CommitPublishAsync(new PublishCommit
        {
            SiteId = site.Id, Version = version, Files = [new VersionFileRecord("/", "text/html; charset=utf-8", 200, "x", "\"e\"")], Publish = [new PublishPageChange(page.Id, 1, Now)],
        });
        // the stale copies: a site without an active version, a draft page
        await _store.SaveSiteAsync(site with { Title = "Renamed", Revision = 2 }, false, 1);
        await _store.SavePageAsync(page with { Title = "Edited", Revision = 2 }, false, new RevisionRecord(page.Id, 2, page.Snapshot(), Now, null), 1, 1);
        var siteNow = (await _store.GetSiteAsync(site.Id))!;
        var pageNow = (await _store.GetPageAsync(page.Id))!;
        Assert.Equal(("Renamed", version.Id), (siteNow.Title, siteNow.ActiveVersionId));
        Assert.Equal(("Edited", "published", 1), (pageNow.Title, pageNow.Status, pageNow.PublishedRevision));
        // keepRevisions 1 would drop revision 1: the stored published revision keeps it
        Assert.NotNull(await _store.GetRevisionAsync(page.Id, 1));
    }
}

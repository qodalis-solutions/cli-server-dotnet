using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Site.EfCore;

namespace Qodalis.Server.Tests;

/// <summary>The EF Core site store on SQLite: the contract of <see cref="ISiteStore"/> (the Node plugin's <c>SqlSiteStore</c>), independent of the service.</summary>
public sealed class SiteEfCoreStoreTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-site-ef-{Guid.NewGuid():N}.db");
    private ServiceProvider _services = null!;
    private ISiteStore _store = null!;

    private string ConnectionString => $"Data Source={_file}";

    public Task InitializeAsync()
    {
        _services = new ServiceCollection().AddDbContextFactory<SiteDbContext>(o => o.UseSqlite(ConnectionString)).BuildServiceProvider();
        _store = new EfCoreSiteStore<SiteDbContext>(_services);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _services.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    // ---- builders

    private static string At(int minutes) => SiteIds.Iso(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero).AddMinutes(minutes));

    private static SiteRecord NewSite(string id = "S1", int minute = 0, string prefix = "/s1") => new()
    {
        Id = id, Name = "Site " + id, PathPrefix = prefix, Hosts = ["a.example.com", "b.example.com"], BaseUrl = "https://example.com", Title = "T", Description = "D",
        FooterText = "foot", Theme = new JsonObject { ["accent"] = "#fff" }, HomePageId = "P0", CreatedAt = At(minute), UpdatedAt = At(minute),
    };

    private static PageRecord NewPage(string id, string siteId = "S1", string parent = "", string slug = "", int position = 0, int revision = 1) => new()
    {
        Id = id, SiteId = siteId, ParentId = parent, Slug = slug, Title = "Page " + id, Position = position, Revision = revision, CreatedAt = At(0), UpdatedAt = At(0),
        Document = new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray(new JsonObject { ["type"] = "text" }) }, SeoTitle = "seo", SeoNoindex = true, CreatedBy = "ann",
    };

    private static RevisionRecord NewRevision(PageRecord p) => new(p.Id, p.Revision, p.Snapshot(), At(p.Revision), "ann");

    private static VersionRecord NewVersion(string id, int number, string siteId = "S1") => new()
    {
        Id = id, SiteId = siteId, Number = number, CreatedAt = At(number), CreatedBy = "ann", EngineVersion = "1.0.0", Routes = [new SiteRoute("P0", "/")], FileCount = 2, Note = "n" + number,
    };

    private static IReadOnlyList<VersionFileRecord> Files(string tag) =>
        [new VersionFileRecord("/index.html", "text/html; charset=utf-8", 200, "<p>" + tag + "</p>", "e1"), new VersionFileRecord("/a.js", "application/javascript; charset=utf-8", 200, "x=1", "e2")];

    // ---- a database of an earlier version, used without the databases plugin

    [Fact]
    public async Task TheFirstUseAddsTheColumnsAndIndexesALaterVersionAdded_ToTablesOfAnEarlierOne()
    {
        // the store makes the tables; then the tables are put back as a version before the theme columns, the site revision and media on Files had them
        await _store.GetSiteAsync("none");
        await using (var connection = new SqliteConnection(ConnectionString))
        {
            await connection.OpenAsync();
            foreach (var sql in new[]
            {
                "DROP INDEX IF EXISTS IX_QdSiteSites_ThemeId", "DROP TABLE QdSiteActionCounters", "DROP TABLE QdSiteActionPresses", "ALTER TABLE QdSiteSites DROP COLUMN Actions", "DROP TABLE QdSiteThemeFiles", "DROP TABLE QdSiteThemes",
                "ALTER TABLE QdSiteSites DROP COLUMN ThemeId", "ALTER TABLE QdSiteSites DROP COLUMN ThemeVersion", "ALTER TABLE QdSiteSites DROP COLUMN ThemeScheme", "ALTER TABLE QdSiteSites DROP COLUMN Maintenance", "ALTER TABLE QdSiteSites DROP COLUMN Texts",
                "ALTER TABLE QdSiteVersions DROP COLUMN ThemeId", "ALTER TABLE QdSiteVersions DROP COLUMN ThemeVersion", "ALTER TABLE QdSiteVersions DROP COLUMN SiteRevision",
                "ALTER TABLE QdSiteSites DROP COLUMN SourceRevision", "ALTER TABLE QdSiteVersions DROP COLUMN SourceRevision", "ALTER TABLE QdSiteSites DROP COLUMN IsolateHost",
                "ALTER TABLE QdSiteVersionFiles DROP COLUMN Encoding", "ALTER TABLE QdSiteForms DROP COLUMN Moderation", "ALTER TABLE QdSiteMedia DROP COLUMN Decorative",
            })
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
            }
        }
        var fresh = new EfCoreSiteStore<SiteDbContext>(_services);
        await fresh.SaveSiteAsync(NewSite("S1") with { ThemeId = "harbor", ThemeVersion = "1.0.0", ThemeScheme = "pine" }, true);
        Assert.Equal("harbor", (await fresh.GetSiteAsync("S1"))!.ThemeId);
        // the columns of step 7 (maintenance and texts) are back, empty on a row of before
        Assert.Null((await fresh.GetSiteAsync("S1"))!.Maintenance);
        Assert.Empty((await fresh.GetSiteAsync("S1"))!.Texts);
        Assert.Empty((await fresh.ListThemesAsync(null, 0, 10)).Items);
        // the source revision columns are back too: a new site starts at 0 and a feed raises it
        Assert.Equal(0, (await fresh.GetSiteAsync("S1"))!.SourceRevision);
        await fresh.SaveSiteAsync((await fresh.GetSiteAsync("S1"))! with { Title = "Other" }, false);
        Assert.Equal(1, (await fresh.GetSiteAsync("S1"))!.SourceRevision);
        await fresh.SaveFormAsync(new FormRecord { Id = "F1", SiteId = "S1", Name = "Contact", Moderation = false, UpdatedAt = At(0) }, true);
        Assert.False((await fresh.GetFormAsync("F1"))!.Moderation);
        // the site-only host column is back, false on a row of before and kept when set
        Assert.False((await fresh.GetSiteAsync("S1"))!.IsolateHost);
        await fresh.SaveSiteAsync((await fresh.GetSiteAsync("S1"))! with { Hosts = ["a.example"], IsolateHost = true }, false);
        Assert.True((await fresh.GetSiteAsync("S1"))!.IsolateHost);
    }

    // ---- units of work

    [Fact]
    public async Task AUnitIsOneTransaction_ItSeesItsOwnWrites_AFailureRollsEverythingBack()
    {
        Assert.True(_store.IsTransactional);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.InTransactionAsync(async () =>
        {
            await _store.SaveSiteAsync(NewSite("S1"), true);
            Assert.NotNull(await _store.GetSiteAsync("S1"));
            await _store.SavePageAsync(NewPage("P1"), true, NewRevision(NewPage("P1")), 10);
            throw new InvalidOperationException("boom");
        }));
        Assert.Null(await _store.GetSiteAsync("S1"));
        Assert.Null(await _store.GetPageAsync("P1"));
        await _store.InTransactionAsync(async () =>
        {
            await _store.SaveSiteAsync(NewSite("S2", 2, "/s2"), true);
            await _store.InTransactionAsync(() => _store.SaveSiteAsync(NewSite("S3", 3, "/s3"), true));
        });
        Assert.NotNull(await _store.GetSiteAsync("S2"));
        Assert.NotNull(await _store.GetSiteAsync("S3"));
    }

    [Fact]
    public async Task AWriteThatFailsInAUnitIsRolledBackToItsSavepoint_TheUnitGoesOnAndCommits()
    {
        await _store.InTransactionAsync(async () =>
        {
            await _store.SaveSiteAsync(NewSite("S1"), true);
            await Assert.ThrowsAsync<SiteStoreConflictException>(() => _store.SaveSiteAsync(NewSite("S1"), true));
            await _store.SaveSiteAsync(NewSite("S2", 2, "/s2"), true);
        });
        Assert.NotNull(await _store.GetSiteAsync("S1"));
        Assert.NotNull(await _store.GetSiteAsync("S2"));
    }

    // ---- sites

    [Fact]
    public async Task Sites_RoundTrip_AndListInCreationOrder()
    {
        await _store.SaveSiteAsync(NewSite("S2", 5, "/s2"), true);
        await _store.SaveSiteAsync(NewSite("S1", 1), true);
        var site = await _store.GetSiteAsync("S1");
        Assert.NotNull(site);
        Assert.Equal(["a.example.com", "b.example.com"], site!.Hosts);
        Assert.Equal("#fff", site.Theme["accent"]!.GetValue<string>());
        Assert.Equal(At(1), site.CreatedAt);
        Assert.True(site.Indexable);
        Assert.Null(site.ActiveVersionId);
        Assert.Equal(["S1", "S2"], (await _store.ListSitesAsync()).Select(s => s.Id));
        Assert.Equal(2, await _store.CountSitesAsync());
        Assert.Null(await _store.GetSiteAsync("nope"));
    }

    [Fact]
    public async Task SaveSite_WithExpectedRevision_UpdatesOnlyWhenItMatches()
    {
        await _store.SaveSiteAsync(NewSite(), true);
        await _store.SaveSiteAsync(NewSite() with { Title = "changed", Revision = 2 }, false, expectedRevision: 1);
        Assert.Equal("changed", (await _store.GetSiteAsync("S1"))!.Title);
        await Assert.ThrowsAsync<SiteRevisionConflictException>(() => _store.SaveSiteAsync(NewSite() with { Title = "stale", Revision = 2 }, false, expectedRevision: 1));
        await Assert.ThrowsAsync<SiteRevisionConflictException>(() => _store.SaveSiteAsync(NewSite("ghost") with { Revision = 2 }, false, expectedRevision: 1));
        // without an expected revision the update is unconditional, and a missing row is not an error
        await _store.SaveSiteAsync(NewSite() with { Title = "forced", Revision = 3 }, false);
        await _store.SaveSiteAsync(NewSite("ghost"), false);
        var site = (await _store.GetSiteAsync("S1"))!;
        Assert.Equal(("forced", 3), (site.Title, site.Revision));
        Assert.Null(await _store.GetSiteAsync("ghost"));
    }

    [Fact]
    public async Task RoutingTable_ListsTheSitesWithAnActiveVersion()
    {
        await _store.SaveSiteAsync(NewSite("S1"), true);
        await _store.SaveSiteAsync(NewSite("S2", 1, "/s2"), true);
        Assert.Empty(await _store.RoutingTableAsync());
        await _store.SetActiveVersionAsync("S2", "V9", At(7));
        var table = await _store.RoutingTableAsync();
        var entry = Assert.Single(table);
        Assert.Equal(("S2", "/s2", "V9"), (entry.SiteId, entry.PathPrefix, entry.ActiveVersionId));
        Assert.Equal(["a.example.com", "b.example.com"], entry.Hosts);
        var site = (await _store.GetSiteAsync("S2"))!;
        Assert.Equal((At(7), "V9"), (site.UpdatedAt, site.ActiveVersionId));
        await _store.SetActiveVersionAsync("S2", null, At(8));
        Assert.Empty(await _store.RoutingTableAsync());
    }

    // ---- pages and revisions

    [Fact]
    public async Task Pages_RoundTrip_AreOrderedByParentPositionSlug_AndCounted()
    {
        await _store.SaveSiteAsync(NewSite(), true);
        await _store.SavePageAsync(NewPage("P0"), true, null, 50);
        await _store.SavePageAsync(NewPage("P2", slug: "b", position: 1), true, null, 50);
        await _store.SavePageAsync(NewPage("P1", slug: "a", position: 1), true, null, 50);
        await _store.SavePageAsync(NewPage("P3", slug: "c", position: 0), true, null, 50);
        await _store.SavePageAsync(NewPage("Q1", siteId: "S2", slug: "a"), true, null, 50);
        Assert.Equal(["P0", "P3", "P1", "P2"], (await _store.ListPagesAsync("S1")).Select(p => p.Id));
        Assert.Equal(4, await _store.CountPagesAsync("S1"));
        Assert.Equal(5, await _store.CountPagesAsync());
        var page = (await _store.GetPageAsync("P1"))!;
        Assert.Equal(("a", true, "seo", "ann"), (page.Slug, page.SeoNoindex, page.SeoTitle, page.CreatedBy));
        Assert.Equal("text", page.Document["blocks"]![0]!["type"]!.GetValue<string>());
        Assert.Null(page.PublishedRevision);
        Assert.Equal("draft", page.State());
    }

    [Fact]
    public async Task Page_WithTheSameSiteParentAndSlug_IsAConflict()
    {
        await _store.SavePageAsync(NewPage("P1", slug: "about"), true, null, 50);
        await Assert.ThrowsAsync<SiteStoreConflictException>(() => _store.SavePageAsync(NewPage("P2", slug: "about"), true, null, 50));
        // the same slug under another parent or in another site is fine
        await _store.SavePageAsync(NewPage("P3", parent: "P1", slug: "about"), true, null, 50);
        await _store.SavePageAsync(NewPage("P4", siteId: "S2", slug: "about"), true, null, 50);
        // a slug is case-sensitive
        await _store.SavePageAsync(NewPage("P5", slug: "About"), true, null, 50);
        Assert.Null(await _store.GetPageAsync("P2"));
        Assert.Equal(4, await _store.CountPagesAsync());
    }

    [Fact]
    public async Task SavePage_WithExpectedRevision_ConflictsWhenStale_AndLeavesTheRevisionOut()
    {
        var p = NewPage("P1", slug: "a");
        await _store.SavePageAsync(p, true, NewRevision(p), 50);
        var next = p with { Title = "second", Revision = 2 };
        await _store.SavePageAsync(next, false, NewRevision(next), 50, expectedRevision: 1);
        var stale = p with { Title = "stale", Revision = 2 };
        await Assert.ThrowsAsync<SiteRevisionConflictException>(() => _store.SavePageAsync(stale, false, NewRevision(stale) with { Snapshot = stale.Snapshot() }, 50, expectedRevision: 1));
        Assert.Equal("second", (await _store.GetPageAsync("P1"))!.Title);
        var revisions = await _store.ListRevisionsAsync("P1", 0, 10);
        Assert.Equal([2, 1], revisions.Items.Select(r => r.Revision));
        Assert.Equal(2, revisions.Total);
        Assert.Equal("second", (await _store.GetRevisionAsync("P1", 2))!.Snapshot.Title);
    }

    [Fact]
    public async Task Revisions_AreKeptToTheLimit_ButNeverThePublishedOne()
    {
        // a create writes the publish state: revision 1 is the published one (a later save never writes it, and the pruning reads it as stored)
        var page = NewPage("P1", slug: "a") with { Status = "published", PublishedRevision = 1, PublishedAt = At(0) };
        await _store.SavePageAsync(page, true, NewRevision(page), 3);
        for (var rev = 2; rev <= 6; rev++)
        {
            // the saved record does not say what is published: the stored published revision is kept
            page = page with { Revision = rev, PublishedRevision = null, Title = "r" + rev };
            await _store.SavePageAsync(page, false, NewRevision(page), 3);
        }
        var kept = (await _store.ListRevisionsAsync("P1", 0, 100)).Items.Select(r => r.Revision).ToList();
        Assert.Equal([6, 5, 4, 1], kept);
        var snap = (await _store.GetRevisionAsync("P1", 5))!;
        Assert.Equal(("r5", "a", "ann"), (snap.Snapshot.Title, snap.Snapshot.Slug, snap.CreatedBy));
        Assert.True(snap.Snapshot.SeoNoindex);
        Assert.Equal("seo", snap.Snapshot.SeoTitle);
        Assert.Equal("text", snap.Snapshot.Document["blocks"]![0]!["type"]!.GetValue<string>());
        // pagination
        var page2 = await _store.ListRevisionsAsync("P1", 1, 2);
        Assert.Equal([5, 4], page2.Items.Select(r => r.Revision));
        Assert.Equal(4, page2.Total);
        Assert.Null(await _store.GetRevisionAsync("P1", 2));
    }

    [Fact]
    public async Task SavingTheSameRevisionAgain_ReplacesIt()
    {
        var page = NewPage("P1", slug: "a");
        await _store.SavePageAsync(page, true, NewRevision(page), 10);
        var again = page with { Title = "again" };
        await _store.SavePageAsync(again, false, NewRevision(again), 10);
        var revision = Assert.Single((await _store.ListRevisionsAsync("P1", 0, 10)).Items);
        Assert.Equal(1, revision.Revision);
        Assert.Equal("again", (await _store.GetRevisionAsync("P1", 1))!.Snapshot.Title);
    }

    [Fact]
    public async Task MovePages_SetsParentAndPosition_TouchesOnlyTheRequestedOnes_AndIsAtomic()
    {
        await _store.SavePageAsync(NewPage("P0"), true, null, 50);
        await _store.SavePageAsync(NewPage("A", slug: "a"), true, null, 50);
        await _store.SavePageAsync(NewPage("B", slug: "b", position: 1), true, null, 50);
        await _store.SavePageAsync(NewPage("C", parent: "A", slug: "c"), true, null, 50);
        await _store.MovePagesAsync([new PageMove("B", "A", 3, true), new PageMove("A", "", 7, false)], At(9), "bob");
        var b = (await _store.GetPageAsync("B"))!;
        Assert.Equal(("A", 3, At(9), "bob"), (b.ParentId, b.Position, b.UpdatedAt, b.UpdatedBy));
        var a = (await _store.GetPageAsync("A"))!;
        Assert.Equal((7, At(0), (string?)null), (a.Position, a.UpdatedAt, a.UpdatedBy));
        // D is called "b" like B, which is now under A: moving D under A is a slug taken in the new place, a conflict, and nothing moves (not even A)
        await _store.SavePageAsync(NewPage("D", slug: "b", position: 2), true, null, 50);
        await Assert.ThrowsAsync<SiteStoreConflictException>(() => _store.MovePagesAsync([new PageMove("A", "", 9, true), new PageMove("D", "A", 0, true)], At(10), "bob"));
        var after = (await _store.GetPageAsync("A"))!;
        Assert.Equal(7, after.Position);
        Assert.Equal("", (await _store.GetPageAsync("D"))!.ParentId);
    }

    [Fact]
    public async Task DeletePage_RemovesItsRevisions()
    {
        var page = NewPage("P1", slug: "a");
        await _store.SavePageAsync(page, true, NewRevision(page), 10);
        await _store.DeletePageAsync("P1");
        Assert.Null(await _store.GetPageAsync("P1"));
        Assert.Empty((await _store.ListRevisionsAsync("P1", 0, 10)).Items);
    }

    // ---- menus

    [Fact]
    public async Task Menus_AreSavedUpdatedDeletedAndListedByName()
    {
        var items = new JsonArray(new JsonObject { ["label"] = "Home", ["href"] = "/" });
        await _store.SaveMenuAsync(new MenuRecord("M2", "S1", "Footer", items, At(1)), true);
        await _store.SaveMenuAsync(new MenuRecord("M1", "S1", "Header", items, At(1)), true);
        await _store.SaveMenuAsync(new MenuRecord("M3", "S2", "Header", items, At(1)), true);
        Assert.Equal(["M2", "M1"], (await _store.ListMenusAsync("S1")).Select(m => m.Id));
        await _store.SaveMenuAsync(new MenuRecord("M1", "S1", "Top", new JsonArray(), At(2)), false);
        var menu = (await _store.GetMenuAsync("M1"))!;
        Assert.Equal(("Top", At(2)), (menu.Name, menu.UpdatedAt));
        Assert.Empty(menu.Items);
        Assert.Equal("Home", (await _store.GetMenuAsync("M2"))!.Items[0]!["label"]!.GetValue<string>());
        await _store.DeleteMenuAsync("M2");
        Assert.Null(await _store.GetMenuAsync("M2"));
        Assert.Single(await _store.ListMenusAsync("S1"));
    }

    // ---- forms and submissions

    private static FormRecord NewForm(string id, string siteId = "S1", string name = "Contact") => new()
    {
        Id = id, SiteId = siteId, Name = name, Fields = new JsonArray(new JsonObject { ["name"] = "email", ["type"] = "email" }), SubmitLabel = "Go", SuccessMessage = "ok", ErrorMessage = "no",
        ConsentLabel = "I agree", Notify = true, RetentionDays = 30, UpdatedAt = At(0),
    };

    private static SubmissionRecord NewSubmission(string id, string formId, int minute, string status = "new", string ip = "ip1") => new()
    {
        Id = id, FormId = formId, SiteId = "S1", CreatedAt = At(minute), Data = new JsonObject { ["email"] = "a@b.c", ["agree"] = true }, PagePath = "/contact", IpHash = ip, Status = status,
    };

    [Fact]
    public async Task Forms_RoundTrip_AndUpdate()
    {
        await _store.SaveFormAsync(NewForm("F2", name: "Zeta"), true);
        await _store.SaveFormAsync(NewForm("F1", name: "Alpha"), true);
        Assert.Equal(["F1", "F2"], (await _store.ListFormsAsync("S1")).Select(f => f.Id));
        var form = (await _store.GetFormAsync("F1"))!;
        Assert.Equal(("I agree", true, 30), (form.ConsentLabel, form.Notify, form.RetentionDays));
        Assert.Equal("email", form.Fields[0]!["name"]!.GetValue<string>());
        await _store.SaveFormAsync(form with { ConsentLabel = null, Notify = false, Name = "Renamed" }, false);
        var changed = (await _store.GetFormAsync("F1"))!;
        Assert.Equal(("Renamed", null, false), (changed.Name, changed.ConsentLabel, changed.Notify));
    }

    [Fact]
    public async Task Submissions_AreCountedByStatus_ListedNewestFirst_AndFilteredByStatus()
    {
        await _store.SaveFormAsync(NewForm("F1"), true);
        await _store.SaveFormAsync(NewForm("F2", name: "Other"), true);
        await _store.SaveSubmissionAsync(NewSubmission("U1", "F1", 1));
        await _store.SaveSubmissionAsync(NewSubmission("U2", "F1", 2, "read"));
        await _store.SaveSubmissionAsync(NewSubmission("U3", "F1", 3, "spam"));
        await _store.SaveSubmissionAsync(NewSubmission("U4", "F1", 4));
        await _store.SaveSubmissionAsync(NewSubmission("U5", "F2", 5));
        var counts = await _store.SubmissionCountsAsync(["F1", "F2", "F3"]);
        Assert.Equal((4, 2), (counts["F1"].Total, counts["F1"].New));
        Assert.Equal((1, 1), (counts["F2"].Total, counts["F2"].New));
        Assert.Equal((0, 0), (counts["F3"].Total, counts["F3"].New));
        Assert.Equal(3, await _store.NewSubmissionCountAsync());

        var all = await _store.ListSubmissionsAsync("F1", null, 0, 10);
        Assert.Equal(["U4", "U3", "U2", "U1"], all.Items.Select(s => s.Id));
        Assert.Equal(4, all.Total);
        var newOnes = await _store.ListSubmissionsAsync("F1", "new", 0, 10);
        Assert.Equal(["U4", "U1"], newOnes.Items.Select(s => s.Id));
        var paged = await _store.ListSubmissionsAsync("F1", null, 1, 2);
        Assert.Equal(["U3", "U2"], paged.Items.Select(s => s.Id));
        Assert.Equal(4, paged.Total);
        Assert.Equal(["U1", "U2", "U3", "U4"], (await _store.AllSubmissionsAsync("F1")).Select(s => s.Id));

        var one = (await _store.GetSubmissionAsync("U1"))!;
        Assert.True(one.Data["agree"]!.GetValue<bool>());
        Assert.Equal(("/contact", "ip1"), (one.PagePath, one.IpHash));
    }

    [Fact]
    public async Task Submission_StatusCanChange_AndItCanBeDeleted()
    {
        await _store.SaveFormAsync(NewForm("F1"), true);
        await _store.SaveSubmissionAsync(NewSubmission("U1", "F1", 1));
        await _store.SetSubmissionStatusAsync("U1", "read");
        Assert.Equal("read", (await _store.GetSubmissionAsync("U1"))!.Status);
        Assert.Equal(0, await _store.NewSubmissionCountAsync());
        await _store.DeleteSubmissionAsync("U1");
        Assert.Null(await _store.GetSubmissionAsync("U1"));
    }

    [Fact]
    public async Task SubmissionsByIp_AreCountedSinceADate_AndPurgedBeforeOne()
    {
        await _store.SaveFormAsync(NewForm("F1"), true);
        await _store.SaveSubmissionAsync(NewSubmission("U1", "F1", 1, ip: "ipA"));
        await _store.SaveSubmissionAsync(NewSubmission("U2", "F1", 5, "spam", ip: "ipA"));
        await _store.SaveSubmissionAsync(NewSubmission("U3", "F1", 9, ip: "ipB"));
        await _store.SaveSubmissionAsync(NewSubmission("U4", "F1", 9, ip: "ipA"));
        Assert.Equal(3, await _store.CountSubmissionsByIpAsync("F1", "ipA", At(0)));
        Assert.Equal(2, await _store.CountSubmissionsByIpAsync("F1", "ipA", At(5)));
        Assert.Equal(1, await _store.CountSubmissionsByIpAsync("F1", "ipA", At(6)));
        Assert.Equal(0, await _store.CountSubmissionsByIpAsync("F2", "ipA", At(0)));
        Assert.Equal(2, await _store.PurgeSubmissionsAsync("F1", At(9)));
        Assert.Equal(["U3", "U4"], (await _store.AllSubmissionsAsync("F1")).Select(s => s.Id).Order());
        Assert.Equal(0, await _store.PurgeSubmissionsAsync("F1", At(9)));
    }

    [Fact]
    public async Task DeleteForm_RemovesItsSubmissions()
    {
        await _store.SaveFormAsync(NewForm("F1"), true);
        await _store.SaveFormAsync(NewForm("F2", name: "Other"), true);
        await _store.SaveSubmissionAsync(NewSubmission("U1", "F1", 1));
        await _store.SaveSubmissionAsync(NewSubmission("U2", "F2", 1));
        await _store.DeleteFormAsync("F1");
        Assert.Null(await _store.GetFormAsync("F1"));
        Assert.Null(await _store.GetSubmissionAsync("U1"));
        Assert.NotNull(await _store.GetSubmissionAsync("U2"));
    }

    // ---- media

    private static MediaRecord NewMedia(string id, string fileName, int minute, string alt = "", string siteId = "S1") => new()
    {
        Id = id, SiteId = siteId, Path = "/m/" + id + "/" + fileName, Etag = "etag-" + id, FileName = fileName, ContentType = "image/png", Size = 5_000_000_000, Width = 10, Height = 20, Alt = alt, CreatedAt = At(minute), CreatedBy = "ann",
    };

    [Fact]
    public async Task Media_IsListedNewestFirst_FilteredByNameOrAlt_AndPaged()
    {
        await _store.SaveMediaAsync(NewMedia("M1", "Logo.PNG", 1, "company mark"), true);
        await _store.SaveMediaAsync(NewMedia("M2", "photo_100%.jpg", 2, "a Beach"), true);
        await _store.SaveMediaAsync(NewMedia("M3", "hero.jpg", 3, "beach hut"), true);
        await _store.SaveMediaAsync(NewMedia("M4", "other.png", 4, "beach", siteId: "S2"), true);
        var all = await _store.ListMediaAsync("S1", null, 0, 10);
        Assert.Equal(["M3", "M2", "M1"], all.Items.Select(m => m.Id));
        Assert.Equal(3, all.Total);
        Assert.Equal(["M3", "M2"], (await _store.ListMediaAsync("S1", "BEACH", 0, 10)).Items.Select(m => m.Id));
        Assert.Equal(["M1"], (await _store.ListMediaAsync("S1", "logo", 0, 10)).Items.Select(m => m.Id));
        // % and _ are literals
        Assert.Equal(["M2"], (await _store.ListMediaAsync("S1", "0%", 0, 10)).Items.Select(m => m.Id));
        Assert.Empty((await _store.ListMediaAsync("S1", "o_o", 0, 10)).Items);
        var paged = await _store.ListMediaAsync("S1", "beach", 1, 1);
        Assert.Equal(["M2"], paged.Items.Select(m => m.Id));
        Assert.Equal(2, paged.Total);
        Assert.Equal(["M1", "M2", "M3"], (await _store.AllMediaAsync("S1")).Select(m => m.Id));
        var media = (await _store.GetMediaAsync("M1"))!;
        Assert.Equal((5_000_000_000, 10, 20, "ann"), (media.Size, media.Width, media.Height, media.CreatedBy));
    }

    [Fact]
    public async Task Media_IsFoundByPath_UnderAFolder_AndPatched_OnePathPerSite()
    {
        await _store.SaveMediaAsync(NewMedia("M1", "a.png", 1) with { Path = "/pics/a.png" }, true);
        await _store.SaveMediaAsync(NewMedia("M2", "b.png", 2) with { Path = "/pics/deep/b_%.png" }, true);
        await _store.SaveMediaAsync(NewMedia("M3", "c.png", 3) with { Path = "/picsx/c.png" }, true);
        await _store.SaveMediaAsync(NewMedia("M4", "a.png", 4, siteId: "S2") with { Path = "/pics/a.png" }, true);
        Assert.Equal("M1", (await _store.GetMediaByPathAsync("S1", "/pics/a.png"))!.Id);
        Assert.Null(await _store.GetMediaByPathAsync("S1", "/PICS/a.png"));
        Assert.Equal(["M1", "M2", "M4"], (await _store.MediaUnderAsync("/pics")).Select(m => m.Id).Order());
        Assert.Equal(["M2"], (await _store.MediaUnderAsync("/pics/deep/b_%.png")).Select(m => m.Id));
        Assert.Equal(["M1", "M4"], (await _store.MediaAtPathsAsync(["/pics/a.png", "/nope"])).Select(m => m.Id).Order());
        await Assert.ThrowsAsync<SiteStoreConflictException>(() => _store.SaveMediaAsync(NewMedia("M5", "z.png", 5) with { Path = "/pics/a.png" }, true));
        await _store.PatchMediaAsync("M1", new MediaPatch { Path = "/moved/a2.png", FileName = "a2.png", ContentType = "image/png", Etag = "new", Size = 7, SetDimensions = true, Width = null, Height = null });
        var patched = (await _store.GetMediaAsync("M1"))!;
        Assert.Equal(("/moved/a2.png", "a2.png", "new", 7L, (int?)null), (patched.Path, patched.FileName, patched.Etag, patched.Size, patched.Width));
    }

    [Fact]
    public async Task Media_CanBeUpdatedAndDeleted_AndKeepsNullSizes()
    {
        await _store.SaveMediaAsync(NewMedia("M1", "a.png", 1) with { Width = null, Height = null, CreatedBy = null }, true);
        var media = (await _store.GetMediaAsync("M1"))!;
        Assert.Equal((null, null, null), (media.Width, media.Height, media.CreatedBy));
        await _store.SaveMediaAsync(media with { Alt = "new alt" }, false);
        Assert.Equal("new alt", (await _store.GetMediaAsync("M1"))!.Alt);
        await _store.DeleteMediaAsync("M1");
        Assert.Null(await _store.GetMediaAsync("M1"));
    }

    // ---- versions

    [Fact]
    public async Task CommitPublish_WritesTheVersionItsFilesAndTheStateOfThePages_InOneGo()
    {
        await _store.SaveSiteAsync(NewSite(), true);
        var p1 = NewPage("P1", slug: "a", revision: 4);
        var p2 = NewPage("P2", slug: "b") with { Status = "published", PublishedRevision = 1, PublishedAt = At(1) };
        await _store.SavePageAsync(p1, true, null, 50);
        await _store.SavePageAsync(p2, true, null, 50);
        var pruned = await _store.CommitPublishAsync(new PublishCommit
        {
            SiteId = "S1", Version = NewVersion("V1", 1), Files = Files("one"), Publish = [new PublishPageChange("P1", 4, At(3))], Unpublish = ["P2"], KeepVersions = 5,
        });
        Assert.Empty(pruned);
        var page1 = (await _store.GetPageAsync("P1"))!;
        Assert.Equal(("published", 4, At(3)), (page1.Status, page1.PublishedRevision, page1.PublishedAt));
        Assert.Equal("published", page1.State());
        var page2 = (await _store.GetPageAsync("P2"))!;
        Assert.Equal(("draft", null, null), (page2.Status, page2.PublishedRevision, page2.PublishedAt));
        var site = (await _store.GetSiteAsync("S1"))!;
        Assert.Equal(("V1", At(1)), (site.ActiveVersionId, site.UpdatedAt));

        var version = (await _store.GetVersionAsync("V1"))!;
        Assert.Equal((1, "1.0.0", 2, "n1"), (version.Number, version.EngineVersion, version.FileCount, version.Note));
        Assert.Equal([new SiteRoute("P0", "/")], version.Routes);
        var files = await _store.ListVersionFilesAsync("V1");
        Assert.Equal(["/a.js", "/index.html"], files.Select(f => f.Path));
        var index = (await _store.GetVersionFileAsync("V1", "/index.html"))!;
        Assert.Equal(("text/html; charset=utf-8", 200, "<p>one</p>", "e1"), (index.ContentType, index.Status, index.Content, index.Etag));
        Assert.Null(await _store.GetVersionFileAsync("V1", "/INDEX.html"));
        Assert.Equal(1, await _store.LastVersionNumberAsync("S1"));
        Assert.Equal(0, await _store.LastVersionNumberAsync("S2"));
    }

    [Fact]
    public async Task CommitPublish_WithATakenVersionNumber_IsAConflict_AndWritesNothing()
    {
        await _store.SaveSiteAsync(NewSite(), true);
        var p = NewPage("P1", slug: "a");
        await _store.SavePageAsync(p, true, null, 50);
        await _store.CommitPublishAsync(new PublishCommit { SiteId = "S1", Version = NewVersion("V1", 1), Files = Files("one") });
        await Assert.ThrowsAsync<SiteStoreConflictException>(() => _store.CommitPublishAsync(new PublishCommit
        {
            SiteId = "S1", Version = NewVersion("V2", 1), Files = Files("two"), Publish = [new PublishPageChange("P1", 1, At(3))],
        }));
        Assert.Null(await _store.GetVersionAsync("V2"));
        Assert.Empty(await _store.ListVersionFilesAsync("V2"));
        Assert.Equal("draft", (await _store.GetPageAsync("P1"))!.Status);
        Assert.Equal("V1", (await _store.GetSiteAsync("S1"))!.ActiveVersionId);
    }

    [Fact]
    public async Task CommitPublish_ReplacesRedirectsOfTheSameFromPath_AndDeletesTheOnesNamed()
    {
        await _store.SaveSiteAsync(NewSite(), true);
        await _store.SaveRedirectAsync(new RedirectRecord("R1", "S1", "/old", "/a", true, At(1)));
        await _store.SaveRedirectAsync(new RedirectRecord("R2", "S1", "/gone", "/b", true, At(1)));
        await _store.SaveRedirectAsync(new RedirectRecord("R3", "S1", "/keep", "/c", false, At(1)));
        await _store.CommitPublishAsync(new PublishCommit
        {
            SiteId = "S1", Version = NewVersion("V1", 1), Files = Files("one"),
            RedirectsToSave = [new RedirectRecord("R4", "S1", "/old", "/new", true, At(2)), new RedirectRecord("R5", "S1", "/fresh", "/d", true, At(2))],
            RedirectIdsToDelete = ["R2"],
        });
        var redirects = await _store.AllRedirectsAsync("S1");
        Assert.Equal(["/fresh", "/keep", "/old"], redirects.Select(r => r.FromPath));
        Assert.Equal(("R4", "/new", true), (redirects[2].Id, redirects[2].ToPath, redirects[2].Auto));
        Assert.Null(await _store.GetRedirectAsync("R1"));
        Assert.Null(await _store.GetRedirectAsync("R2"));
    }

    [Fact]
    public async Task CommitPublish_PrunesTheOldVersionsAndTheirFiles_NeverTheNewOne()
    {
        await _store.SaveSiteAsync(NewSite(), true);
        for (var n = 1; n <= 4; n++)
        {
            var pruned = await _store.CommitPublishAsync(new PublishCommit { SiteId = "S1", Version = NewVersion("V" + n, n), Files = Files("v" + n), KeepVersions = 2 });
            Assert.Equal(n >= 3 ? [("V" + (n - 2))] : [], pruned);
        }
        var versions = await _store.ListVersionsAsync("S1", 0, 10);
        Assert.Equal(["V4", "V3"], versions.Items.Select(v => v.Id));
        Assert.Equal(2, versions.Total);
        Assert.Empty(await _store.ListVersionFilesAsync("V1"));
        Assert.Empty(await _store.ListVersionFilesAsync("V2"));
        Assert.Equal(2, (await _store.ListVersionFilesAsync("V4")).Count);
        Assert.Equal("V4", (await _store.GetSiteAsync("S1"))!.ActiveVersionId);
        // a version with an older number than the kept ones would be pruned itself, but the version just made (the active one) never is
        var odd = await _store.CommitPublishAsync(new PublishCommit { SiteId = "S1", Version = NewVersion("V0", 0), Files = Files("v0"), KeepVersions = 2 });
        Assert.Empty(odd);
        Assert.NotNull(await _store.GetVersionAsync("V0"));
        Assert.Equal("V0", (await _store.GetSiteAsync("S1"))!.ActiveVersionId);
    }

    [Fact]
    public async Task Versions_AreListedNewestFirstWithPaging_AndCanBeDeleted()
    {
        await _store.SaveSiteAsync(NewSite(), true);
        for (var n = 1; n <= 3; n++) await _store.CommitPublishAsync(new PublishCommit { SiteId = "S1", Version = NewVersion("V" + n, n), Files = Files("v" + n), KeepVersions = 10 });
        var page = await _store.ListVersionsAsync("S1", 1, 1);
        Assert.Equal(["V2"], page.Items.Select(v => v.Id));
        Assert.Equal(3, page.Total);
        await _store.DeleteVersionAsync("V1");
        Assert.Null(await _store.GetVersionAsync("V1"));
        Assert.Empty(await _store.ListVersionFilesAsync("V1"));
        Assert.Equal(3, await _store.LastVersionNumberAsync("S1"));
    }

    // ---- redirects

    [Fact]
    public async Task Redirects_AreFoundAndListedByPath_AndAPathCanBeTakenOnce()
    {
        await _store.SaveRedirectAsync(new RedirectRecord("R1", "S1", "/b", "/x", false, At(1)));
        await _store.SaveRedirectAsync(new RedirectRecord("R2", "S1", "/a", "/y", true, At(2)));
        await _store.SaveRedirectAsync(new RedirectRecord("R3", "S2", "/a", "/z", false, At(3)));
        await Assert.ThrowsAsync<SiteStoreConflictException>(() => _store.SaveRedirectAsync(new RedirectRecord("R4", "S1", "/a", "/w", false, At(4))));
        Assert.Null(await _store.GetRedirectAsync("R4"));
        var page = await _store.ListRedirectsAsync("S1", 0, 1);
        Assert.Equal(["R2"], page.Items.Select(r => r.Id));
        Assert.Equal(2, page.Total);
        Assert.Equal(["/a", "/b"], (await _store.AllRedirectsAsync("S1")).Select(r => r.FromPath));
        var found = (await _store.FindRedirectAsync("S1", "/a"))!;
        Assert.Equal(("R2", "/y", true), (found.Id, found.ToPath, found.Auto));
        Assert.Null(await _store.FindRedirectAsync("S1", "/A"));
        Assert.Null(await _store.FindRedirectAsync("S1", "/nope"));
        await _store.DeleteRedirectAsync("R2");
        Assert.Null(await _store.FindRedirectAsync("S1", "/a"));
    }

    // ---- delete site

    [Fact]
    public async Task DeleteSite_RemovesEverythingTheSiteOwns_AndNothingOfAnotherSite()
    {
        foreach (var id in new[] { "S1", "S2" })
        {
            var n = id[1];
            await _store.SaveSiteAsync(NewSite(id, prefix: "/" + id), true);
            var page = NewPage("P" + n, id, slug: "a");
            await _store.SavePageAsync(page, true, NewRevision(page), 50);
            await _store.SaveMenuAsync(new MenuRecord("M" + n, id, "Header", new JsonArray(), At(1)), true);
            await _store.SaveFormAsync(NewForm("F" + n, id), true);
            await _store.SaveSubmissionAsync(NewSubmission("U" + n, "F" + n, 1) with { SiteId = id });
            await _store.SaveMediaAsync(NewMedia("I" + n, "a.png", 1, siteId: id), true);
            await _store.SaveRedirectAsync(new RedirectRecord("R" + n, id, "/old", "/new", false, At(1)));
            await _store.CommitPublishAsync(new PublishCommit { SiteId = id, Version = NewVersion("V" + n, 1, id), Files = Files("v" + n) });
        }
        await _store.DeleteSiteAsync("S1");
        Assert.Null(await _store.GetSiteAsync("S1"));
        Assert.Empty(await _store.ListPagesAsync("S1"));
        Assert.Null(await _store.GetRevisionAsync("P1", 1));
        Assert.Empty(await _store.ListMenusAsync("S1"));
        Assert.Empty(await _store.ListFormsAsync("S1"));
        Assert.Null(await _store.GetSubmissionAsync("U1"));
        Assert.Empty((await _store.ListMediaAsync("S1", null, 0, 10)).Items);
        Assert.Empty(await _store.AllRedirectsAsync("S1"));
        Assert.Null(await _store.GetVersionAsync("V1"));
        Assert.Empty(await _store.ListVersionFilesAsync("V1"));
        Assert.Equal(["S2"], (await _store.RoutingTableAsync()).Select(r => r.SiteId));

        Assert.NotNull(await _store.GetSiteAsync("S2"));
        Assert.NotNull(await _store.GetPageAsync("P2"));
        Assert.NotNull(await _store.GetRevisionAsync("P2", 1));
        Assert.Single(await _store.ListMenusAsync("S2"));
        Assert.NotNull(await _store.GetSubmissionAsync("U2"));
        Assert.Single((await _store.ListMediaAsync("S2", null, 0, 10)).Items);
        Assert.Single(await _store.AllRedirectsAsync("S2"));
        Assert.Equal(2, (await _store.ListVersionFilesAsync("V2")).Count);
    }

    // ---- schema

    [Fact]
    public async Task TheStoreCreatesTheTablesOfTheNodeStore_OnFirstUse()
    {
        await _store.CountSitesAsync();
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        string[] Names(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var names = new List<string>();
            while (reader.Read()) names.Add(reader.GetString(0));
            return [.. names];
        }
        Assert.Equal(
            ["QdSiteActionCounters", "QdSiteActionPresses", "QdSiteDatasets", "QdSiteForms", "QdSiteMedia", "QdSiteMenus", "QdSitePages", "QdSiteParts", "QdSiteRedirects", "QdSiteRevisions", "QdSiteSites", "QdSiteSubmissions", "QdSiteThemeFiles", "QdSiteThemes", "QdSiteVersionFiles", "QdSiteVersions"],
            Names("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name"));
        Assert.Equal(
            new[] { "Id", "Name", "PathPrefix", "Hosts", "BaseUrl", "Language", "Title", "Description", "LogoMediaId", "MediaFolder", "Maintenance", "Texts", "Scripts", "Consent", "Actions", "FaviconMediaId", "HeaderMenuId", "FooterMenuId", "FooterText", "Indexable", "Theme",
             "HomePageId", "DataCollections", "Header", "Footer", "ThemeId", "ThemeVersion", "ThemeScheme", "ActiveVersionId", "Revision", "SourceRevision", "IsolateHost", "CreatedAt", "UpdatedAt" }.Order().ToArray(),
            Names("SELECT name FROM pragma_table_info('QdSiteSites')").Order().ToArray());
        Assert.Contains("IX_QdSitePages_SiteId_ParentId_Slug", Names("SELECT name FROM sqlite_master WHERE type = 'index'"));
        Assert.Contains("IX_QdSiteVersions_SiteId_Number", Names("SELECT name FROM sqlite_master WHERE type = 'index'"));
        Assert.Contains("IX_QdSiteRedirects_SiteId_FromPath", Names("SELECT name FROM sqlite_master WHERE type = 'index'"));
    }

    [Fact]
    public async Task ConcurrentWrites_AreSerialized()
    {
        await _store.SaveSiteAsync(NewSite(), true);
        var tasks = Enumerable.Range(0, 20).Select(i => _store.SavePageAsync(NewPage("P" + i, slug: "s" + i, position: i), true, null, 50));
        await Task.WhenAll(tasks);
        Assert.Equal(20, await _store.CountPagesAsync("S1"));
    }
}

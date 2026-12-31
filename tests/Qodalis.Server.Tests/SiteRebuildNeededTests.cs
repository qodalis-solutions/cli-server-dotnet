using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;
using static Qodalis.Server.Tests.SiteThemeFixtures;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>rebuildNeeded</c> on a site: the live pages are out of date when something that feeds them changed after the bundle of the live version was made (the site's <c>sourceRevision</c> is higher than the live
/// version's). Every feed raises the counter, nothing else does; a change while a client builds, a rollback and a site without a live version are covered (port of the Node store's rule).
/// This server never renders: a version is a hand-made build uploaded with <c>POST /versions</c>.
/// </summary>
public abstract class SiteRebuildNeededTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private async Task<(string SiteId, string Home)> LiveSite(string? json = null)
    {
        await Start();
        var site = await A.Site(json);
        var siteId = Id(site);
        var home = Id(site, "homePageId");
        await A.Publish(siteId, [home]);
        Assert.False(await Needed(siteId), "a site just built is current");
        return (siteId, home);
    }

    private static void Is(int status, Res res) => Assert.True(res.Status == status, $"{res.Status} {res.Text}");

    private async Task<bool> Needed(string siteId)
    {
        var shown = (await A.Get($"/sites/{siteId}")).Body!["rebuildNeeded"]!.GetValue<bool>();
        var listed = (await A.Get("/sites")).Items.Single(s => Id(s!) == siteId)!["rebuildNeeded"]!.GetValue<bool>();
        Assert.Equal(shown, listed);
        return shown;
    }

    private async Task AssertFeeds(string siteId, Func<Task> change)
    {
        await change();
        Assert.True(await Needed(siteId), "the change feeds the live pages");
        await A.Publish(siteId, []);
        Assert.False(await Needed(siteId), "built again");
    }

    private async Task AssertNoFeed(string siteId, Func<Task> change)
    {
        await change();
        Assert.False(await Needed(siteId), "the change does not reach the live pages");
    }

    private async Task<int> SourceRevisionOfLive(string siteId)
    {
        var site = (await A.Get($"/sites/{siteId}")).Body!;
        return (await H.Service.Store.GetVersionAsync(site["activeVersionId"]!.GetValue<string>()))!.SourceRevision ?? 0;
    }

    // ---------------------------------------------------------------- feeds

    [Theory]
    [InlineData("""{ "title": "Another title" }""")]
    [InlineData("""{ "name": "Another name" }""")]
    [InlineData("""{ "description": "Another description" }""")]
    [InlineData("""{ "footerText": "Closed on Sundays" }""")]
    [InlineData("""{ "indexable": false }""")]
    [InlineData("""{ "language": "de" }""")]
    public async Task ASettingThatReachesThePagesMakesTheLivePagesOutOfDate_AndABuildMakesThemCurrent(string body)
    {
        var (siteId, _) = await LiveSite();
        await AssertFeeds(siteId, async () => Is(200, await A.Put($"/sites/{siteId}", JsonNode.Parse(body)!)));
    }

    [Fact]
    public async Task ATextOfTheSiteMakesTheLivePagesOutOfDate()
    {
        var (siteId, _) = await LiveSite();
        await AssertFeeds(siteId, async () => Is(200, await A.Put($"/sites/{siteId}/texts/hours", new { value = "9 to 5" })));
        await AssertFeeds(siteId, async () => Is(204, await A.Delete($"/sites/{siteId}/texts/hours?force=1")));
    }

    [Fact]
    public async Task AMenuMakesTheLivePagesOutOfDate_WhenItIsMadeChangedAndRemoved()
    {
        var (siteId, _) = await LiveSite();
        string menuId = "";
        await AssertFeeds(siteId, async () => menuId = (await A.Post($"/sites/{siteId}/menus", """{ "name": "Main", "items": [] }""")).Id);
        await AssertFeeds(siteId, async () => Is(200, await A.Put($"/menus/{menuId}", """{ "name": "Main", "items": [{ "label": "Home", "link": { "type": "url", "url": "/" } }] }""")));
        await AssertFeeds(siteId, async () => Is(204, await A.Delete($"/menus/{menuId}")));
    }

    [Theory]
    [InlineData("header")]
    [InlineData("footer")]
    [InlineData("shared")]
    public async Task APartThePagesUseMakesTheLivePagesOutOfDate_WhenItIsMadeChangedAndRemoved(string kind)
    {
        var (siteId, _) = await LiveSite();
        string partId = "";
        int revision = 0;
        await AssertFeeds(siteId, async () =>
        {
            var created = await A.Post($"/sites/{siteId}/parts", new { kind, name = "Box" });
            partId = created.Id;
            revision = created.Body!["revision"]!.GetValue<int>();
        });
        await AssertFeeds(siteId, async () => Is(200, await A.Put($"/parts/{partId}", new { name = "Box renamed", revision })));
        await AssertFeeds(siteId, async () => Is(204, await A.Delete($"/parts/{partId}")));
    }

    [Fact]
    public async Task AReplacedMediaFileMakesTheLivePagesOutOfDate_ButItsAltTextDoesNot()
    {
        var (siteId, _) = await LiveSite();
        var media = await A.Upload(siteId, SiteTestHost.Png);
        Assert.Equal(201, media.Status);
        await A.Publish(siteId, []);
        Assert.False(await Needed(siteId));
        // the text a person reads in a picture is not a replacement of the file (as in Node: only the bytes and the address)
        Is(200, await A.Put($"/media/{media.Id}", new { alt = "Another alt" }));
        Assert.False(await Needed(siteId));
        await AssertFeeds(siteId, async () =>
        {
            await H.PutFileAsync(media.Body!["path"]!.GetValue<string>(), [.. SiteTestHost.Png, 0, 0, 0, 0]);
            Assert.Equal("changed", (await A.Get($"/media/{media.Id}")).Body!["status"]!.GetValue<string>());
        });
    }

    [Fact]
    public async Task AnUpdateOfTheInstalledThemeMakesEverySiteThatUsesItOutOfDate_AndNoOtherSite()
    {
        await Start();
        Is(201, await UploadAsync(A, "/themes/upload", Pack("harbor")));
        var themed = await A.Site("""{ "name": "Themed", "pathPrefix": "/themed" }""");
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/other" }""");
        await UseThemeAsync(H, Id(themed), "harbor", "3.1.1");
        foreach (var site in new[] { themed, other }) await A.Publish(Id(site), [Id(site, "homePageId")]);
        Assert.False(await Needed(Id(themed)));
        Assert.False(await Needed(Id(other)));
        Is(200, await UploadAsync(A, "/themes/upload?replace=1", Pack("harbor", WithVersion("3.2.0"))));
        Assert.True(await Needed(Id(themed)));
        Assert.False(await Needed(Id(other)));
    }

    [Fact]
    public async Task SwitchingABlockPackOffOrOnMakesTheSitesThatShowItsBlocksOutOfDate_AndNoOtherSite()
    {
        await Start();
        var pack = new JsonObject
        {
            ["id"] = "shop", ["name"] = "Shop", ["blocks"] = new JsonArray(new JsonObject { ["type"] = "shop:grid", ["name"] = "Grid", ["category"] = "Shop", ["template"] = "blocks/grid.html", ["fields"] = new JsonArray() }),
            ["files"] = new JsonArray(new JsonObject { ["path"] = "blocks/grid.html", ["content"] = "<section>grid</section>" }),
        };
        Assert.True(H.Service.Blocks.Register(pack, null).Ok);
        var using_ = await A.Site("""{ "name": "Uses", "pathPrefix": "/uses" }""");
        var plain = await A.Site("""{ "name": "Plain", "pathPrefix": "/plain" }""");
        var page = await A.Post($"/sites/{Id(using_)}/pages", new JsonObject
        {
            ["title"] = "Shop", ["slug"] = "shop", ["document"] = new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray(new JsonObject { ["id"] = "g1", ["type"] = "shop:grid", ["settings"] = new JsonObject() }) },
        });
        Assert.Equal(201, page.Status);
        await A.Publish(Id(using_), [Id(using_, "homePageId"), page.Id]);
        await A.Publish(Id(plain), [Id(plain, "homePageId")]);
        Assert.False(await Needed(Id(using_)));
        // switching off changes the pages; a request that changes nothing does not
        Is(200, await A.Post("/block-packs/shop/disable"));
        Assert.True(await Needed(Id(using_)));
        Assert.False(await Needed(Id(plain)));
        await A.Publish(Id(using_), []);
        Assert.False(await Needed(Id(using_)));
        Is(200, await A.Post("/block-packs/shop/disable"));
        Assert.False(await Needed(Id(using_)));
        Is(200, await A.Post("/block-packs/shop/enable"));
        Assert.True(await Needed(Id(using_)));
    }

    [Fact]
    public void EverySiteFieldThatReachesThePagesIsAFeed_AndTheOthersAreNot()
    {
        var site = new SiteRecord { Id = "s", Name = "N", Hosts = ["a.example"], Theme = new JsonObject { ["x"] = 1 } };
        var feeds = new Dictionary<string, SiteRecord>
        {
            ["name"] = site with { Name = "M" }, ["language"] = site with { Language = "de" }, ["baseUrl"] = site with { BaseUrl = "https://x.example" }, ["pathPrefix"] = site with { PathPrefix = "/x" },
            ["title"] = site with { Title = "T" }, ["description"] = site with { Description = "D" }, ["logoMediaId"] = site with { LogoMediaId = "m" }, ["faviconMediaId"] = site with { FaviconMediaId = "m" },
            ["headerMenuId"] = site with { HeaderMenuId = "m" }, ["footerMenuId"] = site with { FooterMenuId = "m" }, ["footerText"] = site with { FooterText = "f" }, ["indexable"] = site with { Indexable = false },
            ["theme"] = site with { Theme = new JsonObject { ["x"] = 2 } }, ["homePageId"] = site with { HomePageId = "p" }, ["header"] = site with { Header = "h" }, ["footer"] = site with { Footer = "f" },
            ["dataCollections"] = site with { DataCollections = ["a/b"] }, ["themeId"] = site with { ThemeId = "harbor" }, ["themeVersion"] = site with { ThemeVersion = "1" }, ["themeScheme"] = site with { ThemeScheme = "pine" },
            ["texts"] = site with { Texts = new Dictionary<string, string> { ["a"] = "b" } }, ["scripts"] = site with { Scripts = new JsonArray(new JsonObject { ["id"] = "x" }) },
            ["consent"] = site with { Consent = new JsonObject { ["text"] = "t" } }, ["actions"] = site with { Actions = new JsonArray(new JsonObject { ["id"] = "x" }) },
        };
        foreach (var (field, changed) in feeds) Assert.True(SiteFeeds.Differ(site, changed), field);
        var quiet = new Dictionary<string, SiteRecord>
        {
            ["hosts"] = site with { Hosts = ["b.example"] }, ["mediaFolder"] = site with { MediaFolder = "/x" }, ["maintenance"] = site with { Maintenance = new SiteMaintenance("soon") }, ["activeVersionId"] = site with { ActiveVersionId = "v" },
            ["revision"] = site with { Revision = 9 }, ["timestamps"] = site with { UpdatedAt = "later" }, ["sourceRevision"] = site with { SourceRevision = 4 },
            ["absent header"] = site with { Header = "" }, ["same texts"] = site with { Texts = new Dictionary<string, string>() },
        };
        foreach (var (field, changed) in quiet) Assert.False(SiteFeeds.Differ(site, changed), field);
    }

    // ---------------------------------------------------------------- not feeds

    [Fact]
    public async Task APageDraft_ASubmission_Maintenance_ARedirect_AndTheHostsDoNotMakeTheLivePagesOutOfDate()
    {
        var (siteId, home) = await LiveSite();
        var homeRevision = (await A.Get($"/pages/{home}")).Body!["revision"]!.GetValue<int>();
        await AssertNoFeed(siteId, async () => Is(200, await A.Put($"/pages/{home}", new { title = "Draft title", revision = homeRevision })));
        var page = await A.Post($"/sites/{siteId}/pages", new { title = "Another", slug = "another" });
        Assert.Equal(201, page.Status);
        Assert.False(await Needed(siteId));
        var form = await A.Form(siteId);
        Assert.False(await Needed(siteId));
        await AssertNoFeed(siteId, async () => Is(200, await A.Post($"/sites/{siteId}/maintenance", new { on = true, message = "Back soon" })));
        await AssertNoFeed(siteId, async () => Is(200, await A.Post($"/sites/{siteId}/maintenance", new { on = false })));
        await AssertNoFeed(siteId, async () => Is(201, await A.Post($"/sites/{siteId}/redirects", new { fromPath = "/old", toPath = "/another" })));
        await AssertNoFeed(siteId, async () => Is(200, await A.Put($"/sites/{siteId}", new { hosts = new[] { "shop.example" } })));
        // a snippet and a template are only the editor's library: no page shows them
        await AssertNoFeed(siteId, async () => Is(201, await A.Post($"/sites/{siteId}/parts", new { kind = "snippet", name = "Box" })));
        await AssertNoFeed(siteId, async () => Is(201, await A.Post($"/sites/{siteId}/parts", new { kind = "template", name = "Layout" })));
        Assert.NotNull(form);
    }

    // ---------------------------------------------------------------- the rule

    private async Task<Res> Upload(string siteId, JsonNode made, Action<JsonObject>? change = null)
    {
        var (files, routes) = SiteApi.Build(made["bundle"]!);
        var body = new JsonObject { ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(), ["unpublish"] = new JsonArray(), ["files"] = files, ["routes"] = routes };
        change?.Invoke(body);
        return await A.Post($"/sites/{siteId}/versions", body);
    }

    [Fact]
    public async Task AFeedThatChangesWhileTheClientBuilds_MakesTheStampStale_EvenWhenTheBundleIsTheSame()
    {
        var (siteId, _) = await LiveSite();
        var before = await SourceRevisionOfLive(siteId);
        var made = await A.BundleOf(siteId, [], []);
        // a change that feeds the pages but that the bundle does not carry (the counter alone says it): the upload is refused, never accepted as current
        await H.Service.Store.BumpSourceAsync([siteId]);
        var refused = await Upload(siteId, made);
        Assert.Equal((409, "stale"), (refused.Status, refused.Code));
        Assert.Equal(before, await SourceRevisionOfLive(siteId));
        Assert.True(await Needed(siteId));
        // a bundle made again and uploaded: current
        Is(201, await Upload(siteId, await A.BundleOf(siteId, [], [])));
        Assert.False(await Needed(siteId));
        Assert.Equal(before + 1, await SourceRevisionOfLive(siteId));
    }

    [Fact]
    public async Task AChangeThatFeedsNothing_WhileTheClientBuilds_LetsTheUploadThrough()
    {
        var (siteId, _) = await LiveSite();
        var made = await A.BundleOf(siteId, [], []);
        Is(201, await A.Post($"/sites/{siteId}/parts", new { kind = "snippet", name = "Box" }));
        Is(201, await A.Post($"/sites/{siteId}/parts", new { kind = "template", name = "Layout" }));
        Is(201, await Upload(siteId, made));
        Assert.False(await Needed(siteId));
    }

    [Fact]
    public async Task AClientNeverSuppliesTheSourceRevision_AVersionRecordsTheCounterTheServerReadBeforeItsBundle()
    {
        var (siteId, _) = await LiveSite();
        await H.Service.Store.BumpSourceAsync([siteId]);
        var counter = (await H.Service.Store.GetSiteAsync(siteId))!.SourceRevision;
        var made = await A.BundleOf(siteId, [], []);
        Assert.False(made.AsObject().ContainsKey("sourceRevision"));
        Is(201, await Upload(siteId, made, b => b["sourceRevision"] = 0));
        Assert.Equal(counter, await SourceRevisionOfLive(siteId));
        Assert.False(await Needed(siteId));
    }

    [Fact]
    public void TheStampIsTheSha256OfTheEngineStampAndTheCounter_ByteEqualToTheNodePlugin()
    {
        // the Node plugin: sha256(`${stampOf(bundle)}:${sourceRevision}`) with stampOf = sha256(canonicalJson(bundle)); the values below were computed with its algorithm
        var bundle = JsonNode.Parse("""{ "site": { "name": "N", "id": "S" }, "pages": [{ "title": "Home", "id": "P" }] }""")!;
        Assert.Equal("a0edc7600ab9349488025feb8f244ed264883e6cabe3a00fff51472a8bd9b121", SiteBundles.StampOf(bundle));
        Assert.Equal("e5358040f76c5fca8b7f34d6aed1527f12f8ffe9d2e6978c001069166586270d", SiteBundles.StampOf(bundle, 7));
        Assert.NotEqual(SiteBundles.StampOf(bundle, 7), SiteBundles.StampOf(bundle, 8));
    }

    [Fact]
    public async Task ARollbackComparesWithTheValueOfTheVersionThatIsLiveNow()
    {
        var (siteId, _) = await LiveSite();
        var first = (await A.Get($"/sites/{siteId}")).Body!["activeVersionId"]!.GetValue<string>();
        Is(200, await A.Put($"/sites/{siteId}", new { title = "Second" }));
        await A.Publish(siteId, []);
        Assert.False(await Needed(siteId));
        // the older version was built before the title changed
        Is(200, await A.Post($"/versions/{first}/activate"));
        Assert.True(await Needed(siteId));
        var second = (await A.Get($"/sites/{siteId}/versions")).Items.Select(v => Id(v!)).First(v => v != first);
        Is(200, await A.Post($"/versions/{second}/activate"));
        Assert.False(await Needed(siteId));
    }

    [Fact]
    public async Task ASiteWithoutALiveVersionIsNeverOutOfDate()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        Assert.False(await Needed(siteId));
        Is(200, await A.Put($"/sites/{siteId}", new { title = "Changed" }));
        Assert.False(await Needed(siteId));
        Is(200, await A.Get($"/sites/{siteId}"));
    }

    [Fact]
    public async Task TheCounterIsRaisedByTheStoreAndNeverWrittenByASave()
    {
        var (siteId, _) = await LiveSite();
        var store = H.Service.Store;
        var record = (await store.GetSiteAsync(siteId))!;
        var live = record.SourceRevision;
        await store.SaveSiteAsync(record with { SourceRevision = 500, Title = "Saved", Revision = record.Revision + 1 }, false);
        Assert.Equal(live + 1, (await store.GetSiteAsync(siteId))!.SourceRevision);
        // a save that changes nothing that feeds the pages leaves it as it is
        var again = (await store.GetSiteAsync(siteId))!;
        await store.SaveSiteAsync(again with { SourceRevision = 0, Revision = again.Revision + 1, Hosts = ["x.example"] }, false);
        Assert.Equal(live + 1, (await store.GetSiteAsync(siteId))!.SourceRevision);
        await store.BumpSourceAsync([siteId, "no-such-site"]);
        Assert.Equal(live + 2, (await store.GetSiteAsync(siteId))!.SourceRevision);
    }

    [Fact]
    public async Task AVersionOfBeforeTheFieldCountsAsCurrentUntilSomethingChanges()
    {
        var (siteId, _) = await LiveSite();
        // a version of before: no value stored (memory: the record has none; SQL: the column is NULL)
        if (H.DbFile != null)
        {
            using var connection = new SqliteConnection($"Data Source={H.DbFile};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE QdSiteVersions SET SourceRevision = NULL; UPDATE QdSiteSites SET SourceRevision = NULL";
            command.ExecuteNonQuery();
        }
        else
        {
            var store = H.Host.Services.GetService(typeof(ISiteStore))!;
            var versions = (Dictionary<string, VersionRecord>)store.GetType().GetField("_versions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(store)!;
            foreach (var id in versions.Keys.ToList()) versions[id] = versions[id] with { SourceRevision = null };
        }
        Assert.False(await Needed(siteId));
        Is(200, await A.Put($"/sites/{siteId}", new { title = "Changed" }));
        Assert.True(await Needed(siteId));
    }
}

public sealed class SiteRebuildNeededMemoryTests() : SiteRebuildNeededTests(SiteStoreKind.Memory);

public sealed class SiteRebuildNeededSqliteTests() : SiteRebuildNeededTests(SiteStoreKind.Sqlite);

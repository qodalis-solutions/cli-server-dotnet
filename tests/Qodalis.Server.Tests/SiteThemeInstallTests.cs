using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteThemeFixtures;

namespace Qodalis.Server.Tests;

/// <summary>The rules that need no host: version order and the reserved addresses (port of the first and the last cases of the Node <c>site-themes-install.test.ts</c>).</summary>
public sealed class SiteThemeRulesTests
{
    [Fact]
    public void CompareVersions_OrdersSemanticVersions_PreReleasesBelowTheirRelease()
    {
        Assert.Equal(0, SiteService.CompareVersions("1.2.3", "1.2.3"));
        Assert.True(SiteService.CompareVersions("1.2.3", "1.10.0") < 0);
        Assert.True(SiteService.CompareVersions("2.0.0", "1.99.99") > 0);
        Assert.True(SiteService.CompareVersions("1.0.0-rc.1", "1.0.0") < 0);
        Assert.True(SiteService.CompareVersions("1.0.0-rc.2", "1.0.0-rc.10") < 0);
        Assert.True(SiteService.CompareVersions("1.0.0-alpha", "1.0.0-1") > 0);
        Assert.Equal(0, SiteService.CompareVersions("1.0.0+build5", "1.0.0"));
    }

    [Theory]
    [InlineData("/api/x")]
    [InlineData("/./api/x")]
    [InlineData("/x/../api/v1/qd/site")]
    [InlineData("/%2e/qd/admin")]
    [InlineData("/%2e%2e/api")]
    [InlineData("/\\api")]
    [InlineData("/a/%2e%2e/%2e%2e/ws")]
    [InlineData("/API/x")]
    [InlineData("/%61pi/x")]
    [InlineData("/assets")]
    [InlineData("/%E0%A4%A")]
    [InlineData("/%zz/x")]
    [InlineData("/%252e/x")]
    public void TheReservedCheck_ResolvesTheAddressAsABrowserDoes_Reserved(string url) => Assert.True(SiteService.IsReservedAddress(url), url);

    [Theory]
    [InlineData("/")]
    [InlineData("/about")]
    [InlineData("/about/../contact")]
    [InlineData("/apiary")]
    [InlineData("/x?next=/api")]
    [InlineData("/x#/qd")]
    [InlineData("/a/./b")]
    [InlineData("https://example.com/api")]
    public void TheReservedCheck_ResolvesTheAddressAsABrowserDoes_Free(string url) => Assert.False(SiteService.IsReservedAddress(url), url);

    [Fact]
    public void TheServersOwnSegmentsAreAddedToTheFixedOnes() => Assert.True(SiteService.IsReservedAddress("/blog", ["blog"]));

    [Fact]
    public void ReservedTargets_FindsEveryUrlLinkUnderAReservedPrefix()
    {
        var json = JsonNode.Parse("""{ "a": [{ "type": "url", "url": "/api/x" }, { "type": "url", "url": "/ok" }], "b": { "type": "page", "url": "/api/y" }, "c": { "type": "url", "url": "/shop/z" } }""");
        Assert.Equal(["/api/x", "/shop/z"], SiteService.ReservedTargets(json, null, ["shop"]));
    }
}

/// <summary>
/// Themes: install and manage on every store. Upload a package (zip), check it, store it; list, show, files, download, remove, replace. The rules are in "Themes rules" of the Node plugin's
/// <c>CHOICES.md</c>; the packages are the engine's own themes, embedded in the plugin (port of <c>site-themes-install.test.ts</c>, the cases that need no apply, preview or audit).
/// </summary>
public abstract class SiteThemeInstallTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private Task<Res> Upload(string path, byte[] bytes, string? user = null) => UploadAsync(A, path, bytes, user);

    private static JsonObject ManifestOf(byte[] zip) => (JsonObject)JsonNode.Parse(TextOf(SiteThemeZip.Read(zip).ToList(), "theme.json"))!;

    [Fact]
    public async Task TheNameOfWhoInstalledATheme_IsClippedToTheWidthOfTheColumn()
    {
        await Start();
        var res = await Upload("/themes/upload", Pack("harbor"), new string('n', 300) + ";site:themes,site:read");
        Assert.Equal(201, res.Status);
        Assert.Equal(200, (await H.Service.Store.GetThemeAsync("harbor"))!.InstalledBy!.Length);
    }

    [Fact]
    public async Task HeadOnAThemeFileAnswersLikeGetWithoutABody_AndAStoreErrorWhileListingDocumentsDoesNotBreakTheTheme()
    {
        await Start(spy: true);
        Assert.Equal(201, (await Upload("/themes/upload", Pack("harbor"))).Status);
        var path = $"{SiteTestHost.Admin}/themes/harbor/files/screenshots/cover.png";
        var get = await H.Client.SendAsync(new HttpRequestMessage(HttpMethod.Get, path));
        var head = await H.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, path));
        Assert.Equal((200, 200), ((int)get.StatusCode, (int)head.StatusCode));
        Assert.Equal(get.Content.Headers.ContentLength, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        Assert.Equal(get.Headers.ETag, head.Headers.ETag);
        // the files of the package are read for the lists of pages and sections: a store error there lists them by id instead of a 500
        H.Spy!.Before["GetThemeFileAsync"] = _ => throw new InvalidOperationException("the store is down");
        var shown = await A.Get("/themes/harbor");
        H.Spy.Before.Clear();
        Assert.Equal(200, shown.Status);
    }

    [Fact]
    public async Task UploadsAPackage_201WithTheItem_ListShowFilesAndDownloadAnswerFromWhatWasStored()
    {
        await Start();
        var bytes = Pack("harbor");
        var res = await Upload("/themes/upload", bytes);
        Assert.Equal(201, res.Status);
        Assert.Equal("harbor", res["id"].GetValue<string>());
        Assert.Equal("Harbor", res["name"].GetValue<string>());
        Assert.Equal("upload", res["source"].GetValue<string>());
        Assert.True(res["hasScripts"].GetValue<bool>());
        Assert.Equal(0, res["usedBy"].GetValue<int>());
        Assert.Null(res.Body!["update"]);
        Assert.False(res["builtin"].GetValue<bool>());
        Assert.NotNull(res.Body["warnings"]!.AsArray());
        Assert.Equal($"{SiteTestHost.Admin}/themes/harbor/files/screenshots/cover.png", res["cover"].GetValue<string>());
        Assert.Equal(bytes.Length, res["size"].GetValue<int>());
        var schemes = res["schemes"].AsArray();
        Assert.True(schemes.Count > 0);
        Assert.All(schemes, s => Assert.True(s!["id"] != null && s["name"] != null && s["primary"] != null && s["background"] != null));

        var list = await A.Get("/themes");
        Assert.Equal(200, list.Status);
        Assert.Equal(1, list["total"].GetValue<int>());
        Assert.Equal("harbor", list.Items[0]!["id"]!.GetValue<string>());
        Assert.Equal(res["version"].GetValue<string>(), list.Items[0]!["version"]!.GetValue<string>());
        Assert.True(list.Items[0]!["hasScripts"]!.GetValue<bool>());
        Assert.NotNull(list.Items[0]!["schemes"]);
        Assert.Equal(res["cover"].GetValue<string>(), list.Items[0]!["cover"]!.GetValue<string>());

        var show = await A.Get("/themes/harbor");
        Assert.Equal(200, show.Status);
        Assert.Equal("harbor", show["manifest"]["id"]!.GetValue<string>());
        Assert.StartsWith("sha512-", show["integrity"].GetValue<string>());
        Assert.Empty(show["sites"].AsArray());
        var files = show["files"].AsArray();
        Assert.Contains("theme.json", files.Select(f => f!["path"]!.GetValue<string>()));
        Assert.All(files, f => Assert.Matches("^[0-9a-f]{64}$", f!["hash"]!.GetValue<string>()));
        Assert.True(show["contents"]["pages"].GetValue<int>() > 0);
        Assert.Equal(res["cover"].GetValue<string>(), show["screenshots"][0]!.GetValue<string>());
        // what the Console lists: the ready pages and sections with their titles
        var pages = show["pagesList"].AsArray();
        Assert.Equal(show["contents"]["pages"].GetValue<int>(), pages.Count);
        Assert.All(pages, p => Assert.True(p!["id"] != null && p["title"] != null && p["slug"] != null));
        var contact = pages.Single(p => p!["id"]!.GetValue<string>() == "contact")!;
        Assert.Equal(("Contact", "contact"), (contact["title"]!.GetValue<string>(), contact["slug"]!.GetValue<string>()));
        var sections = show["sectionsList"].AsArray();
        Assert.Equal(show["contents"]["sections"].GetValue<int>(), sections.Count);
        Assert.All(sections, p => Assert.True(p!["id"] != null && p["title"] != null));

        var download = await GetRawAsync(A, "/themes/harbor/download");
        Assert.Equal(200, download.Status);
        Assert.Equal("application/zip", download.Header("Content-Type"));
        Assert.Equal($"attachment; filename=\"harbor-{res["version"].GetValue<string>()}.zip\"", download.Header("Content-Disposition"));
        // the files come back out of the archive (packed again: same contents, not the uploaded bytes)
        var again = SiteThemeZip.Read(download.Bytes).Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal).ToList();
        Assert.Equal(files.Select(f => f!["path"]!.GetValue<string>()).OrderBy(p => p, StringComparer.Ordinal), again);
        var original = SiteThemeZip.Read(bytes).ToDictionary(f => f.Path, f => f.Bytes!);
        foreach (var f in SiteThemeZip.Read(download.Bytes)) Assert.Equal(original[f.Path], f.Bytes);
    }

    [Fact]
    public async Task TheSectionsOfATheme_CarryTheirDescription_WhenThePackageHasOne()
    {
        await Start();
        await Upload("/themes/upload", Pack("harbor", (files, _) =>
        {
            var section = JsonNode.Parse(TextOf(files, "sections/cta-band.json"))!.AsObject();
            section["description"] = "A band that asks for the next step.";
            SetText(files, "sections/cta-band.json", section.ToJsonString());
        }));
        var sections = (await A.Get("/themes/harbor"))["sectionsList"].AsArray();
        var band = sections.Single(x => x!["id"]!.GetValue<string>() == "cta-band")!;
        Assert.Equal("A band that asks for the next step.", band["description"]!.GetValue<string>());
        Assert.Null(sections.First(x => x!["id"]!.GetValue<string>() != "cta-band")!["description"]);
    }

    [Fact]
    public async Task ServesOnlyTheFilesABrowserMayBeSent_SandboxedAndNeverSniffed_TheRestOfThePackageIs404()
    {
        await Start();
        await Upload("/themes/upload", Pack("harbor"));
        var cover = await A.Get("/themes/harbor/files/screenshots/cover.png");
        Assert.Equal(200, cover.Status);
        Assert.Equal("image/png", cover.Header("Content-Type"));
        Assert.Equal("nosniff", cover.Header("X-Content-Type-Options"));
        Assert.Equal("sandbox; default-src 'none'; style-src 'unsafe-inline'", cover.Header("Content-Security-Policy"));
        Assert.Equal(["no-cache", "private"], cover.Header("Cache-Control")!.Split(',', StringSplitOptions.TrimEntries).Order());
        var etag = cover.Header("ETag")!;
        Assert.Matches("^\"[0-9a-f]{32}\"$", etag);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cover.Bytes)).ToLowerInvariant()[..32], etag.Trim('"'));
        Assert.Equal(304, (await GetRawAsync(A, "/themes/harbor/files/screenshots/cover.png", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", etag))).Status);
        Assert.Equal(304, (await GetRawAsync(A, "/themes/harbor/files/screenshots/cover.png", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", "W/" + etag))).Status);
        Assert.Equal(200, (await GetRawAsync(A, "/themes/harbor/files/screenshots/cover.png", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", "\"other\""))).Status);
        var css = await A.Get("/themes/harbor/files/css/harbor.css");
        Assert.Equal((200, "text/css; charset=utf-8"), (css.Status, css.Header("Content-Type")));
        Assert.Equal("text/javascript; charset=utf-8", (await A.Get("/themes/harbor/files/js/harbor.js")).Header("Content-Type"));
        foreach (var path in new[] { "theme.json", "package.json", "blocks/opening-hours.html", "parts/header.json", "licenses/OFL.txt", "css/missing.css", "README.md" })
            Assert.Equal(404, (await A.Get($"/themes/harbor/files/{path}")).Status);
        Assert.Equal(404, (await A.Get("/themes/nope/files/screenshots/cover.png")).Status);
        // the service refuses a path that climbs out of the folders even when a client sends it unresolved
        var ex = await Assert.ThrowsAsync<SiteException>(() => H.Service.GetThemeFileAsync("harbor", "css/../theme.json"));
        Assert.Equal(404, ex.Status);
    }

    [Fact]
    public async Task Check_AGoodPackageIsOkWithItsManifest_TheFilesAreNotInstalled()
    {
        await Start();
        var res = await Upload("/themes/check", Pack("harbor"));
        Assert.Equal(200, res.Status);
        Assert.True(res["ok"].GetValue<bool>());
        Assert.Equal("harbor", res["manifest"]["id"]!.GetValue<string>());
        Assert.Empty(res["errors"].AsArray());
        Assert.NotNull(res.Body!["warnings"]);
        Assert.Null(res.Body["replaces"]);
        Assert.Equal(0, (await A.Get("/themes"))["total"].GetValue<int>());
        await Upload("/themes/upload", Pack("harbor"));
        var again = await Upload("/themes/check", Pack("harbor", WithVersion("9.0.0")));
        Assert.Equal(("harbor", "upload", 0), (again["replaces"]["id"]!.GetValue<string>(), again["replaces"]["source"]!.GetValue<string>(), again["replaces"]["usedBy"]!.GetValue<int>()));
    }

    [Fact]
    public async Task Check_ABadPackageIsAnAnswerWithTheCodesFilesAndLines_NeverAnException_AFileThatIsNotAZipToo()
    {
        await Start();
        var bad = await Upload("/themes/check", Pack("harbor", (files, _) => files.Add(ThemePackageFile.OfText("extra/evil.js", "alert(1)"))));
        Assert.Equal(200, bad.Status);
        Assert.False(bad["ok"].GetValue<bool>());
        var errors = bad["errors"].AsArray();
        Assert.NotEmpty(errors);
        Assert.All(errors, e => Assert.True(e!["path"] != null && e["code"] != null && e["message"] != null));
        var notZip = await Upload("/themes/check", Encoding.UTF8.GetBytes("this is not a zip file at all"));
        Assert.Equal(200, notZip.Status);
        Assert.False(notZip["ok"].GetValue<bool>());
        Assert.Null(notZip.Body!["manifest"]);
        Assert.Equal(("", "invalid_archive"), (notZip["errors"][0]!["path"]!.GetValue<string>(), notZip["errors"][0]!["code"]!.GetValue<string>()));
        var none = await A.Post("/themes/check");
        Assert.Equal(Res.Err(400, "required", "file"), none.Error);
    }

    [Fact]
    public async Task UploadOfABadPackage_Is400InvalidPackage_WithEveryError_AndInstallsNothing()
    {
        await Start();
        var res = await Upload("/themes/upload", Pack("harbor", (files, _) => files.Add(ThemePackageFile.OfText("extra/evil.js", "alert(1)"))));
        Assert.Equal(Res.Err(400, "invalid_package", "file"), res.Error);
        var errors = res["errors"].AsArray();
        Assert.NotEmpty(errors);
        Assert.All(errors, e => Assert.True(e!["code"] != null && e["message"] != null && e["path"] != null));
        Assert.NotNull(res.Body!["warnings"]);
        Assert.Equal(0, (await A.Get("/themes"))["total"].GetValue<int>());
        var notZip = await Upload("/themes/upload", Encoding.UTF8.GetBytes("nope"));
        Assert.Equal((400, "invalid_package", "invalid_archive"), (notZip.Status, notZip.Code, notZip["errors"][0]!["code"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AnInstalledId_Is409ThemeExistsWithoutReplace_ReplaceWithANewerVersionIs200AndSwapsTheFiles_OlderIs409ThemeNewerUnlessDowngrade()
    {
        await Start();
        var v1 = (await Upload("/themes/upload", Pack("harbor", WithVersion("1.0.0"))));
        Assert.Equal("1.0.0", v1["version"].GetValue<string>());
        var dup = await Upload("/themes/upload", Pack("harbor", WithVersion("1.1.0")));
        Assert.Equal(Res.Err(409, "theme_exists", "id"), dup.Error);
        Assert.Equal(("harbor", "1.0.0", "upload"), (dup["installed"]!["id"]!.GetValue<string>(), dup["installed"]!["version"]!.GetValue<string>(), dup["installed"]!["source"]!.GetValue<string>()));
        var up = await Upload("/themes/upload?replace=1", Pack("harbor", WithVersion("1.1.0")));
        Assert.Equal(200, up.Status);
        Assert.Equal(("1.1.0", "1.0.0"), (up["version"].GetValue<string>(), up["previousVersion"].GetValue<string>()));
        Assert.Equal("1.1.0", (await A.Get("/themes/harbor"))["version"].GetValue<string>());
        var older = await Upload("/themes/upload?replace=1", Pack("harbor", WithVersion("1.0.5")));
        Assert.Equal((409, "theme_newer"), (older.Status, older.Code));
        Assert.Equal("1.1.0", (await A.Get("/themes/harbor"))["version"].GetValue<string>());
        var down = await Upload("/themes/upload?replace=1&downgrade=1", Pack("harbor", WithVersion("1.0.5")));
        Assert.Equal((200, "1.0.5"), (down.Status, down["version"].GetValue<string>()));
        var same = await Upload("/themes/upload?replace=true", Pack("harbor", WithVersion("1.0.5")));
        // the same package again changes nothing
        Assert.Equal((200, true), (same.Status, same["unchanged"].GetValue<bool>()));
        Assert.Equal(1, (await A.Get("/themes"))["total"].GetValue<int>());
    }

    [Fact]
    public async Task ListsPaginatedAsItemsAndTotal_WithQ_ABadPageOrSizeIs400()
    {
        await Start();
        foreach (var id in new[] { "harbor", "lumen", "quill" }) Assert.Equal(201, (await Upload("/themes/upload", Pack(id))).Status);
        var first = await A.Get("/themes?page=1&size=2");
        Assert.Equal(3, first["total"].GetValue<int>());
        Assert.Equal(["harbor", "lumen"], first.Items.Select(t => t!["id"]!.GetValue<string>()));
        Assert.Equal(["quill"], (await A.Get("/themes?page=2&size=2")).Items.Select(t => t!["id"]!.GetValue<string>()));
        var q = await A.Get("/themes?q=QUILL");
        Assert.Equal((1, "quill"), (q["total"].GetValue<int>(), q.Items[0]!["id"]!.GetValue<string>()));
        Assert.Equal(400, (await A.Get("/themes?size=0")).Status);
        Assert.Equal(400, (await A.Get("/themes?page=x")).Status);
    }

    [Fact]
    public async Task RemovesATheme_204_AMissingOneIs404_AThemeASiteUsesIs409ThemeInUseWithTheSites()
    {
        await Start();
        await Upload("/themes/upload", Pack("harbor"));
        await Upload("/themes/upload", Pack("lumen"));
        var site = await A.Site("""{ "name": "Shop", "pathPrefix": "/shop" }""");
        await UseThemeAsync(H, SiteApi.Id(site), "harbor", "3.6.1");
        var used = await A.Delete("/themes/harbor");
        Assert.Equal((409, "theme_in_use"), (used.Status, used.Code));
        Assert.Equal((SiteApi.Id(site), "Shop"), (used["sites"][0]!["id"]!.GetValue<string>(), used["sites"][0]!["name"]!.GetValue<string>()));
        Assert.Equal(1, used["total"].GetValue<int>());
        var shown = await A.Get("/themes/harbor");
        Assert.Equal((SiteApi.Id(site), "Shop", 1), (shown["sites"][0]!["id"]!.GetValue<string>(), shown["sites"][0]!["name"]!.GetValue<string>(), shown["usedBy"].GetValue<int>()));
        Assert.Equal(1, (await A.Get("/themes")).Items.Single(t => t!["id"]!.GetValue<string>() == "harbor")!["usedBy"]!.GetValue<int>());
        Assert.Equal(204, (await A.Delete("/themes/lumen")).Status);
        Assert.Equal(404, (await A.Get("/themes/lumen")).Status);
        Assert.Equal(404, (await A.Delete("/themes/lumen")).Status);
        Assert.Equal("theme_builtin", (await A.Delete("/themes/base")).Code);
    }

    [Fact]
    public async Task AThemeThatDoesNotExist_Is404OnShowFilesAndDownload_AMalformedIdToo()
    {
        await Start();
        foreach (var path in new[] { "/themes/nope", "/themes/nope/download", "/themes/NOPE", "/themes/a%20b", "/themes/nope/sites" })
            Assert.Equal(404, (await A.Get(path)).Status);
    }

    [Fact]
    public async Task TheReservedPrefixesAreTheServersOwn_TheMountsOfThePluginsAreReadFromTheServer()
    {
        await Start(o => o.ServerSegments = () => ["api", "console-x", "shop-api"]);
        var zip = Pack("harbor", (files, _) =>
        {
            var contact = JsonNode.Parse(TextOf(files, "pages/contact.json"))!.AsObject();
            contact["slug"] = "console-x";
            SetText(files, "pages/contact.json", contact.ToJsonString());
            SetText(files, "parts/footer-columns.json", TextOf(files, "parts/footer-columns.json").Replace("https://example.com/harborstudio/instagram", "/shop-api/orders"));
        });
        var check = await Upload("/themes/check", zip);
        Assert.Equal(
            [("pages/contact.json", "reserved_address"), ("parts/footer-columns.json", "reserved_address")],
            check["errors"].AsArray().Select(e => (e!["path"]!.GetValue<string>(), e["code"]!.GetValue<string>())).OrderBy(e => e.Item1, StringComparer.Ordinal));
    }

    [Fact]
    public async Task AnotherPluginsMount_IsReservedWithoutAnyHostList_TheServerSaysWhichSegmentsItAnswers()
    {
        // no ServerSegments: the segments come from the server's own routes (here a route another plugin mounts) and from what a plugin adds (the Console's prefix)
        string console = "console-x";
        await Start(afterRouting: app => app.UseEndpoints(e => e.MapGet("/shop-api/orders", () => "orders")),
            qd: _ => { });
        H.Host.Services.GetRequiredService<Qodalis.Server.Plugins.QdServerMounts>().Add(() => [$"/{console}/admin"]);
        var zip = Pack("harbor", (files, _) =>
        {
            var contact = JsonNode.Parse(TextOf(files, "pages/contact.json"))!.AsObject();
            contact["slug"] = "console-x";
            SetText(files, "pages/contact.json", contact.ToJsonString());
            SetText(files, "parts/footer-columns.json", TextOf(files, "parts/footer-columns.json").Replace("https://example.com/harborstudio/instagram", "/shop-api/orders"));
        });
        var check = await Upload("/themes/check", zip);
        Assert.Equal(
            [("pages/contact.json", "reserved_address"), ("parts/footer-columns.json", "reserved_address")],
            check["errors"].AsArray().Select(e => (e!["path"]!.GetValue<string>(), e["code"]!.GetValue<string>())).OrderBy(e => e.Item1, StringComparer.Ordinal));
        // the other way round: the Console moves, the old prefix is free again at once
        console = "elsewhere";
        var again = await Upload("/themes/check", zip);
        Assert.DoesNotContain(again["errors"].AsArray(), e => e!["path"]!.GetValue<string>() == "pages/contact.json");
        Assert.Contains(again["errors"].AsArray(), e => e!["path"]!.GetValue<string>() == "parts/footer-columns.json");
    }

    [Fact]
    public async Task APackageWhoseAddressOrLinkIsUnderAReservedPrefix_IsRefused_ReservedAddress()
    {
        await Start();
        var page = Pack("harbor", (files, _) =>
        {
            var contact = JsonNode.Parse(TextOf(files, "pages/contact.json"))!.AsObject();
            contact["slug"] = "api";
            SetText(files, "pages/contact.json", contact.ToJsonString());
        });
        var link = Pack("harbor", (files, _) =>
        {
            var text = TextOf(files, "parts/footer-columns.json");
            var first = System.Text.RegularExpressions.Regex.Match(text, "\"url\":\\s*\"[^\"]*\"").Value;
            SetText(files, "parts/footer-columns.json", text.Replace(first, "\"url\": \"/api/v1/qd/users\""));
        });
        foreach (var zip in new[] { page, link })
        {
            var check = await Upload("/themes/check", zip);
            Assert.False(check["ok"].GetValue<bool>());
            Assert.Contains("reserved_address", check["errors"].AsArray().Select(e => e!["code"]!.GetValue<string>()));
            var up = await Upload("/themes/upload", zip);
            Assert.Equal((400, "invalid_package"), (up.Status, up.Code));
        }
    }

    [Fact]
    public async Task ATheme_StoredWithAPageUnderAReservedPrefix_IsRefusedAtUse_409ReservedAddress()
    {
        // stored directly (the install check would have refused it): the second check is what protects the apply of sub-step (d)
        await Start();
        var bytes = Pack("harbor", (files, _) =>
        {
            var contact = JsonNode.Parse(TextOf(files, "pages/contact.json"))!.AsObject();
            contact["slug"] = "api";
            SetText(files, "pages/contact.json", contact.ToJsonString());
        });
        var read = SiteThemeZip.Read(bytes);
        var manifest = ManifestOf(bytes);
        await H.Service.InstallThemeAsync(manifest, read, bytes, SiteCaller.System, new ThemeInstallFlags());
        var ex = await Assert.ThrowsAsync<SiteException>(() => H.Service.ReadThemeJsonAsync("harbor", "pages", "contact"));
        Assert.Equal((409, "reserved_address"), (ex.Status, ex.Code));
        Assert.NotNull(await H.Service.ReadThemeJsonAsync("harbor", "pages", "about"));
        Assert.Null(await H.Service.ReadThemeJsonAsync("harbor", "pages", "no-such-page"));
        Assert.Null(await H.Service.ReadThemeJsonAsync("harbor", "pages", "../theme"));
        // the Console's list shows the page it cannot read by its id
        var shown = await A.Get("/themes/harbor");
        var contact = shown["pagesList"].AsArray().Single(p => p!["id"]!.GetValue<string>() == "contact")!;
        Assert.Equal(("contact", "contact"), (contact["title"]!.GetValue<string>(), contact["slug"]!.GetValue<string>()));
    }

    [Fact]
    public async Task TheSameIdAndVersion_TheSameBytesAreANoOp_OtherBytesAre409ThemeVersionExists_ANewerVersionReplaces()
    {
        await Start();
        Task<Res> Up(byte[] zip) => Upload("/themes/upload?replace=1", zip);
        Assert.Equal(201, (await Upload("/themes/upload", Pack("harbor"))).Status);
        var same = await Up(Pack("harbor"));
        Assert.Equal((200, true), (same.Status, same["unchanged"].GetValue<bool>()));
        var other = await Up(Pack("harbor", (files, _) => files.Add(ThemePackageFile.OfText("css/extra.css", "/* more */"))));
        Assert.Equal((409, "theme_version_exists"), (other.Status, other.Code));
        var newer = await Up(Pack("harbor", WithVersion("99.0.0")));
        Assert.Equal((200, "99.0.0"), (newer.Status, newer["version"].GetValue<string>()));
        // the list of the sites that use a theme is a page of its own; the item carries the first ten and the count
        var site = await A.Site("""{ "pathPrefix": "/demo" }""");
        await UseThemeAsync(H, SiteApi.Id(site), "harbor", "99.0.0");
        var shown = await A.Get("/themes/harbor");
        Assert.Equal((1, SiteApi.Id(site)), (shown["usedBy"].GetValue<int>(), shown["sites"][0]!["id"]!.GetValue<string>()));
        var paged = await A.Get("/themes/harbor/sites?page=1&size=1");
        Assert.Equal((1, SiteApi.Id(site)), (paged["total"].GetValue<int>(), paged.Items[0]!["id"]!.GetValue<string>()));
        var inUse = await A.Delete("/themes/harbor");
        Assert.Equal((409, "theme_in_use", 1), (inUse.Status, inUse.Code, inUse["total"].GetValue<int>()));
        // downloading packs the stored files again: a theme the engine accepts, with the same id and version
        var dl = await GetRawAsync(A, "/themes/harbor/download");
        Assert.Equal((200, "PK"), (dl.Status, Encoding.Latin1.GetString(dl.Bytes, 0, 2)));
        var checkedAgain = await Upload("/themes/check", dl.Bytes);
        Assert.Equal((true, "harbor", "99.0.0"), (checkedAgain["ok"].GetValue<bool>(), checkedAgain["manifest"]["id"]!.GetValue<string>(), checkedAgain["manifest"]["version"]!.GetValue<string>()));
    }

    [Fact]
    public async Task APackageOver20Mb_Is413TooLarge_AndInstallsNothing()
    {
        await Start();
        var oversized = new byte[SiteService.MaxThemeUploadBytes + 1];
        var res = await Upload("/themes/upload", oversized);
        Assert.Equal(Res.Err(413, "too_large", "file"), res.Error);
        Assert.Equal(0, (await A.Get("/themes"))["total"].GetValue<int>());
    }

    [Fact]
    public async Task InstallStoresEveryFileWithItsTypeSizeAndHash()
    {
        await Start();
        var zip = Pack("lumen");
        await Upload("/themes/upload", zip);
        var stored = await H.Service.Store.ReadThemeFilesAsync("lumen");
        var packed = SiteThemeZip.Read(zip);
        Assert.Equal(packed.Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal), stored.Select(f => f.Path));
        foreach (var file in stored)
        {
            var source = packed.Single(f => f.Path == file.Path).Bytes!;
            Assert.Equal(source.Length, file.Size);
            Assert.Equal(source, Convert.FromBase64String(file.Content));
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source)).ToLowerInvariant(), file.Hash);
            Assert.Equal(SiteService.ThemeContentType(file.Path), file.ContentType);
        }
        var record = (await H.Service.Store.GetThemeAsync("lumen"))!;
        Assert.Equal(zip.Length, record.Size);
        Assert.Equal("sha512-" + Convert.ToBase64String(System.Security.Cryptography.SHA512.HashData(zip)), record.Integrity);
        Assert.Equal(ThemeSources.Upload, record.Source);
        Assert.Null(record.Package);
        Assert.Null(record.InstalledBy);
    }
}

public sealed class SiteThemeInstallMemoryTests() : SiteThemeInstallTests(SiteStoreKind.Memory);

public sealed class SiteThemeInstallSqliteTests() : SiteThemeInstallTests(SiteStoreKind.Sqlite);

/// <summary>The <c>themeScripts</c> policy (port of "themes: the themeScripts policy"; the preview cases belong to sub-step (e)).</summary>
public sealed class SiteThemeScriptsPolicyTests : SiteTestBase
{
    public SiteThemeScriptsPolicyTests() : base(SiteStoreKind.Memory) { }

    [Fact]
    public async Task Deny_TheInstallSaysTheScriptsDoNotRun_ScriptsActiveIsFalse_ThePackageIsUnchanged()
    {
        await Start(o => o.ThemeScripts = "deny");
        var bytes = Pack("harbor");
        var res = await UploadAsync(A, "/themes/upload", bytes);
        Assert.Equal(201, res.Status);
        Assert.True(res["hasScripts"].GetValue<bool>());
        Assert.False(res["scriptsActive"].GetValue<bool>());
        Assert.Matches("themeScripts: deny", res["notes"][0]!.GetValue<string>());
        var download = await GetRawAsync(A, "/themes/harbor/download");
        Assert.Equal(SiteThemeZip.Read(bytes).Select(f => (f.Path, Convert.ToHexString(f.Bytes!))).OrderBy(f => f.Path, StringComparer.Ordinal),
            SiteThemeZip.Read(download.Bytes).Select(f => (f.Path, Convert.ToHexString(f.Bytes!))).OrderBy(f => f.Path, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Official_AnUploadedThemeWithScriptsDoesNotRunThem()
    {
        await Start(o => o.ThemeScripts = "official");
        var res = await UploadAsync(A, "/themes/upload", Pack("harbor"));
        Assert.False(res["scriptsActive"].GetValue<bool>());
    }

    [Fact]
    public async Task Allow_TheDefault_TheScriptsRun_AndATextThemeHasNoNote()
    {
        await Start();
        var res = await UploadAsync(A, "/themes/upload", Pack("harbor"));
        Assert.True(res["scriptsActive"].GetValue<bool>());
        Assert.Null(res.Body!["notes"]);
    }
}

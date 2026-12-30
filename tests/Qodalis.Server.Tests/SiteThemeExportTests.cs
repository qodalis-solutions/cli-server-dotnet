using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteThemeFixtures;

namespace Qodalis.Server.Tests;

/// <summary>The pure rules of an export (the ids and the cover).</summary>
public sealed class SiteThemeExportRulesTests
{
    [Fact]
    public void UniqueIds_AreLowerCaseSlugs_WithANumberWhenTaken_AndAFallbackForAnEmptyName()
    {
        Assert.Equal(["about-us", "about-us-2", "section", "cafe"], SiteThemeExport.UniqueIds(["About us!", "about  US", "***", "Caf\u00e9"], "section"));
        Assert.Equal(37, SiteThemeExport.UniqueIds([new string('a', 100)], "x")[0].Length);
    }

    [Fact]
    public void CoverPng_IsA1600x1000PngInTheColoursOfTheTokens()
    {
        var png = SiteThemeExport.CoverPng((JsonObject)JsonNode.Parse("""{ "colors": { "background": "#ffffff", "primary": "#ff0000" } }""")!);
        Assert.Equal([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a], png[..8]);
        Assert.Equal((1600, 1000), (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20))));
        Assert.Equal(SiteMediaType.Png, SiteMediaType.Sniff(png));
    }
}

/// <summary>A site as a theme package, on every store (port of <c>site-themes-export.test.ts</c>; the audit entry <c>site.theme.export</c> is sub-step f).</summary>
public abstract class SiteThemeExportTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private async Task<SiteApi> StartWithHarbor()
    {
        await Start();
        await UploadAsync(A, "/themes/upload", Pack("harbor"));
        return A;
    }

    private static string Id(JsonNode node, string name = "id") => node[name]!.GetValue<string>();

    private static List<ThemePackageFile> Files(Res download) => SiteThemeZip.Read(download.Bytes).ToList();

    private static JsonNode Json(List<ThemePackageFile> files, string path) => JsonNode.Parse(TextOf(files, path))!;

    [Fact]
    public async Task ExportsTokensHeaderAndFooter_TheChosenPagesAndTheirPictures_ThePackageIsAcceptedAgain_AndKeepsTheThemeTheSiteWasOn()
    {
        await StartWithHarbor();
        var site = await A.Site();
        var menu = (await A.Post($"/sites/{Id(site)}/menus", new { name = "Main", items = Array.Empty<object>() })).Body!;
        await A.Put($"/sites/{Id(site)}", new { headerMenuId = Id(menu) });
        await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", scheme = "pine" });
        var pic = (await A.Upload(Id(site), SiteTestHost.Png, "logo.png", new() { ["alt"] = "The logo" })).Body!;
        var about = await A.Page(Id(site), $$"""{ "title": "About us", "document": { "version": 1, "blocks": [{ "id": "i1", "type": "image", "settings": { "image": "{{Id(pic)}}" } }, { "id": "r1", "type": "richText", "settings": { "body": "Hello" } }] } }""");

        var res = await A.Post($"/sites/{Id(site)}/theme/export", new { id = "my-look", name = "My look", version = "1.0.0", author = "Me", description = "Mine", pages = new[] { Id(site, "homePageId"), Id(about) } });
        Assert.Equal((201, null), (res.Status, res.Code));
        res.Body.AssertHolds("""{ "id": "my-look", "source": "export", "version": "1.0.0", "hasScripts": true, "builtin": false }""");

        var download = await GetRawAsync(A, "/themes/my-look/download");
        var files = Files(download);
        var names = files.Select(f => f.Path).ToList();
        foreach (var expected in new[] { "theme.json", "package.json", "screenshots/cover.png", "parts/header.json", "parts/footer.json", "pages/home.json", "pages/about-us.json", "assets/logo.png", "js/harbor.js", "css/harbor.css", "blocks/hours.html" })
            Assert.Contains(expected, names);
        var manifest = Json(files, "theme.json");
        Assert.Matches(@"^\^\d+\.\d+\.0$", manifest["engine"]!.GetValue<string>());
        manifest.AssertHolds("""{ "id": "my-look", "defaults": { "header": "header", "footer": "footer", "home": "home" }, "pages": ["home", "about-us"] }""");
        Assert.Equal("#1f5a47", manifest["tokens"]!["colors"]!["primary"]!.GetValue<string>());
        // the own blocks of the theme the site was on keep working, under the id of the copy
        Assert.Contains("my-look:hours", manifest["blocks"]!.AsArray().Select(b => b!["type"]!.GetValue<string>()));
        // the picture is a package file with its alt text next to the field; the page link and the menu are the package's
        var page = Json(files, "pages/about-us.json");
        page["document"]!["blocks"]![0]!["settings"].AssertHolds("""{ "image": "assets/logo.png", "imageAlt": "The logo" }""");
        Assert.Contains("\"menu\":\"header\"", Json(files, "parts/header.json").ToJsonString());

        // an export is a package like any other: the same bytes go through the upload (replace: it is installed already)
        var again = await UploadAsync(A, "/themes/upload?replace=1", download.Bytes);
        Assert.Equal((200, "my-look"), (again.Status, again.Id));
        // and can start a site
        var fresh = await A.Post("/sites", new { name = "Copy", pathPrefix = "/copy", themeId = "my-look", pages = new[] { "home", "about-us" } });
        Assert.Equal((201, null), (fresh.Status, fresh.Code));
    }

    [Fact]
    public async Task TheFontsTheSiteUploadedTravelWithTheTheme_FontIncludedLicenceOptional_ASharedBlockIsReplacedByACopyOfItsPart()
    {
        await StartWithHarbor();
        var site = await A.Site();
        byte[] woff2 = [.. Encoding.ASCII.GetBytes("wOF2"), .. new byte[60]];
        var fontRes = await A.Upload(Id(site), woff2, "brand.woff2", new() { ["alt"] = "" });
        Assert.Equal(201, fontRes.Status);
        var theme = (JsonObject)(await A.Get($"/sites/{Id(site)}")).Body!["theme"]!.DeepClone();
        theme["fontBody"] = "custom:brand";
        theme["fonts"] = JsonNode.Parse($$"""{ "custom": [{ "id": "brand", "family": "Brand Sans", "media": "{{Id(fontRes.Body!)}}", "weight": 400 }] }""");
        Assert.Equal(200, (await A.Put($"/sites/{Id(site)}", new { theme })).Status);
        var shared = (await A.Post($"/sites/{Id(site)}/parts", new { kind = "shared", name = "Promo", document = JsonNode.Parse("""{ "version": 1, "blocks": [{ "id": "p1", "type": "richText", "settings": { "body": "Promo text" } }] }""") })).Body!;
        var page = await A.Page(Id(site), $$"""{ "title": "Landing", "document": { "version": 1, "blocks": [{ "id": "s1", "type": "shared", "settings": { "part": "{{Id(shared)}}" } }, { "id": "s2", "type": "shared", "settings": { "part": "{{Id(shared)}}" } }] } }""");

        var res = await A.Post($"/sites/{Id(site)}/theme/export", new { id = "with-font", name = "With font", version = "1.0.0", author = "Me", pages = new[] { Id(page) }, licence = "OFL 1.1 - the font may be redistributed." });
        Assert.Equal((201, null), (res.Status, res.Code));
        var codes = res["warnings"].AsArray().Select(w => w!["code"]!.GetValue<string>()).ToList();
        Assert.Contains("font_included", codes);
        Assert.Contains("shared_inlined", codes);
        Assert.Matches(@"This theme includes the font Brand Sans\. Make sure its licence allows redistribution", res["warnings"].AsArray().Single(w => w!["code"]!.GetValue<string>() == "font_included")!["message"]!.GetValue<string>());
        var files = Files(await GetRawAsync(A, "/themes/with-font/download"));
        var names = files.Select(f => f.Path).ToList();
        foreach (var expected in new[] { "fonts/site-brand.woff2", "css/site-fonts.css", "licenses/site-brand.txt" }) Assert.Contains(expected, names);
        Assert.Contains("--qs-font-body: \"Brand Sans\"", TextOf(files, "css/site-fonts.css"));
        var manifest = Json(files, "theme.json");
        Assert.True(manifest["fonts"]!.AsArray().Any(f => f.Same("""{ "family": "Brand Sans", "file": "fonts/site-brand.woff2", "weight": "400", "style": "normal" }""")));
        Assert.Contains("css/site-fonts.css", manifest["css"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Null(manifest["tokens"]!["fonts"]);
        var blocks = Json(files, "pages/landing.json")["document"]!["blocks"]!.AsArray();
        Assert.Equal(["richText", "richText"], blocks.Select(b => b!["type"]!.GetValue<string>()));
        Assert.Equal(2, blocks.Select(b => b!["id"]!.GetValue<string>()).Distinct().Count());
        // and without a licence text the export still works
        var again = await A.Post($"/sites/{Id(site)}/theme/export", new { id = "with-font-2", name = "With font 2", version = "1.0.0", author = "Me", pages = new[] { Id(page) } });
        Assert.Equal(201, again.Status);
    }

    [Fact]
    public async Task ASiteOnTheBuiltInLookExportsWithAGeneratedCover_TheIdMustBeFree409UnlessReplace_BadInputIs400()
    {
        await StartWithHarbor();
        var site = await A.Site();
        var ok = await A.Post($"/sites/{Id(site)}/theme/export", new { id = "plain", name = "Plain", version = "0.1.0", author = "Me" });
        Assert.Equal((201, null), (ok.Status, ok.Code));
        Assert.False(ok["hasScripts"].GetValue<bool>());
        var again = await A.Post($"/sites/{Id(site)}/theme/export", new { id = "plain", name = "Plain", version = "0.1.0", author = "Me" });
        Assert.Equal((409, "theme_exists"), (again.Status, again.Code));
        var replaced = await A.Post($"/sites/{Id(site)}/theme/export", new { id = "plain", name = "Plain", version = "0.1.1", author = "Me", replace = true });
        Assert.Equal((200, "0.1.1"), (replaced.Status, replaced["version"].GetValue<string>()));
        var cases = new (JsonObject Body, string Field)[]
        {
            (new() { ["id"] = "Bad Id" }, "id"), (new() { ["id"] = "base" }, "id"), (new() { ["id"] = "ok-id", ["version"] = "1" }, "version"), (new() { ["id"] = "ok-id", ["pages"] = new JsonArray("nope") }, "pages"),
        };
        foreach (var (extra, field) in cases)
        {
            var body = new JsonObject { ["name"] = "X", ["version"] = "1.0.0", ["author"] = "Me" };
            foreach (var (k, v) in extra) body[k] = v?.DeepClone();
            var res = await A.Post($"/sites/{Id(site)}/theme/export", body);
            Assert.Equal((400, field), (res.Status, res.Field));
        }
    }

    [Fact]
    public async Task AnExportDoesNotCarryTheThingsAThemeIsNot_FormsFormValuesAndMenusOfOtherNames()
    {
        await StartWithHarbor();
        var site = await A.Site();
        var form = (await A.Form(Id(site), null, "Contact"));
        var other = (await A.Post($"/sites/{Id(site)}/menus", new { name = "Other", items = Array.Empty<object>() })).Body!;
        var page = await A.Page(Id(site), $$"""{ "title": "Talk", "document": { "version": 1, "blocks": [{ "id": "f1", "type": "form", "settings": { "form": "{{Id(form)}}" } }, { "id": "m1", "type": "menu", "settings": { "menu": "{{Id(other)}}" } }] } }""");
        var res = await A.Post($"/sites/{Id(site)}/theme/export", new { id = "talk", name = "Talk", version = "1.0.0", author = "Me", pages = new[] { Id(page) } });
        Assert.Equal(201, res.Status);
        Assert.Contains(res["warnings"].AsArray(), w => w!["code"]!.GetValue<string>() == "menu_left_out");
        var blocks = Json(Files(await GetRawAsync(A, "/themes/talk/download")), "pages/talk.json")["document"]!["blocks"]!.AsArray();
        Assert.Equal(["form"], blocks.Select(b => b!["type"]!.GetValue<string>()));
        Assert.Null(blocks[0]!["settings"]!["form"]);
    }
}

public sealed class SiteThemeExportMemoryTests() : SiteThemeExportTests(SiteStoreKind.Memory);

public sealed class SiteThemeExportSqliteTests() : SiteThemeExportTests(SiteStoreKind.Sqlite);

using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Site;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;
using static Qodalis.Server.Tests.SiteThemeFixtures;

namespace Qodalis.Server.Tests;

/// <summary>
/// Blocks from other plugins (block packs, port of <c>site-block-packs.test.ts</c>): registering and refusing a pack, who may register what, the list and files routes, the catalogue, the bundle, the scripts a client build may hold, the
/// page policy of every mix of scripts (the truth table of the Node plugin's <c>CHOICES.md</c>), switching a pack off, the warning for a sandboxed page, the trust of a theme script decided by the build, the commands and the MCP tools.
/// This server never renders, so a build is hand-made from the bundle.
/// </summary>
public abstract class SiteBlockPacksTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private static string Hash20(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..20];

    private const string ShopScript = "window.__shop = 1;";
    private const string ShopCss = ".shop-grid{display:grid}";
    private const string Template = "<section class=\"shop-grid\"><h2>{{title}}</h2></section>";

    private static JsonObject Block(string id) => new()
    {
        ["type"] = $"{id}:grid", ["name"] = "Grid", ["category"] = "Shop", ["template"] = "blocks/grid.html",
        ["fields"] = new JsonArray(new JsonObject { ["name"] = "title", ["label"] = "Title", ["type"] = "string" }),
    };

    private static JsonObject Shop(string id = "shop", string script = ShopScript, bool routes = true) => new()
    {
        ["id"] = id, ["name"] = "Shop", ["blocks"] = new JsonArray(Block(id)),
        ["css"] = new JsonArray("css/shop.css"), ["js"] = new JsonArray("js/shop.js"),
        ["files"] = new JsonArray(
            new JsonObject { ["path"] = "blocks/grid.html", ["content"] = Template },
            new JsonObject { ["path"] = "css/shop.css", ["content"] = ShopCss },
            new JsonObject { ["path"] = "js/shop.js", ["content"] = script }),
        ["publicRoutes"] = routes ? new JsonArray($"/api/qd/{id}/public/") : null,
    };

    private SiteBlockPacks Blocks => H.Service.Blocks;

    private void MustRegister(JsonObject pack, string? plugin = null)
    {
        var result = Blocks.Register(pack, plugin);
        Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => $"{e.Path}/{e.Code}: {e.Message}")));
    }

    /// <summary>A site on <c>/demo</c> with a page <c>/shop</c> that uses the block of the pack (register it first: the catalogue validates the block).</summary>
    private async Task<(string SiteId, string Home, string ShopId)> ShopSite(Action<SiteOptions>? options = null, bool register = true, string? json = null)
    {
        await Start(options);
        if (register) MustRegister(Shop());
        var site = await A.Site(json ?? """{ "pathPrefix": "/demo" }""");
        var page = await A.Post($"/sites/{Id(site)}/pages", new JsonObject
        {
            ["title"] = "Shop", ["slug"] = "shop",
            ["document"] = new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray(new JsonObject { ["id"] = "g1", ["type"] = "shop:grid", ["settings"] = new JsonObject { ["title"] = "Shelf" } }) },
        });
        Assert.Equal(201, page.Status);
        return (Id(site), Id(site, "homePageId"), page.Id);
    }

    /// <summary>The files of a build of the bundle with the pack's stylesheet and script linked by the page <c>/shop</c> only.</summary>
    private static (JsonArray Files, JsonArray Routes, string Script) PackBuild(JsonNode bundle, string prefix = "/demo", string pack = "shop", string body = ShopScript)
    {
        var (files, routes) = SiteApi.Build(bundle);
        var script = $"/assets/pack.{pack}.{Hash20(body)}.js";
        var css = $"/assets/pack.{pack}.{Hash20(ShopCss)}.css";
        files.Add(new JsonObject { ["path"] = script, ["contentType"] = "text/javascript", ["content"] = body });
        files.Add(new JsonObject { ["path"] = css, ["contentType"] = "text/css", ["content"] = ShopCss });
        var page = files.First(f => f!["path"]!.GetValue<string>() == "/shop")!;
        page["content"] = page["content"]!.GetValue<string>().Replace("</head>", $"<link rel=\"stylesheet\" href=\"{prefix}{css}\"><script src=\"{prefix}{script}\" defer></script></head>");
        return (files, routes, script);
    }

    private async Task<Res> SendPack(string siteId, string home, string shopId, Action<JsonArray, JsonArray>? change = null, string prefix = "/demo")
    {
        var made = await A.BundleOf(siteId, [home, shopId]);
        var (files, routes, _) = PackBuild(made["bundle"]!, prefix);
        change?.Invoke(files, routes);
        return await A.Post($"/sites/{siteId}/versions", new JsonObject
        {
            ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(JsonValue.Create(home), JsonValue.Create(shopId)), ["unpublish"] = new JsonArray(), ["files"] = files, ["routes"] = routes,
        });
    }

    private static string Csp(Res res) => res.Header("Content-Security-Policy") ?? "";

    private static string PackScriptOf(Res page) => System.Text.RegularExpressions.Regex.Matches(page.Text, "<script src=\"([^\"]+)\"").Select(m => m.Groups[1].Value).First(s => s.Contains("pack.shop.", StringComparison.Ordinal));

    // ---------------------------------------------------------------- registering

    [Fact]
    public async Task AGoodPackIsHeld_Listed_Paged_AndItsStylesheetAndScriptAreServedAndNothingElse()
    {
        await Start();
        MustRegister(Shop());
        var list = await A.Get("/block-packs");
        Assert.Equal(200, list.Status);
        list.Body.AssertHolds("""{ "total": 1, "items": [{ "id": "shop", "name": "Shop", "scripts": true, "publicRoutes": ["/api/qd/shop/public/"], "plugin": "shop", "disabled": false, "blocks": [{ "type": "shop:grid", "needsStorage": false }] }] }""");
        Assert.Empty((await A.Get("/block-packs?size=1&page=2")).Items);
        Assert.Equal("shop", (await A.Get("/block-packs/shop")).Body!["id"]!.GetValue<string>());
        var css = await A.Get("/block-packs/shop/files/css/shop.css");
        Assert.Equal((200, "text/css; charset=utf-8", "nosniff"), (css.Status, css.Header("Content-Type"), css.Header("X-Content-Type-Options")));
        Assert.Equal("sandbox; default-src 'none'; style-src 'unsafe-inline'", css.Header("Content-Security-Policy"));
        Assert.Equal(200, (await A.Get("/block-packs/shop/files/js/shop.js")).Status);
        Assert.Equal(404, (await A.Get("/block-packs/shop/files/blocks/grid.html")).Status);
        Assert.Equal(404, (await A.Get("/block-packs/nope")).Status);
        Assert.Equal(404, (await A.Get("/block-packs/shop/files/css/none.css")).Status);
        var etag = css.Header("ETag")!;
        Assert.Equal(304, (await A.SendAsync(HttpMethod.Get, SiteTestHost.Admin + "/block-packs/shop/files/css/shop.css", null, null, r => r.Headers.TryAddWithoutValidation("If-None-Match", etag))).Status);
        // the pack is a copy of what the plugin gave; the same id again replaces it
        var mine = Shop();
        Blocks.Register(mine);
        mine["name"] = "Changed afterwards";
        Assert.Equal("Shop", (await A.Get("/block-packs/shop")).Body!["name"]!.GetValue<string>());
        Assert.True(Blocks.Unregister("shop"));
        Assert.False(Blocks.Unregister("shop"));
        Assert.Equal(0, (await A.Get("/block-packs")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task ABadPackIsRefusedWithItsErrors_AWarningInTheLog_AndNeverThrows()
    {
        await Start();
        var warnings = new List<string>();
        Blocks.Warn = warnings.Add;
        var bad = Shop();
        bad["files"] = new JsonArray(new JsonObject { ["path"] = "blocks/grid.html", ["content"] = "<script>x</script>" }, new JsonObject { ["path"] = "css/shop.css", ["content"] = "@import \"x\";" }, new JsonObject { ["path"] = "js/shop.js", ["content"] = "" });
        var refused = Blocks.Register(bad);
        Assert.False(refused.Ok);
        Assert.Contains(refused.Errors, e => e.Code == "forbidden_element");
        Assert.Contains(refused.Errors, e => e.Code == "css_import");
        Assert.Contains(warnings, w => w.Contains("block pack shop was refused", StringComparison.Ordinal));
        Assert.False(Blocks.Register(Shop("Shop!")).Ok);
        Assert.False(Blocks.Register(null!).Ok);
        var notBase64 = Shop();
        notBase64["files"] = new JsonArray(new JsonObject { ["path"] = "blocks/grid.html", ["base64"] = "***" });
        Assert.False(Blocks.Register(notBase64).Ok);
        Assert.Equal(0, (await A.Get("/block-packs")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task PublicRoutesAreUnderThePluginsOwnPublicPrefix_ThePackIdIsThePluginIdOrStartsWithIt_AnotherPluginNeverReplacesAPack()
    {
        await Start();
        string[][] bad = [["/api/qd/fs/"], ["/api/qd/site/public/"], ["/api/qd/shop/other/"], ["/api/qd/shop/public/../x"], ["/api/qd/shop/public/*"], ["/api/qd/shop/public/?x=1"], [.. Enumerable.Range(0, 9).Select(i => $"/api/qd/shop/public/r{i}")]];
        foreach (var routes in bad)
        {
            var pack = Shop();
            pack["publicRoutes"] = new JsonArray(routes.Select(r => (JsonNode?)r).ToArray());
            Assert.False(Blocks.Register(pack).Ok, routes[0]);
        }
        var good = Shop();
        good["publicRoutes"] = new JsonArray("/api/qd/shop/public/", "/api/qd/shop/public/cart");
        MustRegister(good);
        MustRegister(Shop("shop-extra", routes: false), "shop");
        Assert.Equal("invalid_pack_id", Blocks.Register(Shop("other", routes: false), "shop").Errors[0].Code);
        Assert.Equal("invalid_pack_id", Blocks.Register(Shop(), "shop-clone").Errors[0].Code);
        // `shop-extra` is held for `shop`: the plugin `shop-extra` has the right id but not the pack
        Assert.Equal("pack_id_taken", Blocks.Register(Shop("shop-extra", routes: false), "shop-extra").Errors[0].Code);
        Assert.True(Blocks.Unregister("shop-extra"));
    }

    [Fact]
    public async Task AnotherPluginCannotTakeAPackIdThatIsHeld_AndAPackAndAThemeNeverShareAnId_InEitherOrder()
    {
        await Start();
        MustRegister(Shop("shop-a", routes: false), "shop");
        // `shop-a` is held for the plugin `shop`: the plugin `shop-a` has the right id but not the pack
        var taken = Blocks.Register(Shop("shop-a", routes: false), "shop-a");
        Assert.True(taken.Ok is false && taken.Errors[0].Code == "pack_id_taken");
        // a theme that is installed: a pack cannot have its id
        var installed = await UploadAsync(A, "/themes/upload", Pack("harbor"));
        Assert.Equal(201, installed.Status);
        var harbor = Blocks.Register(Shop("harbor", routes: false));
        Assert.Equal("pack_id_is_theme", harbor.Errors[0].Code);
        // and a theme cannot take the id of a registered pack
        MustRegister(Shop("lumen", routes: false));
        var clash = await UploadAsync(A, "/themes/upload", Pack("lumen"));
        Assert.Equal((409, "pack_id"), (clash.Status, clash.Code));
    }

    [Fact]
    public async Task ARegisteredPlugin_NeedsTheCapabilityItDeclared_SiteBlocks_AndVisitorScriptsForAPackWithScripts_APluginTheLoaderDidNotLoadIsNotChecked()
    {
        await Start();
        var declared = new Dictionary<string, IReadOnlyList<string>?>
        {
            ["shopa"] = ["site-blocks"], ["shopb"] = [], ["shopc"] = ["site-blocks", "visitor-scripts"],
        };
        Blocks.CapabilitiesOf = plugin => declared.GetValueOrDefault(plugin);
        var noScripts = Blocks.Register(Shop("shopa", routes: false));
        Assert.Equal(("capability_missing", false), (noScripts.Errors[0].Code, noScripts.Ok));
        Assert.Contains("visitor-scripts", noScripts.Errors[0].Message);
        var none = Shop("shopb", routes: false);
        none["js"] = null;
        none["files"] = new JsonArray(new JsonObject { ["path"] = "blocks/grid.html", ["content"] = Template }, new JsonObject { ["path"] = "css/shop.css", ["content"] = ShopCss });
        Assert.Contains("site-blocks", Blocks.Register(none).Errors[0].Message);
        var ok = Shop("shopc", routes: false);
        MustRegister(ok);
        // a pack without scripts needs site-blocks only
        var plain = Shop("shopa", routes: false);
        plain["js"] = null;
        plain["files"] = new JsonArray(new JsonObject { ["path"] = "blocks/grid.html", ["content"] = Template }, new JsonObject { ["path"] = "css/shop.css", ["content"] = ShopCss });
        MustRegister(plain);
        // the host's own code (a plugin the loader did not load) is not checked
        MustRegister(Shop("other", routes: false));
        Assert.Equal([true, false, true], [Blocks.Has("shopc"), Blocks.Has("shopb"), Blocks.Has("other")]);
    }

    [Fact]
    public async Task TheBlocksServiceIsSharedAsSiteBlocks_ForAPluginThatKnowsOnlyTheAbstraction()
    {
        await Start();
        var shared = H.Host.Services.GetRequiredService<Qodalis.Server.Plugins.QdPluginServices>().Get<ISiteBlocks>(SiteBlocksConstants.Service);
        Assert.NotNull(shared);
        Assert.NotSame(Blocks, shared);
        Assert.False((object)shared! is SiteBlockPacks);
        Assert.True(shared!.Register(Shop()).Ok);
        Assert.True(shared.Has("shop"));
        Assert.False(await shared.OriginAllowedAsync("https://nobody.example"));
    }

    // ---------------------------------------------------------------- catalogue and bundle

    [Fact]
    public async Task TheCatalogueOfASiteHasThePackBlocksUnderThePackName_ThePlainCatalogueDoesNot_ANewPackShowsAtOnce()
    {
        await Start();
        var site = await A.Site();
        Assert.DoesNotContain((await A.Get($"/catalog?site={Id(site)}")).Body!["blocks"]!.AsArray(), b => b!["type"]!.GetValue<string>() == "shop:grid");
        Blocks.Register(Shop());
        var catalog = (await A.Get($"/catalog?site={Id(site)}")).Body!;
        var block = catalog["blocks"]!.AsArray().Single(b => b!["type"]!.GetValue<string>() == "shop:grid")!;
        Assert.Equal(("shop", "Shop", "pack"), (block["pack"]!["id"]!.GetValue<string>(), block["pack"]!["name"]!.GetValue<string>(), block["source"]!["kind"]!.GetValue<string>()));
        Assert.Null(catalog["blocks"]!.AsArray().Single(b => b!["type"]!.GetValue<string>() == "hero")!["pack"]);
        Assert.DoesNotContain((await A.Get("/catalog")).Body!["blocks"]!.AsArray(), b => b!["type"]!.GetValue<string>() == "shop:grid");
    }

    [Fact]
    public async Task TheBundleCarriesThePacksThatAreOn_AsTheyAre_AndTheStampFollowsThem()
    {
        var (siteId, home, shopId) = await ShopSite();
        var first = await A.BundleOf(siteId, [home, shopId]);
        var pack = first["bundle"]!["packs"]!.AsArray().Single()!;
        Assert.Equal(("shop", "Shop"), (pack["id"]!.GetValue<string>(), pack["name"]!.GetValue<string>()));
        Assert.Contains(pack["files"]!.AsArray(), f => f!["path"]!.GetValue<string>() == "js/shop.js" && f["content"]!.GetValue<string>() == ShopScript);
        Assert.Equal(["/api/qd/shop/public/"], pack["publicRoutes"]!.AsArray().Select(r => r!.GetValue<string>()).ToArray());
        // another script: another stamp (the bundle changed)
        Blocks.Register(Shop(script: "window.__shop = 2;"));
        Assert.NotEqual(first["stamp"]!.GetValue<string>(), (await A.BundleOf(siteId, [home, shopId]))["stamp"]!.GetValue<string>());
        // a pack that is gone is not in the bundle
        Blocks.Unregister("shop");
        Assert.Null((await A.BundleOf(siteId, [home]))["bundle"]!["packs"]);
    }

    [Fact]
    public async Task ABuildWithAPackScriptIsAccepted_TheScriptIsOneTheServerKnows_ADifferentBodyOrAnInventedHashIsRefused()
    {
        var (siteId, home, shopId) = await ShopSite();
        var ok = await SendPack(siteId, home, shopId);
        Assert.Equal((201, null), (ok.Status, ok.Code));
        Assert.Contains("pack.shop.", (await A.Fetch("/demo/shop")).Text);
        var swapped = await SendPack(siteId, home, shopId, (files, _) => files.First(f => f!["path"]!.GetValue<string>().EndsWith(".js", StringComparison.Ordinal))!["content"] = "evil()");
        Assert.Equal((400, "script_unknown"), (swapped.Status, swapped.Code));
        var forged = await SendPack(siteId, home, shopId, (files, _) => files.Add(new JsonObject { ["path"] = "/assets/pack.shop.0123456789abcdef0123.js", ["contentType"] = "text/javascript", ["content"] = "evil()" }));
        Assert.Equal((400, "script_unknown"), (forged.Status, forged.Code));
        // a pack that is not registered has no script the server knows
        Blocks.Unregister("shop");
        var gone = await SendPack(siteId, home, shopId);
        Assert.Equal(400, gone.Status);
    }

    // ---------------------------------------------------------------- the page policy

    [Fact]
    public async Task APageThatLinksAPackScript_HasNoSandbox_TheExactScript_AndTheRoutesOfThePackAndOfTheSiteNotSelf_AnotherPageKeepsThePlainPolicy()
    {
        var (siteId, home, shopId) = await ShopSite();
        Assert.Equal(201, (await SendPack(siteId, home, shopId)).Status);
        var shop = await A.Fetch("/demo/shop");
        var script = PackScriptOf(shop);
        var csp = Csp(shop);
        Assert.DoesNotContain("sandbox", csp);
        Assert.Contains($"{script};", csp);
        Assert.Matches(@"connect-src http://[^ ]+/api/qd/site/public/ http://[^ ]+/api/qd/shop/public/", csp);
        Assert.DoesNotMatch(@"connect-src[^;]*'self'", csp);
        var file = await A.Fetch(script);
        Assert.Equal(200, file.Status);
        Assert.Contains("__shop", file.Text);
        Assert.Equal(SiteServing.Csp, Csp(await A.Fetch("/demo")));
    }

    [Fact]
    public async Task APackThatIsGone_OrSwitchedOff_OrReplacedByAnotherScript_IsNotAllowedAnyMore_AndOnAgainBringsItBack()
    {
        var (siteId, home, shopId) = await ShopSite();
        Assert.Equal(201, (await SendPack(siteId, home, shopId)).Status);
        var script = PackScriptOf(await A.Fetch("/demo/shop"));
        Assert.Contains(script, Csp(await A.Fetch("/demo/shop")));
        // switched off: the list says so, its blocks leave the catalogue, the script is not allowed
        var off = await A.Post("/block-packs/shop/disable");
        Assert.Equal((200, true), (off.Status, off.Body!["disabled"]!.GetValue<bool>()));
        Assert.DoesNotContain(script, Csp(await A.Fetch("/demo/shop")));
        Assert.DoesNotContain((await A.Get($"/catalog?site={siteId}")).Body!["blocks"]!.AsArray(), b => b!["type"]!.GetValue<string>() == "shop:grid");
        Assert.True((await A.Get("/block-packs")).Items[0]!["disabled"]!.GetValue<bool>());
        Assert.Null((await A.BundleOf(siteId, [home]))["bundle"]!["packs"]);
        var on = await A.Post("/block-packs/shop/enable");
        Assert.False(on.Body!["disabled"]!.GetValue<bool>());
        Assert.Contains(script, Csp(await A.Fetch("/demo/shop")));
        Assert.Equal(404, (await A.Post("/block-packs/nope/disable")).Status);
        // replaced by a pack with another script: the older file is not allowed
        Blocks.Register(Shop(script: "window.__shop = 99;"));
        Assert.DoesNotContain(script, Csp(await A.Fetch("/demo/shop")));
        // removed: the stored page still links it, the policy no longer allows it
        Blocks.Register(Shop());
        Assert.Contains(script, Csp(await A.Fetch("/demo/shop")));
        Blocks.Unregister("shop");
        Assert.DoesNotContain(script, Csp(await A.Fetch("/demo/shop")));
    }

    [Fact]
    public async Task PUTDisabled_SwitchesAPackOffAndOn_400WithoutABoolean_404ForAnUnknownPack_AndNeedsSiteAdmin()
    {
        await Start();
        Blocks.Register(Shop());
        Assert.Equal(true, (await A.Put("/block-packs/shop/disabled", new { disabled = true })).Body!["disabled"]!.GetValue<bool>());
        Assert.True(Blocks.IsDisabled("shop"));
        Assert.False((await A.Put("/block-packs/shop/disabled", new { disabled = false })).Body!["disabled"]!.GetValue<bool>());
        Assert.Equal(400, (await A.Put("/block-packs/shop/disabled", new { })).Status);
        Assert.Equal(400, (await A.Put("/block-packs/shop/disabled", new { disabled = "yes" })).Status);
        Assert.Equal(404, (await A.Put("/block-packs/nope/disabled", new { disabled = true })).Status);
    }

    [Fact]
    public async Task OwnerScriptAndPack_NoSandbox_ConnectSrcSelf_BothScriptsAllowed()
    {
        var (siteId, home, shopId) = await ShopSite();
        var code = """{ "scripts": [{ "id": "hello", "name": "Hello", "enabled": true, "kind": "code", "code": "window.__hello = 1;", "placement": "bodyEnd", "pages": "all", "consent": "none" }] }""";
        Assert.Equal(200, (await A.Put($"/sites/{siteId}", JsonNode.Parse(code)!)).Status);
        var res = await SendPackWithOwnScripts(siteId, home, shopId);
        Assert.True(res.Status == 201, res.Text);
        var csp = Csp(await A.Fetch("/demo/shop"));
        Assert.DoesNotContain("sandbox", csp);
        Assert.Contains("connect-src 'self'", csp);
        Assert.Matches(@"pack\.shop\.[0-9a-f]{20}\.js", csp);
        Assert.Matches(@"site\.[0-9a-f]{20}\.js", csp);
    }

    /// <summary>A build that also holds the owner's script file and tags (as the engine's plan says).</summary>
    private async Task<Res> SendPackWithOwnScripts(string siteId, string home, string shopId)
    {
        var made = await A.BundleOf(siteId, [home, shopId]);
        var (files, routes, _) = PackBuild(made["bundle"]!);
        var bundle = made["bundle"]!;
        var plan = SiteScripts.PlanOf(bundle["site"]);
        foreach (var f in files.OfType<JsonObject>().Where(f => f["contentType"]!.GetValue<string>() == "text/html" && f["path"]!.GetValue<string>() != "/404"))
        {
            var path = f["path"]!.GetValue<string>();
            var pageId = routes.OfType<JsonObject>().First(r => r["path"]!.GetValue<string>() == path)["pageId"]!.GetValue<string>();
            f["content"] = f["content"]!.GetValue<string>().Replace("</head>", string.Concat(plan.Tags(pageId, "head")) + "</head>").Replace("</body>", string.Concat(plan.Tags(pageId, "bodyEnd")) + "</body>");
        }
        foreach (var (path, body) in plan.Files) files.Add(new JsonObject { ["path"] = path, ["contentType"] = "text/javascript", ["content"] = body });
        return await A.Post($"/sites/{siteId}/versions", new JsonObject
        {
            ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(JsonValue.Create(home), JsonValue.Create(shopId)), ["unpublish"] = new JsonArray(), ["files"] = files, ["routes"] = routes,
        });
    }

    [Fact]
    public async Task ThemeScriptsDeny_LeavesTheThemesScriptOut_ThePackStillRuns_ItIsPluginCode()
    {
        var (siteId, home, shopId) = await ShopSite(o => o.ThemeScripts = "deny");
        Assert.Equal(201, (await UploadAsync(A, "/themes/upload", Pack("harbor"))).Status);
        Assert.Equal(200, (await A.Post($"/sites/{siteId}/theme", new { themeId = "harbor", chrome = "keep" })).Status);
        Assert.Equal(201, (await SendPack(siteId, home, shopId)).Status);
        var csp = Csp(await A.Fetch("/demo/shop"));
        Assert.DoesNotMatch(@"theme\.[0-9a-f]{20}\.js", csp);
        Assert.Matches(@"pack\.shop", csp);
        Assert.DoesNotContain("sandbox", csp);
    }

    // ---------------------------------------------------------------- a sandboxed theme script and trust

    private async Task<(string SiteId, string Home, string ShopId, string ThemeScript)> HarborShop(Action<SiteOptions>? options = null)
    {
        var (siteId, home, shopId) = await ShopSite(options);
        Assert.Equal(201, (await UploadAsync(A, "/themes/upload", Pack("harbor"))).Status);
        Assert.Equal(200, (await A.Post($"/sites/{siteId}/theme", new { themeId = "harbor", chrome = "keep" })).Status);
        return (siteId, home, shopId, "");
    }

    private async Task<Res> SendThemedPack(string siteId, string home, string shopId)
    {
        var made = await A.BundleOf(siteId, [home, shopId]);
        var (files, routes, _) = PackBuild(made["bundle"]!);
        var body = made["bundle"]!["theme"]!["js"]!.AsArray().First()!["content"]!.GetValue<string>();
        var path = $"/assets/theme.{Hash20(body)}.js";
        files.Add(new JsonObject { ["path"] = path, ["contentType"] = "text/javascript", ["content"] = body });
        var page = files.First(f => f!["path"]!.GetValue<string>() == "/shop")!;
        page["content"] = page["content"]!.GetValue<string>().Replace("</head>", $"<script src=\"/demo{path}\" defer></script></head>");
        return await A.Post($"/sites/{siteId}/versions", new JsonObject
        {
            ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(JsonValue.Create(home), JsonValue.Create(shopId)), ["unpublish"] = new JsonArray(), ["files"] = files, ["routes"] = routes,
        });
    }

    private async Task SetThemeSource(string id, string source)
    {
        var record = (await H.Service.Store.GetThemeAsync(id))!;
        var files = await H.Service.Store.ReadThemeFilesAsync(id);
        await H.Service.Store.SaveThemeAsync(record with { Source = source }, files, true);
        H.Service.InvalidateRouting();
    }

    [Fact]
    public async Task ASandboxedPage_ThatHasBothAnUploadedThemesScriptAndAPack_AllowsBothScripts_AndTheConnectRoutesOfThePack()
    {
        var (siteId, home, shopId, _) = await HarborShop();
        Assert.Equal(201, (await SendThemedPack(siteId, home, shopId)).Status);
        var csp = Csp(await A.Fetch("/demo/shop"));
        Assert.Contains("sandbox allow-scripts", csp);
        Assert.Matches(@"pack\.shop\.[0-9a-f]{20}\.js", csp);
        Assert.Matches(@"theme\.[0-9a-f]{20}\.js", csp);
        Assert.Matches(@"connect-src http://[^ ]+/api/qd/site/public/ http://[^ ]+/api/qd/shop/public/", csp);
    }

    [Fact]
    public async Task AVersionBuiltWithAnUploadedTheme_StaysSandboxedAfterABundledOrStoreThemeWithThatIdReplacesIt_ANewPublishIsNot()
    {
        var (siteId, home, shopId, _) = await HarborShop();
        Assert.Equal(201, (await SendThemedPack(siteId, home, shopId)).Status);
        Assert.Contains("sandbox allow-scripts", Csp(await A.Fetch("/demo/shop")));
        await SetThemeSource("harbor", ThemeSources.Bundled);
        // the installed theme is trusted now, the version was not built with a trusted one: still sandboxed
        Assert.Contains("sandbox allow-scripts", Csp(await A.Fetch("/demo/shop")));
        // a new publish is built with the trusted theme and is not sandboxed
        Assert.Equal(201, (await SendThemedPack(siteId, home, shopId)).Status);
        Assert.DoesNotContain("sandbox", Csp(await A.Fetch("/demo/shop")));
    }

    [Fact]
    public async Task AVersionBuiltWithATrustedTheme_IsSandboxedOnceTheInstalledThemeWithThatIdIsAnUpload()
    {
        var (siteId, home, shopId, _) = await HarborShop();
        await SetThemeSource("harbor", ThemeSources.Bundled);
        Assert.Equal(201, (await SendThemedPack(siteId, home, shopId)).Status);
        Assert.DoesNotContain("sandbox", Csp(await A.Fetch("/demo/shop")));
        await SetThemeSource("harbor", ThemeSources.Upload);
        Assert.Contains("sandbox allow-scripts", Csp(await A.Fetch("/demo/shop")));
    }

    [Fact]
    public async Task ASandboxedPageThatUsesAPackBlockWithPublicRoutes_GetsAPublishWarningAndPackWarnings_NoneWhenTheThemeIsTrustedOrThePackHasNoRoutes()
    {
        var (siteId, home, shopId, _) = await HarborShop();
        var sent = await SendThemedPack(siteId, home, shopId);
        Assert.Equal(201, sent.Status);
        Assert.Contains(sent.Body!["warnings"]!.AsArray(), w => w!.GetValue<string>().StartsWith("pack_needs_origin: The block shop:grid (shop)", StringComparison.Ordinal));
        (await A.Get($"/sites/{siteId}")).Body!["packWarnings"].AssertHolds("""[{ "code": "pack_needs_origin", "params": { "block": "shop:grid", "pack": "shop", "theme": "harbor" } }]""");
        Assert.Equal(1, (await A.Get($"/sites/{siteId}/scripts")).Body!["packWarnings"]!.AsArray().Count);
        // a pack without public routes has nothing to reach
        Blocks.Register(Shop(routes: false));
        Assert.Empty((await A.Get($"/sites/{siteId}")).Body!["packWarnings"]!.AsArray());
        Blocks.Register(Shop());
        // a trusted theme is not sandboxed
        await SetThemeSource("harbor", ThemeSources.Bundled);
        Assert.Empty((await A.Get($"/sites/{siteId}")).Body!["packWarnings"]!.AsArray());
    }
    // ---------------------------------------------------------------- the final review rules

    [Fact]
    public async Task TheIdsOfTheBundledThemesAreTakenBeforeAnythingCanRegister_APackWithOneIsRefusedAtOnce_AndTheIdStaysReservedAfterTheInstallAndARemoval()
    {
        await Start(o => o.BundledThemes = [Bundled("harbor"), Bundled("lumen")]);
        // nothing is installed yet (the service has not started its themes): the ids come from the names of the packaged files
        var blocks = H.Service.Blocks;
        var taken = blocks.Register(Shop("harbor", routes: false));
        Assert.Equal("pack_id_is_theme", taken.Errors[0].Code);
        Assert.Contains("a theme with the id \"harbor\"", taken.Errors[0].Message);
        MustRegister(Shop());
        await H.Service.StartBundledThemesAsync();
        Assert.Equal([("harbor", "bundled"), ("lumen", "bundled")], (await A.Get("/themes")).Items.Select(t => (t!["id"]!.GetValue<string>(), t["source"]!.GetValue<string>())).OrderBy(t => t.Item1).ToArray());
        Assert.Equal("pack_id_is_theme", Blocks.Register(Shop("lumen", routes: false)).Errors[0].Code);
        // an upload over the bundled theme, then its removal: the bundled copy comes back and the id stays reserved
        Assert.Equal(200, (await UploadAsync(A, "/themes/upload?replace=1", Pack("harbor", WithVersion("9.9.9")))).Status);
        Assert.Equal(204, (await A.Delete("/themes/harbor")).Status);
        Assert.Equal("pack_id_is_theme", Blocks.Register(Shop("harbor", routes: false)).Errors[0].Code);
    }

    [Fact]
    public async Task ABundledThemeThatCannotBeInstalled_IsAnErrorInTheLogAndAFailingEntrySiteInTheHealthList_NotSilence()
    {
        await Start(o => { o.BundledThemes = [Bundled("harbor")]; o.BundledRetryMs = 0; }, spy: true, spySetup: s => s.Before["SaveThemeAsync"] = _ => Task.FromException(new InvalidOperationException("disk full")));
        await H.Service.StartBundledThemesAsync();
        var entry = H.Host.Services.GetRequiredService<Qodalis.Server.Abstractions.Health.IQdServiceHealth>().GetAll().Single(e => e.Id == "site");
        Assert.Equal(("Site builder", "failing"), (entry.Name, entry.State));
        Assert.Contains("installing the bundled theme harbor failed", entry.LastError);
        Assert.Contains("disk full", entry.LastError);
    }

    [Fact]
    public void TheBlocksOfAPageAreFoundInTheBlockTree_AtAnyDepth_NeverInATextThatMerelyContainsATypeLikeJson()
    {
        var text = JsonNode.Parse("""[{ "document": { "version": 1, "blocks": [{ "id": "b1", "type": "richText", "settings": { "body": "{\"type\":\"shop:grid\"} is how a block looks in JSON" } }] } }]""");
        Assert.Equal(["richText"], SiteService.BlockTypesOf(text).ToArray());
        var deep = JsonNode.Parse("""[{ "document": { "blocks": [{ "id": "b1", "type": "columns", "children": [{ "id": "b2", "type": "columns", "children": [{ "id": "b3", "type": "shop:grid", "settings": {} }] }] }] } }]""");
        Assert.Equal(["columns", "shop:grid"], SiteService.BlockTypesOf(deep).Order().ToArray());
        // odd key order does not hide a block; a setting named type is not a block
        Assert.Equal(["shop:grid"], SiteService.BlockTypesOf(JsonNode.Parse("""{ "pages": [{ "document": { "blocks": [{ "settings": {}, "id": "x", "type": "shop:grid" }] } }] }""")).ToArray());
        Assert.Equal(["hero"], SiteService.BlockTypesOf(JsonNode.Parse("""[{ "blocks": [{ "id": "a", "type": "hero", "settings": { "link": { "type": "shop:grid" } } }] }]""")).ToArray());
    }

    [Fact]
    public async Task ASandboxedPageThatOnlyTalksAboutAPackBlockInATextGetsNoOriginWarning_APageThatUsesItDoes()
    {
        var (siteId, home, shopId, _) = await HarborShop();
        // the page /shop uses the block but is not published yet; a page that only quotes its type as text is
        var talk = await A.Post($"/sites/{siteId}/pages", new JsonObject
        {
            ["title"] = "Talk", ["slug"] = "talk",
            ["document"] = new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray(new JsonObject { ["id"] = "t1", ["type"] = "richText", ["settings"] = new JsonObject { ["body"] = "{\"type\":\"shop:grid\"}" } }) },
        });
        Assert.Equal(201, talk.Status);
        var made = await A.BundleOf(siteId, [home, talk.Id]);
        var (files, routes) = SiteApi.Build(made["bundle"]!);
        var body = made["bundle"]!["theme"]!["js"]!.AsArray().First()!["content"]!.GetValue<string>();
        var path = $"/assets/theme.{Hash20(body)}.js";
        files.Add(new JsonObject { ["path"] = path, ["contentType"] = "text/javascript", ["content"] = body });
        var root = files.First(f => f!["path"]!.GetValue<string>() == "/")!;
        root["content"] = root["content"]!.GetValue<string>().Replace("</head>", $"<script src=\"/demo{path}\" defer></script></head>");
        var res = await A.Post($"/sites/{siteId}/versions", new JsonObject
        {
            ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(JsonValue.Create(home), JsonValue.Create(talk.Id)), ["unpublish"] = new JsonArray(), ["files"] = files, ["routes"] = routes,
        });
        Assert.True(res.Status == 201, res.Text);
        Assert.DoesNotContain(res.Body!["warnings"]!.AsArray(), w => w!.GetValue<string>().StartsWith("pack_needs_origin", StringComparison.Ordinal));
        Assert.Empty((await A.Get($"/sites/{siteId}")).Body!["packWarnings"]!.AsArray());
    }

    [Fact]
    public async Task TheOwnerOfAPackComesFromTheBinding_AnOwnerArgumentIsIgnored_ThePackIdIsTheOwnersOrStartsWithIt_AndUnregisterRemovesOnlyTheCallersOwnPacks()
    {
        await Start();
        MustRegister(Shop("weather", routes: false), "weather");
        var shop = (ISiteBlocks)Blocks.BindTo("shop");
        // the pack id must be the owner's id or start with it, whatever owner the plugin names
        Assert.Equal("invalid_pack_id", shop.Register(Shop("weather", routes: false), "weather").Errors[0].Code);
        Assert.Equal("invalid_pack_id", shop.Register(Shop("other", routes: false), "other").Errors[0].Code);
        Assert.True(shop.Register(Shop("shop", routes: false), "weather").Ok);
        Assert.True(shop.Register(Shop("shop-extra", routes: false), "someone-else").Ok);
        Assert.Equal("shop", (await A.Get("/block-packs/shop-extra")).Body!["plugin"]!.GetValue<string>());
        Assert.Equal("weather", (await A.Get("/block-packs/weather")).Body!["plugin"]!.GetValue<string>());
        // only its own packs go
        Assert.False(shop.Unregister("weather"));
        Assert.True(Blocks.Has("weather"));
        Assert.True(shop.Unregister("shop-extra"));
        Assert.False(shop.Unregister("shop-extra"));
        // the capabilities are those of the real owner
        Blocks.CapabilitiesOf = plugin => plugin == "shop" ? ["site-blocks"] : null;
        var withScript = shop.Register(Shop("shop", routes: false), "weather");
        Assert.Equal("capability_missing", withScript.Errors[0].Code);
        Assert.Contains("the plugin \"shop\"", withScript.Errors[0].Message);
        Assert.Contains("(capabilities in its plugin entry)", withScript.Errors[0].Message);
    }

}

/// <summary>The commands <c>site blocks ...</c> and the MCP tools of block packs.</summary>
public abstract class SiteBlockPacksCommandsTests(SiteStoreKind kind) : SiteCommandsTestBase(kind)
{
    private static JsonObject Pack(string id = "shop") => new()
    {
        ["id"] = id, ["name"] = "Shop",
        ["blocks"] = new JsonArray(new JsonObject { ["type"] = $"{id}:grid", ["name"] = "Grid", ["category"] = "Shop", ["template"] = "blocks/grid.html", ["fields"] = new JsonArray(new JsonObject { ["name"] = "title", ["label"] = "Title", ["type"] = "string" }) }),
        ["files"] = new JsonArray(new JsonObject { ["path"] = "blocks/grid.html", ["content"] = "<section><h2>{{title}}</h2></section>" }),
    };

    [Fact]
    public async Task SiteBlocksList_ListsThePacksAndTheirBlocks_AndSaysSoWhenThereAreNone_DisableAndEnableSwitchAPack()
    {
        await Begin();
        Assert.Contains("No block packs", (await Run("site blocks list")).Plain);
        Assert.True(H.Service.Blocks.Register(Pack()).Ok);
        var text = (await Run("site blocks list")).Plain;
        Assert.Contains("shop:grid", text);
        Assert.Contains("publicRoutes", (await Run("site blocks list --json")).Plain);
        Assert.Contains("switched off", (await Run("site blocks disable shop")).Plain);
        Assert.True(H.Service.Blocks.IsDisabled("shop"));
        Assert.Contains("off", (await Run("site blocks list")).Plain);
        Assert.Contains("switched on", (await Run("site blocks enable shop")).Plain);
        Assert.False(H.Service.Blocks.IsDisabled("shop"));
        Assert.NotEqual(0, (await Run("site blocks disable nope")).ExitCode);
    }

    [Fact]
    public async Task DisableAndEnableNeedSiteAdmin_ListingNeedsSiteRead()
    {
        await BeginProtected(new() { ["reader"] = ["commands:execute", "site:read"], ["admin"] = ["commands:execute", "site:read", "site:admin"] });
        H.Service.Blocks.Register(Pack());
        Assert.Contains("shop:grid", (await Run("site blocks list", "reader")).Plain);
        Assert.False(H.Service.Blocks.IsDisabled("shop"));
        await Run("site blocks disable shop", "reader");
        Assert.False(H.Service.Blocks.IsDisabled("shop"));
        await Run("site blocks disable shop", "admin");
        Assert.True(H.Service.Blocks.IsDisabled("shop"));
        Assert.Equal(403, (await A.Post("/block-packs/shop/enable", null, Bearer("reader"))).Status);
        Assert.Equal(200, (await A.Post("/block-packs/shop/enable", null, Bearer("admin"))).Status);
    }
}

public sealed class SiteBlockPacksCommandsMemoryTests() : SiteBlockPacksCommandsTests(SiteStoreKind.Memory);

public sealed class SiteBlockPacksCommandsSqliteTests() : SiteBlockPacksCommandsTests(SiteStoreKind.Sqlite);

/// <summary>The MCP tools <c>site_block_packs_list</c> and <c>site_blocks_catalog</c> with a site.</summary>
public abstract class SiteBlockPacksMcpTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    [Fact]
    public async Task TheToolsListThePacks_AndTheCatalogueOfASiteHasThePackBlocks()
    {
        await Start(qd: c => c.AddMcp());
        var site = await A.Site("""{ "name": "Demo" }""");
        async Task<(bool IsError, string Text, JsonNode? Structured)> Call(string name, object args)
        {
            var json = await Mcp.RpcAsync(H.Client, "tools/call", new { name, arguments = args });
            if (!json.TryGetProperty("result", out var result)) return (true, json.GetProperty("error").GetProperty("message").GetString() ?? "", null);
            var text = result.TryGetProperty("content", out var content) && content.GetArrayLength() > 0 ? content[0].GetProperty("text").GetString() ?? "" : "";
            return (result.TryGetProperty("isError", out var e) && e.GetBoolean(), text, result.TryGetProperty("structuredContent", out var s) ? JsonNode.Parse(s.GetRawText()) : null);
        }
        Assert.Contains("No block packs", (await Call("site_block_packs_list", new { })).Text);
        Assert.True(H.Service.Blocks.Register(new JsonObject
        {
            ["id"] = "shop", ["name"] = "Shop",
            ["blocks"] = new JsonArray(new JsonObject { ["type"] = "shop:grid", ["name"] = "Grid", ["category"] = "Shop", ["template"] = "blocks/grid.html", ["fields"] = new JsonArray(new JsonObject { ["name"] = "title", ["label"] = "Title", ["type"] = "string" }) }),
            ["files"] = new JsonArray(new JsonObject { ["path"] = "blocks/grid.html", ["content"] = "<section><h2>{{title}}</h2></section>" }),
        }).Ok);
        var packs = await Call("site_block_packs_list", new { });
        Assert.False(packs.IsError);
        packs.Structured.AssertHolds("""{ "total": 1, "items": [{ "id": "shop" }] }""");
        var withSite = await Call("site_blocks_catalog", new { site = Id(site) });
        Assert.Contains(withSite.Structured!["blocks"]!.AsArray(), b => b!["type"]!.GetValue<string>() == "shop:grid");
        var plain = await Call("site_blocks_catalog", new { });
        Assert.DoesNotContain(plain.Structured!["blocks"]!.AsArray(), b => b!["type"]!.GetValue<string>() == "shop:grid");
        Assert.True((await Call("site_blocks_catalog", new { site = "nope" })).IsError);
    }
}

public sealed class SiteBlockPacksMcpMemoryTests() : SiteBlockPacksMcpTests(SiteStoreKind.Memory);

public sealed class SiteBlockPacksMcpSqliteTests() : SiteBlockPacksMcpTests(SiteStoreKind.Sqlite);

public sealed class SiteBlockPacksMemoryTests() : SiteBlockPacksTests(SiteStoreKind.Memory);

public sealed class SiteBlockPacksSqliteTests() : SiteBlockPacksTests(SiteStoreKind.Sqlite);

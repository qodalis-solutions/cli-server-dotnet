using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;
using static Qodalis.Server.Tests.SiteThemeFixtures;

namespace Qodalis.Server.Tests;

/// <summary>
/// What a published site sends of its theme, and what a build a client uploads may hold (port of the build, serving and catalogue cases of <c>site-themes-apply.test.ts</c> and <c>site-themes-serving.test.ts</c>). This server never
/// renders, so the builds are hand-made from the bundle (the theme's script and font under their hashes, a page that links the script). Not ported: the cases that need the engine's renderer (the markup it writes, the preview, the
/// sandboxed policy after switching <c>themeScripts</c> at run time: the setting is fixed per server here, so <c>deny</c> is its own host).
/// </summary>
public abstract class SiteThemeBuildTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private static string Hash20(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes))[..20];

    private static string Hash20(string text) => Hash20(Encoding.UTF8.GetBytes(text));

    private async Task<(string SiteId, string Home)> HarborSite(Action<SiteOptions>? options = null, string prefix = "/demo")
    {
        await Start(options);
        var installed = await UploadAsync(A, "/themes/upload", Pack("harbor"));
        Assert.True(installed.Status == 201, installed.Text);
        var site = await A.Site($$"""{ "pathPrefix": "{{prefix}}" }""");
        var applied = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", chrome = "keep" });
        Assert.Equal(200, applied.Status);
        return (Id(site), Id(site, "homePageId"));
    }

    /// <summary>The files of a build of the bundle as a client sends them, with the theme's own script and font: the page <c>/</c> links the script, the font is a binary file under the hash of its bytes.</summary>
    private static (JsonArray Files, JsonArray Routes, string ScriptPath, string? FontPath) ThemedBuild(JsonNode bundle, string prefix = "/demo")
    {
        var (files, routes) = SiteApi.Build(bundle);
        string? scriptPath = null, fontPath = null;
        var theme = bundle["theme"];
        if (theme?["js"]?.AsArray().FirstOrDefault() is { } js)
        {
            var body = js["content"]!.GetValue<string>();
            scriptPath = $"/assets/theme.{Hash20(body)}.js";
            files.Add(new JsonObject { ["path"] = scriptPath, ["contentType"] = "text/javascript", ["content"] = body });
            var root = files.First(f => f!["path"]!.GetValue<string>() == "/")!;
            root["content"] = root["content"]!.GetValue<string>().Replace("</head>", $"<script src=\"{prefix}{scriptPath}\" defer></script></head>");
        }
        if (theme?["files"]?.AsArray().FirstOrDefault(f => f!["path"]!.GetValue<string>().EndsWith(".woff2", StringComparison.Ordinal) && f["encoding"]?.GetValue<string>() == "base64") is { } font)
        {
            fontPath = $"/assets/theme.{Hash20(Convert.FromBase64String(font["content"]!.GetValue<string>()))}.woff2";
            files.Add(new JsonObject { ["path"] = fontPath, ["contentType"] = "font/woff2", ["content"] = font["content"]!.GetValue<string>(), ["encoding"] = "base64" });
        }
        return (files, routes, scriptPath ?? "", fontPath);
    }

    private async Task<Res> Send(string siteId, string home, Action<JsonArray, JsonArray>? change = null, string prefix = "/demo")
    {
        var made = await A.BundleOf(siteId, [home]);
        var (files, routes, _, _) = ThemedBuild(made["bundle"]!, prefix);
        change?.Invoke(files, routes);
        return await A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(JsonValue.Create(home)), ["unpublish"] = new JsonArray(), ["files"] = files, ["routes"] = routes });
    }

    private static JsonNode At(JsonArray files, string path) => files.First(f => f!["path"]!.GetValue<string>() == path)!;

    // ---------------------------------------------------------------- the bundle

    [Fact]
    public async Task TheBundleCarriesTheSitesTheme_ItsScriptsAndFiles_BinaryOnesAsBase64_AndNothingOnTheBuiltInLook()
    {
        var (siteId, home) = await HarborSite();
        var theme = (await A.BundleOf(siteId, [home]))["bundle"]!["theme"]!;
        Assert.Equal("harbor", theme["id"]!.GetValue<string>());
        Assert.NotEmpty(theme["css"]!.AsArray());
        Assert.NotEmpty(theme["js"]!.AsArray());
        Assert.Contains(theme["files"]!.AsArray(), f => f!["path"]!.GetValue<string>().EndsWith(".woff2", StringComparison.Ordinal) && f["encoding"]!.GetValue<string>() == "base64");
        Assert.Contains(theme["files"]!.AsArray(), f => f!["path"]!.GetValue<string>().StartsWith("blocks/", StringComparison.Ordinal) && f["encoding"] == null);
        var plain = await A.Site("""{ "name": "Plain", "pathPrefix": "/plain" }""");
        Assert.Null((await A.BundleOf(Id(plain), [Id(plain, "homePageId")]))["bundle"]!["theme"]);
    }

    [Fact]
    public async Task WithThemeScriptsDeny_TheBundleHasNoScript_AndAnyScriptFileOfTheUploadIsUnknown()
    {
        var (siteId, home) = await HarborSite(o => o.ThemeScripts = "deny");
        var made = await A.BundleOf(siteId, [home]);
        Assert.Empty(made["bundle"]!["theme"]!["js"]!.AsArray());
        var (files, routes) = SiteApi.Build(made["bundle"]!);
        files.Add(new JsonObject { ["path"] = "/assets/theme.0123456789abcdef0123.js", ["contentType"] = "text/javascript", ["content"] = "x" });
        var res = await A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(JsonValue.Create(home)), ["files"] = files, ["routes"] = routes });
        Assert.Equal((400, "script_unknown"), (res.Status, res.Code));
    }

    // ---------------------------------------------------------------- the check of an uploaded build

    [Fact]
    public async Task ABuildWithTheThemesOwnScriptAndFontIsAccepted_TheVersionRemembersTheTheme_BinaryFilesAreStoredAsBase64()
    {
        var (siteId, home) = await HarborSite();
        var res = await Send(siteId, home);
        Assert.Equal((201, null), (res.Status, res.Code));
        Assert.Equal("harbor", res.Body!["themeId"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(res.Body["themeVersion"]!.GetValue<string>()));
        Assert.Equal("harbor", (await A.Get($"/sites/{siteId}/versions")).Items[0]!["themeId"]!.GetValue<string>());
        var stored = await H.Service.Store.ListVersionFilesAsync(res.Id);
        var font = stored.Single(f => f.Path.EndsWith(".woff2", StringComparison.Ordinal));
        Assert.Equal(("base64", "font/woff2"), (font.Encoding, font.ContentType));
        var script = stored.Single(f => f.Path.EndsWith(".js", StringComparison.Ordinal));
        Assert.Equal((null, "text/javascript; charset=utf-8"), (script.Encoding, script.ContentType));
    }

    [Fact]
    public async Task ABuildThatCarriesAScriptOtherThanTheThemesOwn_IsRefused_NoInlineScriptNoUnknownAddressNoEventAttribute()
    {
        var (siteId, home) = await HarborSite();
        var cases = new List<(string Name, Action<JsonArray, JsonArray> Change)>
        {
            ("an address that is not a built file", (files, _) => { var r = At(files, "/"); r["content"] = System.Text.RegularExpressions.Regex.Replace(r["content"]!.GetValue<string>(), "<script src=\"[^\"]+\"", "<script src=\"/demo/assets/theme.00000000000000000000.js\""); }),
            ("an inline script", (files, _) => { var r = At(files, "/"); r["content"] = r["content"]!.GetValue<string>().Replace("</head>", "<script>alert(1)</script></head>"); }),
            ("an event attribute", (files, _) => { var r = At(files, "/"); r["content"] = r["content"]!.GetValue<string>().Replace("<body", "<body onload=\"x()\""); }),
            ("a form that posts elsewhere", (files, _) => { var r = At(files, "/"); r["content"] = r["content"]!.GetValue<string>().Replace("</body>", "<form method=\"post\" action=\"/somewhere\"></form></body>"); }),
            ("a form with an enctype", (files, _) => { var r = At(files, "/"); r["content"] = r["content"]!.GetValue<string>().Replace("</body>", "<form method=\"post\" enctype=\"text/plain\" action=\"/api/qd/site/public/forms/none\"></form></body>"); }),
        };
        foreach (var (name, change) in cases)
        {
            var res = await Send(siteId, home, change);
            Assert.Equal((name, 400, "invalid_build"), (name, res.Status, res.Code));
        }
        // a binary file must say so
        var asText = await Send(siteId, home, (files, _) => At(files, files.First(f => f!["path"]!.GetValue<string>().EndsWith(".woff2", StringComparison.Ordinal))!["path"]!.GetValue<string>()).AsObject().Remove("encoding"));
        Assert.Equal((400, "invalid_build"), (asText.Status, asText.Code));
    }

    [Fact]
    public async Task ABuildMayHoldOnlyScriptsTheServerKnows_TheThemesOwn_ByteForByte_UnderTheHashOfTheirBody_AndNoneOnTheBuiltInLook()
    {
        var (siteId, home) = await HarborSite();
        var swapped = await Send(siteId, home, (files, _) => { foreach (var f in files.Where(f => f!["path"]!.GetValue<string>().EndsWith(".js", StringComparison.Ordinal))) f!["content"] = "alert(1)"; });
        Assert.Equal((400, "script_unknown"), (swapped.Status, swapped.Code));
        Assert.EndsWith(".js", swapped.Body!["path"]!.GetValue<string>());
        var own = await Send(siteId, home, (files, _) => files.Add(new JsonObject { ["path"] = "/assets/theme.0123456789abcdef0123.js", ["contentType"] = "text/javascript", ["content"] = "alert(1)" }));
        Assert.Equal((400, "script_unknown"), (own.Status, own.Code));
        // a picture or font whose name is not the hash of its bytes
        var font = await Send(siteId, home, (files, _) => { var f = files.First(x => x!["path"]!.GetValue<string>().EndsWith(".woff2", StringComparison.Ordinal))!; f["path"] = System.Text.RegularExpressions.Regex.Replace(f["path"]!.GetValue<string>(), @"\.[0-9a-f]{20}\.", ".00000000000000000000."); });
        Assert.Equal((400, "invalid_build"), (font.Status, font.Code));
        // a script file on a site without a theme
        var plain = await A.Site("""{ "name": "Plain", "pathPrefix": "/plain" }""");
        var loose = await Send(Id(plain), Id(plain, "homePageId"), (files, _) => files.Add(new JsonObject { ["path"] = "/assets/theme.0123456789abcdef0123.js", ["contentType"] = "text/javascript", ["content"] = "x" }), "/plain");
        Assert.Equal((400, "script_unknown"), (loose.Status, loose.Code));
        // any other script file is unknown, whatever its extension says
        var odd = await Send(siteId, home, (files, _) => files.Add(new JsonObject { ["path"] = "/assets/theme.0123456789abcdef0123.mjs", ["contentType"] = "text/javascript", ["content"] = "x" }));
        Assert.Equal(400, odd.Status);
    }

    [Fact]
    public async Task TheEnginesFormsScript_IsAcceptedByItsAddressAndBody_ThePageLinksItAsThePlanSays_AnotherBodyIsUnknown()
    {
        var (siteId, home) = await HarborSite();
        var engine = (JsonObject)SiteService.CatalogNode()["engineScripts"]!["forms"]!;
        var address = engine["address"]!.GetValue<string>();
        var body = engine["body"]!.GetValue<string>();
        Assert.Equal(address, $"/assets/site.{Hash20(body)}.js");
        void WithForms(JsonArray files, JsonArray routes, string content)
        {
            var r = At(files, "/");
            r["content"] = r["content"]!.GetValue<string>().Replace("</body>", $"<script src=\"/demo{address}\" defer></script></body>");
            files.Add(new JsonObject { ["path"] = address, ["contentType"] = "text/javascript", ["content"] = content });
        }
        Assert.Equal(201, (await Send(siteId, home, (f, r) => WithForms(f, r, body))).Status);
        var changed = await Send(siteId, home, (f, r) => WithForms(f, r, body + "//"));
        Assert.Equal((400, "script_unknown"), (changed.Status, changed.Code));
        // the same tag twice, or one that is not byte for byte the planned one, is not a script of the site
        var twice = await Send(siteId, home, (f, r) => { WithForms(f, r, body); var root = At(f, "/"); root["content"] = root["content"]!.GetValue<string>().Replace("</body>", $"<script src=\"/demo{address}\" defer></script></body>"); });
        Assert.Equal((400, "invalid_build"), (twice.Status, twice.Code));
        var async = await Send(siteId, home, (f, r) => { WithForms(f, r, body); var root = At(f, "/"); root["content"] = root["content"]!.GetValue<string>().Replace(" defer>", " defer async>"); });
        Assert.Equal((400, "invalid_build"), (async.Status, async.Code));
    }

    [Fact]
    public async Task The404PageGetsThePagePolicyLikeOtherPages_ItsEngineScriptIsListedInTheCsp()
    {
        var (siteId, home) = await HarborSite();
        var engine = (JsonObject)SiteService.CatalogNode()["engineScripts"]!["forms"]!;
        var address = engine["address"]!.GetValue<string>();
        var body = engine["body"]!.GetValue<string>();
        var sent = await Send(siteId, home, (files, _) =>
        {
            var page = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Gone</title></head><body><h1>Gone</h1><script src=\"/demo" + address + "\" defer></script></body></html>";
            var existing = files.FirstOrDefault(f => f!["path"]!.GetValue<string>() == "/404");
            if (existing != null) existing["content"] = page;
            else files.Add(new JsonObject { ["path"] = "/404", ["contentType"] = "text/html", ["content"] = page });
            files.Add(new JsonObject { ["path"] = address, ["contentType"] = "text/javascript", ["content"] = body });
        });
        Assert.True(sent.Status == 201, sent.Text);
        var missing = await A.Fetch("/demo/nothing-here");
        Assert.Equal(404, missing.Status);
        Assert.Matches($@"script-src http://[^ ]+/demo{System.Text.RegularExpressions.Regex.Escape(address)};", missing.Header("Content-Security-Policy")!);
    }

    [Fact]
    public async Task AFormOfTheSitePostsOnlyToItsOwnRoute_WithMethodPost_NoEnctypeNoTargetNoFormOverrides()
    {
        var (siteId, home) = await HarborSite();
        var form = await A.Form(siteId);
        var action = $"/api/qd/site/public/forms/{Id(form)}";
        string Page(string attributes) => $"<form method=\"post\" action=\"{action}\"{attributes}><input name=\"a\"><button>Send</button></form>";
        Task<Res> With(string markup) => Send(siteId, home, (files, _) => { var r = At(files, "/"); r["content"] = r["content"]!.GetValue<string>().Replace("</body>", markup + "</body>"); });
        Assert.Equal(201, (await With(Page(""))).Status);
        foreach (var bad in new[] { " enctype=\"multipart/form-data\"", " enctype=\"application/x-www-form-urlencoded\"", " target=\"_blank\"", " target=\"_self\"" })
            Assert.Equal((bad, 400), (bad, (await With(Page(bad))).Status));
        Assert.Equal(400, (await With($"<form method=\"post\" action=\"{action}\"><button formaction=\"/x\">Go</button></form>")).Status);
        Assert.Equal(400, (await With($"<form method=\"get\" action=\"{action}\"></form>")).Status);
        Assert.Equal(400, (await With("<form method=\"post\" action=\"/api/qd/site/public/forms/OTHER\"></form>")).Status);
    }

    [Fact]
    public async Task ABinaryFileCountsByItsDecodedSizeInTheLimitOfABuild()
    {
        var (siteId, home) = await HarborSite();
        // 20 MB as base64 text is 15 MB of bytes: well inside the limit of a build
        var bytes = new byte[15 * 1024 * 1024];
        new Random(1).NextBytes(bytes);
        var path = $"/assets/theme.{Hash20(bytes)}.woff2";
        var res = await Send(siteId, home, (files, _) => files.Add(new JsonObject { ["path"] = path, ["contentType"] = "font/woff2", ["content"] = Convert.ToBase64String(bytes), ["encoding"] = "base64" }));
        Assert.Equal((201, null), (res.Status, res.Code));
    }

    // ---------------------------------------------------------------- serving

    [Fact]
    public async Task EveryBuiltFileOfTheThemeIsSandboxedNeverSniffedAndImmutable_ARequestWithTheEtagIs304_TheyCarryCors_TheRestOfThePackageIs404()
    {
        var (siteId, home) = await HarborSite();
        var made = await A.BundleOf(siteId, [home]);
        var (_, _, scriptPath, fontPath) = ThemedBuild(made["bundle"]!);
        Assert.Equal(201, (await Send(siteId, home)).Status);
        foreach (var path in new[] { scriptPath, fontPath! })
        {
            var res = await A.Fetch($"/demo{path}");
            Assert.Equal(200, res.Status);
            Assert.Equal(("sandbox; default-src 'none'; style-src 'unsafe-inline'", "nosniff", "public, max-age=31536000, immutable", "*"),
                (res.Header("Content-Security-Policy"), res.Header("X-Content-Type-Options"), res.Header("Cache-Control"), res.Header("Access-Control-Allow-Origin")));
            var again = await A.Fetch($"/demo{path}", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", res.Header("ETag")));
            Assert.Equal(304, again.Status);
        }
        var font = await A.Fetch($"/demo{fontPath}");
        Assert.Equal("font/woff2", font.Header("Content-Type"));
        Assert.Equal("wOF2", Encoding.Latin1.GetString(font.Bytes, 0, 4));
        Assert.Equal(Convert.FromBase64String(made["bundle"]!["theme"]!["files"]!.AsArray().First(f => f!["path"]!.GetValue<string>().EndsWith(".woff2", StringComparison.Ordinal))!["content"]!.GetValue<string>()), font.Bytes);
        Assert.StartsWith("text/javascript", (await A.Fetch($"/demo{scriptPath}")).Header("Content-Type"));
        foreach (var path in new[] { "/demo/theme.json", "/demo/screenshots/cover.png", "/demo/blocks/hours.html", "/demo/js/harbor.js", "/demo/fonts/fraunces.woff2", "/demo/assets/hero-quay.svg", "/demo/assets/theme.0123456789abcdef0123.svg" })
            Assert.Equal((path, 404), (path, (await A.Fetch(path)).Status));
    }

    [Fact]
    public async Task ThePolicyOfAPageIsDecidedWhenItIsServed_WithAThemeScriptItListsTheExactAddressAndSandboxesThePage_ASiteWithoutScriptsKeepsTodaysHeaders()
    {
        var (siteId, home) = await HarborSite();
        Assert.Equal(201, (await Send(siteId, home)).Status);
        var page = await A.Fetch("/demo");
        var script = System.Text.RegularExpressions.Regex.Match(page.Text, "<script src=\"([^\"]+)\"").Groups[1].Value;
        var csp = page.Header("Content-Security-Policy")!;
        Assert.Matches(@"script-src http://[^ ]+/demo/assets/theme\.[0-9a-f]{20}\.js;", csp);
        Assert.Contains($"{script};", csp);
        Assert.Contains("sandbox allow-scripts allow-forms", csp);
        Assert.DoesNotContain("allow-same-origin", csp);
        Assert.Matches(@"connect-src http://[^ ]+/api/qd/site/public/", csp);
        Assert.Equal("*", (await A.Fetch("/api/qd/site/public/media/none/x.png")).Header("Access-Control-Allow-Origin"));
        // a site without theme scripts keeps today's headers
        var bare = await A.Site("""{ "name": "Bare", "pathPrefix": "/bare" }""");
        await A.Publish(Id(bare), [Id(bare, "homePageId")]);
        var plain = (await A.Fetch("/bare")).Header("Content-Security-Policy")!;
        Assert.DoesNotContain("script-src", plain);
        Assert.Equal(SiteServing.Csp, plain);
    }

    [Fact]
    public async Task ABundledThemeIsTrusted_ItsPagesAreNotSandboxed_ButTheScriptsAreStillExact()
    {
        await Start(o => o.BundledThemes = null);
        var site = await A.Site("""{ "pathPrefix": "/demo" }""");
        Assert.Equal(200, (await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", chrome = "keep" })).Status);
        var res = await Send(Id(site), Id(site, "homePageId"));
        Assert.Equal(201, res.Status);
        var csp = (await A.Fetch("/demo")).Header("Content-Security-Policy")!;
        Assert.DoesNotContain("sandbox", csp);
        Assert.Matches(@"script-src http://[^ ]+/demo/assets/theme\.[0-9a-f]{20}\.js;", csp);
        Assert.Contains("form-action 'self'", csp);
    }

    // ---------------------------------------------------------------- the catalogue of a site

    [Fact]
    public async Task TheCatalogueOfASiteHasItsThemesOwnBlocksAndBlockStyles_ThePlainCatalogueIsTheBuiltInOne_AnUnknownSiteIs404()
    {
        var (siteId, _) = await HarborSite();
        var plain = (await A.Get("/catalog")).Body!;
        var themed = (await A.Get($"/catalog?site={siteId}")).Body!;
        var plainBlocks = plain["blocks"]!.AsArray();
        var themedBlocks = themed["blocks"]!.AsArray();
        Assert.True(themedBlocks.Count > plainBlocks.Count);
        var own = themedBlocks.Skip(plainBlocks.Count).ToList();
        Assert.All(own, b => Assert.StartsWith("harbor:", b!["type"]!.GetValue<string>(), StringComparison.Ordinal));
        Assert.All(own, b => Assert.Equal(("theme", "harbor"), (b!["source"]!["kind"]!.GetValue<string>(), b["source"]!["id"]!.GetValue<string>())));
        Assert.Equal(plainBlocks.Select(b => b!["type"]!.GetValue<string>()), themedBlocks.Take(plainBlocks.Count).Select(b => b!["type"]!.GetValue<string>()));
        // a block style of the theme is a variant of an engine block
        Assert.Contains(themedBlocks.Take(plainBlocks.Count), b => b!["variants"] != null);
        Assert.DoesNotContain(plainBlocks, b => b!["variants"] != null);
        // a site on the built-in look has the plain catalogue
        var other = await A.Site("""{ "name": "Plain", "pathPrefix": "/plain" }""");
        Assert.True((await A.Get($"/catalog?site={Id(other)}")).Body.Same(plain.ToJsonString()));
        Assert.Equal(404, (await A.Get("/catalog?site=NOPE")).Status);
        // the own blocks validate: a page may use one
        var type = own[0]!["type"]!.GetValue<string>();
        var page = await A.Post($"/sites/{siteId}/pages", new JsonObject { ["title"] = "Own", ["slug"] = "own", ["document"] = new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray(new JsonObject { ["id"] = "b1", ["type"] = type, ["settings"] = new JsonObject() }) } });
        Assert.NotEqual(500, page.Status);
    }

    // ---------------------------------------------------------------- the engine's vectors

    [Fact]
    public void ThePlanOfASiteWithoutScripts_IsTheFormsScriptTag_AndEveryPageOfTheVectorPassesItsScan()
    {
        var cases = (JsonArray)SiteVectorFile.Load("site-scripts", "build");
        var one = cases.OfType<JsonObject>().Single(c => c["name"]!.GetValue<string>() == "no script, no file");
        var bundle = (JsonObject)one["bundle"]!;
        foreach (var (pageId, expected) in (JsonObject)one["plans"]!)
        {
            var plan = SiteService.BuiltPlanOf(bundle, pageId);
            Assert.Equal(expected!["head"]!.AsArray().Select(t => t!.GetValue<string>()), plan.Head);
            Assert.Equal(expected["bodyEnd"]!.AsArray().Select(t => t!.GetValue<string>()), plan.BodyEnd);
            Assert.Equal(expected["forms"]!.AsArray().Select(t => t!.GetValue<string>()), plan.Forms);
            var path = bundle["pages"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == pageId)!["path"]!.GetValue<string>();
            var html = one["pages"]!.AsArray().Single(p => p!["path"]!.GetValue<string>() == path)!["html"]!.GetValue<string>();
            var check = SiteBuiltChecks.CheckBuiltScripts(html, [], plan);
            Assert.True(check.Ok, $"{pageId}: {check.Code} {check.Message}");
        }
    }

    [Fact]
    public void TheScriptAddressesOfTheThemeVector_AreTheHashesOfTheirBodies_AsTheServerComputesThem()
    {
        var vector = (JsonObject)SiteThemeVectors.Load("build");
        var bundle = (JsonObject)vector["bundle"]!;
        var known = SiteService.KnownSiteScripts(bundle);
        var basePath = bundle["site"]!["basePath"]!.GetValue<string>();
        var theme = vector["allowed"]!.AsArray().Select(a => a!.GetValue<string>()).Single(a => a.Contains("/assets/theme.", StringComparison.Ordinal));
        Assert.Contains(theme[basePath.Length..], known.Keys);
        Assert.Contains(known.Keys, k => k == SiteService.CatalogNode()["engineScripts"]!["forms"]!["address"]!.GetValue<string>());
    }
}

public sealed class SiteThemeBuildMemoryTests() : SiteThemeBuildTests(SiteStoreKind.Memory);

public sealed class SiteThemeBuildSqliteTests() : SiteThemeBuildTests(SiteStoreKind.Sqlite);

internal static class SiteVectorFile
{
    public static JsonNode Load(string folder, string name)
    {
        using var stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream($"site-vectors.{folder}.{name}.json") ?? throw new InvalidOperationException($"the vector file {folder}/{name} is not embedded");
        using var reader = new StreamReader(stream);
        return JsonNode.Parse(reader.ReadToEnd())!;
    }
}

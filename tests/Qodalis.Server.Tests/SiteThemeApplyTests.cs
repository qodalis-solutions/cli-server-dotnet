using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteThemeFixtures;

namespace Qodalis.Server.Tests;

/// <summary>The pure rules of applying a theme (port of what the Node <c>theme-apply.ts</c> does without a store).</summary>
public sealed class SiteThemeApplyRulesTests
{
    private static JsonObject Doc(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void TokensOf_PutsTheSchemeColoursOverTheThemesOneByOne_AndReplacesAnyOtherKey()
    {
        var manifest = Doc("""{ "tokens": { "colors": { "primary": "#111111", "text": "#000000" }, "fontBody": "humanist" }, "schemes": [{ "id": "pine", "tokens": { "colors": { "primary": "#222222" }, "fontBody": "classic" } }] }""");
        var plain = SiteThemeApply.TokensOf(manifest, null);
        Assert.Equal("#111111", plain["colors"]!["primary"]!.GetValue<string>());
        var pine = SiteThemeApply.TokensOf(manifest, "pine");
        Assert.Equal(("#222222", "#000000", "classic"), (pine["colors"]!["primary"]!.GetValue<string>(), pine["colors"]!["text"]!.GetValue<string>(), pine["fontBody"]!.GetValue<string>()));
        Assert.Equal("#111111", manifest["tokens"]!["colors"]!["primary"]!.GetValue<string>());
    }

    [Fact]
    public void KeepSiteOwn_KeepsTheUploadedFontsAndThePaletteColoursPagesStillUse()
    {
        var theme = Doc("""{ "colors": {}, "palette": [{ "id": "brand" }] }""");
        var site = Doc("""{ "fonts": { "custom": [{ "id": "f" }] }, "palette": [{ "id": "brand" }, { "id": "mine" }, { "id": "unused" }] }""");
        var (tokens, kept) = SiteThemeApply.KeepSiteOwn(theme, site, new HashSet<string> { "brand", "mine" });
        Assert.Equal(["mine"], kept);
        Assert.Equal(["brand", "mine"], tokens["palette"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()));
        Assert.Equal("f", tokens["fonts"]!["custom"]![0]!["id"]!.GetValue<string>());
    }

    [Fact]
    public void MapMenus_BindsTheDemoMenusToTheSitesOwn_AndLeavesOutWhatHasNone()
    {
        var doc = Doc("""{ "version": 1, "blocks": [{ "id": "a", "type": "menu", "settings": { "menu": "header" } }, { "id": "b", "type": "section", "children": [{ "id": "c", "type": "menu", "settings": { "menu": "footer" } }] }] }""");
        var (bound, dropped) = SiteThemeApply.MapMenus(doc, "M1", null);
        Assert.Equal(1, dropped);
        Assert.Equal("M1", bound["blocks"]![0]!["settings"]!["menu"]!.GetValue<string>());
        Assert.Empty(bound["blocks"]![1]!["children"]!.AsArray());
    }

    [Fact]
    public void PackagePathsOf_ReadsPicturesWithTheirAlt_RowsAndBackgroundsToo()
    {
        var doc = Doc("""{ "version": 1, "blocks": [{ "id": "a", "type": "image", "settings": { "image": "assets/a.png", "imageAlt": "", "list": [{ "pic": "assets/b.png", "picAlt": "B" }, { "pic": "assets/c.png" }] }, "style": { "base": { "backgroundImage": "assets/d.png" } } }] }""");
        var found = SiteThemeApply.PackagePathsOf(doc);
        Assert.Equal([("assets/a.png", ""), ("assets/b.png", "B"), ("assets/c.png", null), ("assets/d.png", null)], found.Select(f => (f.Path, f.Alt)));
    }

    [Fact]
    public void RemapDocument_SwapsPicturesForMediaIds_PageLinksForThePagesOfTheSite_AndFillsAnOpenForm()
    {
        var doc = Doc("""{ "version": 1, "blocks": [{ "id": "a", "type": "image", "settings": { "image": "assets/a.png", "other": "assets/missing.png", "link": { "type": "page", "pageId": "about" }, "gone": { "type": "page", "pageId": "nope" } } }, { "id": "f", "type": "form", "settings": {} }] }""");
        Assert.True(SiteThemeApply.HasOpenForm(doc));
        var mapped = SiteThemeApply.RemapDocument(doc, new Dictionary<string, string> { ["assets/a.png"] = "M1" }, new Dictionary<string, string> { ["about"] = "P1" }, "F1");
        var settings = mapped["blocks"]![0]!["settings"]!;
        Assert.Equal(("M1", "", "P1", "#"), (settings["image"]!.GetValue<string>(), settings["other"]!.GetValue<string>(), settings["link"]!["pageId"]!.GetValue<string>(), settings["gone"]!["url"]!.GetValue<string>()));
        Assert.Equal("F1", mapped["blocks"]![1]!["settings"]!["form"]!.GetValue<string>());
        Assert.False(SiteThemeApply.HasOpenForm(mapped));
    }
}

/// <summary>
/// Putting a theme on a site, on every store (port of <c>site-themes-apply.test.ts</c>: apply, scheme, tokens keep, undo, restore checks, all or nothing, the menus of the chrome, a new site from a theme, add from a theme, decorative
/// pictures). The packages are the engine's own themes. Not ported, with the reason: the cases that publish with a theme, check a build, serve a page or its headers, and the previews and the preview scripts (this server does not render:
/// previews answer 409 <c>render_on_client</c>, tested here), the audit and event entries of an apply (sub-step f).
/// </summary>
public abstract class SiteThemeApplyTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private async Task<SiteApi> StartWithHarbor(Action<SiteOptions>? options = null, bool spy = false, byte[]? package = null)
    {
        await Start(options, spy: spy);
        var installed = await UploadAsync(A, "/themes/upload", package ?? Pack("harbor"));
        Assert.True(installed.Status == 201, installed.Text);
        return A;
    }

    private static string Id(JsonNode node, string name = "id") => node[name]!.GetValue<string>();

    private async Task<JsonNode> Part(string id) => (await A.Get($"/parts/{id}")).Body!;

    [SkippableFact]
    public async Task PutsTheThemeOnTheSite_TokensHeaderAndFooterAsNewParts_NothingPublished_TheOldLookIsInUndo()
    {
        await StartWithHarbor();
        var site = await A.Site();
        var menu = (await A.Post($"/sites/{Id(site)}/menus", new { name = "Main", items = Array.Empty<object>() })).Body!;
        await A.Put($"/sites/{Id(site)}", new { headerMenuId = Id(menu), footerMenuId = Id(menu) });
        var before = (await A.Get($"/sites/{Id(site)}")).Body!;
        Assert.Equal(("base", null, null), (Id(before, "themeId"), before["themeVersion"]?.GetValue<string>(), before["themeScheme"]?.GetValue<string>()));

        var res = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", revision = before["revision"]!.GetValue<int>() });
        Assert.Equal((200, null), (res.Status, res.Code));
        var applied = res["site"];
        Assert.Equal("harbor", Id(applied, "themeId"));
        Assert.NotNull(applied["themeVersion"]!.GetValue<string>());
        Assert.Null(applied["themeScheme"]);
        Assert.Equal(before["revision"]!.GetValue<int>() + 1, applied["revision"]!.GetValue<int>());
        Assert.Null(applied["activeVersionId"]);
        Assert.Equal("#17456f", applied["theme"]!["colors"]!["primary"]!.GetValue<string>());
        Assert.True(res["changes"].Same("""{ "theme": true, "tokens": true, "chrome": true }"""));
        Assert.True(res["unpublished"].GetValue<bool>());
        Assert.Equal(["footer", "header"], res["addedParts"].AsArray().Select(p => p!["kind"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.Empty(res["warnings"].AsArray());
        res["undo"].AssertHolds("""{ "themeId": "base", "header": null, "footer": null }""");

        // the parts are in the library and are the site's defaults; their menu blocks use the site's own menu
        var header = Id(applied, "header");
        Assert.Equal(header, res["addedParts"].AsArray().Single(p => p!["kind"]!.GetValue<string>() == "header")!["id"]!.GetValue<string>());
        var part = await Part(header);
        Assert.StartsWith("Harbor: ", part["name"]!.GetValue<string>());
        Assert.Contains(Id(menu), part["document"]!.ToJsonString());
        Assert.DoesNotContain("\"menu\":\"header\"", part["document"]!.ToJsonString());
    }

    [SkippableFact]
    public async Task AColourSchemeReplacesTheColours_AnUnknownThemeOrSchemeIs400_AStaleRevisionIs409()
    {
        await StartWithHarbor();
        var site = await A.Site();
        var pine = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", scheme = "pine", chrome = "keep" });
        Assert.Equal("pine", pine["site"]["themeScheme"]!.GetValue<string>());
        Assert.Equal("#1f5a47", pine["site"]["theme"]!["colors"]!["primary"]!.GetValue<string>());
        Assert.Empty(pine["addedParts"].AsArray());
        var bad = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "nope" });
        Assert.Equal((400, "unknown_theme", "themeId"), (bad.Status, bad.Code, bad.Field));
        var scheme = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", scheme = "neon" });
        Assert.Equal((400, "unknown_scheme"), (scheme.Status, scheme.Code));
        var stale = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", revision = 1 });
        Assert.Equal((409, "conflict"), (stale.Status, stale.Code));
    }

    [SkippableFact]
    public async Task TheBuiltInLookCanBeApplied_ItsEightPresetsAreItsSchemes()
    {
        await StartWithHarbor();
        var site = await A.Site();
        await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", chrome = "keep" });
        var back = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "base", chrome = "keep" });
        Assert.Equal((200, "base"), (back.Status, Id(back["site"], "themeId")));
        Assert.Null(back["site"]["themeVersion"]);
        var preset = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "base", scheme = "default", chrome = "keep" });
        Assert.Equal((200, "default"), (preset.Status, preset["site"]["themeScheme"]!.GetValue<string>()));
        Assert.Equal("#2f5bea", preset["site"]["theme"]!["colors"]!["primary"]!.GetValue<string>());
    }

    [SkippableFact]
    public async Task TokensKeepLeavesTheSiteTokens_APaletteColourAPageStillUsesIsKeptWithAWarning()
    {
        await StartWithHarbor();
        var site = await A.Site();
        var own = (await A.Get($"/sites/{Id(site)}")).Body!["theme"]!.DeepClone();
        var kept = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", tokens = "keep", chrome = "keep" });
        Assert.True(kept["site"]["theme"].Same(own.ToJsonString()));
        Assert.True(kept["changes"].Same("""{ "theme": true, "tokens": false, "chrome": false }"""));
        // a colour of the site's palette used by a page: the theme has no such colour, so it stays
        var withPalette = own.AsObject();
        var palette = withPalette["palette"] as JsonArray ?? new JsonArray();
        palette.Add(JsonNode.Parse("""{ "id": "mine", "name": "Mine", "light": "#112233", "dark": "#ddeeff" }"""));
        withPalette["palette"] = palette;
        Assert.Equal(200, (await A.Put($"/sites/{Id(site)}", new { theme = withPalette })).Status);
        await A.Page(Id(site), """{ "document": { "version": 1, "blocks": [{ "id": "b1", "type": "section", "settings": {}, "style": { "base": { "background": "palette:mine" } }, "children": [] }] } }""");
        var res = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", chrome = "keep" });
        Assert.Equal(200, res.Status);
        var warning = res["warnings"].AsArray().Single(w => w!["code"]!.GetValue<string>() == "palette_kept")!;
        Assert.Equal(["mine"], warning["params"]!["colours"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Contains("mine", warning["message"]!.GetValue<string>());
        Assert.Contains("mine", res["site"]["theme"]!["palette"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()));
    }

    [SkippableFact]
    public async Task Undo_TheAnswerOfAnApplySentBackAsRestorePutsTheEarlierLookBack()
    {
        await StartWithHarbor();
        var site = await A.Site();
        var original = (await A.Get($"/sites/{Id(site)}")).Body!;
        var applied = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor" });
        var undone = await A.Post($"/sites/{Id(site)}/theme", new { restore = applied["undo"].DeepClone() });
        Assert.Equal(200, undone.Status);
        var back = undone["site"];
        Assert.Equal(("base", null, null, null, null), (Id(back, "themeId"), back["themeVersion"]?.GetValue<string>(), back["themeScheme"]?.GetValue<string>(), back["header"]?.GetValue<string>(), back["footer"]?.GetValue<string>()));
        Assert.True(back["theme"].Same(original["theme"]!.ToJsonString()));
        Assert.True(undone["changes"].Same("""{ "theme": true, "tokens": true, "chrome": true }"""));
        // restoring a theme that is gone is a conflict, a body that is not an undo is 400
        var gone = applied["undo"].DeepClone().AsObject();
        gone["themeId"] = "vanished";
        var missing = await A.Post($"/sites/{Id(site)}/theme", new { restore = gone });
        Assert.Equal((409, "theme_missing"), (missing.Status, missing.Code));
        var junk = await A.Post($"/sites/{Id(site)}/theme", new { restore = new { hello = 1 } });
        Assert.Equal((400, "invalid_restore"), (junk.Status, junk.Code));
    }

    [SkippableFact]
    public async Task ATheme_ThatIsUsedCannotBeRemoved()
    {
        await StartWithHarbor();
        var site = await A.Site();
        await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", chrome = "keep" });
        var del = await A.Delete("/themes/harbor");
        Assert.Equal((409, "theme_in_use"), (del.Status, del.Code));
        Assert.True(del["sites"].Same($$"""[{ "id": "{{Id(site)}}", "name": "Demo" }]"""));
        Assert.True((await A.Get("/themes/harbor"))["sites"].Same($$"""[{ "id": "{{Id(site)}}", "name": "Demo" }]"""));
    }

    [SkippableFact]
    public async Task RestoreIsCheckedLikeAnApply_APartOfAnotherSiteOfTheWrongKindOrABadSchemeIs400InvalidRestore_AndTheSiteIsUnchanged()
    {
        await StartWithHarbor();
        var site = await A.Site();
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/other" }""");
        var done = (await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor" })).Body!;
        var undo = done["undo"]!;
        var foreign = (await A.Post($"/sites/{Id(other)}/parts", new { kind = "header", name = "Foreign", document = new { version = 1, blocks = Array.Empty<object>() } })).Body!;
        var shared = (await A.Post($"/sites/{Id(site)}/parts", new { kind = "shared", name = "Shared", document = new { version = 1, blocks = Array.Empty<object>() } })).Body!;
        var before = (await A.Get($"/sites/{Id(site)}")).Body!;
        JsonNode With(Action<JsonObject> edit)
        {
            var copy = undo.DeepClone().AsObject();
            edit(copy);
            return copy;
        }
        var footer = done["addedParts"]!.AsArray().Single(p => p!["kind"]!.GetValue<string>() == "footer")!["id"]!.GetValue<string>();
        var cases = new (string Label, JsonNode Restore)[]
        {
            ("a header of another site", With(o => o["header"] = Id(foreign))),
            ("a shared part as the header", With(o => o["header"] = Id(shared))),
            ("a footer given as the header", With(o => o["header"] = footer)),
            ("a long scheme", With(o => { o["themeId"] = "harbor"; o["scheme"] = new string('x', 200); })),
            ("a scheme the theme does not have", With(o => { o["themeId"] = "harbor"; o["scheme"] = "nope"; })),
        };
        foreach (var (label, restore) in cases)
        {
            var res = await A.Post($"/sites/{Id(site)}/theme", new { restore });
            Assert.Equal((label, 400, "invalid_restore"), (label, res.Status, res.Code));
        }
        var after = (await A.Get($"/sites/{Id(site)}")).Body!;
        Assert.Equal((before["revision"]!.GetValue<int>(), before["header"]!.GetValue<string>(), before["themeScheme"]?.GetValue<string>()), (after["revision"]!.GetValue<int>(), after["header"]!.GetValue<string>(), after["themeScheme"]?.GetValue<string>()));
        // the real undo still works
        Assert.Equal(200, (await A.Post($"/sites/{Id(site)}/theme", new { restore = undo.DeepClone() })).Status);
    }

    [SkippableFact]
    public async Task ApplyIsAllOrNothing_AFooterThatFailsLeavesNoHeaderPartAndNoAuditEntry()
    {
        await StartWithHarbor(spy: true);
        var site = await A.Site();
        async Task<int> Parts() => (await H.Service.Store.ListPartsAsync(Id(site))).Count;
        async Task<int> Audits() => (await H.AuditEventsAsync()).Count(e => e == "site.part.create");
        var startParts = await Parts();
        var startAudits = await Audits();
        // the second part (the footer) fails to be written
        var calls = 0;
        H.Spy!.Before["SavePartAsync"] = _ => ++calls == 2 ? throw new InvalidOperationException("disk full") : Task.CompletedTask;
        var failed = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor" });
        H.Spy.Before.TryRemove("SavePartAsync", out _);
        Assert.True(failed.Status >= 500, failed.Text);
        Assert.Equal(startParts, await Parts());
        Assert.Equal(startAudits, await Audits());
        Assert.Equal("base", Id((await A.Get($"/sites/{Id(site)}")).Body!, "themeId"));
        var ok = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor" });
        Assert.Equal(200, ok.Status);
        Assert.Equal(startParts + 2, await Parts());
        Assert.Equal(startAudits + 2, await Audits());
    }

    /// <summary>Collects what the site plugin logs, to see that a clean-up that fails is reported.</summary>
    private sealed class LogCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Capture(Lines);

        public void Dispose() { }

        private sealed class Capture(ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => lines.Enqueue($"{logLevel}: {formatter(state, exception)}");
        }
    }

    [SkippableFact]
    public async Task OnADatabaseStoreAnApplyIsOneTransaction_EvenWhenTheTakingBackCannotRun_OnTheMemoryStoreAFailedTakingBackIsLogged()
    {
        var log = new LogCapture();
        await Start(null, c => c.Services.AddLogging(b => b.AddProvider(log)), spy: true);
        Assert.Equal(201, (await UploadAsync(A, "/themes/upload", Pack("harbor"))).Status);
        var site = await A.Site();
        async Task<int> Parts() => (await H.Service.Store.ListPartsAsync(Id(site))).Count;
        var start = await Parts();
        var calls = 0;
        H.Spy!.Before["SavePartAsync"] = _ => ++calls == 2 ? throw new InvalidOperationException("disk full") : Task.CompletedTask;
        H.Spy.Before["DeletePartAsync"] = _ => throw new InvalidOperationException("cannot delete");
        var failed = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor" });
        H.Spy.Before.Clear();
        Assert.True(failed.Status >= 500, failed.Text);
        if (Kind == SiteStoreKind.Memory) Assert.Contains(log.Lines, l => l.StartsWith("Warning", StringComparison.Ordinal) && l.Contains("taking back", StringComparison.Ordinal));
        else Assert.Equal(start, await Parts());
    }

    [SkippableFact]
    public async Task ANewSiteFromAThemeThatFailsAndCannotBeDeleted_IsNeverLeftSilently_RolledBackInTheDatabase_LoggedOnTheMemoryStore()
    {
        var log = new LogCapture();
        await Start(null, c => c.Services.AddLogging(b => b.AddProvider(log)), spy: true);
        Assert.Equal(201, (await UploadAsync(A, "/themes/upload", Pack("harbor", DotsTheme))).Status);
        var writes = 0;
        H.Spy!.Before["SavePageAsync"] = _ => ++writes == 2 ? throw new InvalidOperationException("disk full") : Task.CompletedTask;
        H.Spy.Before["DeleteSiteAsync"] = _ => throw new InvalidOperationException("cannot delete");
        var created = await A.Post("/sites", new { name = "From theme", pathPrefix = "/new", themeId = "harbor", pages = new[] { "dots", "contact" } });
        H.Spy.Before.Clear();
        Assert.True(created.Status >= 500, created.Text);
        if (Kind == SiteStoreKind.Memory) Assert.Contains(log.Lines, l => l.StartsWith("Warning", StringComparison.Ordinal) && l.Contains("taking back", StringComparison.Ordinal));
        else Assert.DoesNotContain(await H.Service.Store.ListSitesAsync(), s => s.Name == "From theme");
    }

    [SkippableFact]
    public async Task ARestoreHoldsTheThemeItPutsBack_ABodyWithBothThemeIdAndRestoreLocksTheRestoredOne()
    {
        await StartWithHarbor(spy: true);
        Assert.Equal(201, (await UploadAsync(A, "/themes/upload", Pack("lumen"))).Status);
        var site = await A.Site();
        Assert.Equal(200, (await A.Post($"/sites/{Id(site)}/theme", new { themeId = "lumen" })).Status);
        var undo = (await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor" }))["undo"]!.DeepClone();
        Task<Res>? removal = null;
        var lateRemoval = false;
        var reads = 0;
        H.Spy!.Before["GetSiteAsync"] = _ =>
        {
            // the second read of the site is the one inside the locks
            if (++reads == 2) removal = A.Delete("/themes/lumen");
            return Task.CompletedTask;
        };
        H.Spy.Before["SaveSiteAsync"] = async _ =>
        {
            await Task.Delay(300);
            lateRemoval = removal is { IsCompleted: false };
        };
        var restored = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", restore = undo });
        H.Spy.Before.Clear();
        Assert.Equal(200, restored.Status);
        Assert.True(lateRemoval, "the removal of the restored theme waited for the restore");
        Assert.NotNull(removal);
        Assert.Equal(409, (await removal!).Status);
    }

    [SkippableFact]
    public async Task ARestoreThatWouldDropAPaletteColourAPageUses_IsRefusedLikeAnEditOfTheTheme_409InUse()
    {
        await StartWithHarbor();
        var site = await A.Site();
        var tokens = JsonNode.Parse((await A.Get($"/sites/{Id(site)}")).Body!["theme"]!.ToJsonString())!.AsObject();
        var withBrand = JsonNode.Parse(tokens.ToJsonString())!.AsObject();
        withBrand["palette"] = JsonNode.Parse("""[{ "id": "brand", "name": "Brand", "light": "#aa2200", "dark": "#ff8866" }]""");
        Assert.Equal(200, (await A.Put($"/sites/{Id(site)}", new JsonObject { ["theme"] = withBrand })).Status);
        var doc = new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray(new JsonObject { ["id"] = "d1", ["type"] = "divider", ["settings"] = new JsonObject(), ["style"] = new JsonObject { ["base"] = new JsonObject { ["background"] = "palette:brand" } } }) };
        Assert.Equal(201, (await A.Post($"/sites/{Id(site)}/pages", new JsonObject { ["title"] = "S", ["slug"] = "s", ["document"] = doc })).Status);
        var refused = await A.Post($"/sites/{Id(site)}/theme", new JsonObject { ["restore"] = new JsonObject { ["themeId"] = "base", ["tokens"] = tokens.DeepClone(), ["header"] = null, ["footer"] = null } });
        Assert.Equal((409, "in_use"), (refused.Status, refused.Code));
        Assert.Equal(["brand"], refused["usage"]!["palette"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("brand", (await A.Get($"/sites/{Id(site)}")).Body!["theme"]!["palette"]![0]!["id"]!.GetValue<string>());
    }

    [SkippableFact]
    public async Task ANewSiteThatFailsAfterItsPicturesAndFormWereMade_LeavesNoSiteNoFormNoMediaAndNoAuditEntry()
    {
        // a package with a PNG picture, so that a media row and a file exist when the second page write fails
        await StartWithHarbor(spy: true, package: Pack("harbor", DotsTheme));
        // the control: a site that is made keeps its picture where the test looks for it
        Assert.Equal(201, (await A.Post("/sites", new { name = "Control", pathPrefix = "/control", themeId = "harbor", pages = new[] { "dots" } })).Status);
        Assert.True(await H.Files.Provider.ExistsAsync("/site-media/control/theme/harbor/dot.png"));
        var before = (await H.AuditEventsAsync()).Count;
        var writes = 0;
        H.Spy!.Before["SavePageAsync"] = _ => ++writes == 2 ? throw new InvalidOperationException("disk full") : Task.CompletedTask;
        var created = await A.Post("/sites", new { name = "From theme", pathPrefix = "/new", themeId = "harbor", pages = new[] { "dots", "contact" } });
        H.Spy.Before.TryRemove("SavePageAsync", out _);
        Assert.True(created.Status >= 500, created.Text);
        Assert.DoesNotContain((await H.Service.Store.ListSitesAsync()), s => s.Name == "From theme");
        Assert.Equal(before, (await H.AuditEventsAsync()).Count);
        Assert.Empty((await H.Service.Store.MediaUnderAsync("/site-media/from-theme")));
        Assert.False(await H.Files.Provider.ExistsAsync("/site-media/from-theme/theme/harbor/dot.png"));
    }

    [SkippableFact]
    public async Task TheMenuBlocksOfThemesHeaderAndFooterAreBoundToTheSitesMenus_TheOneAskedFor_TheOneTheCurrentChromeUses_ElseTheFirst_OnlyASiteWithNoMenuLosesThem()
    {
        await StartWithHarbor();
        var site = await A.Site();
        async Task<List<string>> MenuIds(IEnumerable<string> partIds)
        {
            var found = new List<string>();
            foreach (var id in partIds)
                SiteThemeApply.Walk((JsonArray)(await Part(id))["document"]!["blocks"]!.DeepClone(), b =>
                {
                    if (b["type"]?.GetValue<string>() == "menu") found.Add(b["settings"]!["menu"]!.GetValue<string>());
                    return b;
                });
            return found;
        }
        // no menu at all: the blocks are left out with a warning that names its code and values
        var none = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor" });
        Assert.Equal(["footer", "header"], none["warnings"].AsArray().Where(w => w!["code"]!.GetValue<string>() == "menu_missing").Select(w => w!["params"]!["kind"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.Empty(await MenuIds(none["addedParts"].AsArray().Select(p => Id(p!))));
        Assert.True((await A.Get($"/sites/{Id(site)}/theme/suggest")).Body.Same("""{ "suggested": { "headerMenuId": null, "footerMenuId": null } }"""));
        // a menu "Main" (the only menu): both blocks show it
        var main = (await A.Post($"/sites/{Id(site)}/menus", new { name = "Main", items = Array.Empty<object>() })).Body!;
        Assert.True((await A.Get($"/sites/{Id(site)}/theme/suggest"))["suggested"].Same($$"""{ "headerMenuId": "{{Id(main)}}", "footerMenuId": "{{Id(main)}}" }"""));
        await A.Post($"/sites/{Id(site)}/theme", new { restore = none["undo"].DeepClone() });
        var first = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor" });
        var second = (await A.Post($"/sites/{Id(site)}/menus", new { name = "Legal", items = Array.Empty<object>() })).Body!;
        Assert.Empty(first["warnings"].AsArray().Where(w => w!["code"]!.GetValue<string>() == "menu_missing"));
        Assert.Equal([Id(main)], (await MenuIds(first["addedParts"].AsArray().Select(p => Id(p!)))).Distinct());
        // asked for: the footer shows another menu
        var asked = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", footerMenuId = Id(second) });
        foreach (var part in asked["addedParts"].AsArray())
            Assert.Equal([part!["kind"]!.GetValue<string>() == "footer" ? Id(second) : Id(main)], (await MenuIds([Id(part)])).Distinct());
        // the menu a foreign site has is refused
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/other" }""");
        var foreign = (await A.Post($"/sites/{Id(other)}/menus", new { name = "F", items = Array.Empty<object>() })).Body!;
        var bad = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", headerMenuId = Id(foreign) });
        Assert.Equal((400, "unknown_menu"), (bad.Status, bad.Code));
        // every warning is { code, message, params }
        foreach (var w in none["warnings"].AsArray().Concat(first["warnings"].AsArray())) Assert.Equal(["code", "message", "params"], w!.SortedKeys());
    }

    [SkippableFact]
    public async Task ANewSiteCanStartFromATheme_ItsTokensItsHeaderAndFooterAndThePagesPicked_WithLinksBetweenThem()
    {
        await StartWithHarbor();
        var res = await A.Post("/sites", new { name = "Studio", pathPrefix = "/studio", themeId = "harbor", scheme = "pine", pages = new[] { "services", "pricing", "contact" } });
        Assert.Equal((201, null), (res.Status, res.Code));
        res.Body.AssertHolds("""{ "themeId": "harbor", "themeScheme": "pine" }""");
        Assert.Equal("#1f5a47", res["theme"]!["colors"]!["primary"]!.GetValue<string>());
        Assert.NotNull(res["header"]);
        Assert.NotNull(res["footer"]);
        var pages = (await A.Get($"/sites/{Id(res.Body!)}/pages?size=100")).Items;
        Assert.Equal(["Contact", "Pricing", "Services", "Studio"], pages.Select(p => p!["title"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        // links between the picked pages point at the site's pages; a link to a page that was not picked is `#`
        var ids = pages.Select(p => Id(p!)).ToHashSet();
        var services = (await A.Get($"/pages/{Id(pages.Single(p => p!["title"]!.GetValue<string>() == "Services")!)}")).Body!;
        var links = new List<JsonNode>();
        void Collect(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                if (o["type"]?.GetValue<string>() == "page" || (o["type"]?.GetValue<string>() == "url" && o["url"]?.GetValue<string>() == "#")) links.Add(o);
                foreach (var (_, v) in o) Collect(v);
            }
            else if (n is JsonArray a) foreach (var x in a) Collect(x);
        }
        Collect(services["document"]);
        Assert.NotEmpty(links);
        Assert.All(links, l => Assert.True(l["type"]!.GetValue<string>() != "page" || ids.Contains(l["pageId"]!.GetValue<string>())));
        // the site is on the theme and its parts are in the library
        Assert.Equal(1, (await A.Get("/themes/harbor"))["usedBy"].GetValue<int>());
        Assert.Equal(1, (await A.Get($"/sites/{Id(res.Body!)}/parts?kind=header"))["total"].GetValue<int>());
        // the form block of the contact page got a new form
        Assert.Contains(res["warnings"]!.AsArray(), w => w!["code"]!.GetValue<string>() == "form_created");
    }

    [SkippableFact]
    public async Task PicturesOfATheme_SvgToo_BecomeMediaOfTheSiteWithTheAltTextThePackageDeclares_AndTheServedFileIsSandboxed()
    {
        await StartWithHarbor();
        var res = await A.Post("/sites", new { name = "Pics", pathPrefix = "/pics", themeId = "harbor", pages = new[] { "home", "about" } });
        Assert.Equal((201, null), (res.Status, res.Code));
        Assert.DoesNotContain(res["warnings"]!.AsArray(), w => w!["code"]!.GetValue<string>() == "media_skipped");
        var media = (await A.Get($"/sites/{Id(res.Body!)}/media?size=100")).Items;
        Assert.True(media.Count > 3);
        Assert.All(media, m => Assert.True(m!["mime"]!.GetValue<string>() == "image/svg+xml" && m["path"]!.GetValue<string>().Contains("/theme/harbor/", StringComparison.Ordinal)));
        // the alt text of the package, not the file name
        Assert.Contains(media, m => m!["alt"]!.GetValue<string>().StartsWith("Abstract harbour front: a row of quay houses", StringComparison.Ordinal));
        Assert.DoesNotContain(media, m => m!["alt"]!.GetValue<string>() == m["name"]!.GetValue<string>());
        // and the served file is sandboxed
        var served = await A.Fetch(media[0]!["url"]!.GetValue<string>());
        Assert.Equal((200, "image/svg+xml", "sandbox; default-src 'none'; style-src 'unsafe-inline'"), (served.Status, served.Header("Content-Type"), served.Header("Content-Security-Policy")));
    }

    private static void DotsTheme(List<ThemePackageFile> files, JsonObject manifest)
    {
        files.Add(ThemePackageFile.OfBytes("assets/dot.png", SiteTestHost.Png));
        files.Add(ThemePackageFile.OfBytes("assets/plain.png", SiteTestHost.Png));
        SetText(files, "pages/dots.json", """
            { "name": "Dots", "description": "", "slug": "dots", "seo": { "title": "", "description": "" },
              "document": { "version": 1, "blocks": [
                { "id": "a1", "type": "image", "settings": { "image": "assets/dot.png", "imageAlt": "" } },
                { "id": "a2", "type": "image", "settings": { "image": "assets/plain.png" } } ] } }
            """);
        ((JsonArray)manifest["pages"]!).Add("dots");
    }

    [SkippableFact]
    public async Task APictureAThemeMarksDecorative_AltIsEmpty_StaysDecorative_APictureWithNoAltFallsBackToItsFileName_BothInTheFolderOfTheTheme()
    {
        await StartWithHarbor(package: Pack("harbor", DotsTheme));
        var site = await A.Site();
        var res = await A.Post($"/sites/{Id(site)}/theme/add", new { themeId = "harbor", pages = new[] { "dots" } });
        Assert.Equal(201, res.Status);
        var media = (await A.Get($"/sites/{Id(site)}/media?size=100")).Items;
        Assert.Equal(2, media.Count);
        Assert.All(media, m => Assert.Contains("/theme/harbor/", m!["path"]!.GetValue<string>()));
        Assert.Equal(1, media.Count(m => m!["decorative"]!.GetValue<bool>()));
        var stored = await H.Service.Store.AllMediaAsync(Id(site));
        var dot = stored.Single(m => m.FileName.StartsWith("dot", StringComparison.Ordinal));
        Assert.Equal(("", true), (dot.Alt, dot.Decorative));
        var plain = stored.Single(m => m.FileName.StartsWith("plain", StringComparison.Ordinal));
        Assert.Equal((plain.FileName, false), (plain.Alt, plain.Decorative));
    }

    [SkippableFact]
    public async Task PagesAndSectionsOfTheThemeCanBeAddedLater_DraftsWithFreeAddresses_LinksKept_NothingPublished()
    {
        await StartWithHarbor();
        var site = await A.Site();
        await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", chrome = "keep" });
        await A.Page(Id(site), """{ "title": "Pricing already", "slug": "pricing", "document": { "version": 1, "blocks": [] } }""");
        var res = await A.Post($"/sites/{Id(site)}/theme/add", new { pages = new[] { "pricing", "contact", "services" }, sections = new[] { "cta-band" } });
        Assert.Equal(201, res.Status);
        Assert.Single(res["parts"].AsArray());
        Assert.Equal(["pricing-2", "contact", "services"], res["pages"].AsArray().Select(p => p!["slug"]!.GetValue<string>()));
        Assert.Contains(res["warnings"].AsArray(), w => w!["code"]!.GetValue<string>() == "form_created");
        var pages = (await A.Get($"/sites/{Id(site)}/pages?size=100")).Items;
        // the home page and the pages: 'Pricing already' and the three added
        Assert.Equal(5, pages.Count(p => p!["state"]!.GetValue<string>() == "draft"));
        Assert.Empty((await A.Get($"/sites/{Id(site)}/versions")).Items);
        Assert.StartsWith("Harbor: ", (await A.Get($"/sites/{Id(site)}/parts?kind=shared")).Items[0]!["name"]!.GetValue<string>());
    }

    [SkippableFact]
    public async Task AddingFromATheme_UnknownIdsAnEmptyRequestAndASiteOnTheBuiltInLookAre400()
    {
        await StartWithHarbor();
        var site = await A.Site();
        var manifest = (await A.Get("/themes/harbor"))["manifest"];
        var section = manifest["sections"]![0]!.GetValue<string>();
        var ok = await A.Post($"/sites/{Id(site)}/theme/add", new { themeId = "harbor", sections = new[] { section } });
        Assert.Equal((201, 1), (ok.Status, ok["parts"].AsArray().Count));
        var cases = new (object Body, string Code)[]
        {
            (new { themeId = "harbor", pages = new[] { "nope" } }, "unknown_theme_page"),
            (new { themeId = "harbor", sections = new[] { "nope" } }, "unknown_theme_section"),
            (new { themeId = "harbor" }, "required"),
            (new { pages = new[] { "home" } }, "required"),
        };
        foreach (var (body, code) in cases)
        {
            var res = await A.Post($"/sites/{Id(site)}/theme/add", body);
            Assert.Equal((System.Text.Json.JsonSerializer.Serialize(body), 400, code), (System.Text.Json.JsonSerializer.Serialize(body), res.Status, res.Code));
        }
    }

    [SkippableFact]
    public async Task ANewSiteWithAnUnknownThemeSchemeOrPageIs400_AndLeavesNoSiteBehind()
    {
        await StartWithHarbor();
        var cases = new (object Body, string Code)[]
        {
            (new { themeId = "nope" }, "unknown_theme"),
            (new { themeId = "harbor", scheme = "neon" }, "unknown_scheme"),
            (new { themeId = "harbor", pages = new[] { "nope" } }, "unknown_theme_page"),
            (new { pages = new[] { "home" } }, "required"),
        };
        foreach (var (extra, code) in cases)
        {
            var body = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(extra))!.AsObject();
            body["name"] = "X";
            body["pathPrefix"] = "/x";
            var res = await A.Post("/sites", body);
            Assert.Equal((400, code), (res.Status, res.Code));
        }
        Assert.Equal(0, (await A.Get("/sites"))["total"].GetValue<int>());
    }

    [SkippableFact]
    public async Task AddressesUnderAMountOfTheServerAreRefusedAtApplyToo_ATheme_StoredByAnOlderServerCannotPutAPageThere()
    {
        await StartWithHarbor(o => o.ServerSegments = () => ["shop"]);
        // an older server stored this theme: its page `pricing` lives at /shop (the install check refuses it today, so it is written into the store)
        var record = (await H.Service.Store.GetThemeAsync("harbor"))!;
        var files = (await H.Service.Store.ReadThemeFilesAsync("harbor")).ToList();
        var at = files.FindIndex(f => f.Path == "pages/pricing.json");
        var page = (JsonObject)JsonNode.Parse(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(files[at].Content)))!;
        page["slug"] = "/shop";
        files[at] = files[at] with { Content = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(page.ToJsonString())) };
        await H.Service.Store.SaveThemeAsync(record, files, true);
        var site = await A.Site();
        var add = await A.Post($"/sites/{Id(site)}/theme/add", new { themeId = "harbor", pages = new[] { "pricing" } });
        Assert.Equal((409, "reserved_address"), (add.Status, add.Code));
        var fresh = await A.Post("/sites", new { name = "New", pathPrefix = "/new", themeId = "harbor", pages = new[] { "pricing" } });
        Assert.Equal((409, "reserved_address"), (fresh.Status, fresh.Code));
        Assert.Equal(1, (await A.Get("/sites"))["total"].GetValue<int>());
    }

    [SkippableFact]
    public async Task AFreeAddressIsPickedWhenAThemePageWantsTheFirstSegmentOfAnotherSitesPrefix_OnASiteAtTheRoot()
    {
        await StartWithHarbor(package: Pack("harbor", (files, manifest) =>
        {
            var text = TextOf(files, "pages/pricing.json").Replace("\"slug\": \"pricing\"", "\"slug\": \"blog\"");
            Assert.Contains("\"slug\": \"blog\"", text);
            SetText(files, "pages/pricing.json", text);
        }));
        var root = await A.Site("""{ "name": "Root", "pathPrefix": "" }""");
        await A.Site("""{ "name": "Blog", "pathPrefix": "/blog" }""");
        var res = await A.Post($"/sites/{Id(root)}/theme/add", new { themeId = "harbor", pages = new[] { "pricing" } });
        Assert.Equal(201, res.Status);
        Assert.Equal("blog-2", res["pages"][0]!["slug"]!.GetValue<string>());
    }

    [SkippableFact]
    public async Task APreviewAnswers409RenderOnClient_AfterTheSiteAndTheThemeAreChecked()
    {
        await StartWithHarbor();
        var site = await A.Site();
        var preview = await A.Post($"/sites/{Id(site)}/preview", new { pageId = Id(site, "homePageId") });
        Assert.Equal((409, "render_on_client"), (preview.Status, preview.Code));
        Assert.Equal(404, (await A.Post("/sites/nope/preview", new { pageId = "x" })).Status);
        var theme = await A.Post("/themes/harbor/preview", new { page = "about" });
        Assert.Equal((409, "render_on_client"), (theme.Status, theme.Code));
        Assert.Equal(404, (await A.Post("/themes/nope/preview", new { page = "about" })).Status);
    }

    [SkippableFact]
    public async Task ASiteJsonNamesItsTheme_BaseUntilOneIsApplied()
    {
        await Start();
        var site = await A.Site();
        site.AssertHolds("""{ "themeId": "base", "themeVersion": null, "themeScheme": null }""");
        Assert.Equal("base", Id((await A.Get("/sites")).Items[0]!, "themeId"));
    }
}

public sealed class SiteThemeApplyMemoryTests() : SiteThemeApplyTests(SiteStoreKind.Memory);

public sealed class SiteThemeApplySqliteTests() : SiteThemeApplyTests(SiteStoreKind.Sqlite);

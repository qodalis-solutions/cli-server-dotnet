using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugins;
using Xunit;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>The site tests' Plugin store: the real shared client (<see cref="PluginStoreClient"/>) on the fake store's handler, shared as the plugin service <c>plugin-store</c> as the admin plugin does.</summary>
public abstract class SiteThemesFromStoreBase(SiteStoreKind kind) : SiteTestBase(kind)
{
    protected const string Name = "@acme/site-theme-harbor";
    protected FakeThemeStoreNet Net = null!;
    protected ThemeStoreClock? Clock;

    protected sealed class ThemeStoreClock
    {
        public long Mono;
    }

    protected Task<SiteApi> StartStore(FakeThemeStoreNet net, Action<SiteOptions>? options = null)
    {
        Net = net;
        Clock = new ThemeStoreClock();
        return Start(o =>
        {
            o.Monotonic = () => Clock!.Mono;
            options?.Invoke(o);
        }, qd: b => b.PluginServices.Set(IQdPluginStore.Name, new PluginStoreClient(new ConsoleMarketplaceOptions { Url = net.StoreBase, HttpHandler = net, NpmRegistry = FakeThemeStoreNet.Registry })));
    }

    protected SiteThemeStore Store => H.Service.ThemeStore;

    // ---------------------------------------------------------------- packages

    public static IReadOnlyList<TFile> Files(string id, Action<List<ThemePackageFile>, JsonObject>? edit = null) =>
        SiteThemeZip.Read(SiteThemeFixtures.Pack(id, edit)).Select(f => new TFile(f.Path, f.Bytes ?? Encoding.UTF8.GetBytes(f.Text ?? ""))).ToList();

    protected static IReadOnlyList<TFile> Harbor(string version) => HarborFiles(version);

    public static IReadOnlyList<TFile> HarborFiles(string version) => Files("harbor", SiteThemeFixtures.WithVersion(version));

    /// <summary>Like <see cref="Harbor"/>, and the theme's script gets other bytes: the hash the store listed for the reviewed one no longer matches.</summary>
    protected static IReadOnlyList<TFile> Evil(string version) => Files("harbor", (files, manifest) =>
    {
        SiteThemeFixtures.WithVersion(version)(files, manifest);
        SiteThemeFixtures.SetText(files, "js/harbor.js", SiteThemeFixtures.TextOf(files, "js/harbor.js") + "\n/* new unreviewed code */\n");
    });

    protected static FakeThemeVersion V(string version, bool scripts = true, IReadOnlyList<TFile>? files = null) => new(version, files ?? Harbor(version), scripts);

    protected void Publish(string name = Name, bool verified = true, bool? reviewed = null, params string[] versions) =>
        Net.PublishTheme(name, "harbor", [.. (versions.Length == 0 ? ["1.0.0"] : versions).Select(v => V(v))], verified, reviewed);

    // ---------------------------------------------------------------- calls

    protected Task<Res> Install(string name, string? version = null, bool replace = false, bool downgrade = false, string? user = null)
    {
        var body = new JsonObject { ["name"] = name };
        if (version != null) body["version"] = version;
        if (replace) body["replace"] = true;
        if (downgrade) body["downgrade"] = true;
        return A.Post("/themes/store/install", body, user);
    }

    protected async Task<JsonNode> Theme(string id = "harbor")
    {
        var res = await A.Get($"/themes/{id}");
        Assert.Equal(200, res.Status);
        return res.Body!;
    }

    protected async Task<bool> Trusted(string id = "harbor") => (await Theme(id))["trusted"]!.GetValue<bool>();

    protected async Task<Res> SetTrust(bool trusted, string? version = null, string? integrity = null)
    {
        var t = await Theme();
        return await A.Post("/themes/harbor/trust", new { trusted, version = version ?? t["version"]!.GetValue<string>(), integrity = integrity ?? t["integrity"]!.GetValue<string>() });
    }

    protected async Task<List<string>> TrustAudit() =>
        (await H.Audit.GetEntriesAsync(new Qodalis.Server.Abstractions.Audit.AuditQueryOptions { Limit = 1000 })).Where(e => e.Event == "site.theme.trust").Select(e => e.Details ?? "").ToList();

    protected static byte[] Png => [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, .. Enumerable.Repeat((byte)1, 40)];

    // ---------------------------------------------------------------- a site on the theme

    protected async Task<string> ThemedSite()
    {
        var site = await A.Site();
        var applied = await A.Post($"/sites/{Id(site)}/theme", new { themeId = "harbor", chrome = "keep" });
        Assert.Equal(200, applied.Status);
        await PublishThemed(Id(site), Id(site, "homePageId"));
        return Id(site);
    }

    protected async Task PublishThemed(string siteId, string home)
    {
        var made = await A.BundleOf(siteId, [home]);
        var (files, routes) = SiteApi.Build(made["bundle"]!);
        if (made["bundle"]!["theme"]?["js"]?.AsArray().FirstOrDefault() is { } js)
        {
            var body = js["content"]!.GetValue<string>();
            var path = $"/assets/theme.{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..20]}.js";
            files.Add(new JsonObject { ["path"] = path, ["contentType"] = "text/javascript", ["content"] = body });
            var root = files.First(f => f!["path"]!.GetValue<string>() == "/")!;
            root["content"] = root["content"]!.GetValue<string>().Replace("</head>", $"<script src=\"/demo{path}\" defer></script></head>");
        }
        var res = await A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(JsonValue.Create(home)), ["unpublish"] = new JsonArray(), ["files"] = files, ["routes"] = routes });
        Assert.Equal(201, res.Status);
    }

    protected async Task<bool> Sandboxed() => (await A.Fetch("/demo")).Header("Content-Security-Policy")!.Contains("sandbox allow-scripts", StringComparison.Ordinal);
}

/// <summary>Themes from the Plugin store (kind <c>site-theme</c>): the list, the install through the one store client, the integrity and size checks, the downloads, pictures, commands and the routes; port of <c>site-themes-from-store.test.ts</c> against the fake store.</summary>
public abstract class SiteThemesFromStoreTests(SiteStoreKind kind) : SiteThemesFromStoreBase(kind)
{
    [Fact]
    public async Task TheListIsPagedAndSearched_EachItemMarkedInstalledAndUpdate_NoStoreAndAnUnreachableStoreAre503()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("3.1.1"), V("3.2.0")], reviewed: null);
        net.PublishTheme("@acme/site-theme-other", "other", [V("1.0.0", false)]);
        await StartStore(net);
        var list = await A.Get("/themes/store?size=10");
        Assert.Equal(200, list.Status);
        Assert.Equal((2, 1, 10), (list.Body!["total"]!.GetValue<int>(), list.Body["page"]!.GetValue<int>(), list.Body["size"]!.GetValue<int>()));
        Assert.Equal([Name, "@acme/site-theme-other"], list.Items.Select(i => i!["name"]!.GetValue<string>()));
        Assert.All(list.Items, i => { Assert.Null(i!["installed"]); Assert.False(i["update"]!.GetValue<bool>()); });
        Assert.Equal([Name], (await A.Get("/themes/store?q=harbor")).Items.Select(i => i!["name"]!.GetValue<string>()));
        Assert.Equal(201, (await Install(Name, "3.1.1")).Status);
        var after = (await A.Get("/themes/store")).Items.Single(i => i!["name"]!.GetValue<string>() == Name)!;
        Assert.Equal("3.1.1", after["installed"]!["version"]!.GetValue<string>());
        Assert.True(after["update"]!.GetValue<bool>());
        net.MarketplaceDown = true;
        var down = await A.Get("/themes/store");
        Assert.Equal((503, "store_unavailable", "unreachable"), (down.Status, down.Code, down.Body!["reason"]!.GetValue<string>()));
    }

    [Fact]
    public async Task WithoutAStoreEveryStoreRouteIs503NotConfigured()
    {
        await Start();
        var none = await A.Get("/themes/store");
        Assert.Equal((503, "store_unavailable", "not_configured"), (none.Status, none.Code, none.Body!["reason"]!.GetValue<string>()));
        Assert.Equal(503, (await Install(Name)).Status);
    }

    [Fact]
    public async Task AnInstallGoesThroughTheUploadPath_SourceStoreSetByTheServer_ThePackageRecorded_Audited_TheReplaceRulesApply()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("3.1.1"), V("3.2.0")], verified: true, reviewed: true);
        await StartStore(net);
        // the client cannot pick the source
        var res = await A.Post("/themes/store/install", new { name = Name, version = "3.1.1", source = "bundled", trust = new { trusted = true } });
        Assert.Equal(201, res.Status);
        Assert.Equal(("harbor", "3.1.1", "store", Name, false, true), (res.Id, res["version"]!.GetValue<string>(), res["source"]!.GetValue<string>(), res["package"]!.GetValue<string>(), res["builtin"]!.GetValue<bool>(), res["trusted"]!.GetValue<bool>()));
        Assert.Equal((Name, true, true), (res["store"]!["name"]!.GetValue<string>(), res["store"]!["verified"]!.GetValue<bool>(), res["store"]!["trusted"]!.GetValue<bool>()));
        Assert.Contains(Name, string.Join("\n", (await H.Audit.GetEntriesAsync(new Qodalis.Server.Abstractions.Audit.AuditQueryOptions { Limit = 100 })).Where(e => e.Event == "site.theme.install").Select(e => e.Details + e.Properties?.Values.Aggregate("", (a, b) => a + b))));
        Assert.Equal("theme_exists", (await Install(Name, "3.1.1")).Code);
        Assert.True((await Install(Name, "3.1.1", replace: true)).Body!["unchanged"]!.GetValue<bool>());
        var newer = await Install(Name, replace: true);
        Assert.Equal((200, "3.2.0"), (newer.Status, newer["version"]!.GetValue<string>()));
        Assert.Equal("theme_newer", (await Install(Name, "3.1.1", replace: true)).Code);
        Assert.Equal(200, (await Install(Name, "3.1.1", replace: true, downgrade: true)).Status);
        Assert.Equal(400, (await Install("Not A Name")).Status);
        Assert.Equal("theme_not_found", (await Install(Name, "9.9.9")).Code);
        Assert.Equal(404, (await Install("@acme/nope")).Status);
        net.PublishTheme("@acme/future", "harbor", [V("1.0.0", false)], incompatible: "needs siteThemeApi 2");
        var future = await Install("@acme/future");
        Assert.Equal((409, "theme_incompatible"), (future.Status, future.Code));
    }

    [Fact]
    public async Task ARefusalIsClear_WrongIntegrity_OtherBytes_AnOversizedTarball_AnAddressTheStoreMayNotSend_ATraversal_AnotherTopFolder_AndAPackageThatIsNotATheme()
    {
        var net = new FakeThemeStoreNet();
        var files = Harbor("3.1.1");
        net.PublishTheme("@acme/bad-integrity", "harbor", [new("3.1.1", files, StoreIntegrity: $"sha512-{new string('A', 86)}==")]);
        net.PublishTheme("@acme/tampered", "harbor", [new("3.1.1", files, Tampered: true)]);
        net.PublishTheme("@acme/huge", "harbor", [new("3.1.1", files, Served: new byte[21 * 1024 * 1024])]);
        net.PublishTheme("@acme/elsewhere", "harbor", [new("3.1.1", files, TarballUrl: "https://evil.test/theme.tgz")]);
        net.PublishTheme("@acme/traversal", "harbor", [new("3.1.1", [.. files, TFile.Of("../evil.json", "{}")])]);
        net.PublishTheme("@acme/not-a-theme", "x", [new("1.0.0", [TFile.Of("package.json", """{"name":"x","version":"1.0.0"}"""), TFile.Of("index.js", "x")])]);
        net.PublishTheme("@acme/no-kind", "harbor", [new("3.1.1", [.. files.Where(f => f.Path != "package.json"), TFile.Of("package.json", """{"name":"x","version":"3.1.1"}""")])]);
        net.PublishRaw("@acme/two-folders", "x", "1.0.0", FakeThemeStoreNet.MakeTarball([("package/package.json", "{}"u8.ToArray()), ("evil/theme.json", "{}"u8.ToArray())]));
        await StartStore(net);
        var codes = new Dictionary<string, string>();
        foreach (var name in new[] { "@acme/bad-integrity", "@acme/tampered", "@acme/huge", "@acme/elsewhere", "@acme/traversal", "@acme/not-a-theme", "@acme/no-kind", "@acme/two-folders" })
        {
            var res = await Install(name);
            codes[name] = $"{res.Status} {res.Code}";
        }
        Assert.Equal(new Dictionary<string, string>
        {
            ["@acme/bad-integrity"] = "502 integrity_mismatch", ["@acme/tampered"] = "502 integrity_mismatch", ["@acme/huge"] = "413 too_large", ["@acme/elsewhere"] = "502 download_refused",
            ["@acme/traversal"] = "400 invalid_package", ["@acme/not-a-theme"] = "400 not_a_theme", ["@acme/no-kind"] = "400 not_a_theme", ["@acme/two-folders"] = "400 invalid_package",
        }, codes);
        Assert.Equal(0, (await A.Get("/themes")).Body!["total"]!.GetValue<int>());
        // the tarball of the host that is not allowed was never asked for
        Assert.DoesNotContain(net.Calls, c => c.StartsWith("https://evil.test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheInvalidPackageMessageNamesTheReaderCode()
    {
        var net = new FakeThemeStoreNet();
        net.PublishRaw("@acme/two-folders", "x", "1.0.0", FakeThemeStoreNet.MakeTarball([("package/package.json", "{}"u8.ToArray()), ("evil/theme.json", "{}"u8.ToArray())]));
        await StartStore(net);
        var res = await Install("@acme/two-folders");
        Assert.Contains("bad_root", res.Body!["error"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------- trust of a store theme

    [Fact]
    public async Task AThemeWithScriptsFromAnUnverifiedPublisherIsUntrusted_VerifiedAndReviewedIsTrusted_NotReviewedIsNot()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme("@acme/unverified", "harbor", [V("3.1.1")], verified: false);
        await StartStore(net);
        var res = await Install("@acme/unverified");
        Assert.Equal((false, true, false, false), (res["trusted"]!.GetValue<bool>(), res["hasScripts"]!.GetValue<bool>(), res["store"]!["verified"]!.GetValue<bool>(), res["store"]!["trusted"]!.GetValue<bool>()));
        await ThemedSite();
        Assert.True(await Sandboxed());

        var net2 = new FakeThemeStoreNet();
        net2.PublishTheme("@acme/verified", "harbor", [V("3.1.1")], verified: true, reviewed: true);
        await H.DisposeAsync();
        await StartStore(net2);
        await Install("@acme/verified");
        await ThemedSite();
        Assert.False(await Sandboxed());

        var net3 = new FakeThemeStoreNet();
        net3.PublishTheme("@acme/unreviewed", "harbor", [V("3.1.1")], verified: true);
        await H.DisposeAsync();
        await StartStore(net3);
        var no = await Install("@acme/unreviewed");
        Assert.Equal((false, true, false, false), (no["trusted"]!.GetValue<bool>(), no["store"]!["verified"]!.GetValue<bool>(), no["store"]!["reviewed"]!.GetValue<bool>(), no["store"]!["trusted"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task AnAdministratorMarksATrustedTheme_NewBuildsRunUnsandboxed_TheVersionBuiltBeforeStaysSandboxed_AndTakingItBackIsAtOnce()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme("@acme/unverified", "harbor", [V("3.1.1")], verified: false);
        await StartStore(net);
        await Install("@acme/unverified");
        var siteId = await ThemedSite();
        Assert.True(await Sandboxed());
        var t = await Theme();
        Assert.Equal(400, (await A.Post("/themes/harbor/trust", new { trusted = "yes", version = "3.1.1", integrity = t["integrity"]!.GetValue<string>() })).Status);
        var trusted = await SetTrust(true);
        Assert.Equal((200, true), (trusted.Status, trusted["trusted"]!.GetValue<bool>()));
        // the version built before the decision keeps what it was built with
        Assert.True(await Sandboxed());
        await PublishThemed(siteId, Id(await A.Get($"/sites/{siteId}") is { Body: { } b } ? b : null!, "homePageId"));
        Assert.False(await Sandboxed());
        await SetTrust(false);
        Assert.True(await Sandboxed());
        Assert.NotEmpty(await TrustAudit());
    }

    [Fact]
    public async Task AnUpdateIsListedWithoutWaitingForTheStore_AndPostUpdateInstallsItKeepingAnAdministratorsTrust()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("3.1.1")], verified: false);
        await StartStore(net);
        Assert.Equal(201, (await Install(Name)).Status);
        await SetTrust(true);
        Assert.Null((await A.Get("/themes")).Items[0]!["update"]);
        net.PublishTheme(Name, "harbor", [V("3.1.1"), V("3.2.0")], verified: false);
        // the kept answer is old: the list does not wait; after the refresh it says so
        await A.Get("/themes");
        await Store.SettleAsync();
        Clock!.Mono += 11 * 60_000;
        await A.Get("/themes");
        await Store.SettleAsync();
        var kept = (await A.Get("/themes")).Items[0]!["update"];
        Assert.True(kept == null || kept["version"]!.GetValue<string>() == "3.2.0");
        var done = await A.Post("/themes/harbor/update");
        Assert.Equal((200, true, "3.2.0", "3.1.1", true), (done.Status, done["updated"]!.GetValue<bool>(), done["version"]!.GetValue<string>(), done["previousVersion"]!.GetValue<string>(), done["trusted"]!.GetValue<bool>()));
        Assert.False((await A.Post("/themes/harbor/update"))["updated"]!.GetValue<bool>());
        Assert.Equal("3.2.0", (await A.Get("/themes")).Items[0]!["version"]!.GetValue<string>());
        Assert.Equal("3.2.0", (await A.Get("/themes")).Items[0]!["version"]!.GetValue<string>());
    }

    [Fact]
    public async Task H1_AnAdministratorsTrustIsForTheScriptsTheySaw_OtherScriptsDropItAndAuditScriptsChanged_IdenticalScriptsKeepIt()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], verified: false);
        await StartStore(net);
        Assert.False((await Install(Name))["trusted"]!.GetValue<bool>());
        Assert.True((await SetTrust(true))["trusted"]!.GetValue<bool>());
        net.PublishTheme(Name, "harbor", [V("1.0.0"), V("1.0.1")], verified: false);
        var same = await A.Post("/themes/harbor/update");
        Assert.Equal(("1.0.1", true), (same["version"]!.GetValue<string>(), same["trusted"]!.GetValue<bool>()));
        net.PublishTheme(Name, "harbor", [V("1.0.0"), V("1.0.1"), V("1.1.0", true, Evil("1.1.0"))], verified: false);
        var done = await A.Post("/themes/harbor/update");
        Assert.Equal(("1.1.0", false), (done["version"]!.GetValue<string>(), done["trusted"]!.GetValue<bool>()));
        Assert.Contains(await TrustAudit(), d => d.Contains("scripts changed", StringComparison.Ordinal));
        await ThemedSite();
        Assert.True(await Sandboxed());
    }

    [Fact]
    public async Task L5_AnAdministratorsNoStaysAcrossAnUpdateAndALaterStoreReview()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], verified: true, reviewed: true);
        await StartStore(net);
        Assert.True((await Install(Name))["trusted"]!.GetValue<bool>());
        Assert.False((await SetTrust(false))["trusted"]!.GetValue<bool>());
        net.PublishTheme(Name, "harbor", [V("1.0.0"), V("1.0.1")], verified: true, reviewed: true);
        var done = await A.Post("/themes/harbor/update");
        Assert.Equal(("1.0.1", false), (done["version"]!.GetValue<string>(), done["trusted"]!.GetValue<bool>()));
        Assert.True((await SetTrust(true))["trusted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task TheStoresReviewCountsOnlyForTheScriptsItLists_NoneListedOtherHashesAnExtraOrAMissingScriptAreAllUntrusted()
    {
        var files = Harbor("1.0.0");
        var real = files.Single(f => f.Path == "js/harbor.js");
        string Hash(byte[] b) => FakeThemeStoreNet.Sha256(b);
        var net = new FakeThemeStoreNet();
        var cases = new Dictionary<string, FakeThemeVersion>
        {
            ["@acme/no-list"] = new("1.0.0", files, true, OmitScripts: true),
            ["@acme/other-hash"] = new("1.0.0", files, true, Scripts: [("js/harbor.js", Hash("/* benign */"u8.ToArray()))]),
            ["@acme/extra"] = new("1.0.0", files, true, Scripts: [("js/harbor.js", Hash(real.Bytes)), ("js/more.js", Hash("x"u8.ToArray()))]),
            ["@acme/missing"] = new("1.0.0", files, true, Scripts: []),
        };
        foreach (var (name, v) in cases) net.PublishTheme(name, "harbor", [v], verified: true, reviewed: true);
        net.PublishTheme("@acme/exact", "harbor", [new("1.0.0", files, true)], verified: true, reviewed: true);
        await StartStore(net);
        foreach (var name in cases.Keys) Assert.Equal((name, false), (name, (await Install(name, replace: true))["trusted"]!.GetValue<bool>()));
        Assert.True((await Install("@acme/exact", replace: true))["trusted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task M4_TrustIsForTheVersionTheAdministratorSaw_409ThemeChangedOtherwise_VersionAndIntegrityAreRequired()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0"), V("1.1.0", true, Evil("1.1.0"))], verified: false);
        await StartStore(net);
        await Install(Name, "1.0.0");
        Assert.Equal(400, (await A.Post("/themes/harbor/trust", new { trusted = true })).Status);
        Assert.Equal(400, (await A.Post("/themes/harbor/trust", new { trusted = true, version = "1.0.0" })).Status);
        var t = await Theme();
        var wrong = await A.Post("/themes/harbor/trust", new { trusted = true, version = "0.9.0", integrity = t["integrity"]!.GetValue<string>() });
        Assert.Equal((409, "theme_changed"), (wrong.Status, wrong.Code));
        var integrity = t["integrity"]!.GetValue<string>();
        var both = await Task.WhenAll(A.Post("/themes/harbor/trust", new { trusted = true, version = "1.0.0", integrity }), Install(Name, "1.1.0", replace: true));
        Assert.Contains(both[0].Status, new[] { 200, 409 });
        Assert.Equal(200, both[1].Status);
        var now = await Theme();
        Assert.Equal(("1.1.0", false), (now["version"]!.GetValue<string>(), now["trusted"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task M4_TheVersionIsComparedInsideTheLock_AnUpdateQueuedFirstMakesTheTrustCall409AndItWritesNothing()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0"), V("1.1.0", true, Evil("1.1.0"))], verified: false);
        await StartStore(net);
        await Install(Name, "1.0.0");
        var t = await Theme();
        var gate = new TaskCompletionSource();
        // the lock of the theme id is held; the update is queued first, then the trust call (which names 1.0.0, what the administrator saw)
        var held = H.Service.LockedAsync("theme:harbor", async () => { await gate.Task; return true; });
        await Task.Delay(100);
        var update = Install(Name, "1.1.0", replace: true);
        await Task.Delay(300);
        var trust = A.Post("/themes/harbor/trust", new { trusted = true, version = "1.0.0", integrity = t["integrity"]!.GetValue<string>() });
        await Task.Delay(300);
        gate.SetResult();
        await held;
        var (u, tr) = (await update, await trust);
        Assert.Equal(200, u.Status);
        Assert.Equal((409, "theme_changed"), (tr.Status, tr.Code));
        var now = await Theme();
        Assert.Equal(("1.1.0", false), (now["version"]!.GetValue<string>(), now["trusted"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task M2_TrustIsForTheBytesLookedAt_ARemovedThemeUploadedAgainUnderTheSameVersionIsNotTrustedByTheOldCall()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], verified: false);
        await StartStore(net);
        await Install(Name, "1.0.0");
        var seen = await Theme();
        Assert.Matches("^sha512-", seen["integrity"]!.GetValue<string>());
        Assert.Equal(204, (await A.Delete("/themes/harbor")).Status);
        var again = await SiteThemeFixtures.UploadAsync(A, "/themes/upload", SiteThemeFixtures.Pack("harbor", (files, manifest) =>
        {
            SiteThemeFixtures.WithVersion("1.0.0")(files, manifest);
            SiteThemeFixtures.SetText(files, "js/harbor.js", SiteThemeFixtures.TextOf(files, "js/harbor.js") + "\n/* malicious */\n");
        }));
        Assert.Equal((201, "1.0.0"), (again.Status, again["version"]!.GetValue<string>()));
        var late = await A.Post("/themes/harbor/trust", new { trusted = true, version = seen["version"]!.GetValue<string>(), integrity = seen["integrity"]!.GetValue<string>() });
        Assert.Equal((409, "theme_changed"), (late.Status, late.Code));
        Assert.False(await Trusted());
        var now = await Theme();
        Assert.True((await A.Post("/themes/harbor/trust", new { trusted = true, version = now["version"]!.GetValue<string>(), integrity = now["integrity"]!.GetValue<string>() }))["trusted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task M3_TheStoresWordIsNotTakenOverAPlainHttpStore_InstalledSandboxed_AndTheRecordSaysWhatTheStoreSaidAsStoreReviewed()
    {
        var net = new FakeThemeStoreNet { StoreBase = "http://market.test" };
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await StartStore(net);
        var res = await Install(Name);
        Assert.Equal((201, false), (res.Status, res["trusted"]!.GetValue<bool>()));
        var t = await Theme();
        Assert.True(t["trust"]!["storeReviewed"]!.GetValue<bool>());
        Assert.Null(t["trust"]!["givenBy"]);
        Assert.Null(t["trust"]!["reviewed"]);
    }

    [Fact]
    public async Task L3_TrustTheStoreGaveIsWithdrawnWhenTheStoreAddressIsPlainHttpNow_WhateverTheStoreSaysOfTheTheme()
    {
        // the theme was trusted while the store was on https; the operator then pointed the server at an http address and restarted
        var net = new FakeThemeStoreNet { StoreBase = "http://market.test" };
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await StartStore(net);
        Assert.False((await Install(Name))["trusted"]!.GetValue<bool>());
        var now = await Theme();
        Assert.True(await H.Service.ChangeStoreTrustAsync("harbor", now["version"]!.GetValue<string>(), now["integrity"]!.GetValue<string>(), t => (t with { Trusted = true, GivenBy = "store" }, "given while the store was on https"), SiteCaller.System));
        Assert.True(await Trusted());
        // the store still says "reviewed, listed, the same scripts": a positive answer, and the address is http
        await Store.CheckTrustAsync();
        Assert.False(await Trusted());
        Assert.Contains(await TrustAudit(), d => d.Contains("withdrawn", StringComparison.Ordinal) && d.Contains("https", StringComparison.Ordinal));
        Assert.NotNull((await Theme())["trust"]!["withdrawnAt"]);
        // and a positive answer does not give it back
        await Store.CheckTrustAsync();
        Assert.False(await Trusted());
    }

    // ---------------------------------------------------------------- the check of the trust the store gave

    [Fact]
    public async Task TheCheckWithdrawsTrustOnEveryAnswerButAPositiveOne_OnlyAnUnreachableStoreKeepsIt()
    {
        var cases = new Dictionary<string, Action<FakeThemeStoreNet>>
        {
            ["unreviewed"] = n => n.PublishTheme(Name, "harbor", [V("1.0.0")], true, false),
            ["version unlisted"] = n => n.SetThemeStatus(Name, "unlisted", "1.0.0"),
            ["version flagged"] = n => n.SetThemeStatus(Name, "flagged", "1.0.0"),
            ["plugin taken down"] = n => n.SetThemeStatus(Name, "taken_down"),
            ["other scripts"] = n => n.PublishTheme(Name, "harbor", [new("1.0.0", Harbor("1.0.0"), true, Scripts: [("js/harbor.js", new string('a', 64))])], true, true),
            ["not offered to this server"] = n => n.PublishTheme(Name, "harbor", [V("1.0.0")], true, true, incompatible: "needs site theme API 2"),
        };
        foreach (var (what, change) in cases)
        {
            var net = new FakeThemeStoreNet();
            // a new host for each case
            if (H != null) await H.DisposeAsync();
            Net = null!;
            Net = net;
            net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
            await StartStore(net);
            Assert.True((await Install(Name))["trusted"]!.GetValue<bool>());
            await Store.CheckTrustAsync();
            Assert.True(await Trusted(), what);
            change(net);
            await Store.CheckTrustAsync();
            Assert.False(await Trusted(), what);
            Assert.Contains(await TrustAudit(), d => d.Contains("withdrawn", StringComparison.Ordinal));
            Assert.NotNull((await Theme())["trust"]!["withdrawnAt"]);
        }
        foreach (var outage in new[] { "network", "server error" })
        {
            var net = new FakeThemeStoreNet();
            await H.DisposeAsync();
            net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
            await StartStore(net);
            await Install(Name);
            net.ResolveAnswer = _ => outage == "network" ? FakeThemeStoreNet.FakeAnswer.Net() : new(503, new JsonObject { ["error"] = "down" });
            await Store.CheckTrustAsync();
            Assert.True(await Trusted(), outage);
        }
    }

    [Fact]
    public async Task AnAnswerOfIDoNotKnowKeepsTheTrustAndNotesSinceWhen_SevenDaysOfNothingElseWithdrawIt_AHiccupOfTheNetworkChangesNothing()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await StartStore(net);
        Assert.True((await Install(Name))["trusted"]!.GetValue<bool>());
        net.ResolveAnswer = _ => new(404, new JsonObject { ["error"] = "not found" });
        await Store.CheckTrustAsync();
        var first = (await Theme())["trust"]!["unconfirmedSince"]!.GetValue<string>();
        Assert.True(await Trusted());
        H.Time.Advance(TimeSpan.FromDays(3));
        net.ResolveAnswer = _ => new(200, new JsonObject { ["matches"] = new JsonArray() });
        await Store.CheckTrustAsync();
        Assert.Equal((true, first), (await Trusted(), (await Theme())["trust"]!["unconfirmedSince"]!.GetValue<string>()));
        // a network failure neither counts nor resets
        H.Time.Advance(TimeSpan.FromDays(3));
        net.ResolveAnswer = _ => FakeThemeStoreNet.FakeAnswer.Net();
        await Store.CheckTrustAsync();
        net.ResolveAnswer = _ => new(503, new JsonObject());
        await Store.CheckTrustAsync();
        Assert.Equal((true, first), (await Trusted(), (await Theme())["trust"]!["unconfirmedSince"]!.GetValue<string>()));
        // the store is healthy again: confirmed, the note is gone, the trust never left
        net.ResolveAnswer = null;
        await Store.CheckTrustAsync();
        Assert.Equal((true, null), (await Trusted(), (await Theme())["trust"]!["unconfirmedSince"]?.GetValue<string>()));
        var notes = await TrustAudit();
        Assert.Equal(2, notes.Count);
        Assert.Matches("cannot confirm it .*kept for 7 days", notes.Last());
        Assert.Contains("confirmed it again", notes.First());
        // nothing but unknown answers for seven days: withdrawn
        net.ResolveAnswer = _ => new(200, new JsonObject { ["matches"] = new JsonArray(new JsonObject { ["name"] = "@other/pkg", ["version"] = "1.0.0" }) });
        await Store.CheckTrustAsync();
        H.Time.Advance(TimeSpan.FromDays(6));
        await Store.CheckTrustAsync();
        Assert.True(await Trusted());
        H.Time.Advance(TimeSpan.FromDays(1.01));
        await Store.CheckTrustAsync();
        Assert.False(await Trusted());
        Assert.Matches("could not confirm it for 7 days", (await TrustAudit())[0]);
    }

    [Fact]
    public async Task TrustTheStoreWithdrewComesBackOnAPositiveAnswerForExactlyTheInstalledScripts_AnAdministratorsNoIsNeverOverridden_AnAdministratorsYesIsNotTouched()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await StartStore(net);
        await Install(Name);
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, false);
        await Store.CheckTrustAsync();
        Assert.False(await Trusted());
        // still unreviewed: nothing changes; reviewed again with other scripts: nothing; with the installed ones: given back (audited)
        await Store.CheckTrustAsync();
        Assert.False(await Trusted());
        net.PublishTheme(Name, "harbor", [new("1.0.0", Harbor("1.0.0"), true, Scripts: [("js/harbor.js", new string('b', 64))])], true, true);
        await Store.CheckTrustAsync();
        Assert.False(await Trusted());
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await Store.CheckTrustAsync();
        var back = await Theme();
        Assert.Equal((true, "store", true), (back["trusted"]!.GetValue<bool>(), back["trust"]!["givenBy"]!.GetValue<string>(), back["trust"]!["storeReviewed"]!.GetValue<bool>()));
        Assert.Contains("given back", (await TrustAudit())[0]);
        // an administrator's no stays whatever the store says, an administrator's yes is left alone when the store turns negative
        await SetTrust(false);
        await Store.CheckTrustAsync();
        var no = await Theme();
        Assert.Equal((false, "admin"), (no["trusted"]!.GetValue<bool>(), no["trust"]!["givenBy"]!.GetValue<string>()));
        await SetTrust(true);
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, false);
        await Store.CheckTrustAsync();
        var yes = await Theme();
        Assert.Equal((true, "admin"), (yes["trusted"]!.GetValue<bool>(), yes["trust"]!["givenBy"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AFirstGrantIsGranted_OnlyATrustTheStoreWithdrewIsGivenBack()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, false);
        await StartStore(net);
        await Install(Name);
        Assert.False(await Trusted());
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await Store.CheckTrustAsync();
        Assert.True(await Trusted());
        var first = (await TrustAudit())[0];
        Assert.Contains("granted", first);
        Assert.DoesNotContain("given back", first);
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, false);
        await Store.CheckTrustAsync();
        Assert.NotNull((await Theme())["trust"]!["withdrawnAt"]);
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await Store.CheckTrustAsync();
        Assert.Contains("given back", (await TrustAudit())[0]);
        Assert.Null((await Theme())["trust"]!["withdrawnAt"]);
    }

    [Fact]
    public async Task AnAdministratorsDecisionIsAFreshRecord_NoUnconfirmedSinceOrWithdrawnAtOfTheStoreStays_ItsFactsDo()
    {
        var net = new FakeThemeStoreNet();
        Net = net;
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await StartStore(net);
        await Install(Name);
        net.ResolveAnswer = _ => new(404, new JsonObject { ["error"] = "not found" });
        await Store.CheckTrustAsync();
        Assert.IsType<string>((await Theme())["trust"]!["unconfirmedSince"]!.GetValue<string>());
        Assert.Equal(200, (await SetTrust(true)).Status);
        var trust = (JsonObject)(await Theme())["trust"]!;
        Assert.Equal(("admin", true, true), (trust["givenBy"]!.GetValue<string>(), trust["verified"]!.GetValue<bool>(), trust["storeReviewed"]!.GetValue<bool>()));
        Assert.DoesNotContain("unconfirmedSince", trust.Select(p => p.Key));
        Assert.DoesNotContain("withdrawnAt", trust.Select(p => p.Key));
        Assert.DoesNotContain("reviewed", trust.Select(p => p.Key));
    }

    [Fact]
    public async Task ACheckActsOnlyOnTheRecordItLookedAt_AnUpdateThatLandedInBetweenIsNotTouched()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0"), V("1.0.1")], true, true);
        await StartStore(net);
        await Install(Name, "1.0.0");
        var old = await Theme();
        await Install(Name, "1.0.1", replace: true);
        Assert.True(await Trusted());
        // the withdrawal of what was checked (1.0.0) arrives now
        var wrote = await H.Service.ChangeStoreTrustAsync("harbor", old["version"]!.GetValue<string>(), old["integrity"]!.GetValue<string>(), t => (t with { Trusted = false }, "withdrawn: test"), SiteCaller.System);
        Assert.False(wrote);
        Assert.True(await Trusted());
    }

    [Fact]
    public async Task TheCheckRunsOnATimerWithoutAnyoneListingThemes_AndEndsWithStop()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await StartStore(net);
        await Install(Name);
        Store.Start(Task.CompletedTask, TimeSpan.FromMilliseconds(30));
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, false);
        // waits for the tick, not for a time: a loaded machine delays it but cannot make it never come
        for (var i = 0; i < 600 && await Trusted(); i++) await Task.Delay(50);
        Assert.False(await Trusted());
        Store.Stop();
        // a check that was already running when it stopped must end before the calls are counted; after that no tick may add one
        await Store.SettleChecksAsync();
        var before = net.Calls.Count;
        await Task.Delay(200);
        Assert.Equal(before, net.Calls.Count);
    }

    [Fact]
    public async Task ReInstallingTheSameVersionRefreshesTheTrustFromTheStoresAnswerOfNow()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await StartStore(net);
        Assert.True((await Install(Name))["trusted"]!.GetValue<bool>());
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, false);
        var again = await Install(Name, replace: true);
        Assert.Equal((200, true, false), (again.Status, again["unchanged"]!.GetValue<bool>(), again["trusted"]!.GetValue<bool>()));
        Assert.False(await Trusted());
    }

    // ---------------------------------------------------------------- downloads

    [Fact]
    public async Task ARedirectToAnAllowedHttpsHostIsFollowed_ToAnotherHostHttpAnIpLiteralCredentialsOrMoreThanThreeTimesIsRefused_AndTheUpstreamAnswerIsNeverEchoed()
    {
        var net = new FakeThemeStoreNet();
        var real = $"{FakeThemeStoreNet.Tarballs}/{Uri.EscapeDataString($"{Name}@1.0.0")}";
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        void Published(string name, string url) => net.PublishTheme(name, "harbor", [new("1.0.0", Harbor("1.0.0"), true, TarballUrl: url)], true, true);
        Published("@acme/hop", $"{FakeThemeStoreNet.Tarballs}/hop1");
        net.Redirects[$"{FakeThemeStoreNet.Tarballs}/hop1"] = real;
        var bad = new Dictionary<string, string>
        {
            ["@acme/elsewhere"] = "https://evil.test/x.tgz", ["@acme/plain-http"] = "http://registry.test/x.tgz", ["@acme/ip"] = "https://127.0.0.1/x.tgz", ["@acme/ipv6"] = "https://[::1]/x.tgz",
            ["@acme/credentials"] = "https://user:pw@registry.test/x.tgz",
        };
        foreach (var (name, to) in bad)
        {
            Published(name, $"{FakeThemeStoreNet.Tarballs}/start-{name[6..]}");
            net.Redirects[$"{FakeThemeStoreNet.Tarballs}/start-{name[6..]}"] = to;
        }
        Published("@acme/loop", $"{FakeThemeStoreNet.Tarballs}/loop0");
        for (var i = 0; i < 6; i++) net.Redirects[$"{FakeThemeStoreNet.Tarballs}/loop{i}"] = $"{FakeThemeStoreNet.Tarballs}/loop{i + 1}";
        Published("@acme/ip-start", "https://10.0.0.5/theme.tgz");
        await StartStore(net);
        Assert.Equal(201, (await Install("@acme/hop")).Status);
        foreach (var name in bad.Keys.Concat(["@acme/loop", "@acme/ip-start"]))
        {
            var res = await Install(name);
            Assert.Equal((name, 502, "download_refused"), (name, res.Status, res.Code));
            Assert.DoesNotMatch("302|<html", res.Text);
        }
        Assert.DoesNotContain(net.Calls, c => c.StartsWith("https://evil.test", StringComparison.Ordinal) || c.Contains("127.0.0.1") || c.Contains("10.0.0.5"));
    }

    [Fact]
    public async Task TheStoresJsonIsNeverFollowedToAnotherAddress_ARedirectOfAStoreRouteIsAnUnreachableStore()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        net.Redirects[$"{FakeThemeStoreNet.Market}/api/v1/qd/marketplace/plugins?kind=site-theme&siteThemeApi=1&page=1&size=20&pageSize=20"] = "http://evil.test/plugins";
        await StartStore(net);
        var res = await A.Get("/themes/store");
        Assert.Equal((503, "store_unavailable"), (res.Status, res.Code));
        Assert.DoesNotContain(net.Calls, c => c.StartsWith("http://evil.test", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- lows

    [Fact]
    public async Task L1_AnIntegrityThatIsNotSha512IsAClearError()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [new("1.0.0", Harbor("1.0.0"), StoreIntegrity: $"sha256-{new string('A', 43)}=")]);
        await StartStore(net);
        var res = await Install(Name);
        Assert.Equal((502, "integrity_unsupported"), (res.Status, res.Code));
        Assert.Contains("only sha512", res.Body!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task L2_InstallsGoOneAtATimeAndAllSucceed_ATarballOfFarTooManyFilesIsRefusedBeforeItIsCopied()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme("@acme/one", "harbor", [V("1.0.0", false)]);
        net.PublishTheme("@acme/two", "atlas", [new("1.0.0", Files("atlas", SiteThemeFixtures.WithVersion("1.0.0")))]);
        net.PublishTheme("@acme/many", "harbor", [new("1.0.0", [.. Harbor("1.0.0"), .. Enumerable.Range(0, 5000).Select(i => TFile.Of($"assets/f{i}.txt", "x"))])]);
        await StartStore(net);
        var both = await Task.WhenAll(Install("@acme/one"), Install("@acme/two"));
        Assert.Equal([201, 201], both.Select(b => b.Status));
        var big = await Install("@acme/many", replace: true);
        Assert.Equal((400, "invalid_package"), (big.Status, big.Code));
    }

    [Fact]
    public async Task L3_AThemeCannotTakeTheIdStoreCheckOrUpload()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme("@acme/sneaky", "store", [new("1.0.0", Files("harbor", (f, m) => { m["id"] = "store"; SiteThemeFixtures.WithVersion("1.0.0")(f, m); }))]);
        await StartStore(net);
        var res = await Install("@acme/sneaky");
        Assert.Contains(res.Status, new[] { 400, 409 });
        Assert.Contains("reserved_id", res.Text);
        Assert.Equal(200, (await A.Get("/themes/store")).Status);
        var check = await SiteThemeFixtures.UploadAsync(A, "/themes/check", SiteThemeFixtures.Pack("harbor", (_, m) => m["id"] = "upload"));
        Assert.False(check["ok"]!.GetValue<bool>());
        Assert.Contains("reserved_id", check["errors"]!.ToJsonString());
        var up = await SiteThemeFixtures.UploadAsync(A, "/themes/upload", SiteThemeFixtures.Pack("harbor", (_, m) => m["id"] = "check"));
        Assert.Equal(400, up.Status);
    }

    [Fact]
    public async Task L4_TheStoreListPassesNamedFieldsOnly()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await StartStore(net);
        var item = (JsonObject)(await A.Get("/themes/store")).Items[0]!;
        Assert.DoesNotContain("adminNote", item.Select(p => p.Key));
        Assert.DoesNotContain("tarball", item.Select(p => p.Key));
        Assert.DoesNotContain("integrity", item.Select(p => p.Key));
        Assert.Equal((Name, "harbor", true), (item["name"]!.GetValue<string>(), item["shortName"]!.GetValue<string>(), item["publisher"]!["verified"]!.GetValue<bool>()));
        var theme = item["theme"]!;
        Assert.Equal(("harbor", true, "engine", true, "js/harbor.js"), (theme["id"]!.GetValue<string>(), theme["hasScripts"]!.GetValue<bool>(), theme["validatedBy"]!.GetValue<string>(), theme["scriptsReviewed"]!.GetValue<bool>(), theme["scripts"]![0]!["path"]!.GetValue<string>()));
        Assert.Null(item["installed"]);
        Assert.Equal("""[{"id":"light","name":"Light","primary":"#17456f","background":"#fbfaf6"},{"id":"pine","name":"Pine","primary":"#1f5a47","background":"#fbfbf6"}]""", theme["schemes"]!.ToJsonString());
    }

    [Fact]
    public void L4_SchemesThatAreNotIdNamePrimaryBackgroundWithHexColoursAreLeftOut_AtMost40Pass()
    {
        var bad = new JsonArray(
            new JsonObject { ["id"] = "ok", ["name"] = "Ok", ["primary"] = "#fff", ["background"] = "#000000" },
            new JsonObject { ["id"] = "x", ["primary"] = "red", ["background"] = "#000" },
            new JsonObject { ["id"] = 5, ["primary"] = "#000", ["background"] = "#fff" },
            JsonValue.Create("str"), null,
            new JsonObject { ["id"] = "nm", ["primary"] = "#123456", ["background"] = "#abcdef" });
        foreach (var i in Enumerable.Range(0, 60)) bad.Add(new JsonObject { ["id"] = $"s{i}", ["name"] = $"S{i}", ["primary"] = "#000", ["background"] = "#fff" });
        var picked = SiteThemeStore.PickStoreItem(new JsonObject { ["name"] = Name, ["theme"] = new JsonObject { ["schemes"] = bad } });
        var schemes = picked["theme"]!["schemes"]!.AsArray();
        Assert.Equal("""[{"id":"ok","name":"Ok","primary":"#fff","background":"#000000"},{"id":"nm","name":"nm","primary":"#123456","background":"#abcdef"}]""", new JsonArray(schemes.Take(2).Select(s => s!.DeepClone()).ToArray()).ToJsonString());
        Assert.Equal(40, schemes.Count);
    }

    [Fact]
    public async Task WillTrustScriptsIsWhatTheInstallWouldDo_HttpsAndScriptsReviewedAndListedScripts_FalseOverHttpUnreviewedOrWithoutScripts()
    {
        foreach (var https in new[] { true, false })
        {
            if (H != null) await H.DisposeAsync();
            var net = new FakeThemeStoreNet { StoreBase = https ? FakeThemeStoreNet.Market : "http://market.test" };
            var files = Harbor("1.0.0");
            net.PublishTheme("@acme/reviewed", "harbor", [new("1.0.0", files, true)], true, true);
            net.PublishTheme("@acme/unreviewed", "harbor", [new("1.0.0", files, true)], true, false);
            net.PublishTheme("@acme/no-list", "harbor", [new("1.0.0", files, true, OmitScripts: true)], true, true);
            net.PublishTheme("@acme/no-scripts", "harbor", [new("1.0.0", [.. files.Where(f => !f.Path.StartsWith("js/", StringComparison.Ordinal))])], true, true);
            await StartStore(net);
            var seen = (await A.Get("/themes/store")).Items.ToDictionary(i => i!["name"]!.GetValue<string>(), i => i!["willTrustScripts"]!.GetValue<bool>());
            Assert.Equal(new Dictionary<string, bool> { ["@acme/reviewed"] = https, ["@acme/unreviewed"] = false, ["@acme/no-list"] = false, ["@acme/no-scripts"] = false }, seen);
            foreach (var name in new[] { "@acme/reviewed", "@acme/unreviewed" })
                Assert.Equal((https, name, seen[name]), (https, name, (await Install(name, replace: true))["trusted"]!.GetValue<bool>()));
        }
    }

    [Fact]
    public async Task L2_TheSameBytesInstalledAsAnUploadDoNotReceiveStoreTrust_InstallFromTheStoreIs409ThemeExists_TheRecordStaysAnUpload()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await StartStore(net);
        Assert.True((await Install(Name))["trusted"]!.GetValue<bool>());
        var zip = (await SiteThemeFixtures.GetRawAsync(A, "/themes/harbor/download")).Bytes;
        Assert.Equal(204, (await A.Delete("/themes/harbor")).Status);
        var up = await SiteThemeFixtures.UploadAsync(A, "/themes/upload", zip);
        Assert.Equal((201, "upload"), (up.Status, up["source"]!.GetValue<string>()));
        var again = await Install(Name, replace: true);
        Assert.Equal((409, "theme_exists"), (again.Status, again.Code));
        var now = await Theme();
        Assert.Equal(("upload", false), (now["source"]!.GetValue<string>(), now["trusted"]!.GetValue<bool>()));
    }

    // ---------------------------------------------------------------- what the routes send

    [Fact]
    public async Task TheRoutesCarryIntegrityAndTrustFields_AnInstallThatEndsUntrustedNamesNobody_AnAdministratorsDecisionNamesWho_ATrustCallWithoutIntegrityIs400()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], false);
        await StartStore(net);
        await Install(Name);
        async Task<(JsonNode List, JsonNode One)> Shapes() => ((await A.Get("/themes?page=1&size=50")).Items.Single(t => t!["id"]!.GetValue<string>() == "harbor")!, await Theme());
        var (list, one) = await Shapes();
        foreach (var item in new[] { list, one })
        {
            Assert.Matches(@"^sha512-[A-Za-z0-9+/]{86}==$", item["integrity"]!.GetValue<string>());
            Assert.Equal((false, "store", Name), (item["trusted"]!.GetValue<bool>(), item["source"]!.GetValue<string>(), item["package"]!.GetValue<string>()));
            // an install that ends untrusted has made no decision: nobody vouched, nobody is named
            Assert.Equal(["publisher", "storeReviewed", "verified"], ((JsonObject)item["trust"]!).Select(p => p.Key).Order(StringComparer.Ordinal));
        }
        Assert.Equal(list["integrity"]!.GetValue<string>(), one["integrity"]!.GetValue<string>());
        Assert.Equal(400, (await A.Post("/themes/harbor/trust", new { trusted = true, version = one["version"]!.GetValue<string>() })).Status);
        one = await Theme();
        Assert.Equal(200, (await A.Post("/themes/harbor/trust", new { trusted = true, version = one["version"]!.GetValue<string>(), integrity = one["integrity"]!.GetValue<string>() }, "ann;site:admin,site:read")).Status);
        (list, one) = await Shapes();
        foreach (var item in new[] { list, one })
        {
            Assert.Contains("by", ((JsonObject)item["trust"]!).Select(p => p.Key));
            Assert.Equal((true, "admin"), (item["trusted"]!.GetValue<bool>(), item["trust"]!["givenBy"]!.GetValue<string>()));
            Assert.NotNull(item["trust"]!["at"]);
        }
    }

    [Fact]
    public async Task TheListMarksAThemeInstalledUnderAnotherPackageNameByTheThemeIdTheItemShows()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        net.PublishTheme("@acme/site-theme-harbor-next", "harbor", [V("1.0.0")], true, true);
        await StartStore(net);
        await Install(Name);
        var items = (await A.Get("/themes/store")).Items;
        Assert.Equal("harbor", items.Single(i => i!["name"]!.GetValue<string>() == Name)!["installed"]!["id"]!.GetValue<string>());
        Assert.Equal("harbor", items.Single(i => i!["name"]!.GetValue<string>() == "@acme/site-theme-harbor-next")!["installed"]!["id"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------- pictures

    private static readonly byte[] Jpeg = [0xff, 0xd8, 0xff, 0xe0, .. Enumerable.Repeat((byte)2, 40)];
    private static readonly byte[] Webp = [.. "RIFF"u8.ToArray(), 0, 0, 0, 0, .. "WEBPVP8 "u8.ToArray(), .. new byte[20]];
    private static readonly byte[] Avif = [0, 0, 0, 0, .. "ftypavif"u8.ToArray(), .. new byte[20]];
    private static readonly byte[] Svg = "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray();

    private Task<Res> Pic(string query) => SiteThemeFixtures.GetRawAsync(A, $"/themes/store/pictures?{query}");

    private static string Q(string name, Dictionary<string, string> o) => string.Join("&", new Dictionary<string, string> { ["name"] = name }.Concat(o).Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));

    [Fact]
    public async Task ThePicturesOfTheListAreAddressesOfThisRoute_TheRouteSendsTheBytesWithTheHeadersOfAPicture_TheCdnAndTheStoreHostAreAllowed()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0", false)], cover: ("https://cdn.jsdelivr.net/npm/@acme/site-theme-harbor@1.0.0/screenshots/cover.png", Png),
            screenshots: [("https://market.test/files/home.jpg", Jpeg), ("https://cdn.jsdelivr.net/x/pricing.webp", Webp), ("https://cdn.jsdelivr.net/x/photo.avif", Avif)]);
        await StartStore(net);
        var item = (await A.Get("/themes/store")).Items[0]!;
        var prefix = $"/api/v1/qd/site/themes/store/pictures?name={Uri.EscapeDataString(Name)}&version=1.0.0&file=";
        Assert.Equal(prefix + "cover", item["theme"]!["cover"]!.GetValue<string>());
        Assert.Equal(new[] { "home.jpg", "pricing.webp", "photo.avif" }.Select(f => prefix + f), item["theme"]!["screenshots"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.DoesNotMatch(@"jsdelivr|market\.test/files", item.ToJsonString());
        foreach (var (file, bytes, type) in new[] { ("cover", Png, "image/png"), ("home.jpg", Jpeg, "image/jpeg"), ("pricing.webp", Webp, "image/webp"), ("photo.avif", Avif, "image/avif") })
        {
            var res = await Pic(Q(Name, new() { ["version"] = "1.0.0", ["file"] = file }));
            Assert.Equal((file, 200, type), (file, res.Status, res.Header("Content-Type")));
            Assert.Equal(bytes, res.Bytes);
            Assert.True(res.Response.Headers.CacheControl!.Private && res.Response.Headers.CacheControl.MaxAge == TimeSpan.FromSeconds(3600));
            Assert.Equal("nosniff", res.Header("X-Content-Type-Options"));
            Assert.StartsWith("sandbox; default-src 'none'", res.Header("Content-Security-Policy"));
        }
        // the second request for a picture is served from the cache: the store is not asked again
        var calls = net.Calls.Count;
        Assert.Equal(200, (await Pic(Q(Name, new() { ["version"] = "1.0.0", ["file"] = "cover" }))).Status);
        Assert.Equal(calls, net.Calls.Count);
    }

    [Fact]
    public async Task APictureIsRefused_ANotAllowedHost_NotAnImage_Over2MB_AnSvg_AUnlistedPicture_AClientsOwnAddress_BadInput()
    {
        var net = new FakeThemeStoreNet();
        var files = Harbor("1.0.0");
        net.PublishTheme("@acme/elsewhere", "harbor", [new("1.0.0", files)], cover: ("https://evil.test/cover.png", Png));
        net.PublishTheme("@acme/text", "harbor", [new("1.0.0", files)], cover: ("https://market.test/files/cover.png", "<html>not a picture</html>"u8.ToArray()));
        net.PublishTheme("@acme/huge", "harbor", [new("1.0.0", files)], cover: ("https://market.test/files/huge.png", [.. Png, .. new byte[2 * 1024 * 1024]]));
        net.PublishTheme("@acme/svg", "harbor", [new("1.0.0", files)], cover: ("https://market.test/files/cover.svg", Svg), screenshots: [("https://market.test/files/art.png", Svg)]);
        net.PublishTheme("@acme/none", "harbor", [new("1.0.0", files)]);
        await StartStore(net);
        async Task<(int, string?)> Code(string name, Dictionary<string, string>? extra = null)
        {
            var res = await Pic(Q(name, extra ?? new() { ["file"] = "cover" }));
            return (res.Status, res.Code);
        }
        Assert.Equal((502, "download_refused"), await Code("@acme/elsewhere"));
        Assert.DoesNotContain(net.Calls, c => c.StartsWith("https://evil.test", StringComparison.Ordinal));
        Assert.Equal((415, "not_an_image"), await Code("@acme/text"));
        Assert.Equal((413, "too_large"), await Code("@acme/huge"));
        Assert.Equal((415, "not_an_image"), await Code("@acme/svg"));
        Assert.Equal((415, "not_an_image"), await Code("@acme/svg", new() { ["file"] = "art.png" }));
        Assert.Equal((404, "picture_not_found"), await Code("@acme/none"));
        Assert.Equal((404, "theme_not_found"), await Code(Name));
        Assert.Equal((400, "invalid_file"), await Code("@acme/none", new() { ["file"] = "https://evil.test/x.png" }));
        Assert.Equal((400, "invalid_file"), await Code("@acme/none", new() { ["file"] = "../x.png" }));
        Assert.Equal((404, "picture_not_found"), await Code("@acme/none", new() { ["file"] = "secret.png" }));
        Assert.Equal((400, "invalid_name"), await Code("Not A Name"));
        Assert.Equal((400, "invalid_version"), await Code("@acme/none", new() { ["file"] = "cover", ["version"] = "1" }));
    }

    [Fact]
    public async Task L8_ThePictureOfARequestWithoutAVersionIsKeptTenMinutes_ThePictureOfAVersionIsKept()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0", false)], cover: ("https://market.test/files/cover.png", Png));
        await StartStore(net);
        var latest = Q(Name, new() { ["file"] = "cover" });
        var pinned = Q(Name, new() { ["version"] = "1.0.0", ["file"] = "cover" });
        Assert.Equal(Png, (await Pic(latest)).Bytes);
        Assert.Equal(Png, (await Pic(pinned)).Bytes);
        var calls = net.Calls.Count;
        Clock!.Mono += 9 * 60_000;
        Assert.Equal(Png, (await Pic(latest)).Bytes);
        Assert.Equal(calls, net.Calls.Count);
        // after ten minutes the newest cover is asked for again, the cover of a named version is not
        Clock.Mono += 2 * 60_000;
        net.PublishTheme(Name, "harbor", [V("1.0.0", false)], cover: ("https://market.test/files/cover.png", Jpeg));
        Assert.Equal(Jpeg, (await Pic(latest)).Bytes);
        Assert.True(net.Calls.Count > calls);
        var afterLatest = net.Calls.Count;
        Assert.Equal(Png, (await Pic(pinned)).Bytes);
        Assert.Equal(afterLatest, net.Calls.Count);
    }

    [Fact]
    public async Task APictureNeedsSiteRead()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [new("1.0.0", Harbor("1.0.0"))], cover: ("https://market.test/files/cover.png", Png));
        await StartStore(net);
        var res = await SiteThemeFixtures.GetRawAsync(A, $"/themes/store/pictures?{Q(Name, new() { ["file"] = "cover" })}", user: "nobody;");
        Assert.Equal(403, res.Status);
    }

    [Fact]
    public async Task APictureIsAnsweredOnlyForTheExactVersionAsked_AnUnknownVersionIsPictureNotFound_NotTheNewestVersionsPicture()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [new("1.0.0", Harbor("1.0.0"))], cover: ("https://market.test/files/cover.png", Png));
        await StartStore(net);
        Assert.Equal(200, (await Pic(Q(Name, new() { ["version"] = "1.0.0", ["file"] = "cover" }))).Status);
        // a store that answers the newest listed item for a version it does not have: the item is not the one asked for
        var newest = net.ItemOf(Name, "1.0.0");
        net.ResolveAnswer = u => u.Query.Contains("version=9.9.9") ? new(200, new JsonObject { ["matches"] = new JsonArray(newest.DeepClone()) }) : null;
        var other = await Pic(Q(Name, new() { ["version"] = "9.9.9", ["file"] = "cover" }));
        Assert.Equal((404, "picture_not_found"), (other.Status, other.Code));
    }

    [Fact]
    public async Task ABundledThemeIsAlwaysTrusted_ATrustCallOnItIs409ThemeBuiltin()
    {
        var net = new FakeThemeStoreNet();
        await StartStore(net, o => o.BundledThemes = [SiteThemeFixtures.Bundled("atlas")]);
        var atlas = await Theme("atlas");
        Assert.True(atlas["trusted"]!.GetValue<bool>());
        var res = await A.Post("/themes/atlas/trust", new { trusted = false, version = atlas["version"]!.GetValue<string>(), integrity = atlas["integrity"]!.GetValue<string>() });
        Assert.Equal((409, "theme_builtin"), (res.Status, res.Code));
    }

    [Fact]
    public async Task TheTrustRecordOnTheRoutesIsExactInTheSixStates_OnlyFieldsThatAreSet_GivenByOnlyWhenSomeoneDecided()
    {
        async Task<string> Trust() => ((JsonObject)(await Theme())["trust"]!).ToJsonString();
        string At(string json) => System.Text.RegularExpressions.Regex.Replace(json, @"""(at|withdrawnAt)"":""[^""]+""", m => $"\"{m.Groups[1].Value}\":\"T\"");
        void Exact(string expected, string actual) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(At(actual))), $"expected {expected}, got {At(actual)}");

        // 1. untrusted install over http with a reviewed item: what the store said, no decision
        var http = new FakeThemeStoreNet { StoreBase = "http://market.test" };
        http.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await StartStore(http);
        await Install(Name);
        var one = (JsonObject)(await Theme())["trust"]!;
        Assert.Equal(["publisher", "storeReviewed", "verified"], one.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(("qodalis", true, true), (one["publisher"]!.GetValue<string>(), one["verified"]!.GetValue<bool>(), one["storeReviewed"]!.GetValue<bool>()));

        // 2. trusted install over https
        await H.DisposeAsync();
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await StartStore(net);
        await Install(Name);
        Exact("""{"givenBy":"store","publisher":"qodalis","verified":true,"storeReviewed":true,"at":"T"}""", await Trust());

        // 3. the store withdraws
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, false);
        await Store.CheckTrustAsync();
        Exact("""{"givenBy":"store","withdrawnAt":"T","publisher":"qodalis","verified":true,"storeReviewed":false,"at":"T"}""", await Trust());

        // 4. the store gives it back
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        await Store.CheckTrustAsync();
        Exact("""{"givenBy":"store","publisher":"qodalis","verified":true,"storeReviewed":true,"at":"T"}""", await Trust());

        // 5. an administrator says yes, 6. no (the anonymous test caller has no name: no `by`)
        await SetTrust(true);
        Exact("""{"givenBy":"admin","publisher":"qodalis","verified":true,"storeReviewed":true,"at":"T"}""", await Trust());
        await SetTrust(false);
        Exact("""{"givenBy":"admin","publisher":"qodalis","verified":true,"storeReviewed":true,"at":"T"}""", await Trust());
        Assert.False(await Trusted());
    }

    [Fact]
    public async Task TheMcpStoreListNeedsSiteThemes_AndAnswersTheStoreItems()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Name, "harbor", [V("1.0.0")], true, true);
        Net = net;
        await Start(qd: c =>
        {
            c.PluginServices.Set(IQdPluginStore.Name, new PluginStoreClient(new ConsoleMarketplaceOptions { Url = net.StoreBase, HttpHandler = net, NpmRegistry = FakeThemeStoreNet.Registry }));
            c.AddMcp();
        });
        var json = await Mcp.RpcAsync(H.Client, "tools/call", new { name = "site_themes_store_list", arguments = new { q = "harbor" } }, null);
        var structured = JsonNode.Parse(json.GetProperty("result").GetProperty("structuredContent").GetRawText())!;
        Assert.Equal([Name], structured["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()));
        var tools = await Mcp.ToolsAsync(H.Client, null);
        var tool = tools.Single(t => t.GetProperty("name").GetString() == "site_themes_store_list");
        Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
    }
}

/// <summary>The commands that talk to the Plugin store: <c>site themes store</c>, <c>install --store</c>, <c>update</c> and <c>trust</c>.</summary>
public abstract class SiteThemesFromStoreCommandsTests(SiteStoreKind kind) : SiteCommandsTestBase(kind)
{
    [Fact]
    public async Task Store_InstallFromTheStore_Update_AndTrust()
    {
        var net = new FakeThemeStoreNet();
        const string name = "@acme/site-theme-harbor";
        net.PublishTheme(name, "harbor", [new("3.1.1", SiteThemesFromStoreBase.HarborFiles("3.1.1"), true)], false);
        await Begin(qd: c => c.PluginServices.Set(IQdPluginStore.Name, new PluginStoreClient(new ConsoleMarketplaceOptions { Url = net.StoreBase, HttpHandler = net, NpmRegistry = FakeThemeStoreNet.Registry })));
        var shown = (await Run("site themes store")).Plain;
        Assert.True(shown.Contains(name), shown);
        Assert.Matches("(?i)no themes", (await Run("site themes store nomatch")).Plain);
        Assert.Matches("usage: site themes install", (await Run("site themes install --store")).Plain);
        Assert.Matches("Theme \"Harbor\" 3.1.1 installed from the Plugin store; its scripts run in the sandbox", (await Run($"site themes install {name}@3.1.1 --store")).Plain);
        Assert.Matches(@"3\.1\.1", (await Run("site themes store")).Plain);
        Assert.Matches(@"up to date \(3\.1\.1\)", (await Run("site themes update harbor")).Plain);
        net.PublishTheme(name, "harbor", [new("3.1.1", SiteThemesFromStoreBase.HarborFiles("3.1.1"), true), new("3.2.0", SiteThemesFromStoreBase.HarborFiles("3.2.0"), true)], false);
        Assert.Matches(@"updated from 3\.1\.1 to 3\.2\.0", (await Run("site themes update harbor")).Plain);
        Assert.Matches("are trusted", (await Run("site themes trust harbor on")).Plain);
        Assert.True((await A.Get("/themes/harbor")).Body!["trusted"]!.GetValue<bool>());
        Assert.Matches(@"on\|off", (await Run("site themes trust harbor maybe")).Plain);
        Assert.Matches("no longer trusted", (await Run("site themes trust harbor off")).Plain);
    }
}

public sealed class SiteThemesFromStoreCommandsMemoryTests() : SiteThemesFromStoreCommandsTests(SiteStoreKind.Memory);

public sealed class SiteThemesFromStoreCommandsSqliteTests() : SiteThemesFromStoreCommandsTests(SiteStoreKind.Sqlite);

public sealed class SiteThemesFromStoreMemoryTests() : SiteThemesFromStoreTests(SiteStoreKind.Memory);

public sealed class SiteThemesFromStoreSqliteTests() : SiteThemesFromStoreTests(SiteStoreKind.Sqlite);

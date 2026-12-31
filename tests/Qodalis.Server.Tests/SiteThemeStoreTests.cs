using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Site.EfCore;

namespace Qodalis.Server.Tests;

/// <summary>
/// The theme part of <see cref="ISiteStore"/> (migration step 7; the Node plugin's <c>getTheme</c> ... <c>themeUsage</c>) and the step-7 columns of sites, versions, version files, media and
/// forms, on every store: the in-memory one and the EF Core one on SQLite.
/// </summary>
public abstract class SiteThemeStoreContract : IAsyncLifetime
{
    protected abstract ISiteStore Create();
    protected ISiteStore Store = null!;

    public virtual Task InitializeAsync()
    {
        Store = Create();
        return Task.CompletedTask;
    }

    public virtual Task DisposeAsync() => Task.CompletedTask;

    private const string At = "2026-12-31T10:00:00.000Z";

    private static ThemeRecord Theme(string id, string name = "", string author = "ann", string description = "", string version = "1.0.0") => new()
    {
        Id = id, Version = version, Name = name == "" ? "Theme " + id : name, Author = author, Description = description, Source = ThemeSources.Upload, Package = null,
        Integrity = "sha512-abc", Manifest = new JsonObject { ["id"] = id, ["version"] = version, ["schemes"] = new JsonArray("light", "dark") }, HasScripts = true, Size = 1234, InstalledAt = At, InstalledBy = "root",
    };

    private static ThemeFileRecord File(string path, string content = "YQ==", string type = "text/css", long size = 1) =>
        new(path, type, size, new string('a', 64), content);

    private static SiteRecord Site(string id, string name, string? themeId = null, string? version = null, string? scheme = null) => new()
    {
        Id = id, Name = name, PathPrefix = "/" + id.ToLowerInvariant(), CreatedAt = At, UpdatedAt = At, ThemeId = themeId, ThemeVersion = version, ThemeScheme = scheme,
    };

    [Fact]
    public async Task ATheme_RoundTrips_WithItsManifestAndFiles_OrderedByPath()
    {
        await Store.SaveThemeAsync(Theme("harbor"), [File("css/b.css", "Yg=="), File("assets/z.png", "eg==", "image/png", 7), File("css/a.css")], false);

        var theme = (await Store.GetThemeAsync("harbor"))!;
        Assert.Equal("1.0.0", theme.Version);
        Assert.Equal("Theme harbor", theme.Name);
        Assert.Equal("sha512-abc", theme.Integrity);
        Assert.True(theme.HasScripts);
        Assert.Equal(1234, theme.Size);
        Assert.Equal("root", theme.InstalledBy);
        Assert.Null(theme.Package);
        Assert.Equal(["light", "dark"], theme.Manifest["schemes"]!.AsArray().Select(x => x!.GetValue<string>()));

        Assert.Equal(["assets/z.png", "css/a.css", "css/b.css"], (await Store.ListThemeFilesAsync("harbor")).Select(f => f.Path));
        var infos = await Store.ListThemeFilesAsync("harbor");
        Assert.Equal(7, infos.Single(f => f.Path == "assets/z.png").Size);
        Assert.Equal("image/png", infos.Single(f => f.Path == "assets/z.png").ContentType);
        Assert.Equal(["assets/z.png", "css/a.css", "css/b.css"], (await Store.ReadThemeFilesAsync("harbor")).Select(f => f.Path));
        var file = (await Store.GetThemeFileAsync("harbor", "css/b.css"))!;
        Assert.Equal("Yg==", file.Content);
        Assert.Equal(new string('a', 64), file.Hash);
        Assert.Null(await Store.GetThemeFileAsync("harbor", "css/B.css"));
        Assert.Null(await Store.GetThemeAsync("nope"));
        Assert.Empty(await Store.ReadThemeFilesAsync("nope"));
    }

    [Fact]
    public async Task TheTrustOfATheme_RoundTrips_IsSetAndCleared_AndAMissingThemeIsRefused()
    {
        var trust = new ThemeTrust
        {
            Trusted = true, GivenBy = "store", Scripts = [new ThemeScriptHash("js/a.js", new string('b', 64))], Publisher = "acme", Verified = true, StoreReviewed = true, By = "root", At = At,
            UnconfirmedSince = At, WithdrawnAt = At,
        };
        await Store.SaveThemeAsync(Theme("harbor") with { Trust = trust }, [File("css/a.css")], false);
        var read = (await Store.GetThemeAsync("harbor"))!.Trust!;
        Assert.Equal(trust.ToText(), read.ToText());
        Assert.Equal(new ThemeScriptHash("js/a.js", new string('b', 64)), read.Scripts!.Single());
        Assert.True(await Store.SetThemeTrustAsync("harbor", new ThemeTrust { Trusted = false, GivenBy = "admin" }));
        var changed = (await Store.GetThemeAsync("harbor"))!;
        Assert.Equal(("admin", false), (changed.Trust!.GivenBy, changed.Trust.Trusted));
        Assert.Equal(["css/a.css"], (await Store.ListThemeFilesAsync("harbor")).Select(f => f.Path));
        Assert.True(await Store.SetThemeTrustAsync("harbor", null));
        Assert.Null((await Store.GetThemeAsync("harbor"))!.Trust);
        Assert.False(await Store.SetThemeTrustAsync("nope", trust));
        // a theme saved without trust has none
        await Store.SaveThemeAsync(Theme("atlas"), [], false);
        Assert.Null((await Store.GetThemeAsync("atlas"))!.Trust);
    }

    [Fact]
    public async Task APathOfATheme_IsCaseSensitive()
    {
        await Store.SaveThemeAsync(Theme("harbor"), [File("css/a.css"), File("css/A.css", "Qg==")], false);
        Assert.Equal("YQ==", (await Store.GetThemeFileAsync("harbor", "css/a.css"))!.Content);
        Assert.Equal("Qg==", (await Store.GetThemeFileAsync("harbor", "css/A.css"))!.Content);
    }

    [Fact]
    public async Task SavingAnIdThatExists_IsAConflict_UnlessItReplaces_AndReplacingSwapsTheFiles()
    {
        await Store.SaveThemeAsync(Theme("harbor"), [File("css/a.css"), File("css/old.css")], false);
        var conflict = await Assert.ThrowsAsync<SiteStoreConflictException>(() => Store.SaveThemeAsync(Theme("harbor", version: "2.0.0"), [File("css/new.css")], false));
        Assert.Equal("theme", conflict.What);
        Assert.Equal("1.0.0", (await Store.GetThemeAsync("harbor"))!.Version);
        Assert.Equal(["css/a.css", "css/old.css"], (await Store.ListThemeFilesAsync("harbor")).Select(f => f.Path));

        await Store.SaveThemeAsync(Theme("harbor", version: "2.0.0"), [File("css/new.css")], true);
        Assert.Equal("2.0.0", (await Store.GetThemeAsync("harbor"))!.Version);
        Assert.Equal(["css/new.css"], (await Store.ListThemeFilesAsync("harbor")).Select(f => f.Path));
    }

    [Fact]
    public async Task TwoFilesWithOnePath_AreAConflict_AndSaveNothing()
    {
        var conflict = await Assert.ThrowsAsync<SiteStoreConflictException>(() => Store.SaveThemeAsync(Theme("harbor"), [File("css/a.css"), File("css/a.css")], false));
        Assert.Equal("theme file", conflict.What);
        Assert.Null(await Store.GetThemeAsync("harbor"));
    }

    [Fact]
    public async Task Themes_AreListedByNameThenId_SearchedAndPaged()
    {
        await Store.SaveThemeAsync(Theme("zeta", "Alpha", "bob", "A calm look"), [], false);
        await Store.SaveThemeAsync(Theme("beta", "Alpha", "ann", ""), [], false);
        await Store.SaveThemeAsync(Theme("gamma", "Gamma", "carol", "Warm and BOLD"), [], false);

        Assert.Equal(["beta", "zeta", "gamma"], (await Store.AllThemesAsync()).Select(t => t.Id));
        var page = await Store.ListThemesAsync(null, 1, 1);
        Assert.Equal(3, page.Total);
        Assert.Equal(["zeta"], page.Items.Select(t => t.Id));
        Assert.Equal(["gamma"], (await Store.ListThemesAsync("bold", 0, 10)).Items.Select(t => t.Id));
        Assert.Equal(["zeta"], (await Store.ListThemesAsync(" BOB ", 0, 10)).Items.Select(t => t.Id));
        Assert.Equal(["beta"], (await Store.ListThemesAsync("BETA", 0, 10)).Items.Select(t => t.Id));
        var none = await Store.ListThemesAsync("nothing", 0, 10);
        Assert.Equal(0, none.Total);
        Assert.Empty(none.Items);
    }

    [Fact]
    public async Task ASiteKeepsItsTheme_AndTheUsageOfThemesIsCounted()
    {
        await Store.SaveThemeAsync(Theme("harbor"), [File("css/a.css")], false);
        await Store.SaveThemeAsync(Theme("lumen"), [], false);
        await Store.SaveSiteAsync(Site("S2", "Beta", "harbor", "1.0.0", "dark"), true);
        await Store.SaveSiteAsync(Site("S1", "Alpha", "harbor", "1.0.0"), true);
        await Store.SaveSiteAsync(Site("S3", "Plain"), true);

        var site = (await Store.GetSiteAsync("S2"))!;
        Assert.Equal(("harbor", "1.0.0", "dark"), (site.ThemeId, site.ThemeVersion, site.ThemeScheme));
        var plain = (await Store.GetSiteAsync("S3"))!;
        Assert.Equal((null, null, null), (plain.ThemeId, plain.ThemeVersion, plain.ThemeScheme));
        Assert.Equal(["S1", "S2"], (await Store.SitesUsingThemeAsync("harbor")).Select(s => s.Id));
        Assert.Equal(["Alpha", "Beta"], (await Store.SitesUsingThemeAsync("harbor")).Select(s => s.Name));
        Assert.Empty(await Store.SitesUsingThemeAsync("lumen"));
        var usage = await Store.ThemeUsageAsync();
        Assert.Equal(2, usage["harbor"]);
        Assert.False(usage.ContainsKey("lumen"));
        Assert.Single(usage);

        // switching the site back to the base look clears the three fields
        await Store.SaveSiteAsync(Site("S2", "Beta"), false);
        var back = (await Store.GetSiteAsync("S2"))!;
        Assert.Equal((null, null, null), (back.ThemeId, back.ThemeVersion, back.ThemeScheme));
        Assert.Equal(1, (await Store.ThemeUsageAsync())["harbor"]);
    }

    [Fact]
    public async Task DeletingATheme_RemovesItsFiles_AndWithUnlessUsedKeepsAThemeASiteUses()
    {
        await Store.SaveThemeAsync(Theme("harbor"), [File("css/a.css")], false);
        await Store.SaveThemeAsync(Theme("lumen"), [File("css/l.css")], false);
        await Store.SaveSiteAsync(Site("S1", "Alpha", "harbor", "1.0.0"), true);

        Assert.False(await Store.DeleteThemeAsync("harbor", unlessUsed: true));
        Assert.NotNull(await Store.GetThemeAsync("harbor"));
        Assert.Single(await Store.ListThemeFilesAsync("harbor"));

        Assert.True(await Store.DeleteThemeAsync("lumen", unlessUsed: true));
        Assert.Null(await Store.GetThemeAsync("lumen"));
        Assert.Empty(await Store.ListThemeFilesAsync("lumen"));
        // a theme nobody asked about is still deleted without the flag; a missing one is not an error
        Assert.True(await Store.DeleteThemeAsync("harbor"));
        Assert.True(await Store.DeleteThemeAsync("harbor"));
        Assert.Null(await Store.GetThemeAsync("harbor"));
        Assert.Empty(await Store.ReadThemeFilesAsync("harbor"));
        // the site still names the theme it was on (kept until the service decides)
        Assert.Equal("harbor", (await Store.GetSiteAsync("S1"))!.ThemeId);
    }

    [Fact]
    public async Task AVersion_KeepsTheThemeItWasBuiltWith_AndItsBinaryFilesStayBase64()
    {
        await Store.SaveSiteAsync(Site("S1", "Alpha", "harbor", "1.0.0"), true);
        await Store.CommitPublishAsync(new PublishCommit
        {
            SiteId = "S1",
            Version = new VersionRecord { Id = "V1", SiteId = "S1", Number = 1, CreatedAt = At, EngineVersion = "1.0.0", FileCount = 3, ThemeId = "harbor", ThemeVersion = "1.0.0" },
            Files =
            [
                new VersionFileRecord("/index.html", "text/html", 200, "<p>x</p>", "e1"),
                new VersionFileRecord("/assets/theme.0123456789abcdef0123.png", "image/png", 200, "iVBORw0KGgo=", "e2", "base64"),
                new VersionFileRecord("/assets/theme.0123456789abcdef0123.css", "text/css", 200, "a{}", "e3", null),
            ],
        });
        await Store.CommitPublishAsync(new PublishCommit
        {
            SiteId = "S1",
            Version = new VersionRecord { Id = "V2", SiteId = "S1", Number = 2, CreatedAt = At, EngineVersion = "1.0.0", FileCount = 1 },
            Files = [new VersionFileRecord("/index.html", "text/html", 200, "<p>y</p>", "e1")],
        });

        var v1 = (await Store.GetVersionAsync("V1"))!;
        Assert.Equal(("harbor", "1.0.0"), (v1.ThemeId, v1.ThemeVersion));
        var v2 = (await Store.GetVersionAsync("V2"))!;
        Assert.Equal((null, null), (v2.ThemeId, v2.ThemeVersion));
        Assert.Equal(["V2", "V1"], (await Store.ListVersionsAsync("S1", 0, 10)).Items.Select(v => v.Id));
        var png = (await Store.GetVersionFileAsync("V1", "/assets/theme.0123456789abcdef0123.png"))!;
        Assert.Equal("base64", png.Encoding);
        Assert.Equal("iVBORw0KGgo=", png.Content);
        Assert.Null((await Store.GetVersionFileAsync("V1", "/index.html"))!.Encoding);
        var listed = await Store.ListVersionFilesAsync("V1");
        Assert.Equal("base64", listed.Single(f => f.Path.EndsWith(".png")).Encoding);
        Assert.Equal(2, listed.Count(f => f.Encoding == null));

        // the version keeps its theme after the theme is removed
        await Store.DeleteThemeAsync("harbor");
        Assert.Equal("harbor", (await Store.GetVersionAsync("V1"))!.ThemeId);
    }

    [Fact]
    public async Task AMediaLink_KeepsItsDecorativeFlag_AndAPatchLeavesItAlone()
    {
        await Store.SaveSiteAsync(Site("S1", "Alpha"), true);
        await Store.SaveMediaAsync(new MediaRecord { Id = "M1", SiteId = "S1", Path = "/x/a.png", FileName = "a.png", ContentType = "image/png", Etag = "e", Size = 1, Alt = "", Decorative = true, CreatedAt = At }, true);
        await Store.SaveMediaAsync(new MediaRecord { Id = "M2", SiteId = "S1", Path = "/x/b.png", FileName = "b.png", ContentType = "image/png", Etag = "e", Size = 1, Alt = "B", CreatedAt = At }, true);

        Assert.True((await Store.GetMediaAsync("M1"))!.Decorative);
        Assert.False((await Store.GetMediaAsync("M2"))!.Decorative);
        await Store.PatchMediaAsync("M1", new MediaPatch { Etag = "e2" });
        var patched = (await Store.GetMediaAsync("M1"))!;
        Assert.Equal("e2", patched.Etag);
        Assert.True(patched.Decorative);
        Assert.Equal("", patched.Alt);

        // setting an alt text and clearing the flag is a save
        await Store.SaveMediaAsync(patched with { Alt = "Now described", Decorative = false }, false);
        var saved = (await Store.GetMediaAsync("M1"))!;
        Assert.False(saved.Decorative);
        Assert.Equal("Now described", saved.Alt);
    }

    [Fact]
    public async Task AForm_KeepsItsModeration_AndItDefaultsToOn()
    {
        await Store.SaveSiteAsync(Site("S1", "Alpha"), true);
        await Store.SaveFormAsync(new FormRecord { Id = "F1", SiteId = "S1", Name = "A", UpdatedAt = At }, true);
        await Store.SaveFormAsync(new FormRecord { Id = "F2", SiteId = "S1", Name = "B", Moderation = false, UpdatedAt = At }, true);
        Assert.True((await Store.GetFormAsync("F1"))!.Moderation);
        Assert.False((await Store.GetFormAsync("F2"))!.Moderation);
        await Store.SaveFormAsync((await Store.GetFormAsync("F2"))! with { Moderation = true }, false);
        Assert.True((await Store.GetFormAsync("F2"))!.Moderation);
    }

    [Fact]
    public async Task DeletingASite_LeavesTheInstalledThemesAlone()
    {
        await Store.SaveThemeAsync(Theme("harbor"), [File("css/a.css")], false);
        await Store.SaveSiteAsync(Site("S1", "Alpha", "harbor", "1.0.0"), true);
        await Store.DeleteSiteAsync("S1");
        Assert.NotNull(await Store.GetThemeAsync("harbor"));
        Assert.Single(await Store.ReadThemeFilesAsync("harbor"));
        Assert.Empty(await Store.ThemeUsageAsync());
    }

    [Fact]
    public async Task AThemeHoldsABigFileAndALongManifest()
    {
        // a file is at most 5 MB, so a row is about 6.7 MB of base64 text
        var big = new string('A', 6_700_000);
        await Store.SaveThemeAsync(Theme("harbor") with { Description = new string('d', 500), Name = new string('n', 60) }, [File("assets/big.png", big, "image/png", 5_000_000)], false);
        Assert.Equal(6_700_000, (await Store.GetThemeFileAsync("harbor", "assets/big.png"))!.Content.Length);
        Assert.Equal(500, (await Store.GetThemeAsync("harbor"))!.Description.Length);
    }
}

public sealed class SiteThemeMemoryStoreTests : SiteThemeStoreContract
{
    protected override ISiteStore Create() => new InMemorySiteStore();
}

public sealed class SiteThemeEfCoreStoreTests : SiteThemeStoreContract
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-site-themes-{Guid.NewGuid():N}.db");
    private ServiceProvider? _services;

    protected override ISiteStore Create()
    {
        _services = new ServiceCollection().AddDbContextFactory<SiteDbContext>(o => o.UseSqlite($"Data Source={_file}")).BuildServiceProvider();
        return new EfCoreSiteStore<SiteDbContext>(_services);
    }

    public override async Task DisposeAsync()
    {
        if (_services != null) await _services.DisposeAsync();
        SqliteConnection.ClearAllPools();
        System.IO.File.Delete(_file);
    }
}

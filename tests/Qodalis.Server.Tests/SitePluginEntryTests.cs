using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Security;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// The site plugin as a server plugin (port of what applies of the Node <c>site-plugin-entry.test.ts</c>): its settings, the choice of the store, what it declares
/// (events, route permissions, public routes) and that the sites, uploads and versions survive a restart. The Node-only parts (the databases plugin's migration source,
/// the job fallback timer of its builder, <c>QdSiteBuilder</c>, the package.json block, the Console page listing) have no counterpart here.
/// </summary>
public sealed class SitePluginEntryTests : IAsyncLifetime
{
    private readonly List<string> _dirs = [];
    private SiteTestHost? _host;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_host != null) await _host.DisposeAsync();
        foreach (var d in _dirs) if (Directory.Exists(d)) Directory.Delete(d, true);
    }

    private string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-site-entry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    [Fact]
    public void The_settings_are_the_seven_of_the_entry_in_order_with_their_defaults_and_limits()
    {
        var settings = SitePluginEntry.Settings;
        Assert.Equal(["mediaDir", "maxUploadMb", "cacheSeconds", "submissionsPerHour", "keepVersions", "dataMaxRows", "dataCacheSeconds"], settings.Select(s => s.Key));
        string DefaultOf(string key) => (settings.First(s => s.Key == key).Default as JsonNode)?.ToJsonString() ?? settings.First(s => s.Key == key).Default?.ToString() ?? "";
        Assert.Equal(["\"\"", "10", "60", "10", "20"], new[] { "mediaDir", "maxUploadMb", "cacheSeconds", "submissionsPerHour", "keepVersions" }.Select(k => DefaultOf(k) is "" ? "\"\"" : DefaultOf(k)));
        Assert.All(settings.Where(s => s.Key is "mediaDir" or "maxUploadMb"), s => Assert.True(s.RequiresRestart));
    }

    [Theory]
    [InlineData(SiteStoreKind.Memory)]
    [InlineData(SiteStoreKind.Sqlite)]
    public async Task Without_a_store_package_the_sites_are_kept_in_memory_with_it_in_the_database(SiteStoreKind kind)
    {
        _host = await SiteTestHost.StartAsync(store: kind);
        var store = _host.Host.Services.GetRequiredService<ISiteStore>();
        Assert.StartsWith(kind == SiteStoreKind.Memory ? "InMemorySiteStore" : "EfCoreSiteStore", store.GetType().Name);
        Assert.Same(_host.Service, _host.Host.Services.GetRequiredService<SiteService>());
    }

    [Fact]
    public async Task Declares_its_events_the_route_permission_and_the_public_routes()
    {
        _host = await SiteTestHost.StartAsync();
        var catalog = _host.Host.Services.GetRequiredService<IQdEventCatalog>();
        var entries = catalog.All().Where(e => e.Type.StartsWith("site:")).ToList();
        Assert.Equal(["site:changed", "site:data-changed", "site:form-submitted", "site:published"], entries.Select(e => e.Type));
        string Audience(string type) => catalog.Find(type)!.Audience.ToJson().ToJsonString();
        Assert.Equal("\"internal\"", Audience("site:changed"));
        Assert.Equal("{\"permission\":\"site:read\"}", Audience("site:published"));
        Assert.Equal("{\"permission\":\"site:forms\"}", Audience("site:form-submitted"));
        var qdOptions = _host.Host.Services.GetRequiredService<QdServerOptions>();
        Assert.Contains(qdOptions.RoutePermissions, r => r == new QdRoutePermission("/api/v1/qd/site", "site:read", "site:read"));
        Assert.Contains(qdOptions.RoutePermissions, r => r.Public && r.Path == "/api/qd/site/public");
    }

    [Fact]
    public async Task Keeps_sites_pages_uploads_and_published_versions_across_a_restart_uploads_are_files_under_the_media_folder()
    {
        var dir = TempDir();
        _host = await SiteTestHost.StartAsync(store: SiteStoreKind.Sqlite, persistDir: dir);
        var a = new SiteApi(_host);
        var site = await a.Site("""{ "name": "Persistent", "pathPrefix": "/p" }""");
        var image = await a.Upload(Id(site), SiteTestHost.Png, "pic.png", new() { ["alt"] = "Pic" });
        Assert.Equal(201, image.Status);
        await a.Publish(Id(site), [Id(site, "homePageId")]);
        Assert.Equal([image.Id], Directory.GetFileSystemEntries(Path.Combine(dir, "media")).Select(Path.GetFileName));
        await _host.DisposeAsync();

        _host = await SiteTestHost.StartAsync(store: SiteStoreKind.Sqlite, persistDir: dir);
        a = new SiteApi(_host);
        var list = await a.Get("/sites");
        list.Body.AssertHolds("""{ "total": 1, "items": [{ "name": "Persistent" }] }""");
        Assert.False(string.IsNullOrEmpty(list.Items[0]!["activeVersionId"]!.GetValue<string>()));
        Assert.Equal(200, (await a.Fetch("/p")).Status);
        Assert.Equal(SiteTestHost.Png, (await a.Fetch(image["url"].GetValue<string>())).Bytes);
    }

    [Fact]
    public async Task The_options_drive_it_mediaDir_maxUploadMb_and_cacheSeconds()
    {
        var dir = TempDir();
        var media = Path.Combine(dir, "uploads");
        _host = await SiteTestHost.StartAsync(o =>
        {
            o.MediaDir = media;
            o.MaxUploadMb = 1;
            o.CacheSeconds = 7;
        }, store: SiteStoreKind.Sqlite);
        var a = new SiteApi(_host);
        var site = await a.Site("""{ "name": "S", "pathPrefix": "/s" }""");
        var big = SiteTestHost.Png.Concat(new byte[1024 * 1024]).ToArray();
        Assert.Equal(413, (await a.Upload(Id(site), big, "big.png")).Status);
        var ok = await a.Upload(Id(site), SiteTestHost.Png, "ok.png");
        Assert.Equal([ok.Id], Directory.GetFileSystemEntries(media).Select(Path.GetFileName));
        await a.Publish(Id(site), [Id(site, "homePageId")]);
        Assert.Equal("public, max-age=7", (await a.Fetch("/s")).Header("Cache-Control"));
    }

    [Fact]
    public async Task Reports_render_client_on_the_info_route_this_server_does_not_render_sites()
    {
        _host = await SiteTestHost.StartAsync();
        var a = new SiteApi(_host);
        var info = await a.Get("/info");
        Assert.Equal("client", info["render"].GetValue<string>());
        var site = await a.Site();
        var res = await a.Post($"/sites/{Id(site)}/publish", $$"""{ "publish": ["{{Id(site, "homePageId")}}"] }""");
        Assert.Equal((409, "render_on_client"), (res.Status, res.Code));
        // the client path works: bundle then versions
        await a.Publish(Id(site), [Id(site, "homePageId")]);
        Assert.Equal(200, (await a.Fetch("/demo")).Status);
    }
}

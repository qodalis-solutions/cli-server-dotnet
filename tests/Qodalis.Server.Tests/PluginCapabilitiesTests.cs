using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Plugins;
using Qodalis.Server.Abstractions.Site;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Weather;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Tests;

/// <summary>
/// Plugin capabilities (a closed list, declared by the entry, recorded by the loader at discovery) and the owner binding of the site plugin's block service: the loader hands each plugin <c>site.blocks</c> bound to that plugin,
/// so a pack is registered as that plugin whatever it passes, and removed only by it; the capability check is applied to the real owner (port of <c>plugin-capabilities.test.ts</c>).
/// </summary>
[Collection("ServerPlugins")]
public class PluginCapabilitiesTests : IAsyncLifetime
{
    private readonly List<IHost> _hosts = [];
    private readonly List<string> _dirs = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { /* in use */ }
        }
    }

    private async Task<IHost> StartAsync(Action<QdBuilder> configure)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-capabilities-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.ConfigureServerPlugins(o => o.DataDir = dir);
                configure(qd);
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        _hosts.Add(host);
        return host;
    }

    private static JsonObject Pack(string id, bool script)
    {
        var pack = new JsonObject
        {
            ["id"] = id, ["name"] = id,
            ["blocks"] = new JsonArray(new JsonObject { ["type"] = $"{id}:box", ["name"] = "Box", ["category"] = "content", ["template"] = "blocks/box.html", ["fields"] = new JsonArray(new JsonObject { ["name"] = "title", ["label"] = "Title", ["type"] = "string" }) }),
            ["files"] = new JsonArray(new JsonObject { ["path"] = "blocks/box.html", ["content"] = "<div class=\"box\">{{title}}</div>" }),
        };
        if (script)
        {
            pack["js"] = new JsonArray("js/box.js");
            ((JsonArray)pack["files"]!).Add(new JsonObject { ["path"] = "js/box.js", ["content"] = "void 0;" });
        }
        return pack;
    }

    /// <summary>A plugin entry that registers packs through the service the loader hands it.</summary>
    private sealed class Entry(string[]? capabilities, Action<ISiteBlocks?> use, IReadOnlyDictionary<string, string>? requires = null) : IQdPluginEntry
    {
        public IReadOnlyList<string>? Capabilities => capabilities;
        public IReadOnlyDictionary<string, string>? Requires => requires;

        public void Register(QdPluginContext context) => use(context.Service<ISiteBlocks>(SiteBlocksConstants.Service));
    }

    [Fact]
    public void TheCapabilitiesAreAClosedList_NormalisingKeepsTheKnownOnesSortedWithoutRepeats_TheLaterSourceThatDeclaresWins()
    {
        Assert.Equal(["outbound-http", "public-routes", "site-blocks", "visitor-scripts"], QdPluginCapabilities.All.Keys.Order().ToArray());
        Assert.True(QdPluginCapabilities.IsKnown("site-blocks"));
        Assert.False(QdPluginCapabilities.IsKnown("root"));
        Assert.Equal(["site-blocks", "visitor-scripts"], QdPluginCapabilities.Normalize(["visitor-scripts", "nope", "site-blocks", "site-blocks"]));
        // the entry's field wins over the record's
        Assert.Equal(["site-blocks"], QdPluginCapabilities.Normalize(["public-routes"], ["site-blocks"]));
        Assert.Empty(QdPluginCapabilities.Normalize(null, null));
        Assert.Equal(["site-blocks"], QdPluginCapabilities.DeclarationOf(JsonNode.Parse("""{ "capabilities": ["site-blocks"] }""")));
        Assert.Null(QdPluginCapabilities.DeclarationOf(JsonNode.Parse("""{ "name": "x" }""")));
    }

    [Fact]
    public async Task TheLoaderRecordsWhatTheWeatherPluginDeclares_AndItsPackIsAccepted()
    {
        var host = await StartAsync(qd =>
        {
            qd.AddSite();
            qd.AddPlugin<WeatherPluginEntry>();
        });
        var plugins = host.Services.GetRequiredService<QdServerPlugins>();
        var state = plugins.States().Single(s => s.Name == "weather");
        Assert.Equal(["outbound-http", "public-routes", "site-blocks", "visitor-scripts"], state.Capabilities);
        Assert.Equal(QdServerPluginStatuses.Loaded, state.Status);
        Assert.True(host.Services.GetRequiredService<QdPluginServices>().Get<SiteBlockPacks>(SiteBlocksConstants.Service)!.Registered("weather"));
        Assert.Equal(["outbound-http", "public-routes", "site-blocks", "visitor-scripts"], host.Services.GetRequiredService<QdPluginServices>().Get<QdServerPluginDirectory>(QdServerPluginDirectory.Name)!.CapabilitiesOf("weather"));
    }

    [Fact]
    public async Task ThePluginIsBoundToItsOwnIdentity_APackOfAnotherIdIsRefused_ItsCapabilitiesAreCheckedForItself_AndItRemovesOnlyItsOwnPacks()
    {
        var shopa = new List<SiteBlockPackResult>();
        var shopb = new List<SiteBlockPackResult>();
        var shopc = new List<SiteBlockPackResult>();
        var removed = new List<bool>();
        var host = await StartAsync(qd =>
        {
            qd.AddSite();
            // a plugin that declared `site-blocks` only: a pack with a script is refused, one without is accepted
            qd.AddPlugin(new Entry(["site-blocks"], b => { shopa.Add(b!.Register(Pack("shopa", true))); shopa.Add(b.Register(Pack("shopa-plain", false))); }), id: "shopa");
            // a plugin that declared nothing
            qd.AddPlugin(new Entry([], b => shopb.Add(b!.Register(Pack("shopb", false)))), id: "shopb");
            // a plugin that declared both: its packs are accepted, a pack of another id is refused whatever owner it names, and the pack of another plugin cannot be removed
            qd.AddPlugin(new Entry(["site-blocks", "visitor-scripts"], b =>
            {
                shopc.Add(b!.Register(Pack("shopc", true)));
                shopc.Add(b.Register(Pack("shopa-plain", false), "shopa"));
                shopc.Add(b.Register(Pack("other", false), "other"));
                removed.Add(b.Unregister("shopa-plain"));
                removed.Add(b.Unregister("shopc"));
            }), id: "shopc");
        });
        Assert.Equal(["capability_missing", ""], [shopa[0].Errors.FirstOrDefault()?.Code ?? "", shopa[1].Ok ? "" : "x"]);
        Assert.Contains("visitor-scripts", shopa[0].Errors[0].Message);
        Assert.Contains("(capabilities in its plugin entry)", shopa[0].Errors[0].Message);
        Assert.Equal("capability_missing", shopb[0].Errors[0].Code);
        Assert.Contains("site-blocks", shopb[0].Errors[0].Message);
        Assert.True(shopc[0].Ok);
        Assert.Equal(["invalid_pack_id", "invalid_pack_id"], [shopc[1].Errors[0].Code, shopc[2].Errors[0].Code]);
        // `shopa-plain` belongs to `shopa`: `shopc` cannot remove it, it removes its own
        Assert.Equal([false, true], removed);
        var blocks = host.Services.GetRequiredService<SiteBlockPacks>();
        Assert.Equal([true, false, false, false], [blocks.Registered("shopa-plain"), blocks.Registered("shopa"), blocks.Registered("shopb"), blocks.Registered("shopc")]);
        Assert.Equal("shopa", blocks.Get("shopa-plain").Plugin);
    }

    [Fact]
    public async Task TheCapabilitiesAreRecordedAtDiscovery_APluginWaitingForItsDependenciesShowsThemAndIsCheckedAgainstThemWhenItLoadsLater()
    {
        var host = await StartAsync(qd =>
        {
            qd.AddSite();
            qd.AddPlugin(new Entry(["site-blocks"], _ => { }), id: "first");
            qd.AddPlugin(new Entry(["site-blocks", "visitor-scripts"], _ => throw new InvalidOperationException("not run"), new Dictionary<string, string> { ["nothere"] = "*" }), id: "waiter");
        });
        var states = host.Services.GetRequiredService<QdServerPlugins>().States();
        var waiter = states.Single(s => s.Name == "waiter");
        Assert.Equal(QdServerPluginStatuses.NeedsDependencies, waiter.Status);
        Assert.Equal(["site-blocks", "visitor-scripts"], waiter.Capabilities);
        // the loader knows them for the site plugin's check too, though the plugin has not loaded
        Assert.Equal(["site-blocks", "visitor-scripts"], host.Services.GetRequiredService<QdPluginServices>().Get<QdServerPluginDirectory>(QdServerPluginDirectory.Name)!.CapabilitiesOf("waiter"));
        Assert.Null(host.Services.GetRequiredService<QdPluginServices>().Get<QdServerPluginDirectory>(QdServerPluginDirectory.Name)!.CapabilitiesOf("a-host-package"));
    }
}

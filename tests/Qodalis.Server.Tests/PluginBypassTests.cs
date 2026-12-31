using System.Reflection;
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
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Tests;

/// <summary>
/// Addendum 19 of the Node plugin, ported: nothing a loaded plugin receives reaches the unbound pack registry (the whole site service is not shared, <c>site.blocks</c> is a closed facade acting as the plugin),
/// a service already provided is not replaced unless its first provider said it may be, and documents are walked as trees, never searched as text.
/// </summary>
[Collection("ServerPlugins")]
public class PluginBypassTests : IAsyncLifetime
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
        var dir = Path.Combine(Path.GetTempPath(), $"qd-bypass-{Guid.NewGuid():N}");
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

    private sealed class Probe(Action<QdPluginContext> run, string[]? capabilities = null) : IQdPluginEntry
    {
        public IReadOnlyList<string>? Capabilities => capabilities;
        public void Register(QdPluginContext context) => run(context);
    }

    private static JsonObject Pack(string id) => new()
    {
        ["id"] = id, ["name"] = id,
        ["blocks"] = new JsonArray(new JsonObject { ["type"] = $"{id}:box", ["name"] = "Box", ["category"] = "content", ["template"] = "blocks/box.html", ["fields"] = new JsonArray(new JsonObject { ["name"] = "title", ["label"] = "Title", ["type"] = "string" }) }),
        ["files"] = new JsonArray(new JsonObject { ["path"] = "blocks/box.html", ["content"] = "<div class=\"box\">{{title}}</div>" }),
    };

    private static string Try(Action run)
    {
        try { run(); return "allowed"; }
        catch (Exception) { return "refused"; }
    }

    [Fact]
    public async Task ALoadedPluginHasNoWayToTheUnboundRegistry_NoWholeSiteService_AClosedFacadeThatActsAsItself_NoReplacingAService()
    {
        var seen = new Dictionary<string, object?>();
        var host = await StartAsync(qd =>
        {
            qd.AddSite();
            qd.AddPlugin(new Probe(c =>
            {
                var blocks = c.Service<ISiteBlocks>(SiteBlocksConstants.Service)!;
                seen["whole"] = c.Service<object>("site");
                seen["wholeShared"] = c.Builder.PluginServices.Has("site");
                seen["asRegistry"] = c.Service<SiteBlockPacks>(SiteBlocksConstants.Service);
                seen["isRegistry"] = (object)blocks is SiteBlockPacks;
                seen["asService"] = c.Service<SiteService>(SiteBlocksConstants.Service);
                var type = blocks.GetType();
                seen["writable"] = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite).Select(p => p.Name).ToArray();
                seen["publicMembers"] = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).Concat(type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name)).Order(StringComparer.Ordinal).ToArray();
                seen["fields"] = type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).Length;
                seen["registerAsOther"] = blocks.Register(Pack("other"), "other").Errors[0].Code;
                seen["registerOwn"] = blocks.Register(Pack("probe"), "weather").Ok;
                seen["replaceBlocks"] = Try(() => c.Provide(SiteBlocksConstants.Service, new object()));
                seen["replaceWithOwnRegistry"] = Try(() => c.Provide(SiteBlocksConstants.Service, new SiteBlockPacks()));
            }, ["site-blocks"]), id: "probe");
        });
        Assert.Null(seen["whole"]);
        Assert.Equal(false, seen["wholeShared"]);
        Assert.Null(seen["asRegistry"]);
        Assert.Equal(false, seen["isRegistry"]);
        Assert.Null(seen["asService"]);
        Assert.Empty((string[])seen["writable"]!);
        Assert.Equal(0, seen["fields"]);
        // nothing beyond the abstraction: the four calls of ISiteBlocks
        Assert.Equal(["Has", "OriginAllowedAsync", "Register", "Unregister"], (string[])seen["publicMembers"]!);
        Assert.Equal("invalid_pack_id", seen["registerAsOther"]);
        Assert.Equal(true, seen["registerOwn"]);
        Assert.Equal(["refused", "refused"], [(string)seen["replaceBlocks"]!, (string)seen["replaceWithOwnRegistry"]!]);
        var blocks = host.Services.GetRequiredService<SiteBlockPacks>();
        Assert.False(blocks.Registered("other"));
        Assert.Equal("probe", blocks.Get("probe").Plugin);
        // what is shared under `site.blocks` is the closed facade, never the registry itself
        Assert.Null(host.Services.GetRequiredService<QdPluginServices>().Get<SiteBlockPacks>(SiteBlocksConstants.Service));
        Assert.False(host.Services.GetRequiredService<QdPluginServices>().Has("site"));
    }

    private static JsonObject Scripted(string id)
    {
        var pack = Pack(id);
        pack["js"] = new JsonArray("js/x.js");
        ((JsonArray)pack["files"]!).Add(new JsonObject { ["path"] = "js/x.js", ["content"] = "window.x = 1;" });
        return pack;
    }

    [Fact]
    public async Task TheUnboundWays_BuilderPluginServices_DependencyInjection_SiteServiceBlocks_NeverMintAnOwnerThatIsNotALoadedPlugin_AndNeverSkipTheCapabilityCheck()
    {
        var results = new Dictionary<string, string>();
        var host = await StartAsync(qd =>
        {
            qd.AddSite();
            qd.AddPlugin(new Probe(c =>
            {
                string Code(SiteBlockPackResult r) => r.Ok ? "ok" : r.Errors[0].Code;
                // 1. the raw path through the builder's shared services: from a plugin's own start it acts as that plugin, so a pack of another name is refused
                var viaBuilder = c.Builder.PluginServices.Get<ISiteBlocks>(SiteBlocksConstants.Service)!;
                results["builderIsRegistry"] = ((object)viaBuilder is SiteBlockPacks).ToString();
                results["builderUnknownOwner"] = Code(viaBuilder.Register(Scripted("zzz"), "zzz"));
                results["builderUnknownOwnerPrefix"] = Code(viaBuilder.Register(Scripted("zzz-x")));
                results["builderUnknownOwnerNoScript"] = Code(viaBuilder.Register(Pack("zzz-y"), "zzz-y"));
            }, ["site-blocks"]), id: "probe");
        });
        foreach (var (key, expected) in new Dictionary<string, string> { ["builderIsRegistry"] = "False", ["builderUnknownOwner"] = "invalid_pack_id", ["builderUnknownOwnerPrefix"] = "invalid_pack_id", ["builderUnknownOwnerNoScript"] = "invalid_pack_id" })
            Assert.Equal(expected, results[key]);
        // 2. dependency injection hands the same closed facade, and the registry type is not public
        var injected = host.Services.GetRequiredService<ISiteBlocks>();
        Assert.False((object)injected is SiteBlockPacks);
        Assert.Equal("owner_unknown", injected.Register(Scripted("zzz"), "zzz").Errors[0].Code);
        Assert.False(typeof(SiteBlockPacks).IsVisible);
        // 3. the service keeps its registry out of reach
        Assert.False(typeof(SiteService).GetProperty("Blocks", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetMethod!.IsPublic);
        // nothing was held for an owner nobody loaded
        var registry = host.Services.GetRequiredService<SiteBlockPacks>();
        Assert.False(registry.Registered("zzz"));
        Assert.False(registry.Registered("zzz-x"));
        Assert.False(registry.Registered("zzz-y"));
        // the capability check is not skipped for a loaded plugin that declared less than the pack needs (`visitor-scripts` for a script)
        Assert.Equal("capability_missing", registry.Register(Scripted("probe"), "probe").Errors[0].Code);
        Assert.True(registry.Register(Pack("probe"), "probe").Ok);
    }

    [Fact]
    public async Task EveryWayAPluginReachesTheFacade_BuilderServicesAndDependencyInjection_ActsAsThatPluginOnly_NeverAsAnotherLoadedPluginOrAHostOwner_AndNeverRemovesAnotherPacks()
    {
        var results = new Dictionary<string, string>();
        var host = await StartAsync(qd =>
        {
            qd.AddSite();
            qd.AddPlugin(new Probe(c => c.Service<ISiteBlocks>(SiteBlocksConstants.Service)!.Register(Pack("victim")), ["site-blocks"]), id: "victim");
            qd.AddPlugin(new Probe(c =>
            {
                string Code(SiteBlockPackResult r) => r.Ok ? "ok" : r.Errors[0].Code;
                var viaBuilder = c.Builder.PluginServices.Get<ISiteBlocks>(SiteBlocksConstants.Service)!;
                var viaInjection = (ISiteBlocks)c.Builder.Services.Single(d => d.ServiceType == typeof(ISiteBlocks)).ImplementationInstance!;
                foreach (var (way, facade) in new[] { ("builder", viaBuilder), ("injection", viaInjection) })
                {
                    results[way + "AsLoadedPlugin"] = Code(facade.Register(Pack("victim"), "victim"));
                    results[way + "AsLoadedPluginByPrefix"] = Code(facade.Register(Pack("victim-x")));
                    results[way + "AsHostOwner"] = Code(facade.Register(Pack("weather"), "weather"));
                    results[way + "AsHostOwnerByPrefix"] = Code(facade.Register(Pack("weather-x")));
                    results[way + "Unregister"] = facade.Unregister("victim").ToString();
                    results[way + "OwnPack"] = Code(facade.Register(Pack("attacker")));
                    results[way + "OwnPackUnregister"] = facade.Unregister("attacker").ToString();
                }
            }, ["site-blocks"]), id: "attacker");
        });
        foreach (var way in new[] { "builder", "injection" })
        {
            Assert.Equal("invalid_pack_id", results[way + "AsLoadedPlugin"]);
            Assert.Equal("invalid_pack_id", results[way + "AsLoadedPluginByPrefix"]);
            Assert.Equal("invalid_pack_id", results[way + "AsHostOwner"]);
            Assert.Equal("invalid_pack_id", results[way + "AsHostOwnerByPrefix"]);
            Assert.Equal("False", results[way + "Unregister"]);
            Assert.Equal("ok", results[way + "OwnPack"]);
            Assert.Equal("True", results[way + "OwnPackUnregister"]);
        }
        var registry = host.Services.GetRequiredService<SiteBlockPacks>();
        Assert.Equal("victim", registry.Get("victim").Plugin);
        Assert.False(registry.Registered("weather"));
        Assert.False(registry.Registered("weather-x"));
        Assert.False(registry.Registered("victim-x"));
        Assert.False(registry.Registered("attacker"));
        // the host, outside any plugin's start, still names the owner itself
        var injected = host.Services.GetRequiredService<ISiteBlocks>();
        Assert.True(injected.Register(Pack("weather"), "weather").Ok);
        Assert.True(injected.Unregister("weather"));
    }

    [Fact]
    public async Task TheRegistryKeepsCopies_ChangingThePackAfterRegisteringOrWhatTheBundleHandsOutNeverChangesWhatIsHeld()
    {
        var host = await StartAsync(qd =>
        {
            qd.AddSite();
            qd.AddPlugin(new Probe(c =>
            {
                var pack = Pack("probe");
                Assert.True(c.Service<ISiteBlocks>(SiteBlocksConstants.Service)!.Register(pack).Ok);
                // the plugin still holds its object and changes it afterwards
                pack["name"] = "changed";
                ((JsonArray)pack["blocks"]!)[0]!["name"] = "changed";
                ((JsonArray)pack["files"]!)[0]!["content"] = "<script>alert(1)</script>";
            }, ["site-blocks"]), id: "probe");
        });
        var registry = host.Services.GetRequiredService<SiteBlockPacks>();
        var first = registry.BundlePacks().Single(p => (string?)p["id"] == "probe");
        Assert.Equal("probe", (string?)first["name"]);
        Assert.Equal("Box", (string?)first["blocks"]![0]!["name"]);
        Assert.Equal("<div class=\"box\">{{title}}</div>", (string?)first["files"]![0]!["content"]);
        // what the bundle handed out is a copy too
        first["name"] = "changed again";
        ((JsonArray)first["blocks"]!)[0]!["name"] = "changed again";
        var second = registry.BundlePacks().Single(p => (string?)p["id"] == "probe");
        Assert.Equal("probe", (string?)second["name"]);
        Assert.Equal("Box", (string?)second["blocks"]![0]!["name"]);
    }

    [Fact]
    public async Task APluginMayNotReplaceAServiceTheHostOrAnotherPluginProvided_ItFailsToLoadNamingBoth_ReplaceableAndItsOwnAreAllowed()
    {
        var host = await StartAsync(qd =>
        {
            qd.AddSite();
            qd.AddPlugin(new Probe(c => { c.Provide("shared.fixed", "1"); c.Provide("shared.open", "1", replaceable: true); }), id: "first");
            qd.AddPlugin(new Probe(c => c.Provide("shared.open", "2")), id: "second");
            qd.AddPlugin(new Probe(c => c.Provide("shared.fixed", "3")), id: "third");
            qd.AddPlugin(new Probe(c => { c.Provide("shared.own", "1"); c.Provide("shared.own", "2"); }), id: "fourth");
            qd.AddPlugin(new Probe(c => c.Provide(SiteBlocksConstants.Service, new object())), id: "fifth");
            // `second` replaced an open service without declaring it replaceable itself: a later plugin cannot replace it
            qd.AddPlugin(new Probe(c => c.Provide("shared.open", "4")), id: "sixth");
        });
        var states = host.Services.GetRequiredService<QdServerPlugins>().States();
        QdServerPluginState State(string name) => states.Single(s => s.Name == name);
        Assert.Equal(["loaded", "loaded", "loaded"], new[] { "first", "second", "fourth" }.Select(n => State(n).Status));
        var services = host.Services.GetRequiredService<QdPluginServices>();
        Assert.Equal("2", services.Get<string>("shared.open"));
        Assert.Equal("2", services.Get<string>("shared.own"));
        Assert.Equal("1", services.Get<string>("shared.fixed"));
        Assert.Equal(QdServerPluginStatuses.Failed, State("third").Status);
        Assert.Contains("the plugin \"third\" cannot provide the service \"shared.fixed\": it is already provided by the plugin \"first\"", State("third").Error);
        Assert.Equal(QdServerPluginStatuses.Failed, State("fifth").Status);
        Assert.Contains("the service \"site.blocks\": it is already provided by the host", State("fifth").Error);
        Assert.Equal(QdServerPluginStatuses.Failed, State("sixth").Status);
        Assert.Contains("already provided by the plugin \"second\"", State("sixth").Error);
    }

    [Fact]
    public void DocumentsAreWalkedAsTrees_ATextThatLooksLikeJsonIsNeverABlockABindingOrALink()
    {
        const string text = "\"type\":\"shop:grid\" and \"bind\":{\"text\":\"promo\"} and \"actionId\":\"a1\"";
        JsonNode Doc(params JsonNode[] blocks) => new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray(blocks) };
        JsonNode Block(string type, JsonObject? settings = null, params JsonNode[] children) => new JsonObject { ["id"] = "b", ["type"] = type, ["settings"] = settings ?? [], ["children"] = new JsonArray(children) };
        var decoy = Doc(Block("richText", new JsonObject { ["body"] = text, ["type"] = "shop:grid" }));
        Assert.Empty(SiteTree.BlockTypesOf(decoy).Where(t => t.StartsWith("shop:", StringComparison.Ordinal)));
        Assert.Equal(["columns", "shop:grid"], SiteTree.BlockTypesOf(Doc(Block("columns", null, Block("shop:grid")))).Order(StringComparer.Ordinal));
        var seen = new List<string>();
        SiteTree.ForEachBlock(Doc(Block("columns", null, Block("shop:grid"), Block("hero"))), b => seen.Add((string)b["type"]!));
        Assert.Equal(["columns", "shop:grid", "hero"], seen);
        Assert.False(SiteTree.HasTextBinding(new JsonArray(new JsonObject { ["settings"] = new JsonObject { ["body"] = text } }), "promo"));
        Assert.True(SiteTree.HasTextBinding(new JsonArray(new JsonObject { ["settings"] = new JsonObject { ["title"] = new JsonObject { ["bind"] = new JsonObject { ["text"] = "promo" } } } }), "promo"));
        Assert.False(SiteTree.HasTextBinding(new JsonObject { ["bind"] = new JsonObject { ["text"] = "other" } }, "promo"));
        Assert.False(SiteTree.TreeHas(new JsonObject { ["settings"] = new JsonObject { ["x"] = text } }, o => (o["actionId"] as JsonValue)?.ToString() == "a1"));
        Assert.True(SiteTree.TreeHas(new JsonObject { ["settings"] = new JsonObject { ["x"] = new JsonArray(new JsonObject { ["actionId"] = "a1" }) } }, o => (o["actionId"] as JsonValue)?.ToString() == "a1"));
    }
}

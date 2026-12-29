using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The Console plugins' settings reach every copy (contract 35.2): the admin plugin reads a section again on <c>config:changed</c> from another copy.</summary>
public sealed class AdminConfigReloadCopiesTests : IAsyncLifetime
{
    private const string Tickets = "@acme/console-plugin-tickets";
    private const string Base = MarketplaceTestHost.Base;

    private readonly MarketplaceTestServers _servers = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _servers.DisposeAsync();

    private async Task<MarketplaceTestHost> CopyAsync(FakeMarketplaceNet net, CopiesHub hub, IQdConfigStore store, string id)
    {
        var h = await _servers.StartAsync(net, configure: qd =>
        {
            qd.ServerOptions.InstanceId = id;
            qd.Services.AddQdEventTransport(new CopiesHubTransport(hub));
            qd.SetConfigStore(store);
        });
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);
        return h;
    }

    private static async Task<int> RefreshAsync(MarketplaceTestHost h)
    {
        var body = JsonNode.Parse(await (await h.Get($"{Base}/installed/{Tickets}/config")).Content.ReadAsStringAsync())!;
        return body["values"]!["refreshSeconds"]!.GetValue<int>();
    }

    [Fact]
    public async Task ASettingSavedOnA_IsReadByB_AndTheSubscriptionIsASystemOneWithItsTitle()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0", Config: JsonNode.Parse("""{"entries":[{"key":"refreshSeconds","type":"number","default":30,"validation":{"min":5,"max":3600}}]}"""))], title: "Tickets");
        var hub = new CopiesHub();
        var store = new InMemoryConfigStore();
        var a = await CopyAsync(net, hub, store, "copy-a");
        var b = await CopyAsync(net, hub, store, "copy-b");
        Assert.Equal(30, await RefreshAsync(b));
        Assert.Equal(200, (int)(await a.Put(Tickets, JsonNode.Parse("""{"config":{"refreshSeconds":45}}""")!)).StatusCode);
        Assert.Equal(45, await RefreshAsync(a));
        Assert.True(await CopyServer.UntilAsync(async () => await RefreshAsync(b) == 45));
        // the origin of the event is the copy that saved it
        Assert.Contains(a.ConfigEvents, e => e.Data.TryGetValue("origin", out var o) && o?.ToString() == "copy-a");
        var res = await b.Client.GetFromJsonAsync<JsonElement>("/api/v1/qd/events/subscribers?size=100", new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var items = res.TryGetProperty("items", out var i) ? i : res;
        var mine = items.EnumerateArray().Where(s => s.TryGetProperty("title", out var t) && t.GetString() == "Reloads changed settings").ToList();
        // the admin plugin's source is its id: the assembly's name
        Assert.Equal(["Qodalis.Server.Plugin.Admin", "core"], mine.Select(s => s.GetProperty("source").GetString()!).Order(StringComparer.Ordinal).ToArray());
        Assert.All(mine, s => { Assert.Equal("config:changed", s.GetProperty("pattern").GetString()); Assert.True(s.GetProperty("system").GetBoolean()); });
    }

    [Fact]
    public async Task AStoreWhoseVersionsWentBack_IsFollowedByB_AndASaveOnBWorks()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0", Config: JsonNode.Parse("""{"entries":[{"key":"refreshSeconds","type":"number","default":30,"validation":{"min":5,"max":3600}}]}"""))], title: "Tickets");
        var hub = new CopiesHub();
        var store = new ConfigReloadCopiesTests.ResettableStore();
        var a = await CopyAsync(net, hub, store, "copy-a");
        var b = await CopyAsync(net, hub, store, "copy-b");
        foreach (var n in new[] { 41, 42, 43 })
        {
            Assert.Equal(200, (int)(await a.Put(Tickets, JsonNode.Parse($"{{\"config\":{{\"refreshSeconds\":{n}}}}}")!)).StatusCode);
            Assert.True(await CopyServer.UntilAsync(async () => await RefreshAsync(b) == n));
        }
        store.Reset();
        Assert.Equal(200, (int)(await a.Put(Tickets, JsonNode.Parse("""{"config":{"refreshSeconds":50}}""")!)).StatusCode);
        Assert.True(await CopyServer.UntilAsync(async () => await RefreshAsync(b) == 50));
        Assert.Equal(200, (int)(await b.Put(Tickets, JsonNode.Parse("""{"config":{"refreshSeconds":55}}""")!)).StatusCode);
        Assert.Equal(55, await RefreshAsync(b));
    }
}

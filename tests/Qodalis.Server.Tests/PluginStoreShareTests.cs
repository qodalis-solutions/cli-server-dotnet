using Qodalis.Server.Plugins;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The admin plugin shares its Plugin store client as the plugin service <c>plugin-store</c> once the server starts, with the store's address and the fake marketplace's handler; with the store off there is none.</summary>
public sealed class PluginStoreShareTests : IAsyncLifetime
{
    private readonly MarketplaceTestServers _servers = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _servers.DisposeAsync();

    [Fact]
    public async Task TheClientIsSharedAndAnswersThroughTheMarketplacesHandler()
    {
        var net = new FakeMarketplaceNet();
        var host = await _servers.StartAsync(net);
        var store = host.Service<QdPluginServices>().Get<IQdPluginStore>(IQdPluginStore.Name);
        Assert.NotNull(store);
        Assert.Equal(FakeMarketplaceNet.Market, store.Url);
        Assert.Null(await store.JsonAsync("/nothing-here"));
        Assert.Contains(net.Calls, c => c.StartsWith($"{FakeMarketplaceNet.Market}/api/v1/qd/marketplace/nothing-here", StringComparison.Ordinal));
        Assert.StartsWith("sha512-", store.Integrity("x"u8));
    }

    [Fact]
    public async Task WithTheStoreOffThereIsNoService()
    {
        var host = await _servers.StartAsync(enabled: false);
        Assert.Null(host.Service<QdPluginServices>().Get<IQdPluginStore>(IQdPluginStore.Name));
    }
}

using Qodalis.Server.Plugin.Admin.Services;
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

    private sealed class Lines : Microsoft.Extensions.Logging.ILogger
    {
        public readonly List<(Microsoft.Extensions.Logging.LogLevel Level, string Text)> Entries = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task AHostHandlerTurnsTheDownloadAddressChecksOffAndTheServerSaysSoAtStart_TheNetworkClientSaysNothing()
    {
        var services = new QdPluginServices();
        var withHandler = new PluginStoreClient(new ConsoleMarketplaceOptions { Url = "https://store.test", HttpHandler = new HttpClientHandler() });
        var lines = new Lines();
        await new PluginStoreShare(withHandler, services, lines).StartAsync(default);
        var warning = Assert.Single(lines.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, warning.Level);
        Assert.Contains("HttpHandler", warning.Text);
        Assert.Contains("private", warning.Text);
        Assert.False(withHandler.ChecksDownloadAddresses);
        var real = new PluginStoreClient(new ConsoleMarketplaceOptions { Url = "https://store.test" });
        var quiet = new Lines();
        await new PluginStoreShare(real, services, quiet).StartAsync(default);
        Assert.Empty(quiet.Entries);
        Assert.True(real.ChecksDownloadAddresses);
    }
}

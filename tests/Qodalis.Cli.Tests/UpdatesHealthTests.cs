using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Health;
using Qodalis.Cli.Plugin.Admin.Services;

namespace Qodalis.Cli.Tests;

/// <summary>The Plugin store and the NuGet registry are in the health list from the start; the update check is what makes them ok or failing (contract 37, 38).</summary>
public sealed class UpdatesHealthTests
{
    private sealed class Rig : IDisposable
    {
        public CliServiceHealth Health { get; } = new();
        public FakeNuGetFeed Feed { get; } = new() { Versions = ["1.0.0-beta.33"] };
        public bool StoreDown;
        public UpdateChecker Checker { get; }
        public UpdateCheckerStartup Startup { get; }

        public Rig(bool consoleStore = true, string? nuGetFeed = null, string? storeUrl = null)
        {
            Checker = new UpdateChecker(new UpdateCheckerSources
            {
                ServerVersion = () => "1.0.0-beta.33",
                NuGetFeed = nuGetFeed ?? FakeNuGetFeed.Feed,
                HttpHandler = Feed,
                ConsoleSearch = consoleStore ? (_, _, _) => StoreDown ? throw new InvalidOperationException("the Plugin store is unreachable") : Task.FromResult(new JsonObject { ["items"] = new JsonArray(), ["total"] = 0 }) : null,
                StoreUrl = consoleStore ? storeUrl ?? "https://plugins.test" : null,
                Health = () => Health,
            }, new AdminUpdateCheckOptions { Enabled = false });
            Startup = new UpdateCheckerStartup(Checker, null, null);
            Startup.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        public CliServiceStatus? Entry(string id) => Health.GetAll().FirstOrDefault(s => s.Id == id);

        public void Dispose() => Checker.Dispose();
    }

    [Fact]
    public async Task BothAreListedAtStartAsUnknown_OkAfterACheckThatReadThem()
    {
        using var rig = new Rig();
        var store = rig.Entry("plugin-store")!;
        Assert.Equal(("Plugin store", "https://plugins.test", "unknown"), (store.Name, store.Description, store.State));
        var nuget = rig.Entry("nuget-registry")!;
        Assert.Equal(("NuGet registry", FakeNuGetFeed.Feed, "unknown"), (nuget.Name, nuget.Description, nuget.State));
        await rig.Checker.CheckAsync();
        Assert.Equal("ok", rig.Entry("plugin-store")!.State);
        Assert.Equal("ok", rig.Entry("nuget-registry")!.State);
    }

    [Fact]
    public void TheDescriptionsShowSchemeHostAndPathOnly_NeverUserInfoOrAQueryString()
    {
        using var rig = new Rig(nuGetFeed: "https://feed-user:feed-pass@feed.test:8443/nuget/v3?apikey=feed-secret#frag", storeUrl: "https://me:pw@plugins.test/store/?token=store-secret");
        Assert.Equal("https://feed.test:8443/nuget/v3", rig.Entry("nuget-registry")!.Description);
        Assert.Equal("https://plugins.test/store", rig.Entry("plugin-store")!.Description);
        Assert.DoesNotContain("secret", string.Concat(rig.Health.GetAll().Select(s => s.Description)));
    }

    [Theory]
    [InlineData("https://api.nuget.org/v3-flatcontainer", "https://api.nuget.org/v3-flatcontainer")]
    [InlineData("https://api.nuget.org/v3-flatcontainer/", "https://api.nuget.org/v3-flatcontainer")]
    [InlineData("http://u:p@host/", "http://host")]
    [InlineData("https://host:443/a?b=c", "https://host/a")]
    [InlineData("not a url", "not a url")]
    public void DescribeUrl_KeepsSchemeHostPortAndPath(string url, string shown) => Assert.Equal(shown, CliPluginHealth.DescribeUrl(url));

    [Fact]
    public async Task AStoreThatCannotBeRead_FailsPluginStoreOnly_TheNextGoodCheckRestoresIt()
    {
        using var rig = new Rig();
        rig.StoreDown = true;
        await rig.Checker.CheckAsync();
        var store = rig.Entry("plugin-store")!;
        Assert.Equal("failing", store.State);
        Assert.Equal("the Plugin store is unreachable", store.LastError);
        Assert.Equal("ok", rig.Entry("nuget-registry")!.State);
        rig.StoreDown = false;
        await rig.Checker.CheckAsync();
        Assert.Equal("ok", rig.Entry("plugin-store")!.State);
    }

    [Fact]
    public async Task AnUnreachableRegistry_FailsNuGetRegistryOnly()
    {
        using var rig = new Rig();
        rig.Feed.Down = true;
        await rig.Checker.CheckAsync();
        Assert.Equal("failing", rig.Entry("nuget-registry")!.State);
        Assert.Equal("ok", rig.Entry("plugin-store")!.State);
    }

    [Fact]
    public void WithoutAMarketplace_OnlyTheRegistryIsListed()
    {
        using var rig = new Rig(consoleStore: false);
        Assert.Null(rig.Entry("plugin-store"));
        Assert.NotNull(rig.Entry("nuget-registry"));
    }

    [Fact]
    public async Task BothLeaveTheListWhenTheHostStops_AndALateCheckDoesNotBringThemBack()
    {
        using var rig = new Rig();
        await rig.Startup.StopAsync(CancellationToken.None);
        Assert.Empty(rig.Health.GetAll());
        await rig.Checker.CheckAsync();
        Assert.Empty(rig.Health.GetAll());
    }
}

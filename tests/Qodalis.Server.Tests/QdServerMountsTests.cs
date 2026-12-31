using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Tests;

/// <summary>The plugin service <c>server.mounts</c> (port of what applies of the Node one in <c>create-qd-server.ts</c>): the first path segments the server really answers, read at call time.</summary>
public sealed class QdServerMountsTests : IAsyncLifetime
{
    private SiteTestHost? _host;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_host != null) await _host.DisposeAsync();
    }

    private async Task<QdServerMounts> Start(Action<Qodalis.Server.Extensions.QdBuilder>? qd = null, Action<IApplicationBuilder>? afterRouting = null)
    {
        _host = await SiteTestHost.StartAsync(qd: qd, afterRouting: afterRouting);
        return _host.Host.Services.GetRequiredService<QdServerMounts>();
    }

    [Fact]
    public async Task IsSharedAsThePluginServiceServerMounts_AndHoldsTheFixedPrefixesAndTheControllersRoutes()
    {
        var mounts = await Start();
        Assert.Same(mounts, _host!.Host.Services.GetRequiredService<QdPluginServices>().Get<QdServerMounts>(QdServerMounts.Name));
        var segments = mounts.Segments();
        Assert.Subset(segments.ToHashSet(), new HashSet<string> { "api", "ws", "qd", "assets" });
        Assert.Equal(segments.Count, segments.Distinct().Count());
        Assert.All(segments, s => Assert.Equal(s.ToLowerInvariant(), s));
    }

    [Fact]
    public async Task ARouteAnotherPluginMounts_IsListedByItsFirstLiteralSegment_ParametersAreNot()
    {
        var mounts = await Start(afterRouting: app => app.UseEndpoints(e =>
        {
            e.MapGet("/Shop-Api/orders", () => "orders");
            e.MapGet("/{tenant}/page", () => "tenant");
        }));
        var segments = mounts.Segments();
        Assert.Contains("shop-api", segments);
        Assert.DoesNotContain(segments, s => s.Contains('{') || s == "tenant");
    }

    [Fact]
    public async Task APublicRouteOfAPlugin_IsListed()
    {
        var mounts = await Start(qd: c => c.ServerOptions.RoutePermissions.Add(new Qodalis.Server.Security.QdRoutePermission("/pub-x/things", "", null, Public: true)));
        Assert.Contains("pub-x", mounts.Segments());
    }

    [Fact]
    public async Task APrefixAPluginAdds_IsAskedOnEveryCall_SoAMovedConsoleIsSeenAtOnce()
    {
        var mounts = await Start();
        var console = "/console-a/admin";
        mounts.Add(() => [console]);
        Assert.Contains("console-a", mounts.Segments());
        console = "/console-b";
        var after = mounts.Segments();
        Assert.Contains("console-b", after);
        Assert.DoesNotContain("console-a", after);
    }

    [Fact]
    public async Task AConsoleModuleWithItsOwnPrefix_IsListed_BecauseTheStaticFilesAnswerThere()
    {
        var dir = Directory.CreateTempSubdirectory("qd-mounts-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "extension.js"), "export default {};");
            var files = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(dir);
            var mounts = await Start(qd: c => c.AddConsoleModule(new Qodalis.Server.Models.QdConsoleModule { Id = "mounted-x", Title = "X", Prefix = "/my-module-x/files" }, files));
            Assert.Contains("my-module-x", mounts.Segments());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("/qd/admin", "qd")]
    [InlineData("shop", "shop")]
    [InlineData("/Shop/a/b?x=1", "shop")]
    [InlineData("~/Shop/a", "shop")]
    [InlineData("~/{id}/x", null)]
    [InlineData("/{id}/x", null)]
    [InlineData("/*path", null)]
    [InlineData("/", null)]
    [InlineData(null, null)]
    public void TheFirstSegment_IsTheLiteralLowerCaseOne(string? path, string? expected) => Assert.Equal(expected, QdServerMounts.FirstSegment(path));
}

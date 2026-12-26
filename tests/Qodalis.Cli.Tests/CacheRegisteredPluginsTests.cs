using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Expressions;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Plugin.Events.EfCore;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Docker;

namespace Qodalis.Cli.Tests;

/// <summary>What plugins register on the Cache tab (contract 35.4): flows compiled graphs and expressions, the database transport's group rows, docker folder checks.</summary>
public sealed class CacheRegisteredPluginsTests : ComposeTestBase
{
    private static Dictionary<string, CliCacheStoreRow> Registered(IServiceProvider services) =>
        services.GetRequiredService<CliCache>().RegisteredStats().ToDictionary(r => r.Id);

    [Fact]
    public async Task Flows_ListsItsCompiledGraphsAndExpressions_CountsWhatTheyHold_ClearsThem_AndDropsThemWhenTheServerStops()
    {
        await using var h = await FlowsApiHost.StartAsync();
        Assert.Equal(["flows.compiled-graphs", "flows.expressions"], Registered(h.Host.Services).Keys.Order(StringComparer.Ordinal));
        var id = await h.MakeAsync("hello", publish: true);
        var run = (await h.Post($"/{id}/run", """{"input":{"name":"Ana"}}"""))["runId"]!.GetValue<string>();
        await h.FinishedAsync(run);
        var rows = Registered(h.Host.Services);
        Assert.Equal(("registered", "flows", true), (rows["flows.compiled-graphs"].Kind, rows["flows.compiled-graphs"].Plugin, rows["flows.compiled-graphs"].CanClear));
        Assert.True(rows["flows.compiled-graphs"].Entries > 0);
        Assert.True(rows["flows.compiled-graphs"].Hits + rows["flows.compiled-graphs"].Misses > 0);
        Assert.True(rows["flows.expressions"].Entries > 0);
        Assert.True(rows["flows.expressions"].Hits + rows["flows.expressions"].Misses > 0);
        var cache = h.Service<ICliCache>();
        var api = h.Service<CliCacheApi>();
        Assert.True(await api.ClearAsync(null, null, null, null, false, null, "flows.compiled-graphs") > 0);
        Assert.Equal(0, Registered(h.Host.Services)["flows.compiled-graphs"].Entries);
        // the graph is compiled again on the next run
        var again = (await h.Post($"/{id}/run", "{}"))["runId"]!.GetValue<string>();
        Assert.Equal("completed", (await h.FinishedAsync(again))["status"]!.GetValue<string>());
        Assert.True(Registered(h.Host.Services)["flows.compiled-graphs"].Entries > 0);
        // the parse caches are the process's (other tests parse at the same time): clearing them is only checked not to fail
        Assert.True(await api.ClearAsync(null, null, null, null, false, null, "flows.expressions") >= 0);
        var root = (CliCache)cache;
        var host = h.Host;
        await host.StopAsync();
        Assert.Empty(root.RegisteredStats().Where(r => r.Plugin == "flows"));
    }

    [Fact]
    public void TheExpressionCaches_CountHitsAndMisses_AndClear()
    {
        // The caches are the process's and other tests parse at the same time: counters only grow, and a cleared entry is a new object
        var source = "g" + Guid.NewGuid().ToString("N") + ".x + 2";
        var before = FlowExpression.CacheStats();
        var first = FlowExpression.Parse(source);
        Assert.Same(first, FlowExpression.Parse(source));
        FlowExpression.ParseTemplate("x {{ " + source + " }}");
        var after = FlowExpression.CacheStats();
        Assert.True(after.Entries >= 2);
        Assert.True(after.Hits - before.Hits >= 1);
        Assert.True(after.Misses - before.Misses >= 2);
        FlowExpression.ClearCaches();
        Assert.NotSame(first, FlowExpression.Parse(source));
    }

    [Fact]
    public async Task TheEventsDatabaseTransport_RegistersItsGroupRows_StatsOnly_AFunctionThePluginPasses()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qcli-reg-events-{Guid.NewGuid():N}.db");
        try
        {
            await using var h = await ConfigTestHost.StartAsync(cli => cli.AddEventsEfCore(o => o.UseSqlite($"Data Source={file}")));
            var row = Registered(h.Host.Services)["events-database.groups"];
            Assert.Equal(("registered", "events-database", false), (row.Kind, row.Plugin, row.CanClear));
            var bus = h.Service<Qodalis.Cli.Abstractions.Events.ICliEventBus>();
            bus.Subscribe("app:*", (_, _) => Task.CompletedTask, new Qodalis.Cli.Abstractions.Events.CliEventSubscribeOptions { Group = "test.reg" });
            await bus.PublishAsync("app:one", new { });
            for (var i = 0; i < 200 && Registered(h.Host.Services)["events-database.groups"].Entries == 0; i++) await Task.Delay(25);
            row = Registered(h.Host.Services)["events-database.groups"];
            Assert.True(row.Entries > 0);
            Assert.True(row.Hits + row.Misses > 0);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public void TheEventsTransport_NeverCallsTheCache()
    {
        // the events code must not use the cache: its invalidation travels over events (contract 35.1)
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "plugins", "events-efcore"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var folder = Path.Combine(dir!.FullName, "plugins", "events-efcore");
        var transport = File.ReadAllText(Path.Combine(folder, "EfCoreEventTransport.cs"));
        Assert.DoesNotContain("ICliCache", transport);
        Assert.DoesNotContain("RegisterLocal", transport);
    }

    [Fact]
    public async Task Docker_RegistersItsFolderChecks_CountsThem_AndClears()
    {
        var (h, api) = await Start();
        var root = Folder();
        StackFile(root, "alpha");
        h.Settings = h.Settings with { ComposeRoots = [root] };
        var cache = h.Services.GetRequiredService<CliCache>();
        var row = cache.RegisteredStats().Single(r => r.Id == "docker.folder-checks");
        Assert.Equal(("registered", "docker", true), (row.Kind, row.Plugin, row.CanClear));
        Assert.Equal(0, row.Entries);
        Assert.Equal(200, (await api.Get("/stacks")).Status);
        row = cache.RegisteredStats().Single(r => r.Id == "docker.folder-checks");
        Assert.True(row.Entries > 0);
        Assert.True(row.Misses > 0);
        Assert.Equal(200, (await api.Get("/stacks")).Status);
        Assert.True(cache.RegisteredStats().Single(r => r.Id == "docker.folder-checks").Hits > 0);
        cache.FindRegistered("docker.folder-checks")!.Clear!();
        Assert.Equal(0, cache.RegisteredStats().Single(r => r.Id == "docker.folder-checks").Entries);
    }
}

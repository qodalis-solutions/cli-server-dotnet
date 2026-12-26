using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Expressions;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Plugin.Flows;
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
        // the parse caches are this host's own: clearing them empties exactly its entries
        Assert.True(await api.ClearAsync(null, null, null, null, false, null, "flows.expressions") > 0);
        Assert.Equal(0, Registered(h.Host.Services)["flows.expressions"].Entries);
        var root = (CliCache)cache;
        var host = h.Host;
        await host.StopAsync();
        Assert.Empty(root.RegisteredStats().Where(r => r.Plugin == "flows"));
    }

    [Fact]
    public async Task TheExpressionCaches_BelongToTheirHost_TwoHostsInOneProcess_NeitherSeesTheOthersEntriesHitsOrAClear()
    {
        await using var a = await FlowsApiHost.StartAsync();
        await using var b = await FlowsApiHost.StartAsync();
        Assert.NotSame(a.Service<FlowStepRegistry>().Expressions, b.Service<FlowStepRegistry>().Expressions);
        var bBefore = Registered(b.Host.Services)["flows.expressions"];
        var id = await a.MakeAsync("hello", publish: true);
        await a.FinishedAsync((await a.Post($"/{id}/run", """{"input":{"name":"Ana"}}"""))["runId"]!.GetValue<string>());
        // A parsed and ran: it shows entries and misses; B shows nothing of it
        var aRow = Registered(a.Host.Services)["flows.expressions"];
        Assert.True(aRow.Entries > 0);
        Assert.True(aRow.Misses > 0);
        var bAfter = Registered(b.Host.Services)["flows.expressions"];
        Assert.Equal((bBefore.Entries, bBefore.Hits, bBefore.Misses), (bAfter.Entries, bAfter.Hits, bAfter.Misses));
        // the same flow on B fills B's own entries (its misses, not a hit on A's parse)
        var idB = await b.MakeAsync("hello", publish: true);
        await b.FinishedAsync((await b.Post($"/{idB}/run", """{"input":{"name":"Ana"}}"""))["runId"]!.GetValue<string>());
        var bRow = Registered(b.Host.Services)["flows.expressions"];
        Assert.True(bRow.Entries > 0);
        Assert.True(bRow.Misses > bBefore.Misses);
        // a clear on A leaves B as it was
        var bEntries = bRow.Entries;
        Assert.True(await a.Service<CliCacheApi>().ClearAsync(null, null, null, null, false, null, "flows.expressions") > 0);
        Assert.Equal(0, Registered(a.Host.Services)["flows.expressions"].Entries);
        Assert.Equal(bEntries, Registered(b.Host.Services)["flows.expressions"].Entries);
    }

    [Fact]
    public void TheSharedExpressionCaches_CountHitsAndMisses_AndClear()
    {
        // The shared caches (callers that name none) are the process's and other tests parse at the same time: counters only grow, and a cleared entry is a new object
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

    /// <summary>
    /// The group rows the transport keeps are read by a write (publish) and dropped by a group that is added. The test drives the transport itself and awaits every step: the bus adds a group
    /// in the background, so a test that subscribes and publishes through the bus cannot know whether the row was read before or after the add that drops them (it used to wait 5 s for rows
    /// that an add had just dropped, with no later write to read them again).
    /// </summary>
    [Fact]
    public async Task TheEventsDatabaseTransport_RegistersItsGroupRows_StatsOnly_AFunctionThePluginPasses()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qcli-reg-events-{Guid.NewGuid():N}.db");
        try
        {
            await using var h = await ConfigTestHost.StartAsync(cli => cli.AddEventsEfCore(o => o.UseSqlite($"Data Source={file}")));
            var row = Registered(h.Host.Services)["events-database.groups"];
            Assert.Equal(("registered", "events-database", false), (row.Kind, row.Plugin, row.CanClear));
            var transport = (EfCoreEventTransport)h.Service<Qodalis.Cli.Abstractions.Events.ICliEventTransport>();
            Qodalis.Cli.Abstractions.Events.CliEventGroup Group(string name) =>
                new(name, "app:*", 3, "test", (_, _) => Task.CompletedTask);
            Qodalis.Cli.Abstractions.Events.CliEvent Event(string type) => new() { Type = type, Source = "test", Data = new Dictionary<string, object?>() };

            await transport.AddGroupAsync(Group("test.reg"));
            await transport.PublishAsync([Event("app:one")]);
            var read = transport.GroupRowStats();
            Assert.True(read.Entries > 0);
            Assert.True(read.Hits + read.Misses > 0);
            // what the Cache tab shows is those numbers
            row = Registered(h.Host.Services)["events-database.groups"];
            Assert.Equal((read.Entries, read.Hits + read.Misses), ((int)row.Entries, row.Hits + row.Misses));

            // A group added drops the rows for the next write: the rows held are still counted until it reads them again, and that read sees the new group
            await transport.AddGroupAsync(Group("test.reg2"));
            Assert.Equal(read.Entries, transport.GroupRowStats().Entries);
            await transport.PublishAsync([Event("app:two")]);
            var again = transport.GroupRowStats();
            Assert.Equal(read.Entries + 1, again.Entries);
            Assert.Equal(read.Misses + 1, again.Misses);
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

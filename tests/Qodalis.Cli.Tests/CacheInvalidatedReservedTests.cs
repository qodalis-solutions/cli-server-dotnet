using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Plugin.Messaging;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>
/// <c>cache:invalidated</c> is reserved, as on Node: nobody forges it by hand, by the events command, the HTTP route or a flow. Only the sources
/// the cache and the Redis cache plugin publish with are trusted for it.
/// </summary>
public sealed class CacheInvalidatedReservedTests
{
    private static CliEventCatalog Catalog()
    {
        var catalog = new CliEventCatalog();
        var builder = new CliEventCatalogBuilder();
        CliCoreEvents.Declare(builder);
        catalog.Add(CliCoreEvents.Source, builder.Entries);
        return catalog;
    }

    /// <summary>The types the server and its plugins publish for themselves (Node's list of the same test).</summary>
    private static readonly string[] Reserved = ["cache:invalidated", "config:changed", "flows:actions-changed", "messaging:providers-changed", "server:heartbeat", "log:remote", "events:group-changed"];

    private static CliEventCatalog FullCatalog()
    {
        var catalog = Catalog();
        foreach (var (source, declare) in new (string, Action<CliEventCatalogBuilder>)[] { (FlowsEvents.Source, FlowsEvents.Declare), (MessagingEvents.Source, MessagingEvents.Declare) })
        {
            var builder = new CliEventCatalogBuilder();
            declare(builder);
            catalog.Add(source, builder.Entries);
        }
        return catalog;
    }

    [Fact]
    public void EveryReservedTypeIsDeclaredAndNotPublishable()
    {
        var catalog = FullCatalog();
        foreach (var type in Reserved)
        {
            var declared = catalog.Find(type);
            Assert.NotNull(declared);
            Assert.False(declared!.Publishable, type);
        }
    }

    [Fact]
    public async Task OnlyTheSourcesOfTheCacheAndTheRedisCachePublishIt()
    {
        var catalog = Catalog();
        var bus = new CliEventBus(null, null, new CliEventBusOptions { Catalog = () => catalog });
        var seen = new EventRecorder(bus, "cache:invalidated");
        var data = new Dictionary<string, object?> { ["origin"] = "x", ["all"] = true };
        await bus.ForSource("evil")!.PublishAsync("cache:invalidated", data);
        await bus.ForSource("flows")!.PublishAsync("cache:invalidated", data);
        Assert.Empty(seen.Events);
        await bus.PublishAsync("cache:invalidated", data); // the host's own bus
        await bus.ForSource("cache")!.PublishAsync("cache:invalidated", data);
        await bus.ForSource("cache-redis")!.PublishAsync("cache:invalidated", data);
        await bus.SystemView("cache").PublishAsync("cache:invalidated", data, null, new CliEventPublishOptions(Source: "cache-redis"));
        Assert.Equal(["core", "cache", "cache-redis", "cache-redis"], seen.Events.Select(e => e.Source));
    }

    [Fact]
    public async Task TheHttpRouteAndTheCommandRefuseEach_AndNothingIsPublished()
    {
        await using var host = await ConfigTestHost.StartAsync(cli => cli.AddEventsOnce(FlowsEvents.Source, FlowsEvents.Declare).AddEventsOnce(MessagingEvents.Source, MessagingEvents.Declare));
        using var recorder = new EventRecorder(host.Service<ICliEventBus>());
        foreach (var type in Reserved)
        {
            foreach (object body in new object[] { new { type }, new { type, data = new { origin = "x", all = true, name = "x", id = "x" } } })
            {
                var response = await host.Client.PostAsJsonAsync("/api/v1/qcli/events/publish", body);
                Assert.Equal(403, (int)response.StatusCode);
                Assert.Equal("reserved_event_type", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
            }
            var command = await host.Client.PostAsJsonAsync("/api/v1/qcli/execute", new { command = "events", chainCommands = new[] { "publish" }, rawCommand = $"events publish {type}", positionals = new[] { type }, value = type });
            var result = JsonNode.Parse(await command.Content.ReadAsStringAsync())!;
            Assert.Equal(1, (int)result["exitCode"]!);
            Assert.Contains("reserved", result.ToJsonString());
        }
        Assert.Empty(recorder.Events.Where(e => Reserved.Contains(e.Type)));
        // a custom type still publishes: the refusal is not a blanket one
        Assert.Equal(201, (int)(await host.Client.PostAsJsonAsync("/api/v1/qcli/events/publish", new { type = "app:note", data = new { } })).StatusCode);
    }

    [Fact]
    public async Task AFlowsPublishEventStepFailsForEach_AndNothingIsPublished()
    {
        var catalog = FullCatalog();
        var bus = new CliEventBus(null, null, new CliEventBusOptions { Catalog = () => catalog });
        var seen = new EventRecorder(bus);
        var step = FlowActionSteps.PublishEvent(bus, catalog);
        foreach (var type in Reserved)
        {
            var error = await FlowsStepsHelpers.Fails(step(FlowsStepsHelpers.Ctx(FlowsStepsHelpers.J("{\"event\":\"" + type + "\",\"data\":{\"name\":\"x\"}}")), default));
            Assert.Equal("config_error", error.Code);
            Assert.Contains("reserved", error.Message);
        }
        Assert.Empty(seen.Events);
    }
}

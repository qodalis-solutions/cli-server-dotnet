using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>cache:invalidated</c> is reserved, as on Node: nobody forges it by hand, by the events command, the HTTP route or a flow. Only the sources
/// the cache and the Redis cache plugin publish with are trusted for it.
/// </summary>
public sealed class CacheInvalidatedReservedTests
{
    private static QdEventCatalog Catalog()
    {
        var catalog = new QdEventCatalog();
        var builder = new QdEventCatalogBuilder();
        QdCoreEvents.Declare(builder);
        catalog.Add(QdCoreEvents.Source, builder.Entries);
        return catalog;
    }

    /// <summary>The types the server and its plugins publish for themselves (Node's list of the same test).</summary>
    private static readonly string[] Reserved = ["cache:invalidated", "config:changed", "flows:actions-changed", "messaging:providers-changed", "server:heartbeat", "log:remote", "events:group-changed"];

    private static QdEventCatalog FullCatalog()
    {
        var catalog = Catalog();
        foreach (var (source, declare) in new (string, Action<QdEventCatalogBuilder>)[] { (FlowsEvents.Source, FlowsEvents.Declare), (MessagingEvents.Source, MessagingEvents.Declare) })
        {
            var builder = new QdEventCatalogBuilder();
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
        var bus = new QdEventBus(null, null, new QdEventBusOptions { Catalog = () => catalog });
        var seen = new EventRecorder(bus, "cache:invalidated");
        var data = new Dictionary<string, object?> { ["origin"] = "x", ["all"] = true };
        await bus.ForSource("evil")!.PublishAsync("cache:invalidated", data);
        await bus.ForSource("flows")!.PublishAsync("cache:invalidated", data);
        Assert.Empty(seen.Events);
        await bus.PublishAsync("cache:invalidated", data); // the host's own bus
        await bus.ForSource("cache")!.PublishAsync("cache:invalidated", data);
        await bus.ForSource("cache-redis")!.PublishAsync("cache:invalidated", data);
        await bus.SystemView("cache").PublishAsync("cache:invalidated", data, null, new QdEventPublishOptions(Source: "cache-redis"));
        Assert.Equal(["core", "cache", "cache-redis", "cache-redis"], seen.Events.Select(e => e.Source));
    }

    [Fact]
    public async Task TheHttpRouteAndTheCommandRefuseEach_AndNothingIsPublished()
    {
        await using var host = await ConfigTestHost.StartAsync(qd => qd.AddEventsOnce(FlowsEvents.Source, FlowsEvents.Declare).AddEventsOnce(MessagingEvents.Source, MessagingEvents.Declare));
        using var recorder = new EventRecorder(host.Service<IQdEventBus>());
        foreach (var type in Reserved)
        {
            foreach (object body in new object[] { new { type }, new { type, data = new { origin = "x", all = true, name = "x", id = "x" } } })
            {
                var response = await host.Client.PostAsJsonAsync("/api/v1/qd/events/publish", body);
                Assert.Equal(403, (int)response.StatusCode);
                Assert.Equal("reserved_event_type", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
            }
            var command = await host.Client.PostAsJsonAsync("/api/v1/qd/execute", new { command = "events", chainCommands = new[] { "publish" }, rawCommand = $"events publish {type}", positionals = new[] { type }, value = type });
            var result = JsonNode.Parse(await command.Content.ReadAsStringAsync())!;
            Assert.Equal(1, (int)result["exitCode"]!);
            Assert.Contains("reserved", result.ToJsonString());
        }
        Assert.Empty(recorder.Events.Where(e => Reserved.Contains(e.Type)));
        // a custom type still publishes: the refusal is not a blanket one
        Assert.Equal(201, (int)(await host.Client.PostAsJsonAsync("/api/v1/qd/events/publish", new { type = "app:note", data = new { } })).StatusCode);
    }

    [Fact]
    public async Task AFlowsPublishEventStepFailsForEach_AndNothingIsPublished()
    {
        var catalog = FullCatalog();
        var bus = new QdEventBus(null, null, new QdEventBusOptions { Catalog = () => catalog });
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

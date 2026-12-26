using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Plugin.Flows;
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

    [Fact]
    public void TheDeclarationIsNotPublishable()
    {
        Assert.False(Catalog().Find("cache:invalidated")!.Publishable);
    }

    [Fact]
    public void TheCoreInternalAndServerTypesAreAllReserved_AsOnNode()
    {
        var catalog = Catalog();
        foreach (var type in new[] { "config:changed", "events:types-changed", "server:heartbeat", "log:remote", "events:group-changed", "cache:invalidated", "server:restart-required", "server:restarting" })
            Assert.False(catalog.Find(type)!.Publishable, type);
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
    public async Task TheHttpRouteAndTheCommandRefuseIt()
    {
        await using var host = await ConfigTestHost.StartAsync();
        using var recorder = new EventRecorder(host.Service<ICliEventBus>(), "cache:invalidated");
        var response = await host.Client.PostAsJsonAsync("/api/v1/qcli/events/publish", new { type = "cache:invalidated", data = new { origin = "x", all = true } });
        Assert.Equal(403, (int)response.StatusCode);
        Assert.Equal("reserved_event_type", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
        var command = await host.Client.PostAsJsonAsync("/api/v1/qcli/execute", new { command = "events", chainCommands = new[] { "publish" }, rawCommand = "events publish cache:invalidated", positionals = new[] { "cache:invalidated" }, value = "cache:invalidated" });
        var body = JsonNode.Parse(await command.Content.ReadAsStringAsync())!;
        Assert.Equal(1, (int)body["exitCode"]!);
        Assert.Contains("reserved", body.ToJsonString());
        Assert.Empty(recorder.Events);
    }

    [Fact]
    public async Task AFlowsPublishEventStepCannotPublishIt()
    {
        var catalog = Catalog();
        var bus = new CliEventBus(null, null, new CliEventBusOptions { Catalog = () => catalog });
        var seen = new EventRecorder(bus, "cache:invalidated");
        var step = FlowActionSteps.PublishEvent(bus, catalog);
        var error = await FlowsStepsHelpers.Fails(step(FlowsStepsHelpers.Ctx(FlowsStepsHelpers.J("""{"event":"cache:invalidated","data":{"origin":"x","all":true}}""")), default));
        Assert.Equal("config_error", error.Code);
        Assert.Empty(seen.Events);
    }
}

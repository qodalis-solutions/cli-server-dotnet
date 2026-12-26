using System.Text.Json;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Tests;

/// <summary>The event envelope (id, source, correlation, causation, hops) and its absence from the flat WebSocket message.</summary>
public sealed partial class EventEnvelopeTests
{
    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$")]
    private static partial Regex UuidV4();

    private static (CliEventBus Bus, List<CliEvent> Events) Recorded()
    {
        var bus = new CliEventBus();
        var events = new List<CliEvent>();
        bus.Subscribe("*", (e, _) =>
        {
            events.Add(e);
            return Task.CompletedTask;
        });
        return (bus, events);
    }

    [Fact]
    public async Task Publish_GivesEveryEventAUuidIdSourceCoreAndHopsZero()
    {
        var (bus, events) = Recorded();
        await bus.PublishAsync("a:one");
        await bus.PublishAsync("a:two", new { x = 1 }, CliEventAudience.WithPermission("p:read"));
        Assert.Equal(2, events.Count);
        foreach (var e in events)
        {
            Assert.Matches(UuidV4(), e.Id);
            Assert.Equal("core", e.Source);
            Assert.Equal(0, e.Hops);
            Assert.Null(e.CorrelationId);
            Assert.Null(e.CausationId);
        }
        Assert.NotEqual(events[0].Id, events[1].Id);
    }

    [Fact]
    public async Task Options_SetIdSourceCorrelationIdCausationIdAndHops()
    {
        var (bus, events) = Recorded();
        await bus.PublishAsync("a:one", new { x = 1 }, null, new CliEventPublishOptions("evt-1", "flows", "run-9", "evt-0", 3));
        var e = events.Single();
        Assert.Equal(("evt-1", "flows", "run-9", "evt-0", 3), (e.Id, e.Source, e.CorrelationId, e.CausationId, e.Hops));
        Assert.Equal(1L, e.Data["x"]);
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(0)]
    public async Task Options_IgnoreAHopsThatIsNotAWholeNumberOfOneOrMore(int hops)
    {
        var (bus, events) = Recorded();
        await bus.PublishAsync("a:one", new { }, null, new CliEventPublishOptions(Hops: hops));
        Assert.Equal(0, events.Single().Hops);
    }

    [Fact]
    public async Task TheOldOverload_StillPublishesAndTheFiveArgumentCallBindsToOptions()
    {
        var (bus, events) = Recorded();
        ICliEventBus asInterface = bus;
        await asInterface.PublishAsync("a:one", null, null, CancellationToken.None);
        await asInterface.PublishAsync("a:two", null, null, null, CancellationToken.None);
        Assert.Equal(["a:one", "a:two"], events.Select(e => e.Type));
    }

    [Fact]
    public async Task TheWebSocketMessage_HasNoEnvelopeFields()
    {
        var (bus, events) = Recorded();
        await bus.PublishAsync("job:started", new { id = "payload-id", source = "payload-source", hops = "x" }, null,
            new CliEventPublishOptions("evt-1", "flows", "c", "d", 2));
        using var message = JsonDocument.Parse(CliEventBus.Serialize(events.Single()));
        var root = message.RootElement;
        Assert.Equal(["hops", "id", "source", "timestamp", "type"], root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("payload-id", root.GetProperty("id").GetString());
        Assert.Equal("payload-source", root.GetProperty("source").GetString());
        Assert.Equal("x", root.GetProperty("hops").GetString());
        Assert.Equal("job:started", root.GetProperty("type").GetString());
        Assert.False(root.TryGetProperty("correlationId", out _));
        Assert.False(root.TryGetProperty("causationId", out _));
    }

    [Fact]
    public async Task ForSource_StampsTheSourceOnEventsPublishedWithoutOne()
    {
        var (bus, events) = Recorded();
        var plugin = bus.ForSource("@x/probe");
        await plugin.PublishAsync("probe:done", new { n = 1 });
        var e = events.Single();
        Assert.Equal(("probe:done", "@x/probe"), (e.Type, e.Source));
        Assert.Equal(1L, e.Data["n"]);
    }

    [Fact]
    public async Task ForSource_TheViewsSourceWins_OverAnExplicitOne()
    {
        var (bus, events) = Recorded();
        await bus.ForSource("@x/probe").PublishAsync("probe:done", new { }, null, new CliEventPublishOptions(Source: "other", Hops: 2));
        Assert.Equal(("@x/probe", 2), (events.Single().Source, events.Single().Hops));
    }

    [Fact]
    public async Task ForSource_TheHostsBusPublishesAsCore()
    {
        var (bus, events) = Recorded();
        _ = bus.ForSource("p");
        await bus.PublishAsync("host:done");
        Assert.Equal("core", events.Single().Source);
    }

    [Fact]
    public async Task ForSource_SubscribingThroughTheWrappedBusWorksAndUnsubscribes()
    {
        await using var bus = new CliEventBus();
        var wrapped = bus.ForSource("p");
        var seen = new List<(string, string)>();
        var subscription = wrapped.Subscribe("a:*", (e, _) =>
        {
            seen.Add((e.Type, e.Source));
            return Task.CompletedTask;
        });
        await bus.PublishAsync("a:one");
        await wrapped.PublishAsync("a:two");
        subscription.Dispose();
        await wrapped.PublishAsync("a:three");
        Assert.Equal([("a:one", "core"), ("a:two", "p")], seen);
    }

    [Fact]
    public void ForSource_ANullBusOrAnEmptySourceIsReturnedAsIs()
    {
        var bus = new CliEventBus();
        Assert.Same(bus, bus.ForSource(""));
        Assert.Null(((ICliEventBus?)null).ForSource("p"));
    }
}

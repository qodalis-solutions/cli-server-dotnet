using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The bus over its transport (contract 3A and 4): ownership, chains, local events, held events, history, groups, retries and dead letters.</summary>
public class EventBusTransportTests
{
    private static CliEventBus Bus(FakeTimeProvider? time = null, Action<CliEventCatalogBuilder>? declare = null, string source = "plug")
    {
        var catalog = new CliEventCatalog();
        var builder = new CliEventCatalogBuilder();
        declare?.Invoke(builder);
        catalog.Add(source, builder.Entries);
        return new CliEventBus(null, time, new CliEventBusOptions { Catalog = () => catalog, Trusted = new Dictionary<string, IReadOnlyCollection<string>> { ["friend"] = ["plug:owned"] } });
    }

    private static void Owned(CliEventCatalogBuilder e) => e
        .Add("plug:owned", "owned", "Test", audience: CliEventAudienceSpec.Authenticated, schema: CliEventPolicy.Fields("n"))
        .Add("plug:open", "open", "Test", audience: CliEventAudienceSpec.Authenticated, publishable: true)
        .Add("plug:here", "here", "Test", audience: CliEventAudienceSpec.Authenticated, local: true);

    [Fact]
    public async Task ADeclaredType_BelongsToItsSource_OtherSourcesAreRefused_PublishableAndTrustedOnesPass()
    {
        var bus = Bus(declare: Owned);
        var seen = new List<CliEvent>();
        bus.Subscribe("*", (e, _) => { seen.Add(e); return Task.CompletedTask; });

        await bus.ForSource("plug")!.PublishAsync("plug:owned");
        await bus.ForSource("evil")!.PublishAsync("plug:owned");
        await bus.ForSource("evil")!.PublishAsync("plug:open");
        await bus.ForSource("friend")!.PublishAsync("plug:owned");
        await bus.PublishAsync("plug:owned"); // the host's own bus is source core

        Assert.Equal([("plug:owned", "plug"), ("plug:open", "evil"), ("plug:owned", "friend"), ("plug:owned", "core")], seen.Select(e => (e.Type, e.Source)));
    }

    [Fact]
    public async Task AViewAlwaysStampsItsOwnSource_ItsOptionsCannotClaimAnother()
    {
        var bus = Bus(declare: Owned);
        var seen = new List<CliEvent>();
        bus.Subscribe("*", (e, _) => { seen.Add(e); return Task.CompletedTask; });
        await bus.ForSource("evil")!.PublishAsync("plug:owned", null, null, new CliEventPublishOptions(Source: "plug"));
        Assert.Empty(seen);
    }

    [Fact]
    public async Task AnEventPublishedByAHandler_IsCausedByThatEvent_AndAChainOver16HopsIsDropped()
    {
        var bus = Bus();
        var seen = new List<CliEvent>();
        bus.Subscribe("*", (e, _) => { seen.Add(e); return Task.CompletedTask; });
        bus.Subscribe("loop:*", async (e, _) => await bus.PublishAsync("loop:next"));

        await bus.PublishAsync("loop:start");

        var first = seen[0];
        Assert.Equal((null, null, 0), (first.CausationId, first.CorrelationId, first.Hops));
        Assert.Equal((first.Id, first.Id, 1), (seen[1].CausationId, seen[1].CorrelationId, seen[1].Hops));
        Assert.Equal(seen[1].Id, seen[2].CausationId);
        Assert.Equal(first.Id, seen[2].CorrelationId);
        Assert.Equal(CliEventPolicy.MaxHops + 1, seen.Count); // hops 0 to 16; hop 17 is dropped
    }

    [Fact]
    public async Task ALocalEvent_ReachesBroadcastSubscribersOnly_NeverAGroupOrTheTransport()
    {
        var bus = Bus(declare: Owned);
        var group = new List<string>();
        var broadcast = new List<string>();
        bus.Subscribe("*", (e, _) => { broadcast.Add(e.Type); return Task.CompletedTask; });
        bus.Subscribe("*", (e, _) => { group.Add(e.Type); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.all" });

        await bus.ForSource("plug")!.PublishAsync("plug:here");
        await bus.ForSource("plug")!.PublishAsync("plug:owned");
        await bus.IdleAsync();

        Assert.Equal(["plug:here", "plug:owned"], broadcast);
        Assert.Equal(["plug:owned"], group);
        Assert.Equal(["plug:owned"], bus.History().Select(e => e.Type)); // history holds non-local events only
    }

    [Fact]
    public async Task EventsPublishedBeforeTheTransportStarts_AreHeldAndSentInOrder()
    {
        var transport = new RecordingTransport();
        await using var bus = new CliEventBus(null, null, new CliEventBusOptions { Transport = transport });
        await bus.PublishAsync("a:1");
        await bus.PublishAsync("a:2");
        Assert.Empty(transport.Published);

        await bus.StartAsync();

        Assert.Equal(["a:1", "a:2"], transport.Published.Select(e => e.Type));
        await bus.PublishAsync("a:3");
        Assert.Equal(3, transport.Published.Count);
    }

    [Fact]
    public async Task APublishNeverFails_WhenTheTransportRefuses()
    {
        var transport = new RecordingTransport { Fail = true };
        await using var bus = new CliEventBus(null, null, new CliEventBusOptions { Transport = transport });
        await bus.StartAsync();
        await bus.PublishAsync("a:1");
        Assert.Single(bus.History());
    }

    [Fact]
    public async Task TheHistory_KeepsTheLast1000()
    {
        var bus = Bus();
        for (var i = 0; i < CliEventBus.HistorySize + 5; i++) await bus.PublishAsync("n:e", new { i });
        var history = bus.History();
        Assert.Equal(CliEventBus.HistorySize, history.Count);
        Assert.Equal(5L, history[0].Data["i"]);
    }

    [Fact]
    public async Task AGroup_GetsTheFirstDeliveryInsideThePublish_WithoutAwaitingIt()
    {
        var bus = Bus();
        var gate = new TaskCompletionSource();
        var done = false;
        bus.Subscribe("*", async (e, _) => { await gate.Task; done = true; }, new CliEventSubscribeOptions { Group = "t.slow" });

        await bus.PublishAsync("a:1"); // returns although the handler waits

        Assert.False(done);
        var idle = bus.IdleAsync();
        Assert.False(idle.IsCompleted);
        gate.SetResult();
        await idle;
        Assert.True(done);
    }

    [Fact]
    public async Task ASynchronousGroupHandler_IsDoneWhenThePublishReturns()
    {
        var bus = Bus();
        var count = 0;
        bus.Subscribe("*", (e, _) => { count++; return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.sync" });
        await bus.PublishAsync("a:1");
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task AFailingGroupHandler_IsRetriedWithTheDelays_ThenIsADeadLetter_ThatCanBeReplayed()
    {
        var time = new FakeTimeProvider();
        var bus = Bus(time);
        var attempts = 0;
        var failing = true;
        bus.Subscribe("*", (e, _) => { attempts++; return failing ? throw new InvalidOperationException("boom") : Task.CompletedTask; },
            new CliEventSubscribeOptions { Group = "t.retry", MaxAttempts = 3 });

        await bus.PublishAsync("a:1");
        Assert.Equal(1, attempts);
        time.Advance(TimeSpan.FromSeconds(5));
        await bus.IdleAsync();
        Assert.Equal(2, attempts);
        time.Advance(TimeSpan.FromSeconds(30));
        await bus.IdleAsync();
        Assert.Equal(3, attempts);

        var dead = await bus.DeadLettersAsync("t.retry", 1, 10);
        Assert.Equal(1, dead.Total);
        Assert.Equal((3, "boom"), (dead.Items[0].Attempts, dead.Items[0].Error));

        failing = false;
        Assert.Equal(1, await bus.ReplayAsync("t.retry"));
        await bus.IdleAsync();
        Assert.Equal(4, attempts);
        Assert.Equal(0, (await bus.DeadLettersAsync("t.retry", 1, 10)).Total);
    }

    [Fact]
    public async Task DiscardRemovesDeadLetters()
    {
        var bus = Bus();
        bus.Subscribe("*", (e, _) => throw new InvalidOperationException("no"), new CliEventSubscribeOptions { Group = "t.failing", MaxAttempts = 1 });
        await bus.PublishAsync("a:1");
        Assert.Equal(1, (await bus.DeadLettersAsync("t.failing", 1, 10)).Total);
        Assert.Equal(1, await bus.DiscardAsync("t.failing"));
        Assert.Equal(0, (await bus.DeadLettersAsync("t.failing", 1, 10)).Total);
    }

    [Fact]
    public void AGroup_HasAValidName_OneSubscriptionPerProcess_AndBoundedAttempts()
    {
        var bus = Bus();
        Func<CliEvent, CancellationToken, Task> noop = (_, _) => Task.CompletedTask;
        Assert.Throws<ArgumentException>(() => bus.Subscribe("*", noop, new CliEventSubscribeOptions { Group = "Bad Name" }));
        Assert.Throws<ArgumentException>(() => bus.Subscribe("*", noop, new CliEventSubscribeOptions { Group = "single" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => bus.Subscribe("*", noop, new CliEventSubscribeOptions { Group = "a.b", MaxAttempts = 11 }));
        bus.Subscribe("*", noop, new CliEventSubscribeOptions { Group = "a.b" });
        Assert.Throws<InvalidOperationException>(() => bus.Subscribe("*", noop, new CliEventSubscribeOptions { Group = "a.b" }));
    }

    private sealed class RecordingTransport : ICliEventTransport
    {
        public List<CliEvent> Published { get; } = [];
        public bool Fail { get; set; }
        public string Name => "recording";
        public bool Durable => false;
        public Task StartAsync(ICliEventTransportHost host, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishAsync(IReadOnlyList<CliEvent> events, CancellationToken ct = default)
        {
            if (Fail) throw new InvalidOperationException("down");
            Published.AddRange(events);
            return Task.CompletedTask;
        }
        public Task AddGroupAsync(CliEventGroup group, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveGroupAsync(string name, CancellationToken ct = default) => Task.CompletedTask;
        public Task<CliEventTransportStats> StatsAsync(CancellationToken ct = default) => Task.FromResult(new CliEventTransportStats { Name = Name, Durable = false, Instances = 1, Groups = [] });
        public Task<(IReadOnlyList<CliEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default) => Task.FromResult(((IReadOnlyList<CliEventDeadLetter>)[], 0));
        public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => Task.FromResult(0);
    }
}

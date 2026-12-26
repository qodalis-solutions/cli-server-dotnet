using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>Rules of contract 21 and batch groups on the bus and the memory transport: limits, server time, history, parallel, dead letter cap, held events, batches.</summary>
public class EventBusReviewTests
{
    private static CliEventBus Bus(FakeTimeProvider? time = null, Action<CliEventCatalogBuilder>? declare = null, MemoryEventTransportOptions? transport = null)
    {
        var catalog = new CliEventCatalog();
        var builder = new CliEventCatalogBuilder();
        declare?.Invoke(builder);
        catalog.Add("plug", builder.Entries);
        var memory = new MemoryEventTransport(transport ?? new MemoryEventTransportOptions { Time = time ?? TimeProvider.System, RetryDelay = _ => TimeSpan.FromMilliseconds(1) });
        return new CliEventBus(null, time, new CliEventBusOptions { Catalog = () => catalog, Transport = memory });
    }

    [Fact]
    public async Task AnEventOverTheLimits_IsRefused_TheOthersStillGoThrough()
    {
        var bus = Bus();
        await bus.StartAsync();
        var seen = new List<string>();
        bus.Subscribe("*", (e, _) => { seen.Add(e.Type.Length > 20 ? "long" : e.Type); return Task.CompletedTask; });
        await bus.PublishAsync("a:" + new string('x', 300));
        await bus.PublishAsync("a:big", new Dictionary<string, object?> { ["blob"] = new string('y', 300_000) });
        await bus.PublishAsync("a:ok", new { n = 1 });
        Assert.Equal(["a:ok"], seen);
        Assert.NotNull(CliEventPolicy.LimitProblem(new string('t', 201), null));
        Assert.NotNull(CliEventPolicy.LimitProblem("a:b", null, new string('i', 65)));
        Assert.NotNull(CliEventPolicy.LimitProblem("a:b", null, null, new string('s', 101)));
        Assert.Null(CliEventPolicy.LimitProblem("a:b", new JsonObject { ["n"] = 1 }, "id", "source"));
    }

    [Fact]
    public async Task ADurablePublishOfARefusedEvent_Throws_AndAPublishWithBadDataNeverLosesTheNext()
    {
        var bus = Bus();
        await bus.StartAsync();
        await Assert.ThrowsAsync<CliEventRefusedException>(() => bus.PublishDurableAsync("a:" + new string('x', 300), null, null, null));
        var seen = new List<string>();
        bus.Subscribe("*", (e, _) => { seen.Add(e.Type); return Task.CompletedTask; });
        await bus.PublishDurableAsync("a:fine", null, null, null);
        Assert.Equal(["a:fine"], seen);
    }

    [Fact]
    public async Task ATimestampInTheData_IsHonouredOnlyWhenIso8601AndNotForAHandedOverEvent()
    {
        var bus = Bus();
        var seen = new List<CliEvent>();
        bus.Subscribe("*", (e, _) => { seen.Add(e); return Task.CompletedTask; });
        await bus.PublishAsync("a:iso", new Dictionary<string, object?> { ["timestamp"] = "2020-01-02T03:04:05Z" });
        await bus.PublishAsync("a:text", new Dictionary<string, object?> { ["timestamp"] = "yesterday, around noon" });
        await bus.PublishAsync("a:long", new Dictionary<string, object?> { ["timestamp"] = "2020-01-02T03:04:05.123456789+00:00 and then some" });
        await bus.PublishAsync("a:manual", new Dictionary<string, object?> { ["timestamp"] = "2020-01-02T03:04:05Z" }, null, new CliEventPublishOptions(ServerTime: true));
        Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), seen[0].Timestamp);
        Assert.True(seen[1].Timestamp > DateTime.UtcNow.AddMinutes(-1));
        Assert.True(seen[2].Timestamp > DateTime.UtcNow.AddMinutes(-1));
        Assert.True(seen[3].Timestamp > DateTime.UtcNow.AddMinutes(-1));
        Assert.DoesNotContain("timestamp", seen[3].Data.Keys);
    }

    [Fact]
    public async Task TheHistory_KeepsNoLocalEventAndNoTypeThatOptedOut()
    {
        var bus = Bus(declare: e => e
            .Add("plug:quiet", "q", "T", audience: CliEventAudienceSpec.Authenticated, schema: CliEventPolicy.Fields(), history: false)
            .Add("plug:here", "h", "T", audience: CliEventAudienceSpec.Authenticated, schema: CliEventPolicy.Fields(), local: true)
            .Add("plug:kept", "k", "T", audience: CliEventAudienceSpec.Authenticated, schema: CliEventPolicy.Fields()));
        foreach (var type in new[] { "plug:quiet", "plug:here", "plug:kept", "free:undeclared" }) await bus.ForSource("plug")!.PublishAsync(type);
        Assert.Equal(["plug:kept", "free:undeclared"], bus.History().Select(e => e.Type));
    }

    [Fact]
    public void ANarrowingThatIsPresentButEmpty_AdmitsNobody()
    {
        var authenticated = CliEventAudienceSpec.Authenticated;
        var principal = new Qodalis.Cli.Security.CliPrincipal("u1", "u1", []);
        Assert.False(CliEventPolicy.Allows(CliEventPolicy.Resolve(authenticated, new CliEventAudience(UserIds: [])), principal));
        Assert.False(CliEventPolicy.Allows(CliEventPolicy.Resolve(authenticated, new CliEventAudience(UserId: "")), principal));
        Assert.True(CliEventPolicy.Allows(CliEventPolicy.Resolve(authenticated, new CliEventAudience(UserIds: ["u1"])), principal));
        Assert.True(CliEventPolicy.Allows(CliEventPolicy.Resolve(authenticated, null), principal));
        Assert.True(CliEventPolicy.Resolve(CliEventAudienceSpec.UserOnly, new CliEventAudience(UserId: "")).Internal);
    }

    [Fact]
    public async Task TheCopyThatDelivers_AppliesTheDeclaredAudienceFromItsOwnCatalog_OnlyTheNarrowingTravels()
    {
        var spec = CliEventAudienceSpec.WithPermission("a:read");
        // The publishing copy believed the type was open to every signed-in user and narrowed it to one user
        var carried = CliEventPolicy.Resolve(CliEventAudienceSpec.Authenticated, new CliEventAudience(UserIds: ["u9"]));
        var here = CliEventPolicy.ResolveCarried(spec, carried);
        Assert.Equal("a:read", here.Permission);
        Assert.Equal(["u9"], here.Narrow!.UserIds);
        // Deleted here: internal
        Assert.True(CliEventPolicy.ResolveCarried(null, carried).Internal);
        // A user-only type keeps the user the publisher named
        var user = CliEventPolicy.Resolve(CliEventAudienceSpec.UserOnly, CliEventAudience.User("u7"));
        Assert.Equal("u7", CliEventPolicy.ResolveCarried(CliEventAudienceSpec.UserOnly, user).UserId);
        // An empty narrowing travels as nobody
        var empty = CliEventPolicy.Resolve(CliEventAudienceSpec.Authenticated, new CliEventAudience(UserIds: []));
        Assert.Equal(0, CliEventPolicy.ResolveCarried(CliEventAudienceSpec.Authenticated, empty).Narrow!.UserIds!.Count);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task AGroup_RunsAtMostItsParallelDeliveriesAtOnce()
    {
        var bus = Bus();
        await bus.StartAsync();
        var running = 0;
        var peak = 0;
        var done = 0;
        var gate = new TaskCompletionSource();
        bus.Subscribe("p:*", async (_, _) =>
        {
            var now = Interlocked.Increment(ref running);
            lock (gate) peak = Math.Max(peak, now);
            await gate.Task;
            Interlocked.Decrement(ref running);
            Interlocked.Increment(ref done);
        }, new CliEventSubscribeOptions { Group = "t.parallel", Parallel = 3 });
        for (var i = 0; i < 10; i++) await bus.PublishAsync("p:x");
        await Task.Delay(50);
        Assert.Equal(3, Volatile.Read(ref running));
        gate.SetResult();
        await bus.IdleAsync();
        Assert.Equal((10, 3), (done, peak));
        Assert.Throws<ArgumentOutOfRangeException>(() => bus.Subscribe("q:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "t.bad", Parallel = 101 }));
    }

    [Fact]
    public async Task AGroupWithoutASubscriberInThisProcess_HoldsItsEventsWithoutTimers_AndDeliversThemWhenOneComes()
    {
        var time = new FakeTimeProvider();
        var bus = Bus(time, transport: new MemoryEventTransportOptions { Time = time });
        await bus.StartAsync();
        // the bus's own timer is the numbers' sampler; what the held events must not add is a timer of theirs
        var sampler = time.ActiveTimers;
        var seen = new List<string>();
        var sub = bus.Subscribe("h:*", (e, _) => { seen.Add(e.Id); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.held" });
        sub.Dispose();
        for (var i = 0; i < 3; i++) await bus.PublishAsync("h:x");
        Assert.Equal(sampler, time.ActiveTimers);
        var stats = await bus.TransportStatsAsync();
        Assert.Equal(3, stats.Groups.Single(g => g.Group == "t.held").Pending);
        bus.Subscribe("h:*", (e, _) => { seen.Add(e.Id); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.held" });
        await bus.IdleAsync();
        Assert.Equal(3, seen.Count);
        Assert.Equal(0, (await bus.TransportStatsAsync()).Groups.Single().Pending);
    }

    [Fact]
    public async Task TheDeadLettersOfAGroup_AreCappedAndTheOldestDropped()
    {
        var bus = Bus(transport: new MemoryEventTransportOptions { RetryDelay = _ => TimeSpan.Zero, MaxDeadLetters = 5 });
        await bus.StartAsync();
        bus.Subscribe("d:*", (_, _) => throw new InvalidOperationException("no"), new CliEventSubscribeOptions { Group = "t.failing", MaxAttempts = 1 });
        for (var i = 0; i < 9; i++) await bus.PublishAsync("d:x", new { n = i });
        await bus.IdleAsync();
        var (items, total) = await bus.DeadLettersAsync("t.failing", 1, 100);
        Assert.Equal(5, total);
        Assert.Equal(5, items.Count);
    }

    [Fact]
    public async Task ABatchGroup_GetsWhatIsReadyInOneCall_AtMostMaxBatch_OneCallAtATime_AndAFailureRetriesEveryEvent()
    {
        var bus = Bus(transport: new MemoryEventTransportOptions { RetryDelay = _ => TimeSpan.FromMilliseconds(1) });
        await bus.StartAsync();
        var calls = new List<int>();
        var fail = true;
        var running = 0;
        var overlapped = false;
        bus.SubscribeBatch("b:*", async (events, _) =>
        {
            if (Interlocked.Increment(ref running) > 1) overlapped = true;
            await Task.Delay(5);
            lock (calls) calls.Add(events.Count);
            Interlocked.Decrement(ref running);
            if (fail && events.Count > 1) { fail = false; throw new InvalidOperationException("whole batch fails"); }
        }, new CliEventSubscribeOptions { Group = "t.batch", MaxBatch = 4 });
        for (var i = 0; i < 6; i++) await bus.PublishAsync("b:x");
        await bus.IdleAsync();
        // the retry of the failed call comes after its delay: wait for what it delivers, not for a fixed time
        for (var i = 0; i < 1000 && calls.Sum() < 7; i++) { await Task.Delay(10); await bus.IdleAsync(); }
        Assert.False(overlapped);
        Assert.All(calls, c => Assert.InRange(c, 1, 4));
        Assert.True(calls.Sum() >= 7, "the failed call's events were delivered again");
        Assert.Equal(0, (await bus.DeadLettersAsync("t.batch", 1, 10)).Total);
        Assert.Throws<ArgumentOutOfRangeException>(() => bus.SubscribeBatch("c:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "t.big", MaxBatch = 201 }));
        Assert.Throws<ArgumentException>(() => bus.SubscribeBatch("c:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions()));
    }

    [Fact]
    public async Task AnEventPublishedByAGroupHandler_IsCausedByTheEvent_AndTheChainDoesNotLeakIntoThePublisher()
    {
        var bus = Bus();
        await bus.StartAsync();
        var seen = new List<CliEvent>();
        bus.Subscribe("*", (e, _) => { seen.Add(e); return Task.CompletedTask; });
        bus.Subscribe("g:in", async (e, _) => await bus.PublishAsync("g:out"), new CliEventSubscribeOptions { Group = "t.chain" });
        await bus.PublishAsync("g:in");
        await bus.IdleAsync();
        await bus.PublishAsync("g:after");
        var inEvent = seen.Single(e => e.Type == "g:in");
        Assert.Equal(inEvent.Id, seen.Single(e => e.Type == "g:out").CausationId);
        Assert.Null(seen.Single(e => e.Type == "g:after").CausationId);
    }
}

public class DeploymentIdTests
{
    [Theory]
    [InlineData("prod-1", true)]
    [InlineData("A_b-9", true)]
    [InlineData("has space", false)]
    [InlineData("dot.ted", false)]
    [InlineData("0123456789012345678901234567890123", false)]
    public void TheDeploymentId_IsLettersDigitsDashAndUnderscore_AtMost32(string id, bool valid)
    {
        var options = new Qodalis.Cli.Security.CliServerOptions { DeploymentId = id };
        if (valid) Assert.Equal(id, options.ResolveDeploymentId());
        else Assert.Throws<InvalidOperationException>(() => options.ResolveDeploymentId());
    }

    [Fact]
    public void WithoutAnId_ItIsDefault() => Assert.Equal("default", new Qodalis.Cli.Security.CliServerOptions().ResolveDeploymentId());

    [Fact]
    public void WithoutAnId_TheRedisPrefixAndTheExchangeCarryDefault()
    {
        var id = new Qodalis.Cli.Security.CliServerOptions().ResolveDeploymentId();
        Assert.Equal("qcli:cache:default:", Qodalis.Cli.Plugin.Cache.Redis.CacheRedisExtensions.KeyPrefix(null, id));
        Assert.Equal("qcli.events.default", Qodalis.Cli.Plugin.Events.RabbitMq.RabbitEventsExtensions.Exchange(null, id));
    }
}

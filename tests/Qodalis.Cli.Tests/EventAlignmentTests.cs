using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The last alignments of contract 33: the audience of a released event, a full group that fails nobody, the 200 undeclared types of summed copies, encoded flow links.</summary>
public sealed class EventAlignmentTests
{
    private static CliEventCatalog Catalog(CliEventAudienceSpec audience)
    {
        var catalog = new CliEventCatalog();
        var builder = new CliEventCatalogBuilder();
        builder.Add("plug:note", "n", "T", audience: audience, schema: CliEventPolicy.Fields());
        catalog.Add("plug", builder.Entries);
        return catalog;
    }

    public static IEnumerable<object[]> ReleasedAudienceCases()
    {
        using var stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-review5-vectors.json")!;
        foreach (var c in JsonNode.Parse(stream)!["releasedAudience"]!["cases"]!.AsArray())
            yield return [c!["name"]!.GetValue<string>(), c["change"]!.GetValue<string>(), c["readerSees"]!.GetValue<bool>()];
    }

    [Theory]
    [MemberData(nameof(ReleasedAudienceCases))]
    public async Task AReleasedEvent_HasTheAudienceOfAnImmediatePublishNow_AlsoWhenTheTypeWasNarrowedOrDeleted(string name, string change, bool readerSees)
    {
        _ = name;
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T10:00:00Z"));
        var catalog = Catalog(CliEventAudienceSpec.Authenticated);
        var bus = new CliEventBus(null, time, new CliEventBusOptions { Catalog = () => catalog, Transport = new MemoryEventTransport(new MemoryEventTransportOptions { Time = time }) });
        var seen = new List<CliEvent>();
        bus.Subscribe("plug:*", (e, _) => { lock (seen) seen.Add(e); return Task.CompletedTask; });
        await bus.StartAsync();
        await bus.PublishCheckedAsync("plug:note", null, null, new CliEventPublishOptions(Source: "plug", ServerTime: true, NotBefore: time.GetUtcNow().AddSeconds(30)));
        if (change == "narrow")
        {
            var builder = new CliEventCatalogBuilder();
            builder.Add("plug:note", "n", "T", audience: CliEventAudienceSpec.WithPermission("secret:read"), schema: CliEventPolicy.Fields());
            catalog.ReplaceSource("plug", builder.Entries);
        }
        if (change == "delete") catalog.Remove("plug");
        // The sweep's own timer releases it (a manual sweep can lose the race to a tick that is running)
        for (var i = 0; i < 3000; i++)
        {
            time.Advance(TimeSpan.FromSeconds(31));
            lock (seen) if (seen.Count > 0) break;
            await Task.Delay(10);
        }
        await bus.IdleAsync();
        var e = Assert.Single(seen);
        var reader = new CliPrincipal("reader", "reader", ["events:read"]);
        Assert.Equal(readerSees, CliEventPolicy.Allows(e.Audience, reader));
        Assert.Equal(change == "delete", e.Audience.Internal);
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task AFullPausedGroup_FailsNobody_AndTheOtherGroupsGetTheEventOnce()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T10:00:00Z"));
        var bus = new CliEventBus(null, time, new CliEventBusOptions { Transport = new MemoryEventTransport(new MemoryEventTransportOptions { Time = time, MaxPending = 2 }) });
        var other = new List<string>();
        var everyone = new List<string>();
        bus.Subscribe("o:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "o.slow" });
        bus.Subscribe("o:*", (e, _) => { lock (other) other.Add(e.Id); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "o.other" });
        bus.Subscribe("o:*", (e, _) => { lock (everyone) everyone.Add(e.Id); return Task.CompletedTask; });
        await bus.StartAsync();
        await bus.SetGroupStateAsync("o.slow", true);
        for (var i = 0; i < 3; i++) await bus.PublishAsync("o:a", new { i });
        for (var i = 0; i < 3; i++) await bus.PublishCheckedAsync("o:b", new { i }, null, null);
        // the relay of the outbox publishes through this call: a refusal would keep the row and send the event to the other groups again
        for (var i = 0; i < 3; i++) await bus.PublishDurableAsync("o:c", new { i }, null, new CliEventPublishOptions(Source: "manual"));
        await bus.IdleAsync();
        Assert.Equal(9, other.Count);
        Assert.Equal(9, other.Distinct().Count());
        Assert.Equal(9, everyone.Count);
        await bus.SetGroupStateAsync("o.slow", false);
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task TheOutboxRelay_DoesNotRetryARowWhoseGroupIsFull_AndDeliversItOnceToTheOtherGroups()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qcli-align-{Guid.NewGuid():N}.db");
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T10:00:00Z"));
        var catalog = new CliEventCatalog();
        var declared = new CliEventCatalogBuilder();
        declared.Add("plug:thing", "A thing changed", "Test", audience: CliEventAudienceSpec.Authenticated);
        catalog.Add("plug", declared.Entries);
        var bus = new CliEventBus(null, time, new CliEventBusOptions { Catalog = () => catalog, Transport = new MemoryEventTransport(new MemoryEventTransportOptions { Time = time, MaxPending = 1 }) });
        var other = new List<string>();
        bus.Subscribe("plug:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "plug.slow" });
        bus.Subscribe("plug:*", (e, _) => { lock (other) other.Add(e.Id); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "plug.other" });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<OutboxHostContext>(o => o.UseSqlite($"Data Source={file};Pooling=False"));
        services.AddSingleton(bus);
        services.AddCliEventOutbox<OutboxHostContext>(o => o.Interval = TimeSpan.FromHours(1));
        await using var sp = services.BuildServiceProvider();
        try
        {
            await bus.StartAsync();
            await bus.SetGroupStateAsync("plug.slow", true);
            var factory = sp.GetRequiredService<IDbContextFactory<OutboxHostContext>>();
            await using (var db = factory.CreateDbContext())
            {
                await db.Database.EnsureCreatedAsync();
                for (var i = 0; i < 4; i++) db.EnqueueCliEvent("plug:thing", new { i }, null, new CliEventPublishOptions(Source: "plug"));
                await db.SaveChangesAsync();
            }
            var relay = sp.GetRequiredService<ICliEventOutboxRelay>();
            Assert.Equal(4, await relay.RelayOnceAsync());
            Assert.Equal(0, await relay.RelayOnceAsync());
            await bus.IdleAsync();
            Assert.Equal(4, other.Count);
            Assert.Equal(4, other.Distinct().Count());
            await using var check = factory.CreateDbContext();
            Assert.Equal(0, await check.Set<CliEventOutboxEntity>().CountAsync());
        }
        finally
        {
            await bus.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    [Fact]
    public void SummedTypeRows_KeepTheBudgetOfTwoHundredUndeclaredNames_TheRestIsOtherUndeclared()
    {
        var rows = new List<CliTypeStatsRow> { new() { Type = "job:done", Published = 5 } };
        var types = new List<(string, double)> { ("job:done", 3), ("job:new", 2) };
        for (var i = 0; i < 1000; i++) types.Add(($"junk{i}", CliCopyLimits.MaxCount));
        var peer = new CliHeartbeat("b", "web", "1", "2026-12-26T10:00:00.000Z", "h", [], new CliHeartbeatRuns(null, null, null, []), [], null, null, 0, 0, 0, [], types);
        CliEventsApi.AddCopies([peer], [], rows, new Dictionary<string, (string Key, string Source)>(), new Dictionary<string, CliEventSubscriber>(), t => t.Contains(':'));
        Assert.Equal(8, rows.Single(r => r.Type == "job:done").Published);
        Assert.Equal(2, rows.Single(r => r.Type == "job:new").Published);
        Assert.Equal(200, rows.Count(r => r.Type.StartsWith("junk", StringComparison.Ordinal)));
        Assert.Equal(CliCopyLimits.MaxCount, rows.Single(r => r.Type == CliEventStatsMath.OtherUndeclaredType).Published);
        Assert.Equal(1 + 1 + 200 + 1, rows.Count);
    }

    [Fact]
    public void SummedTypeRows_CountTheUndeclaredNamesThisCopyAlreadyHas()
    {
        var rows = Enumerable.Range(0, 190).Select(i => new CliTypeStatsRow { Type = $"mine{i}", Published = 1 }).ToList();
        var types = Enumerable.Range(0, 30).Select(i => ($"theirs{i}", 1.0)).ToList();
        var peer = new CliHeartbeat("b", "web", "1", "2026-12-26T10:00:00.000Z", "h", [], new CliHeartbeatRuns(null, null, null, []), [], null, null, 0, 0, 0, [], types);
        CliEventsApi.AddCopies([peer], [], rows, new Dictionary<string, (string Key, string Source)>(), new Dictionary<string, CliEventSubscriber>(), _ => false);
        Assert.Equal(10, rows.Count(r => r.Type.StartsWith("theirs", StringComparison.Ordinal)));
        Assert.Equal(20, rows.Single(r => r.Type == CliEventStatsMath.OtherUndeclaredType).Published);
    }

    [Fact]
    public async Task TheLinksOfFlowSubscribers_PercentEncodeTheFlowId()
    {
        var providers = new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<CliEventSubscriberDraft>>>>();
        var registrar = new Mock<ICliEventSubscribersRegistrar>();
        registrar.Setup(r => r.Register(It.IsAny<string?>(), It.IsAny<Func<CancellationToken, Task<IReadOnlyList<CliEventSubscriberDraft>>>>()))
            .Returns((string? g, Func<CancellationToken, Task<IReadOnlyList<CliEventSubscriberDraft>>> p) => { providers[g!] = p; return Mock.Of<IDisposable>(); });
        var subscribers = new Mock<ICliEventSubscribers>();
        subscribers.Setup(s => s.ForSource(It.IsAny<string>())).Returns(registrar.Object);
        var store = new Mock<IFlowsStore>();
        store.Setup(s => s.ListTriggerFlowsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            [new FlowTriggerRow("a/b?c#d", "n", 1, new FlowTrigger { Type = "trigger.event", Event = "x:*" }, default!)]);
        store.Setup(s => s.EventWaitCountsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([new FlowEventWaitCount("../x y", "w", "x:y", 1)]);
        await new FlowSubscribersHost(store.Object, subscribers.Object).StartAsync(CancellationToken.None);
        Assert.Equal("/flows/a%2Fb%3Fc%23d", Assert.Single(await providers[FlowTriggers.Group](default)).Link);
        Assert.Equal("/flows/..%2Fx%20y", Assert.Single(await providers[FlowEventWaiters.Group](default)).Link);
    }
}

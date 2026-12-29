using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>Contract 22: a narrowing to nobody survives every hop.</summary>
public sealed class Review3WireTests
{
    [Fact]
    public void AnEmptyUserIdsList_IsWrittenAndReadBackAsNobody_NotAsNoNarrowing()
    {
        var audience = new QdEventAudience(UserIds: [], Narrow: new QdEventNarrowing([], null));
        var json = QdEventWire.AudienceToJson(audience);
        Assert.Empty(json["userIds"]!.AsArray());
        Assert.Empty(json["narrow"]!["userIds"]!.AsArray());
        var back = QdEventWire.AudienceFromJson(JsonNode.Parse(json.ToJsonString())!.AsObject());
        Assert.NotNull(back.UserIds);
        Assert.Empty(back.UserIds!);
        Assert.NotNull(back.Narrow!.UserIds);
        Assert.Empty(back.Narrow.UserIds!);
        // delivering copy: declared for every signed-in user, narrowed to nobody: nobody receives it
        var resolved = QdEventPolicy.ResolveCarried(QdEventAudienceSpec.Authenticated, back);
        Assert.False(QdEventPolicy.Allows(resolved, new QdPrincipal("u1", "u1", [])));
    }
}

/// <summary>Contract 22: the memory transport drains a backlog without recursing.</summary>
public sealed class Review3MemoryTransportTests
{
    [Fact]
    public async Task ABacklogOfParallelGroupDeliveries_IsDrainedIteratively_NotOneStackLevelPerEntry()
    {
        await using var bus = new Qodalis.Server.Services.QdEventBus();
        var gate = new TaskCompletionSource();
        var seen = 0;
        bus.Subscribe("t:*", async (e, _) =>
        {
            if (Interlocked.Increment(ref seen) == 1) await gate.Task; // the first one holds the only slot
        }, new QdEventSubscribeOptions { Group = "t.backlog", Parallel = 1 });
        await bus.StartAsync();
        for (var i = 0; i < 60_000; i++) await bus.PublishAsync($"t:{i}");
        gate.SetResult(); // the rest finish synchronously, one after the other
        await bus.IdleAsync();
        Assert.Equal(60_000, Volatile.Read(ref seen));
    }
}

/// <summary>Contract 22: the data limit is measured on the serialized JSON, whatever the in-memory form.</summary>
public sealed class Review3DataLimitTests
{
    [Fact]
    public async Task AStringHeldAsAJsonElement_CountsByItsLength()
    {
        await using var bus = new Qodalis.Server.Services.QdEventBus();
        var delivered = new List<string>();
        bus.Subscribe("t:*", (e, _) => { lock (delivered) delivered.Add(e.Type); return Task.CompletedTask; });
        await bus.StartAsync();
        var big = System.Text.Json.JsonSerializer.SerializeToElement(new string('x', 300_000));
        var small = System.Text.Json.JsonSerializer.SerializeToElement("short");
        await bus.PublishAsync("t:big", new Dictionary<string, object?> { ["body"] = big });
        await bus.PublishAsync("t:small", new Dictionary<string, object?> { ["body"] = small });
        await bus.IdleAsync();
        Assert.Equal(["t:small"], delivered);
    }
}

/// <summary>Contract 22: a handler that is stopping throws, so the event is delivered again.</summary>
public sealed class Review3StoppingHandlersTests
{
    private static Task Call(object target, string method) =>
        (Task)target.GetType().GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(target, [new List<Qodalis.Server.Abstractions.Events.QdEvent> { new() { Type = "t:x" } }, CancellationToken.None])!;

    [Fact]
    public async Task TheFlowTriggersHandler_ThrowsOnceStopped()
    {
        await using var e = new TriggersEnv();
        await e.Triggers.StartAsync();
        await e.Triggers.StopAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(e.Triggers, "OnEventsAsync"));
    }

    [Fact]
    public async Task TheFlowWaitsHandler_ThrowsOnceDisposed()
    {
        await using var env = new Qodalis.Server.Tests.Helpers.FlowsServiceEnv();
        await env.Waiters.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(env.Waiters, "OnEventsAsync"));
    }
}

/// <summary>Contract 22 and 21.3: a publish path never forges what another plugin declared.</summary>
public sealed class Review3OwnershipTests
{
    private static Qodalis.Server.Services.QdEventBus Bus(out List<QdEvent> seen)
    {
        var catalog = new Qodalis.Server.Events.QdEventCatalog();
        var builder = new Qodalis.Server.Events.QdEventCatalogBuilder();
        builder.Add("acme:owned", "owned", "Acme", audience: QdEventAudienceSpec.Authenticated, schema: QdEventPolicy.Fields("n"));
        catalog.Add("acme", builder.Entries);
        var bus = new Qodalis.Server.Services.QdEventBus(null, null, new Qodalis.Server.Services.QdEventBusOptions { Catalog = () => catalog });
        var list = new List<QdEvent>();
        bus.Subscribe("*", (e, _) => { lock (list) list.Add(e); return Task.CompletedTask; });
        seen = list;
        return bus;
    }

    [Fact]
    public async Task APluginsStampedView_CannotForgeAnotherPluginsType_EvenWhenItNamesOne()
    {
        var bus = Bus(out var seen);
        await bus.StartAsync();
        await bus.ForSource("evil").PublishAsync("acme:owned", new { n = 1 }, null, new QdEventPublishOptions(Source: "acme"));
        await bus.ForSource("acme").PublishAsync("acme:owned", new { n = 2 });
        await bus.IdleAsync();
        Assert.Equal(["2"], seen.Select(e => e.Data["n"]!.ToString()));
        Assert.Equal("acme", seen[0].Source);
    }

    [Fact]
    public async Task TheRawBroadcast_PublishesAsRawBroadcast_NeverAsCore_SoItCannotForgeAPluginsType()
    {
        var bus = Bus(out var seen);
        await bus.StartAsync();
        var sockets = new Qodalis.Server.Services.QdEventSocketManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<Qodalis.Server.Services.QdEventSocketManager>.Instance, bus, null, null);
#pragma warning disable CS0618
        await sockets.BroadcastMessageAsync("""{"type":"acme:owned","n":1}""");
        await sockets.BroadcastMessageAsync("""{"type":"free:thing","n":1}""");
#pragma warning restore CS0618
        await bus.IdleAsync();
        var only = Assert.Single(seen);
        Assert.Equal(("free:thing", "raw-broadcast"), (only.Type, only.Source));
    }
}

/// <summary>Contract 22: the bus start has no gaps (a group, an event) and a failed add is tried again.</summary>
public sealed class Review3BusStartTests
{
    [Fact]
    public async Task AGroupAddThatFailsOnTheRunningTransport_IsTriedAgain()
    {
        var transport = new SwitchTransport { FailAdds = 2 };
        await using var bus = new Qodalis.Server.Services.QdEventBus(null, null, new Qodalis.Server.Services.QdEventBusOptions { Transport = transport });
        await bus.StartAsync();
        bus.Subscribe("t:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "t.late" });
        for (var i = 0; i < 200 && transport.Added.Count == 0; i++) await Task.Delay(50);
        Assert.Equal(["t.late"], transport.Added);
    }

    [Fact]
    public async Task GroupsSubscribedAndEventsPublishedWhileTheBusStarts_AreNeitherMissedNorLost()
    {
        for (var round = 0; round < 20; round++)
        {
            var transport = new SwitchTransport();
            await using var bus = new Qodalis.Server.Services.QdEventBus(null, null, new Qodalis.Server.Services.QdEventBusOptions { Transport = transport });
            var start = Task.Run(() => bus.StartAsync());
            var work = Task.Run(async () =>
            {
                for (var i = 0; i < 20; i++)
                {
                    bus.Subscribe("t:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = $"t.g{i}" });
                    await bus.PublishAsync($"t:{i}");
                }
            });
            await Task.WhenAll(start, work);
            for (var i = 0; i < 100 && (transport.Added.Count < 20 || transport.Published.Count < 20); i++) await Task.Delay(20);
            Assert.Equal(20, transport.Added.Distinct().Count());
            Assert.Equal(20, transport.Published.Select(e => e.Id).Distinct().Count());
        }
    }
}

/// <summary>Contract 22: a plugin reaches only its own cache namespace, its local part included.</summary>
public sealed class Review3CacheNamespaceTests
{
    [Fact]
    public async Task APluginsNamespace_IsItsOwn_TheServersAreRefused_AndLocalStaysInside()
    {
        var cache = new Qodalis.Server.Cache.QdCache(new Qodalis.Server.Cache.QdCacheInit { Store = new Qodalis.Server.Cache.MemoryCacheStore() });
        var mine = cache.NamespaceFor("acme", "acme");
        Assert.Throws<InvalidOperationException>(() => cache.NamespaceFor("users", "acme"));
        Assert.Throws<InvalidOperationException>(() => cache.NamespaceFor("http", "acme")); // the response cache's namespace (contract 23)
        Assert.Throws<InvalidOperationException>(() => cache.NamespaceFor("acme", "other"));
        await mine.Local.SetAsync("k", 1);
        Assert.True((await cache.Namespace("acme").Local.GetAsync<int>("k")).Found);
        Assert.False((await cache.Namespace("users").Local.GetAsync<int>("k")).Found);
    }
}

/// <summary>Contract 22: the CloudEvents reader is exact (time form, hops limit, no clock in the future).</summary>
public sealed class Review3DecodeTests
{
    private static JsonObject Doc(string time = "2026-12-25T10:00:00.000Z", object? hops = null)
    {
        var d = new JsonObject { ["specversion"] = "1.0", ["id"] = "e1", ["type"] = "t:x", ["source"] = "qd/acme", ["time"] = time, ["data"] = new JsonObject() };
        if (hops != null) d["qdhops"] = JsonSerializer.SerializeToNode(hops);
        return d;
    }

    private static readonly DateTime Now = new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TheTimeIsReadInItsExactForm_ATimeMoreThanFiveMinutesAheadIsRefused()
    {
        Assert.NotNull(QdEventWire.FromCloudEvent(Doc("2026-12-25T10:00:00.000Z"), Now));
        Assert.NotNull(QdEventWire.FromCloudEvent(Doc("2026-12-25T10:00:00Z"), Now));
        Assert.NotNull(QdEventWire.FromCloudEvent(Doc("2026-12-25T10:04:00.000Z"), Now));
        Assert.Null(QdEventWire.FromCloudEvent(Doc("2026-12-25T10:06:00.000Z"), Now));
        Assert.Null(QdEventWire.FromCloudEvent(Doc("12/25/2026 10:00:00"), Now));
        Assert.Null(QdEventWire.FromCloudEvent(Doc("2026-12-25T10:00:00+02:00"), Now));
        Assert.Null(QdEventWire.FromCloudEvent(Doc("Dec 25 2026"), Now));
    }

    [Fact]
    public void Hops_AboveTheLimitAreRefused_NeverWrappedNegative()
    {
        Assert.NotNull(QdEventWire.FromCloudEvent(Doc(hops: QdEventPolicy.MaxHops), Now));
        Assert.Null(QdEventWire.FromCloudEvent(Doc(hops: QdEventPolicy.MaxHops + 1), Now));
        Assert.Null(QdEventWire.FromCloudEvent(Doc(hops: 4294967296d), Now));
        Assert.Null(QdEventWire.FromCloudEvent(Doc(hops: 2147483648d), Now));
    }
}

/// <summary>Contract 22 (31): the catalog forgets the warnings of a source it replaces.</summary>
public sealed class Review3CatalogTests
{
    [Fact]
    public void ReplacingASource_DropsItsOldDeprecationWarnings()
    {
        var catalog = new Qodalis.Server.Events.QdEventCatalog();
        // a declaration with no audience and no schema (an older plugin) is a deprecation
        catalog.Add("old", [new QdEventDeclaration("old:thing", "d", "Old", null, null, null, false, null, false, true)]);
        Assert.NotEmpty(catalog.DeprecationWarnings);
        catalog.ReplaceSource("old", [new QdEventDeclaration("old:thing", "d", "Old", null, QdEventPolicy.Fields("n"), null, false, QdEventAudienceSpec.Authenticated, false, true)]);
        Assert.Empty(catalog.DeprecationWarnings);
    }
}

/// <summary>Contract 23: a cache store that cannot be reached is not a lock another copy holds.</summary>
public sealed class Review3UnreachableStoreTests
{
    private sealed class DownLockStore(Qodalis.Server.Abstractions.Cache.IQdCacheStore inner) : Qodalis.Server.Abstractions.Cache.IQdCacheStore
    {
        public string Name => "down";
        public bool Shared => true;
        public bool Lists => inner.Lists;
        public Qodalis.Server.Abstractions.Cache.QdCacheLimits? Limits => inner.Limits;
        public Action<string>? EvictionListener { get => inner.EvictionListener; set => inner.EvictionListener = value; }
        public bool CanLock => true;
        public Task<Qodalis.Server.Abstractions.Cache.QdCacheStored?> GetAsync(string key, CancellationToken ct = default) => inner.GetAsync(key, ct);
        public Task SetAsync(string key, Qodalis.Server.Abstractions.Cache.QdCacheStored entry, CancellationToken ct = default) => inner.SetAsync(key, entry, ct);
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => inner.DeleteAsync(key, ct);
        public Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default) => inner.DeleteByTagAsync(tag, quiet, ct);
        public Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default) => inner.DeleteByPrefixAsync(prefix, quiet, ct);
        public Task<(IReadOnlyList<Qodalis.Server.Abstractions.Cache.QdCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default) => inner.KeysAsync(prefix, q, page, size, ct);
        public Task<Qodalis.Server.Abstractions.Cache.QdCacheStoreStats> StatsAsync(CancellationToken ct = default) => inner.StatsAsync(ct);
        public Task<Func<Task>?> LockAsync(string key, int milliseconds, CancellationToken ct = default) => throw new IOException("the cache server is away");
    }

    [Fact]
    public async Task GetOrCreate_WhenTheLockCannotBeTaken_RunsTheFactoryAtOnce_NotAfterTheLockTime()
    {
        // the lock time is two minutes and the wait for the answer a minute: an answer means the factory ran at once, however slow the machine is (a wait of the lock time would not answer in time)
        var cache = new Qodalis.Server.Cache.QdCache(new Qodalis.Server.Cache.QdCacheInit { Store = new DownLockStore(new Qodalis.Server.Cache.MemoryCacheStore()), Lock = TimeSpan.FromMinutes(2) });
        Assert.Equal(7, await cache.GetOrCreateAsync("k:a", () => Task.FromResult(7)).WaitAsync(TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void TheRedisClientTimeouts_AreTwoSecondsUnlessTheConfigurationSetsItsOwn()
    {
        var url = Qodalis.Server.Plugin.Cache.Redis.RedisCacheStore.ParseUrl("redis://localhost:6379");
        Assert.Equal((2000, 2000, 2000), (url.ConnectTimeout, url.SyncTimeout, url.AsyncTimeout));
        var own = Qodalis.Server.Plugin.Cache.Redis.RedisCacheStore.ParseUrl("localhost:6379,connectTimeout=700,syncTimeout=800,asyncTimeout=900");
        Assert.Equal((700, 800, 900), (own.ConnectTimeout, own.SyncTimeout, own.AsyncTimeout));
    }
}

/// <summary>Contract 23: a failed first read of the custom event types is not remembered; the one-minute reload is set up anyway.</summary>
public sealed class Review3BackgroundLoopTests
{
    private sealed class FlakyStore : Qodalis.Server.Abstractions.Config.IQdConfigStore
    {
        public int Reads;
        public string Source => Qodalis.Server.Abstractions.Config.QdConfigSources.Runtime;

        public Task<Qodalis.Server.Abstractions.Config.QdConfigStoredSection> ReadAsync(string provider, string section, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref Reads) == 1) throw new IOException("the database is away");
            return Task.FromResult(Qodalis.Server.Abstractions.Config.QdConfigStoredSection.Empty);
        }

        public Task<Qodalis.Server.Abstractions.Config.QdConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonNode?> changes, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task AFailedFirstReadOfTheCustomTypes_StillStartsTheReloadLoop()
    {
        var time = new Qodalis.Server.Tests.Helpers.FakeTimeProvider();
        var store = new FlakyStore();
        var catalog = new Qodalis.Server.Events.QdEventCatalog();
        await using var bus = new Qodalis.Server.Services.QdEventBus();
        var custom = new Qodalis.Server.Events.QdEventCustomTypes(catalog, () => store);
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton(bus).AddSingleton(custom).AddSingleton<TimeProvider>(time).AddSingleton<Qodalis.Server.Abstractions.Events.IQdEventCatalog>(catalog).BuildServiceProvider();
        var startup = new Qodalis.Server.Extensions.QdEventBusStartup(services);
        await startup.StartAsync(CancellationToken.None);
        Assert.Equal(1, Volatile.Read(ref store.Reads));
        // the reload loop's timer is created on its own task: move the clock only once it exists
        for (var i = 0; i < 1000 && time.ActiveTimers == 0; i++) await Task.Delay(10);
        Assert.True(time.ActiveTimers > 0, "the reload timer was never created");
        time.Advance(Qodalis.Server.Events.QdEventCustomTypes.ReloadInterval + TimeSpan.FromSeconds(1));
        for (var i = 0; i < 200 && Volatile.Read(ref store.Reads) < 2; i++) await Task.Delay(10);
        Assert.True(Volatile.Read(ref store.Reads) >= 2, "the reload loop never ran after the first read failed");
        await startup.StopAsync(CancellationToken.None);
    }
}

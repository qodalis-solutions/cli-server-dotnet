using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Events;
using Qodalis.Cli.Plugin.Cache.Redis;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugin.Events.EfCore;
using Qodalis.Cli.Services;
using StackExchange.Redis;

namespace Qodalis.Cli.Tests;

/// <summary>
/// The cache in Redis (contract sections 11.1 and 20.4). They run when <c>QCLI_TEST_REDIS</c> names a Redis (<c>localhost:56380</c>), and skip otherwise.
/// Every test works under a prefix of its own, so one Redis serves them all.
/// </summary>
[Collection("Real Redis")]
public sealed class RedisCacheTests : IAsyncLifetime
{
    private static string? Url => Environment.GetEnvironmentVariable("QCLI_TEST_REDIS") is { Length: > 0 } v ? v : null;

    private readonly List<IAsyncDisposable> _disposables = [];
    private readonly List<string> _files = [];
    private ConnectionMultiplexer? _raw;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var d in _disposables.AsEnumerable().Reverse()) await d.DisposeAsync();
        _raw?.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var f in _files) foreach (var file in Directory.GetFiles(Path.GetDirectoryName(f)!, Path.GetFileName(f) + "*")) File.Delete(file);
    }

    private static string NewPrefix() => $"qcli:cache:test-{Guid.NewGuid():N}:";

    private async Task<IDatabase> RawAsync()
    {
        if (_raw == null)
        {
            var options = RedisCacheStore.ParseUrl(Url!);
            options.AsyncTimeout = options.SyncTimeout = 10_000; // the test's own probe: patient when the machine is busy with the other tests
            _raw = await ConnectionMultiplexer.ConnectAsync(options);
        }
        return _raw.GetDatabase();
    }

    private static CliCacheStored Entry(string value = "\"v\"", int seconds = 60, params string[] tags) => new()
    {
        Value = value, WrittenAt = Now(), ExpiresAt = Now() + seconds * 1000L, StaleUntil = Now() + seconds * 1000L, Tags = tags,
    };

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private RedisCacheStore Store(string? prefix = null, Func<RedisCacheStoreOptions, RedisCacheStore>? make = null)
    {
        var options = new RedisCacheStoreOptions { Url = Url, KeyPrefix = prefix ?? NewPrefix() };
        var store = make?.Invoke(options) ?? new RedisCacheStore(options);
        _disposables.Add(store);
        return store;
    }

    [SkippableFact]
    public async Task TheStoreContract_SetGetDeleteTagsPrefixKeysStats()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var s = Store();
        await s.SetAsync("shop:a", Entry("1", 60, "t1"));
        await s.SetAsync("shop:b", Entry("2", 60, "t1", "t2"));
        await s.SetAsync("other:c", Entry("3"));
        Assert.Equal("1", (await s.GetAsync("shop:a"))!.Value);
        Assert.Null(await s.GetAsync("shop:none"));
        var (items, total) = await s.KeysAsync("shop:", "", 1, 10);
        Assert.Equal(2, total);
        Assert.Equal(["shop:a", "shop:b"], items.Select(i => i.Key));
        Assert.Equal(["t1", "t2"], items[1].Tags);
        var stats = await s.StatsAsync();
        Assert.Equal(3, stats.Entries);
        Assert.Equal(["other", "shop"], stats.Namespaces.Select(n => n.Name));
        // a write with other tags leaves the old tag sets
        await s.SetAsync("shop:b", Entry("2", 60, "t2"));
        Assert.Equal(1, await s.DeleteByTagAsync("t1"));
        Assert.Equal(1, await s.DeleteByTagAsync("t2"));
        Assert.True(await s.DeleteAsync("other:c"));
        Assert.False(await s.DeleteAsync("other:c"));
        await s.SetAsync("p:1", Entry());
        await s.SetAsync("p:2", Entry());
        Assert.Equal(2, await s.DeleteByPrefixAsync("p:"));
        Assert.Equal(0, (await s.StatsAsync()).Entries);
        await s.SetAsync("z:1", Entry("1", 60, "tz"));
        Assert.Equal(1, await s.DeleteByPrefixAsync("")); // everything, tag sets included
        Assert.Equal(0, (await s.StatsAsync()).Entries);
    }

    [SkippableFact]
    public async Task AnEntryPastItsStaleLimit_IsGone_AndKeysStartingWithATildeAreRefused()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        // The store's clock is the test's: an hour of life in Redis (so the real expiry never races the test), and the clock moves past the stale limit
        var clock = new Qodalis.Cli.Tests.Helpers.FakeTimeProvider(DateTimeOffset.UtcNow);
        var s = Store(make: o => new RedisCacheStore(new RedisCacheStoreOptions { Url = o.Url, KeyPrefix = o.KeyPrefix, Time = clock }));
        long At() => clock.GetUtcNow().ToUnixTimeMilliseconds();
        await s.SetAsync("k", new CliCacheStored { Value = "1", WrittenAt = At(), ExpiresAt = At() + 3_600_000, StaleUntil = At() + 3_600_000 });
        Assert.NotNull(await s.GetAsync("k"));
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Null(await s.GetAsync("k"));
        await Assert.ThrowsAsync<ArgumentException>(() => s.SetAsync("~tag:x", Entry()));
        Assert.Null(await s.GetAsync("~tag:x"));
        Assert.False(await s.DeleteAsync("~lock:x"));
        Assert.Equal(0, await s.DeleteByTagAsync("~x"));
    }

    [SkippableFact]
    public async Task TagSets_ArePrunedOnWrite_AndATagOf10000Members_IsDeletedInBatches()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var clock = new Qodalis.Cli.Tests.Helpers.FakeTimeProvider(DateTimeOffset.UtcNow);
        var s = Store(prefix, o => new RedisCacheStore(new RedisCacheStoreOptions { Url = o.Url, KeyPrefix = o.KeyPrefix, Time = clock }));
        long At() => clock.GetUtcNow().ToUnixTimeMilliseconds();
        var db = await RawAsync();
        for (var i = 0; i < 3; i++) await s.SetAsync($"short:{i}", new CliCacheStored { Value = "1", WrittenAt = At(), ExpiresAt = At() + 3_600_000, StaleUntil = At() + 3_600_000, Tags = ["t"] });
        Assert.Equal(3, await db.SortedSetLengthAsync($"{prefix}~tag:t"));
        clock.Advance(TimeSpan.FromHours(2));
        await s.SetAsync("fresh", new CliCacheStored { Value = "1", WrittenAt = At(), ExpiresAt = At() + 3_600_000, StaleUntil = At() + 3_600_000, Tags = ["t"] }); // the write removes the members whose time passed
        Assert.Equal(1, await db.SortedSetLengthAsync($"{prefix}~tag:t"));
        Assert.Equal(1, await s.DeleteByTagAsync("t"));

        const int n = 10_000;
        var batch = db.CreateBatch();
        await Parallel.ForAsync(0, 8, async (w, _) =>
        {
            for (var i = w; i < n; i += 8) await s.SetAsync($"big:{i}", new CliCacheStored { Value = "1", WrittenAt = At(), ExpiresAt = At() + 120_000, StaleUntil = At() + 120_000, Tags = ["big"] });
        });
        Assert.Equal(n, await db.SortedSetLengthAsync($"{prefix}~tag:big"));
        Assert.Equal(n, await s.DeleteByTagAsync("big"));
        Assert.Equal(0, (await s.StatsAsync()).Entries);
        Assert.False(await db.KeyExistsAsync($"{prefix}~tag:big"));
        _ = batch;
    }

    [SkippableFact]
    public async Task TheLock_IsExclusive_AndALateReleaseNeverFreesAnotherHolder()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var s = Store();
        var first = await s.LockAsync("k", 5000);
        Assert.NotNull(first);
        Assert.Null(await s.LockAsync("k", 5000));
        await first!();
        var second = await s.LockAsync("k", 150);
        Assert.NotNull(second);
        await Task.Delay(300); // the second one's lock ran out
        var third = await s.LockAsync("k", 5000);
        Assert.NotNull(third);
        await second!(); // late: must not free the third holder's lock
        Assert.Null(await s.LockAsync("k", 5000));
        await third!();
        Assert.Null(await s.LockAsync("~own", 1000));
    }

    [SkippableFact]
    public async Task TwoDeployments_OnOneRedis_DoNotSeeEachOther()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var a = Store(CacheRedisExtensions.KeyPrefix(null, "stg-" + Guid.NewGuid().ToString("N")[..8]));
        var b = Store(CacheRedisExtensions.KeyPrefix(null, "prd-" + Guid.NewGuid().ToString("N")[..8]));
        await a.SetAsync("shared:key", Entry("a"));
        Assert.Null(await b.GetAsync("shared:key"));
        Assert.Equal(0, (await b.StatsAsync()).Entries);
        Assert.Equal("qcli:cache:default:", CacheRedisExtensions.KeyPrefix(null, null));
        Assert.Equal("qcli:cache:stg:", CacheRedisExtensions.KeyPrefix("qcli:cache:", "stg"));
        Assert.Equal("mine:", CacheRedisExtensions.KeyPrefix("mine:", "stg"));
    }

    [SkippableFact]
    public async Task AGetOrCreate_OfTwoCopiesOnOneRedis_RunsTheFactoryOnce()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var (a, _) = await CopyAsync("copy-a", "redis", prefix, bridge: null);
        var (b, _) = await CopyAsync("copy-b", "redis", prefix, bridge: null);
        var runs = 0;
        async Task<string> Factory()
        {
            Interlocked.Increment(ref runs);
            await Task.Delay(300);
            return "made";
        }
        var results = await Task.WhenAll(a.GetOrCreateAsync("shop:one", Factory), b.GetOrCreateAsync("shop:one", Factory), a.GetOrCreateAsync("shop:one", Factory));
        Assert.All(results, r => Assert.Equal("made", r));
        Assert.Equal(1, runs);
    }

    /// <summary>A copy: its own bus (instance id) over the shared transport, and its own cache over the shared Redis.</summary>
    private async Task<(CliCache Cache, CliEventBus Bus)> CopyAsync(string id, string mode, string prefix, string? bridge, Func<RedisCacheStoreOptions, RedisCacheStore>? back = null, TimeSpan[]? retry = null, TimeProvider? time = null)
    {
        CliEventBus bus;
        if (bridge == null)
        {
            bus = new CliEventBus(null, null, new CliEventBusOptions { InstanceId = id });
        }
        else
        {
            var services = new ServiceCollection();
            var tables = QcliEfTables.Resolve(new Qodalis.Cli.Abstractions.Helpers.QcliTableNameOptions(), EventsModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => "qcli_" + n));
            services.AddDbContextFactory<EventsDbContext>(o =>
            {
                o.UseSqlite($"Data Source={bridge};Pooling=False");
                o.UseQcliTables(tables);
            });
            var sp = services.BuildServiceProvider();
            _disposables.Add(sp);
            var transport = new EfCoreEventTransport(sp.GetRequiredService<IDbContextFactory<EventsDbContext>>(), new EfCoreEventTransportOptions { PollMs = 20 });
            bus = new CliEventBus(null, null, new CliEventBusOptions { InstanceId = id, Transport = transport, Catalog = () => Catalog() });
        }
        _disposables.Add(bus);
        var redis = back != null ? Store(prefix, back) : Store(prefix);
        ICliCacheStore store = mode == "redis" ? redis : new HybridCacheStore(redis, new MemoryCacheStore(new MemoryCacheStoreOptions { MaxEntries = 2000 }), time, retry);
        var cache = new CliCache(new CliCacheInit { Store = store, Bus = bus });
        _disposables.Add(cache);
        await bus.StartAsync();
        await cache.StartAsync(id, bus);
        return (cache, bus);
    }

    private static CliEventCatalog? _catalog;

    private static CliEventCatalog Catalog()
    {
        if (_catalog != null) return _catalog;
        var catalog = new CliEventCatalog();
        var builder = new Qodalis.Cli.Events.CliEventCatalogBuilder();
        Qodalis.Cli.Events.CliCoreEvents.Declare(builder);
        catalog.Add(Qodalis.Cli.Events.CliCoreEvents.Source, builder.Entries);
        return _catalog = catalog;
    }

    private string NewBridge()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qcli-cache-events-{Guid.NewGuid():N}.db");
        _files.Add(file);
        return file;
    }

    private static async Task<bool> UntilAsync(Func<Task<bool>> condition, int ms = 8000)
    {
        for (var i = 0; i < ms / 20; i++)
        {
            if (await condition()) return true;
            await Task.Delay(20);
        }
        return await condition();
    }

    [SkippableFact]
    public async Task TwoHybridCopies_WithASharedEventTransport_StayConsistent_AfterADeleteByKeyTagAndPrefix()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var bridge = NewBridge();
        var (a, _) = await CopyAsync("copy-a", "hybrid", prefix, bridge);
        var (b, busB) = await CopyAsync("copy-b", "hybrid", prefix, bridge);

        async Task<bool> SeenByB(string key) => (await b.GetAsync<string>(key)).Found;
        async Task Fill()
        {
            await a.SetAsync("shop:k", "1", new CliCacheOptions { Tags = ["t"] });
            await a.SetAsync("shop:p:1", "1");
            await a.SetAsync("shop:p:2", "1");
            foreach (var key in new[] { "shop:k", "shop:p:1", "shop:p:2" }) Assert.True(await SeenByB(key)); // now in B's memory too
        }
        await Fill();
        Assert.True(await a.DeleteAsync("shop:k"));
        Assert.True(await UntilAsync(async () => !await SeenByB("shop:k")), "B still serves a deleted key from its memory");

        await a.SetAsync("shop:k", "1", new CliCacheOptions { Tags = ["t"] });
        Assert.True(await SeenByB("shop:k"));
        await a.DeleteByTagAsync("t");
        Assert.True(await UntilAsync(async () => !await SeenByB("shop:k")), "B still serves a deleted tag from its memory");

        Assert.True(await SeenByB("shop:p:1"));
        await a.DeleteByPrefixAsync("shop:p:");
        Assert.True(await UntilAsync(async () => !await SeenByB("shop:p:1") && !await SeenByB("shop:p:2")), "B still serves a deleted prefix from its memory");

        // a replaced value reaches the other copy as well
        await a.SetAsync("shop:r", "old");
        Assert.Equal("old", (await b.GetAsync<string>("shop:r")).Value);
        await a.SetAsync("shop:r", "new");
        Assert.True(await UntilAsync(async () => (await b.GetAsync<string>("shop:r")).Value == "new"));
        _ = busB;
    }

    [SkippableFact]
    public async Task TwoLevelMode_ListsMainRedisAndMemory_ClearingMemoryActsOnThisCopy_ClearingMainDropsEveryCopysMemory()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var bridge = NewBridge();
        var (a, _) = await CopyAsync("copy-a", "hybrid", prefix, bridge);
        var (b, _) = await CopyAsync("copy-b", "hybrid", prefix, bridge);
        await a.SetAsync("shop:1", "x");
        await a.SetAsync("shop:2", "x");
        Assert.True((await b.GetAsync<string>("shop:1")).Found); // B's memory holds it now

        var stats = await b.StatisticsAsync();
        Assert.Equal(["main", "memory", "local"], stats.Stores.Select(x => x.Id));
        var main = stats.Stores[0];
        Assert.Equal(("redis", true, true), (main.Kind, main.Shared, main.Lists));
        var memory = stats.Stores[1];
        Assert.Equal(("memory", false, true, 1), (memory.Kind, memory.Shared, memory.Lists, memory.Entries));
        Assert.Equal(1, (await b.KeysAsync("shop", "", 1, 10, "memory")).Total);
        Assert.Equal(2, (await b.KeysAsync("shop", "", 1, 10, "main")).Total);

        // clearing memory acts on this copy only: Redis and the other copy keep their entries
        Assert.Equal(1, await b.ClearAllInAsync("memory"));
        Assert.Equal(0, (await b.KeysAsync(null, "", 1, 10, "memory")).Total);
        Assert.Equal(2, (await b.KeysAsync(null, "", 1, 10, "main")).Total);
        Assert.True((await a.GetAsync<string>("shop:2")).Found);

        // clearing main clears Redis and every copy drops its memory level
        Assert.True((await b.GetAsync<string>("shop:1")).Found);
        Assert.Equal(2, await a.ClearAllInAsync("main"));
        Assert.True(await UntilAsync(async () => !(await b.GetAsync<string>("shop:1")).Found), "B still serves a cleared key from its memory");
        Assert.Equal(0, (await b.KeysAsync(null, "", 1, 10, "memory")).Total);
        Assert.Equal(0, (await b.KeysAsync(null, "", 1, 10, "main")).Total);
    }

    [SkippableFact]
    public async Task OnlyDeletesAndReplacementsAreAnnounced_NeverANewKey_AndTheEventIsNeverInTheHistory()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var bridge = NewBridge();
        var (a, busA) = await CopyAsync("copy-a", "hybrid", prefix, bridge);
        var (b, busB) = await CopyAsync("copy-b", "hybrid", prefix, bridge);
        var seen = 0;
        busB.Subscribe("cache:invalidated", (_, _) => { Interlocked.Increment(ref seen); return Task.CompletedTask; });
        await a.SetAsync("n:1", "x");
        await a.SetAsync("n:2", "x");
        await Task.Delay(300);
        Assert.Equal(0, seen); // new keys are in nobody's memory
        await a.SetAsync("n:1", "y"); // a replacement
        Assert.True(await UntilAsync(() => Task.FromResult(Volatile.Read(ref seen) == 1)));
        await a.DeleteAsync("n:2");
        Assert.True(await UntilAsync(() => Task.FromResult(Volatile.Read(ref seen) == 2)));
        // a delete that answers an event every copy received is not announced again
        using var _ = a.Namespace("n").InvalidateOn("t:*", _ => ["n1"]);
        await busA.PublishAsync("t:go");
        await Task.Delay(300);
        Assert.Equal(2, seen);
        Assert.DoesNotContain(busA.History(), e => e.Type == "cache:invalidated");
        Assert.DoesNotContain(busB.History(), e => e.Type == "cache:invalidated");
    }

    /// <summary>A Redis that refuses the deletes it is told to.</summary>
    private sealed class RefusingRedis(RedisCacheStoreOptions options) : RedisCacheStore(options)
    {
        public int Refuse;
        public int Refused;

        public override Task<bool> DeleteAsync(string key, CancellationToken ct = default) => Interlocked.Decrement(ref Refuse) >= 0 ? Fail<bool>() : base.DeleteAsync(key, ct);

        public override Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default) => Interlocked.Decrement(ref Refuse) >= 0 ? Fail<int>() : base.DeleteByTagAsync(tag, quiet, ct);

        private Task<T> Fail<T>()
        {
            Interlocked.Increment(ref Refused);
            return Task.FromException<T>(new RedisConnectionException(ConnectionFailureType.SocketFailure, "refused for the test"));
        }
    }

    [SkippableFact]
    public async Task ARedisThatRefusesADelete_KeepsItPending_ReadsMiss_TheDeleteIsRetried_AndItIsAnnounced()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var bridge = NewBridge();
        RefusingRedis? refusing = null;
        var (a, _) = await CopyAsync("copy-a", "hybrid", prefix, bridge, o => refusing = new RefusingRedis(o));
        var (b, busB) = await CopyAsync("copy-b", "hybrid", prefix, bridge);
        var announced = 0;
        busB.Subscribe("cache:invalidated", (_, _) => { Interlocked.Increment(ref announced); return Task.CompletedTask; });
        await a.SetAsync("s:k", "1");
        Assert.True((await b.GetAsync<string>("s:k")).Found);
        refusing!.Refuse = 1;
        await a.DeleteAsync("s:k"); // Redis refuses; the answer is still given and the announcement still goes out
        Assert.Equal(1, refusing.Refused);
        Assert.False((await a.GetAsync<string>("s:k")).Found); // pending: reads miss on this copy
        Assert.True(await UntilAsync(() => Task.FromResult(Volatile.Read(ref announced) >= 1)));
        // the retry (1 s) removes it from Redis for good: another copy that reads Redis now misses too
        Assert.True(await UntilAsync(async () => !(await (await RawAsync()).KeyExistsAsync(prefix + "s:k")), 10_000), "the refused delete was never retried");
        Assert.False((await b.GetAsync<string>("s:k")).Found);
    }

    [SkippableFact]
    public async Task ADeleteRedisRefused_IsAnnouncedAsPending_SoTheOtherCopiesDoNotReadOrKeepTheOldEntryEither()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var bridge = NewBridge();
        RefusingRedis? refusing = null;
        // a retry that never comes inside the test, so the old entry stays in Redis
        var (a, _) = await CopyAsync("copy-a", "hybrid", prefix, bridge, o => refusing = new RefusingRedis(o), retry: [TimeSpan.FromMinutes(10)]);
        var (b, busB) = await CopyAsync("copy-b", "hybrid", prefix, bridge);
        var announced = 0;
        busB.Subscribe("cache:invalidated", (_, _) => { Interlocked.Increment(ref announced); return Task.CompletedTask; });
        await a.SetAsync("s:k", "1");
        refusing!.Refuse = 1;
        await a.DeleteAsync("s:k");
        Assert.True(await UntilAsync(() => Task.FromResult(Volatile.Read(ref announced) >= 1)));
        Assert.True(await (await RawAsync()).KeyExistsAsync(prefix + "s:k")); // still behind: the delete was refused
        // b's handler of the announcement may run just after the test's own subscriber: wait for the miss
        Assert.True(await UntilAsync(async () => !(await b.GetAsync<string>("s:k")).Found), "b still reads the entry Redis kept");
    }

    [SkippableFact]
    public async Task APendingAnnouncement_IsForgottenAfter60Seconds()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var bridge = NewBridge();
        RefusingRedis? refusing = null;
        // a retry that never comes inside the test, so the old entry stays in Redis
        var (a, _) = await CopyAsync("copy-a", "hybrid", prefix, bridge, o => refusing = new RefusingRedis(o), retry: [TimeSpan.FromMinutes(10)]);
        var clock = new Qodalis.Cli.Tests.Helpers.FakeTimeProvider();
        var (b, _) = await CopyAsync("copy-b", "hybrid", prefix, bridge, time: clock);
        await a.SetAsync("s:k", "1");
        refusing!.Refuse = 1;
        await a.DeleteAsync("s:k");
        Assert.True(await UntilAsync(async () => !(await b.GetAsync<string>("s:k")).Found), "b still reads the entry Redis kept");
        Assert.True(await (await RawAsync()).KeyExistsAsync(prefix + "s:k")); // only the announcement hides it
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False((await b.GetAsync<string>("s:k")).Found);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True((await b.GetAsync<string>("s:k")).Found); // 60 seconds passed: read from Redis again
    }

    [SkippableFact]
    public async Task APendingAnnouncement_IsLiftedByTheFollowUpAnnouncementWithoutPending()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var bridge = NewBridge();
        RefusingRedis? refusing = null;
        var (a, _) = await CopyAsync("copy-a", "hybrid", prefix, bridge, o => refusing = new RefusingRedis(o), retry: [TimeSpan.FromSeconds(2)]);
        var (b, _) = await CopyAsync("copy-b", "hybrid", prefix, bridge);
        var (c, _) = await CopyAsync("copy-c", "hybrid", prefix, bridge);
        await a.SetAsync("s:k", "1");
        refusing!.Refuse = 1;
        await a.DeleteAsync("s:k");
        Assert.True(await UntilAsync(async () => !(await b.GetAsync<string>("s:k")).Found), "b still reads the entry Redis kept");
        // a's retry deletes the entry in Redis and announces it again without pending
        Assert.True(await UntilAsync(async () => !await (await RawAsync()).KeyExistsAsync(prefix + "s:k"), 10_000), "the refused delete was never retried");
        // a new key is announced by nobody: b sees it only when its pending mark was lifted
        await c.SetAsync("s:k", "2");
        Assert.True(await UntilAsync(async () => (await b.GetAsync<string>("s:k")).Found), "b kept treating the key as missing after the retrying copy announced success");
    }

    [SkippableFact]
    public async Task APrincipalIsNeverWrittenToTheSharedStore_ItLivesInTheLocalMemory()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var (a, _) = await CopyAsync("copy-a", "redis", prefix, bridge: null);
        await a.Namespace("users").Local.SetAsync("principal:abc", new { name = "root" });
        Assert.True((await a.Namespace("users").Local.GetAsync<System.Text.Json.JsonElement>("principal:abc")).Found);
        Assert.Equal(0, (await StoreOf(a).StatsAsync()).Entries);
        var db = await RawAsync();
        var server = _raw!.GetServer(_raw.GetEndPoints()[0]);
        Assert.Empty(server.Keys(pattern: prefix + "*").ToList());
    }

    private static ICliCacheStore StoreOf(CliCache cache) => cache.Store;
}

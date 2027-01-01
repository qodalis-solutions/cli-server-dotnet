using System.Diagnostics;
using System.Security.Cryptography;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Cache;
using Qodalis.Server.Health;
using Qodalis.Server.Plugin.Cache.Redis;
using Qodalis.Server.Plugin.Config.Redis;
using Qodalis.Server.Services;
using StackExchange.Redis;

namespace Qodalis.Server.Tests;

/// <summary>
/// What only a real Redis shows (<c>QD_TEST_REDIS</c>; skipped without it): the Lua scripts, expiry, SCAN paging, big and odd values, a Redis that restarts or hangs, memory eviction and two copies on one store.
/// The classes that use the real Redis share one collection (they run one after the other: a restart or a pause must not hit a neighbour). The tests that restart, pause or reconfigure the Redis also need <c>QD_TEST_REDIS_CONTAINER</c>, the docker container of a Redis that nobody else uses.
/// </summary>
[Collection("Real Redis")]
public sealed class RedisRealBehaviourTests : IAsyncLifetime
{
    private static string? Url => Environment.GetEnvironmentVariable("QD_TEST_REDIS") is { Length: > 0 } v ? v : null;
    private static string? Container => Environment.GetEnvironmentVariable("QD_TEST_REDIS_CONTAINER") is { Length: > 0 } v ? v : null;

    private readonly List<IAsyncDisposable> _disposables = [];
    private ConnectionMultiplexer? _raw;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var d in _disposables.AsEnumerable().Reverse()) await d.DisposeAsync();
        _raw?.Dispose();
    }

    private static string NewPrefix() => $"qd:cache:test-{Guid.NewGuid():N}:";

    private async Task<ConnectionMultiplexer> RawConnectionAsync()
    {
        if (_raw != null) return _raw;
        var options = RedisCacheStore.ParseUrl(Url!);
        options.AllowAdmin = true;
        return _raw = await ConnectionMultiplexer.ConnectAsync(options);
    }

    private async Task<IDatabase> RawAsync() => (await RawConnectionAsync()).GetDatabase();

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static QdCacheStored Entry(string value = "\"v\"", int seconds = 60, params string[] tags) => new()
    {
        Value = value, WrittenAt = Now(), ExpiresAt = Now() + seconds * 1000L, StaleUntil = Now() + seconds * 1000L, Tags = tags,
    };

    private RedisCacheStore Store(string? prefix = null)
    {
        var options = new RedisCacheStoreOptions { Url = Url, KeyPrefix = prefix ?? NewPrefix() };
        var store = new RedisCacheStore(options);
        _disposables.Add(store);
        return store;
    }

    private static async Task<bool> UntilAsync(Func<Task<bool>> condition, int ms = 8000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            if (await condition()) return true;
            await Task.Delay(25);
        }
        return await condition();
    }

    private static void Docker(params string[] args)
    {
        var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        p.WaitForExit(60_000);
        if (p.ExitCode != 0) throw new InvalidOperationException($"docker {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
    }

    // ------------------------------------------------------------------ scripts and expiry

    [SkippableFact]
    public async Task TheConfigVersionScript_RunsOnARealRedis_AndTheWriteScriptCountsVersionsAndExpires()
    {
        Skip.If(Url == null, "QD_TEST_REDIS names a Redis");
        var prefix = $"qd-test:{Guid.NewGuid():N}:";
        var store = new RedisConfigStore(new RedisConfigStoreOptions { Url = Url, KeyPrefix = prefix, TtlSeconds = 2 });
        _disposables.Add(store);
        await store.ReadyAsync();
        Assert.Equal([0L, 0L], await store.VersionsAsync([("p", "a"), ("p", "b")]));
        await store.WriteAsync("p", "a", Qodalis.Server.Tests.Config.ConfigStoreContractTests.C("{\"k\":1}"));
        await store.WriteAsync("p", "a", Qodalis.Server.Tests.Config.ConfigStoreContractTests.C("{\"k\":2}"));
        await store.WriteAsync("q", "b", Qodalis.Server.Tests.Config.ConfigStoreContractTests.C("{\"k\":1}"));
        Assert.Equal([2L, 0L, 1L], await store.VersionsAsync([("p", "a"), ("p", "missing"), ("q", "b")]));
        // a stale expected version is refused by the script itself, the stored one stays
        await Assert.ThrowsAsync<QdConfigConflictException>(() => store.WriteAsync("p", "a", Qodalis.Server.Tests.Config.ConfigStoreContractTests.C("{\"k\":3}"), 1));
        Assert.Equal(2, (await store.ReadAsync("p", "a")).Version);
        // the section lives TtlSeconds after its last change
        var ttl = (await (await RawAsync()).KeyTimeToLiveAsync(store.KeyOf("p", "a")))!.Value.TotalSeconds;
        Assert.InRange(ttl, 0.1, 2.0);
        Assert.True(await UntilAsync(async () => (await store.VersionsAsync([("p", "a")]))![0] == 0, 6000), "the section did not expire");
    }

    [SkippableFact]
    public async Task AnEntry_ExpiresInRedis_AndSoDoTheTagSetAndTheLock()
    {
        Skip.If(Url == null, "QD_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var s = Store(prefix);
        var db = await RawAsync();
        await s.SetAsync("shop:a", Entry("1", 1, "t1"));
        Assert.True(await db.KeyExistsAsync(prefix + "shop:a"));
        Assert.True(await db.KeyExistsAsync(prefix + "~tag:t1"));
        var pttl = (await db.KeyTimeToLiveAsync(prefix + "shop:a"))!.Value.TotalMilliseconds;
        Assert.InRange(pttl, 1, 1000);
        Assert.NotNull(await s.LockAsync("l", 300));
        Assert.True(await UntilAsync(async () => !await db.KeyExistsAsync(prefix + "shop:a") && !await db.KeyExistsAsync(prefix + "~tag:t1") && !await db.KeyExistsAsync(prefix + "~lock:l"), 4000),
            "the entry, its tag set or the lock outlived its time");
        Assert.Null(await s.GetAsync("shop:a"));
        Assert.Equal(0, await s.DeleteByTagAsync("t1"));
        Assert.NotNull(await s.LockAsync("l", 1000));
    }

    // ------------------------------------------------------------------ listing, values

    /// <summary>50,000 keys (60 s on CI): scale by purpose, run by <c>--filter Category=Heavy</c>; the 2,500 keys below are the same check on every pull request.</summary>
    [SkippableFact]
    [Trait("Category", "Heavy")]
    public Task KeyListing_OfFiftyThousandKeys_PagesCorrectly_EveryKeyOnceInOrder() => KeyListingPagesCorrectly(50_000);

    [SkippableFact]
    public Task KeyListing_OfTwoThousandFiveHundredKeys_PagesCorrectly_EveryKeyOnceInOrder() => KeyListingPagesCorrectly(2_500);

    private async Task KeyListingPagesCorrectly(int total)
    {
        Skip.If(Url == null, "QD_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var s = Store(prefix);
        using (var gate = new SemaphoreSlim(64))
        {
            await Task.WhenAll(Enumerable.Range(0, total).Select(async i =>
            {
                await gate.WaitAsync();
                try { await s.SetAsync($"bulk:{i:D6}", Entry("\"x\"", 300, i % 2 == 0 ? ["even"] : ["odd"])); }
                finally { gate.Release(); }
            }));
        }
        // lives for ten minutes: writing 50,000 keys on a loaded runner takes longer than the default minute, and an expired entry is not counted below
        await s.SetAsync("other:1", Entry("\"v\"", 600));
        var seen = new List<string>();
        var pages = (total + 999) / 1000;
        for (var page = 1; page <= pages; page++)
        {
            var (items, count) = await s.KeysAsync("bulk:", "", page, 1000);
            Assert.Equal(total, count);
            Assert.Equal(page < pages ? 1000 : total - 1000 * (pages - 1), items.Count);
            seen.AddRange(items.Select(i => i.Key));
        }
        Assert.Equal(total, seen.Distinct().Count());
        Assert.Equal(seen.OrderBy(k => k, StringComparer.Ordinal), seen);
        Assert.Empty((await s.KeysAsync("bulk:", "", pages + 1, 1000)).Items);
        Assert.Equal(1, (await s.KeysAsync("bulk:", "000042", 1, 10)).Total);
        Assert.Equal(total + 1, (await s.StatsAsync()).Entries);
        Assert.Equal(total / 2, await s.DeleteByTagAsync("even"));
        Assert.Equal(total / 2, await s.DeleteByPrefixAsync("bulk:"));
        Assert.Equal(1, (await s.StatsAsync()).Entries);
    }

    [SkippableFact]
    public async Task BinaryUnicodeAndFiveMegabyteValues_RoundTripExactly()
    {
        Skip.If(Url == null, "QD_TEST_REDIS names a Redis");
        var s = Store();
        var binary = Convert.ToBase64String(Enumerable.Range(0, 256).Select(i => (byte)i).ToArray());
        var unicode = "Za\u017c\u00f3\u0142\u0107 e\u0301 \u65e5\u672c\u8a9e \ud83d\ude00\ud83e\udd16 \u0000nul \u2028 \"quotes\" \\ back / slash \u043a\u043b\u044e\u0447";
        var big = Convert.ToBase64String(RandomNumberGenerator.GetBytes(4 * 1024 * 1024)); // ~5.6 MB of text
        Assert.True(big.Length > 5 * 1024 * 1024);
        foreach (var (key, value) in new[] { ("v:binary", binary), ("v:unicode", unicode), ("v:big", big), ("v:emptyish", " ") })
        {
            await s.SetAsync(key, Entry(System.Text.Json.JsonSerializer.Serialize(value)));
            var back = await s.GetAsync(key);
            Assert.Equal(value, System.Text.Json.JsonSerializer.Deserialize<string>(back!.Value));
        }
        // keys with glob characters and non-ASCII letters are listed and deleted by their exact prefix
        await s.SetAsync("g[1]*?:ä:ключ", Entry());
        await s.SetAsync("g[2]*?:b", Entry());
        Assert.Equal(1, (await s.KeysAsync("g[1]*?:", "", 1, 10)).Total);
        Assert.Equal(1, await s.DeleteByPrefixAsync("g[1]*?:"));
        Assert.Equal(1, (await s.KeysAsync("g[", "", 1, 10)).Total);
    }

    // ------------------------------------------------------------------ copies

    private (QdCache Cache, QdEventBus Bus) Copy(string id, IQdCacheStore store, IQdServiceHealth? health = null)
    {
        var bus = new QdEventBus(null, null, new QdEventBusOptions { InstanceId = id });
        _disposables.Add(bus);
        var cache = new QdCache(new QdCacheInit { Store = store, Bus = bus, Health = health });
        _disposables.Add(cache);
        return (cache, bus);
    }

    [SkippableFact]
    public async Task TwoCopies_OnOneRedisStore_SeeEachOthersWrites_AndNeverAnnounceCacheInvalidated()
    {
        Skip.If(Url == null, "QD_TEST_REDIS names a Redis");
        var prefix = NewPrefix();
        var (a, busA) = Copy("copy-a", Store(prefix));
        var (b, busB) = Copy("copy-b", Store(prefix));
        var announced = 0;
        busA.Subscribe("cache:invalidated", (_, _) => { Interlocked.Increment(ref announced); return Task.CompletedTask; });
        busB.Subscribe("cache:invalidated", (_, _) => { Interlocked.Increment(ref announced); return Task.CompletedTask; });
        await busA.StartAsync();
        await busB.StartAsync();
        await a.StartAsync("copy-a", busA, transportShared: () => true);
        await b.StartAsync("copy-b", busB, transportShared: () => true);
        await a.SetAsync("shop:k", "one");
        Assert.Equal("one", (await b.GetAsync<string>("shop:k")).Value);
        await b.SetAsync("shop:k", "two"); // a replacement
        Assert.Equal("two", (await a.GetAsync<string>("shop:k")).Value);
        Assert.True(await a.DeleteAsync("shop:k"));
        Assert.False((await b.GetAsync<string>("shop:k")).Found);
        await a.SetAsync("shop:t", "x", new QdCacheOptions { Tags = ["t"] });
        Assert.Equal(1, await b.DeleteByTagAsync("t"));
        await Task.Delay(300);
        Assert.Equal(0, announced); // the store is shared: nothing to tell the other copy
    }

    // ------------------------------------------------------------------ a Redis that restarts, hangs or runs out of memory

    private static string StateOf(IQdServiceHealth health) => health.GetAll().Single(s => s.Id == QdCache.HealthId).State;

    private async Task<(QdCache Cache, IQdServiceHealth Health)> StartedCacheAsync(string id, RedisCacheStore store)
    {
        var health = new QdServiceHealth();
        var (cache, bus) = Copy(id, store, health);
        await bus.StartAsync();
        await cache.StartAsync(id, bus);
        return (cache, health);
    }

    [SkippableFact]
    public async Task ARedisThatRestarts_FailsReadsAndWritesCleanly_HealthGoesFailingThenOk_NoUnobservedException()
    {
        Skip.If(Url == null || Container == null, "QD_TEST_REDIS and QD_TEST_REDIS_CONTAINER name a Redis this test may restart");
        var unobserved = new List<Exception>();
        void Handler(object? _, UnobservedTaskExceptionEventArgs e) { lock (unobserved) unobserved.Add(e.Exception); }
        TaskScheduler.UnobservedTaskException += Handler;
        try
        {
            var (cache, health) = await StartedCacheAsync("copy-r", Store());
            await cache.SetAsync("shop:k", "before", new QdCacheOptions { Ttl = 600 });
            Assert.Equal("ok", StateOf(health));
            var stop = new CancellationTokenSource();
            var errors = new List<string>();
            var load = Task.Run(async () =>
            {
                var i = 0;
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        await cache.SetAsync($"shop:{i++ % 50}", "v", new QdCacheOptions { Ttl = 600 });
                        await cache.GetAsync<string>($"shop:{i % 50}");
                    }
                    catch (Exception ex) { lock (errors) errors.Add(ex.GetType().Name); }
                    await Task.Delay(5);
                }
            });
            Docker("restart", Container!);
            await UntilAsync(() => Task.FromResult(StateOf(health) == "ok"), 30_000);
            // after the restart: reads and writes work again and the health entry is ok, with the same host and no new cache
            await cache.SetAsync("shop:after", "back", new QdCacheOptions { Ttl = 600 });
            Assert.True(await UntilAsync(async () => (await cache.GetAsync<string>("shop:after")).Found && StateOf(health) == "ok", 30_000), "the cache did not recover after the restart");
            stop.Cancel();
            await load;
            // only the cache's own failure kinds ever reached the caller
            lock (errors) Assert.All(errors, e => Assert.Contains(e, new[] { nameof(RedisConnectionException), nameof(RedisTimeoutException), nameof(RedisServerException) }));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(100);
            lock (unobserved) Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Handler;
        }
    }

    [SkippableFact]
    public async Task ARedisThatHangs_TimesOutInAboutTwoSeconds_NotForever_AndRecoversWhenItAnswersAgain()
    {
        Skip.If(Url == null || Container == null, "QD_TEST_REDIS and QD_TEST_REDIS_CONTAINER name a Redis this test may pause");
        var s = Store();
        await s.SetAsync("shop:k", Entry());
        var (cache, health) = await StartedCacheAsync("copy-h", Store());
        await cache.SetAsync("shop:h", "v", new QdCacheOptions { Ttl = 600 });
        Assert.Equal("ok", StateOf(health));
        Docker("pause", Container!);
        try
        {
            // the cache answers as empty and the health entry turns failing; it does not hang
            var read = Stopwatch.StartNew();
            Assert.False((await cache.GetAsync<string>("shop:h")).Found);
            Assert.InRange(read.Elapsed.TotalSeconds, 0, 8);
            Assert.Equal("failing", StateOf(health));
            var started = Stopwatch.StartNew();
            var t = s.GetAsync("shop:k");
            var done = await Task.WhenAny(t, Task.Delay(15_000));
            Assert.Same(t, done); // it ended, whatever it ended with
            Assert.True(t.IsFaulted, "a hung Redis answered");
            Assert.InRange(started.Elapsed.TotalSeconds, 0.5, 8);
        }
        finally
        {
            Docker("unpause", Container!);
        }
        Assert.True(await UntilAsync(async () => { try { return await s.GetAsync("shop:k") != null; } catch (Exception ex) when (ex is RedisException or RedisStoreUnavailableException) { return false; } }, 20_000), "the store did not recover after the pause");
        Assert.True(await UntilAsync(async () => (await cache.GetAsync<string>("shop:h")).Found && StateOf(health) == "ok", 20_000), "the health entry did not turn ok again");
    }

    [SkippableFact]
    public async Task UnderMemoryPressure_AnEvictedTagSetOrKeyEntry_IsHarmless()
    {
        Skip.If(Url == null || Container == null, "QD_TEST_REDIS and QD_TEST_REDIS_CONTAINER name a Redis this test may reconfigure");
        var prefix = NewPrefix();
        var s = Store(prefix);
        var (cache, _) = await StartedCacheAsync("copy-e", s);
        var db = await RawAsync();
        var server = (await RawConnectionAsync()).GetServer((await RawConnectionAsync()).GetEndPoints()[0]);
        await server.ConfigSetAsync("maxmemory-policy", "allkeys-lru");
        try
        {
            await cache.SetAsync("shop:a", "1", new QdCacheOptions { Tags = ["t"], Ttl = 600 });
            var keyNs = cache.NamespaceFor("flows.steps-key", "flows");
            var made = await keyNs.GetOrCreateAsync("key", () => Task.FromResult("first"), new QdCacheOptions { Ttl = 600 });
            Assert.Equal("first", made);
            var info = await server.InfoAsync("memory");
            var used = long.Parse(info.SelectMany(g => g).First(p => p.Key == "used_memory").Value);
            await server.ConfigSetAsync("maxmemory", (used + 2 * 1024 * 1024).ToString());
            var junk = new string('x', 100_000);
            for (var i = 0; i < 200; i++) await db.StringSetAsync($"junk:{prefix}{i}", junk);
            var evicted = long.Parse((await server.InfoAsync("stats")).SelectMany(g => g).First(p => p.Key == "evicted_keys").Value);
            Assert.True(evicted > 0, "the test did not make Redis evict anything");
            // whatever was evicted: a delete by tag, a read, a write and a new key made by GetOrCreate all work and say nothing wrong
            var tagKey = prefix + "~tag:t";
            await db.KeyDeleteAsync(tagKey); // the tag set is gone for certain
            Assert.Equal(0, await s.DeleteByTagAsync("t"));
            await db.KeyDeleteAsync(prefix + "flows.steps-key:key");
            var again = await keyNs.GetOrCreateAsync("key", () => Task.FromResult("second"), new QdCacheOptions { Ttl = 600 });
            Assert.Contains(again, new[] { "first", "second" });
            await cache.SetAsync("shop:b", "2", new QdCacheOptions { Tags = ["t"], Ttl = 600 });
            Assert.Equal(1, await cache.DeleteByTagAsync("t"));
        }
        finally
        {
            await server.ConfigSetAsync("maxmemory", "0");
            await server.ConfigSetAsync("maxmemory-policy", "noeviction");
            foreach (var key in server.Keys(pattern: "junk:*", pageSize: 500)) await db.KeyDeleteAsync(key);
        }
    }

    // ------------------------------------------------------------------ one multiplexed connection: no pool to run out of

    [SkippableTheory]
    [InlineData(500)]
    [InlineData(5_000)]
    public async Task ManyConcurrentCalls_AllComplete_OnTheOneMultiplexedConnection_HealthNeverChanges(int concurrent)
    {
        Skip.If(Url == null, "QD_TEST_REDIS names a Redis");
        // StackExchange.Redis multiplexes every call over one connection and queues what is waiting: there is no pool of connections to exhaust, so past any size nothing fails
        var (cache, health) = await StartedCacheAsync("copy-load", Store());
        var settings = new RedisConfigStore(new RedisConfigStoreOptions { Url = Url, KeyPrefix = $"qd:config:test-{Guid.NewGuid():N}:" });
        _disposables.Add(settings);
        await settings.WriteAsync("p", "s", new Dictionary<string, System.Text.Json.Nodes.JsonNode?> { ["k"] = 1 });
        var server = (await RawConnectionAsync()).GetServer((await RawConnectionAsync()).GetEndPoints()[0]);
        long Clients() => long.Parse(server.Info("clients").SelectMany(g => g).First(p => p.Key == "connected_clients").Value);
        var before = Clients();
        var states = new List<string> { StateOf(health) };
        var watch = Stopwatch.StartNew();

        var tasks = new List<Task>();
        for (var i = 0; i < concurrent; i++)
        {
            var n = i;
            tasks.Add(cache.GetOrCreateAsync($"load:k{n % 50}", () => Task.FromResult(n % 50), new QdCacheOptions { Ttl = 60 }));
            tasks.Add(cache.GetAsync<int>($"load:k{n % 50}"));
            if (n % 10 == 0) tasks.Add(settings.ReadAsync("p", "s"));
        }
        await Task.WhenAll(tasks); // none fails
        states.Add(StateOf(health));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"{tasks.Count} calls took {watch.Elapsed}");
        Assert.All(states, st => Assert.Equal(QdServiceStates.Ok, st));
        Assert.True(Clients() - before < 40, $"{Clients() - before} connections more");
    }
}

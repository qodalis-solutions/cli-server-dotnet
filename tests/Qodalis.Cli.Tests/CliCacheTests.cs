using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The core cache over the memory store (contract sections 11 and 20.3).</summary>
public class CliCacheTests
{
    private sealed class Item
    {
        public int N { get; set; }
        public string Name { get; set; } = "";
    }

    private static CliCache Make(FakeTimeProvider? time = null, Action<MemoryCacheStoreOptions>? store = null, Action<CliCacheInit>? init = null, ICliEventBus? bus = null)
    {
        time ??= new FakeTimeProvider();
        var so = new MemoryCacheStoreOptions { Time = time };
        store?.Invoke(so);
        var i = new CliCacheInit { Store = new MemoryCacheStore(so), Time = time, Bus = bus };
        init?.Invoke(i);
        return new CliCache(i);
    }

    [Fact]
    public async Task ASetValue_IsReadBack_AsItsOwnCopy_AndNullIsAValue()
    {
        var cache = Make();
        await cache.SetAsync("a", new Item { N = 1, Name = "x" });
        await cache.SetAsync("nothing", null);
        var first = await cache.GetAsync<Item>("a");
        var second = await cache.GetAsync<Item>("a");
        Assert.True(first.Found);
        Assert.NotSame(first.Value, second.Value);
        Assert.Equal((1, "x"), (first.Value!.N, first.Value.Name));
        var none = await cache.GetAsync<Item>("nothing");
        Assert.True(none.Found);
        Assert.Null(none.Value);
        Assert.False((await cache.GetAsync<Item>("missing")).Found);
    }

    [Fact]
    public async Task TtlExpires_AndZeroOrLessIsNotStored()
    {
        var time = new FakeTimeProvider();
        var cache = Make(time);
        await cache.SetAsync("k", 1, new CliCacheOptions { Ttl = 10 });
        await cache.SetAsync("zero", 1, new CliCacheOptions { Ttl = 0 });
        time.Advance(TimeSpan.FromSeconds(9));
        Assert.True((await cache.GetAsync<int>("k")).Found);
        Assert.False((await cache.GetAsync<int>("zero")).Found);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.False((await cache.GetAsync<int>("k")).Found);
    }

    [Fact]
    public async Task ASlidingEntry_MovesItsExpiryOnEveryRead_ButNeverBeyondTtlFromTheWrite()
    {
        var time = new FakeTimeProvider();
        var cache = Make(time);
        await cache.SetAsync("s", "v", new CliCacheOptions { Ttl = 60, SlidingTtl = 20 });
        for (var i = 0; i < 2; i++)
        {
            time.Advance(TimeSpan.FromSeconds(15));
            Assert.True((await cache.GetAsync<string>("s")).Found, $"read {i}");
        }
        // 30 s in, last read moved it to 50 s; another read at 45 s moves it to 60 s (the hard end), not 65
        time.Advance(TimeSpan.FromSeconds(15));
        Assert.True((await cache.GetAsync<string>("s")).Found);
        time.Advance(TimeSpan.FromSeconds(14));
        Assert.True((await cache.GetAsync<string>("s")).Found);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.False((await cache.GetAsync<string>("s")).Found);
    }

    [Fact]
    public async Task TheMemoryStore_EvictsLeastRecentlyUsedFirst_ByEntriesAndByBytes_AndCountsEvictions()
    {
        var cache = Make(store: o => o.MaxEntries = 3);
        foreach (var k in new[] { "a:1", "b:1", "c:1" }) await cache.SetAsync(k, 1);
        await cache.GetAsync<int>("a:1"); // a is now the most recently used
        await cache.SetAsync("d:1", 1);
        Assert.False((await cache.GetAsync<int>("b:1")).Found);
        Assert.True((await cache.GetAsync<int>("a:1")).Found);
        var stats = await cache.StatisticsAsync();
        Assert.Equal(1, stats.Namespaces.Single(n => n.Name == "b").Evictions);

        var bytes = Make(store: o => o.MaxBytes = 100);
        await bytes.SetAsync("x:1", new string('a', 40));
        await bytes.SetAsync("y:1", new string('a', 40));
        await bytes.SetAsync("z:1", new string('a', 40));
        Assert.False((await bytes.GetAsync<string>("x:1")).Found);
        Assert.True((await bytes.GetAsync<string>("z:1")).Found);
    }

    [Fact]
    public async Task AFloodOfKeysInOneNamespace_DoesNotEvictAnotherNamespace_ItEvictsItsOwn()
    {
        var cache = Make(store: o => o.MaxEntries = 10);
        for (var i = 0; i < 3; i++) await cache.SetAsync($"keep:{i}", i);
        for (var i = 0; i < 100; i++) await cache.SetAsync($"flood:{i}", i);
        for (var i = 0; i < 3; i++) Assert.True((await cache.GetAsync<int>($"keep:{i}")).Found, $"keep:{i}");
        var stats = await cache.StatisticsAsync();
        Assert.True(stats.Namespaces.Single(n => n.Name == "flood").Entries <= 5);
    }

    [Fact]
    public async Task AnEntryOverTheLimit_IsNotStored_AndCounted()
    {
        var cache = Make(init: i => i.MaxEntryBytes = 50);
        await cache.SetAsync("big:1", new string('x', 100));
        await cache.SetAsync("big:2", "ok");
        Assert.False((await cache.GetAsync<string>("big:1")).Found);
        var stats = await cache.StatisticsAsync();
        Assert.Equal(1, stats.Namespaces.Single(n => n.Name == "big").Rejected);
    }

    [Fact]
    public async Task TagAndPrefixDeletes_AndViewsPrefixKeysAndTags()
    {
        var cache = Make();
        var users = cache.Namespace("users");
        await users.SetAsync("1", "a", new CliCacheOptions { Tags = ["u:1"] });
        await users.SetAsync("2", "b", new CliCacheOptions { Tags = ["u:2"] });
        await cache.SetAsync("other:1", "c");
        Assert.Equal(1, await users.DeleteByTagAsync("u:1"));
        Assert.False((await cache.GetAsync<string>("users:1")).Found);
        Assert.True((await users.GetAsync<string>("2")).Found);
        Assert.Equal(1, await users.DeleteByPrefixAsync(""));
        Assert.True((await cache.GetAsync<string>("other:1")).Found);
        Assert.Equal(1, await cache.DeleteByPrefixAsync("other:"));
    }

    [Fact]
    public async Task MoreThan16TagsOrABadKey_Throw_NothingIsCutSilently()
    {
        var cache = Make();
        await Assert.ThrowsAsync<ArgumentException>(() => cache.SetAsync("k", 1, new CliCacheOptions { Tags = Enumerable.Range(0, 17).Select(i => $"t{i}").ToList() }));
        await Assert.ThrowsAsync<ArgumentException>(() => cache.SetAsync("", 1));
        await Assert.ThrowsAsync<ArgumentException>(() => cache.SetAsync("tab\there", 1));
        await Assert.ThrowsAsync<ArgumentException>(() => cache.SetAsync("k", 1, new CliCacheOptions { Tags = ["bad\ntag"] }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.SetAsync("k", new Func<int>(() => 1)));
    }

    [Fact]
    public async Task GetOrCreate_RunsTheFactoryOnceForFiftyConcurrentCallers_EachGetsItsOwnCopy()
    {
        var cache = Make();
        var gate = new TaskCompletionSource();
        var runs = 0;
        var calls = Enumerable.Range(0, 50).Select(_ => cache.GetOrCreateAsync("one:key", async () =>
        {
            Interlocked.Increment(ref runs);
            await gate.Task;
            return new Item { N = 7 };
        })).ToList();
        await Task.Delay(100);
        gate.SetResult();
        var results = await Task.WhenAll(calls);
        Assert.Equal(1, runs);
        Assert.Equal(50, results.Select(r => r).Distinct().Count());
        Assert.All(results, r => Assert.Equal(7, r.N));
        var stats = await cache.StatisticsAsync();
        Assert.Equal(1, stats.Namespaces.Single(n => n.Name == "one").FactoryCount);
    }

    [Fact]
    public async Task ACallerThatComesAfterADelete_DoesNotJoinAFlightStartedBefore()
    {
        var cache = Make();
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        var old = cache.GetOrCreateAsync("one:key", async () =>
        {
            entered.TrySetResult();
            await gate.Task;
            return new Item { N = 1 };
        });
        await entered.Task;
        await cache.DeleteAsync("one:other"); // a delete in the namespace: what the flight reads may be what it removed
        var fresh = await cache.GetOrCreateAsync("one:key", () => Task.FromResult(new Item { N = 2 }));
        gate.SetResult();
        Assert.Equal(2, fresh.N);
        Assert.Equal(1, (await old).N);
        // and the old flight did not store its stale value over the new one
        Assert.Equal(2, (await cache.GetAsync<Item>("one:key")).Value!.N);
    }

    [Fact]
    public async Task AFactoryThatThrows_CachesNothing_AndEveryWaitingCallerGetsTheError()
    {
        var cache = Make();
        var gate = new TaskCompletionSource();
        var calls = Enumerable.Range(0, 5).Select(_ => cache.GetOrCreateAsync<int>("err:key", async () =>
        {
            await gate.Task;
            throw new InvalidOperationException("boom");
        })).ToList();
        await Task.Delay(50);
        gate.SetResult();
        foreach (var c in calls) Assert.Equal("boom", (await Assert.ThrowsAsync<InvalidOperationException>(() => c)).Message);
        Assert.False((await cache.GetAsync<int>("err:key")).Found);
        Assert.Equal(7, await cache.GetOrCreateAsync("err:key", () => Task.FromResult(7)));
    }

    [Fact]
    public async Task AFactoryThatDoesNotFinishInTime_FailsItsCallers_AndFreesTheKey()
    {
        var time = new FakeTimeProvider();
        var cache = Make(time);
        var never = new TaskCompletionSource<int>();
        var call = cache.GetOrCreateAsync("slow:key", () => never.Task, new CliCacheOptions { FactoryTimeout = 5 });
        // the factory's timer must exist before the clock moves, or the clock moves past a timer that is created later and nothing wakes it
        for (var i = 0; i < 1000 && time.ActiveTimers == 0; i++) await Task.Delay(10);
        Assert.True(time.ActiveTimers > 0, "the factory timer was never created");
        time.Advance(TimeSpan.FromSeconds(6));
        await Assert.ThrowsAsync<TimeoutException>(() => call).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(3, await cache.GetOrCreateAsync("slow:key", () => Task.FromResult(3)));
    }

    [Fact]
    public async Task StaleWhileRevalidate_AnswersTheOldValueAtOnce_RefreshesOnce_AndAFailedRefreshWaits30Seconds()
    {
        var time = new FakeTimeProvider();
        var cache = Make(time);
        var version = 0;
        var options = new CliCacheOptions { Ttl = 10, StaleWhileRevalidate = 300 };
        Assert.Equal(1, await cache.GetOrCreateAsync("swr:k", () => Task.FromResult(++version), options));
        time.Advance(TimeSpan.FromSeconds(11));
        var gate = new TaskCompletionSource();
        var runs = 0;
        Task<int> Factory() => Task.Run(async () =>
        {
            Interlocked.Increment(ref runs);
            await gate.Task;
            return 2;
        });
        // two callers in the window: both get the old value at once, one refresh runs
        Assert.Equal(1, await cache.GetOrCreateAsync("swr:k", Factory, options));
        Assert.Equal(1, await cache.GetOrCreateAsync("swr:k", Factory, options));
        await UntilAsync(() => Volatile.Read(ref runs) >= 1);
        Assert.Equal(1, Volatile.Read(ref runs)); // the second caller found the refresh registered already (that happens before it answers)
        gate.SetResult();
        await UntilAsync(() => cache.RefreshesRunning == 0);
        Assert.Equal(2, await cache.GetOrCreateAsync("swr:k", Factory, options));

        // a failed refresh keeps the old value and is not tried for 30 seconds
        time.Advance(TimeSpan.FromSeconds(11));
        var attempts = 0;
        Task<int> Failing() { Interlocked.Increment(ref attempts); throw new InvalidOperationException("down"); }
        Assert.Equal(2, await cache.GetOrCreateAsync("swr:k", Failing, options));
        await UntilAsync(() => Volatile.Read(ref attempts) == 1 && cache.RefreshesRunning == 0);
        Assert.Equal(2, await cache.GetOrCreateAsync("swr:k", Failing, options));
        Assert.Equal(1, Volatile.Read(ref attempts)); // inside the 30 seconds nothing starts
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(2, await cache.GetOrCreateAsync("swr:k", Failing, options));
        await UntilAsync(() => Volatile.Read(ref attempts) == 2 && cache.RefreshesRunning == 0);
        Assert.Equal(2, Volatile.Read(ref attempts));
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), "the condition was not met in 10 seconds");
    }

    /// <summary>The controlled race of contract 20.1: a value read before an invalidation is not stored after it.</summary>
    [Theory]
    [InlineData("delete")]
    [InlineData("tag")]
    [InlineData("prefix")]
    public async Task AValueReadBeforeAnInvalidation_IsReturnedButNotStoredAfterIt(string how)
    {
        var cache = Make();
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var call = cache.GetOrCreateAsync("principal:s1", async () =>
        {
            started.SetResult();
            await release.Task; // the old principal was resolved before this point
            return "old";
        }, new CliCacheOptions { Tags = ["principal:user:1"] });
        await started.Task;
        // the session is kicked while the factory is still resolving
        switch (how)
        {
            case "delete": await cache.DeleteAsync("principal:s1"); break;
            case "tag": await cache.DeleteByTagAsync("principal:user:1"); break;
            default: await cache.DeleteByPrefixAsync("principal:"); break;
        }
        release.SetResult();
        Assert.Equal("old", await call);
        Assert.False((await cache.GetAsync<string>("principal:s1")).Found);
    }

    [Fact]
    public async Task ADeleteInAnotherNamespace_DoesNotStopAValueFromBeingStored()
    {
        var cache = Make();
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var call = cache.GetOrCreateAsync("a:k", async () => { started.SetResult(); await release.Task; return 1; });
        await started.Task;
        await cache.DeleteAsync("b:k");
        release.SetResult();
        await call;
        Assert.True((await cache.GetAsync<int>("a:k")).Found);
    }

    private sealed class ThrowingStore : ICliCacheStore
    {
        public string Name => "failing";
        public bool Shared => false;
        public bool Lists => false;
        public CliCacheLimits? Limits => null;
        public Action<string>? EvictionListener { get; set; }
        public Task<CliCacheStored?> GetAsync(string key, CancellationToken ct = default) => throw new IOException("store down");
        public Task SetAsync(string key, CliCacheStored entry, CancellationToken ct = default) => throw new IOException("store down");
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => throw new IOException("store down");
        public Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default) => throw new IOException("store down");
        public Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default) => throw new IOException("store down");
        public Task<(IReadOnlyList<CliCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default) => throw new IOException("store down");
        public Task<CliCacheStoreStats> StatsAsync(CancellationToken ct = default) => throw new IOException("store down");
    }

    [Fact]
    public async Task AFailingStore_BehavesAsEmpty_NeverThrows_AndReportsTheHealthEntry()
    {
        var health = new Qodalis.Cli.Health.CliServiceHealth();
        var cache = new CliCache(new CliCacheInit { Store = new ThrowingStore(), Health = health });
        Assert.False((await cache.GetAsync<int>("a:b")).Found);
        await cache.SetAsync("a:b", 1);
        Assert.False(await cache.DeleteAsync("a:b"));
        Assert.Equal(0, await cache.DeleteByTagAsync("t"));
        Assert.Equal(9, await cache.GetOrCreateAsync("a:b", () => Task.FromResult(9)));
        Assert.Equal("failing", (await cache.StatisticsAsync()).Backend);
        Assert.Contains(health.GetAll(), s => s.Id == "cache" && s.State == CliServiceStates.Failing);
    }

    [Fact]
    public async Task TheLocalCache_IsProcessMemory_IsItsOwnStore_AndAClearOfMainDoesNotTouchIt()
    {
        var cache = Make();
        await cache.Namespace("users").Local.SetAsync("p:1", "x");
        Assert.False((await cache.GetAsync<string>("users:p:1")).Found);
        Assert.True((await cache.Namespace("users").Local.GetAsync<string>("p:1")).Found);
        // the local cache is a store of its own now (contract 24.1): no suffix, its numbers under its own id
        var stats = await cache.StatisticsAsync();
        Assert.DoesNotContain(stats.Namespaces, n => n.Name.EndsWith("(local)"));
        Assert.Equal(1, stats.Stores.Single(s => s.Id == "local").Entries);
        Assert.Contains((await cache.StatisticsAsync("local")).Namespaces, n => n.Name == "users" && n.Entries == 1);
        Assert.Equal(0, await cache.ClearAllAsync());
        Assert.True((await cache.Namespace("users").Local.GetAsync<string>("p:1")).Found);
        Assert.Equal(1, await cache.ClearAllInAsync("local"));
        Assert.False((await cache.Namespace("users").Local.GetAsync<string>("p:1")).Found);
    }

    [Fact]
    public void ANamespaceHasOneOwner_ASecondOneIsAMountErrorNamingBoth()
    {
        var cache = Make();
        cache.NamespaceFor("shop", "shop");
        cache.NamespaceFor("shop", "shop");
        var error = Assert.Throws<InvalidOperationException>(() => cache.NamespaceFor("shop", "anyone-shop"));
        Assert.Contains("shop", error.Message);
        Assert.Contains("anyone-shop", error.Message);
    }

    [Fact]
    public async Task InvalidateOn_DeletesTheTagsAnEventNames_OfItsViewOnly()
    {
        await using var bus = new CliEventBus(null, null);
        var cache = Make(bus: bus);
        var content = cache.Namespace("content");
        await content.SetAsync("a", 1, new CliCacheOptions { Tags = ["article:1"] });
        await cache.SetAsync("other:a", 2, new CliCacheOptions { Tags = ["article:1"] });
        using var subscription = content.InvalidateOn("content:changed", e => [$"article:{e.Data["id"]}"]);
        await bus.PublishAsync("content:changed", new { id = 1 });
        await Task.Delay(100);
        Assert.False((await content.GetAsync<int>("a")).Found);
        Assert.True((await cache.GetAsync<int>("other:a")).Found);
    }

    [Fact]
    public void TheCacheKeyVectors_ValidAndInvalidKeys_AndTheirNamespace()
    {
        var section = (JsonObject)EventsVectors.Load()["cacheKeys"]!;
        foreach (var c in (JsonArray)section["valid"]!)
        {
            var key = (string)EventsVectors.Expand(c!["key"])!.AsValue().GetValue<string>();
            Assert.Null(CliCacheLimitsAndNames.KeyProblem(key));
            Assert.Equal((string)c["namespace"]!, CliCacheLimitsAndNames.NamespaceOf(key));
        }
        foreach (var k in (JsonArray)section["invalid"]!) Assert.NotNull(CliCacheLimitsAndNames.KeyProblem(EventsVectors.Expand(k)!.AsValue().GetValue<string>()));
    }
}

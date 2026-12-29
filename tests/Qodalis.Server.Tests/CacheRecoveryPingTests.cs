using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Cache;
using Qodalis.Server.Health;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>Contract 40, health: while the cache store fails, it is pinged every 5 seconds until it answers, so an idle server's <c>cache</c> entry turns ok by itself; the pings stop with the cache.</summary>
public sealed class CacheRecoveryPingTests
{
    private sealed class DownableStore : IQdCacheStore
    {
        private readonly MemoryCacheStore _memory = new();
        public volatile bool Up = true;
        public int Pings;
        public string Name => "redis";
        public bool Shared => false;
        public bool Lists => true;
        public QdCacheLimits? Limits => null;
        public Action<string>? EvictionListener { get => _memory.EvictionListener; set => _memory.EvictionListener = value; }
        public bool CanLock => false;
        private void Check() { if (!Up) throw new IOException("redis down"); }
        public Task<QdCacheStored?> GetAsync(string key, CancellationToken ct = default) { Check(); return _memory.GetAsync(key, ct); }
        public Task SetAsync(string key, QdCacheStored entry, CancellationToken ct = default) { Check(); return _memory.SetAsync(key, entry, ct); }
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) { Check(); return _memory.DeleteAsync(key, ct); }
        public Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default) => _memory.DeleteByTagAsync(tag, quiet, ct);
        public Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default) => _memory.DeleteByPrefixAsync(prefix, quiet, ct);
        public Task<(IReadOnlyList<QdCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default) => _memory.KeysAsync(prefix, q, page, size, ct);
        public Task<QdCacheStoreStats> StatsAsync(CancellationToken ct = default) => _memory.StatsAsync(ct);
        public Task<Func<Task>?> LockAsync(string key, int milliseconds, CancellationToken ct = default) => Task.FromResult<Func<Task>?>(null);
        public Task PingAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref Pings);
            Check();
            return Task.CompletedTask;
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        var end = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, what);
            await Task.Delay(10);
        }
    }

    private static string State(QdServiceHealth health) => health.GetAll().Single(s => s.Id == QdCache.HealthId).State;

    [Fact]
    public async Task AnIdleCacheThatFailed_PingsEveryFiveSeconds_UntilTheStoreAnswers_ThenTurnsOk()
    {
        var time = new FakeTimeProvider();
        var store = new DownableStore();
        var health = new QdServiceHealth();
        await using var cache = new QdCache(new QdCacheInit { Store = store, Health = health, Time = time });
        store.Up = false;
        await cache.SetAsync("a:k", "v"); // the write fails: failing
        Assert.Equal(QdServiceStates.Failing, State(health));
        var before = store.Pings;

        time.Advance(TimeSpan.FromMilliseconds(4900));
        Assert.Equal(before, store.Pings);
        time.Advance(TimeSpan.FromMilliseconds(200));
        await UntilAsync(() => store.Pings == before + 1, "no ping after five seconds");
        Assert.Equal(QdServiceStates.Failing, State(health)); // it did not answer

        time.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(() => store.Pings == before + 2, "no second ping five seconds later");
        store.Up = true;
        time.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(() => State(health) == QdServiceStates.Ok, "the entry did not turn ok after the store answered a ping");
        await UntilAsync(() => time.ActiveTimers == 0, "the ping timer stayed armed after recovery");
        var settled = store.Pings;
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(settled, store.Pings);
    }

    [Fact]
    public async Task ThePings_StopWithTheCache_NoTimerIsLeftAndNothingPingsAfter()
    {
        var time = new FakeTimeProvider();
        var store = new DownableStore();
        var health = new QdServiceHealth();
        var cache = new QdCache(new QdCacheInit { Store = store, Health = health, Time = time });
        store.Up = false;
        await cache.SetAsync("a:k", "v");
        Assert.Equal(QdServiceStates.Failing, State(health));
        Assert.Equal(1, time.ActiveTimers);
        await cache.StopAsync();
        Assert.Equal(0, time.ActiveTimers);
        var pings = store.Pings;
        time.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(100);
        Assert.Equal(pings, store.Pings);
        // A failure after the stop starts nothing
        await cache.SetAsync("a:k2", "v");
        Assert.Equal(0, time.ActiveTimers);
    }

    [Fact]
    public async Task ACacheWhoseStoreDidNotAnswerAtStart_RecoversByItself_WithoutAnyCall()
    {
        var time = new FakeTimeProvider();
        var store = new DownableStore { Up = false };
        var health = new QdServiceHealth();
        await using var cache = new QdCache(new QdCacheInit { Store = store, Health = health, Time = time });
        await using var bus = new QdEventBus();
        await cache.StartAsync("copy-a", bus);
        Assert.Equal(QdServiceStates.Failing, State(health));
        store.Up = true;
        time.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(() => State(health) == QdServiceStates.Ok, "an idle server did not recover");
    }
}

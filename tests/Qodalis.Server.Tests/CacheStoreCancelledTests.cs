using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Cache;

namespace Qodalis.Server.Tests;

/// <summary>
/// A store call that ends with a cancellation nobody asked for (StackExchange.Redis completes the commands waiting for a Redis that hangs or reconnects with a
/// <see cref="TaskCanceledException"/>) is a store that failed: the cache answers as empty, never throws it at the caller (found under load: a request answered 500 while Redis was paused).
/// </summary>
public sealed class CacheStoreCancelledTests
{
    private sealed class CancellingStore(IQdCacheStore inner) : IQdCacheStore
    {
        public string Name => "cancelling";
        public bool Shared => true;
        public bool Lists => inner.Lists;
        public QdCacheLimits? Limits => inner.Limits;
        public Action<string>? EvictionListener { get => inner.EvictionListener; set => inner.EvictionListener = value; }
        public bool CanLock => true;
        public Task<QdCacheStored?> GetAsync(string key, CancellationToken ct = default) => throw new TaskCanceledException();
        public Task SetAsync(string key, QdCacheStored entry, CancellationToken ct = default) => throw new TaskCanceledException();
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => throw new TaskCanceledException();
        public Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default) => throw new TaskCanceledException();
        public Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default) => throw new TaskCanceledException();
        public Task<(IReadOnlyList<QdCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default) => throw new TaskCanceledException();
        public Task<QdCacheStoreStats> StatsAsync(CancellationToken ct = default) => throw new TaskCanceledException();
        public Task<Func<Task>?> LockAsync(string key, int milliseconds, CancellationToken ct = default) => throw new TaskCanceledException();
    }

    private static QdCache Cache() => new(new QdCacheInit { Store = new CancellingStore(new MemoryCacheStore()) });

    [Fact]
    public async Task EveryOperation_OnAStoreThatEndsCancelled_AnswersAsEmpty_AndNeverThrows()
    {
        var cache = Cache();
        Assert.False((await cache.GetAsync<string>("shop:k")).Found);
        await cache.SetAsync("shop:k", "v");
        Assert.False(await cache.DeleteAsync("shop:k"));
        Assert.Equal(0, await cache.DeleteByTagAsync("t"));
        Assert.Equal(0, await cache.DeleteByPrefixAsync("shop:"));
    }

    [Fact]
    public async Task GetOrCreate_OnAStoreThatEndsCancelled_RunsTheFactory_AndServesTheCallerUncached()
    {
        var cache = Cache();
        var runs = 0;
        Assert.Equal("made", await cache.GetOrCreateAsync("shop:k", () => { runs++; return Task.FromResult("made"); }));
        Assert.Equal(1, runs);
    }
}

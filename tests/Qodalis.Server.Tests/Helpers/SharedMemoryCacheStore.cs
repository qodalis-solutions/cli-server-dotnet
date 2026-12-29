using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Cache;

namespace Qodalis.Server.Tests.Helpers;

/// <summary>A memory store that says it is shared (what the Redis store is): several caches over one instance see the same entries, and the cache service leaves its deletes to it.</summary>
internal sealed class SharedMemoryCacheStore(TimeProvider? time = null, bool locks = false) : IQdCacheStore
{
    private readonly MemoryCacheStore _inner = new(new MemoryCacheStoreOptions { Time = time ?? TimeProvider.System });
    private readonly Dictionary<string, (DateTimeOffset Until, object Token)> _held = new(StringComparer.Ordinal);

    /// <summary>The lock times asked for, in milliseconds (what a test reads to check how long a lock is held for).</summary>
    public List<int> LockRequests { get; } = [];

    /// <summary>The keys deleted one by one.</summary>
    public List<string> Deleted { get; } = [];

    /// <summary>The cross-copy lock a Redis store has (when asked for): one holder at a time, released or expired.</summary>
    public bool CanLock => locks;

    public Task<Func<Task>?> LockAsync(string key, int milliseconds, CancellationToken ct = default)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        lock (_held)
        {
            LockRequests.Add(milliseconds);
            if (_held.TryGetValue(key, out var current) && current.Until > now) return Task.FromResult<Func<Task>?>(null);
            var token = new object();
            _held[key] = (now.AddMilliseconds(milliseconds), token);
            return Task.FromResult<Func<Task>?>(() =>
            {
                lock (_held)
                {
                    if (_held.TryGetValue(key, out var held) && ReferenceEquals(held.Token, token)) _held.Remove(key);
                }
                return Task.CompletedTask;
            });
        }
    }

    public string Name => "redis";
    public bool Shared => true;
    public bool Lists => true;
    public QdCacheLimits? Limits => null;
    public Action<string>? EvictionListener { get => _inner.EvictionListener; set => _inner.EvictionListener = value; }
    public Task<QdCacheStored?> GetAsync(string key, CancellationToken ct = default) => _inner.GetAsync(key, ct);
    public Task SetAsync(string key, QdCacheStored entry, CancellationToken ct = default) => _inner.SetAsync(key, entry, ct);
    public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        lock (_held) Deleted.Add(key);
        return _inner.DeleteAsync(key, ct);
    }
    public Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default) => _inner.DeleteByTagAsync(tag, quiet, ct);
    public Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default) => _inner.DeleteByPrefixAsync(prefix, quiet, ct);
    public Task<(IReadOnlyList<QdCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default) => _inner.KeysAsync(prefix, q, page, size, ct);
    public Task<QdCacheStoreStats> StatsAsync(CancellationToken ct = default) => _inner.StatsAsync(ct);
}

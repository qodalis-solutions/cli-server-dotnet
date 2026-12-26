using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Cache;

namespace Qodalis.Cli.Tests.Helpers;

/// <summary>A memory store that says it is shared (what the Redis store is): several caches over one instance see the same entries, and the cache service leaves its deletes to it.</summary>
internal sealed class SharedMemoryCacheStore(TimeProvider? time = null) : ICliCacheStore
{
    private readonly MemoryCacheStore _inner = new(new MemoryCacheStoreOptions { Time = time ?? TimeProvider.System });
    public string Name => "redis";
    public bool Shared => true;
    public bool Lists => true;
    public CliCacheLimits? Limits => null;
    public Action<string>? EvictionListener { get => _inner.EvictionListener; set => _inner.EvictionListener = value; }
    public Task<CliCacheStored?> GetAsync(string key, CancellationToken ct = default) => _inner.GetAsync(key, ct);
    public Task SetAsync(string key, CliCacheStored entry, CancellationToken ct = default) => _inner.SetAsync(key, entry, ct);
    public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => _inner.DeleteAsync(key, ct);
    public Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default) => _inner.DeleteByTagAsync(tag, quiet, ct);
    public Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default) => _inner.DeleteByPrefixAsync(prefix, quiet, ct);
    public Task<(IReadOnlyList<CliCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default) => _inner.KeysAsync(prefix, q, page, size, ct);
    public Task<CliCacheStoreStats> StatsAsync(CancellationToken ct = default) => _inner.StatsAsync(ct);
}

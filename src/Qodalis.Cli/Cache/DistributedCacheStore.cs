using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Cache;

namespace Qodalis.Cli.Cache;

/// <summary>
/// The cache store over the host's <see cref="IDistributedCache"/> (name <c>distributed</c>): the entries are shared by every copy that shares the distributed cache (Redis, SQL Server, ...), with only
/// what that interface can do. Tags and prefixes are versions: an entry records the version of each of its tags when it is written, and a delete by tag moves the version, so the entry no longer reads;
/// a delete by prefix records the prefix and the time, and an entry written before that time under it no longer reads. Counts of deleted entries are not known (they answer 0), the keys cannot be
/// listed (<see cref="Lists"/> is false), the sizes are not known, and there is no lock: two copies may both run a factory.
/// </summary>
public sealed class DistributedCacheStore(IDistributedCache cache, TimeProvider? time = null, string? deploymentId = null) : ICliCacheStore
{
    // Deployments that share one distributed cache keep to their own keys: the deployment id is part of every key (contract 22)
    private readonly string _root = $"qcache:{(string.IsNullOrEmpty(deploymentId) ? "default" : deploymentId)}:";
    private string EntryPrefix => _root + "e:";
    private string TagPrefix => _root + "t:";
    private string PrefixesKey => _root + "prefixes";
    private const int MaxPrefixes = 200;
    private static readonly TimeSpan PrefixMemory = TimeSpan.FromDays(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _prefixGate = new(1, 1);

    private sealed class Kept
    {
        public CliCacheStored Entry { get; set; } = new() { Value = "" };
        public Dictionary<string, string> TagVersions { get; set; } = [];
    }

    private sealed record DeletedPrefix(string Prefix, long At);

    public string Name => "distributed";
    public bool Shared => true;
    public bool Lists => false;
    public CliCacheLimits? Limits => null;
    public Action<string>? EvictionListener { get; set; }

    private long Now => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private async Task<string> TagVersionAsync(string tag, CancellationToken ct) => await cache.GetStringAsync(TagPrefix + tag, ct) ?? "0";

    private async Task<List<DeletedPrefix>> DeletedPrefixesAsync(CancellationToken ct)
    {
        var text = await cache.GetStringAsync(PrefixesKey, ct);
        return text == null ? [] : JsonSerializer.Deserialize<List<DeletedPrefix>>(text, Json) ?? [];
    }

    public async Task<CliCacheStored?> GetAsync(string key, CancellationToken ct = default)
    {
        var bytes = await cache.GetAsync(EntryPrefix + key, ct);
        if (bytes == null) return null;
        var kept = JsonSerializer.Deserialize<Kept>(bytes, Json);
        if (kept == null || Now >= kept.Entry.StaleUntil) return null;
        foreach (var (tag, version) in kept.TagVersions)
            if (await TagVersionAsync(tag, ct) != version) return null;
        foreach (var deleted in await DeletedPrefixesAsync(ct))
            if (kept.Entry.WrittenAt <= deleted.At && key.StartsWith(deleted.Prefix, StringComparison.Ordinal)) return null;
        return kept.Entry;
    }

    public async Task SetAsync(string key, CliCacheStored entry, CancellationToken ct = default)
    {
        var kept = new Kept { Entry = entry };
        foreach (var tag in entry.Tags.Distinct()) kept.TagVersions[tag] = await TagVersionAsync(tag, ct);
        await cache.SetAsync(EntryPrefix + key, JsonSerializer.SerializeToUtf8Bytes(kept, Json),
            new DistributedCacheEntryOptions { AbsoluteExpiration = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(entry.StaleUntil, Now + 1)) }, ct);
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        var existed = await GetAsync(key, ct) != null;
        await cache.RemoveAsync(EntryPrefix + key, ct);
        return existed;
    }

    public async Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default)
    {
        // A new version no entry holds: every entry written with the tag stops reading (they expire on their own)
        await cache.SetStringAsync(TagPrefix + tag, Guid.NewGuid().ToString("N"), new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = PrefixMemory * 7 }, ct);
        return 0;
    }

    public async Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default)
    {
        await _prefixGate.WaitAsync(ct);
        try
        {
            var now = Now;
            var list = (await DeletedPrefixesAsync(ct)).Where(p => now - p.At < PrefixMemory.TotalMilliseconds).ToList();
            list.Add(new DeletedPrefix(prefix, now));
            if (list.Count > MaxPrefixes) list = list[^MaxPrefixes..];
            await cache.SetStringAsync(PrefixesKey, JsonSerializer.Serialize(list, Json), new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = PrefixMemory * 2 }, ct);
        }
        finally
        {
            _prefixGate.Release();
        }
        return 0;
    }

    public Task<(IReadOnlyList<CliCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default) =>
        Task.FromResult<(IReadOnlyList<CliCacheKeyInfo>, int)>(([], 0));

    public Task<CliCacheStoreStats> StatsAsync(CancellationToken ct = default) => Task.FromResult(new CliCacheStoreStats(0, 0, []));
}

/// <summary>Mounts the cache over the host's <see cref="IDistributedCache"/>.</summary>
public static class CliDistributedCacheExtensions
{
    /// <summary>The server's cache store is <see cref="DistributedCacheStore"/> over the <see cref="IDistributedCache"/> the host registered (<c>QCLI_CACHE_BACKEND=distributed</c> then requires this).</summary>
    public static IServiceCollection AddCliCacheOverDistributedCache(this IServiceCollection services) =>
        services.AddCliCacheStore(sp => new DistributedCacheStore(sp.GetRequiredService<IDistributedCache>(), sp.GetService<TimeProvider>(), sp.GetService<Qodalis.Cli.Security.CliServerOptions>()?.ResolveDeploymentId()));
}

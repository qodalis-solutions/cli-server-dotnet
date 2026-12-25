using System.Collections.Concurrent;
using System.Text.Json;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Cache;

namespace Qodalis.Cli.Plugin.Cache.Redis;

/// <summary>
/// Mode <c>hybrid</c> (contract 11.1 and 20.4): a memory store in front (2,000 entries, each at most 30 seconds there) and Redis behind. Reads try memory, then Redis (filling memory,
/// unless a delete happened while the read was in flight). A delete drops this copy's memory first, then Redis, then announces: the event <c>cache:invalidated</c>
/// <c>{ origin, keys?, tags?, prefixes? }</c> (internal, never in the history) tells every other copy to drop those from its memory. Announced are deletes and writes that replaced an
/// entry, never a new key, and never a delete that answers an event every copy received. When Redis refuses a delete, the keys, tags or prefixes stay pending: reads of them miss, the
/// delete is retried with backoff until it succeeds, and the announcement goes out all the same with <c>pending: true</c>: a copy that receives it treats those targets as missing for 60 seconds or until the retrying copy announces them again without <c>pending</c>. With the memory event transport other copies learn nothing and their memory is stale for
/// 30 seconds at most.
/// </summary>
public sealed class HybridCacheStore : ICliCacheStore, ICliTwoLevelCacheStore, IAsyncDisposable
{
    private long _memoryHits, _memoryMisses;

    /// <inheritdoc />
    public ICliCacheStore Memory => _front;

    /// <inheritdoc />
    public long MemoryHits => Interlocked.Read(ref _memoryHits);

    /// <inheritdoc />
    public long MemoryMisses => Interlocked.Read(ref _memoryMisses);

    public const int FrontEntries = 2000;
    public const int FrontSeconds = 30;

    /// <summary>How long another copy's refused Redis delete is treated as missing here (contract 25), unless a follow-up announcement without <c>pending</c> comes first.</summary>
    public const int RemotePendingSeconds = 60;

    /// <summary>Waits between the retries of a delete Redis refused (the last one repeats).</summary>
    public static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    private readonly RedisCacheStore _back;
    private readonly ICliCacheStore _front;
    private readonly TimeProvider _time;
    private readonly TimeSpan[] _retry;
    private readonly object _pendingLock = new();
    private readonly HashSet<string> _pendingKeys = [], _pendingTags = [], _pendingPrefixes = [];

    /// <summary>What another copy announced as still in Redis (its delete was refused): reads of it miss here too until then (<see cref="FrontSeconds"/> seconds, or the copy's retry).</summary>
    private readonly Dictionary<string, long> _remoteKeys = [], _remoteTags = [], _remotePrefixes = [];
    private ICliEventBus? _bus;
    private string _instanceId = "";
    private IDisposable? _subscription;
    private long _drops;
    private ITimer? _retryTimer;
    private int _attempts;

    public HybridCacheStore(RedisCacheStore back, ICliCacheStore front, TimeProvider? time = null, TimeSpan[]? retry = null)
    {
        _back = back;
        _front = front;
        _time = time ?? TimeProvider.System;
        _retry = retry ?? RetryDelays;
    }

    public string Name => "hybrid";
    public bool Shared => true;
    public bool Lists => true;
    public CliCacheLimits? Limits => null;
    public Action<string>? EvictionListener { get; set; }
    public bool CanLock => true;

    public async Task StartAsync(CliCacheStoreHost host, CancellationToken ct = default)
    {
        _bus = host.Bus;
        _instanceId = host.InstanceId;
        await _front.StartAsync(host, ct);
        _subscription = host.Bus.Subscribe(CliCacheLimitsAndNames.InvalidatedEvent, async (e, _) =>
        {
            if (e.Data.TryGetValue("origin", out var origin) && origin as string == _instanceId) return;
            Interlocked.Increment(ref _drops);
            foreach (var key in List(e.Data, "keys")) await _front.DeleteAsync(key);
            foreach (var tag in List(e.Data, "tags")) await _front.DeleteByTagAsync(tag);
            foreach (var prefix in List(e.Data, "prefixes")) await _front.DeleteByPrefixAsync(prefix);
            // The origin's Redis delete was refused: the old entry is still behind, so this copy does not read or keep it either, for 60 seconds or until the
            // origin announces the same target again without `pending` (its retry succeeded)
            var isPending = e.Data.TryGetValue("pending", out var pending) && (pending is true || pending is JsonElement { ValueKind: JsonValueKind.True } || pending is System.Text.Json.Nodes.JsonNode { } node && node.GetValueKind() == JsonValueKind.True);
            var until = _time.GetUtcNow().ToUnixTimeMilliseconds() + RemotePendingSeconds * 1000L;
            lock (_pendingLock)
            {
                Note(_remoteKeys, List(e.Data, "keys"), isPending, until);
                Note(_remoteTags, List(e.Data, "tags"), isPending, until);
                Note(_remotePrefixes, List(e.Data, "prefixes"), isPending, until);
            }
            Interlocked.Increment(ref _drops);
        }, new CliEventSubscribeOptions { Source = "cache-redis", Title = "Drops the entries another copy invalidated", System = true });
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        _retryTimer?.Dispose();
        _retryTimer = null;
        _subscription?.Dispose();
        _subscription = null;
        await _front.StopAsync(ct);
        await _back.StopAsync(ct);
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private static void Note(Dictionary<string, long> map, List<string> targets, bool pending, long until)
    {
        foreach (var target in targets)
        {
            if (pending) map[target] = until;
            else map.Remove(target);
        }
    }

    private static List<string> List(IReadOnlyDictionary<string, object?> data, string name)
    {
        if (!data.TryGetValue(name, out var value) || value == null) return [];
        return value switch
        {
            JsonElement { ValueKind: JsonValueKind.Array } json => json.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList(),
            System.Collections.IEnumerable items and not string => items.Cast<object?>().Select(Text).OfType<string>().ToList(),
            _ => [],
        };
    }

    /// <summary>One list item: a string as it is, or a JSON string node (what a transport that read the event back gives).</summary>
    private static string? Text(object? item) => item switch
    {
        string text => text,
        System.Text.Json.Nodes.JsonNode { } node when node.GetValueKind() == JsonValueKind.String => node.GetValue<string>(),
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null,
    };

    private Task AnnounceAsync(IEnumerable<string>? keys = null, IEnumerable<string>? tags = null, IEnumerable<string>? prefixes = null)
    {
        if (_bus == null) return Task.CompletedTask;
        var data = new Dictionary<string, object?> { ["origin"] = _instanceId };
        bool pending;
        lock (_pendingLock)
            pending = (keys?.Any(_pendingKeys.Contains) ?? false) || (tags?.Any(_pendingTags.Contains) ?? false) || (prefixes?.Any(_pendingPrefixes.Contains) ?? false);
        if (pending) data["pending"] = true;
        if (keys != null) data["keys"] = keys.ToList();
        if (tags != null) data["tags"] = tags.ToList();
        if (prefixes != null) data["prefixes"] = prefixes.ToList();
        return _bus.PublishAsync(CliCacheLimitsAndNames.InvalidatedEvent, data, new CliEventAudience(Internal: true), new CliEventPublishOptions(Source: "cache-redis"));
    }

    private async Task AnnounceQuietlyAsync(IEnumerable<string>? keys = null, IEnumerable<string>? tags = null, IEnumerable<string>? prefixes = null)
    {
        try
        {
            await AnnounceAsync(keys, tags, prefixes);
        }
        catch (Exception)
        {
            // the announcement is best effort: the others forget the target after 60 seconds anyway
        }
    }

    private bool IsOwnPending(HashSet<string> set, string target)
    {
        lock (_pendingLock) return set.Contains(target);
    }

    private bool IsPending(string key, IReadOnlyList<string>? tags = null)
    {
        lock (_pendingLock)
        {
            if (_pendingKeys.Contains(key)) return true;
            if (tags != null && tags.Any(_pendingTags.Contains)) return true;
            if (_pendingPrefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal))) return true;
            if (_remoteKeys.Count + _remoteTags.Count + _remotePrefixes.Count == 0) return false;
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            Prune(_remoteKeys, now);
            Prune(_remoteTags, now);
            Prune(_remotePrefixes, now);
            if (_remoteKeys.ContainsKey(key)) return true;
            if (tags != null && tags.Any(_remoteTags.ContainsKey)) return true;
            return _remotePrefixes.Keys.Any(p => key.StartsWith(p, StringComparison.Ordinal));
        }
    }

    private static void Prune(Dictionary<string, long> map, long now)
    {
        foreach (var key in map.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) map.Remove(key);
    }

    private void ScheduleRetry()
    {
        lock (_pendingLock)
        {
            if (_retryTimer != null) return;
            var wait = _retry[Math.Min(_attempts, _retry.Length - 1)];
            _attempts++;
            _retryTimer = _time.CreateTimer(_ => _ = RetryAsync(), null, wait, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task RetryAsync()
    {
        lock (_pendingLock)
        {
            _retryTimer?.Dispose();
            _retryTimer = null;
        }
        List<string> keys, tags, prefixes;
        lock (_pendingLock) (keys, tags, prefixes) = ([.. _pendingKeys], [.. _pendingTags], [.. _pendingPrefixes]);
        // A delete that went through is announced again without `pending`: the other copies read the target from Redis again
        foreach (var key in keys) if (await Succeeds(() => _back.DeleteAsync(key))) { lock (_pendingLock) _pendingKeys.Remove(key); await AnnounceQuietlyAsync(keys: [key]); }
        foreach (var tag in tags) if (await Succeeds(() => _back.DeleteByTagAsync(tag))) { lock (_pendingLock) _pendingTags.Remove(tag); await AnnounceQuietlyAsync(tags: [tag]); }
        foreach (var prefix in prefixes) if (await Succeeds(() => _back.DeleteByPrefixAsync(prefix))) { lock (_pendingLock) _pendingPrefixes.Remove(prefix); await AnnounceQuietlyAsync(prefixes: [prefix]); }
        bool more;
        lock (_pendingLock)
        {
            more = _pendingKeys.Count + _pendingTags.Count + _pendingPrefixes.Count > 0;
            if (!more) _attempts = 0;
        }
        if (more) ScheduleRetry();
    }

    private static async Task<bool> Succeeds<T>(Func<Task<T>> action)
    {
        try
        {
            await action();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<CliCacheStored?> GetAsync(string key, CancellationToken ct = default)
    {
        if (IsPending(key)) return null;
        var near = await _front.GetAsync(key, ct);
        if (near != null)
        {
            Interlocked.Increment(ref _memoryHits);
            return near;
        }
        Interlocked.Increment(ref _memoryMisses);
        var before = Interlocked.Read(ref _drops);
        var stored = await _back.GetAsync(key, ct);
        if (stored == null || IsPending(key, stored.Tags)) return null;
        // At most 30 seconds in memory, whatever the entry's own time; not at all when a delete happened while Redis was being read
        if (before == Interlocked.Read(ref _drops))
            await _front.SetAsync(key, stored with { StaleUntil = Math.Min(stored.StaleUntil, _time.GetUtcNow().ToUnixTimeMilliseconds() + FrontSeconds * 1000L) }, ct);
        return stored;
    }

    public async Task SetAsync(string key, CliCacheStored entry, CancellationToken ct = default)
    {
        var replaced = await _back.WriteAsync(key, entry);
        Interlocked.Increment(ref _drops);
        await _front.DeleteAsync(key, ct);
        Interlocked.Increment(ref _drops);
        // A key already in Redis can be in other copies' memory: they drop it. A new key is in nobody's
        if (replaced) await AnnounceAsync(keys: [key]);
    }

    /// <summary>Memory of this copy first, then Redis; a refusal keeps the target pending and retried.</summary>
    private async Task<T> DropAsync<T>(Func<Task> local, Func<Task<T>> remote, T fallback, Action pend)
    {
        Interlocked.Increment(ref _drops);
        await local();
        Interlocked.Increment(ref _drops);
        try
        {
            return await remote();
        }
        catch (Exception)
        {
            pend();
            ScheduleRetry();
            return fallback;
        }
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        var existed = await DropAsync(() => _front.DeleteAsync(key, ct), () => _back.DeleteAsync(key, ct), false, () => { lock (_pendingLock) _pendingKeys.Add(key); });
        await AnnounceAsync(keys: [key]);
        return existed;
    }

    public async Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default)
    {
        var n = await DropAsync(() => _front.DeleteByTagAsync(tag, true, ct), () => _back.DeleteByTagAsync(tag, true, ct), 0, () => { lock (_pendingLock) _pendingTags.Add(tag); });
        if (!quiet || IsOwnPending(_pendingTags, tag)) await AnnounceAsync(tags: [tag]);
        return n;
    }

    public async Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default)
    {
        var n = await DropAsync(() => _front.DeleteByPrefixAsync(prefix, true, ct), () => _back.DeleteByPrefixAsync(prefix, true, ct), 0, () => { lock (_pendingLock) _pendingPrefixes.Add(prefix); });
        if (!quiet || IsOwnPending(_pendingPrefixes, prefix)) await AnnounceAsync(prefixes: [prefix]);
        return n;
    }

    public Task<(IReadOnlyList<CliCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default) => _back.KeysAsync(prefix, q, page, size, ct);

    public Task<CliCacheStoreStats> StatsAsync(CancellationToken ct = default) => _back.StatsAsync(ct);

    public Task<Func<Task>?> LockAsync(string key, int milliseconds, CancellationToken ct = default) => _back.LockAsync(key, milliseconds, ct);
}

using System.Text;
using Qodalis.Cli.Abstractions.Cache;

namespace Qodalis.Cli.Cache;

/// <summary>Options of <see cref="MemoryCacheStore"/>.</summary>
public sealed class MemoryCacheStoreOptions
{
    public int MaxEntries { get; set; } = CliCacheLimitsAndNames.DefaultMaxEntries;
    public long MaxBytes { get; set; } = CliCacheLimitsAndNames.DefaultMaxBytes;

    /// <summary>The sweep of expired entries (default 30 s).</summary>
    public TimeSpan Sweep { get; set; } = TimeSpan.FromSeconds(30);

    public TimeProvider Time { get; set; } = TimeProvider.System;
}

/// <summary>
/// The default store (contract 11.1): least recently used first out, bounded by entries and by bytes of values; expired entries are removed on read and by a
/// sweep; a tag index. No namespace holds more than half of the store (contract 20.2): it evicts its own least recently used entries first.
/// </summary>
public sealed class MemoryCacheStore : ICliCacheStore, IDisposable
{
    private sealed class Item(string key, CliCacheStored stored, int bytes)
    {
        public readonly string Key = key;
        public readonly CliCacheStored Stored = stored;
        public readonly int Bytes = bytes;
    }

    private readonly MemoryCacheStoreOptions _o;
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<Item>> _items = new(StringComparer.Ordinal);
    private readonly LinkedList<Item> _order = new(); // first = least recently used
    private readonly Dictionary<string, HashSet<string>> _tags = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Entries, long Bytes)> _shares = new(StringComparer.Ordinal);
    private long _bytes;
    private ITimer? _timer;

    public MemoryCacheStore(MemoryCacheStoreOptions? options = null)
    {
        _o = options ?? new MemoryCacheStoreOptions();
        Limits = new CliCacheLimits(_o.MaxEntries, _o.MaxBytes);
    }

    public string Name => "memory";
    public bool Shared => false;
    public bool Lists => true;
    public CliCacheLimits? Limits { get; }
    public Action<string>? EvictionListener { get; set; }

    private long Now => _o.Time.GetUtcNow().ToUnixTimeMilliseconds();

    public Task StartAsync(CliCacheStoreHost host, CancellationToken ct = default)
    {
        _timer ??= _o.Time.CreateTimer(_ => Sweep(), null, _o.Sweep, _o.Sweep);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct = default)
    {
        _timer?.Dispose();
        _timer = null;
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    /// <summary>Removes the entries whose time is up; answers how many.</summary>
    public int Sweep()
    {
        var now = Now;
        var removed = 0;
        lock (_lock)
        {
            foreach (var node in _order.ToList())
                if (now >= node.Stored.StaleUntil && Remove(node.Key)) removed++;
        }
        return removed;
    }

    private bool Remove(string key)
    {
        if (!_items.Remove(key, out var node)) return false;
        _order.Remove(node);
        var item = node.Value;
        _bytes -= item.Bytes;
        var ns = CliCacheLimitsAndNames.NamespaceOf(key);
        if (_shares.TryGetValue(ns, out var share))
        {
            share = (share.Entries - 1, share.Bytes - item.Bytes);
            if (share.Entries <= 0) _shares.Remove(ns);
            else _shares[ns] = share;
        }
        foreach (var tag in item.Stored.Tags)
            if (_tags.TryGetValue(tag, out var members))
            {
                members.Remove(key);
                if (members.Count == 0) _tags.Remove(tag);
            }
        return true;
    }

    public Task<CliCacheStored?> GetAsync(string key, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_items.TryGetValue(key, out var node)) return Task.FromResult<CliCacheStored?>(null);
            if (Now >= node.Value.Stored.StaleUntil)
            {
                Remove(key);
                return Task.FromResult<CliCacheStored?>(null);
            }
            // most recently used goes last
            _order.Remove(node);
            _order.AddLast(node);
            return Task.FromResult<CliCacheStored?>(node.Value.Stored);
        }
    }

    public Task SetAsync(string key, CliCacheStored entry, CancellationToken ct = default)
    {
        var evicted = new List<string>();
        lock (_lock)
        {
            Remove(key);
            var bytes = Encoding.UTF8.GetByteCount(entry.Value);
            if (bytes > _o.MaxBytes) return Task.CompletedTask;
            var node = _order.AddLast(new Item(key, entry, bytes));
            _items[key] = node;
            _bytes += bytes;
            var ns = CliCacheLimitsAndNames.NamespaceOf(key);
            _shares.TryGetValue(ns, out var share);
            share = (share.Entries + 1, share.Bytes + bytes);
            _shares[ns] = share;
            // A namespace over half of the store evicts its own least recently used entries first
            var halfEntries = Math.Max(1, _o.MaxEntries / 2);
            var halfBytes = Math.Max(1, _o.MaxBytes / 2);
            if (share.Entries > halfEntries || share.Bytes > halfBytes)
            {
                foreach (var other in _order.Select(n => n.Key).ToList())
                {
                    if (_shares[ns].Entries <= halfEntries && _shares[ns].Bytes <= halfBytes) break;
                    if (other == key || CliCacheLimitsAndNames.NamespaceOf(other) != ns) continue;
                    if (Remove(other)) evicted.Add(other);
                }
            }
            foreach (var tag in entry.Tags)
            {
                if (!_tags.TryGetValue(tag, out var members)) _tags[tag] = members = new HashSet<string>(StringComparer.Ordinal);
                members.Add(key);
            }
            while (_items.Count > _o.MaxEntries || _bytes > _o.MaxBytes)
            {
                var oldest = _order.First?.Value.Key;
                if (oldest == null || oldest == key) break;
                Remove(oldest);
                evicted.Add(oldest);
            }
        }
        foreach (var k in evicted) EvictionListener?.Invoke(k);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(Remove(key));
    }

    public Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var n = 0;
            if (_tags.TryGetValue(tag, out var members))
                foreach (var key in members.ToList())
                    if (Remove(key)) n++;
            return Task.FromResult(n);
        }
    }

    public Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var n = 0;
            foreach (var key in _items.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                if (Remove(key)) n++;
            return Task.FromResult(n);
        }
    }

    public Task<(IReadOnlyList<CliCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var now = Now;
            var matching = _items.Values.Select(n => n.Value)
                .Where(i => i.Key.StartsWith(prefix, StringComparison.Ordinal) && now < i.Stored.StaleUntil && (string.IsNullOrEmpty(q) || i.Key.Contains(q, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(i => i.Key, StringComparer.Ordinal).ToList();
            var from = Math.Max(0, (page - 1) * size);
            IReadOnlyList<CliCacheKeyInfo> items = [.. matching.Skip(from).Take(size).Select(i => new CliCacheKeyInfo(i.Key, i.Bytes, CliCacheTime.Iso(i.Stored.ExpiresAt), [.. i.Stored.Tags]))];
            return Task.FromResult((items, matching.Count));
        }
    }

    public Task<CliCacheStoreStats> StatsAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            var byNamespace = new SortedDictionary<string, (int Entries, long Bytes)>(StringComparer.Ordinal);
            foreach (var n in _items.Values)
            {
                var ns = CliCacheLimitsAndNames.NamespaceOf(n.Value.Key);
                byNamespace.TryGetValue(ns, out var row);
                byNamespace[ns] = (row.Entries + 1, row.Bytes + n.Value.Bytes);
            }
            return Task.FromResult(new CliCacheStoreStats(_items.Count, _bytes, [.. byNamespace.Select(p => new CliCacheStoreNamespace(p.Key, p.Value.Entries, p.Value.Bytes))]));
        }
    }
}

/// <summary>Epoch milliseconds as the ISO time the API shows.</summary>
public static class CliCacheTime
{
    public static string Iso(long epochMs) => DateTimeOffset.FromUnixTimeMilliseconds(epochMs).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
}

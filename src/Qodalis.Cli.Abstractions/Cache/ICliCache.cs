using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Abstractions.Cache;

/// <summary>What <see cref="ICliCache.GetAsync{T}"/> found: <see cref="Found"/> is false when the key is not there (a cached <c>null</c> is a value).</summary>
public readonly record struct CliCacheResult<T>(bool Found, T? Value)
{
    public static CliCacheResult<T> Miss => new(false, default);
}

/// <summary>What a write or a <c>GetOrCreate</c> may set on an entry (contract section 11).</summary>
public sealed record CliCacheOptions
{
    /// <summary>Seconds; default the server's <c>defaultTtl</c> (300). 0 or less: not stored.</summary>
    public int? Ttl { get; init; }

    /// <summary>Seconds; every read moves the expiry, never beyond <see cref="Ttl"/> from the write.</summary>
    public int? SlidingTtl { get; init; }

    /// <summary>At most 16, each a valid key (1 to 512 characters, no control characters).</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>Seconds after the expiry in which <c>GetOrCreate</c> answers the old value and refreshes once.</summary>
    public int? StaleWhileRevalidate { get; init; }

    /// <summary><c>GetOrCreate</c> only: seconds a factory may run (default 30); after that its callers fail with a timeout and the key is free again.</summary>
    public int? FactoryTimeout { get; init; }

    /// <summary><c>GetOrCreate</c> only: seconds the cross-copy lock of a shared store is held for (default the cache's own, 10); for a factory that is slow and must run on one copy only.</summary>
    public int? LockSeconds { get; init; }

    /// <summary><c>GetOrCreate</c> only: more tags, computed from the value the factory made (added to <see cref="Tags"/>).</summary>
    public Func<object?, IEnumerable<string>>? TagsFrom { get; init; }
}

/// <summary>The numbers a registered local cache reports (contract 35.4); a number that is negative counts as 0.</summary>
public readonly record struct CliLocalCacheNumbers(long Entries, long Bytes = 0, long Hits = 0, long Misses = 0);

/// <summary>
/// A cache a plugin keeps in its own process (compiled graphs, parsed expressions, ...), made visible with <see cref="ICliCache.RegisterLocal"/> (contract 35.4): the Cache tab,
/// <c>GET /cache/stats</c> and the <c>cache</c> command show its numbers, and <see cref="Clear"/> (when given) can be run by an administrator, on this copy only. Keys and values are never exposed.
/// </summary>
public sealed class CliLocalCacheRegistration
{
    /// <summary><c>&lt;plugin&gt;.&lt;what&gt;</c>, unique.</summary>
    public required string Name { get; init; }

    /// <summary>What a person reads.</summary>
    public required string Title { get; init; }

    /// <summary>Read on every listing; a function that throws is listed with zeros and <c>unavailable</c>.</summary>
    public required Func<CliLocalCacheNumbers> Stats { get; init; }

    /// <summary>Empties the cache; null: an administrator cannot clear it.</summary>
    public Action? Clear { get; init; }
}

/// <summary>
/// The server's cache (contract 2026-12-25-events-transport-and-cache-design.md, section 11): JSON values under text keys, namespaces, tags, single-flight
/// <c>GetOrCreate</c> with stale-while-revalidate, counters, invalidation by events. A plugin gets the namespace of its id.
/// </summary>
public interface ICliCache
{
    /// <summary>The value under <paramref name="key"/>, parsed from its JSON (two readers never share an object).</summary>
    Task<CliCacheResult<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default);

    /// <summary>Stores <paramref name="value"/> as JSON. Throws for a value that cannot be serialized, an invalid key, or more than 16 tags.</summary>
    Task SetAsync(string key, object? value, CliCacheOptions? options = null, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// The value, or <paramref name="factory"/>'s result stored under the key. Concurrent callers of one key in a process share one run (and its error); with a shared
    /// store a backend lock keeps other copies out too. A factory that throws caches nothing.
    /// </summary>
    Task<T> GetOrCreateAsync<T>(string key, Func<Task<T>> factory, CliCacheOptions? options = null, CancellationToken cancellationToken = default);

    Task<int> DeleteByTagAsync(string tag, CancellationToken cancellationToken = default);

    Task<int> DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default);

    /// <summary>A view whose keys, prefixes and tags are prefixed with <c>name:</c>.</summary>
    ICliCache Namespace(string name);

    /// <summary>
    /// <see cref="Namespace(string)"/> with options: <see cref="CliCacheNamespaceOptions.Private"/> declares the namespace (and every namespace inside it) private (contract 36): the Cache
    /// page, <c>GET /cache/entry</c> and the <c>cache</c> command show its entries' key, size, expiry and tags, never the value. Use it for what holds secrets. A cache that does
    /// not know private namespaces ignores the option.
    /// </summary>
    ICliCache Namespace(string name, CliCacheNamespaceOptions? options) => Namespace(name);

    /// <summary>Deletes the tags <paramref name="tags"/> names when an event arrives (a broadcast subscription); dispose to unsubscribe.</summary>
    IDisposable InvalidateOn(string pattern, Func<CliEvent, IEnumerable<string>> tags);

    /// <summary><see cref="InvalidateOn(string, Func{CliEvent, IEnumerable{string}})"/> with what it does in a few words, shown by <c>GET /events/subscribers</c> (a cache that does not list subscriptions ignores it).</summary>
    IDisposable InvalidateOn(string pattern, Func<CliEvent, IEnumerable<string>> tags, string? title) => InvalidateOn(pattern, tags);

    /// <summary><see cref="InvalidatePrefixOn(string, Func{CliEvent, IEnumerable{string}})"/> with a title, as <see cref="InvalidateOn(string, Func{CliEvent, IEnumerable{string}}, string?)"/>.</summary>
    IDisposable InvalidatePrefixOn(string pattern, Func<CliEvent, IEnumerable<string>> prefixes, string? title) => InvalidatePrefixOn(pattern, prefixes);

    /// <summary>Deletes the entries under the prefixes <paramref name="prefixes"/> names (of this view) when an event arrives; dispose to unsubscribe.</summary>
    IDisposable InvalidatePrefixOn(string pattern, Func<CliEvent, IEnumerable<string>> prefixes);

    /// <summary>
    /// The same namespace in the server's process-memory cache, whatever store is mounted (contract 20.1): never shared with another copy, never listed or read through the
    /// API, the command or MCP. Used for what must not come from a shared store (who a caller is).
    /// </summary>
    ICliCache Local { get; }

    /// <summary>Makes a cache the plugin keeps in its own process visible (contract 35.4); dispose the result to unregister it (the host also does when the plugin stops). Throws for a name that is not <c>&lt;plugin&gt;.&lt;what&gt;</c> or is taken.</summary>
    IDisposable RegisterLocal(CliLocalCacheRegistration registration);
}

/// <summary>What a store keeps for a key. <see cref="Value"/> is the JSON text. Times are epoch milliseconds.</summary>
public sealed record CliCacheStored
{
    public required string Value { get; init; }
    public long WrittenAt { get; init; }
    public long ExpiresAt { get; init; }

    /// <summary>The entry is removed for good at this time; between <see cref="ExpiresAt"/> and this only <c>GetOrCreate</c> may answer it.</summary>
    public long StaleUntil { get; init; }

    public long? SlidingMs { get; init; }

    /// <summary>With a sliding expiry: the expiry never moves beyond this time (<c>ttl</c> from the write).</summary>
    public long? MaxExpiresAt { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];
}

public sealed record CliCacheKeyInfo(string Key, int Bytes, string ExpiresAt, IReadOnlyList<string> Tags)
{
    /// <summary>True for an entry whose value is never shown (set by the cache API, so a list can badge it).</summary>
    public bool Private { get; init; }
}

/// <summary>Options of <see cref="ICliCache.Namespace(string, CliCacheNamespaceOptions)"/>.</summary>
public sealed record CliCacheNamespaceOptions
{
    /// <summary>The entries' values are never shown (contract 36).</summary>
    public bool Private { get; init; }
}

public sealed record CliCacheStoreNamespace(string Name, int Entries, long Bytes);

public sealed record CliCacheStoreStats(int Entries, long Bytes, IReadOnlyList<CliCacheStoreNamespace> Namespaces);

/// <summary>What a store gets when the server starts.</summary>
public sealed record CliCacheStoreHost(string InstanceId, ICliEventBus Bus);

/// <summary>The bounds of a memory store, shown by the stats.</summary>
public sealed record CliCacheLimits(int MaxEntries, long MaxBytes);

/// <summary>A store that keeps a memory level of this copy in front of a shared one (the Redis plugin's hybrid mode): the memory level is shown and managed as a store of its own (contract 24.1).</summary>
public interface ICliTwoLevelCacheStore
{
    /// <summary>This copy's memory level.</summary>
    ICliCacheStore Memory { get; }

    /// <summary>Reads the memory level answered, and those it did not (what went on to the shared store).</summary>
    long MemoryHits { get; }

    long MemoryMisses { get; }
}

/// <summary>Where the cache keeps its entries (contract 11.1). A plugin replaces the store with <c>services.AddCliCacheStore&lt;T&gt;()</c>.</summary>
public interface ICliCacheStore
{
    /// <summary><c>memory</c>, <c>redis</c>, <c>hybrid</c>, <c>distributed</c>.</summary>
    string Name { get; }

    /// <summary>Other server copies see the same entries.</summary>
    bool Shared { get; }

    /// <summary><c>KeysAsync</c> and the sizes are supported.</summary>
    bool Lists { get; }

    /// <summary>The bounds of a memory store.</summary>
    CliCacheLimits? Limits { get; }

    /// <summary>Set by the cache: called with the key of every entry the store removed to make room.</summary>
    Action<string>? EvictionListener { get; set; }

    Task<CliCacheStored?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, CliCacheStored entry, CancellationToken ct = default);
    Task<bool> DeleteAsync(string key, CancellationToken ct = default);

    /// <summary><paramref name="quiet"/>: the delete answers an event every copy received, so a store that announces its deletes does not announce this one.</summary>
    Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default);

    /// <summary>The empty prefix deletes everything.</summary>
    Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default);

    Task<(IReadOnlyList<CliCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default);
    Task<CliCacheStoreStats> StatsAsync(CancellationToken ct = default);

    /// <summary>The release function, or null when someone else holds the lock (stores that are not shared have none).</summary>
    Task<Func<Task>?> LockAsync(string key, int milliseconds, CancellationToken ct = default) => Task.FromResult<Func<Task>?>(null);

    /// <summary>True for a store that can take <see cref="LockAsync"/>.</summary>
    bool CanLock => false;

    Task StartAsync(CliCacheStoreHost host, CancellationToken ct = default) => Task.CompletedTask;
    Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Optional: how the health entry <c>cache</c> words this store (contract 37). Null: the server words it from <see cref="Name"/> (<c>memory</c>, <c>Redis</c>, <c>hybrid (memory and Redis)</c>, else the name itself).</summary>
    string? Describe() => null;

    /// <summary>
    /// A store that connects lazily (Redis) answers whether its backend answers now: it throws when it does not. The server calls it once at start, so <c>cache</c> is
    /// <c>ok</c> in the health list only after the store really answered, and <c>failing</c> when it did not (contract 38). Without it the store is ready when
    /// <see cref="StartAsync"/> returned.
    /// </summary>
    Task PingAsync(CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>Limits and names of the cache.</summary>
public static class CliCacheLimitsAndNames
{
    public const int MaxKeyLength = 512;
    public const int MaxTags = 16;
    public const int DefaultTtlSeconds = 300;
    public const int DefaultMaxEntryBytes = 1_048_576;
    public const int DefaultMaxEntries = 10_000;
    public const long DefaultMaxBytes = 67_108_864;
    public const string InvalidatedEvent = "cache:invalidated";

    /// <summary>Why a key is not valid, or null: 1 to 512 characters without control characters.</summary>
    public static string? KeyProblem(string? key)
    {
        if (key == null || key.Length < 1 || key.Length > MaxKeyLength) return "a cache key is 1 to 512 characters";
        foreach (var c in key)
            if (c <= 0x1f || c == 0x7f) return "a cache key has no control characters";
        return null;
    }

    /// <summary>The namespace of a key: its text up to the first <c>:</c> (<c>default</c> without one, or when the colon is first).</summary>
    public static string NamespaceOf(string key)
    {
        var i = key.IndexOf(':');
        return i > 0 ? key[..i] : "default";
    }
}

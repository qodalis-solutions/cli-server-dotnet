using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Health;

namespace Qodalis.Cli.Cache;

/// <summary>What the cache is made of.</summary>
public sealed class CliCacheInit
{
    public required ICliCacheStore Store { get; set; }

    /// <summary>Seconds (default 300).</summary>
    public int DefaultTtl { get; set; } = CliCacheLimitsAndNames.DefaultTtlSeconds;

    public int MaxEntryBytes { get; set; } = CliCacheLimitsAndNames.DefaultMaxEntryBytes;
    public TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>A store that fails is reported here; the cache behaves as empty meanwhile.</summary>
    public ICliServiceHealth? Health { get; set; }

    /// <summary>How long <c>GetOrCreate</c> takes a backend lock for (default 10 s).</summary>
    public TimeSpan Lock { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Where a warning goes (a delete this copy could not announce to the others).</summary>
    public Microsoft.Extensions.Logging.ILogger? Logger { get; set; }

    /// <summary>The bus <c>InvalidateOn</c> subscribes to.</summary>
    public ICliEventBus? Bus { get; set; }

    /// <summary>False: this cache is a process-memory <see cref="CliCache.Local"/> and has none of its own.</summary>
    public bool WithLocal { get; set; } = true;
}

/// <summary>What the stats say of one namespace.</summary>
public sealed record CliCacheNamespaceStats(string Name, int Entries, long Bytes, long Hits, long Misses, long Sets, long Evictions, long Rejected, long FactoryCount, long FactoryMs);

/// <summary>One cache the server holds (contract 24.1): <c>main</c>, this copy's <c>memory</c> level in two-level mode, and <c>local</c>.</summary>
public sealed record CliCacheStoreRow(string Id, string Kind, bool Shared, bool Lists, int Entries, long Bytes,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? MaxEntries,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] long? MaxBytes,
    long Hits, long Misses, long Evictions)
{
    /// <summary>Registered caches (contract 35.4): what a person reads.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    /// <summary>Registered caches: the plugin that registered it (the name before the dot).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Plugin { get; init; }

    /// <summary>Registered caches: whether an administrator can clear it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? CanClear { get; init; }

    /// <summary>Registered caches: its stats function threw (the numbers are 0).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Unavailable { get; init; }
}

/// <summary>What <c>GET /cache/stats</c> answers: the totals and namespaces of the asked store (<c>main</c> by default) and every store the server holds.</summary>
public sealed record CliCacheStats(string Backend, bool Shared, bool Lists, int Entries, long Bytes, int? MaxEntries, long? MaxBytes, int DefaultTtl, IReadOnlyList<CliCacheNamespaceStats> Namespaces, IReadOnlyList<CliCacheStoreRow> Stores,
    long AnnounceFailures = 0);

/// <summary>A store of the server as the API reaches it: the store, and the cache that owns its counters and invalidation (none for a memory level).</summary>
public sealed record CliCacheTarget(string Id, ICliCacheStore Store, CliCache? Owner, ICliTwoLevelCacheStore? Level);

/// <summary>
/// The cache of the server (contract section 11): serialization, namespaces, single flight, stale-while-revalidate and counters over a store. A store that fails is never
/// thrown to the caller: the cache behaves as empty and the health entry <c>cache</c> fails.
/// </summary>
public sealed class CliCache : ICliCache, IAsyncDisposable, IDisposable
{
    public const string HealthId = "cache";

    /// <summary>The JSON options of every cached value.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class Counters
    {
        public long Hits, Misses, Sets, Evictions, Rejected, FactoryCount, FactoryMs;
    }

    private readonly TimeProvider _time;
    private readonly ICliServiceHealth? _health;
    private readonly TimeSpan _lockFor;
    private readonly ConcurrentDictionary<string, Counters> _counters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Task<string> Task, string Generation)> _flights = new(StringComparer.Ordinal);
    private readonly HashSet<string> _refreshing = new(StringComparer.Ordinal);

    /// <summary>How many background refreshes (stale-while-revalidate) are running; what a test waits on instead of a delay.</summary>
    internal int RefreshesRunning { get { lock (_refreshing) return _refreshing.Count; } }
    private readonly ConcurrentDictionary<string, long> _refreshBackoff = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _namespaceOwners = new(StringComparer.Ordinal);
    // The key prefixes (`name:`) of the namespaces declared private (contract 36): one set for the cache and its Local; the step results of the flows plugin and the key of their entry keys are private from the start
    private ConcurrentDictionary<string, byte> _privatePrefixes = new(StringComparer.Ordinal) { ["flows.steps:"] = 0, ["flows.steps-key:"] = 0 };
    private readonly ICliEventBus? _bus;
    // This copy's id and whether it announces its deletes: a store that is not shared, on an event transport the copies share (contract 35.3)
    private string _origin = "";
    private volatile bool _announcing;
    private IDisposable? _announceSubscription;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly ConcurrentDictionary<string, long> _generations = new(StringComparer.Ordinal);
    private long _globalGeneration;
    private int _failing;

    public CliCache(CliCacheInit init)
    {
        if (init.WithLocal)
        {
            _local = new CliCache(new CliCacheInit
            {
                Store = new MemoryCacheStore(new MemoryCacheStoreOptions { MaxEntries = 5000, MaxBytes = 16 * 1024 * 1024, Time = init.Time }),
                DefaultTtl = init.DefaultTtl, MaxEntryBytes = init.MaxEntryBytes, Time = init.Time, Bus = init.Bus, WithLocal = false,
            });
            _local._registrations = _registrations;
            _local._privatePrefixes = _privatePrefixes;
        }
        Store = init.Store;
        DefaultTtl = init.DefaultTtl;
        MaxEntryBytes = init.MaxEntryBytes;
        _time = init.Time;
        _health = init.Health;
        _lockFor = init.Lock;
        _bus = init.Bus;
        _logger = init.Logger;
        Store.EvictionListener = key => Count(key).AddEviction();
        // Listed from the start (contract 37): unknown until the store started and answered
        _health?.Register(HealthId, "Cache");
    }

    public ICliCacheStore Store { get; private set; }
    public int DefaultTtl { get; }
    public int MaxEntryBytes { get; }

    private readonly CliCache? _local;

    /// <summary>Always this process's memory, whatever the store (contract 20.1); the local cache itself answers itself.</summary>
    public ICliCache Local => _local ?? this;

    // ------------------------------------------------------------------ registered local caches (contract 35.4)

    private sealed class RegisteredEntry(CliLocalCacheRegistration registration, string? owner)
    {
        public CliLocalCacheRegistration Registration { get; } = registration;
        public string? Owner { get; } = owner;
    }

    // One table for the cache and its local one
    private ConcurrentDictionary<string, RegisteredEntry> _registrations = new(StringComparer.Ordinal);

    private static readonly System.Text.RegularExpressions.Regex RegisteredName = new(@"^[a-z0-9][a-z0-9_-]*\.[a-z0-9][a-z0-9._-]*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public IDisposable RegisterLocal(CliLocalCacheRegistration registration) => RegisterLocal(registration, null);

    /// <summary>Contract 35.4: a cache a plugin keeps in its own process. <paramref name="owner"/> lets the host drop what a plugin registered when it stops.</summary>
    internal IDisposable RegisterLocal(CliLocalCacheRegistration registration, string? owner)
    {
        var name = registration.Name;
        if (string.IsNullOrEmpty(name) || !RegisteredName.IsMatch(name)) throw new ArgumentException("the name of a registered cache is <plugin>.<what>", nameof(registration));
        var entry = new RegisteredEntry(registration, owner);
        if (!_registrations.TryAdd(name, entry)) throw new InvalidOperationException($"the cache {name} is already registered");
        return new Unregister(() => _registrations.TryRemove(new KeyValuePair<string, RegisteredEntry>(name, entry)));
    }

    private sealed class Unregister(Action action) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) action();
        }
    }

    /// <summary>Drops what a plugin registered (it stopped).</summary>
    public void UnregisterOwner(string owner)
    {
        foreach (var (name, entry) in _registrations.ToArray())
            if (entry.Owner == owner) _registrations.TryRemove(new KeyValuePair<string, RegisteredEntry>(name, entry));
    }

    /// <summary>The registered cache of this name, or null.</summary>
    public CliLocalCacheRegistration? FindRegistered(string name) => _registrations.TryGetValue(name, out var found) ? found.Registration : null;

    /// <summary>The numbers of the registered caches, sorted by name; one whose stats function throws is listed with zeros and <c>unavailable</c>. Never keys or values.</summary>
    public IReadOnlyList<CliCacheStoreRow> RegisteredStats() => [.. _registrations.Values
        .Select(r =>
        {
            CliLocalCacheNumbers? numbers;
            try { numbers = r.Registration.Stats(); } catch (Exception) { numbers = null; }
            static long Count(long n) => n < 0 ? 0 : n;
            var name = r.Registration.Name;
            return new CliCacheStoreRow(name, "registered", false, false, (int)Math.Min(int.MaxValue, Count(numbers?.Entries ?? 0)), Count(numbers?.Bytes ?? 0), null, null, Count(numbers?.Hits ?? 0), Count(numbers?.Misses ?? 0), 0)
            {
                Title = r.Registration.Title, Plugin = name[..name.IndexOf('.')], CanClear = r.Registration.Clear != null, Unavailable = numbers == null ? true : null,
            };
        })
        .OrderBy(r => r.Id, StringComparer.Ordinal)];

    private long Now => _time.GetUtcNow().ToUnixTimeMilliseconds();

    // ------------------------------------------------------------------ plumbing

    private CountersView Count(string key) => new(_counters.GetOrAdd(CliCacheLimitsAndNames.NamespaceOf(key), _ => new Counters()));

    private readonly struct CountersView(Counters c)
    {
        public void AddEviction() => Interlocked.Increment(ref c.Evictions);
        public void Hit() => Interlocked.Increment(ref c.Hits);
        public void Miss() => Interlocked.Increment(ref c.Misses);
        public void Set() => Interlocked.Increment(ref c.Sets);
        public void Reject() => Interlocked.Increment(ref c.Rejected);
        public void Factory(long ms)
        {
            Interlocked.Increment(ref c.FactoryCount);
            Interlocked.Add(ref c.FactoryMs, ms);
        }
    }

    private int _probing;

    /// <summary>
    /// A call worked. While the entry is failing that is not proof the store is back (a hybrid answers hits from its memory with Redis down): the entry turns ok only when
    /// the store answers a ping, one probe at a time.
    /// </summary>
    private async Task Ok()
    {
        if (Volatile.Read(ref _failing) == 0) return;
        if (Interlocked.Exchange(ref _probing, 1) == 1) return;
        try
        {
            await Store.PingAsync();
            Recovered();
        }
        catch (Exception)
        {
            // still down: the entry stays failing
        }
        finally
        {
            Volatile.Write(ref _probing, 0);
        }
    }

    private void Fail(Exception ex)
    {
        if (Interlocked.Exchange(ref _failing, 1) == 0) _health?.ReportFailure(HealthId, $"the cache store {Store.Name} failed: {ex.Message}");
        StartRecovery();
    }

    /// <summary>How often a failing store is pinged until it answers (contract 40), so an idle server's <c>cache</c> entry turns ok by itself.</summary>
    public static readonly TimeSpan RecoveryInterval = TimeSpan.FromSeconds(5);

    private readonly object _recoveryLock = new();
    private ITimer? _recovery;
    private bool _stopped;

    /// <summary>The store answered a ping: the entry turns ok and the pings stop.</summary>
    private void Recovered()
    {
        StopRecovery();
        if (Interlocked.Exchange(ref _failing, 0) == 1) _health?.ReportOk(HealthId);
    }

    private void StopRecovery()
    {
        ITimer? timer;
        lock (_recoveryLock)
        {
            timer = _recovery;
            _recovery = null;
        }
        timer?.Dispose();
    }

    /// <summary>Starts the pings of a failing store (one chain, never two pings at once): every <see cref="RecoveryInterval"/> until one answers. Nothing starts after the cache stopped.</summary>
    private void StartRecovery()
    {
        if (_health == null) return;
        lock (_recoveryLock)
        {
            if (_stopped || _recovery != null) return;
            _recovery = _time.CreateTimer(_ => _ = RecoverAsync(), null, RecoveryInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task RecoverAsync()
    {
        try
        {
            await Store.PingAsync();
            lock (_recoveryLock) if (_stopped) return;
            Recovered();
            return;
        }
        catch (Exception)
        {
            // still down: try again in five seconds
        }
        lock (_recoveryLock)
        {
            if (!_stopped) _recovery?.Change(RecoveryInterval, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>One store call; a failure is reported and answers <paramref name="fallback"/>.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call, T fallback)
    {
        try
        {
            var result = await call();
            await Ok();
            return result;
        }
        catch (Exception ex)
        {
            // No store call carries a caller's token, so a cancellation that ends one is the store giving up (StackExchange.Redis cancels the commands waiting
            // for a Redis that hangs or reconnects): a failure like any other, answered as empty
            Fail(ex);
            return fallback;
        }
    }

    private static void Check(string key)
    {
        if (CliCacheLimitsAndNames.KeyProblem(key) is { } problem) throw new ArgumentException(problem, nameof(key));
    }

    /// <summary>More than 16 tags, or an invalid one, throws: nothing is cut silently (contract 20.3).</summary>
    private static void CheckTags(IReadOnlyList<string>? tags)
    {
        if (tags == null) return;
        if (tags.Count > CliCacheLimitsAndNames.MaxTags) throw new ArgumentException($"a cache entry has at most {CliCacheLimitsAndNames.MaxTags} tags");
        foreach (var tag in tags)
            if (CliCacheLimitsAndNames.KeyProblem(tag) is { } problem) throw new ArgumentException($"tag: {problem}");
    }

    /// <summary>Replaces the store (a plugin's, while mounting; before the server starts).</summary>
    public void UseStore(ICliCacheStore store)
    {
        Store = store;
        store.EvictionListener = key => Count(key).AddEviction();
    }

    // ------------------------------------------------------------------ reading

    private Task<CliCacheStored?> Read(string key) => Guard(() => Store.GetAsync(key), null);

    /// <summary>A fresh entry's value text; a read of a sliding entry moves its expiry.</summary>
    private async Task<string> Fresh(string key, CliCacheStored stored)
    {
        if (stored.SlidingMs is { } sliding)
        {
            var moved = Math.Min(Now + sliding, stored.MaxExpiresAt ?? long.MaxValue);
            if (moved > stored.ExpiresAt)
            {
                var extended = stored with { ExpiresAt = moved, StaleUntil = stored.StaleUntil + (moved - stored.ExpiresAt) };
                await Guard(async () => { await Store.SetAsync(key, extended); return true; }, false);
            }
        }
        return stored.Value;
    }

    private static T? Parse<T>(string json) => JsonSerializer.Deserialize<T>(json, Json);

    public async Task<CliCacheResult<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        Check(key);
        var stored = await Read(key);
        var counters = Count(key);
        if (stored == null || Now >= stored.ExpiresAt)
        {
            counters.Miss();
            return CliCacheResult<T>.Miss;
        }
        counters.Hit();
        return new CliCacheResult<T>(true, Parse<T>(await Fresh(key, stored)));
    }

    // ------------------------------------------------------------------ writing

    public Task SetAsync(string key, object? value, CliCacheOptions? options = null, CancellationToken cancellationToken = default)
    {
        Check(key);
        CheckTags(options?.Tags);
        return PutJson(key, ToJson(value), options ?? new CliCacheOptions());
    }

    private static string ToJson(object? value)
    {
        try
        {
            return JsonSerializer.Serialize(value, value?.GetType() ?? typeof(object), Json);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            throw new InvalidOperationException($"the value cannot be cached: {ex.Message}", ex);
        }
    }

    /// <summary>Stores a value already serialized (the options' tags are validated by the caller).</summary>
    private async Task PutJson(string key, string json, CliCacheOptions options)
    {
        var ttl = options.Ttl ?? DefaultTtl;
        if (ttl <= 0) return;
        var counters = Count(key);
        var bytes = Encoding.UTF8.GetByteCount(json);
        if (bytes > MaxEntryBytes || (Store.Limits is { } limits && bytes > limits.MaxBytes))
        {
            counters.Reject();
            return;
        }
        var now = Now;
        var hardEnd = now + ttl * 1000L;
        long? sliding = options.SlidingTtl is > 0 ? options.SlidingTtl * 1000L : null;
        var expiresAt = sliding is { } s ? Math.Min(now + s, hardEnd) : hardEnd;
        var stored = new CliCacheStored
        {
            Value = json, WrittenAt = now, ExpiresAt = expiresAt, StaleUntil = expiresAt + Math.Max(0, options.StaleWhileRevalidate ?? 0) * 1000L,
            SlidingMs = sliding, MaxExpiresAt = sliding != null ? hardEnd : null, Tags = [.. (options.Tags ?? []).Distinct(StringComparer.Ordinal)],
        };
        if (await Guard(async () => { await Store.SetAsync(key, stored); return true; }, false)) counters.Set();
    }

    // ------------------------------------------------------------------ deleting (an invalidation counter around each, contract 20.1)

    private string GenerationOf(string ns) => $"{Interlocked.Read(ref _globalGeneration)}:{_generations.GetValueOrDefault(ns)}";

    /// <summary>Raises the counter of a namespace (every namespace for null), around a delete: before it starts and after it ends.</summary>
    private void Bump(string? ns)
    {
        if (ns == null) Interlocked.Increment(ref _globalGeneration);
        else _generations.AddOrUpdate(ns, 1, (_, v) => v + 1);
    }

    private async Task<T> Invalidating<T>(string? ns, Func<Task<T>> call)
    {
        Bump(ns);
        try
        {
            return await call();
        }
        finally
        {
            Bump(ns);
        }
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        Check(key);
        var existed = await Invalidating(CliCacheLimitsAndNames.NamespaceOf(key), () => Guard(() => Store.DeleteAsync(key), false));
        await AnnounceAsync(new CliCacheChange { Keys = [key] });
        return existed;
    }

    /// <summary>
    /// Tells the other copies what this one deleted (contract 35.3), when the store is not shared and the event transport is. A store that announces its own deletes
    /// (the Redis hybrid) is shared, so this does nothing for it. A refused or failed publish never fails the delete.
    /// </summary>
    private async Task AnnounceAsync(CliCacheChange change)
    {
        if (!_announcing || _bus == null) return;
        foreach (var data in CliCacheInvalidation.Events(_origin, change))
        {
            try
            {
                var audience = new CliEventAudience(Internal: true);
                // The plain publish swallows a transport that refuses (the events entry turns failing and the event is lost to the other copies, nobody is told): the announcement goes by the path
                // that reports a refusal to its caller, so that it is counted. Not durable and not retried: a failed one is dropped (the entry expires on the other copies)
                if (_bus is Qodalis.Cli.Services.CliEventBus real) await real.PublishDurableAsync(CliCacheLimitsAndNames.InvalidatedEvent, data, audience, null);
                else await _bus.PublishAsync(CliCacheLimitsAndNames.InvalidatedEvent, data, audience);
            }
            catch (Exception ex)
            {
                // Never fails the delete; but the other copies keep the entry until it expires, so it is counted and shown
                AnnounceFailed(ex);
            }
        }
    }

    private long _announceFailures;
    private long _lastAnnounceWarning = long.MinValue;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;

    /// <summary>A lost announcement leaves other copies serving the entry until it expires: counted (<c>announceFailures</c>) and warned about once a minute (contract 36).</summary>
    private void AnnounceFailed(Exception ex)
    {
        var failures = Interlocked.Increment(ref _announceFailures);
        var now = Now;
        lock (_flights)
        {
            if (_lastAnnounceWarning != long.MinValue && now - _lastAnnounceWarning < 60_000) return;
            _lastAnnounceWarning = now;
        }
        _logger?.LogWarning("[cache] could not announce a delete to the other copies ({Failures} so far), they keep the entry until it expires: {Error}", failures, ex.Message);
    }

    /// <summary>What another copy announced: removes it here (never announced again).</summary>
    private async Task ApplyAnnouncedAsync(IReadOnlyDictionary<string, object?> data)
    {
        if (data.TryGetValue("origin", out var origin) && origin?.ToString() == _origin) return;
        var targets = CliCacheInvalidation.Targets(data);
        foreach (var key in targets.Keys)
            await Invalidating(CliCacheLimitsAndNames.NamespaceOf(key), () => Guard(() => Store.DeleteAsync(key), false));
        foreach (var tag in targets.Tags)
            try { await DeleteTag(tag, true); } catch (Exception) { /* a bad name from the wire changes nothing */ }
        foreach (var prefix in targets.Prefixes)
            try { await DeletePrefix(prefix, true); } catch (Exception) { /* as above */ }
    }

    public async Task<int> DeleteByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        var n = await DeleteTag(tag, false);
        await AnnounceAsync(new CliCacheChange { Tags = [tag] });
        return n;
    }

    /// <summary><paramref name="quiet"/>: the delete follows an event every copy received (<c>InvalidateOn</c>): a store that announces its deletes does not.</summary>
    private Task<int> DeleteTag(string tag, bool quiet)
    {
        if (CliCacheLimitsAndNames.KeyProblem(tag) is { } problem) throw new ArgumentException($"tag: {problem}");
        // A tag is prefixed with its namespace by the views; a bare tag is in `default`
        return Invalidating(CliCacheLimitsAndNames.NamespaceOf(tag), () => Guard(() => Store.DeleteByTagAsync(tag, quiet), 0));
    }

    public async Task<int> DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        var n = await DeletePrefix(prefix, false);
        await AnnounceAsync(new CliCacheChange { Prefixes = [prefix] });
        return n;
    }

    private Task<int> DeletePrefix(string prefix, bool quiet)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        // A prefix inside one namespace (`ns:...`) raises that namespace; a shorter one may cover several
        var colon = prefix.IndexOf(':');
        return Invalidating(colon > 0 ? prefix[..colon] : null, () => Guard(() => Store.DeleteByPrefixAsync(prefix, quiet), 0));
    }

    // ------------------------------------------------------------------ GetOrCreate

    public async Task<T> GetOrCreateAsync<T>(string key, Func<Task<T>> factory, CliCacheOptions? options = null, CancellationToken cancellationToken = default)
    {
        Check(key);
        options ??= new CliCacheOptions();
        CheckTags(options.Tags);
        var stored = await Read(key);
        var now = Now;
        var counters = Count(key);
        if (stored != null && now < stored.ExpiresAt)
        {
            counters.Hit();
            return Parse<T>(await Fresh(key, stored))!;
        }
        if (stored != null && now < stored.StaleUntil)
        {
            // The old value at once; one refresh in the background (a failed refresh keeps the old value until the window ends,
            // and is not tried again for 30 seconds or the rest of the window, if shorter)
            counters.Hit();
            bool start;
            lock (_refreshing) start = !_refreshing.Contains(key) && now >= _refreshBackoff.GetValueOrDefault(key) && _refreshing.Add(key);
            if (start)
            {
                var until = stored.StaleUntil;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Flight(key, factory, options, false);
                        _refreshBackoff.TryRemove(key, out _);
                    }
                    catch (Exception)
                    {
                        _refreshBackoff[key] = Math.Min(Now + 30_000, until);
                    }
                    finally
                    {
                        lock (_refreshing) _refreshing.Remove(key);
                    }
                });
            }
            return Parse<T>(stored.Value)!;
        }
        counters.Miss();
        // Every caller of one flight gets its own copy: the JSON rule holds for concurrent callers too
        return Parse<T>(await Flight(key, factory, options, true))!;
    }

    /// <summary>One run of the factory per key in this process: concurrent callers share it (and its error); it resolves to the value's JSON.</summary>
    private Task<string> Flight<T>(string key, Func<Task<T>> factory, CliCacheOptions options, bool rereadAfterWait)
    {
        TaskCompletionSource<string> tcs;
        lock (_flights)
        {
            var generation = GenerationOf(CliCacheLimitsAndNames.NamespaceOf(key));
            // A flight started before a delete in this namespace may carry what the delete meant to remove (a kicked session's principal): a caller that comes
            // after the delete starts a flight of its own (contract 22)
            if (_flights.TryGetValue(key, out var existing) && existing.Generation == generation) return existing.Task;
            tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _flights[key] = (tcs.Task, generation);
        }
        _ = Task.Run(async () =>
        {
            string? json = null;
            Exception? error = null;
            try
            {
                json = await Produce(key, factory, options, rereadAfterWait);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            lock (_flights)
            {
                if (_flights.TryGetValue(key, out var t) && ReferenceEquals(t.Task, tcs.Task)) _flights.Remove(key);
            }
            if (error != null) tcs.SetException(error);
            else tcs.SetResult(json!);
        });
        return tcs.Task;
    }

    private async Task<string> Produce<T>(string key, Func<Task<T>> factory, CliCacheOptions options, bool rereadAfterWait)
    {
        Func<Task>? release = null;
        var lockFor = options.LockSeconds is > 0 ? TimeSpan.FromSeconds(options.LockSeconds.Value) : _lockFor;
        if (Store.Shared && Store.CanLock)
        {
            // A store that cannot be reached is not a lock someone else holds (contract 23): the factory runs at once and the caller is served uncached
            var unreachable = false;
            try
            {
                release = await Store.LockAsync(key, (int)lockFor.TotalMilliseconds);
                await Ok();
            }
            catch (Exception ex)
            {
                Fail(ex);
                unreachable = true;
            }
            if (release == null && rereadAfterWait && !unreachable)
            {
                // Another copy is producing it: wait for its entry (up to the lock's time), then produce it ourselves
                var end = Now + (long)lockFor.TotalMilliseconds;
                while (Now < end)
                {
                    await Task.Delay(25);
                    var other = await Read(key);
                    if (other != null && Now < other.ExpiresAt) return other.Value;
                    release = await Guard(() => Store.LockAsync(key, (int)lockFor.TotalMilliseconds), null);
                    if (release != null) break;
                }
            }
            if (release != null)
            {
                // Taken the lock: another copy may have filled the key meanwhile
                var other = await Read(key);
                if (other != null && Now < other.ExpiresAt && rereadAfterWait)
                {
                    try { await release(); } catch (Exception) { /* the lock expires */ }
                    return other.Value;
                }
            }
        }
        var counters = Count(key);
        var started = Environment.TickCount64;
        // What is read for the value happens after this: a delete in the meantime means the value may be old, so it is returned but not kept
        var ns = CliCacheLimitsAndNames.NamespaceOf(key);
        var generation = GenerationOf(ns);
        var seconds = options.FactoryTimeout ?? 30;
        try
        {
            var run = factory();
            var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(seconds), _time));
            if (!ReferenceEquals(finished, run))
            {
                _ = run.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // the late failure is nobody's
                throw new TimeoutException($"the cache factory of {key} did not finish in {seconds} seconds");
            }
            var value = await run;
            counters.Factory(Environment.TickCount64 - started);
            var json = ToJson(value);
            if (GenerationOf(ns) == generation)
            {
                var more = options.TagsFrom != null ? options.TagsFrom(value).ToList() : [];
                var merged = more.Count > 0 ? options with { Tags = [.. options.Tags ?? [], .. more] } : options;
                CheckTags(merged.Tags);
                await PutJson(key, json, merged);
            }
            return json;
        }
        catch (Exception)
        {
            counters.Factory(Environment.TickCount64 - started);
            throw;
        }
        finally
        {
            if (release != null)
            {
                try { await release(); } catch (Exception) { /* the lock expires */ }
            }
        }
    }

    // ------------------------------------------------------------------ views and invalidation

    /// <summary>
    /// The namespace of a plugin: one owner each (contract 20.1). A second owner of the same name is a mount error naming both, so a plugin cannot end up writing in
    /// another's namespace.
    /// </summary>
    public ICliCache NamespaceFor(string name, string owner) => NamespaceFor(name, owner, null);

    /// <summary><see cref="NamespaceFor(string, string)"/> with options (<see cref="CliCacheNamespaceOptions.Private"/>).</summary>
    public ICliCache NamespaceFor(string name, string owner, CliCacheNamespaceOptions? options)
    {
        // What the server's own plugins keep (the principals of the users plugin among them) is out of reach of a plugin of the Plugin store or of the host's code
        if (HostNamespaces.Contains(name) && owner != "core") throw new InvalidOperationException($"the cache namespace {name} belongs to the server: {owner} cannot use it");
        var current = _namespaceOwners.GetOrAdd(name, owner);
        if (current != owner) throw new InvalidOperationException($"the cache namespace {name} is used by {current} and {owner}: give one of the plugins another id");
        if (CliCacheLimitsAndNames.KeyProblem(name) != null || name.Contains(':')) throw new ArgumentException("a namespace is text without `:` or control characters");
        if (options?.Private == true) _privatePrefixes[$"{name}:"] = 0;
        return new CliCacheView(this, $"{name}:", owner);
    }

    /// <summary>The namespaces the server's own plugins keep (<see cref="NamespaceFor"/> refuses them to any other owner).</summary>
    public static readonly IReadOnlySet<string> HostNamespaces = new HashSet<string>(["admin", "content", "data-explorer", "default", "http", "public-api", "users", "weather"], StringComparer.Ordinal);

    public ICliCache Namespace(string name) => Namespace(name, null);

    public ICliCache Namespace(string name, CliCacheNamespaceOptions? options)
    {
        if (CliCacheLimitsAndNames.KeyProblem(name) != null || name.Contains(':')) throw new ArgumentException("a namespace is text without `:` or control characters");
        if (options?.Private == true) _privatePrefixes[$"{name}:"] = 0;
        return new CliCacheView(this, $"{name}:");
    }

    /// <summary>Declares a namespace (a prefix ending in <c>:</c>) private; used by the views for nested namespaces.</summary>
    internal void DeclarePrivate(string prefix) => _privatePrefixes[prefix] = 0;

    /// <summary>Whether the value of an entry is never shown: a private namespace (or one inside it), the server's <c>users</c> namespace, or a per-caller HTTP answer (see <see cref="CliCacheApi.IsPrivate(string)"/>).</summary>
    public bool IsPrivate(string key)
    {
        if (CliCacheApi.IsPrivate(key)) return true;
        foreach (var prefix in _privatePrefixes.Keys)
            if (key.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }

    public IDisposable InvalidateOn(string pattern, Func<CliEvent, IEnumerable<string>> tags) => InvalidateOn(pattern, tags, "", null);

    public IDisposable InvalidateOn(string pattern, Func<CliEvent, IEnumerable<string>> tags, string? title) => InvalidateOn(pattern, tags, "", title);

    internal IDisposable InvalidateOn(string pattern, Func<CliEvent, IEnumerable<string>> tags, string prefix, string? title) => Subscribe(pattern, e =>
    {
        List<string> list;
        try { list = [.. tags(e)]; } catch (Exception) { return; }
        foreach (var tag in list) _ = DeleteTag(prefix + tag, true).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }, title ?? DefaultTitle(prefix));

    public IDisposable InvalidatePrefixOn(string pattern, Func<CliEvent, IEnumerable<string>> prefixes) => InvalidatePrefixOn(pattern, prefixes, "", null);

    public IDisposable InvalidatePrefixOn(string pattern, Func<CliEvent, IEnumerable<string>> prefixes, string? title) => InvalidatePrefixOn(pattern, prefixes, "", title);

    private static string DefaultTitle(string prefix) => $"Drops cached entries{(prefix.Length > 0 ? $" of {prefix.TrimEnd(':')}" : "")} when this event happens";

    /// <summary>Deletes the entries under the prefixes an event names (the views prepend their own).</summary>
    internal IDisposable InvalidatePrefixOn(string pattern, Func<CliEvent, IEnumerable<string>> prefixes, string basePrefix, string? title) => Subscribe(pattern, e =>
    {
        List<string> list;
        try { list = [.. prefixes(e)]; } catch (Exception) { return; }
        foreach (var prefix in list) _ = DeletePrefix(basePrefix + prefix, true).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }, title ?? DefaultTitle(basePrefix));

    private IDisposable Subscribe(string pattern, Action<CliEvent> handler, string title)
    {
        if (_bus == null) return new Noop();
        var sub = _bus.Subscribe(pattern, (e, _) =>
        {
            handler(e);
            return Task.CompletedTask;
        }, new CliEventSubscribeOptions { Title = title });
        lock (_subscriptions) _subscriptions.Add(sub);
        return new Unsubscribe(sub, () => { lock (_subscriptions) _subscriptions.Remove(sub); });
    }

    private sealed class Noop : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class Unsubscribe(IDisposable sub, Action forget) : IDisposable
    {
        public void Dispose()
        {
            sub.Dispose();
            forget();
        }
    }

    // ------------------------------------------------------------------ for the API and the commands

    private static CliCacheNamespaceStats Row(string name, CliCacheStoreNamespace? size, Counters? c) =>
        new(name, size?.Entries ?? 0, size?.Bytes ?? 0, c?.Hits ?? 0, c?.Misses ?? 0, c?.Sets ?? 0, c?.Evictions ?? 0, c?.Rejected ?? 0, c?.FactoryCount ?? 0, c?.FactoryMs ?? 0);

    public const string MainStore = "main", MemoryStore = "memory", LocalStore = "local";

    /// <summary>The ids of the stores this server holds: main always, memory in two-level mode, local when there is one.</summary>
    public IReadOnlyList<string> StoreIds => [MainStore, .. Store is ICliTwoLevelCacheStore ? new[] { MemoryStore } : [], .. _local != null ? new[] { LocalStore } : []];

    /// <summary>The store with this id (<c>main</c> when null or empty); null for an unknown one.</summary>
    public CliCacheTarget? FindStore(string? id) => (string.IsNullOrEmpty(id) ? MainStore : id) switch
    {
        MainStore => new CliCacheTarget(MainStore, Store, this, null),
        MemoryStore when Store is ICliTwoLevelCacheStore level => new CliCacheTarget(MemoryStore, level.Memory, null, level),
        LocalStore when _local != null => new CliCacheTarget(LocalStore, _local.Store, _local, null),
        _ => null,
    };

    private Task<T> GuardOf<T>(CliCacheTarget target, Func<Task<T>> call, T fallback) => target.Owner != null ? target.Owner.Guard(call, fallback) : Quietly(call, fallback);

    private static async Task<T> Quietly<T>(Func<Task<T>> call, T fallback)
    {
        try
        {
            return await call();
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    private static string KindOf(ICliCacheStore store) => store.Name switch { "hybrid" => "redis", var name => name };

    private async Task<(CliCacheStoreRow Row, CliCacheStoreStats Stored)> StoreRowAsync(CliCacheTarget target)
    {
        // each store reports its own health: the local one answering must not clear the main store's failure
        var empty = new CliCacheStoreStats(0, 0, []);
        var stored = target.Owner != null ? await target.Owner.Guard(() => target.Store.StatsAsync(), empty) : await Quietly(() => target.Store.StatsAsync(), empty);
        long hits = target.Level?.MemoryHits ?? 0, misses = target.Level?.MemoryMisses ?? 0, evictions = 0;
        if (target.Owner != null)
            foreach (var c in target.Owner._counters.Values) { hits += Interlocked.Read(ref c.Hits); misses += Interlocked.Read(ref c.Misses); evictions += Interlocked.Read(ref c.Evictions); }
        // a two-level main is shown as the shared store behind it; the memory level is its own row
        var row = new CliCacheStoreRow(target.Id, KindOf(target.Store), target.Store.Shared, target.Store.Lists, stored.Entries, stored.Bytes, target.Store.Limits?.MaxEntries, target.Store.Limits?.MaxBytes, hits, misses, evictions);
        return (row, stored);
    }

    public async Task<CliCacheStats> StatisticsAsync(string? store = null)
    {
        var asked = FindStore(store) ?? throw new ArgumentException($"unknown store {store}", nameof(store));
        var stores = new List<CliCacheStoreRow>();
        (CliCacheStoreRow Row, CliCacheStoreStats Stored) chosen = default;
        foreach (var id in StoreIds)
        {
            var one = await StoreRowAsync(FindStore(id)!);
            stores.Add(one.Row);
            if (id == asked.Id) chosen = one;
        }
        stores.AddRange(RegisteredStats());
        var counters = asked.Owner?._counters ?? new ConcurrentDictionary<string, Counters>();
        var names = chosen.Stored.Namespaces.Select(n => n.Name).Concat(counters.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var rows = names.Select(name => Row(name, chosen.Stored.Namespaces.FirstOrDefault(n => n.Name == name), counters.GetValueOrDefault(name))).ToList();
        var r = chosen.Row;
        return new CliCacheStats(asked.Store.Name, r.Shared, r.Lists, r.Entries, r.Bytes, r.MaxEntries, r.MaxBytes, DefaultTtl, rows, stores, Interlocked.Read(ref _announceFailures));
    }

    /// <summary>The keys of a namespace (all when null), sorted, filtered by text, paged; empty when the store cannot list.</summary>
    public async Task<(IReadOnlyList<CliCacheKeyInfo> Items, int Total)> KeysAsync(string? ns, string q, int page, int size, string? store = null)
    {
        IReadOnlyList<CliCacheKeyInfo> none = [];
        var target = FindStore(store) ?? throw new ArgumentException($"unknown store {store}", nameof(store));
        if (!target.Store.Lists) return (none, 0);
        if (ns == "default")
        {
            // Keys without a `:`: the store filters by prefix only, so read them all and cut here
            var all = await GuardOf(target, () => target.Store.KeysAsync("", q, 1, int.MaxValue), (none, 0));
            var own = all.Item1.Where(k => !k.Key.Contains(':')).ToList();
            var from = Math.Max(0, (page - 1) * size);
            return ([.. own.Skip(from).Take(size)], own.Count);
        }
        return await GuardOf(target, () => target.Store.KeysAsync(string.IsNullOrEmpty(ns) ? "" : $"{ns}:", q, page, size), (none, 0));
    }

    public sealed record CliCacheEntryView(string Key, int Bytes, string ExpiresAt, IReadOnlyList<string> Tags, string Value);

    /// <summary>One entry of a store with its value text; null when not there.</summary>
    public async Task<CliCacheEntryView?> EntryAsync(string key, string? store = null)
    {
        Check(key);
        var target = FindStore(store) ?? throw new ArgumentException($"unknown store {store}", nameof(store));
        var stored = await GuardOf(target, () => target.Store.GetAsync(key), null);
        if (stored == null || Now >= stored.StaleUntil) return null;
        return new CliCacheEntryView(key, Encoding.UTF8.GetByteCount(stored.Value), CliCacheTime.Iso(stored.ExpiresAt), stored.Tags, stored.Value);
    }

    /// <summary>Deletes a key in a store (this copy only for <c>memory</c> and <c>local</c>).</summary>
    public async Task<bool> DeleteInAsync(string? store, string key)
    {
        var target = FindStore(store) ?? throw new ArgumentException($"unknown store {store}", nameof(store));
        if (target.Owner != null) return await target.Owner.DeleteAsync(key);
        Check(key);
        return await GuardOf(target, () => target.Store.DeleteAsync(key), false);
    }

    /// <summary>Deletes a tag in a store.</summary>
    public async Task<int> DeleteTagInAsync(string? store, string tag)
    {
        var target = FindStore(store) ?? throw new ArgumentException($"unknown store {store}", nameof(store));
        if (target.Owner != null) return await target.Owner.DeleteByTagAsync(tag);
        return await GuardOf(target, () => target.Store.DeleteByTagAsync(tag, true), 0);
    }

    /// <summary>Deletes a namespace of a store; answers how many entries went.</summary>
    public async Task<int> ClearNamespaceInAsync(string? store, string ns)
    {
        var target = FindStore(store) ?? throw new ArgumentException($"unknown store {store}", nameof(store));
        if (ns == "default")
        {
            var n = 0;
            foreach (var k in (await KeysAsync("default", "", 1, int.MaxValue, target.Id)).Items)
                if (await DeleteInAsync(target.Id, k.Key)) n++;
            return n;
        }
        return target.Owner != null ? await target.Owner.DeleteByPrefixAsync($"{ns}:") : await GuardOf(target, () => target.Store.DeleteByPrefixAsync($"{ns}:", true), 0);
    }

    /// <summary>Deletes everything of a store. Clearing <c>main</c> in two-level mode clears the shared store and every copy drops its memory level.</summary>
    public async Task<int> ClearAllInAsync(string? store)
    {
        var target = FindStore(store) ?? throw new ArgumentException($"unknown store {store}", nameof(store));
        return target.Owner != null ? await target.Owner.DeleteByPrefixAsync("") : await GuardOf(target, () => target.Store.DeleteByPrefixAsync("", true), 0);
    }

    /// <summary>Deletes a namespace of the main store; answers how many entries went.</summary>
    public Task<int> ClearNamespaceAsync(string ns) => ClearNamespaceInAsync(MainStore, ns);

    public Task<int> ClearAllAsync() => ClearAllInAsync(MainStore);

    /// <param name="transportShared">Whether the event transport is shared between copies (default: the bus's transport is not <c>memory</c>): a store that is not shared announces its deletes only then.</param>
    public async Task StartAsync(string instanceId, ICliEventBus bus, CancellationToken ct = default, Func<bool>? transportShared = null)
    {
        _origin = instanceId;
        _announcing = !Store.Shared && _local != null && (transportShared?.Invoke() ?? bus is Qodalis.Cli.Services.CliEventBus { TransportName: not "memory" });
        if (_announcing)
            _announceSubscription = bus.Subscribe(CliCacheLimitsAndNames.InvalidatedEvent, (e, _) => ApplyAnnouncedAsync(e.Data),
                new CliEventSubscribeOptions { Source = "cache", Title = "Drops the entries another copy deleted", System = true });
        await Store.StartAsync(new CliCacheStoreHost(instanceId, bus), ct);
        if (_local != null) await _local.Store.StartAsync(new CliCacheStoreHost(instanceId, bus), ct);
        await StartedAsync(ct);
    }

    /// <summary>
    /// The start is the first check (contract 37): the entry says what the store is. A store that connects lazily (Redis) is <c>ok</c> only after it answered a ping, and
    /// <c>failing</c> when it did not (contract 38); a store without a ping is ready when it started.
    /// </summary>
    private async Task StartedAsync(CancellationToken ct)
    {
        if (_health == null || _local == null) return;
        _health.Register(HealthId, "Cache", CliHealthDescriptions.CacheStore(Store));
        string? unanswered = null;
        try
        {
            await Store.PingAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            unanswered = ex.Message;
        }
        if (unanswered != null)
        {
            Interlocked.Exchange(ref _failing, 1);
            _health.ReportFailure(HealthId, $"the cache store does not answer: {unanswered}");
            StartRecovery();
        }
        else
        {
            // An answered ping is the proof, whatever failed before it
            StopRecovery();
            Interlocked.Exchange(ref _failing, 0);
            _health.ReportOk(HealthId);
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        lock (_recoveryLock) _stopped = true;
        StopRecovery();
        _announceSubscription?.Dispose();
        _announceSubscription = null;
        _announcing = false;
        if (_local != null) await _local.StopAsync(ct);
        List<IDisposable> subs;
        lock (_subscriptions)
        {
            subs = [.. _subscriptions];
            _subscriptions.Clear();
        }
        foreach (var s in subs) s.Dispose();
        await Store.StopAsync(ct);
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    /// <summary>For a container disposed synchronously.</summary>
    public void Dispose() => StopAsync().GetAwaiter().GetResult();
}

/// <summary>A namespace of the cache: its keys, prefixes and tags carry <c>name:</c> in front.</summary>
internal sealed class CliCacheView(CliCache root, string prefix, string? owner = null) : ICliCache
{
    public Task<CliCacheResult<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default) => root.GetAsync<T>(prefix + key, cancellationToken);

    public Task SetAsync(string key, object? value, CliCacheOptions? options = null, CancellationToken cancellationToken = default) => root.SetAsync(prefix + key, value, Options(options), cancellationToken);

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => root.DeleteAsync(prefix + key, cancellationToken);

    public Task<T> GetOrCreateAsync<T>(string key, Func<Task<T>> factory, CliCacheOptions? options = null, CancellationToken cancellationToken = default) =>
        root.GetOrCreateAsync(prefix + key, factory, Options(options), cancellationToken);

    public Task<int> DeleteByTagAsync(string tag, CancellationToken cancellationToken = default) => root.DeleteByTagAsync(prefix + tag, cancellationToken);

    public Task<int> DeleteByPrefixAsync(string p, CancellationToken cancellationToken = default) => root.DeleteByPrefixAsync(prefix + p, cancellationToken);

    public ICliCache Namespace(string name) => Namespace(name, null);

    public ICliCache Namespace(string name, CliCacheNamespaceOptions? options)
    {
        if (CliCacheLimitsAndNames.KeyProblem(name) != null || name.Contains(':')) throw new ArgumentException("a namespace is text without `:` or control characters");
        if (options?.Private == true) root.DeclarePrivate($"{prefix}{name}:");
        return new CliCacheView(root, $"{prefix}{name}:", owner);
    }

    public IDisposable InvalidateOn(string pattern, Func<CliEvent, IEnumerable<string>> tags) => root.InvalidateOn(pattern, tags, prefix, null);

    public IDisposable InvalidateOn(string pattern, Func<CliEvent, IEnumerable<string>> tags, string? title) => root.InvalidateOn(pattern, tags, prefix, title);

    public IDisposable InvalidatePrefixOn(string pattern, Func<CliEvent, IEnumerable<string>> prefixes) => root.InvalidatePrefixOn(pattern, prefixes, prefix, null);

    public IDisposable InvalidatePrefixOn(string pattern, Func<CliEvent, IEnumerable<string>> prefixes, string? title) => root.InvalidatePrefixOn(pattern, prefixes, prefix, title);

    public ICliCache Local => root.Local is CliCache local && !ReferenceEquals(local, root) ? new CliCacheView(local, prefix, owner) : this;

    public IDisposable RegisterLocal(CliLocalCacheRegistration registration) => root.RegisterLocal(registration, owner);

    private CliCacheOptions? Options(CliCacheOptions? options)
    {
        if (options?.Tags == null && options?.TagsFrom == null) return options;
        var from = options!.TagsFrom;
        return options with
        {
            Tags = options.Tags?.Select(t => prefix + t).ToList(),
            TagsFrom = from == null ? null : v => from(v).Select(t => prefix + t),
        };
    }
}

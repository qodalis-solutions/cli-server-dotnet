using System.Security.Cryptography;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Events;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// The key the step cache's entry keys are keyed with (contract 39): 32 random bytes, kept as base64 in the entry <c>key</c> of the private namespace
/// <c>flows.steps-key</c>, made on first use with <c>GetOrCreateAsync</c> (so under the cache's lock on a shared store: copies get one key). It is read once per process and
/// kept here; <see cref="Invalidated"/> drops the kept copy when an event says the entry is gone. The value never leaves this class except as the bytes of the HMAC key:
/// nothing logs, lists or sends it.
/// </summary>
public sealed class FlowStepCacheKey : IDisposable
{
    /// <summary>The private cache namespace that holds the key.</summary>
    public const string Namespace = "flows.steps-key";

    /// <summary>The entry of <see cref="Namespace"/> that holds the key.</summary>
    public const string Entry = "key";

    /// <summary>The key's size in bytes; the entry holds it as base64.</summary>
    public const int Bytes = 32;

    /// <summary>The cache has no entry without an expiry: ten years stands for none (the entry is lost only by a clear or an eviction).</summary>
    private const int TtlSeconds = 10 * 365 * 86_400;

    private const string FullKey = $"{Namespace}:{Entry}";

    private readonly Func<IQdCache?> _view;
    private readonly object _lock = new();
    private byte[]? _kept;
    private Task<byte[]>? _loading;
    // Raised by every drop: a read that started before it does not keep its answer
    private int _epoch;
    private IDisposable? _subscription;

    /// <param name="view">The private namespace <see cref="Namespace"/> of the cache; null without a cache service.</param>
    public FlowStepCacheKey(Func<IQdCache?> view) => _view = view;

    /// <summary>Whether a <c>cache:invalidated</c> event removes the entry of the key: it names the key, a prefix of it, the namespace as <c>all</c>, or everything.</summary>
    public static bool InvalidationCovers(IReadOnlyDictionary<string, object?> data)
    {
        var targets = QdCacheInvalidation.Targets(data);
        return targets.Keys.Contains(FullKey) || targets.Prefixes.Any(prefix => FullKey.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>The key, or null without a cache service. Throws when the cache cannot make or read it.</summary>
    public Task<byte[]?> GetAsync() => GetCoreAsync();

    private async Task<byte[]?> GetCoreAsync()
    {
        Task<byte[]> loading;
        lock (_lock)
        {
            if (_kept != null) return _kept;
            var view = _view();
            if (view == null) return null;
            if (_loading == null)
            {
                var epoch = _epoch;
                _loading = LoadAsync(view, epoch);
            }
            loading = _loading;
        }
        try
        {
            return await loading;
        }
        finally
        {
            // Cleared here, not by the loader: a loader that finishes synchronously would clear the slot before it was filled
            lock (_lock)
            {
                if (ReferenceEquals(_loading, loading)) _loading = null;
            }
        }
    }

    private async Task<byte[]> LoadAsync(IQdCache view, int epoch)
    {
        var key = await ReadOrMakeAsync(view);
        lock (_lock)
        {
            if (epoch == _epoch) _kept = key;
        }
        return key;
    }

    private static async Task<byte[]> ReadOrMakeAsync(IQdCache view)
    {
        Task<string> Make() => view.GetOrCreateAsync<string>(Entry, () => Task.FromResult(Convert.ToBase64String(RandomNumberGenerator.GetBytes(Bytes))), new QdCacheOptions { Ttl = TtlSeconds });
        var found = Decode(await Make());
        if (found != null) return found;
        // What is stored is not a key (written by something else): it is replaced, never used
        await view.DeleteAsync(Entry);
        return Decode(await Make()) ?? throw new InvalidOperationException("the cache did not keep the key of the step cache");
    }

    private static byte[]? Decode(string? text)
    {
        if (text == null) return null;
        try
        {
            var bytes = Convert.FromBase64String(text);
            return bytes.Length == Bytes && Convert.ToBase64String(bytes) == text ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Drops the kept copy: the next use reads the store again.</summary>
    public void Drop()
    {
        lock (_lock)
        {
            _epoch++;
            _kept = null;
        }
    }

    /// <summary>What the handler of <c>cache:invalidated</c> calls with the event's data: drops the kept copy when the event covers the entry.</summary>
    public void Invalidated(IReadOnlyDictionary<string, object?> data)
    {
        if (InvalidationCovers(data)) Drop();
    }

    /// <summary>Drops the kept copy when a <c>cache:invalidated</c> covers the entry (any origin: an own delete that was announced drops it too); disposed with the key.</summary>
    public FlowStepCacheKey Listen(IQdEventBus bus)
    {
        _subscription?.Dispose();
        _subscription = bus.Subscribe("cache:invalidated", (e, _) =>
        {
            Invalidated(e.Data);
            return Task.CompletedTask;
        }, new QdEventSubscribeOptions { Source = FlowsEvents.Source, Title = "Drops the kept key of the flows step cache", System = true });
        return this;
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        _subscription = null;
    }
}

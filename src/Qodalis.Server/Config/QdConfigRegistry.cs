using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Config;

/// <summary>
/// The config providers of a server and the stores their writable settings are kept in. Every provider that keeps
/// settings in a store (<see cref="IQdConfigStoreAttachable"/>) gets one, resolved in this order: the host's store for
/// its id (<c>qd.SetConfigStore(store, id)</c>, <c>ConfigureConfig(o =&gt; o.Stores[id] = store)</c>,
/// <see cref="SetStore"/>; a store set for one of its <see cref="IQdConfigProvider.Aliases"/> counts), the provider's own (<see cref="IQdConfigStoreAttachable.OwnStore"/>), the default store
/// (<c>qd.SetConfigStore(store)</c>), else in memory. A store may serve several providers. Started when the server
/// starts: the providers registered so far get their store, every provider registered later gets it when added, and the
/// stored values are applied.
/// </summary>
public sealed class QdConfigRegistry
{
    private readonly List<IQdConfigProvider> _providers = [];
    private readonly List<Task> _loading = [];
    private readonly Dictionary<string, IQdConfigStore> _stores = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IQdConfigStore> _attached = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private readonly ILogger _logger;
    private IQdConfigStore _defaultStore;
    private bool _started;

    public QdConfigRegistry(IQdConfigStore? defaultStore = null, ILogger? logger = null)
    {
        _defaultStore = defaultStore ?? new InMemoryConfigStore();
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>The store providers use unless the host set one for their id or they have their own (in memory unless set).</summary>
    public IQdConfigStore DefaultStore
    {
        get
        {
            lock (_lock) return _defaultStore;
        }
    }

    /// <summary>True when the settings are kept in a store (the default store is not the plain <see cref="InMemoryConfigStore"/>); false while they stay in memory.</summary>
    public bool HasDefaultStore
    {
        get
        {
            lock (_lock) return _defaultStore.GetType() != typeof(InMemoryConfigStore);
        }
    }

    /// <summary>The stores the host set per provider id (<see cref="SetStore"/>).</summary>
    public IReadOnlyDictionary<string, IQdConfigStore> ProviderStores
    {
        get
        {
            lock (_lock) return new Dictionary<string, IQdConfigStore>(_stores, StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Keeps writable settings in <paramref name="store"/>: of every provider without a store of its own (the default
    /// store, before the registry starts), or, with <paramref name="providerId"/>, of that provider whatever its own
    /// store (before it is registered, also after the server started). Too late throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public void SetStore(IQdConfigStore store, string? providerId = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        lock (_lock)
        {
            if (providerId == null)
            {
                if (_started) throw new InvalidOperationException("the default config store must be set before the server starts");
                _defaultStore = store;
                return;
            }
            if (!QdConfigConstants.ProviderId.IsMatch(providerId))
                throw new ArgumentException($"invalid config provider id: {providerId}");
            if (_attached.ContainsKey(providerId) || _providers.Any(p => _attached.ContainsKey(p.Id) && p.Aliases.Contains(providerId)))
                throw new InvalidOperationException($"the config store of {providerId} must be set before the provider is registered");
            _stores[providerId] = store;
        }
    }

    /// <summary>
    /// The store a provider's settings are kept in: the one it was given when registered, else the one it would get
    /// now; null for a provider that keeps none (read-only, or saving itself).
    /// </summary>
    public IQdConfigStore? StoreOf(IQdConfigProvider provider)
    {
        if (provider is not IQdConfigStoreAttachable attachable) return null;
        lock (_lock) return _attached.TryGetValue(provider.Id, out var attached) ? attached : Resolve(provider, attachable);
    }

    /// <summary>The store of the provider with this id (see <see cref="StoreOf(IQdConfigProvider)"/>); null when unknown.</summary>
    public IQdConfigStore? StoreOf(string providerId) => Find(providerId) is { } provider ? StoreOf(provider) : null;

    /// <summary>Every store in use (each once), the default first.</summary>
    public IReadOnlyList<IQdConfigStore> Stores
    {
        get
        {
            lock (_lock)
            {
                var all = new List<IQdConfigStore> { _defaultStore };
                foreach (var provider in _providers)
                {
                    if (provider is not IQdConfigStoreAttachable attachable) continue;
                    var store = _attached.TryGetValue(provider.Id, out var attached) ? attached : Resolve(provider, attachable);
                    if (!all.Contains(store)) all.Add(store);
                }
                return all;
            }
        }
    }

    /// <summary>The resolution order: the host's store for the id, else for an alias, the provider's own, the default store.</summary>
    private IQdConfigStore Resolve(IQdConfigProvider provider, IQdConfigStoreAttachable attachable)
    {
        if (_stores.TryGetValue(provider.Id, out var hosts)) return hosts;
        foreach (var alias in provider.Aliases)
            if (_stores.TryGetValue(alias, out hosts)) return hosts;
        return attachable.OwnStore ?? _defaultStore;
    }

    /// <summary>
    /// Registers a provider. Throws <c>invalid config provider: &lt;id&gt;</c> or <c>config provider already registered: &lt;id&gt;</c>
    /// (also when its id or one of its aliases is another provider's id or alias).
    /// </summary>
    public void Add(IQdConfigProvider provider)
    {
        if (provider == null || string.IsNullOrEmpty(provider.Id) || !QdConfigConstants.ProviderId.IsMatch(provider.Id))
            throw new ArgumentException($"invalid config provider: {provider?.Id}");
        if (string.IsNullOrWhiteSpace(provider.Title))
            throw new ArgumentException($"invalid config provider: {provider.Id} needs a title");
        lock (_lock)
        {
            var names = Names(provider).ToList();
            if (_providers.Any(p => Names(p).Any(names.Contains)))
                throw new InvalidOperationException($"config provider already registered: {provider.Id}");
            _providers.Add(provider);
            if (_started) Attach(provider);
        }
    }

    /// <summary>True when a provider has this id (or alias).</summary>
    public bool Has(string id) => Find(id) != null;

    /// <summary>The provider with this id, else the one with this alias (<see cref="IQdConfigProvider.Aliases"/>); null when none.</summary>
    public IQdConfigProvider? Find(string id)
    {
        lock (_lock) return _providers.FirstOrDefault(p => p.Id == id) ?? _providers.FirstOrDefault(p => p.Aliases.Contains(id));
    }

    private static IEnumerable<string> Names(IQdConfigProvider provider) => [provider.Id, .. provider.Aliases];

    /// <summary>The providers sorted by order (default 100), then id.</summary>
    public IReadOnlyList<IQdConfigProvider> Providers
    {
        get
        {
            lock (_lock)
            {
                return _providers.OrderBy(p => p.Order).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
            }
        }
    }

    public bool Started
    {
        get
        {
            lock (_lock) return _started;
        }
    }

    private IQdConfigSecretResolver? _secretResolver;

    /// <summary>The resolver that keeps the <c>secret</c> settings in the vault (null before the vault exists).</summary>
    public IQdConfigSecretResolver? SecretResolver
    {
        get
        {
            lock (_lock) return _secretResolver;
        }
    }

    /// <summary>
    /// Gives every stored provider the resolver of the secrets vault: those registered so far now (they apply the references they hold again), those registered
    /// later when they are added.
    /// </summary>
    public void SetSecretResolver(IQdConfigSecretResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        List<IQdConfigProvider> providers;
        lock (_lock)
        {
            _secretResolver = resolver;
            providers = [.. _providers];
        }
        foreach (var provider in providers)
            if (provider is IQdConfigSecretResolvable resolvable) resolvable.SetSecretResolver(resolver);
    }

    /// <summary>Gives the providers their store (once); providers added later get theirs when added.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_started) return;
            _started = true;
            foreach (var provider in _providers) Attach(provider);
        }
    }

    /// <summary>
    /// Completes when every store is ready (<see cref="IQdConfigStore.ReadyAsync"/>) and every provider has loaded and
    /// applied its stored settings; throws the first failure.
    /// </summary>
    public Task ReadyAsync()
    {
        var stores = Stores;
        lock (_lock) return Task.WhenAll(stores.Select(StoreReady).Concat(_loading).ToArray());
    }

    private static Task StoreReady(IQdConfigStore store)
    {
        try
        {
            return store.ReadyAsync();
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }

    private void Attach(IQdConfigProvider provider)
    {
        if (provider is not IQdConfigStoreAttachable attachable) return;
        var store = Resolve(provider, attachable);
        _attached[provider.Id] = store;
        // Before the stored values are applied, so a reference is resolved the first time
        if (_secretResolver != null && provider is IQdConfigSecretResolvable resolvable) resolvable.SetSecretResolver(_secretResolver);
        Task loading;
        try
        {
            loading = attachable.AttachStoreAsync(store);
        }
        catch (Exception ex)
        {
            loading = Task.FromException(ex);
        }
        // Surfaced by ReadyAsync (and every config request); logged once here
        loading.ContinueWith(t => _logger.LogError("Loading the settings of config provider '{Provider}' failed: {Failure}", provider.Id, QdLogSafe.Failure(t.Exception?.GetBaseException())),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        _loading.Add(loading);
    }
}

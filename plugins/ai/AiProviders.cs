using Qodalis.Server.Abstractions.Connections;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>The model providers of the plugins that joined (<see cref="Register"/>) and the cache of the models each connection lists.</summary>
public sealed class AiProviders(Func<long>? now = null)
{
    /// <summary>How long the list of models of a connection is kept (spec section 2.1).</summary>
    public const long ModelsCacheMs = 10 * 60_000;

    private readonly Dictionary<string, IQdAiProvider> _byType = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long At, IReadOnlyList<AiModelInfo> Models)> _cache = new(StringComparer.Ordinal);
    private readonly Func<long> _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private readonly object _lock = new();

    /// <summary>Adds a provider; one provider reads one connection type.</summary>
    public void Register(IQdAiProvider provider)
    {
        lock (_lock)
        {
            if (_byType.TryGetValue(provider.ConnectionType, out var taken))
                throw new InvalidOperationException($"the connection type {provider.ConnectionType} already has a provider ({taken.Type})");
            _byType[provider.ConnectionType] = provider;
        }
        Invalidate();
    }

    /// <summary>The provider that reads the connection's type.</summary>
    public IQdAiProvider? ForConnection(QdResolvedConnection connection)
    {
        lock (_lock) return _byType.GetValueOrDefault(connection.Type);
    }

    public IReadOnlyList<IQdAiProvider> All()
    {
        lock (_lock) return [.. _byType.Values];
    }

    /// <summary>
    /// The models of a connection: the provider's list (cached 10 minutes per connection) with the manual models on top: a manual model replaces the one with
    /// its id, the others come after. An empty list for a connection without a provider.
    /// </summary>
    public async Task<IReadOnlyList<AiModelInfo>> ModelsAsync(QdResolvedConnection connection, IReadOnlyList<AiModelInfo> manual, CancellationToken cancellationToken = default)
    {
        var provider = ForConnection(connection);
        if (provider is null) return [];
        IReadOnlyList<AiModelInfo>? listed = null;
        lock (_lock)
        {
            if (_cache.TryGetValue(connection.Name, out var cached) && _now() - cached.At < ModelsCacheMs) listed = cached.Models;
        }
        if (listed is null)
        {
            var at = _now();
            listed = await provider.ModelsAsync(connection, cancellationToken);
            lock (_lock) _cache[connection.Name] = (at, listed);
        }
        var list = new List<AiModelInfo>(listed);
        foreach (var model in manual)
        {
            var i = list.FindIndex(m => m.Id == model.Id);
            if (i >= 0) list[i] = model;
            else list.Add(model);
        }
        return list;
    }

    /// <summary>The last list a connection's provider gave (even an expired one), without asking: what a synchronous check reads.</summary>
    public IReadOnlyList<AiModelInfo>? CachedModels(string connectionName)
    {
        lock (_lock) return _cache.TryGetValue(connectionName, out var c) ? c.Models : null;
    }

    /// <summary>Forgets the cached lists (after a settings or connection change).</summary>
    public void Invalidate()
    {
        lock (_lock) _cache.Clear();
    }
}

namespace Qodalis.Server.Plugins;

/// <summary>
/// What plugins share with each other by name (<see cref="QdPluginContext.Provide"/>): the users plugin's stores, a
/// capability's service (by convention named after the capability). In the server's services as a singleton.
/// </summary>
public sealed class QdPluginServices
{
    private readonly Dictionary<string, object> _services = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    private readonly Dictionary<string, string> _providers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _replaceable = new(StringComparer.Ordinal);

    /// <summary>
    /// The host shares <paramref name="value"/> as <paramref name="name"/> (replacing a previous one, which the host then owns: no plugin provider is remembered for it).
    /// A plugin shares through <see cref="Provide"/>, which applies the one replacement rule.
    /// </summary>
    public void Set(string name, object value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);
        lock (_lock)
        {
            _services[name] = value;
            _providers.Remove(name);
            _replaceable.Remove(name);
        }
    }

    /// <summary>
    /// The one rule for sharing a service as a plugin, whichever way the plugin got here (installed and loaded, or added in code, <c>context.Provide</c>): a service the host or another
    /// plugin already shares is not replaced (an <see cref="InvalidOperationException"/> naming both); a plugin may always replace its own; one its provider declared
    /// <paramref name="replaceable"/> may be replaced by any plugin. Returns the plugin whose service was replaced (null when none was).
    /// </summary>
    public string? Provide(string plugin, string name, object value, bool replaceable = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plugin);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);
        lock (_lock)
        {
            var previous = _providers.GetValueOrDefault(name);
            if (_services.ContainsKey(name) && previous != plugin && !(previous != null && _replaceable.Contains(name)))
                throw new InvalidOperationException($"the plugin \"{plugin}\" cannot provide the service \"{name}\": it is already provided by {(previous == null ? "the host" : $"the plugin \"{previous}\"")}");
            _services[name] = value;
            _providers[name] = plugin;
            if (replaceable) _replaceable.Add(name); else _replaceable.Remove(name);
            return previous != null && previous != plugin ? previous : null;
        }
    }

    /// <summary>The service shared as <paramref name="name"/>, null when none is (or it is not a <typeparamref name="T"/>).</summary>
    public T? Get<T>(string name) where T : class
    {
        lock (_lock) return _services.GetValueOrDefault(name) as T;
    }

    /// <summary>True when a service is shared as <paramref name="name"/>.</summary>
    public bool Has(string name)
    {
        lock (_lock) return _services.ContainsKey(name);
    }

    /// <summary>The names shared so far.</summary>
    public IReadOnlyList<string> Names
    {
        get
        {
            lock (_lock) return [.. _services.Keys];
        }
    }
}

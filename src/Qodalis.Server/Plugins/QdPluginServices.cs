namespace Qodalis.Server.Plugins;

/// <summary>
/// What plugins share with each other by name (<see cref="QdPluginContext.Provide"/>): the users plugin's stores, a
/// capability's service (by convention named after the capability). In the server's services as a singleton.
/// </summary>
public sealed class QdPluginServices
{
    private readonly Dictionary<string, object> _services = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    /// <summary>Shares <paramref name="value"/> as <paramref name="name"/> (replacing a previous one).</summary>
    public void Set(string name, object value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);
        lock (_lock) _services[name] = value;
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

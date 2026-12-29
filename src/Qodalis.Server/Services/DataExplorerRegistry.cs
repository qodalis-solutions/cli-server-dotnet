using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services;

/// <summary>
/// Holds the registration details for a data explorer provider (either by type or by instance).
/// </summary>
public class DataExplorerProviderRegistration
{
    /// <summary>Gets or sets the provider type for deferred resolution from the DI container.</summary>
    public Type? ProviderType { get; set; }

    /// <summary>Gets or sets a pre-created provider instance.</summary>
    public IDataExplorerProvider? ProviderInstance { get; set; }

    /// <summary>Gets or sets the provider configuration options.</summary>
    public required DataExplorerProviderOptions Options { get; set; }

    /// <summary>Where the source comes from: <c>code</c> (default) or <c>plugin</c> (added by a plugin from its own settings).</summary>
    public string? Origin { get; set; }

    /// <summary>
    /// A source built from settings that load after the services are registered (a plugin's): called when the data
    /// explorer is first used; null leaves the source out (its settings missing). Its options replace <see cref="Options"/>.
    /// </summary>
    public Func<(IDataExplorerProvider Provider, DataExplorerProviderOptions Options)?>? Deferred { get; set; }
}

/// <summary>
/// Rules of the data explorer plugin's entry for the sources added after it (<c>qd.AddPlugin</c> or the Console):
/// read-only for all, a row cap, a rate limit for sources without their own. Read when the data explorer is first used.
/// </summary>
public sealed class DataExplorerSourcePolicy
{
    /// <summary>The number of source registrations before it: those keep their own rules.</summary>
    public required int After { get; init; }

    public required Func<bool> ForceReadOnly { get; init; }

    /// <summary>The most rows any source returns; 0: each its own.</summary>
    public required Func<int> MaxRows { get; init; }

    public required Func<DataExplorerRateLimit?> RateLimit { get; init; }

    /// <summary>Applies the rules to a source's options.</summary>
    public void Apply(DataExplorerProviderOptions options)
    {
        if (ForceReadOnly()) options.ReadOnly = true;
        var max = MaxRows();
        if (max > 0 && (options.MaxRows <= 0 || options.MaxRows > max)) options.MaxRows = max;
        if (options.RateLimit == null && RateLimit() is { } limit) options.RateLimit = limit;
    }
}

/// <summary>What a registry entry says besides its provider and options.</summary>
/// <param name="Origin"><c>stored</c>, <c>code</c> (default) or <c>plugin</c>.</param>
/// <param name="Type">The source type that opens it, for a stored source or one of a provider plugin.</param>
/// <param name="Connection">The connection it reads, for a stored source.</param>
public sealed record DataExplorerRegistryMeta(string? Origin = null, string? Type = null, string? Connection = null);

/// <summary>A registered provider paired with its options and where it comes from.</summary>
public sealed class DataExplorerRegistryEntry
{
    public required IDataExplorerProvider Provider { get; init; }
    public required DataExplorerProviderOptions Options { get; init; }
    public string? Origin { get; set; }
    public string? Type { get; init; }
    public string? Connection { get; init; }
}

/// <summary>
/// Registry for data explorer providers, supporting lookup by source name. It is live: a source can be added, replaced and removed while the server runs
/// (the stored sources of the data explorer are).
/// </summary>
public class DataExplorerRegistry : IDataExplorerRegistry
{
    private readonly Dictionary<string, DataExplorerRegistryEntry> _providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    /// <summary>Called with the name of a source whose kept schema is stale (it was replaced or removed); the server sets it to drop the cached schema.</summary>
    public Action<string>? DropSchema { get; set; }

    private static void Check(DataExplorerProviderOptions options)
    {
        // A mode that is none of the three is a configuration error (it would silently run as something else)
        if (!Enum.IsDefined(options.Masking))
        {
            throw new ArgumentException($"Data explorer source '{options.Name}': masking must be one of off, results, strict (got {(int)options.Masking})", nameof(options));
        }
    }

    /// <summary>
    /// Registers a data explorer provider with its options.
    /// </summary>
    /// <param name="provider">The provider instance.</param>
    /// <param name="options">The provider options containing the source name.</param>
    internal void Register(IDataExplorerProvider provider, DataExplorerProviderOptions options) => Register(provider, options, null);

    internal void Register(IDataExplorerProvider provider, DataExplorerProviderOptions options, DataExplorerRegistryMeta? meta)
    {
        Check(options);
        var entry = new DataExplorerRegistryEntry { Provider = provider, Options = options, Origin = meta?.Origin, Type = meta?.Type, Connection = meta?.Connection };
        lock (_lock) _providers[options.Name] = entry;
    }

    /// <summary>Adds a source at run time; throws when the name is taken.</summary>
    public void Add(IDataExplorerProvider provider, DataExplorerProviderOptions options, DataExplorerRegistryMeta? meta = null)
    {
        Check(options);
        lock (_lock)
        {
            if (_providers.ContainsKey(options.Name)) throw new InvalidOperationException($"Data explorer source '{options.Name}' exists already");
            _providers[options.Name] = new DataExplorerRegistryEntry { Provider = provider, Options = options, Origin = meta?.Origin, Type = meta?.Type, Connection = meta?.Connection };
        }
    }

    /// <summary>Swaps the source of that name for a new provider and options (added when absent); the old entry is returned and the schema kept for the name is dropped.</summary>
    public DataExplorerRegistryEntry? Replace(IDataExplorerProvider provider, DataExplorerProviderOptions options, DataExplorerRegistryMeta? meta = null)
    {
        Check(options);
        DataExplorerRegistryEntry? previous;
        lock (_lock)
        {
            _providers.TryGetValue(options.Name, out previous);
            _providers[options.Name] = new DataExplorerRegistryEntry { Provider = provider, Options = options, Origin = meta?.Origin, Type = meta?.Type, Connection = meta?.Connection };
        }
        if (previous != null) DropSchema?.Invoke(options.Name);
        return previous;
    }

    /// <summary>Removes a source; returns its entry (the caller disposes the provider) or null. The schema kept for the name is dropped.</summary>
    public DataExplorerRegistryEntry? Remove(string name)
    {
        DataExplorerRegistryEntry? previous;
        lock (_lock)
        {
            if (!_providers.Remove(name, out previous)) return null;
        }
        DropSchema?.Invoke(name);
        return previous;
    }

    /// <summary>Says where a registered source comes from (a plugin that registered it from its own settings).</summary>
    public void SetOrigin(string name, string origin)
    {
        lock (_lock)
        {
            if (_providers.TryGetValue(name, out var entry)) entry.Origin = origin;
        }
    }

    /// <summary>Every entry, in registration order.</summary>
    public IReadOnlyList<DataExplorerRegistryEntry> Entries()
    {
        lock (_lock) return [.. _providers.Values];
    }

    /// <inheritdoc />
    public (IDataExplorerProvider Provider, DataExplorerProviderOptions Options)? Get(string name)
    {
        lock (_lock)
        {
            if (_providers.TryGetValue(name, out var entry)) return (entry.Provider, entry.Options);
        }

        return null;
    }

    /// <inheritdoc />
    public List<DataExplorerSourceInfo> GetSources() => GetSources(null);

    /// <inheritdoc />
    public List<DataExplorerSourceInfo> GetSources(DataExplorerCaller? caller) => GetSources(caller, DataExplorerCapabilityExtras.None);

    /// <inheritdoc />
    public List<DataExplorerSourceInfo> GetSources(DataExplorerCaller? caller, DataExplorerCapabilityExtras extras)
    {
        return Entries().Where(e => DataExplorerPolicy.CanUseSource(e.Options, caller)).Select(e => new DataExplorerSourceInfo
        {
            Name = e.Options.Name,
            Description = e.Options.Description,
            Language = e.Options.Language,
            Dialect = e.Options.Dialect,
            DefaultOutputFormat = e.Options.DefaultOutputFormat,
            Templates = e.Options.Templates,
            Parameters = e.Options.Parameters,
            ReadOnly = e.Options.ReadOnly,
            CanExport = DataExplorerPolicy.CanExport(e.Options, caller),
            Kind = DataExplorerCapabilityRules.KindOf(e.Options),
            Terms = DataExplorerCapabilityRules.TermsOf(e.Options),
            Capabilities = DataExplorerCapabilityRules.CapabilitiesOf(e.Provider, e.Options, caller, extras),
            MaxRows = DataExplorerSets.RowLimitOf(e.Options),
            Masking = e.Options.MaskColumns.Count > 0 || e.Options.DropColumns.Count > 0 ? DataExplorerPolicy.MaskingModeOf(e.Options) : null,
            Type = e.Type,
            Origin = e.Origin ?? DataExplorerSourceConstants.Code,
        }).ToList();
    }

    /// <inheritdoc />
    public IReadOnlyList<string> Names() => Entries().Select(e => e.Options.Name).ToList();
}

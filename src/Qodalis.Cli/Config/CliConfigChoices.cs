using Qodalis.Cli.Abstractions.Config;

namespace Qodalis.Cli.Config;

/// <summary>
/// The choice providers of a server (<c>CliBuilder.Choices</c>): lists a setting picks its value from (<c>Choices = { Provider }</c>). The core registers
/// <c>permissions</c>, <c>mcp-tools</c>, <c>cache-namespaces</c>, <c>time-zones</c>, <c>connections</c> and <c>secrets</c>; plugins register theirs with
/// <c>AddChoiceProvider</c>. A provider registered with a permission answers an empty list to a caller without it.
/// </summary>
public sealed class CliConfigChoices
{
    private sealed record Entry(CliConfigChoiceProvider Provider, IReadOnlyList<string> Permissions);

    private readonly Dictionary<string, Entry> _providers = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    /// <summary>Registers a provider. Throws on an invalid id or one already taken (unless <see cref="CliChoiceProviderOptions.Replace"/>).</summary>
    public void Add(string id, CliConfigChoiceProvider provider, CliChoiceProviderOptions? options = null)
    {
        if (string.IsNullOrEmpty(id) || !CliConfigChoiceConstants.ProviderId.IsMatch(id)) throw new ArgumentException($"invalid choice provider id: {id}");
        ArgumentNullException.ThrowIfNull(provider);
        var permissions = (options?.Permission ?? []).Where(p => !string.IsNullOrEmpty(p)).ToList();
        lock (_lock)
        {
            if (_providers.ContainsKey(id) && options?.Replace != true) throw new InvalidOperationException($"choice provider already registered: {id}");
            _providers[id] = new Entry(provider, permissions);
        }
    }

    /// <summary>Registers a provider that answers at once.</summary>
    public void Add(string id, Func<CliConfigChoiceRequest, IReadOnlyList<CliConfigChoice>> provider, CliChoiceProviderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Add(id, request => Task.FromResult(provider(request)), options);
    }

    /// <summary>The options of a provider for no caller in particular, unfiltered by permission and not capped: to name ids (labels), never to show a list. Empty for an unknown id.</summary>
    public async Task<IReadOnlyList<CliConfigChoice>> LookupAsync(string id, string? q = null)
    {
        Entry? entry;
        lock (_lock) entry = _providers.GetValueOrDefault(id);
        if (entry == null) return [];
        return await entry.Provider(new CliConfigChoiceRequest { Q = q, Params = new Dictionary<string, string>() }) ?? [];
    }

    /// <summary>The permissions of which the caller needs any one (empty: a signed-in caller is enough).</summary>
    public IReadOnlyList<string> PermissionsOf(string id)
    {
        lock (_lock) return _providers.TryGetValue(id, out var entry) ? [.. entry.Permissions] : [];
    }

    public bool Has(string id)
    {
        lock (_lock) return _providers.ContainsKey(id);
    }

    /// <summary>The registered ids, sorted.</summary>
    public IReadOnlyList<string> Ids
    {
        get
        {
            lock (_lock) return [.. _providers.Keys.Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>
    /// The provider's options for the request, filtered by <c>q</c> (case-insensitive, in <c>value</c> and <c>label</c>), at most 50, with how many matched; an empty
    /// list for a caller without the provider's permission. Throws <c>unknown choice provider: &lt;id&gt;</c>.
    /// </summary>
    public async Task<CliConfigChoicePage> ListAsync(string id, CliConfigChoiceRequest request)
    {
        var matching = await MatchingAsync(id, request);
        return new CliConfigChoicePage { Items = [.. matching.Take(CliConfigChoiceConstants.MaxChoices)], Total = matching.Count };
    }

    /// <summary>Every option that matches, not cut to 50 (the check of a stored value, which may be anywhere in the list).</summary>
    public async Task<IReadOnlyList<CliConfigChoice>> MatchingAsync(string id, CliConfigChoiceRequest request)
    {
        Entry entry;
        lock (_lock)
        {
            entry = _providers.TryGetValue(id, out var found) ? found : throw new InvalidOperationException($"unknown choice provider: {id}");
        }
        var caller = request.Caller;
        if (entry.Permissions.Count > 0 && caller != null && !entry.Permissions.Any(caller.HasPermission)) return [];
        var all = await entry.Provider(new CliConfigChoiceRequest { Q = request.Q, Params = new Dictionary<string, string>(request.Params), Caller = caller }) ?? [];
        var q = request.Q?.Trim().ToLowerInvariant();
        return [.. all.Where(c => c != null && c.Value != null
            && (string.IsNullOrEmpty(q) || c.Value.Contains(q, StringComparison.OrdinalIgnoreCase) || (c.Label ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)))];
    }
}

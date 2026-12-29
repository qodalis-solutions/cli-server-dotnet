using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;

namespace Qodalis.Server.Extensions;

public partial class QdBuilder
{
    private readonly HashSet<string> _eventSources = new(StringComparer.Ordinal);

    /// <summary>
    /// The catalog of the event types the server and its plugins publish (<c>GET /api/v1/qd/events/catalog</c>, the
    /// <c>events catalog</c> command); the same singleton is <see cref="IQdEventCatalog"/> in the container.
    /// </summary>
    public QdEventCatalog EventCatalog { get; } = new();

    /// <summary>Types of other sources that sources may publish (see <see cref="TrustEventSource"/>).</summary>
    internal Dictionary<string, IReadOnlyCollection<string>> EventTrust { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Lets one plugin publish declared types of another source (the admin plugin and the core's <c>config:changed</c>); nothing else crosses ownership.
    /// </summary>
    public QdBuilder TrustEventSource(string source, params string[] types)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        EventTrust[source] = [.. (EventTrust.TryGetValue(source, out var known) ? known : []), .. types];
        return this;
    }

    /// <summary>
    /// Declares the events a plugin publishes, once per <paramref name="source"/> on this builder (a plugin whose
    /// <c>Add*</c> method may run twice is declared once). Declaring a type another source already declares throws
    /// <see cref="InvalidOperationException"/> naming both sources.
    /// </summary>
    /// <param name="source">The plugin id; the declared events carry it as their catalog source.</param>
    /// <param name="configure">Adds the declarations (<see cref="QdEventCatalogBuilder.Add"/>).</param>
    /// <example>
    /// <code>
    /// qd.AddEventsOnce("orders", e =&gt; e.Add("order:created", "An order was placed", "Orders", permission: "orders:read"));
    /// </code>
    /// </example>
    public QdBuilder AddEventsOnce(string source, Action<QdEventCatalogBuilder> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(configure);
        if (!_eventSources.Add(source)) return this;
        var builder = new QdEventCatalogBuilder();
        configure(builder);
        try
        {
            EventCatalog.Add(source, builder.Entries);
        }
        catch
        {
            _eventSources.Remove(source);
            throw;
        }
        return this;
    }
}

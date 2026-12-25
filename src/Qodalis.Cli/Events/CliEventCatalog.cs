using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Controllers;

namespace Qodalis.Cli.Events;

/// <summary>Default <see cref="ICliEventCatalog"/>: the event types of the core and the plugins, one per type.</summary>
public sealed class CliEventCatalog : ICliEventCatalog
{
    private readonly object _lock = new();
    private readonly Dictionary<string, CliEventCatalogEntry> _entries = new(StringComparer.Ordinal);
    private IReadOnlyList<CliEventCatalogEntry>? _sorted;

    /// <inheritdoc />
    public void Add(string source, IEnumerable<CliEventDeclaration> declarations)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(declarations);
        var fresh = new Dictionary<string, CliEventCatalogEntry>(StringComparer.Ordinal);
        lock (_lock)
        {
            foreach (var declaration in declarations)
            {
                if (declaration == null || string.IsNullOrEmpty(declaration.Type))
                    throw new ArgumentException($"invalid event declaration from {source}");
                if (_entries.TryGetValue(declaration.Type, out var known) && known.Source != source)
                    throw new InvalidOperationException($"event type {declaration.Type} is declared by both {known.Source} and {source}");
                if (known == null)
                {
                    fresh[declaration.Type] = new CliEventCatalogEntry
                    {
                        Type = declaration.Type,
                        Description = declaration.Description,
                        Group = declaration.Group,
                        Source = source,
                        Permission = declaration.Permission,
                        Schema = declaration.Schema,
                        Sample = declaration.Sample,
                        Publishable = declaration.Publishable,
                    };
                }
            }
            foreach (var (type, entry) in fresh) _entries[type] = entry;
            _sorted = null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<CliEventCatalogEntry> All()
    {
        lock (_lock)
            return _sorted ??= [.. _entries.Values.OrderBy(e => e.Type, StringComparer.Ordinal)];
    }

    /// <inheritdoc />
    public CliEventCatalogEntry? Find(string type)
    {
        lock (_lock) return _entries.GetValueOrDefault(type);
    }

    /// <inheritdoc />
    public IReadOnlyList<CliEventCatalogEntry> Search(string? q) =>
        [.. All().Where(e => CliListPage.Matches(q, e.Type, e.Description))];
}

/// <summary>Collects the declarations of <c>CliBuilder.AddEventsOnce</c>.</summary>
public sealed class CliEventCatalogBuilder
{
    internal List<CliEventDeclaration> Entries { get; } = [];

    /// <summary>Declares an event the plugin publishes.</summary>
    /// <param name="type">The event type, <c>namespace:name</c>.</param>
    /// <param name="description">One line.</param>
    /// <param name="group">The heading the catalog groups it under, usually the plugin's name.</param>
    /// <param name="permission">The permission of its audience (also the audience of <c>events publish</c>).</param>
    /// <param name="schema">JSON Schema of the event's data.</param>
    /// <param name="sample">An example of the event's data.</param>
    /// <param name="publishable">Whether <c>events publish</c> and the <c>publish_event</c> step may publish it (default false: only the declaring plugin does).</param>
    public CliEventCatalogBuilder Add(string type, string description, string group, string? permission = null,
        System.Text.Json.Nodes.JsonObject? schema = null, System.Text.Json.Nodes.JsonObject? sample = null, bool publishable = false)
    {
        Entries.Add(new CliEventDeclaration(type, description, group, permission, schema, sample, publishable));
        return this;
    }
}

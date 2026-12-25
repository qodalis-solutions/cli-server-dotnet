using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Controllers;

namespace Qodalis.Cli.Events;

/// <summary>Default <see cref="ICliEventCatalog"/>: the event types of the core and the plugins, one per type.</summary>
public sealed class CliEventCatalog : ICliEventCatalog
{
    /// <summary>The source of the custom types an administrator declares at runtime.</summary>
    public const string CustomSource = "custom";

    private readonly object _lock = new();
    private readonly Dictionary<string, CliEventCatalogEntry> _entries = new(StringComparer.Ordinal);
    private IReadOnlyList<CliEventCatalogEntry>? _sorted;
    private readonly Dictionary<string, List<string>> _warnings = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public IReadOnlyList<string> DeprecationWarnings
    {
        get
        {
            lock (_lock) return [.. _warnings.Select(w => $"the plugin {w.Key} declares events without an audience or a schema (or with the deprecated permission): {string.Join(", ", w.Value)}")];
        }
    }

    /// <inheritdoc />
    public void Remove(string source)
    {
        lock (_lock)
        {
            foreach (var type in _entries.Where(e => e.Value.Source == source).Select(e => e.Key).ToList()) _entries.Remove(type);
            _warnings.Remove(source);
            _sorted = null;
        }
    }

    /// <summary>Makes the entries of <paramref name="source"/> exactly <paramref name="declarations"/> (adds, changes and removes); a type another source declares is left alone.</summary>
    public void ReplaceSource(string source, IEnumerable<CliEventDeclaration> declarations)
    {
        lock (_lock)
        {
            foreach (var type in _entries.Where(e => e.Value.Source == source).Select(e => e.Key).ToList()) _entries.Remove(type);
            // The warnings of the old declarations go with them: replaced ones are checked afresh by the Add below
            _warnings.Remove(source);
            _sorted = null;
            foreach (var declaration in declarations)
                if (!_entries.ContainsKey(declaration.Type)) Add(source, [declaration]);
        }
    }

    /// <summary>Removes one type (a custom type being changed or deleted).</summary>
    public void RemoveType(string type)
    {
        lock (_lock)
        {
            if (_entries.Remove(type)) _sorted = null;
        }
    }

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
                    var (audience, deprecated) = CliEventPolicy.Normalize(declaration);
                    var schema = declaration.Schema == null ? null : CliEventPolicy.TypedSchema(declaration.Schema, declaration.Sample);
                    // A declaration without a schema (an older plugin) gets one from the keys of its sample
                    if (schema == null && audience.Kind != CliEventAudienceKind.Internal)
                    {
                        schema = CliEventPolicy.SchemaFromSample(declaration.Sample);
                        deprecated = true;
                    }
                    if (deprecated)
                    {
                        if (!_warnings.TryGetValue(source, out var list)) _warnings[source] = list = [];
                        list.Add(declaration.Type);
                    }
                    fresh[declaration.Type] = new CliEventCatalogEntry
                    {
                        Type = declaration.Type,
                        Description = declaration.Description,
                        Group = declaration.Group,
                        Source = source,
                        Audience = audience,
                        Deprecated = deprecated,
                        Local = declaration.Local,
                        Triggers = declaration.Triggers ?? !declaration.Local,
                        History = declaration.History ?? true,
                        Schema = schema,
                        Sample = declaration.Sample,
                        Publishable = declaration.Publishable,
                        Custom = source == CustomSource,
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
    /// <param name="permission">Deprecated: write <paramref name="audience"/>.</param>
    /// <param name="schema">JSON Schema of the event's data: only the top-level properties it names leave the server (see <see cref="CliEventPolicy.Fields"/>).</param>
    /// <param name="sample">An example of the event's data.</param>
    /// <param name="publishable">Whether <c>events publish</c> and the <c>publish_event</c> step may publish it (default false: only the declaring plugin does).</param>
    /// <param name="audience">Who may receive it outside the server's own code.</param>
    /// <param name="local">Published local whatever the caller passes: it never leaves the process.</param>
    /// <param name="triggers">Whether the type may start or resume automation (default true; false for local types).</param>
    /// <param name="history">Whether the bus keeps the type in its history ring (default true; false for high-volume plumbing).</param>
    public CliEventCatalogBuilder Add(string type, string description, string group, string? permission = null,
        System.Text.Json.Nodes.JsonObject? schema = null, System.Text.Json.Nodes.JsonObject? sample = null, bool publishable = false,
        CliEventAudienceSpec? audience = null, bool local = false, bool? triggers = null, bool? history = null)
    {
        Entries.Add(new CliEventDeclaration(type, description, group, permission, schema, sample, publishable, audience, local, triggers, history));
        return this;
    }
}

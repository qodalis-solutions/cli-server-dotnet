using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Qodalis.Cli.Abstractions.Events;

/// <summary>
/// An event type a plugin (or the core) publishes, listed by the event catalog
/// (<c>GET /api/v1/qcli/events/catalog</c>, the <c>events catalog</c> command).
/// </summary>
/// <param name="Type">The event type, <c>namespace:name</c> (e.g. <c>job:completed</c>).</param>
/// <param name="Description">One line.</param>
/// <param name="Group">The heading the catalog groups it under, usually the plugin's name.</param>
/// <param name="Permission">The permission of the event's audience; also what <c>events publish</c> uses as the audience.</param>
/// <param name="Schema">JSON Schema of the event's data.</param>
/// <param name="Sample">An example of the event's data.</param>
public sealed record CliEventDeclaration(
    string Type,
    string Description,
    string Group,
    string? Permission = null,
    JsonObject? Schema = null,
    JsonObject? Sample = null,
    bool Publishable = false);

/// <summary>A declaration in the catalog: what was declared and by whom.</summary>
public sealed record CliEventCatalogEntry
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("description")] public required string Description { get; init; }
    [JsonPropertyName("group")] public required string Group { get; init; }

    /// <summary>The plugin id that declared it (<c>core</c> for the server itself).</summary>
    [JsonPropertyName("source")] public required string Source { get; init; }

    [JsonPropertyName("permission")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Permission { get; init; }

    [JsonPropertyName("schema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Schema { get; init; }

    [JsonPropertyName("sample")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Sample { get; init; }

    /// <summary>Whether <c>events publish</c> and the <c>publish_event</c> step may publish this type (default false: a declared type belongs to the plugin that declares it, so nobody can forge it).</summary>
    [JsonPropertyName("publishable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Publishable { get; init; }
}

/// <summary>
/// The event types the core and the plugins publish. A type has one source: declaring it again from the same source is
/// ignored (a plugin added twice), from another source throws. One singleton per server, in the container.
/// </summary>
public interface ICliEventCatalog
{
    /// <summary>Declares the events of <paramref name="source"/> (a plugin id, <c>core</c> for the server itself). Nothing is added when one entry fails.</summary>
    /// <exception cref="InvalidOperationException">A type is already declared by another source (the message names both).</exception>
    void Add(string source, IEnumerable<CliEventDeclaration> declarations);

    /// <summary>Every declaration, sorted by type (ordinal).</summary>
    IReadOnlyList<CliEventCatalogEntry> All();

    /// <summary>The declaration of <paramref name="type"/>, or null.</summary>
    CliEventCatalogEntry? Find(string type);

    /// <summary>The declarations whose type or description contains <paramref name="q"/> (ignoring case), sorted by type; all when <paramref name="q"/> is empty.</summary>
    IReadOnlyList<CliEventCatalogEntry> Search(string? q);
}

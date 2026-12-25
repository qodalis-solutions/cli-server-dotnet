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
/// <param name="Permission">Deprecated: write <paramref name="Audience"/>. Accepted from plugins outside the server repositories (one warning per plugin); it means <c>{ permission }</c>.</param>
/// <param name="Schema">JSON Schema of the event's data: only the top-level properties it names leave the server.</param>
/// <param name="Sample">An example of the event's data.</param>
/// <param name="Publishable">Whether <c>events publish</c>, the HTTP route and the <c>publish_event</c> step may publish this type (default false).</param>
/// <param name="Audience">Who may receive it outside the server's own code (required; without it, and without <paramref name="Permission"/>, the type is internal).</param>
/// <param name="Local">Published local whatever the caller passes: it never leaves the process.</param>
/// <param name="Triggers">Whether the type may start or resume automation (default true; false for local types).</param>
public sealed record CliEventDeclaration(
    string Type,
    string Description,
    string Group,
    string? Permission = null,
    JsonObject? Schema = null,
    JsonObject? Sample = null,
    bool Publishable = false,
    CliEventAudienceSpec? Audience = null,
    bool Local = false,
    bool? Triggers = null,
    bool? History = null);

/// <summary>A declaration in the catalog: what was declared and by whom.</summary>
public sealed record CliEventCatalogEntry
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("description")] public required string Description { get; init; }
    [JsonPropertyName("group")] public required string Group { get; init; }

    /// <summary>The plugin id that declared it (<c>core</c> for the server itself).</summary>
    [JsonPropertyName("source")] public required string Source { get; init; }

    /// <summary>Who may receive it outside the server's own code (an undeclared type is internal).</summary>
    [JsonPropertyName("audience")] public required CliEventAudienceSpec Audience { get; init; }

    /// <summary>Whether a plugin declared it with the deprecated <c>permission</c> or without an audience (the catalog warned once).</summary>
    [JsonIgnore] public bool Deprecated { get; init; }

    /// <summary>Published local: it never leaves the process.</summary>
    [JsonPropertyName("local")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Local { get; init; }

    /// <summary>Whether the type may start or resume automation.</summary>
    [JsonPropertyName("triggers")]
    public bool Triggers { get; init; } = true;

    /// <summary>Whether the bus keeps the type in its history ring (false for high-volume plumbing such as <c>cache:invalidated</c>).</summary>
    [JsonIgnore]
    public bool History { get; init; } = true;

    /// <summary>Declared by an administrator at runtime (<c>events.types</c>).</summary>
    [JsonPropertyName("custom")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Custom { get; init; }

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
    /// <remarks>An entry without an audience (or with the deprecated <c>Permission</c>) is accepted and counted in <see cref="DeprecationWarnings"/>.</remarks>
    /// <exception cref="InvalidOperationException">A type is already declared by another source (the message names both).</exception>
    void Add(string source, IEnumerable<CliEventDeclaration> declarations);

    /// <summary>Every declaration, sorted by type (ordinal).</summary>
    IReadOnlyList<CliEventCatalogEntry> All();

    /// <summary>One line per source whose declarations used the deprecated <c>permission</c>, had no audience or no schema (logged once per plugin at start).</summary>
    IReadOnlyList<string> DeprecationWarnings => [];

    /// <summary>Removes the declarations of <paramref name="source"/> (a plugin removed at runtime, the custom types being replaced).</summary>
    void Remove(string source) { }

    /// <summary>The declaration of <paramref name="type"/>, or null.</summary>
    CliEventCatalogEntry? Find(string type);

    /// <summary>The declarations whose type or description contains <paramref name="q"/> (ignoring case), sorted by type; all when <paramref name="q"/> is empty.</summary>
    IReadOnlyList<CliEventCatalogEntry> Search(string? q);
}

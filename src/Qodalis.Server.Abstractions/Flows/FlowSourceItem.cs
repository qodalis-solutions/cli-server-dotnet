using System.Text.Json.Nodes;
using Qodalis.Server.Definitions;

namespace Qodalis.Server.Abstractions.Flows;

/// <summary>
/// What a flow definition source loads: YAML or JSON <see cref="Text"/>, or a <see cref="Definition"/> object in the document form; <see cref="Detail"/> names
/// where it came from (the file, relative to the source's base directory; <c>code[0]</c>). <see cref="Hash"/> is an optional content hash: when every item
/// of a load keeps its detail and hash, the load is not read again.
/// </summary>
public sealed record FlowSourceItem(string? Text, JsonNode? Definition, string Detail, string? Hash = null)
{
    /// <summary>A flow written as text (a document, or several separated by <c>---</c>).</summary>
    public static FlowSourceItem FromText(string text, string detail, string? hash = null) => new(text, null, detail, hash);

    /// <summary>A flow written as an object in the document form (<c>{ name, trigger, steps }</c>).</summary>
    public static FlowSourceItem FromDefinition(JsonNode definition, string detail) => new(null, definition, detail);

    /// <summary>Use as <c>ItemFingerprint</c>: an item with a hash is not read again while it keeps it.</summary>
    public static string? Fingerprint(FlowSourceItem item) => item.Hash == null ? null : $"{item.Detail}\0{item.Hash}";
}

/// <summary>
/// Flow definition sources a plugin shares with the flows plugin, without referencing it: register an implementation in DI
/// (<c>services.AddSingleton&lt;IFlowDefinitionSourceProvider, MyFlows&gt;()</c>), the twin of the Node service <c>flows.definitionSources:&lt;pluginId&gt;</c>.
/// The flows plugin collects every provider when it starts and again when plugins change (<c>server:plugins-changed</c>); a plugin whose list becomes empty
/// loses its sources, and the flows of a source that is gone are disabled and marked missing.
/// </summary>
public interface IFlowDefinitionSourceProvider
{
    /// <summary>The plugin's id (the group of its sources).</summary>
    string PluginId { get; }

    /// <summary>The sources (read at every collection). Their ids may not be <c>code</c> or <c>ui</c> and must be unique on the server.</summary>
    IEnumerable<IDefinitionSource<FlowSourceItem>> Sources { get; }
}

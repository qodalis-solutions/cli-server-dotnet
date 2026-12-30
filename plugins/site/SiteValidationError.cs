using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A problem found in a page document. <see cref="Path"/> and <see cref="Code"/> are the contract (the engine's vectors compare them); the message is for people.</summary>
/// <param name="Path">Like <c>blocks[2].children[0].settings.items[1].title</c>; <c>""</c> for the whole document.</param>
/// <param name="BlockId">The id of the block the error is in, when it has a valid one.</param>
public sealed record SiteValidationError(string Path, string? BlockId, string Code, string Message);

/// <summary>The ids that exist in the site, switching on the <c>unknown_*</c> checks.</summary>
/// <param name="Collections">Collection id (<c>&lt;source&gt;/&lt;collection&gt;</c>) to what the site may use. Null (with refs given) means no collection is known.</param>
/// <param name="ItemPages">Page id to the collection of that item page; only for the <c>not_an_item_collection</c> check of a list's item page (null: not checked).</param>
public sealed record SiteRefs(
    IEnumerable<string> MediaIds,
    IEnumerable<string> FormIds,
    IEnumerable<string> PageIds,
    IReadOnlyDictionary<string, SiteCollectionInfo>? Collections = null,
    IReadOnlyDictionary<string, string>? ItemPages = null);

/// <summary>One public field of a collection (name matches <c>[A-Za-z][A-Za-z0-9_]{0,63}</c>; type text, longtext, markdown, number, boolean, date, url, image or list).</summary>
public sealed record SiteCollectionField(string Name, string Type);

/// <summary>A collection the site may use: its key field (null: no item pages) and its public fields.</summary>
public sealed record SiteCollectionInfo(string? KeyField, IReadOnlyList<SiteCollectionField> Fields);

/// <summary>
/// The page that holds a document, for the page's own checks. <c>Kind</c> is <c>page</c> (the default) or <c>item</c>; the values are raw JSON
/// so a wrong type is reported (<c>invalid_option</c> / <c>invalid_type</c>), not lost.
/// </summary>
public sealed record SitePageContext(JsonNode? Kind = null, JsonNode? ItemCollection = null)
{
    public static SitePageContext Item(string collection) => new("item", collection);
}

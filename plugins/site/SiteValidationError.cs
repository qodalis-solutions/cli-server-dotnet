using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A problem found in a page document. <see cref="Path"/> and <see cref="Code"/> are the contract (the engine's vectors compare them); the message is for people.</summary>
/// <param name="Path">Like <c>blocks[2].children[0].settings.items[1].title</c>; <c>""</c> for the whole document.</param>
/// <param name="BlockId">The id of the block the error is in, when it has a valid one.</param>
public sealed record SiteValidationError(string Path, string? BlockId, string Code, string Message);

/// <summary>
/// The ids that exist in the site, switching on the <c>unknown_*</c> checks of <see cref="SiteDocuments.Validate"/>. A list that is null is an
/// empty list (every id of that kind is unknown) for media, forms and pages; the optional kinds below are not checked when null.
/// </summary>
/// <param name="Collections">Collection id (<c>&lt;source&gt;/&lt;collection&gt;</c>) to what the site may use. Null (with refs given) means no collection is known.</param>
/// <param name="ItemPages">Page id to the collection of that item page; only for the <c>not_an_item_collection</c> check of a list's item page (null: not checked).</param>
/// <param name="MenuIds">Ids of the site's menus (<c>menu</c> fields, <c>unknown_menu</c>); null: not checked.</param>
/// <param name="Parts">Part id to its kind (<c>header</c>, <c>footer</c> or <c>shared</c>): the parts of the site (<c>part</c> fields: <c>unknown_part</c>, <c>wrong_part_kind</c>); null: not checked.</param>
/// <param name="ActionIds">Ids of the site's actions (<c>{ "type": "action", "actionId" }</c> links, <c>unknown_action</c>); null: not checked.</param>
/// <param name="TextNames">Names of the site's texts (<c>{ "bind": { "text": name } }</c> values, <c>unknown_text</c>); null: not checked.</param>
/// <param name="PaletteIds">Ids of the theme's palette colours (<c>palette:&lt;id&gt;</c> in a style, else <c>invalid_style</c>; see <see cref="SiteTheme.PaletteIds"/>); null: not checked.</param>
public sealed record SiteRefs(
    IEnumerable<string> MediaIds,
    IEnumerable<string> FormIds,
    IEnumerable<string> PageIds,
    IReadOnlyDictionary<string, SiteRefCollection>? Collections = null,
    IReadOnlyDictionary<string, string>? ItemPages = null,
    IEnumerable<string>? MenuIds = null,
    IReadOnlyDictionary<string, string>? Parts = null,
    IEnumerable<string>? PaletteIds = null,
    IEnumerable<string>? TextNames = null,
    IEnumerable<string>? ActionIds = null);

/// <summary>One public field of a collection (name matches <c>[A-Za-z][A-Za-z0-9_]{0,63}</c>; type text, longtext, markdown, number, boolean, date, url, image or list).</summary>
public sealed record SiteRefField(string Name, string Type);

/// <summary>A collection the site may use: its key field (null: no item pages) and its public fields.</summary>
public sealed record SiteRefCollection(string? KeyField, IReadOnlyList<SiteRefField> Fields);

/// <summary>
/// The page that holds a document, for the page's own checks. <c>Kind</c> is <c>page</c> (the default) or <c>item</c>; the values are raw JSON
/// so a wrong type is reported (<c>invalid_option</c> / <c>invalid_type</c>), not lost. <c>Part</c> (<c>header</c>, <c>footer</c> or <c>shared</c>): the document is
/// the document of a part of that kind, not of a page, so a <c>shared</c> block in it is <c>shared_in_part</c>.
/// </summary>
public sealed record SitePageContext(JsonNode? Kind = null, JsonNode? ItemCollection = null, string? Part = null)
{
    public static SitePageContext Item(string collection) => new("item", collection);

    /// <summary>The context of the document of a part (any kind, <c>snippet</c> and <c>template</c> included: only header, footer and shared are checked as parts; the others are page documents, so pass null for them).</summary>
    public static SitePageContext OfPart(string kind) => new(null, null, kind);
}

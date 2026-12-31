using System.Text.Json.Nodes;

namespace Qodalis.Server.Abstractions.Site;

/// <summary>
/// Blocks that another plugin adds to the site builder (block packs): a plugin shares nothing, it asks the site plugin's service <see cref="SiteBlocksConstants.Service"/> (<c>plugins.Get&lt;ISiteBlocks&gt;("site.blocks")</c>)
/// and, when it is there, registers its pack. A pack is a theme's own blocks without the look: <c>{ id, name, blocks, css?, js?, files, publicRoutes? }</c> (JSON; a file is <c>{ path, content }</c> for text or
/// <c>{ path, base64 }</c> for bytes). The site plugin checks it with the engine's rules and never throws, so a plugin with a bad pack still loads. This server never renders: the blocks of a pack are rendered
/// in the browser of the person who builds the site, and the site plugin only validates, bundles and serves the pack's files.
/// </summary>
public interface ISiteBlocks
{
    /// <summary>
    /// Checks and holds a pack (a copy of it). <paramref name="plugin"/> is the id of the registering plugin (default: the pack id up to the first <c>-</c>): the pack id is that id or starts with <c>&lt;plugin&gt;-</c>, its
    /// <c>publicRoutes</c> (at most 8) are under <c>/api/qd/&lt;plugin&gt;/public/</c>, a pack held for another plugin is never replaced, and a loaded plugin must have declared the capability <c>site-blocks</c>
    /// (<c>visitor-scripts</c> too for a pack with scripts). The same plugin registering the same id again replaces it. An owner that is neither a loaded plugin nor an owner the host named is refused (<c>owner_unknown</c>). In-process plugins are trusted code: the owner binding prevents mistakes and honest plugins acting in another's name, it is not a sandbox.
    /// </summary>
    SiteBlockPackResult Register(JsonObject pack, string? plugin = null);

    /// <summary>Removes a pack; true when it was there. Sites that use its blocks show placeholders.</summary>
    bool Unregister(string id);

    /// <summary>Whether the pack is registered and not switched off.</summary>
    bool Has(string id);

    /// <summary>Whether a page of this origin is served by a site on its own host name (a plugin sends CORS headers to exactly those pages); false when the site plugin cannot tell.</summary>
    Task<bool> OriginAllowedAsync(string origin);
}

/// <summary>The outcome of <see cref="ISiteBlocks.Register"/>: <c>errors</c> and <c>warnings</c> are <c>{ path, code, message }</c>.</summary>
public sealed record SiteBlockPackResult(bool Ok, IReadOnlyList<SiteBlockPackIssue> Errors, IReadOnlyList<SiteBlockPackIssue> Warnings);

/// <summary>A problem found in a pack.</summary>
public sealed record SiteBlockPackIssue(string Path, string Code, string Message);

/// <summary>Names of block packs.</summary>
public static class SiteBlocksConstants
{
    /// <summary>The service name the site plugin shares its <see cref="ISiteBlocks"/> under.</summary>
    public const string Service = "site.blocks";

    /// <summary>Capabilities a plugin must declare to register a pack (see <c>Capabilities</c> of a plugin entry).</summary>
    public const string CapabilityBlocks = "site-blocks";

    /// <summary>The capability a pack with scripts needs besides <see cref="CapabilityBlocks"/>.</summary>
    public const string CapabilityScripts = "visitor-scripts";
}

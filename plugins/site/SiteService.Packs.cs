using System.Text;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>Blocks from other plugins (block packs): listing and switching them, their files, and what a pack's blocks cannot do on a page whose theme script is sandboxed.</summary>
public sealed partial class SiteService
{
    /// <summary><c>GET /block-packs</c>: the packs the plugins registered (<c>site.blocks</c>), by id, paged: <c>{ items, total }</c>.</summary>
    public JsonObject ListBlockPacks(IReadOnlyDictionary<string, string?>? query)
    {
        var (page, size, _) = SiteValidation.PageParams(query);
        var (items, total) = Blocks.List(page, size);
        return new JsonObject { ["items"] = Arr(items.Select(i => (JsonNode?)i.ToJson())), ["total"] = total };
    }

    /// <summary><c>GET /block-packs/{id}</c>.</summary>
    public JsonObject GetBlockPack(string id) => Blocks.Get(id).ToJson();

    /// <summary><c>GET /block-packs/{id}/files/{path}</c>: a stylesheet, script, picture or font of a pack (the templates are never sent).</summary>
    public (string ContentType, byte[] Bytes, string Hash) GetBlockPackFile(string id, string path) => Blocks.File(id, path);

    /// <summary>
    /// <c>POST /block-packs/{id}/disable|enable</c> and <c>PUT /block-packs/{id}/disabled</c> (<c>site:admin</c>): switches a pack off or on (the setting <c>disabledBlockPacks</c>). A switched-off pack's blocks leave the
    /// catalogue and its scripts are not allowed on a page. 404 for a pack no plugin registered.
    /// </summary>
    public async Task<JsonObject> SetBlockPackDisabledAsync(string id, bool disabled, SiteCaller caller)
    {
        Require(caller, SitePermissions.Admin);
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"^[a-z][a-z0-9-]{1,39}\z") || !Blocks.Registered(id)) throw new SiteException("block pack not found", 404, null, "not_found");
        var was = Blocks.IsDisabled(id);
        await Blocks.SetDisabledAsync(id, disabled);
        // the pages of a site that shows a block of the pack change (the block turns into a placeholder, its script stops), so they are out of date
        if (was != disabled) await Store.BumpSourceAsync(await SitesShowingPackAsync(id));
        await AuditAsync(disabled ? "site.blockpack.disable" : "site.blockpack.enable", caller, $"blockpack:{id}", $"Block pack \"{id}\" {(disabled ? "switched off" : "switched on")}", new() { ["packId"] = id });
        return Blocks.Get(id).ToJson();
    }

    /// <summary>The ids of the sites whose live version has a block of the pack in one of its pages (as they are now) or in a part.</summary>
    private async Task<List<string>> SitesShowingPackAsync(string packId)
    {
        var found = new List<string>();
        foreach (var site in await Store.ListSitesAsync())
        {
            if (site.ActiveVersionId == null || await Store.GetVersionAsync(site.ActiveVersionId) is not { } live) continue;
            var inLive = live.Routes.Select(r => r.PageId).ToHashSet(StringComparer.Ordinal);
            var documents = new JsonArray();
            foreach (var page in await Store.ListPagesAsync(site.Id)) if (inLive.Contains(page.Id)) documents.Add(page.Document.DeepClone());
            foreach (var part in await Store.ListPartsAsync(site.Id)) documents.Add(part.Document.DeepClone());
            if (BlockTypesOf(documents).Any(t => t.StartsWith(packId + ":", StringComparison.Ordinal))) found.Add(site.Id);
        }
        return found;
    }

    /// <summary>
    /// The blocks of packs that name <c>publicRoutes</c> on a page whose theme script runs sandboxed (an uploaded theme's script, none of the owner's): the page has no origin, so the block cannot reach its data.
    /// <paramref name="documents"/> is the text of the pages and parts.
    /// </summary>
    private async Task<List<JsonObject>> OriginWarningsAsync(string? themeId, JsonNode? scripts, JsonNode? documents)
    {
        var found = new List<JsonObject>();
        var record = themeId != null ? await Store.GetThemeAsync(themeId) : null;
        if (record == null || !record.HasScripts || !ThemeScriptsActive(record) || IsTrustedTheme(record)) return found;
        if ((scripts as JsonArray ?? []).OfType<JsonObject>().Any(x => SiteValidation.AsBool(x["enabled"]) == true)) return found;
        // the block types the documents really use (the blocks of the trees), not a text that happens to contain "type":"..."
        var used = BlockTypesOf(documents);
        foreach (var pack in Blocks.BundlePacks())
        {
            if (pack["publicRoutes"] is not JsonArray { Count: > 0 }) continue;
            foreach (var block in (pack["blocks"] as JsonArray ?? []).OfType<JsonObject>())
                if (SiteValidation.AsString(block["type"]) is { } type && used.Contains(type))
                    found.Add(new JsonObject { ["code"] = "pack_needs_origin", ["params"] = new JsonObject { ["block"] = type, ["pack"] = SiteValidation.AsString(pack["id"]), ["theme"] = record.Id } });
        }
        return found;
    }

    /// <summary>The types of the blocks in documents, at any depth (<see cref="SiteTree"/>): a text that merely contains <c>"type":"x"</c> is not a block, nor is a setting named type.</summary>
    public static HashSet<string> BlockTypesOf(JsonNode? documents) => SiteTree.BlockTypesOf(documents);

    /// <summary>The same as publish warnings (text), for a bundle about to become a version.</summary>
    private async Task<List<string>> PackOriginTextsAsync(JsonObject bundle)
    {
        var documents = new JsonArray(bundle["pages"]?.DeepClone(), bundle["parts"]?.DeepClone());
        var found = await OriginWarningsAsync(SiteValidation.AsString(bundle["theme"]?["id"]), bundle["site"]?["scripts"], documents);
        return found.Select(w => $"pack_needs_origin: The block {Str(w["params"]!["block"])} ({Str(w["params"]!["pack"])}) cannot load its data on this page while the script of the theme \"{Str(w["params"]!["theme"])}\" is sandboxed; trust the theme or switch its script off").ToList();
    }

    /// <summary><c>packWarnings</c> of a site: what its live version has that the sandbox of its theme's script stops (<c>GET /sites/{id}</c> and <c>GET /sites/{id}/scripts</c>, next to <c>themeScripts</c>).</summary>
    public async Task<JsonArray> PackOriginWarningsAsync(SiteRecord site)
    {
        if (site.ActiveVersionId == null || await Store.GetVersionAsync(site.ActiveVersionId) is not { } version || version.ThemeId == null) return [];
        var ids = version.Routes.Select(r => r.PageId).ToHashSet(StringComparer.Ordinal);
        var pages = (await Store.ListPagesAsync(site.Id)).Where(p => ids.Contains(p.Id)).ToList();
        var olds = await PublishedRevisionsAsync(pages);
        var documents = new JsonArray();
        foreach (var p in pages) documents.Add((olds.TryGetValue(p.Id, out var old) ? old.Snapshot.Document : p.Snapshot().Document)?.DeepClone());
        foreach (var part in await Store.ListPartsAsync(site.Id)) documents.Add(part.Document?.DeepClone());
        return Arr((await OriginWarningsAsync(version.ThemeId, site.Scripts, documents)).Select(w => (JsonNode?)w));
    }
}

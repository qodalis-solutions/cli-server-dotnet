using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>How deep an event is in a chain of work: what a step of a flow raises is one hop deeper than its run, with the run's correlation id (the flows plugin's loop guard).</summary>
public sealed record SiteEventChain(int Hops, string? CorrelationId);

public sealed partial class SiteService
{
    /// <summary>What is behind the work being done: a step of a flow (its run's depth and correlation id travel into the events the work raises) or a build the server started by itself.</summary>
    private sealed record CauseScope(int? Hops, string? CorrelationId, string Cause);

    private static readonly AsyncLocal<CauseScope?> CauseStore = new();

    /// <summary>Runs <paramref name="work"/> as a step of a flow run: the events it raises are one hop deeper than the run, with its correlation id. Without a flow (<paramref name="hops"/> null) it just runs.</summary>
    public async Task<T> WithFlowAsync<T>(int? hops, string? correlationId, Func<Task<T>> work)
    {
        if (hops == null) return await work();
        var outer = CauseStore.Value;
        CauseStore.Value = new CauseScope(hops, correlationId, "flow");
        try { return await work(); }
        finally { CauseStore.Value = outer; }
    }

    /// <summary><c>flow</c> for what a step of a flow caused, <c>auto</c> for a build the server started by itself, <c>person</c> otherwise.</summary>
    private static string CauseNow() => CauseStore.Value?.Cause ?? "person";

    private static SiteEventChain? ChainNow() => CauseStore.Value is { Hops: { } hops } scope ? new SiteEventChain(hops + 1, scope.CorrelationId) : null;

    /// <summary>A menu of a site by id or exact name.</summary>
    public async Task<(string Id, string Name)?> FindMenuAsync(string siteId, string reference)
    {
        var menus = await Store.ListMenusAsync(siteId);
        var found = menus.FirstOrDefault(m => m.Id == reference) ?? menus.FirstOrDefault(m => m.Name == reference);
        return found == null ? null : (found.Id, found.Name);
    }

    /// <summary>The site a page, a part or a menu belongs to (for a step that keeps a flow inside its site); 404 <c>not_found</c> for an id that is none.</summary>
    public async Task<string> OwnerSiteIdAsync(string kind, string id)
    {
        string? siteId = null;
        if (ValidId(id))
            siteId = kind switch
            {
                "page" => (await Store.GetPageAsync(id))?.SiteId,
                "part" => (await Store.GetPartAsync(id))?.SiteId,
                "menu" => (await Store.GetMenuAsync(id))?.SiteId,
                _ => null,
            };
        return siteId ?? throw new SiteException($"{kind} not found", 404, null, "not_found");
    }

    /// <summary>The site a submission belongs to (for a step that keeps a flow scoped to its site).</summary>
    public async Task<string> SubmissionSiteIdAsync(string id) => (await RequireSubmissionAsync(id)).SiteId;

    /// <summary>
    /// Sets fields of blocks of a page (draft) or of a part by block id: <paramref name="edits"/> is <c>{ blockId: { field: value } }</c>; the values replace the block's settings of the same name.
    /// An unknown block is 400 <c>unknown_block</c>. The page is saved as a new revision (a draft until published); a header or footer part needs <c>site:design</c>.
    /// </summary>
    public async Task<JsonObject> EditBlocksAsync(string? pageId, string? partId, JsonObject edits, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        JsonObject Apply(JsonObject document)
        {
            var missing = new HashSet<string>(edits.Select(e => e.Key), StringComparer.Ordinal);
            var copy = (JsonObject)document.DeepClone();
            void Visit(JsonArray? blocks)
            {
                if (blocks == null) return;
                foreach (var node in blocks)
                {
                    if (node is not JsonObject block) continue;
                    if (SiteValidation.AsString(block["id"]) is { } id && edits[id] is JsonObject fields)
                    {
                        var settings = block["settings"] as JsonObject ?? new JsonObject();
                        foreach (var (key, value) in fields) settings[key] = value?.DeepClone();
                        block["settings"] = settings;
                        missing.Remove(id);
                    }
                    Visit(block["children"] as JsonArray);
                }
            }
            Visit(copy["blocks"] as JsonArray);
            if (missing.Count > 0) throw new SiteException($"no block with the id {string.Join(", ", missing)} in the document", 400, "block", "unknown_block");
            return copy;
        }
        if (pageId != null)
        {
            var (page, _) = await RequirePageAsync(pageId);
            return await UpdatePageAsync(page.Id, new JsonObject { ["revision"] = page.Revision, ["document"] = Apply(page.Document) }, caller);
        }
        var (part, _) = await RequirePartAsync(partId ?? "");
        if (IsChromeKind(part.Kind)) Require(caller, SitePermissions.Design);
        return await UpdatePartAsync(part.Id, new JsonObject { ["revision"] = part.Revision, ["document"] = Apply(part.Document) }, caller);
    }

    /// <summary>
    /// Adds, changes or removes an item of a menu (by its label, at the top level): <c>add</c> with a link and an optional position, <c>set</c> with an optional new label and link, <c>remove</c>.
    /// A link is <c>{ type: "url", url }</c> or <c>{ type: "page", pageId }</c> (a path such as <c>/about</c> is read as the page of the site). Needs <c>site:edit</c> (<c>site:design</c> for a header or footer menu).
    /// </summary>
    public async Task<JsonObject> SetMenuItemAsync(string menuId, string op, string label, string? newLabel, JsonObject? link, int? position, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var menu = (ValidId(menuId) ? await Store.GetMenuAsync(menuId) : null) ?? throw new SiteException("menu not found", 404);
        async Task<JsonObject> Link(JsonObject? value)
        {
            if (value == null) throw new SiteException("link must be an object: { type: \"url\", url } or { type: \"page\", pageId }", 400, "link");
            if (SiteValidation.AsString(value["type"]) == "page" && SiteValidation.AsString(value["pageId"]) is { } path && path.StartsWith('/'))
            {
                var found = await FindPageAsync(menu.SiteId, path) ?? throw new SiteException($"the site has no page {path}", 400, "link", "unknown_page");
                return new JsonObject { ["type"] = "page", ["pageId"] = found.Id };
            }
            return value;
        }
        var items = new JsonArray([.. menu.Items.Select(i => i?.DeepClone())]);
        var at = -1;
        for (var i = 0; i < items.Count; i++) if (SiteValidation.AsString(items[i]?["label"]) == label) { at = i; break; }
        if (op == "add")
        {
            if (at >= 0) throw new SiteException($"the menu already has an item \"{label}\"", 409, "label", "item_exists");
            var item = new JsonObject { ["label"] = label, ["link"] = await Link(link) };
            items.Insert(Math.Min(Math.Max(position ?? items.Count, 0), items.Count), item);
        }
        else
        {
            if (at < 0) throw new SiteException($"the menu has no item \"{label}\"", 404, "label", "unknown_item");
            if (op == "remove") items.RemoveAt(at);
            else
            {
                var item = (JsonObject)items[at]!;
                item["label"] = newLabel ?? label;
                if (link != null) item["link"] = await Link(link);
            }
        }
        return await UpdateMenuAsync(menuId, new JsonObject { ["items"] = items }, caller);
    }
}

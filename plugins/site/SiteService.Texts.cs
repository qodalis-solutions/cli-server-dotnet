using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// Site texts (named values a block field shows through a binding) and the maintenance of one site (port of the Node plugin's "site texts" and <c>setMaintenance</c>). This server does not
/// render: a text change is saved and goes into the next bundle, so the answer says <c>reason: render_on_client</c> and the Console builds the live site again and uploads it as a version.
/// </summary>
public sealed partial class SiteService
{
    /// <summary>A reference to where a text is bound: a page (<c>pageId</c>, <c>pageTitle</c>) or a part (<c>partId</c>, <c>partName</c>).</summary>
    private sealed record TextUse(string? PageId, string? PageTitle, string? PartId, string? PartName)
    {
        public JsonObject ToJson() => PageId != null
            ? new JsonObject { ["pageId"] = PageId, ["pageTitle"] = PageTitle }
            : new JsonObject { ["partId"] = PartId, ["partName"] = PartName };
    }

    /// <summary><c>GET /sites/{id}/texts</c>: the named texts of a site, by name, paged, each with where it is used (<c>usedBy</c>). Needs <c>site:read</c>.</summary>
    public async Task<JsonObject> ListTextsAsync(string siteId, IReadOnlyDictionary<string, string?>? query, SiteCaller caller)
    {
        Require(caller, SitePermissions.Read);
        var site = await RequireSiteAsync(siteId);
        var usage = await TextUsageAsync(site);
        var all = site.Texts.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => (Name: t.Key, Value: t.Value, Used: usage.GetValueOrDefault(t.Key) ?? [])).ToList();
        return Paged(all, query, t => new JsonObject { ["name"] = t.Name, ["value"] = t.Value, ["usedBy"] = Arr(t.Used.Select(u => (JsonNode?)u.ToJson())) });
    }

    /// <summary>
    /// <c>PUT /sites/{id}/texts/{name}</c> <c>{ value }</c>: sets one named text (a-z, 0-9 and <c>_</c>, starting with a letter, at most 40 characters; at most 100 texts, 2000 characters each, no control
    /// characters). Needs <c>site:edit</c>. A live site is not built again here (it cannot): the answer has <c>rebuilt: false, live: false, reason: render_on_client</c>.
    /// </summary>
    public async Task<JsonObject> SetTextAsync(string siteId, string name, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Edit);
        string? value;
        try
        {
            value = SiteValidation.AsString(body["value"]);
        }
        catch (InvalidOperationException)
        {
            // a lone surrogate: text, but not a valid one
            throw new SiteException($"A text is at most {SiteNamedTexts.MaxLength} characters, without control characters.", 400, "name", "invalid_text_value");
        }
        if (value == null) throw new SiteException("value must be text", 400, "value");
        return await ChangeTextsAsync(siteId, caller, texts => { texts[name] = value; return texts; }, name, "set");
    }

    /// <summary>
    /// <c>DELETE /sites/{id}/texts/{name}</c>: removes a text. A text a page or part shows is refused (409 <c>text_in_use</c>, with <c>usedBy</c>) unless <paramref name="force"/>: then its last value is
    /// written into the pages and parts as plain text first. Needs <c>site:edit</c>.
    /// </summary>
    public async Task DeleteTextAsync(string siteId, string name, SiteCaller caller, bool force = false)
    {
        Require(caller, SitePermissions.Edit);
        var site = await RequireSiteAsync(siteId);
        if (site.Texts.ContainsKey(name))
        {
            var used = (await TextUsageAsync(site)).GetValueOrDefault(name) ?? [];
            if (used.Count > 0 && !force)
                throw new SiteException($"the text \"{name}\" is shown by {used.Count} page(s) or part(s); delete it with force=1 to keep its last value as plain text there", 409, "name", "text_in_use",
                    new Dictionary<string, JsonNode?> { ["usedBy"] = Arr(used.Select(u => (JsonNode?)u.ToJson())) });
            if (used.Count > 0) await FreezeTextAsync(site, name, caller);
        }
        await ChangeTextsAsync(siteId, caller, texts =>
        {
            if (!texts.Remove(name)) throw new SiteException($"the site has no text \"{name}\"", 404, "name", "not_found");
            return texts;
        }, name, "delete");
    }

    private async Task<JsonObject> ChangeTextsAsync(string siteId, SiteCaller caller, Func<Dictionary<string, string>, Dictionary<string, string>> change, string name, string action)
    {
        var (current, changed) = await LockSiteAsync(siteId, async () =>
        {
            var site = await RequireSiteAsync(siteId);
            var texts = change(new Dictionary<string, string>(site.Texts, StringComparer.Ordinal));
            if (SiteNamedTexts.Validate(texts) is { Count: > 0 } errors) throw new SiteException(errors[0].Message, 400, "name", errors[0].Code);
            if (texts.Count == site.Texts.Count && texts.All(t => site.Texts.TryGetValue(t.Key, out var old) && old == t.Value)) return (site, false);
            var next = site with { Texts = texts, Revision = site.Revision + 1, UpdatedAt = Iso() };
            try
            {
                await Store.SaveSiteAsync(next, false, site.Revision);
            }
            catch (SiteRevisionConflictException)
            {
                throw new SiteException("the site was changed by someone else", 409, "revision", "conflict");
            }
            await AuditAsync($"site.text.{action}", caller, $"site:{siteId}", $"Text \"{name}\" {(action == "set" ? "set" : "deleted")}", new() { ["siteId"] = siteId, ["name"] = name });
            return (next, true);
        });
        var answer = new JsonObject { ["name"] = name };
        if (action == "set") answer["value"] = current.Texts.GetValueOrDefault(name) ?? "";
        answer["changed"] = changed;
        answer["rebuilt"] = false;
        // the text is in the next bundle; a live site shows the old one until the client builds again and uploads a version
        if (changed && current.ActiveVersionId != null)
        {
            answer["live"] = false;
            answer["reason"] = "render_on_client";
        }
        return answer;
    }

    /// <summary>Where each text is bound (<c>{ "bind": { "text": name } }</c>) in the draft documents of the pages and parts: name to the pages then the parts that use it. One scan.</summary>
    private async Task<Dictionary<string, List<TextUse>>> TextUsageAsync(SiteRecord site)
    {
        var usage = new Dictionary<string, List<TextUse>>(StringComparer.Ordinal);
        if (site.Texts.Count == 0) return usage;
        void Scan(JsonObject document, TextUse use)
        {
            foreach (var name in BoundTexts(document))
            {
                if (!usage.TryGetValue(name, out var list)) usage[name] = list = [];
                if (!list.Contains(use)) list.Add(use);
            }
        }
        foreach (var p in await Store.ListPagesAsync(site.Id)) Scan(p.Document, new TextUse(p.Id, p.Title, null, null));
        foreach (var part in await Store.ListPartsAsync(site.Id)) Scan(part.Document, new TextUse(null, null, part.Id, part.Name));
        return usage;
    }

    /// <summary>The names of the texts bound anywhere in a document: an object with a <c>bind</c> key whose value is exactly <c>{ "text": "name" }</c> (as the Node scan reads the JSON).</summary>
    private static IEnumerable<string> BoundTexts(JsonNode? node)
    {
        var work = new Stack<JsonNode?>();
        work.Push(node);
        while (work.Count > 0)
        {
            switch (work.Pop())
            {
                case JsonObject o:
                    if (o["bind"] is JsonObject b && b.Count == 1 && b.ContainsKey("text") && SiteValidation.Kind(b["text"]) == System.Text.Json.JsonValueKind.String && SiteValidation.AsString(b["text"]) is { } name)
                        yield return name;
                    foreach (var child in o.Select(kv => kv.Value)) work.Push(child);
                    break;
                case JsonArray a:
                    foreach (var child in a) work.Push(child);
                    break;
            }
        }
    }

    /// <summary>A copy of the document in which every binding to the text is the text's value, as plain text (a deleted text must not leave empty fields).</summary>
    private static JsonNode? FreezeBindings(JsonNode? node, string name, string value)
    {
        switch (node)
        {
            case JsonArray a:
                return new JsonArray(a.Select(x => FreezeBindings(x, name, value)).ToArray());
            case JsonObject o:
                if (o.Count == 1 && o["bind"] is JsonObject b && SiteValidation.AsString(b["text"]) == name) return JsonValue.Create(value);
                var copy = new JsonObject();
                foreach (var (key, child) in o) copy[key] = FreezeBindings(child, name, value);
                return copy;
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>Replaces every binding to the text in the drafts of the pages and parts with the text's last value (each changed page is a new revision, each part is saved).</summary>
    private async Task FreezeTextAsync(SiteRecord site, string name, SiteCaller caller)
    {
        var value = site.Texts.GetValueOrDefault(name) ?? "";
        await LockSiteAsync(site.Id, async () =>
        {
            var now = Iso();
            foreach (var page in await Store.ListPagesAsync(site.Id))
            {
                if (!BoundTexts(page.Document).Contains(name)) continue;
                var next = page with { Document = (JsonObject)FreezeBindings(page.Document, name, value)!, Revision = page.Revision + 1, UpdatedAt = now, UpdatedBy = ActorName(caller) };
                await WritePageAsync(next, false, new RevisionRecord(page.Id, next.Revision, next.Snapshot(), now, ActorName(caller)), page.Revision);
            }
            foreach (var part in await Store.ListPartsAsync(site.Id))
            {
                if (!BoundTexts(part.Document).Contains(name)) continue;
                await WritePartAsync(part with { Document = (JsonObject)FreezeBindings(part.Document, name, value)!, Revision = part.Revision + 1, UpdatedAt = now, UpdatedBy = ActorName(caller) }, false, part.Revision);
            }
        });
    }

    /// <summary>Whether a site is in maintenance (its public form posts answer 503 <c>maintenance</c> with <c>Retry-After</c>, nothing stored).</summary>
    public async Task<bool> InMaintenanceAsync(string siteId, CancellationToken ct = default) =>
        ValidId(siteId) && (await Store.GetSiteAsync(siteId, ct))?.Maintenance != null;

    /// <summary>
    /// <c>POST /sites/{id}/maintenance</c> <c>{ on, message? }</c>: puts one site in maintenance (every address of it answers 503 with the message, up to 300 characters) or takes it out. Needs
    /// <c>site:admin</c>. The server-wide maintenance of the admin plugin stays what it is.
    /// </summary>
    public async Task<JsonObject> SetMaintenanceAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Admin);
        var on = SiteValidation.Boolean(body, "on") ?? throw new SiteException("on must be true or false", 400, "on");
        var message = SiteValidation.Text(body, "message", 300) ?? "";
        return await LockSiteAsync(siteId, async () =>
        {
            var site = await RequireSiteAsync(siteId);
            var next = site with { Maintenance = on ? new SiteMaintenance(message) : null, Revision = site.Revision + 1, UpdatedAt = Iso() };
            try
            {
                await Store.SaveSiteAsync(next, false, site.Revision);
            }
            catch (SiteRevisionConflictException)
            {
                throw new SiteException("the site was changed by someone else", 409, "revision", "conflict");
            }
            await AuditAsync("site.site.maintenance", caller, $"site:{siteId}", $"Maintenance {(on ? "on" : "off")}", new() { ["siteId"] = siteId, ["on"] = on });
            return new JsonObject { ["siteId"] = siteId, ["maintenance"] = on, ["message"] = on ? message : "" };
        });
    }
}

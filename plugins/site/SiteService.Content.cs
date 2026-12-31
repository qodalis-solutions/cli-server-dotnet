using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

public sealed partial class SiteService
{
    private static readonly Regex AllowedUrl = new(@"^(https?://|mailto:|tel:)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SiteRegex.Timeout);
    private static readonly Regex FieldName = new(@"^[a-z][a-z0-9_]{0,39}\z", RegexOptions.Compiled, SiteRegex.Timeout);
    private static readonly string[] ReservedFieldNames = ["website", "_page", "_block", "_consent"];
    private static readonly string[] FieldTypes = ["text", "email", "tel", "url", "number", "date", "textarea", "select", "checkbox"];

    // ---------------------------------------------------------------- menus

    private static JsonObject ReadLink(JsonNode? value, string field, HashSet<string> pageIds)
    {
        if (value is not JsonObject link) throw new SiteException($"{field} must be a link", 400, field);
        var type = SiteValidation.AsString(link["type"]);
        if (type == "page")
        {
            if (SiteValidation.AsString(link["pageId"]) is not { } pageId || !pageIds.Contains(pageId)) throw new SiteException($"{field}: the page does not exist in this site", 400, field, "unknown_page");
            return new JsonObject { ["type"] = "page", ["pageId"] = pageId };
        }
        if (type == "url")
        {
            var url = SiteValidation.AsString(link["url"]) is { } u ? SiteValidation.JsTrim(SiteValidation.StripNul(u)) : "";
            var ok = AllowedUrl.IsMatch(url) || (url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)) || url.StartsWith('#');
            if (url == "" || url.Length > 2000 || !ok) throw new SiteException($"{field}: the URL must be http(s), mailto, tel, start with / or #", 400, field, "invalid_link");
            return new JsonObject { ["type"] = "url", ["url"] = url };
        }
        throw new SiteException($"{field} must be a page or a url link", 400, field, "invalid_link");
    }

    private async Task<JsonArray> ReadMenuItemsAsync(JsonNode? value, string siteId)
    {
        if (value is not JsonArray root) throw new SiteException("items must be a list", 400, "items");
        var pageIds = (await Store.ListPagesAsync(siteId)).Select(p => p.Id).ToHashSet();
        var count = 0;
        JsonArray Read(JsonArray list, string path, int depth)
        {
            var result = new JsonArray();
            for (var i = 0; i < list.Count; i++)
            {
                var at = $"{path}[{i}]";
                if (list[i] is not JsonObject raw) throw new SiteException($"{at} must be an object", 400, at);
                if (++count > SiteLimits.MaxMenuItems) throw new SiteException($"a menu has at most {SiteLimits.MaxMenuItems} items", 400, "items", "too_many_items");
                var item = new JsonObject { ["label"] = SiteValidation.Text(raw, "label", 100, required: true), ["link"] = ReadLink(raw["link"], $"{at}.link", pageIds) };
                if (SiteValidation.Boolean(raw, "newTab") == true) item["newTab"] = true;
                if (raw["children"] != null)
                {
                    if (depth >= 1) throw new SiteException($"{at}: a menu has one level of children", 400, $"{at}.children");
                    if (raw["children"] is not JsonArray children) throw new SiteException($"{at}.children must be a list", 400, $"{at}.children");
                    if (children.Count > 0) item["children"] = Read(children, $"{at}.children", depth + 1);
                }
                result.Add(item);
            }
            return result;
        }
        return Read(root, "items", 0);
    }

    private static JsonObject MenuJson(MenuRecord m) => new() { ["id"] = m.Id, ["siteId"] = m.SiteId, ["name"] = m.Name, ["items"] = Clone(m.Items), ["updatedAt"] = m.UpdatedAt };

    public async Task<JsonObject> ListMenusAsync(string siteId, IReadOnlyDictionary<string, string?>? query)
    {
        await RequireSiteAsync(siteId);
        return Paged(await Store.ListMenusAsync(siteId), query, m => MenuJson(m));
    }

    public async Task<JsonObject> GetMenuAsync(string id)
    {
        var m = ValidId(id) ? await Store.GetMenuAsync(id) : null;
        return MenuJson(m ?? throw new SiteException("menu not found", 404));
    }

    public async Task<JsonObject> CreateMenuAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Edit);
        await RequireSiteAsync(siteId);
        return await LockSiteAsync(siteId, async () =>
        {
            var id = NewId();
            var name = SiteValidation.Text(body, "name", 100, required: true)!;
            var items = await ReadMenuItemsAsync(body["items"] ?? new JsonArray(), siteId);
            var menu = new MenuRecord(id, siteId, name, items, Iso());
            await Store.SaveMenuAsync(menu, true);
            await AuditAsync("site.menu.create", caller, $"menu:{menu.Id}", $"Menu \"{menu.Name}\" created", new() { ["siteId"] = siteId });
            return MenuJson(menu);
        });
    }

    public async Task<JsonObject> UpdateMenuAsync(string id, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Edit);
        var first = (ValidId(id) ? await Store.GetMenuAsync(id) : null) ?? throw new SiteException("menu not found", 404);
        var site0 = await RequireSiteAsync(first.SiteId);
        // A menu in use as the header or footer menu, or shown by a header or footer part, is part of the site's design
        if (await MenuIsDesignAsync(site0, id)) Require(caller, SitePermissions.Design);
        return await LockSiteAsync(site0.Id, async () =>
        {
            var current = await Store.GetMenuAsync(id) ?? throw new SiteException("menu not found", 404);
            var name = SiteValidation.Text(body, "name", 100, required: body.ContainsKey("name"));
            var menu = current with
            {
                Name = string.IsNullOrEmpty(name) ? current.Name : name,
                Items = body.ContainsKey("items") ? await ReadMenuItemsAsync(body["items"], current.SiteId) : current.Items,
                UpdatedAt = Iso(),
            };
            await Store.SaveMenuAsync(menu, false);
            await AuditAsync("site.menu.update", caller, $"menu:{id}", $"Menu \"{menu.Name}\" changed", new() { ["siteId"] = site0.Id });
            return MenuJson(menu);
        });
    }

    public async Task DeleteMenuAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var first = (ValidId(id) ? await Store.GetMenuAsync(id) : null) ?? throw new SiteException("menu not found", 404);
        var site0 = await RequireSiteAsync(first.SiteId);
        if (await MenuIsDesignAsync(site0, id)) Require(caller, SitePermissions.Design);
        await LockSiteAsync(site0.Id, async () =>
        {
            var menu = await Store.GetMenuAsync(id) ?? throw new SiteException("menu not found", 404);
            var site = await RequireSiteAsync(menu.SiteId);
            var fields = new List<(string, string?)>();
            if (site.HeaderMenuId == id) fields.Add(("headerMenuId", id));
            if (site.FooterMenuId == id) fields.Add(("footerMenuId", id));
            // A `menu` block of a page or a part names its menu too
            var usage = await UsageOfAsync(site.Id, (refs, _) => refs.Menus.Contains(id), fields);
            if (!usage.IsEmpty) throw new SiteException("the menu is in use", 409, null, "in_use", new Dictionary<string, JsonNode?> { ["usage"] = usage.ToJson() });
            await Store.DeleteMenuAsync(id);
            await AuditAsync("site.menu.delete", caller, $"menu:{id}", $"Menu \"{menu.Name}\" deleted", new() { ["siteId"] = site.Id });
        });
    }

    // ---------------------------------------------------------------- forms

    private static JsonArray ReadFormFields(JsonNode? value)
    {
        if (value is not JsonArray list || list.Count < 1 || list.Count > SiteLimits.MaxFormFields) throw new SiteException($"a form has 1 to {SiteLimits.MaxFormFields} fields", 400, "fields");
        var names = new HashSet<string>();
        var result = new JsonArray();
        for (var i = 0; i < list.Count; i++)
        {
            var at = $"fields[{i}]";
            if (list[i] is not JsonObject raw) throw new SiteException($"{at} must be an object", 400, at);
            var name = SiteValidation.AsString(raw["name"]) ?? "";
            if (!FieldName.IsMatch(name) || ReservedFieldNames.Contains(name))
                throw new SiteException($"{at}.name must be lowercase letters, digits and _ starting with a letter (at most 40), and not website, _page, _block or _consent", 400, $"{at}.name");
            if (!names.Add(name)) throw new SiteException($"{at}.name \"{name}\" appears twice", 400, $"{at}.name");
            var type = SiteValidation.AsString(raw["type"]);
            if (type == null || !FieldTypes.Contains(type)) throw new SiteException($"{at}.type must be one of: {string.Join(", ", FieldTypes)}", 400, $"{at}.type");
            var setByFlow = SiteValidation.Boolean(raw, "setByFlow") ?? false;
            // a field only a flow writes is never required of a visitor
            var field = new JsonObject { ["name"] = name, ["label"] = SiteValidation.Text(raw, "label", 100, required: true), ["type"] = type, ["required"] = !setByFlow && (SiteValidation.Boolean(raw, "required") ?? false) };
            if (setByFlow) field["setByFlow"] = true;
            var maxLength = SiteValidation.Integer(raw, "maxLength", 1, 5000);
            if (maxLength != null) field["maxLength"] = maxLength;
            var placeholder = SiteValidation.Text(raw, "placeholder", 200);
            if (!string.IsNullOrEmpty(placeholder)) field["placeholder"] = placeholder;
            if (type == "select")
            {
                if (raw["options"] is not JsonArray options || options.Count < 1 || options.Count > SiteLimits.MaxSelectOptions
                    || options.Any(o => SiteValidation.AsString(o) is not { } s || SiteValidation.JsTrim(s) == "" || s.Length > 200))
                    throw new SiteException($"{at}.options must be 1 to {SiteLimits.MaxSelectOptions} texts", 400, $"{at}.options");
                field["options"] = Arr(options.Select(o => SiteValidation.JsTrim(SiteValidation.AsString(o)!)).Distinct());
            }
            result.Add(field);
        }
        return result;
    }

    private async Task<JsonObject> FormJsonAsync(FormRecord f, IReadOnlyDictionary<string, SubmissionCount>? counts = null)
    {
        counts ??= await Store.SubmissionCountsAsync([f.Id]);
        var c = counts.GetValueOrDefault(f.Id) ?? new SubmissionCount(0, 0);
        return new JsonObject
        {
            ["id"] = f.Id, ["siteId"] = f.SiteId, ["name"] = f.Name, ["fields"] = Clone(f.Fields), ["submitLabel"] = f.SubmitLabel, ["successMessage"] = f.SuccessMessage,
            ["errorMessage"] = f.ErrorMessage, ["consentLabel"] = f.ConsentLabel, ["notify"] = f.Notify, ["moderation"] = f.Moderation, ["retentionDays"] = f.RetentionDays, ["publicFields"] = Arr(f.PublicFields), ["updatedAt"] = f.UpdatedAt,
            ["submissionCount"] = c.Total, ["newCount"] = c.New,
        };
    }

    public async Task<JsonObject> ListFormsAsync(string siteId, IReadOnlyDictionary<string, string?>? query)
    {
        await RequireSiteAsync(siteId);
        var all = await Store.ListFormsAsync(siteId);
        var (_, size, skip) = SiteValidation.PageParams(query);
        var items = all.Skip(skip).Take(size).ToList();
        var counts = await Store.SubmissionCountsAsync(items.Select(f => f.Id).ToList());
        var json = new List<JsonNode?>();
        foreach (var f in items) json.Add(await FormJsonAsync(f, counts));
        return new JsonObject { ["items"] = Arr(json), ["total"] = all.Count };
    }

    private async Task<FormRecord> RequireFormAsync(string id)
    {
        var f = ValidId(id) ? await Store.GetFormAsync(id) : null;
        return f ?? throw new SiteException("form not found", 404);
    }

    public async Task<JsonObject> GetFormAsync(string id) => await FormJsonAsync(await RequireFormAsync(id));

    private sealed record FormFlat(string Name, string SubmitLabel, string SuccessMessage, string ErrorMessage, string? ConsentLabel, bool Notify, bool Moderation, int RetentionDays);

    private static FormFlat ReadFormFlat(JsonObject body, FormRecord? current)
    {
        string Text(string field, int max, string fallback)
        {
            var value = SiteValidation.Text(body, field, max, required: current != null && body.ContainsKey(field));
            return string.IsNullOrEmpty(value) ? fallback : value;
        }
        string? consent;
        if (!body.ContainsKey("consentLabel")) consent = current?.ConsentLabel;
        else
        {
            var c = SiteValidation.Text(body, "consentLabel", 300);
            consent = string.IsNullOrEmpty(c) ? null : c;
        }
        var name = SiteValidation.Text(body, "name", 100, required: current == null || body.ContainsKey("name"));
        return new FormFlat(
            string.IsNullOrEmpty(name) ? current!.Name : name,
            Text("submitLabel", 60, current?.SubmitLabel ?? "Send"),
            Text("successMessage", 500, current?.SuccessMessage ?? "Thank you, your message was sent."),
            Text("errorMessage", 500, current?.ErrorMessage ?? "Something went wrong. Please try again."),
            consent,
            SiteValidation.Boolean(body, "notify") ?? current?.Notify ?? false,
            SiteValidation.Boolean(body, "moderation") ?? current?.Moderation ?? true,
            SiteValidation.Integer(body, "retentionDays", 0, 3650) ?? current?.RetentionDays ?? 0);
    }

    /// <summary><c>publicFields</c>: names of fields of the form (at most 30, no repeats, never <c>id</c> or <c>createdAt</c>); absent: kept, and names of fields that no longer exist are dropped.</summary>
    private static List<string> ReadPublicFields(JsonObject body, JsonArray fields, IReadOnlyList<string>? current = null)
    {
        var names = fields.OfType<JsonObject>().Select(f => SiteValidation.AsString(f["name"]) ?? "").ToHashSet(StringComparer.Ordinal);
        if (!body.ContainsKey("publicFields")) return (current ?? []).Where(n => names.Contains(n) && !SiteData.ReservedFormColumns.Contains(n)).ToList();
        var message = $"publicFields must be a list of at most {SiteLimits.MaxPublicFields} field names of the form, other than id and createdAt";
        if (body["publicFields"] is not JsonArray list || list.Count > SiteLimits.MaxPublicFields) throw new SiteException(message, 400, "publicFields");
        var result = new List<string>();
        foreach (var node in list)
        {
            if (SiteValidation.AsString(node) is not { } name || !names.Contains(name) || SiteData.ReservedFormColumns.Contains(name)) throw new SiteException(message, 400, "publicFields");
            if (!result.Contains(name)) result.Add(name);
        }
        return result;
    }

    public async Task<JsonObject> CreateFormAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Edit);
        await RequireSiteAsync(siteId);
        var flat = ReadFormFlat(body, null);
        var formFields = ReadFormFields(body["fields"]);
        var form = new FormRecord
        {
            Id = NewId(), SiteId = siteId, Name = flat.Name, SubmitLabel = flat.SubmitLabel, SuccessMessage = flat.SuccessMessage, ErrorMessage = flat.ErrorMessage,
            ConsentLabel = flat.ConsentLabel, Notify = flat.Notify, Moderation = flat.Moderation, RetentionDays = flat.RetentionDays, Fields = formFields, PublicFields = ReadPublicFields(body, formFields), UpdatedAt = Iso(),
        };
        await Store.SaveFormAsync(form, true);
        OnUndo(() => Store.DeleteFormAsync(form.Id));
        if (form.PublicFields.Count > 0) await DataChangedAsync(SiteData.FormsSource);
        await AuditAsync("site.form.create", caller, $"form:{form.Id}", $"Form \"{form.Name}\" created", new() { ["siteId"] = siteId });
        return await FormJsonAsync(form);
    }

    public async Task<JsonObject> UpdateFormAsync(string id, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Edit);
        var current = await RequireFormAsync(id);
        var flat = ReadFormFlat(body, current);
        var formFields = body["fields"] == null ? current.Fields : ReadFormFields(body["fields"]);
        var form = current with
        {
            Name = flat.Name, SubmitLabel = flat.SubmitLabel, SuccessMessage = flat.SuccessMessage, ErrorMessage = flat.ErrorMessage, ConsentLabel = flat.ConsentLabel,
            Notify = flat.Notify, Moderation = flat.Moderation, RetentionDays = flat.RetentionDays, Fields = formFields, PublicFields = ReadPublicFields(body, formFields, current.PublicFields), UpdatedAt = Iso(),
        };
        await Store.SaveFormAsync(form, false);
        if (form.PublicFields.Count > 0 || current.PublicFields.Count > 0) await DataChangedAsync(SiteData.FormsSource);
        await AuditAsync("site.form.update", caller, $"form:{id}", $"Form \"{form.Name}\" changed", new() { ["siteId"] = form.SiteId });
        return await FormJsonAsync(form);
    }

    public async Task DeleteFormAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var first = await RequireFormAsync(id);
        await LockSiteAsync(first.SiteId, async () =>
        {
            var form = await RequireFormAsync(id);
            var usage = await UsageOfAsync(form.SiteId, (refs, _) => refs.Forms.Contains(id));
            if (usage.Pages.Count > 0 || usage.Parts.Count > 0) throw new SiteException("the form is used by a page or a part", 409, null, "in_use", new Dictionary<string, JsonNode?> { ["usage"] = usage.ToJson() });
            await Store.DeleteFormAsync(id);
            if (form.PublicFields.Count > 0) await DataChangedAsync(SiteData.FormsSource);
            await AuditAsync("site.form.delete", caller, $"form:{id}", $"Form \"{form.Name}\" deleted", new() { ["siteId"] = form.SiteId });
        });
    }

    // ---------------------------------------------------------------- usage

    private sealed record UsageEntry(string Id, string Title, string Path, List<string>? Uses);

    private sealed record PartUse(string Id, string Name, string Kind);

    /// <summary>Where something is used: pages (<c>{ id, title, path }</c>, with <c>uses</c> for a part), parts (<c>{ id, name, kind }</c>) and the site's own fields.</summary>
    private sealed record Usage(List<UsageEntry> Pages, List<PartUse> Parts, List<string> SiteFields)
    {
        public bool IsEmpty => Pages.Count == 0 && Parts.Count == 0 && SiteFields.Count == 0;

        public JsonObject ToJson() => new()
        {
            ["pages"] = Arr(Pages.Select(p =>
            {
                var o = new JsonObject { ["id"] = p.Id, ["title"] = p.Title, ["path"] = p.Path };
                if (p.Uses != null) o["uses"] = Arr(p.Uses);
                return (JsonNode?)o;
            })),
            ["parts"] = Arr(Parts.Select(p => (JsonNode?)new JsonObject { ["id"] = p.Id, ["name"] = p.Name, ["kind"] = p.Kind })),
            ["siteFields"] = Arr(SiteFields),
        };
    }

    /// <summary>The pages and parts whose current or published revision matches, and (<c>siteFields</c>) where the site itself points.</summary>
    private async Task<Usage> UsageOfAsync(string siteId, Func<SiteDocumentRefs, string?, bool> matches, IEnumerable<(string Name, string? Id)>? siteFields = null)
    {
        var pages = new List<UsageEntry>();
        var parts = new List<PartUse>();
        foreach (var d in await DocumentsOfAsync(siteId))
        {
            var hit = false;
            for (var i = 0; i < d.Documents.Count && !hit; i++) hit = matches(SiteBundles.CollectRefs(d.Documents[i]), i < d.Og.Count ? d.Og[i] : null);
            if (!hit) continue;
            if (d.Page != null) pages.Add(new UsageEntry(d.Page.Id, d.Page.Title, d.Page.Path, null));
            else if (d.Part != null) parts.Add(new PartUse(d.Part.Id, d.Part.Name, d.Part.Kind));
        }
        return new Usage(pages, parts, (siteFields ?? []).Where(f => f.Id != null).Select(f => f.Name).ToList());
    }

    /// <summary>Where an upload is used: the pages and parts (current or published revision) and the site's own fields (the logo, the favicon, a custom font of the theme).</summary>
    public async Task<JsonObject> MediaUsageAsync(string id) => (await MediaUsageCoreAsync(id)).ToJson();

    private async Task<Usage> MediaUsageCoreAsync(string id)
    {
        var media = await RequireMediaAsync(id);
        var site = await RequireSiteAsync(media.SiteId);
        var fontUsed = site.Theme["fonts"]?["custom"] is JsonArray custom && custom.Any(f => SiteValidation.AsString((f as JsonObject)?["media"]) == id);
        return await UsageOfAsync(media.SiteId, (refs, og) => refs.Media.Contains(id) || og == id,
            [("logoMediaId", site.LogoMediaId == id ? id : null), ("faviconMediaId", site.FaviconMediaId == id ? id : null), ("theme", fontUsed ? id : null)]);
    }
}

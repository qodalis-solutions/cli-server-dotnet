using System.Text.Json.Nodes;
using Qodalis.Server.Mcp;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The site MCP tools, results are the API's shapes as JSON. <c>site_sites_list</c>, <c>site_pages_list</c>, <c>site_page_get</c>, <c>site_blocks_catalog</c> (<c>site:read</c>) and
/// <c>site_form_submissions_list</c> (<c>site:forms</c>) are read-only; <c>site_page_create</c> and <c>site_page_update</c> (<c>site:edit</c>) and <c>site_publish</c> (<c>site:publish</c>,
/// an error on a server that cannot render) change data and are left out of a read-only server. Every call goes through <see cref="SiteService"/>: its permissions and audit apply.
/// </summary>
public sealed class SiteMcpToolProvider(SiteService site) : IMcpToolProvider
{
    public string? Feature => "site";

    private static JsonObject Paging() => new()
    {
        ["page"] = new JsonObject { ["type"] = "integer", ["description"] = "Page, from 1", ["default"] = 1 },
        ["size"] = new JsonObject { ["type"] = "integer", ["description"] = "Items per page (1-100)", ["default"] = 20 },
    };

    private static JsonObject Props(JsonObject? first, JsonObject? more = null)
    {
        var all = new JsonObject();
        foreach (var part in new[] { first, more })
            if (part != null) foreach (var (k, v) in part) all[k] = v?.DeepClone();
        return all;
    }

    private static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };

    private static McpToolResult Json(JsonObject value, string? text = null) => McpToolResult.Ok(text ?? value.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), value);

    private static Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Guarded(Func<JsonObject, SiteCaller, Task<McpToolResult>> fn) =>
        async (args, context, ct) =>
        {
            try
            {
                return await fn(args, SiteHttp.CallerOf(context.Principal));
            }
            catch (Exception ex) when (ex is SiteException or ArgumentException or InvalidOperationException)
            {
                return McpToolResult.Error(ex.Message);
            }
        };

    private static Dictionary<string, string?> Paged(JsonObject args)
    {
        var query = new Dictionary<string, string?>();
        foreach (var name in new[] { "page", "size" })
            if (args[name] is { } value) query[name] = value.ToString();
        return query;
    }

    private static string S(JsonNode? node) => node is JsonValue ? node.ToString() : node?.ToJsonString() ?? "";
    private static IEnumerable<JsonObject> Items(JsonObject result) => result["items"] is JsonArray a ? a.OfType<JsonObject>() : [];

    private static JsonArray Ids(JsonNode? value) => new(value is JsonArray a ? a.OfType<JsonValue>().Where(v => v.TryGetValue<string>(out _)).Select(v => (JsonNode?)v.ToString()).ToArray() : []);

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "site_sites_list",
                Description = "Lists the sites: id, name, address, hosts, page count and whether a version is live",
                InputSchema = McpSchema.Object(Paging()),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var result = await site.ListSitesAsync(Paged(args));
                    var text = string.Join("\n", Items(result).Select(x => $"{S(x["id"])} {S(x["name"])} {S(x["url"])}"));
                    return Json(result, text.Length == 0 ? "No sites" : text);
                }),
            },
            new()
            {
                Name = "site_pages_list",
                Description = "Lists the pages of a site in tree order: id, path, title, state (draft, published, changed) and layout. Filter by state or a text in the title or path",
                InputSchema = McpSchema.Object(Props(new JsonObject { ["siteId"] = Str("The site id"), ["state"] = Str("draft, published or changed"), ["q"] = Str("Text to search") }, Paging()), "siteId"),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var query = Paged(args);
                    if (McpSchema.GetString(args, "state") is { Length: > 0 } state) query["state"] = state;
                    if (McpSchema.GetString(args, "q") is { Length: > 0 } q) query["q"] = q;
                    var result = await site.ListPagesAsync(McpSchema.GetString(args, "siteId") ?? "", query);
                    var text = string.Join("\n", Items(result).Select(p => $"{S(p["id"])} {S(p["state"]).PadRight(9)} {S(p["path"])}: {S(p["title"])}"));
                    return Json(result, text.Length == 0 ? "No pages" : text);
                }),
            },
            new()
            {
                Name = "site_page_get",
                Description = "One page with its block document, SEO fields, state and revision (send the revision back to update it)",
                InputSchema = McpSchema.Object(new JsonObject { ["id"] = Str("The page id") }, "id"),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) => Json(await site.GetPageAsync(McpSchema.GetString(args, "id") ?? ""))),
            },
            new()
            {
                Name = "site_parts_list",
                Description = "The parts of a site: headers, footers, shared sections (shown through the shared block), snippets (saved blocks) and templates (saved pages). Filter by kind or part of the name",
                InputSchema = McpSchema.Object(Props(new JsonObject { ["siteId"] = Str("The site id"), ["kind"] = Str("header, footer, shared, snippet or template"), ["q"] = Str("Part of the name") }, Paging()), "siteId"),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var query = Paged(args);
                    if (McpSchema.GetString(args, "kind") is { Length: > 0 } kind) query["kind"] = kind;
                    if (McpSchema.GetString(args, "q") is { Length: > 0 } q) query["q"] = q;
                    var result = await site.ListPartsAsync(McpSchema.GetString(args, "siteId") ?? "", query);
                    var text = string.Join("\n", Items(result).Select(p => $"{S(p["id"])} {S(p["kind"]).PadRight(8)} {S(p["name"])} (revision {S(p["revision"])})"));
                    return Json(result, text.Length == 0 ? "No parts" : text);
                }),
            },
            new()
            {
                Name = "site_part_get",
                Description = "One part with its block document and revision, and where it is used (the site header or footer, pages, other parts)",
                InputSchema = McpSchema.Object(new JsonObject { ["id"] = Str("The part id") }, "id"),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var id = McpSchema.GetString(args, "id") ?? "";
                    var part = await site.GetPartAsync(id);
                    part["usage"] = await site.PartUsageAsync(id);
                    return Json(part);
                }),
            },
            new()
            {
                Name = "site_themes_list",
                Description = "Lists the installed themes (the looks a site can have): id, name, version, source, whether it brings scripts, and how many sites use it. `base` is the built-in look",
                InputSchema = McpSchema.Object(Props(new JsonObject { ["q"] = Str("Text to search in the id, name, author and description") }, Paging())),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var query = Paged(args);
                    if (McpSchema.GetString(args, "q") is { Length: > 0 } q) query["q"] = q;
                    var result = await site.ListThemesAsync(query);
                    var text = string.Join("\n", Items(result).Select(x => $"{S(x["id"])} {S(x["name"])} {S(x["version"])} ({S(x["source"])}, used by {S(x["usedBy"])})"));
                    return Json(result, text.Length == 0 ? "No themes" : text);
                }),
            },
            new()
            {
                Name = "site_theme_apply",
                Description = "Puts an installed theme on a site: its colours and fonts and its header and footer (each can be kept as it is). Nothing is published: publish the site afterwards. The answer has `undo`, which restores the earlier look when sent as `restore`",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["siteId"] = Str("The site id"), ["themeId"] = Str("The id of an installed theme (base: the built-in look)"), ["scheme"] = Str("A colour scheme of the theme"),
                    ["tokens"] = Str("theme (default) or keep").With("enum", new JsonArray("theme", "keep")), ["chrome"] = Str("theme (default) or keep").With("enum", new JsonArray("theme", "keep")),
                    ["restore"] = new JsonObject { ["type"] = "object", ["description"] = "The `undo` of an earlier answer: puts that look back instead of applying a theme" },
                }, "siteId"),
                RequiredPermissions = [SitePermissions.Design],
                CallAsync = Guarded(async (args, caller) =>
                {
                    var body = (JsonObject)args.DeepClone();
                    var siteId = McpSchema.GetString(args, "siteId") ?? "";
                    body.Remove("siteId");
                    var done = await site.ApplyThemeAsync(siteId, body, caller);
                    return Json(done, $"Theme {S(done["site"]?["themeId"])} is on the site (not published)");
                }),
            },
            new()
            {
                Name = "site_blocks_catalog",
                Description = "The block catalogue: every block type with its category, whether it holds other blocks, and its settings (name, type, required, limits, options). A page document is `{ version: 1, blocks: [{ id, type, settings, children? }] }`",
                InputSchema = McpSchema.Object(),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded((args, caller) => Task.FromResult(Json(site.Catalog() as JsonObject ?? new JsonObject { ["catalog"] = site.Catalog() }))),
            },
            new()
            {
                Name = "site_page_create",
                Description = "Creates a draft page: a title, optionally a parent page id, a slug, a layout (default, narrow, landing), a template (blank, landing, about, pricing, contact, faq) or a document",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["siteId"] = Str("The site id"), ["title"] = new JsonObject { ["type"] = "string" }, ["parentId"] = Str("The parent page id; empty for the root"), ["slug"] = new JsonObject { ["type"] = "string" },
                    ["layout"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("default", "narrow", "landing") }, ["template"] = Str("blank, landing, about, pricing, contact or faq"),
                    ["document"] = new JsonObject { ["type"] = "object", ["description"] = "A page document (see site_blocks_catalog); overrides the template" },
                }, "siteId", "title"),
                RequiredPermissions = [SitePermissions.Edit],
                CallAsync = Guarded(async (args, caller) =>
                {
                    var body = (JsonObject)args.DeepClone();
                    var siteId = McpSchema.GetString(args, "siteId") ?? "";
                    body.Remove("siteId");
                    var page = await site.CreatePageAsync(siteId, body, caller);
                    return Json(page, $"Created page {S(page["id"])} ({S(page["path"])})");
                }),
            },
            new()
            {
                Name = "site_page_update",
                Description = "Saves a page: the revision you read is required (a newer one is a conflict); send the fields to change: title, slug, layout, document, seo, inSitemap",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["id"] = Str("The page id"), ["revision"] = Str("The revision you read").With("type", "integer"), ["title"] = new JsonObject { ["type"] = "string" }, ["slug"] = new JsonObject { ["type"] = "string" },
                    ["layout"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("default", "narrow", "landing") },
                    ["document"] = new JsonObject { ["type"] = "object", ["description"] = "The whole page document" },
                    ["seo"] = new JsonObject { ["type"] = "object", ["description"] = "{ title, description, ogImageMediaId, canonicalUrl, noindex }" }, ["inSitemap"] = new JsonObject { ["type"] = "boolean" },
                }, "id", "revision"),
                RequiredPermissions = [SitePermissions.Edit],
                CallAsync = Guarded(async (args, caller) =>
                {
                    var body = (JsonObject)args.DeepClone();
                    var id = McpSchema.GetString(args, "id") ?? "";
                    body.Remove("id");
                    var page = await site.UpdatePageAsync(id, body, caller);
                    return Json(page, $"Saved page {S(page["id"])}: revision {S(page["revision"])}");
                }),
            },
            new()
            {
                Name = "site_publish",
                Description = "Publishes a site: builds the whole site and makes it the live version. Name the pages to publish and to unpublish (both may be empty to publish the site again). Not available where the server cannot render",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["siteId"] = Str("The site id"), ["publish"] = Str("Page ids to publish at their current revision").With("type", "array"),
                    ["unpublish"] = Str("Page ids to take off the site").With("type", "array"), ["note"] = Str("A note kept with the version"),
                }, "siteId"),
                RequiredPermissions = [SitePermissions.Publish],
                CallAsync = Guarded(async (args, caller) =>
                {
                    var body = new JsonObject { ["publish"] = Ids(args["publish"]), ["unpublish"] = Ids(args["unpublish"]) };
                    if (McpSchema.GetString(args, "note") is { } note) body["note"] = note;
                    var version = await site.PublishAsync(McpSchema.GetString(args, "siteId") ?? "", body, caller);
                    return Json(version, $"Version {S(version["number"])} is live ({S(version["fileCount"])} files)");
                }),
            },
            new()
            {
                Name = "site_data_collections",
                Description = "The collections of data the server offers a site (articles of the content plugin, data sets, forms with public fields, other plugins): id <source>/<collection>, key field, fields with types, and whether the site may use it (allowed). Only allowed collections work in data-list blocks and item pages",
                InputSchema = McpSchema.Object(Props(new JsonObject { ["siteId"] = Str("The site id") }, Paging()), "siteId"),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var result = await site.ListCollectionsAsync(McpSchema.GetString(args, "siteId") ?? "", Paged(args), caller);
                    var text = string.Join("\n", Items(result).Select(c => $"{S(c["id"])} {(c["allowed"]?.GetValue<bool>() == true ? "allowed" : "not allowed")} key={(c["keyField"] == null ? "-" : S(c["keyField"]))} fields={string.Join(",", (c["fields"] as JsonArray ?? []).Select(f => $"{S(f?["name"])}:{S(f?["type"])}"))}"));
                    return Json(result, text.Length == 0 ? "No collections" : text);
                }),
            },
            new()
            {
                Name = "site_datasets_list",
                Description = "The data sets: collections made of a query of the data explorer (id, name, source, key field, fields). A site uses one as datasets/<id> once its data collections allow it",
                InputSchema = McpSchema.Object(Props(Paging())),
                RequiredPermissions = [SitePermissions.Admin],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var result = await site.ListDatasetsAsync(Paged(args), caller);
                    var text = string.Join("\n", Items(result).Select(d => $"{S(d["id"])} {S(d["name"])} source={S(d["source"])} fields={string.Join(",", (d["fields"] as JsonArray ?? []).Select(f => S(f?["name"])))}"));
                    return Json(result, text.Length == 0 ? "No data sets" : text);
                }),
            },
            new()
            {
                Name = "site_form_submissions_list",
                Description = "The submissions of a form, newest first: time, status (new, read, approved, rejected, spam, done), page and the data. Filter by status",
                InputSchema = McpSchema.Object(Props(new JsonObject { ["formId"] = Str("The form id"), ["status"] = Str("new, read, spam or approved") }, Paging()), "formId"),
                RequiredPermissions = [SitePermissions.Forms],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var query = Paged(args);
                    if (McpSchema.GetString(args, "status") is { Length: > 0 } status) query["status"] = status;
                    var result = await site.ListSubmissionsAsync(McpSchema.GetString(args, "formId") ?? "", query, caller);
                    var text = string.Join("\n", Items(result).Select(x => $"{S(x["id"])} {S(x["status"])} {S(x["createdAt"])} {x["data"]?.ToJsonString()}"));
                    return Json(result, text.Length == 0 ? "No submissions" : text);
                }),
            },
        ];
        return Task.FromResult(tools);
    }
}

internal static class SiteMcpExtensions
{
    public static JsonObject With(this JsonObject node, string key, JsonNode? value)
    {
        node[key] = value?.DeepClone();
        return node;
    }
}

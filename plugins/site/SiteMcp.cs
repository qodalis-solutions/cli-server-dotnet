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

    private Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Guarded(Func<JsonObject, SiteCaller, Task<McpToolResult>> fn) =>
        async (args, context, ct) =>
        {
            try
            {
                return await fn(args, SiteHttp.CallerOf(context.Principal));
            }
            catch (SiteException ex) when (ex is { Status: 404, Message: "site not found" } && args["siteId"] is JsonValue id && id.TryGetValue<string>(out var given))
            {
                // an unknown site names the sites the caller may read, so a model that guessed an id can pick one
                return McpToolResult.Error(await site.SiteNotFoundMessageAsync(given, SiteHttp.CallerOf(context.Principal)));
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
                Name = "site_themes_store_list",
                Description = "Lists the themes of the Plugin store: package name, title, latest version, publisher (and whether it is verified), whether it brings scripts, the installed version and whether an update is there. Needs the store to be configured (otherwise `store_unavailable`)",
                InputSchema = McpSchema.Object(Props(new JsonObject { ["q"] = Str("Text to search") }, Paging())),
                RequiredPermissions = [SitePermissions.Themes],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var query = Paged(args);
                    if (McpSchema.GetString(args, "q") is { Length: > 0 } q) query["q"] = q;
                    var result = await site.ThemeStore.ListAsync(query, caller);
                    var text = string.Join("\n", Items(result).Select(x => $"{S(x["name"])} {S(x["version"])}{(x["installed"] is JsonObject have ? $" (installed {S(have["version"])}{(x["update"]?.GetValue<bool>() == true ? ", update" : "")})" : "")}"));
                    return Json(result, text.Length == 0 ? "No themes in the store" : text);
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
                InputSchema = McpSchema.Object(new JsonObject { ["site"] = Str("A site id: its catalogue also has the block styles of its theme and the blocks of the plugins (block packs); without it the engine's own catalogue") }),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var catalog = McpSchema.GetString(args, "site") is { Length: > 0 } siteId ? await site.CatalogOfSiteAsync(siteId) : site.Catalog();
                    return Json(catalog as JsonObject ?? new JsonObject { ["catalog"] = catalog });
                }),
            },
            new()
            {
                Name = "site_block_packs_list",
                Description = "The block packs other plugins added to the builder (for example `weather`): each pack with its blocks (`<plugin>:<name>`), whether it has a script and the public routes the script may call. Use a pack block in a page like any block",
                InputSchema = McpSchema.Object(Paging()),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded((args, caller) =>
                {
                    var result = site.ListBlockPacks(Paged(args));
                    var text = string.Join("\n", Items(result).Select(p => $"{S(p["id"])}: {string.Join(", ", (p["blocks"] as JsonArray ?? []).OfType<JsonObject>().Select(b => S(b["type"])))}"));
                    return Task.FromResult(Json(result, text.Length == 0 ? "No block packs" : text));
                }),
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
                Name = "site_block_set",
                Description = "Sets fields of one block of a page or of a shared part by block id (an announcement text, a banner link): the values replace the block's settings of the same name; a draft until published. Name the page or the part",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["pageId"] = Str("The page that has the block"), ["partId"] = Str("The part that has the block (a header or footer part needs site:design)"), ["block"] = Str("The block id"),
                    ["fields"] = new JsonObject { ["type"] = "object", ["description"] = "{ \"text\": \"Closed on Monday\" }" },
                }, "block", "fields"),
                RequiredPermissions = [SitePermissions.Edit],
                CallAsync = Guarded(async (args, caller) =>
                {
                    var pageId = McpSchema.GetString(args, "pageId");
                    var partId = McpSchema.GetString(args, "partId");
                    if ((pageId == null) == (partId == null)) throw new SiteException("name the page or the part, not both", 400, null, "usage");
                    var block = McpSchema.GetString(args, "block") ?? "";
                    if (args["fields"] is not JsonObject fields) throw new SiteException("fields must be an object", 400, "fields");
                    var saved = await site.EditBlocksAsync(pageId, partId, new JsonObject { [block] = fields.DeepClone() }, caller);
                    return Json(saved, $"Block {block} changed");
                }),
            },
            new()
            {
                Name = "site_menu_item_set",
                Description = "Adds, changes or removes an item of a menu, found by its label at the top level: op add (needs an address), set (newLabel and or an address) or remove. An address is a url or a path of a page such as /about",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["menuId"] = Str("The menu id"), ["op"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("add", "set", "remove") }, ["label"] = Str("The item's label"),
                    ["newLabel"] = Str("The new label (set)"), ["to"] = Str("An address or a path of a page"), ["position"] = Str("Where to add it: 0 is first, default last").With("type", "integer"),
                }, "menuId", "op", "label"),
                RequiredPermissions = [SitePermissions.Edit],
                CallAsync = Guarded(async (args, caller) =>
                {
                    var op = McpSchema.GetString(args, "op") ?? "";
                    if (op is not ("add" or "set" or "remove")) throw new SiteException("op must be add, set or remove", 400, "op");
                    var to = McpSchema.GetString(args, "to");
                    JsonObject? link = to == null ? null : to.StartsWith('/') ? new JsonObject { ["type"] = "page", ["pageId"] = to } : new JsonObject { ["type"] = "url", ["url"] = to };
                    if (op == "add" && link == null) throw new SiteException("an item to add needs an address", 400, "to");
                    int? position = args["position"] is JsonValue pv && pv.TryGetValue<int>(out var n) ? n : null;
                    var menu = await site.SetMenuItemAsync(McpSchema.GetString(args, "menuId") ?? "", op, McpSchema.GetString(args, "label") ?? "", McpSchema.GetString(args, "newLabel"), link, position, caller);
                    return Json(menu, $"Menu {S(menu["name"])} changed");
                }),
            },
            new()
            {
                Name = "site_actions_list",
                Description = "The actions of a site (what its buttons start): the flow each runs, whether it is on, how often it was pressed and the last refusal",
                InputSchema = McpSchema.Object(Props(new JsonObject { ["siteId"] = Str("The site id") }, Paging()), "siteId"),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var result = await site.ListActionsAsync(McpSchema.GetString(args, "siteId") ?? "", Paged(args), caller);
                    var text = string.Join("\n", Items(result).Select(a => $"{S(a["id"])} {S(a["name"])} ({(a["enabled"]?.GetValue<bool>() == true ? "on" : "off")}, flow {(S(a["flow"]?["name"]).Length > 0 ? S(a["flow"]?["name"]) : S(a["flow"]?["state"]))}, {S(a["stats"]?["total"])} presses)"));
                    return Json(result, text.Length == 0 ? "No actions" : text);
                }),
            },
            new()
            {
                Name = "site_automations_list",
                Description = "What a site does by itself (buttons, forms, events, schedules) and the flow behind each, in plain words; what a flow was given is shown only to someone who may read flows",
                InputSchema = McpSchema.Object(Props(new JsonObject { ["siteId"] = Str("The site id"), ["kind"] = Str("action, form, event or schedule") }, Paging()), "siteId"),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var query = Paged(args);
                    if (McpSchema.GetString(args, "kind") is { Length: > 0 } kind) query["kind"] = kind;
                    var result = await site.AutomationsAsync(McpSchema.GetString(args, "siteId") ?? "", query, caller);
                    var text = string.Join("\n", Items(result).Select(r => $"{S(r["id"])} {S(r["when"]?["label"])} -> {S(r["then"]?["text"])} ({(r["enabled"]?.GetValue<bool>() == true ? "on" : "off")})"));
                    return Json(result, text.Length == 0 ? "Nothing yet" : text);
                }),
            },
            new()
            {
                Name = "site_scripts_list",
                Description = "The owner's own scripts of a site (analytics presets, external scripts, own code), the consent banner texts and whether the theme's script runs. Nothing runs until the site is published",
                InputSchema = McpSchema.Object(new JsonObject { ["siteId"] = Str("The site id") }, "siteId"),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller) =>
                {
                    var result = await site.ListScriptsAsync(McpSchema.GetString(args, "siteId") ?? "");
                    var text = string.Join("\n", ((JsonArray)result["scripts"]!).OfType<JsonObject>().Select(x => $"{S(x["id"])} {S(x["name"])} ({S(x["kind"])}, {(x["enabled"]?.GetValue<bool>() == true ? "on" : "off")})"));
                    return Json(result, text.Length == 0 ? "No scripts" : text);
                }),
            },
            new()
            {
                Name = "site_script_presets_list",
                Description = "The ready-made scripts (Google Analytics, Plausible, Matomo and the like) with the values each asks for, the hosts it talks to and the consent category it is usually put under",
                InputSchema = McpSchema.Object(new JsonObject()),
                RequiredPermissions = [SitePermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded((args, caller) =>
                {
                    var result = site.ScriptPresets();
                    return Task.FromResult(Json(result, string.Join("\n", ((JsonArray)result["items"]!).OfType<JsonObject>().Select(p => $"{S(p["id"])}: {S(p["label"])}"))));
                }),
            },
            new()
            {
                Name = "site_script_set",
                Description = "Adds a script to a site, or replaces the one with the same id (other scripts are kept). kind preset (id of a preset with its values), external (an https src) or code (JavaScript). Needs site:scripts; publish the site afterwards",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["siteId"] = Str("The site id"),
                    ["script"] = new JsonObject { ["type"] = "object", ["description"] = "The script: { id, name, enabled, kind, preset?, values?, src?, attributes?, code?, placement: head|bodyEnd, pages: all|{only:[ids]}|{except:[ids]}, consent: none|analytics|marketing|preferences }" },
                }, "siteId", "script"),
                Annotations = McpToolAnnotations.Destructive,
                RequiredPermissions = [SitePermissions.Scripts],
                CallAsync = Guarded(async (args, caller) =>
                {
                    var siteId = McpSchema.GetString(args, "siteId") ?? "";
                    var script = args["script"] as JsonObject;
                    var scripts = (JsonArray)(await site.ListScriptsAsync(siteId))["scripts"]!;
                    var next = new JsonArray([.. scripts.Where(x => !(x is JsonObject o && script != null && S(o["id"]) == S(script["id"]))).Select(x => x?.DeepClone()), script?.DeepClone()]);
                    var saved = await site.UpdateSiteAsync(siteId, new JsonObject { ["scripts"] = next }, caller);
                    var all = (JsonArray)saved["scripts"]!;
                    return Json(new JsonObject { ["scripts"] = all.DeepClone() }, $"Saved script {S(script?["id"])}; {all.Count} in all (not published)");
                }),
            },
            new()
            {
                Name = "site_maintenance_set",
                Description = "Puts one site in maintenance (every address of it answers 503 with the message) or takes it out; the other sites are not touched",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["siteId"] = Str("The site id"), ["on"] = new JsonObject { ["type"] = "boolean" }, ["message"] = Str("Shown to visitors (at most 300 characters)"),
                }, "siteId", "on"),
                RequiredPermissions = [SitePermissions.Admin],
                CallAsync = Guarded(async (args, caller) =>
                {
                    var body = new JsonObject { ["on"] = args["on"]?.DeepClone() };
                    if (McpSchema.GetString(args, "message") is { } message) body["message"] = message;
                    var done = await site.SetMaintenanceAsync(McpSchema.GetString(args, "siteId") ?? "", body, caller);
                    return Json(done, done["maintenance"]?.GetValue<bool>() == true ? "The site is in maintenance" : "The site is out of maintenance");
                }),
            },
            new()
            {
                Name = "site_submission_values_set",
                Description = "Writes values into the fields a form declares as set by a flow (an estimate, a reply); other fields cannot be written",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["submissionId"] = Str("The submission id"), ["values"] = new JsonObject { ["type"] = "object", ["description"] = "Field name to value (text, number or boolean)" },
                }, "submissionId", "values"),
                RequiredPermissions = [SitePermissions.Forms],
                CallAsync = Guarded(async (args, caller) =>
                {
                    var saved = await site.UpdateSubmissionValuesAsync(McpSchema.GetString(args, "submissionId") ?? "", new JsonObject { ["values"] = args["values"]?.DeepClone() }, caller);
                    return Json(saved, "Values saved");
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
                Annotations = McpToolAnnotations.Destructive,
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

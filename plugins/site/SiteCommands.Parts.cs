using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary><c>site parts ...</c> and <c>site menus ...</c>.</summary>
internal sealed partial class SiteCommandBuilder
{
    private const string PartKinds = "header, footer, shared, snippet or template";
    private static readonly KeySpec PartName = new("name", "name", KeyType.Text);

    private Task<JsonObject> PartTarget(SiteCtx c, string reference) =>
        c.ResolveNamed(reference, "part", (id, q) => S.ListPartsAsync(id, q), id => S.GetPartAsync(id), p => $"{Str(p["name"])} ({Str(p["kind"])}, {Str(p["id"])})");

    private static string UsageText(JsonObject usage, bool pageDetail)
    {
        var used = (usage["siteFields"] as JsonArray ?? []).Select(f => $"site {Str(f)}")
            .Concat(Objects(usage["pages"]).Select(p => pageDetail ? $"page {Str(p["path"])} ({string.Join(", ", (p["uses"] as JsonArray ?? []).Select(Str))})" : $"page {Str(p["path"])}"))
            .Concat(Objects(usage["parts"]).Select(p => $"part {Str(p["name"])}")).ToList();
        return used.Count == 0 ? "nothing" : string.Join("; ", used);
    }

    public ICliCommandProcessor PartsGroup()
    {
        var list = Cmd("list", "Lists the parts of a site: headers, footers, shared sections, snippets and templates", "site parts list <site> [--kind <kind>] [--q <text>] [--page n --size n] [--json]", "site parts list shop --kind shared", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site parts list <site>"));
            return c.List(await S.ListPartsAsync(Str(site["id"]), c.Query("kind", "q")), "No parts.", [Col.Code("Id"), Col.Text("Kind"), Col.Text("Name"), Col.Number("Revision"), Col.DateTime("Updated")],
                p => [Str(p["id"]), Str(p["kind"]), Str(p["name"]), Num(p["revision"]), Str(p["updatedAt"])], r => $"site parts show {r[0]}");
        }, false, [Param("kind", PartKinds), SiteParams.Q("the name"), SiteParams.JsonOut, .. SiteParams.Paging]);
        var show = Act("show", "Shows a part (id or <site>:<name>) with its document and where it is used; with --json what `parts set --json` accepts, and the usage", "site parts show <part> [--json]", "site parts show shop:\"Top bar\"", SitePermissions.Read, async c =>
        {
            var part = await PartTarget(c, c.Need(0, "site parts show <part>"));
            var used = await S.PartUsageAsync(Str(part["id"]));
            if (c.WantsJson)
            {
                part["usage"] = used.DeepClone();
                c.PrintJson(part);
                return;
            }
            c.Out.Text($"{Str(part["name"])} ({Str(part["kind"])}), revision {Str(part["revision"])}, {Str(part["updatedAt"])}");
            c.Out.Text($"Used by: {UsageText(used, true)}");
            c.Out.Text(part["document"]?.ToJsonString(Pretty) ?? "");
        }, false, SiteParams.JsonOut);
        var create = Act("create", $"Creates a part of a kind ({PartKinds}); a header or footer needs site:design, the others site:edit; the document comes from --json/--file (default: empty)", "site parts create <site> <kind> <name> [--json <document> | --file <path>]", "site parts create shop shared \"Signup box\" --file /data/signup.json", SitePermissions.Edit, async c =>
        {
            const string usageText = "site parts create <site> <kind> <name>";
            var site = await c.ResolveSite(c.Need(0, usageText));
            var kind = c.Need(1, usageText);
            var name = c.Need(2, usageText);
            var document = await c.Structured();
            var body = new JsonObject { ["kind"] = kind, ["name"] = name };
            if (document != null) body["document"] = document;
            var part = await S.CreatePartAsync(Str(site["id"]), body, c.Caller);
            c.Out.Success($"Part \"{Str(part["name"])}\" ({Str(part["kind"])}) created ({Str(part["id"])}).");
        }, true);
        var set = Act("set", $"Changes a part: name=<new name>, or the whole part with --json/--file (what show --json prints); {KeysHelp([PartName])}", "site parts set <part> [name=<name>] [--json <text> | --file <path>] [--revision n]", "site parts set shop:\"Top bar\" name=\"Main bar\"", SitePermissions.Edit, async c =>
        {
            var part = await PartTarget(c, c.Need(0, "site parts set <part> name=<name> | --json <text>"));
            var body = await c.StructuredObject();
            foreach (var (key, value) in await c.ReadPairs([PartName])) body[key] = value?.DeepClone();
            if (body.Count == 0) throw new SiteException("nothing to change: give name=<name> or --json", 400, null, "usage");
            var revision = c.RevisionOf(body, part);
            body["revision"] = revision;
            if (Unchanged(body, part, ["name", "document"]) && revision == (int?)Num(part["revision"]))
            {
                c.Out.Info("No change.");
                return;
            }
            var saved = await S.UpdatePartAsync(Str(part["id"]), body, c.Caller);
            c.Out.Success($"Part \"{Str(saved["name"])}\" saved (revision {Str(saved["revision"])}).");
        }, true, SiteParams.Revision);
        var cp = Act("cp", "Duplicates a part as \"<name> (copy)\"", "site parts cp <part>", "site parts cp shop:\"Top bar\"", SitePermissions.Edit, async c =>
        {
            var copy = await S.DuplicatePartAsync(Str((await PartTarget(c, c.Need(0, "site parts cp <part>")))["id"]), c.Caller);
            c.Out.Success($"Part copied: \"{Str(copy["name"])}\" ({Str(copy["id"])}).");
        });
        var rm = Cmd("rm", "Deletes parts (a part that is used cannot be deleted)", "site parts rm <part>... --yes", "site parts rm shop:\"Signup box\" --yes", SitePermissions.Edit, async c =>
        {
            if (c.Plain.Count == 0) throw SiteCtx.Usage("site parts rm <part>... --yes");
            var parts = new List<JsonObject>();
            foreach (var reference in c.Plain) parts.Add(await PartTarget(c, reference));
            if (!c.Confirmed($"delete {parts.Count} part(s): {string.Join(", ", parts.Select(p => Str(p["name"])))}")) return 1;
            foreach (var p in parts) await S.DeletePartAsync(Str(p["id"]), c.Caller);
            c.Out.Success($"Deleted {parts.Count} part(s).");
            return 0;
        }, false, SiteParams.Yes);
        var usage = Act("usage", "Shows the pages, parts and site fields that use a part", "site parts usage <part> [--json]", "site parts usage shop:\"Top bar\"", SitePermissions.Read, async c =>
        {
            var part = await PartTarget(c, c.Need(0, "site parts usage <part>"));
            var u = await S.PartUsageAsync(Str(part["id"]));
            if (c.WantsJson) c.PrintJson(u);
            else c.Out.Text($"{Str(part["name"])} is used by: {UsageText(u, false)}");
        }, false, SiteParams.JsonOut);
        var docGet = Act("get", "Prints the document of a part as JSON, what `doc set` accepts", "site parts doc get <part>", "site parts doc get shop:\"Top bar\"", SitePermissions.Read,
            async c => c.PrintJson((await PartTarget(c, c.Need(0, "site parts doc get <part>")))["document"]));
        var docSet = Act("set", "Replaces the document of a part (a header or footer needs site:design)", "site parts doc set <part> --json <text> | --file <path> [--revision n]", "site parts doc set shop:\"Top bar\" --file /data/top.json", SitePermissions.Edit, async c =>
        {
            const string usageText = "site parts doc set <part> --json <text> | --file <path>";
            var part = await PartTarget(c, c.Need(0, usageText));
            var document = await c.RequireStructured(usageText);
            var revision = c.RevisionOf(new JsonObject(), part);
            if (Unchanged(new JsonObject { ["document"] = document.DeepClone() }, part, ["document"]) && revision == (int?)Num(part["revision"]))
            {
                c.Out.Info("No change.");
                return;
            }
            var saved = await S.UpdatePartAsync(Str(part["id"]), new JsonObject { ["document"] = document.DeepClone(), ["revision"] = revision }, c.Caller);
            c.Out.Success($"Document of \"{Str(saved["name"])}\" saved (revision {Str(saved["revision"])}).");
        }, true, SiteParams.Revision);
        var subs = new[] { list, show, create, set, cp, rm, usage, Group("doc", "The document of a part: get, set", [docGet, docSet]), BlocksGroupFor(true) };
        return Group("parts", "Parts (headers, footers, shared sections, snippets, templates): list, show, create, set, cp, rm, usage, doc", subs, list, "site parts list shop");
    }

    private Task<JsonObject> MenuTarget(SiteCtx c, string usage) => c.ResolveNamed(c.Need(0, usage), "menu", (id, q) => S.ListMenusAsync(id, q), id => S.GetMenuAsync(id));

    private static int CountItems(JsonNode? items) => Objects(items).Sum(i => 1 + ((i["children"] as JsonArray)?.Count ?? 0));

    private static string MenuLabel(JsonObject item)
    {
        var link = At(item, "link");
        return $"{Str(item["label"])} -> {(Str(link["type"]) == "page" ? $"page {Str(link["pageId"])}" : Str(link["url"]))}";
    }

    public ICliCommandProcessor MenusGroup()
    {
        var list = Cmd("list", "Lists the menus of a site", "site menus list <site> [--page n --size n] [--json]", "site menus list shop", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site menus list <site>"));
            return c.List(await S.ListMenusAsync(Str(site["id"]), c.Query()), "No menus.", [Col.Code("Id"), Col.Text("Name"), Col.Number("Items"), Col.DateTime("Updated")],
                m => [Str(m["id"]), Str(m["name"]), CountItems(m["items"]), Str(m["updatedAt"])], r => $"site menus show {r[0]}");
        }, false, [SiteParams.JsonOut, .. SiteParams.Paging]);
        var show = Act("show", "Shows a menu (id or <site>:<name>); with --json what `menus set --json` accepts", "site menus show <menu> [--json]", "site menus show shop:Main --json", SitePermissions.Read, async c =>
        {
            var menu = await MenuTarget(c, "site menus show <menu>");
            if (c.WantsJson)
            {
                c.PrintJson(menu);
                return;
            }
            c.Out.Text($"{Str(menu["name"])} ({Str(menu["id"])}), {CountItems(menu["items"])} item(s), {Str(menu["updatedAt"])}");
            c.Out.Tree(Objects(menu["items"]).Select(i => new CliTreeNode { Label = MenuLabel(i), Children = [.. Objects(i["children"]).Select(k => new CliTreeNode { Label = MenuLabel(k) })] }).ToList());
        }, false, SiteParams.JsonOut);
        var create = Act("create", "Creates a menu; the items come from --json/--file (a list; default: empty)", "site menus create <site> <name> [--json <items> | --file <path>]", "site menus create shop Main --file /data/main-menu.json", SitePermissions.Edit, async c =>
        {
            const string usage = "site menus create <site> <name>";
            var site = await c.ResolveSite(c.Need(0, usage));
            var name = c.Need(1, usage);
            var given = await c.Structured();
            var items = given is JsonArray array ? array : (given as JsonObject)?["items"];
            var body = new JsonObject { ["name"] = name };
            if (items != null) body["items"] = items.DeepClone();
            var menu = await S.CreateMenuAsync(Str(site["id"]), body, c.Caller);
            c.Out.Success($"Menu \"{Str(menu["name"])}\" created ({Str(menu["id"])}).");
        }, true);
        var set = Act("set", "Changes a menu: name=<name>, or the whole menu with --json/--file (what show --json prints); a menu of the site design needs site:design", "site menus set <menu> [name=<name>] [--json <text> | --file <path>]", "site menus set shop:Main name=\"Main menu\"", SitePermissions.Edit, async c =>
        {
            var menu = await MenuTarget(c, "site menus set <menu> name=<name> | --json <text>");
            var body = await c.StructuredObject();
            foreach (var (key, value) in await c.ReadPairs([PartName])) body[key] = value?.DeepClone();
            if (body.Count == 0) throw new SiteException("nothing to change: give name=<name> or --json", 400, null, "usage");
            if (Unchanged(body, menu, ["name", "items"]))
            {
                c.Out.Info("No change.");
                return;
            }
            var saved = await S.UpdateMenuAsync(Str(menu["id"]), body, c.Caller);
            c.Out.Success($"Menu \"{Str(saved["name"])}\" saved.");
        }, true);
        var rm = Cmd("rm", "Deletes a menu (refused while the site or a block uses it)", "site menus rm <menu> --yes", "site menus rm shop:Footer --yes", SitePermissions.Edit, async c =>
        {
            var menu = await MenuTarget(c, "site menus rm <menu> --yes");
            if (!c.Confirmed($"delete the menu \"{Str(menu["name"])}\"")) return 1;
            await S.DeleteMenuAsync(Str(menu["id"]), c.Caller);
            c.Out.Success($"Menu \"{Str(menu["name"])}\" deleted.");
            return 0;
        }, false, SiteParams.Yes);
        var itemsGet = Act("get", "Prints the items of a menu as JSON, what `items set` accepts", "site menus items get <menu>", "site menus items get shop:Main", SitePermissions.Read,
            async c => c.PrintJson((await MenuTarget(c, "site menus items get <menu>"))["items"]));
        var itemsSet = Act("set", "Replaces the items of a menu with a JSON list: [{ \"label\": \"Home\", \"link\": { \"type\": \"page\", \"pageId\": \"...\" } }, { \"label\": \"Docs\", \"link\": { \"type\": \"url\", \"url\": \"https://...\" }, \"children\": [...] }]", "site menus items set <menu> --json <items> | --file <path>", "site menus items set shop:Main --file /data/main-menu.json", SitePermissions.Edit, async c =>
        {
            const string usage = "site menus items set <menu> --json <items> | --file <path>";
            var menu = await MenuTarget(c, usage);
            var items = await c.RequireStructured(usage, true);
            if (Unchanged(new JsonObject { ["items"] = items.DeepClone() }, menu, ["items"]))
            {
                c.Out.Info("No change.");
                return;
            }
            var saved = await S.UpdateMenuAsync(Str(menu["id"]), new JsonObject { ["items"] = items.DeepClone() }, c.Caller);
            c.Out.Success($"Menu \"{Str(saved["name"])}\" has {CountItems(saved["items"])} item(s).");
        }, true);
        var subs = new[] { list, show, create, set, rm, Group("items", "The items of a menu: get, set", [itemsGet, itemsSet]), MenuItemGroup() };
        return Group("menus", "Menus: list, show, create, set, rm, items", subs, list, "site menus list shop");
    }
}

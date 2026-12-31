using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary><c>site pages ...</c>.</summary>
internal sealed partial class SiteCommandBuilder
{
    private static readonly string[] PageBodyKeys = ["title", "slug", "layout", "document", "seo", "inSitemap", "header", "footer", "kind", "itemCollection"];

    private static readonly KeySpec[] PageKeys =
    [
        new("title", "title", KeyType.Text), new("slug", "slug", KeyType.Text), new("layout", "layout", KeyType.Text), new("kind", "kind", KeyType.Text), new("collection", "itemCollection", KeyType.Nullable),
        new("in-sitemap", "inSitemap", KeyType.Bool), new("header", "header", KeyType.Text), new("footer", "footer", KeyType.Text), new("seo-title", "seo.title", KeyType.Text), new("seo-description", "seo.description", KeyType.Text),
        new("seo-canonical", "seo.canonicalUrl", KeyType.Text), new("seo-noindex", "seo.noindex", KeyType.Bool), new("seo-image", "seo.ogImageMediaId", KeyType.Nullable),
    ];

    private static readonly KeySpec ParentKey = new("parent", "parentId", KeyType.Nullable);
    private static readonly KeySpec[] CreatePageKeys = [.. PageKeys, ParentKey, new("template", "template", KeyType.Text)];

    private Dictionary<string, Func<string, Task<string?>>> PageResolvers(SiteCtx c, string siteId) => new()
    {
        ["seo-image"] = c.InSite(siteId, "file", (id, q) => S.ListMediaAsync(id, q), id => S.GetMediaAsync(id)),
        ["parent"] = async value => Str((await c.ResolvePage(value.Contains(':') ? value : $"{siteId}:{value}"))["id"]),
    };

    private static Task<JsonObject> PageTarget(SiteCtx c, string usage) => c.ResolvePage(c.Need(0, usage));

    private static void ShowPage(SiteCtx c, JsonObject p)
    {
        if (c.WantsJson)
        {
            c.PrintJson(p);
            return;
        }
        var seo = At(p, "seo");
        string Or(JsonNode? n) => Str(n) is { Length: > 0 } v ? v : "-";
        c.Out.KeyValue(Kv(
            ("Id", Str(p["id"])), ("Title", Str(p["title"])), ("Path", Str(p["path"])), ("State", Str(p["state"])), ("Layout", Str(p["layout"])), ("Kind", Str(p["kind"])), ("Revision", Str(p["revision"])),
            ("Published revision", Or(p["publishedRevision"])), ("In sitemap", Str(p["inSitemap"])), ("Header", Str(p["header"])), ("Footer", Str(p["footer"])), ("SEO title", Or(seo["title"])), ("SEO description", Or(seo["description"])),
            ("Updated", $"{Str(p["updatedAt"])} by {Str(p["updatedBy"])}"), ("Blocks", (At(p, "document")["blocks"] as JsonArray)?.Count ?? 0)));
    }

    public ICliCommandProcessor PagesGroup()
    {
        var list = Cmd("list", "Lists the pages of a site in tree order: path, state and layout", "site pages list <site> [--state draft|published|changed] [--q <text>] [--page n --size n] [--json]", "site pages list shop --state changed", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site pages list <site>"));
            return c.List(await S.ListPagesAsync(Str(site["id"]), c.Query("state", "q")), "No pages.", [Col.Code("Id"), Col.Code("Path"), Col.Text("Title"), Col.Text("Layout"), Col.Status("State", StatusTones), Col.DateTime("Updated")],
                p => [Str(p["id"]), Str(p["path"]), Str(p["title"]), Str(p["layout"]), Str(p["state"]), Str(p["updatedAt"])], r => $"site pages show {r[0]}");
        }, false, [Param("state", "draft, published or changed"), SiteParams.Q("the title or path"), SiteParams.JsonOut, .. SiteParams.Paging]);
        var show = Act("show", "Shows a page (id or <site>:<path>); with --json what `site pages set --json` accepts", "site pages show <page> [--json]", "site pages show shop:/about --json", SitePermissions.Read,
            async c => ShowPage(c, await PageTarget(c, "site pages show <page>")), false, SiteParams.JsonOut);
        var create = Act("create", $"Creates a page (needs site:edit); {KeysHelp(CreatePageKeys)}; or --json/--file", "site pages create <site> <title> [key=value...] [--json <text> | --file <path>]", "site pages create shop \"About us\" slug=about template=blank", SitePermissions.Edit, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site pages create <site> <title>"));
            var body = await c.StructuredObject();
            foreach (var (key, value) in await c.ReadPairs(CreatePageKeys, PageResolvers(c, Str(site["id"])))) Merge(body, key, value);
            if (c.Plain.Count > 1 && !body.ContainsKey("title")) body["title"] = c.Plain[1];
            var page = await S.CreatePageAsync(Str(site["id"]), body, c.Caller);
            c.Out.Success($"Page \"{Str(page["title"])}\" created: {Str(page["path"])} ({Str(page["id"])}), a draft.");
        }, true);
        var set = Act("set", $"Changes a page (needs site:edit); {KeysHelp(PageKeys)}; or --json/--file (what show --json prints); a change saves a new revision", "site pages set <page> [key=value...] [--json <text> | --file <path>] [--revision n]", "site pages set shop:/about title=\"About us\" seo-title=\"About\"", SitePermissions.Edit, async c =>
        {
            var page = await PageTarget(c, "site pages set <page> key=value...");
            var body = await c.StructuredObject();
            foreach (var (key, value) in await c.ReadPairs(PageKeys, PageResolvers(c, Str(page["siteId"])))) Merge(body, key, value);
            if (body.Count == 0) throw new SiteException($"nothing to change: give key=value words ({string.Join(", ", PageKeys.Select(k => k.Key))}) or --json", 400, null, "usage");
            var revision = c.RevisionOf(body, page);
            body["revision"] = revision;
            if (Unchanged(body, page, PageBodyKeys) && revision == (int?)Num(page["revision"]))
            {
                c.Out.Info("No change.");
                return;
            }
            var saved = await S.UpdatePageAsync(Str(page["id"]), body, c.Caller);
            c.Out.Success($"Page \"{Str(saved["title"])}\" saved (revision {Str(saved["revision"])}).");
        }, true, SiteParams.Revision);
        var mv = Act("mv", "Moves a page under another page (or the top, parent=none) and to a position (needs site:edit)", "site pages mv <page> [parent=<page>|none] [position=n]", "site pages mv shop:/about parent=shop:/company position=0", SitePermissions.Edit, async c =>
        {
            var page = await PageTarget(c, "site pages mv <page> parent=<page>|none position=n");
            var body = await c.ReadPairs([ParentKey, new("position", "position", KeyType.Int)], PageResolvers(c, Str(page["siteId"])));
            if (!body.ContainsKey("parentId")) body["parentId"] = Str(page["parentId"]) is { Length: > 0 } parent ? parent : null;
            var moved = await S.MovePageAsync(Str(page["id"]), body, c.Caller);
            c.Out.Success($"Page \"{Str(moved["title"])}\" is now at {Str(moved["path"])}.");
        });
        var cp = Act("cp", "Duplicates a page as a draft next to it (needs site:edit)", "site pages cp <page>", "site pages cp shop:/about", SitePermissions.Edit, async c =>
        {
            var copy = await S.DuplicatePageAsync(Str((await PageTarget(c, "site pages cp <page>"))["id"]), c.Caller);
            c.Out.Success($"Page copied: \"{Str(copy["title"])}\" at {Str(copy["path"])} ({Str(copy["id"])}), a draft.");
        });
        var rm = Cmd("rm", "Deletes pages (a published page must be unpublished first; needs site:edit)", "site pages rm <page>... --yes", "site pages rm shop:/old --yes", SitePermissions.Edit, async c =>
        {
            if (c.Plain.Count == 0) throw SiteCtx.Usage("site pages rm <page>... --yes");
            var pages = new List<JsonObject>();
            foreach (var reference in c.Plain) pages.Add(await c.ResolvePage(reference));
            if (!c.Confirmed($"delete {pages.Count} page(s): {string.Join(", ", pages.Select(p => Str(p["path"])))}")) return 1;
            foreach (var p in pages) await S.DeletePageAsync(Str(p["id"]), c.Caller);
            c.Out.Success($"Deleted {pages.Count} page(s).");
            return 0;
        }, false, SiteParams.Yes);
        var revisions = Cmd("revisions", "Lists the saved revisions of a page, or with a number shows that revision", "site pages revisions <page> [<revision>] [--page n --size n] [--json]", "site pages revisions shop:/about", SitePermissions.Read, async c =>
        {
            var page = await PageTarget(c, "site pages revisions <page> [<revision>]");
            if (c.Plain.Count > 1)
            {
                if (!Regex.IsMatch(c.Plain[1], @"^[0-9]+\z") || !int.TryParse(c.Plain[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n)) throw new SiteException("revision must be a whole number", 400, "revision");
                c.PrintJson(await S.GetRevisionAsync(Str(page["id"]), n));
                return 0;
            }
            return c.List(await S.ListRevisionsAsync(Str(page["id"]), c.Query()), "No revisions.", [Col.Number("Revision"), Col.DateTime("Saved"), Col.Text("By")], r => [Num(r["revision"]), Str(r["createdAt"]), Str(r["createdBy"])]);
        }, false, [SiteParams.JsonOut, .. SiteParams.Paging]);
        var restore = Act("restore", "Restores a page to a saved revision; this saves a new revision (needs site:edit)", "site pages restore <page> <revision>", "site pages restore shop:/about 3", SitePermissions.Edit, async c =>
        {
            var page = await PageTarget(c, "site pages restore <page> <revision>");
            var n = c.Need(1, "site pages restore <page> <revision>");
            if (!Regex.IsMatch(n, @"^[0-9]+\z") || !int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var revision)) throw new SiteException("revision must be a whole number", 400, "revision");
            var restored = await S.RestoreRevisionAsync(Str(page["id"]), revision, c.Caller);
            c.Out.Success($"Page \"{Str(restored["title"])}\" restored to revision {n} (saved as revision {Str(restored["revision"])}).");
        });
        var docGet = Act("get", "Prints the document (blocks) of a page as JSON, what `doc set` accepts", "site pages doc get <page>", "site pages doc get shop:/about", SitePermissions.Read,
            async c => c.PrintJson((await PageTarget(c, "site pages doc get <page>"))["document"]));
        var docSet = Act("set", "Replaces the document of a page with a JSON document (needs site:edit); saves a new revision", "site pages doc set <page> --json <text> | --file <path> [--revision n]", "site pages doc set shop:/about --file /data/about.json", SitePermissions.Edit, async c =>
        {
            var page = await PageTarget(c, "site pages doc set <page> --json <text> | --file <path>");
            var document = await c.RequireStructured("site pages doc set <page> --json <text> | --file <path>");
            var revision = c.RevisionOf(new JsonObject(), page);
            if (Unchanged(new JsonObject { ["document"] = document.DeepClone() }, page, ["document"]) && revision == (int?)Num(page["revision"]))
            {
                c.Out.Info("No change.");
                return;
            }
            var saved = await S.UpdatePageAsync(Str(page["id"]), new JsonObject { ["document"] = document.DeepClone(), ["revision"] = revision }, c.Caller);
            c.Out.Success($"Document of \"{Str(saved["title"])}\" saved (revision {Str(saved["revision"])}).");
        }, true, SiteParams.Revision);
        var subs = new[]
        {
            list, show, create, set, mv, cp, rm, PagePublishing("publish", "Publishes pages at their current revision (the whole site is built again)"), PagePublishing("unpublish", "Takes pages off the site (they become drafts)"), revisions, restore,
            Group("doc", "The document of a page: get, set", [docGet, docSet]), BlocksGroupFor(false),
        };
        return Group("pages", "Pages: list, show, create, set, mv, cp, rm, publish, unpublish, revisions, restore, doc, blocks", subs, list, "site pages list shop");
    }

    /// <summary>Puts a value into a body; <c>seo.title</c> is the key <c>title</c> of the object <c>seo</c> (the given and the typed words merge).</summary>
    private static void Merge(JsonObject body, string key, JsonNode? value)
    {
        if (key == "seo" && value is JsonObject typed && body["seo"] is JsonObject given)
        {
            foreach (var (k, v) in typed) given[k] = v?.DeepClone();
            return;
        }
        body[key] = value?.DeepClone();
    }

    /// <summary><c>site pages publish|unpublish &lt;page&gt;...</c>: this server cannot render, so after the usage and the permission it answers where to publish.</summary>
    private ICliCommandProcessor PagePublishing(string name, string description) =>
        Act(name, description, $"site pages {name} <page>... [--note <text>]{(name == "unpublish" ? " --yes" : "")}", $"site pages {name} shop:/about{(name == "unpublish" ? " --yes" : "")}", SitePermissions.Publish, c =>
        {
            if (c.Plain.Count == 0) throw SiteCtx.Usage($"site pages {name} <page>...");
            S.Require(c.Caller, SitePermissions.Publish);
            throw RenderOnClient();
        }, false, [Param("note", "A note kept with the new version"), .. name == "unpublish" ? new[] { SiteParams.Yes } : Array.Empty<CliCommandParameterDescriptor>()]);
}

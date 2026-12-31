using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary><c>site info</c>, <c>site stats</c> and <c>site sites ...</c>.</summary>
internal sealed partial class SiteCommandBuilder
{
    internal static readonly KeySpec[] SiteKeys =
    [
        new("name", "name", KeyType.Text), new("title", "title", KeyType.Text), new("description", "description", KeyType.Text), new("language", "language", KeyType.Text), new("path", "pathPrefix", KeyType.Text),
        new("hosts", "hosts", KeyType.List), new("base-url", "baseUrl", KeyType.Text), new("indexable", "indexable", KeyType.Bool), new("isolate-host", "isolateHost", KeyType.Bool), new("logo", "logoMediaId", KeyType.Nullable), new("favicon", "faviconMediaId", KeyType.Nullable),
        new("header", "header", KeyType.Nullable), new("footer", "footer", KeyType.Nullable), new("header-menu", "headerMenuId", KeyType.Nullable), new("footer-menu", "footerMenuId", KeyType.Nullable),
        new("footer-text", "footerText", KeyType.Text), new("media-folder", "mediaFolder", KeyType.Text), new("data-collections", "dataCollections", KeyType.List),
    ];

    private static readonly KeySpec[] CreateSiteKeys = [.. new[] { "name", "title", "description", "language", "path", "hosts", "base-url", "indexable" }.Select(k => SiteKeys.First(s => s.Key == k))];

    /// <summary>The <c>key=value</c> words of a site as a body: <c>logo=</c>, <c>favicon=</c>, <c>header=</c>, <c>footer=</c>, <c>header-menu=</c> and <c>footer-menu=</c> name a file, a part or a menu of the site.</summary>
    private Task<JsonObject> SiteBody(SiteCtx c, string siteId) => c.ReadPairs(SiteKeys, new()
    {
        ["logo"] = c.InSite(siteId, "file", (id, q) => S.ListMediaAsync(id, q), id => S.GetMediaAsync(id)),
        ["favicon"] = c.InSite(siteId, "file", (id, q) => S.ListMediaAsync(id, q), id => S.GetMediaAsync(id)),
        ["header"] = c.InSite(siteId, "part", (id, q) => S.ListPartsAsync(id, With(q, "kind", "header")), id => S.GetPartAsync(id)),
        ["footer"] = c.InSite(siteId, "part", (id, q) => S.ListPartsAsync(id, With(q, "kind", "footer")), id => S.GetPartAsync(id)),
        ["header-menu"] = c.InSite(siteId, "menu", (id, q) => S.ListMenusAsync(id, q), id => S.GetMenuAsync(id)),
        ["footer-menu"] = c.InSite(siteId, "menu", (id, q) => S.ListMenusAsync(id, q), id => S.GetMenuAsync(id)),
    });

    private static Dictionary<string, string?> With(Dictionary<string, string?> query, string key, string value)
    {
        query[key] = value;
        return query;
    }

    private static string AddressOf(JsonObject s)
    {
        var hosts = string.Join(", ", (s["hosts"] as JsonArray)?.Select(Str) ?? []);
        var prefix = Str(s["pathPrefix"]);
        return $"{(hosts == "" ? "(any host)" : hosts)}{(prefix == "" ? "/" : prefix)}";
    }

    private static void ShowSite(SiteCtx c, JsonObject s)
    {
        if (c.WantsJson)
        {
            c.PrintJson(s);
            return;
        }
        var active = Str(s["activeVersionId"]);
        string Or(string key, string other = "-") => Str(s[key]) is { Length: > 0 } v ? v : other;
        c.Out.KeyValue(Kv(
            ("Id", Str(s["id"])), ("Name", Str(s["name"])), ("Title", Str(s["title"])), ("Language", Str(s["language"])), ("Address", AddressOf(s)), ("Base URL", Or("baseUrl")), ("Indexable", Str(s["indexable"])),
            ("Console off the hosts", IsTrue(s["isolateHost"]) ? "yes (isolate-host=on)" : "no"), ("Shares the Console's address", Str(s["sharesConsoleAddress"])), ("Scripts share it", Str(s["scriptsShareConsole"])),
            ("Pages", Str(s["pageCount"])), ("Revision", Str(s["revision"])), ("State", active != "" ? $"live (version {active}){(IsTrue(s["rebuildNeeded"]) ? ", out of date: publish or rebuild" : "")}" : "not published"), ("Header part", Or("header")), ("Footer part", Or("footer")),
            ("Header menu", Or("headerMenuId")), ("Footer menu", Or("footerMenuId")), ("Media folder", Or("mediaFolder", "(default)")), ("Data collections", string.Join(", ", (s["dataCollections"] as JsonArray)?.Select(Str) ?? []) is { Length: > 0 } d ? d : "-")));
    }

    public IEnumerable<ICliCommandProcessor> InfoCommands() =>
    [
        Act("info", "The engine, the render mode and the file types uploads accept", "site info [--json]", "site info", SitePermissions.Read, c =>
        {
            var info = S.Info();
            if (c.WantsJson)
            {
                c.PrintJson(info);
                return Task.CompletedTask;
            }
            c.Out.KeyValue(Kv(("Engine", $"{Str(info["engine"])} {Str(info["engineVersion"])}"), ("Render", Str(info["render"])), ("Largest upload (bytes)", Str(info["maxUploadBytes"])), ("File types", string.Join(", ", (info["mediaTypes"] as JsonArray)?.Select(Str) ?? []))));
            return Task.CompletedTask;
        }, false, SiteParams.JsonOut),
        Act("stats", "How many sites and pages there are and how many submissions are new", "site stats [--json]", "site stats", SitePermissions.Read, async c =>
        {
            var stats = await S.StatsAsync(c.Ct);
            if (c.WantsJson) c.PrintJson(stats);
            else c.Out.KeyValue(Kv(("Sites", Str(stats["sites"])), ("Pages", Str(stats["pages"])), ("New submissions", Str(stats["newSubmissions"]))));
        }, false, SiteParams.JsonOut),
    ];

    public ICliCommandProcessor SitesGroup()
    {
        var list = Cmd("list", "Lists the sites: address, pages and whether a version is live", "site sites list [--q <text>] [--page n --size n] [--json]", "site sites list --q shop", SitePermissions.Read, async c =>
        {
            var result = await S.ListSitesAsync(c.Query("q"));
            return c.List(result, "No sites.", [Col.Code("Id"), Col.Text("Name"), Col.Text("Address"), Col.Text("Hosts"), Col.Number("Pages"), Col.Text("State")],
                s => [Str(s["id"]), Str(s["name"]), Str(s["url"]), string.Join(", ", (s["hosts"] as JsonArray)?.Select(Str) ?? []), Num(s["pageCount"]), s["activeVersionId"] != null ? "live" : "not published"], r => $"site sites show {r[0]}");
        }, false, [SiteParams.Q("the name or address"), SiteParams.JsonOut, .. SiteParams.Paging]);
        var show = Act("show", "Shows a site (by id, name or address); with --json what `site sites set --json` accepts", "site sites show <site> [--json]", "site sites show shop --json", SitePermissions.Read,
            async c => ShowSite(c, await c.ResolveSite(c.Need(0, "site sites show <site>"))), false, SiteParams.JsonOut);
        var create = Act("create", $"Creates a site with its home page (needs site:admin); {KeysHelp(CreateSiteKeys)}; or --json/--file", "site sites create <name> [key=value...] [--json <text> | --file <path>]", "site sites create Shop path=/shop language=en", SitePermissions.Admin, async c =>
        {
            var body = await c.StructuredObject();
            foreach (var (key, value) in await c.ReadPairs(CreateSiteKeys)) body[key] = value?.DeepClone();
            if (c.Plain.Count > 0 && !body.ContainsKey("name")) body["name"] = c.Plain[0];
            var site = await S.CreateSiteAsync(body, c.Caller);
            c.Out.Success($"Site \"{Str(site["name"])}\" created ({Str(site["id"])}) at {AddressOf(site)}; its home page is {Str(site["homePageId"])}.");
        }, true);
        var set = Cmd("set", $"Changes a site; {KeysHelp(SiteKeys)}; or --json/--file (what show --json prints; theme too); the permission depends on the field (site:design or site:admin)", "site sites set <site> [key=value...] [--json <text> | --file <path>] [--revision n] [--yes]", "site sites set shop name=\"Shop\" language=de indexable=false", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site sites set <site> key=value..."));
            var body = await c.StructuredObject();
            foreach (var (key, value) in await SiteBody(c, Str(site["id"]))) body[key] = value?.DeepClone();
            if (body.Count == 0) throw new SiteException($"nothing to change: give key=value words ({string.Join(", ", SiteKeys.Select(k => k.Key))}) or --json", 400, null, "usage");
            var revision = c.RevisionOf(body);
            if (revision != null) body["revision"] = revision;
            else body.Remove("revision");
            var moves = new[] { "pathPrefix", "hosts", "baseUrl" }.Where(k => body.ContainsKey(k) && Canonical(body[k]) != Canonical(site[k])).ToList();
            if (site["activeVersionId"] != null && moves.Count > 0 && !c.Confirmed($"move the live site \"{Str(site["name"])}\" to a new address ({string.Join(", ", moves)}); a live site is built again with it")) return 1;
            var result = await S.UpdateSiteAsync(Str(site["id"]), body, c.Caller);
            if (Str(result["revision"]) == Str(site["revision"]))
            {
                c.Out.Info("No change.");
                return 0;
            }
            c.Out.Success($"Site \"{Str(result["name"])}\" changed (revision {Str(result["revision"])}).");
            if (body.ContainsKey("isolateHost") && IsTrue(result["isolateHost"]) != IsTrue(site["isolateHost"]))
                c.Out.Info(IsTrue(result["isolateHost"])
                    ? $"The Console, the API and the sockets are no longer answered on {string.Join(", ", (result["hosts"] as JsonArray)?.Select(Str) ?? [])}; turn it off with `site sites set {Str(result["id"])} isolate-host=off` from another address."
                    : "The Console and the API are answered on the hosts of the site again.");
            if (IsTrue(result["rebuilt"])) c.Out.Info($"The live site was built again at the new address: version {Str(At(result, "version")["number"])} is live.");
            else if (IsTrue(result["rebuildNeeded"])) c.Out.Warning("The live site is built by the Console or `site-engine publish`: build and upload it again for the new address.");
            return 0;
        }, true, SiteParams.Revision, SiteParams.Yes);
        var rm = Cmd("rm", "Deletes a site with its pages, versions and links (the files stay in Files; needs site:admin)", "site sites rm <site> --yes", "site sites rm shop --yes", SitePermissions.Admin, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site sites rm <site> --yes"));
            if (!c.Confirmed($"delete the site \"{Str(site["name"])}\" with its {Str(site["pageCount"])} page(s), versions and links")) return 1;
            var disabled = await S.DeleteSiteAsync(Str(site["id"]), c.Caller);
            c.Out.Success($"Site \"{Str(site["name"])}\" deleted{(disabled > 0 ? $"; {disabled} flow(s) of it were disabled" : "")}.");
            return 0;
        }, false, SiteParams.Yes);
        var check = Cmd("check-address", "Checks an address without saving it: whether it is free and served", "site sites check-address path=<prefix> [hosts=a,b] [site=<site>] [--json]", "site sites check-address path=/shop hosts=shop.example.com", SitePermissions.Read, async c =>
        {
            var body = await c.ReadPairs([SiteKeys.First(k => k.Key == "path"), SiteKeys.First(k => k.Key == "hosts"), new("site", "site", KeyType.Text)]);
            if (body["site"] != null)
            {
                body["siteId"] = Str((await c.ResolveSite(Str(body["site"])))["id"]);
                body.Remove("site");
            }
            var result = await S.CheckSiteAddressAsync(body, "http://localhost");
            if (c.WantsJson)
            {
                c.PrintJson(result);
                return 0;
            }
            foreach (var a in Objects(result["addresses"])) c.Out.Text($"{Str(a["url"])}: {Str(a["state"])}{(a["takenBy"] is JsonObject taken ? $" (taken by {Str(taken["name"])})" : "")}");
            foreach (var e in Objects(result["errors"])) c.Out.Error($"{Str(e["field"])}: {Str(e["message"])}");
            foreach (var n in (result["notes"] as JsonArray) ?? []) c.Out.Info(Str(n) == "console_root_redirect" ? "The root address goes to the Console on this server." : Str(n));
            return IsTrue(result["ok"]) ? 0 : 1;
        }, false, SiteParams.JsonOut);
        var subs = new[] { list, show, create, set, rm, check };
        return Group("sites", "Sites: list, show, create, set, rm, check-address", subs, list, "site sites list");
    }
}

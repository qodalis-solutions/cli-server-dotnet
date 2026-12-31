using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// <c>site themes ...</c>: the installed theme packages (Node: <c>commands/themes.ts</c>, rules in "Commands rules" and "Themes rules" of its <c>CHOICES.md</c>). Reading needs <c>site:read</c>;
/// install, download and rm need <c>site:themes</c>; apply, add and export check the permissions of the routes they call (<c>site:design</c>, <c>site:edit</c>, <c>site:themes</c>) in the service.
/// <c>preview</c> renders where the engine runs: it answers <c>render_on_client</c>.
/// </summary>
internal sealed partial class SiteCommandBuilder
{
    private const string ThemesApiPrefix = "/api/v1/qd/site";

    private static void NoteWarnings(SiteCtx c, JsonNode? warnings)
    {
        foreach (var w in (warnings as JsonArray) ?? [])
            c.Out.Warning(w is JsonObject o ? Str(o["message"]) : Str(w));
    }

    /// <summary><c>--header-menu</c> and <c>--footer-menu</c> as menu ids: a name of one of the site's menus or an id.</summary>
    private async Task<Dictionary<string, string>> ThemeMenuIds(SiteCtx c, string siteId)
    {
        var ids = new Dictionary<string, string>();
        foreach (var (flagName, field) in new[] { ("header-menu", "headerMenuId"), ("footer-menu", "footerMenuId") })
        {
            if (c.Arg(flagName) is not { Length: > 0 } given) continue;
            var menus = Objects((await S.ListMenusAsync(siteId, new Dictionary<string, string?> { ["size"] = "100" }))["items"]);
            var found = menus.FirstOrDefault(m => Str(m["id"]) == given || string.Equals(Str(m["name"]), given, StringComparison.OrdinalIgnoreCase))
                ?? throw new SiteException($"the site has no menu \"{given}\"", 400);
            ids[field] = Str(found["id"]);
        }
        return ids;
    }

    private static List<string> CommaList(SiteCtx c, string key) => (c.Arg(key) ?? "").Split(',').Select(x => x.Trim()).Where(x => x != "").ToList();

    private async Task AddThemeContent(SiteCtx c, string siteId, string themeId)
    {
        var body = new JsonObject { ["themeId"] = themeId, ["pages"] = new JsonArray([.. CommaList(c, "pages").Select(x => (JsonNode?)x)]), ["sections"] = new JsonArray([.. CommaList(c, "sections").Select(x => (JsonNode?)x)]) };
        var done = await S.AddFromThemeAsync(siteId, body, c.Caller);
        c.Out.Success($"Added {(done["pages"] as JsonArray)?.Count ?? 0} page(s) and {(done["parts"] as JsonArray)?.Count ?? 0} section(s) from the theme {themeId} as drafts; publish to put them live.");
        NoteWarnings(c, done["warnings"]);
    }

    public ICliCommandProcessor ThemesGroup()
    {
        var list = Cmd("list", "Lists the installed themes (the looks a site can have): id, name, version, source, and the sites that use each", "site themes list [--q text] [--page n --size n] [--json]", "site themes list", SitePermissions.Read, async c =>
            c.List(await S.ListThemesAsync(c.Query("q")), "No themes installed.", [Col.Code("Id"), Col.Text("Name"), Col.Text("Version"), Col.Text("Source"), Col.Text("Scripts"), Col.Number("Used by")],
                t => [Str(t["id"]), Str(t["name"]), Str(t["version"]), Str(t["source"]), IsTrue(t["hasScripts"]) ? (IsTrue(t["scriptsActive"]) ? "yes" : "off") : "-", Num(t["usedBy"])], r => $"site themes show {r[0]}"),
            false, [SiteParams.JsonOut, SiteParams.Q("the id, name, author or description"), .. SiteParams.Paging]);
        var show = Act("show", "Shows a theme: its version, author, what it brings (pages, sections, parts, blocks, colour schemes) and the sites that use it", "site themes show <theme> [--json]", "site themes show harbor", SitePermissions.Read, async c =>
        {
            var t = await S.GetThemeAsync(c.Need(0, "site themes show <theme>"));
            if (c.WantsJson)
            {
                c.PrintJson(t);
                return;
            }
            var scripts = IsTrue(t["hasScripts"]) ? (IsTrue(t["scriptsActive"]) ? "yes" : "yes, not run on this server") : "no";
            var sites = string.Join(", ", Objects(t["sites"]).Select(s => Str(s["name"])));
            c.Out.KeyValue(Kv(("Id", Str(t["id"])), ("Name", Str(t["name"])), ("Version", Str(t["version"])), ("Author", Str(t["author"])), ("Description", Str(t["description"])), ("Source", Str(t["source"])),
                ("License", Str(t["license"]) is { Length: > 0 } license ? license : "-"), ("Scripts", scripts), ("Size", $"{Str(t["size"])} bytes"), ("Used by", sites.Length > 0 ? sites : "-")));
            var k = At(t, "contents");
            var schemes = Objects(k["schemes"]).ToList();
            c.Out.Text($"Brings {Str(k["pages"])} page(s), {Str(k["sections"])} section(s), {Str(k["parts"])} part(s), {Str(k["blocks"])} block(s) and {schemes.Count} colour scheme(s){(schemes.Count > 0 ? $": {string.Join(", ", schemes.Select(s => Str(s["id"])))}" : "")}.");
        }, false, SiteParams.JsonOut);
        var install = Act("install", "Installs a theme package (a zip of Files, needs files:read; needs site:themes). A bad package is refused with the reasons",
            "site themes install <file> [--replace] [--downgrade]  |  site themes install <name>[@version] --store [--replace] [--downgrade]", "site themes install /data/themes/harbor-3.1.1.zip", SitePermissions.Themes, async c =>
        {
            if (c.Flag("store"))
            {
                var given = c.Need(0, "site themes install <name>[@version] --store");
                var at = given.LastIndexOf('@');
                var body = new JsonObject { ["name"] = at > 0 ? given[..at] : given };
                if (at > 0 && at < given.Length - 1) body["version"] = given[(at + 1)..];
                if (c.Flag("replace")) body["replace"] = true;
                if (c.Flag("downgrade")) body["downgrade"] = true;
                var (stored, madeNew) = await S.ThemeStore.InstallAsync(body, c.Caller);
                var scriptNote = IsTrue(stored["trusted"]) ? "" : IsTrue(stored["hasScripts"]) ? "; its scripts run in the sandbox (site themes trust to change that)" : "";
                c.Out.Success($"Theme \"{Str(stored["name"])}\" {Str(stored["version"])} {(madeNew ? "installed" : $"updated from {Str(stored["previousVersion"])}")} from the Plugin store{scriptNote}.");
                NoteWarnings(c, stored["warnings"]);
                return;
            }
            var path = c.Need(0, "site themes install <file>");
            var bytes = await c.ReadFileBytes(path, SiteService.MaxThemeUploadBytes, "the filesystem plugin is not loaded: install reads the package from a file of Files");
            var (theme, created) = await S.UploadThemeAsync(new SiteUpload(bytes, Path.GetFileName(path)), c.Caller, c.Flag("replace"), c.Flag("downgrade"));
            c.Out.Success($"Theme \"{Str(theme["name"])}\" {Str(theme["version"])} {(created ? "installed" : $"updated from {Str(theme["previousVersion"])}")}.");
            NoteWarnings(c, theme["warnings"]);
            foreach (var n in theme["notes"] as JsonArray ?? []) c.Out.Info(Str(n));
        }, false, Param("store", "Install the theme with this package name from the Plugin store (the argument is the name, `name@version` for one version)", CommandParameterType.Boolean),
            Param("replace", "Replace the theme when its id is installed", CommandParameterType.Boolean), Param("downgrade", "With --replace: allow an older version", CommandParameterType.Boolean));
        var store = Cmd("store", "Lists the themes of the Plugin store (needs site:themes), with the installed version and whether an update is there", "site themes store [q] [--page <n>] [--size <n>]", "site themes store harbor", SitePermissions.Themes, async c =>
        {
            var q = c.Arg("q") ?? (c.Plain.Count > 0 && c.Plain[0] != "" ? c.Plain[0] : null);
            var query = c.Paging().Query;
            if (q != null) query["q"] = q;
            return c.List(await S.ThemeStore.ListAsync(query, c.Caller), "The Plugin store has no themes.", [Col.Code("Name"), Col.Text("Title"), Col.Text("Latest"), Col.Text("Publisher"), Col.Text("Installed"), Col.Text("Update")],
                t => [Str(t["name"]), Str(t["title"]), Str(t["version"]), (t["publisher"] as JsonObject)?["name"] is { } pn ? Str(pn) : "-", t["installed"] is JsonObject have ? Str(have["version"]) : "-", IsTrue(t["update"]) ? "yes" : "-"],
                r => $"site themes install {r[0]} --store");
        }, false, [SiteParams.JsonOut, SiteParams.Q("the name, title or description"), .. SiteParams.Paging]);
        var update = Act("update", "Updates an installed Plugin store theme to the newest version (needs site:themes)", "site themes update <theme>", "site themes update harbor", SitePermissions.Themes, async c =>
        {
            var id = c.Need(0, "site themes update <theme>");
            var done = await S.ThemeStore.UpdateAsync(id, c.Caller);
            if (IsTrue(done["updated"])) c.Out.Success($"Theme \"{id}\" updated from {Str(done["previousVersion"])} to {Str(done["version"])}.");
            else c.Out.Info($"Theme \"{id}\" is up to date ({Str(done["version"])}).");
        });
        var trust = Act("trust", "Lets the scripts of an installed theme run without the sandbox (on) or puts them back in it (off); needs site:admin. New builds of a site follow it", "site themes trust <theme> on|off", "site themes trust harbor on", SitePermissions.Admin, async c =>
        {
            const string usage = "site themes trust <theme> on|off";
            var id = c.Need(0, usage);
            var mode = c.Need(1, usage);
            if (mode is not ("on" or "off")) throw new SiteException(usage, 400, null, "usage");
            var seen = await S.GetThemeAsync(id);
            await S.SetThemeTrustAsync(id, new JsonObject { ["trusted"] = mode == "on", ["version"] = Str(seen["version"]), ["integrity"] = Str(seen["integrity"]) }, c.Caller);
            c.Out.Success($"Scripts of the theme \"{id}\" {(mode == "on" ? "are trusted: new builds run them without the sandbox" : "are no longer trusted")}.");
        });
        var download = Act("download", "Prints the address that downloads the package of a theme as a zip (needs site:themes)", "site themes download <theme>", "site themes download harbor", SitePermissions.Themes, async c =>
        {
            var id = c.Need(0, "site themes download <theme>");
            await S.DownloadThemeAsync(id, c.Caller);
            c.Out.Text($"{ThemesApiPrefix}/themes/{id}/download");
        });
        var rm = Cmd("rm", "Removes an installed theme (needs site:themes; refused for a bundled theme and while a site uses it)", "site themes rm <theme> --yes", "site themes rm my-look --yes", SitePermissions.Themes, async c =>
        {
            var id = c.Need(0, "site themes rm <theme> --yes");
            if (!c.Confirmed($"remove the theme {id}")) return 1;
            await S.RemoveThemeAsync(id, c.Caller);
            c.Out.Success($"Theme {id} removed.");
            return 0;
        }, false, SiteParams.Yes);
        var apply = Act("apply", "Puts an installed theme on a site (needs site:design): its colours and fonts and its header and footer; nothing is published. `base` is the built-in look",
            "site themes apply <site> <theme> [--scheme id] [--keep-tokens] [--keep-chrome] [--header-menu name] [--footer-menu name] [--pages a,b] [--sections a,b]", "site themes apply shop harbor --scheme pine", SitePermissions.Read, async c =>
        {
            const string usage = "site themes apply <site> <theme>";
            var site = await c.ResolveSite(c.Need(0, usage));
            var themeId = c.Need(1, usage);
            var body = new JsonObject { ["themeId"] = themeId, ["tokens"] = c.Flag("keep-tokens") ? "keep" : "theme", ["chrome"] = c.Flag("keep-chrome") ? "keep" : "theme" };
            if (c.Arg("scheme") is { Length: > 0 } scheme) body["scheme"] = scheme;
            foreach (var (field, id) in await ThemeMenuIds(c, Str(site["id"]))) body[field] = id;
            var done = await S.ApplyThemeAsync(Str(site["id"]), body, c.Caller);
            var applied = At(done, "site");
            c.Out.Success($"Theme {Str(applied["themeId"])} is on \"{Str(applied["name"])}\" (revision {Str(applied["revision"])}); publish to put it live.");
            NoteWarnings(c, done["warnings"]);
            if (c.Arg("pages") != null || c.Arg("sections") != null) await AddThemeContent(c, Str(site["id"]), themeId);
        }, false,
            Param("scheme", "A colour scheme of the theme"), Param("keep-tokens", "Keep the site's own colours and fonts", CommandParameterType.Boolean), Param("keep-chrome", "Keep the site's own header and footer", CommandParameterType.Boolean),
            Param("header-menu", "The menu (name or id) the theme's header menu block shows (default: the one the site's header uses, else its first menu)"),
            Param("footer-menu", "The menu the theme's footer menu block shows (default: the one the site's footer uses, else the header's)"),
            Param("pages", "Also add these ready pages of the theme (ids, separated by commas; needs site:edit)"), Param("sections", "Also add these ready sections of the theme as shared parts (ids, separated by commas)"));
        var add = Act("add", "Adds ready pages and sections of an installed theme to a site (drafts and shared parts; needs site:edit); nothing is published", "site themes add <site> <theme> [--pages a,b] [--sections a,b]", "site themes add shop harbor --pages pricing,contact --sections cta-band", SitePermissions.Read, async c =>
        {
            const string usage = "site themes add <site> <theme> [--pages a,b] [--sections a,b]";
            var site = await c.ResolveSite(c.Need(0, usage));
            await AddThemeContent(c, Str(site["id"]), c.Need(1, usage));
        }, false, Param("pages", "Ids of ready pages of the theme, separated by commas"), Param("sections", "Ids of ready sections of the theme, separated by commas"));
        var preview = Act("preview", "Renders a page as it would look with a theme, without changing the site; prints the HTML (or the size with no --json)", "site themes preview <site> <page> [<theme>] [--scheme id] [--json] (a page is its id or a path such as /about)", "site themes preview shop /about harbor", SitePermissions.Read, async c =>
        {
            const string usage = "site themes preview <site> <page> [<theme>]";
            var site = await c.ResolveSite(c.Need(0, usage));
            var reference = c.Need(1, usage);
            var page = await S.FindPageAsync(Str(site["id"]), reference) ?? throw new SiteException($"page not found: {reference}", 404);
            var body = new JsonObject { ["pageId"] = page.Id };
            if (c.Plain.Count > 2 && c.Plain[2] != "") body["themeId"] = c.Plain[2];
            if (c.Arg("scheme") is { Length: > 0 } scheme) body["scheme"] = scheme;
            // this server never renders: the site and the body are checked, then the answer is render_on_client
            var result = await S.PreviewSiteAsync(Str(site["id"]), body);
            if (c.WantsJson) c.PrintJson(result);
            else c.Out.Text(Str(result["html"]));
        }, false, SiteParams.JsonOut, Param("scheme", "A colour scheme of the theme"));
        var export = Act("export", "Saves a site as a theme package: its colours and fonts, header and footer, and the pages and shared sections you choose (needs site:design and site:themes)",
            "site themes export <site> <id> --name <text> [--version 1.0.0] [--author <text>] [--description <text>] [--pages /,/about] [--sections a,b] [--replace]", "site themes export shop my-look --name \"My look\" --pages /,/about", SitePermissions.Read, async c =>
        {
            const string usage = "site themes export <site> <id> --name <text>";
            var site = await c.ResolveSite(c.Need(0, usage));
            var id = c.Need(1, usage);
            var name = c.Arg("name");
            if (string.IsNullOrEmpty(name)) throw new SiteException($"usage: {usage}", 400, null, "usage");
            var siteId = Str(site["id"]);
            var pages = new JsonArray();
            foreach (var reference in CommaList(c, "pages"))
                pages.Add((await S.FindPageAsync(siteId, reference) ?? throw new SiteException($"page not found: {reference}", 404)).Id);
            var sections = new JsonArray();
            foreach (var reference in CommaList(c, "sections"))
            {
                var part = Objects((await S.ListPartsAsync(siteId, new Dictionary<string, string?> { ["kind"] = "shared", ["size"] = "100" }))["items"]).FirstOrDefault(p => Str(p["id"]) == reference || Str(p["name"]) == reference)
                    ?? throw new SiteException($"shared part not found: {reference}", 404);
                sections.Add(Str(part["id"]));
            }
            var body = new JsonObject { ["id"] = id, ["name"] = name, ["version"] = c.Arg("version") ?? "1.0.0", ["author"] = c.Arg("author") ?? c.Caller.Name ?? "Unknown", ["pages"] = pages, ["sections"] = sections };
            if (c.Arg("description") is { Length: > 0 } description) body["description"] = description;
            if (c.Flag("replace")) body["replace"] = true;
            var (theme, created) = await S.ExportThemeAsync(siteId, body, c.Caller);
            c.Out.Success($"Site \"{Str(site["name"])}\" saved as the theme \"{Str(theme["name"])}\" {Str(theme["version"])} ({(created ? "installed" : "replaced")}); download it from {ThemesApiPrefix}/themes/{id}/download.");
            NoteWarnings(c, theme["warnings"]);
        }, false,
            Param("name", "The name of the theme"), Param("version", "Its version (default 1.0.0)"), Param("author", "The author (default: you)"), Param("description", "A short description"),
            Param("pages", "Pages to include (ids or paths such as /about), separated by commas"), Param("sections", "Shared parts to include as sections (ids or names), separated by commas"),
            Param("replace", "Replace an installed theme with this id", CommandParameterType.Boolean));
        return Group("themes", "Installed themes (the looks of sites): list, show, install, store, update, trust, download, rm, apply, add, preview, export", [list, show, install, store, update, trust, download, rm, apply, add, preview, export], list, "site themes list");
    }
}

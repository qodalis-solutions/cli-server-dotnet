using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// <c>site publish</c>, <c>site versions ...</c>, <c>site redirects ...</c>, <c>site export</c> and <c>site flows ...</c>. This server never renders: what publishes checks the site and the permission, then answers
/// <c>render_on_client</c> and where to publish; versions are listed, activated, deleted and exported as on a server that renders.
/// </summary>
internal sealed partial class SiteCommandBuilder
{
    public ICliCommandProcessor PublishCommand() =>
        Act("publish", "Publishes the site again (a new version with the current menus, theme and uploads); --pages publishes pages too, --unpublish takes pages off, --all publishes every draft and changed page", "site publish <site> [--pages <page>,<page>] [--unpublish <page>,<page>] [--all] [--note <text>]", "site publish shop --all --note \"Spring update\"", SitePermissions.Publish, async c =>
        {
            await c.ResolveSite(c.Need(0, "site publish <site>"));
            S.Require(c.Caller, SitePermissions.Publish);
            throw RenderOnClient();
        }, false, [Param("pages", "Pages to publish, separated by commas (id or <site>:<path>)"), Param("unpublish", "Pages to take off, separated by commas"), Param("all", "Publish every draft and changed page", CommandParameterType.Boolean), Param("note", "A note kept with the version"), SiteParams.Yes]);

    private async Task<JsonObject> VersionTarget(SiteCtx c, string reference)
    {
        if (IdLike.IsMatch(reference)) return await S.GetVersionAsync(reference);
        var colon = reference.LastIndexOf(':');
        if (colon <= 0 || !Regex.IsMatch(reference[(colon + 1)..], @"^[0-9]+\z")) throw new SiteException($"version not found: {reference} (name a version by its id or as <site>:<number>, like shop:3)", 404);
        var site = await c.ResolveSite(reference[..colon]);
        if (!long.TryParse(reference[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number)) throw new SiteException($"version not found: {reference}", 404);
        var versions = await SiteCtx.AllPages(q => S.ListVersionsAsync(Str(site["id"]), q));
        return versions.FirstOrDefault(v => Num(v["number"]) == number) ?? throw new SiteException($"version not found: {number} of {Str(site["name"])}", 404);
    }

    public ICliCommandProcessor VersionsGroup()
    {
        var list = Cmd("list", "Lists the versions of a site, newest first; the live one is marked", "site versions list <site> [--page n --size n] [--json]", "site versions list shop", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site versions list <site>"));
            return c.List(await S.ListVersionsAsync(Str(site["id"]), c.Query()), "No versions.", [Col.Code("Id"), Col.Number("Number"), Col.Text("Live"), Col.Number("Files"), Col.DateTime("Created"), Col.Text("Note")],
                v => [Str(v["id"]), Num(v["number"]), IsTrue(v["active"]) ? "live" : "", Num(v["fileCount"]), Str(v["createdAt"]), Str(v["note"])], r => $"site versions show {r[0]}");
        }, false, [SiteParams.JsonOut, .. SiteParams.Paging]);
        var show = Act("show", "Shows a version (id or <site>:<number>)", "site versions show <version> [--json]", "site versions show shop:3", SitePermissions.Read, async c =>
        {
            var v = await S.GetVersionAsync(Str((await VersionTarget(c, c.Need(0, "site versions show <version>")))["id"]));
            if (c.WantsJson)
            {
                c.PrintJson(v);
                return;
            }
            c.Out.KeyValue(Kv(("Id", Str(v["id"])), ("Number", Str(v["number"])), ("Live", Str(v["active"])), ("Files", Str(v["fileCount"])), ("Created", $"{Str(v["createdAt"])} by {(Str(v["createdBy"]) is { Length: > 0 } by ? by : "-")}"),
                ("Note", Str(v["note"]) is { Length: > 0 } note ? note : "-"), ("Site revision", Str(v["siteRevision"]) is { Length: > 0 } rev ? rev : "-")));
        }, false, SiteParams.JsonOut);
        var activate = Cmd("activate", "Makes a version the live one (a rollback)", "site versions activate <version> --yes", "site versions activate shop:2 --yes", SitePermissions.Publish, async c =>
        {
            var v = await VersionTarget(c, c.Need(0, "site versions activate <version> --yes"));
            if (!c.Confirmed($"make version {Str(v["number"])} the live one")) return 1;
            var done = await S.ActivateVersionAsync(Str(v["id"]), c.Caller);
            c.Out.Success($"Version {Str(done["number"])} is live.");
            return 0;
        }, false, SiteParams.Yes);
        var rm = Cmd("rm", "Deletes a version that is not the live one (needs site:admin)", "site versions rm <version> --yes", "site versions rm shop:1 --yes", SitePermissions.Admin, async c =>
        {
            var v = await VersionTarget(c, c.Need(0, "site versions rm <version> --yes"));
            if (!c.Confirmed($"delete version {Str(v["number"])}")) return 1;
            await S.DeleteVersionAsync(Str(v["id"]), c.Caller);
            c.Out.Success($"Version {Str(v["number"])} deleted.");
            return 0;
        }, false, SiteParams.Yes);
        var export = Act("export", "Prints the address that downloads a version as a zip (needs site:admin; a terminal does not carry the file)", "site versions export <version>", "site versions export shop:3", SitePermissions.Admin, async c =>
        {
            var v = await VersionTarget(c, c.Need(0, "site versions export <version>"));
            S.Require(c.Caller, SitePermissions.Admin);
            c.Out.Text($"{SiteConstants.AdminPrefix}/versions/{Str(v["id"])}/export");
        });
        return Group("versions", "Site versions: list, show, activate, rm, export", [list, show, activate, rm, export], list, "site versions list shop");
    }

    public ICliCommandProcessor RedirectsGroup()
    {
        var list = Cmd("list", "Lists the redirects of a site", "site redirects list <site> [--page n --size n] [--json]", "site redirects list shop", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site redirects list <site>"));
            return c.List(await S.ListRedirectsAsync(Str(site["id"]), c.Query()), "No redirects.", [Col.Code("Id"), Col.Code("From"), Col.Code("To"), Col.Text("Kind")],
                r => [Str(r["id"]), Str(r["fromPath"]), Str(r["toPath"]), IsTrue(r["auto"]) ? "automatic" : "manual"]);
        }, false, [SiteParams.JsonOut, .. SiteParams.Paging]);
        var add = Act("add", "Adds a redirect (needs site:publish); the new version has it after the next publish", "site redirects add <site> <from> <to>", "site redirects add shop /old /about", SitePermissions.Publish, async c =>
        {
            const string usageText = "site redirects add <site> <from> <to>";
            var site = await c.ResolveSite(c.Need(0, usageText));
            var r = await S.CreateRedirectAsync(Str(site["id"]), new JsonObject { ["fromPath"] = c.Need(1, usageText), ["toPath"] = c.Need(2, usageText) }, c.Caller);
            c.Out.Success($"Redirect {Str(r["fromPath"])} -> {Str(r["toPath"])} added ({Str(r["id"])}).");
        });
        var rm = Cmd("rm", "Deletes a redirect", "site redirects rm <id> --yes", "site redirects rm 01H... --yes", SitePermissions.Publish, async c =>
        {
            var id = c.Need(0, "site redirects rm <id> --yes");
            if (!c.Confirmed($"delete the redirect {id}")) return 1;
            await S.DeleteRedirectAsync(id, c.Caller);
            c.Out.Success("Redirect deleted.");
            return 0;
        }, false, SiteParams.Yes);
        return Group("redirects", "Redirects: list, add, rm", [list, add, rm], list, "site redirects list shop");
    }

    public ICliCommandProcessor ExportCommand() =>
        Act("export", "Prints the address that downloads the live version of a site as a zip", "site export <site>", "site export shop", SitePermissions.Admin, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site export <site>"));
            S.Require(c.Caller, SitePermissions.Admin);
            if (site["activeVersionId"] is not { } active) throw new SiteException("the site has no live version yet");
            c.Out.Text($"{SiteConstants.AdminPrefix}/versions/{Str(active)}/export");
        });

    public ICliCommandProcessor FlowsGroup()
    {
        var list = Cmd("list", "Lists the flows of the flows plugin that belong to a site (needs flows:read; only with the flows plugin)", "site flows list <site> [--page n --size n] [--json]", "site flows list shop", SitePermissions.Read, async c =>
        {
            var scopes = S.OpenFlowScopes() ?? throw new SiteException("the flows plugin is not loaded on this server", 503, null, "flows_unavailable");
            var site = await c.ResolveSite(c.Need(0, "site flows list <site>"));
            if (!c.Caller.Can("flows:read")) throw new SiteException("forbidden: missing permission flows:read", 403);
            var (_, query) = c.Paging();
            var result = await scopes.ListScopeAsync("site", Str(site["id"]), c.Caller.UserId, c.Caller.Name, c.Caller.Can, int.Parse(query["page"]!, CultureInfo.InvariantCulture), int.Parse(query["size"]!, CultureInfo.InvariantCulture), c.Ct)
                ?? throw new SiteException("the flows plugin of this server cannot list the flows of a site", 503, null, "flows_unavailable");
            return c.List(result, "No flows for this site.", [Col.Code("Name"), Col.Text("Title"), Col.Text("Enabled"), Col.Text("Published")],
                f => [Str(f["name"]), Str(f["title"]), IsTrue(f["enabled"]) ? "yes" : "no", f["publishedVersion"] != null ? Str(f["publishedVersion"]) : "-"]);
        }, false, [SiteParams.JsonOut, .. SiteParams.Paging]);
        return Group("flows", "Flows of a site (flows plugin): list", [list], list, "site flows list shop");
    }
}

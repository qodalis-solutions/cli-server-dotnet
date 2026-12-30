using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// <c>site theme ...</c>: the design tokens of a site (colours, fonts, spacing) and the engine's ready-made presets. <c>site themes ...</c> (installable theme packages) is not built on this server: it has no theme store.
/// </summary>
internal sealed partial class SiteCommandBuilder
{
    public ICliCommandProcessor ThemeGroup()
    {
        var show = Act("show", "Prints the theme of a site (colours, fonts, spacing) as JSON, what `theme set` accepts", "site theme show <site>", "site theme show shop", SitePermissions.Read,
            async c => c.PrintJson((await c.ResolveSite(c.Need(0, "site theme show <site>")))["theme"]));
        var set = Cmd("set", "Replaces the theme of a site with a JSON theme (needs site:design); a theme that does not validate is refused with the reasons", "site theme set <site> --json <theme> | --file <path> [--revision n]", "site theme set shop --file /data/theme.json", SitePermissions.Read, async c =>
        {
            const string usage = "site theme set <site> --json <theme> | --file <path>";
            var site = await c.ResolveSite(c.Need(0, usage));
            var theme = await c.RequireStructured(usage);
            return await ApplyTheme(c, site, theme, (name, revision) => $"Theme of \"{name}\" saved (revision {revision}); publish to put it live.");
        }, true, SiteParams.Revision);
        var presets = Act("presets", "Lists the ready-made themes", "site theme presets [--json]", "site theme presets", SitePermissions.Read, c =>
        {
            var all = SiteTheme.Presets;
            if (c.WantsJson) c.PrintJson(new JsonArray([.. all.Select(p => (JsonNode?)new JsonObject { ["id"] = p["id"]?.DeepClone(), ["name"] = p["name"]?.DeepClone(), ["description"] = p["description"]?.DeepClone() })]));
            else c.Out.Table(all.Select(p => (object)new object?[] { Str(p["id"]), Str(p["name"]), Str(p["description"]) }).ToList(), [Col.Code("Id"), Col.Text("Name"), Col.Text("Description")]);
            return Task.CompletedTask;
        }, false, SiteParams.JsonOut);
        var apply = Cmd("apply-preset", "Replaces the theme of a site with a preset (needs site:design); the site keeps its custom fonts only if the preset names them", "site theme apply-preset <site> <preset> [--revision n]", "site theme apply-preset shop midnight", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site theme apply-preset <site> <preset>"));
            var id = c.Need(1, "site theme apply-preset <site> <preset>");
            var preset = SiteTheme.Presets.FirstOrDefault(p => Str(p["id"]) == id) ?? throw new SiteException($"preset not found: {id}; the presets are: {string.Join(", ", SiteTheme.Presets.Select(p => Str(p["id"])))}", 404);
            return await ApplyTheme(c, site, preset["theme"]!.DeepClone(), (name, revision) => $"Theme \"{Str(preset["name"])}\" applied to \"{name}\" (revision {revision}); publish to put it live.");
        }, false, SiteParams.Revision);
        return Group("theme", "The theme of a site: show, set, presets, apply-preset", [show, set, presets, apply], null, "site theme presets");
    }

    private async Task<int> ApplyTheme(SiteCtx c, JsonObject site, JsonNode theme, Func<string, string, string> message)
    {
        var revision = c.RevisionOf(new JsonObject());
        var body = new JsonObject { ["theme"] = theme };
        if (revision != null) body["revision"] = revision;
        var result = await S.UpdateSiteAsync(Str(site["id"]), body, c.Caller);
        if (Str(result["revision"]) == Str(site["revision"]))
        {
            c.Out.Info("No change.");
            return 0;
        }
        c.Out.Success(message(Str(result["name"]), Str(result["revision"])));
        return 0;
    }
}

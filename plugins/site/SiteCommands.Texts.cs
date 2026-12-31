using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary><c>site texts ...</c>: the named texts of a site that any text field can show with a binding (port of the Node <c>commands/texts.ts</c>).</summary>
internal sealed partial class SiteCommandBuilder
{
    public ICliCommandProcessor TextsGroup()
    {
        var list = Cmd("list", "Lists the named texts of a site", "site texts list <site> [--page n --size n] [--json]", "site texts list shop", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site texts list <site>"));
            return c.List(await S.ListTextsAsync(Str(site["id"]), c.Query(), c.Caller), "No texts.", [Col.Code("Name"), Col.Text("Value")], t => [Str(t["name"]), Str(t["value"])]);
        }, false, [SiteParams.JsonOut, .. SiteParams.Paging]);
        var set = Act("set", "Sets a named text (a site that shows it has it after the next publish; needs site:edit)", "site texts set <site> <name> <value...>", "site texts set shop announcement \"Closed on Monday\"", SitePermissions.Edit, async c =>
        {
            const string usageText = "site texts set <site> <name> <value>";
            var site = await c.ResolveSite(c.Need(0, usageText));
            var name = c.Need(1, usageText);
            var value = string.Join(' ', c.Plain.Skip(2));
            var done = await S.SetTextAsync(Str(site["id"]), name, new JsonObject { ["value"] = value }, c.Caller);
            // this server does not render: a live site shows the old text until it is built again and uploaded
            if (!IsTrue(done["changed"])) c.Out.Info("No change.");
            else c.Out.Success($"Text \"{name}\" set{(Str(done["reason"]) == "render_on_client" ? "; the live site shows it after the next publish (this server does not render: publish from the Console)" : "")}.");
        });
        var rm = Cmd("rm", "Removes a named text (a text that pages show needs force=1: its last value then stays as plain text)", "site texts rm <site> <name> [force=1] --yes", "site texts rm shop announcement --yes", SitePermissions.Edit, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site texts rm <site> <name>"));
            var name = c.Need(1, "site texts rm <site> <name>");
            if (!c.Confirmed($"delete the text \"{name}\"")) return 1;
            await S.DeleteTextAsync(Str(site["id"]), name, c.Caller, c.Pairs.Any(p => p.Key == "force" && p.Value is "1" or "true"));
            c.Out.Success($"Text \"{name}\" removed.");
            return 0;
        }, false, SiteParams.Yes);
        return Group("texts", "Named texts of a site: list, set, rm", [list, set, rm], list, "site texts list shop");
    }
}

using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The terminal side of the flow steps that had no command: maintenance of one site, a block's fields on a page or a part, an item of a menu and the fields of a submission a flow may write
/// (<c>site maintenance</c>, <c>site pages blocks set</c>, <c>site parts blocks set</c>, <c>site menus item</c>, <c>site forms submission values</c>). Node has none of these; every operation of the plugin is a command here.
/// </summary>
internal sealed partial class SiteCommandBuilder
{
    public ICliCommandProcessor MaintenanceCommand() =>
        Act("maintenance", "Puts one site in maintenance (every address of it answers 503 with the message) or takes it out; the other sites are not touched (needs site:admin)", "site maintenance <site> on|off [--message <text>]", "site maintenance shop on --message \"Back at noon\"", SitePermissions.Admin, async c =>
        {
            const string usageText = "site maintenance <site> on|off [--message <text>]";
            var site = await c.ResolveSite(c.Need(0, usageText));
            var state = c.Need(1, usageText);
            if (state is not ("on" or "off")) throw SiteCtx.Usage(usageText);
            var body = new JsonObject { ["on"] = state == "on" };
            if (c.Arg("message") is { } message) body["message"] = message;
            var done = await S.SetMaintenanceAsync(Str(site["id"]), body, c.Caller);
            c.Out.Success(state == "on" ? $"\"{Str(site["name"])}\" is in maintenance." : $"\"{Str(site["name"])}\" is out of maintenance.");
            _ = done;
        }, false, Param("message", "Shown to visitors (at most 300 characters)"));

    /// <summary><c>blocks set</c> for a page or a part: <paramref name="part"/> says which.</summary>
    private ICliCommandProcessor BlocksGroupFor(bool part)
    {
        var kind = part ? "part" : "page";
        var usageText = $"site {kind}s blocks set <{kind}> <block> --json <fields>";
        var set = Act("set", $"Sets fields of one block of a {kind} by block id: --json {{ \"text\": \"Closed on Monday\" }}; the values replace the block's settings of the same name (a draft until published; needs site:edit{(part ? ", site:design for a header or footer" : "")})", usageText,
            $"site {kind}s blocks set shop:{(part ? "\"Top bar\"" : "/about")} intro --json '{{\"body\":\"Closed\"}}'", SitePermissions.Edit, async c =>
            {
                var target = part ? await PartTarget(c, c.Need(0, usageText)) : await PageTarget(c, usageText);
                var block = c.Need(1, usageText);
                var fields = await c.RequireStructured(usageText);
                if (fields is not JsonObject values) throw new SiteException("the fields must be a JSON object", 400, null, "usage");
                await S.EditBlocksAsync(part ? null : Str(target["id"]), part ? Str(target["id"]) : null, new JsonObject { [block] = values.DeepClone() }, c.Caller);
                c.Out.Success($"Block \"{block}\" changed.");
            }, true);
        return Group("blocks", $"The blocks of a {kind}: set", [set]);
    }

    private ICliCommandProcessor MenuItemGroup()
    {
        ICliCommandProcessor Item(string name, string op, string text, string usage, string example) => Act(name, $"{text} (needs site:edit)", usage, example, SitePermissions.Edit, async c =>
        {
            var menu = await MenuTarget(c, usage);
            var label = c.Need(1, usage);
            var to = c.Arg("to");
            JsonObject? link = to == null ? null : to.StartsWith('/') ? new JsonObject { ["type"] = "page", ["pageId"] = to } : new JsonObject { ["type"] = "url", ["url"] = to };
            if (op == "add" && link == null) throw SiteCtx.Usage(usage);
            int? position = c.Arg("position") is { } p && int.TryParse(p, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
            var saved = await S.SetMenuItemAsync(Str(menu["id"]), op, label, c.Arg("new-label"), link, position, c.Caller);
            c.Out.Success($"Menu \"{Str(saved["name"])}\" has {CountItems(saved["items"])} item(s).");
        }, false, Param("to", "An address or a path of a page such as /about"), Param("new-label", "The new label (set)"), Param("position", "Where to add it: 0 is first, default last", CommandParameterType.Number));
        return Group("item", "One item of a menu, found by its label at the top level: add, set, rm", [
            Item("add", "add", "Adds an item to a menu", "site menus item add <menu> <label> --to <address> [--position n]", "site menus item add shop:Main Docs --to https://example.com/docs"),
            Item("set", "set", "Renames an item or changes its address", "site menus item set <menu> <label> [--new-label <label>] [--to <address>]", "site menus item set shop:Main Docs --new-label Documentation"),
            Item("rm", "remove", "Removes an item", "site menus item rm <menu> <label>", "site menus item rm shop:Main Docs"),
        ]);
    }

    private ICliCommandProcessor SubmissionValues() =>
        Act("values", "Writes values into the fields a form declares \"set by a flow\" (an estimate, a reply): --json { \"estimate\": 290 }; other fields cannot be written (needs site:forms)", "site forms submission values <submission> --json <values>", "site forms submission values 01H... --json '{\"estimate\":290}'", SitePermissions.Forms, async c =>
        {
            const string usageText = "site forms submission values <submission> --json <values>";
            var id = c.Need(0, usageText);
            var values = await c.RequireStructured(usageText);
            if (values is not JsonObject) throw new SiteException("the values must be a JSON object", 400, null, "usage");
            await S.UpdateSubmissionValuesAsync(id, new JsonObject { ["values"] = values.DeepClone() }, c.Caller);
            c.Out.Success("Values saved.");
        }, true);
}

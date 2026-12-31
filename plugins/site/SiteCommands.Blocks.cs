using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary><c>site blocks ...</c>: the block packs other plugins added to the builder (Node: <c>commands/blocks.ts</c>). Reading needs <c>site:read</c>; <c>disable</c> and <c>enable</c> need <c>site:admin</c>.</summary>
internal sealed partial class SiteCommandBuilder
{
    public ICliCommandProcessor BlocksGroup()
    {
        var list = Act("list", "Lists the block packs that other plugins added to the builder and their blocks", "site blocks list [--page n --size n] [--json]", "site blocks list", SitePermissions.Read, async c =>
        {
            var result = S.ListBlockPacks(c.Query());
            if (c.WantsJson)
            {
                c.PrintJson(result);
                return;
            }
            var items = Objects(result["items"]).ToList();
            if (items.Count == 0)
            {
                c.Out.Info("No block packs: no plugin has added blocks.");
                return;
            }
            var rows = items.SelectMany(p => Objects(p["blocks"]).Select(b => (object)new object?[] { Str(p["id"]), Str(p["plugin"]), Str(b["type"]), Str(b["name"]), IsTrue(p["scripts"]) ? "yes" : "no", IsTrue(p["disabled"]) ? "off" : "on" })).ToList();
            c.Out.Table(rows, [Col.Code("Pack"), Col.Code("Plugin"), Col.Code("Block"), Col.Text("Name"), Col.Text("Script"), Col.Text("State")], new CliTableOptions { Total = Num(result["total"]), Page = c.Paging().Page });
            await Task.CompletedTask;
        }, false, [SiteParams.JsonOut, .. SiteParams.Paging]);
        ICliCommandProcessor Toggle(string name) => Act(name, name == "disable"
            ? "Switches a block pack off: its blocks become placeholders and its scripts stop running (needs site:admin)"
            : "Switches a block pack on again (needs site:admin)", $"site blocks {name} <pack>", $"site blocks {name} weather", SitePermissions.Admin, async c =>
        {
            var id = c.Need(0, $"site blocks {name} <pack>");
            await S.SetBlockPackDisabledAsync(id, name == "disable", c.Caller);
            c.Out.Success($"Block pack \"{id}\" switched {(name == "disable" ? "off" : "on")}.");
        });
        return Group("blocks", "Blocks from other plugins: list, disable, enable", [list, Toggle("disable"), Toggle("enable")], list, "site blocks list");
    }
}

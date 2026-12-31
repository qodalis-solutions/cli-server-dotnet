using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary><c>site scripts ...</c>: the owner's own scripts of a site (port of the Node <c>commands/scripts.ts</c>); changing them needs <c>site:scripts</c>.</summary>
internal sealed partial class SiteCommandBuilder
{
    private static readonly string[] ScriptKeys = ["name", "kind", "preset", "src", "code", "placement", "consent", "enabled"];
    private static readonly Regex PagesWord = new("^(only|except):(.*)\\z", RegexOptions.CultureInvariant | RegexOptions.Singleline);

    /// <summary>The script with the <c>key=value</c> words applied: the known keys, <c>value.&lt;name&gt;=</c> for a preset's values, <c>attr.&lt;name&gt;=</c> for attributes, <c>pages=all|only:id,id|except:id,id</c>.</summary>
    private static JsonObject ScriptWith(SiteCtx c, JsonObject from)
    {
        var output = (JsonObject)from.DeepClone();
        foreach (var (key, value) in c.Pairs)
        {
            if (ScriptKeys.Contains(key)) output[key] = key == "enabled" ? JsonValue.Create(value == "true") : JsonValue.Create(value);
            else if (key.StartsWith("value.", StringComparison.Ordinal)) (output["values"] as JsonObject ?? (JsonObject)(output["values"] = new JsonObject()))[key[6..]] = value;
            else if (key.StartsWith("attr.", StringComparison.Ordinal)) (output["attributes"] as JsonObject ?? (JsonObject)(output["attributes"] = new JsonObject()))[key[5..]] = value == "true" ? JsonValue.Create(true) : JsonValue.Create(value);
            else if (key == "pages")
            {
                if (value == "all") output["pages"] = "all";
                else
                {
                    var m = PagesWord.Match(value);
                    if (!m.Success) throw new SiteException("pages must be all, only:<id,id> or except:<id,id>", 400, "pages", "usage");
                    output["pages"] = new JsonObject { [m.Groups[1].Value] = new JsonArray(m.Groups[2].Value.Split(',').Where(x => x != "").Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) };
                }
            }
            else throw new SiteException($"unknown setting \"{key}\"", 400, key, "usage");
        }
        return output;
    }

    public ICliCommandProcessor ScriptsGroup()
    {
        async Task<JsonArray> Current(SiteCtx c, string siteId) => (JsonArray)(await S.ListScriptsAsync(siteId))["scripts"]!;
        async Task Save(SiteCtx c, string siteId, IEnumerable<JsonNode?> scripts) => await S.UpdateSiteAsync(siteId, new JsonObject { ["scripts"] = new JsonArray(scripts.ToArray()) }, c.Caller);

        var list = Cmd("list", "Lists the scripts of a site and whether the theme's own script runs", "site scripts list <site> [--json]", "site scripts list shop", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site scripts list <site>"));
            var result = await S.ListScriptsAsync(Str(site["id"]));
            var scripts = (JsonArray)result["scripts"]!;
            var code = c.List(new JsonObject { ["items"] = scripts.DeepClone(), ["total"] = scripts.Count }, "No scripts.", [Col.Code("Id"), Col.Text("Name"), Col.Text("Kind"), Col.Text("Placement"), Col.Text("Consent"), Col.Text("On")],
                s => [Str(s["id"]), Str(s["name"]), Str(s["kind"]), Str(s["placement"]), Str(s["consent"]), IsTrue(s["enabled"]) ? "yes" : "no"]);
            if (!c.WantsJson && Str(result["themeScripts"]?["reason"]) == "site_scripts") c.Out.Warning("The theme's own script is off because the site uses its own scripts; trust the theme to run both.");
            return code;
        }, false, SiteParams.JsonOut);
        var presets = Cmd("presets", "Lists the ready-made scripts (analytics and the like) and the values each asks for", "site scripts presets [--json]", "site scripts presets", SitePermissions.Read, c =>
        {
            var items = (JsonArray)S.ScriptPresets()["items"]!;
            return Task.FromResult(c.List(new JsonObject { ["items"] = items.DeepClone(), ["total"] = items.Count }, "No presets.", [Col.Code("Id"), Col.Text("Name"), Col.Text("Values")],
                p => [Str(p["id"]), Str(p["label"]), string.Join(", ", (p["values"] as JsonArray ?? []).Select(v => Str(v?["name"])))]));
        }, false, SiteParams.JsonOut);
        var add = Act("add", "Adds a script: kind=preset preset=<id> value.<name>=..., kind=external src=https://..., or kind=code code=...", "site scripts add <site> <id> name=<text> kind=preset|external|code [preset=... value.x=... src=... code=...] [placement=head|bodyEnd] [consent=none|analytics|marketing|preferences] [pages=all|only:ids|except:ids]",
            "site scripts add shop stats name=\"Analytics\" kind=preset preset=ga4 value.measurementId=G-ABC123DEF4 consent=analytics", SitePermissions.Scripts, async c =>
            {
                var site = await c.ResolveSite(c.Need(0, "site scripts add <site> <id> ..."));
                var id = c.Need(1, "site scripts add <site> <id> ...");
                var scripts = await Current(c, Str(site["id"]));
                if (scripts.OfType<JsonObject>().Any(s => Str(s["id"]) == id)) throw new SiteException($"a script \"{id}\" exists: use set", 409, "id", "duplicate");
                var made = ScriptWith(c, new JsonObject { ["id"] = id, ["name"] = id, ["enabled"] = true, ["placement"] = "bodyEnd", ["pages"] = "all", ["consent"] = "none" });
                await Save(c, Str(site["id"]), [.. scripts.Select(s => s?.DeepClone()), made]);
                c.Out.Success($"Script \"{id}\" added (publish the site to send it).");
            });
        var set = Act("set", "Changes a script (same key=value words as add)", "site scripts set <site> <id> key=value...", "site scripts set shop stats consent=marketing", SitePermissions.Scripts, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site scripts set <site> <id> ..."));
            var id = c.Need(1, "site scripts set <site> <id> ...");
            var scripts = await Current(c, Str(site["id"]));
            if (!scripts.OfType<JsonObject>().Any(s => Str(s["id"]) == id)) throw new SiteException($"no script \"{id}\"", 404, null, "not_found");
            await Save(c, Str(site["id"]), scripts.Select(s => Str(s?["id"]) == id ? ScriptWith(c, (JsonObject)s!) : s?.DeepClone()));
            c.Out.Success($"Script \"{id}\" changed (publish the site to send it).");
        });
        ICliCommandProcessor Toggle(string name) => Act(name, name == "enable" ? "Turns a script on" : "Turns a script off (the entry stays)", $"site scripts {name} <site> <id>", $"site scripts {name} shop stats", SitePermissions.Scripts, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, $"site scripts {name} <site> <id>"));
            var id = c.Need(1, $"site scripts {name} <site> <id>");
            var scripts = await Current(c, Str(site["id"]));
            if (!scripts.OfType<JsonObject>().Any(s => Str(s["id"]) == id)) throw new SiteException($"no script \"{id}\"", 404, null, "not_found");
            await Save(c, Str(site["id"]), scripts.Select(s =>
            {
                var copy = (JsonObject)s!.DeepClone();
                if (Str(copy["id"]) == id) copy["enabled"] = name == "enable";
                return (JsonNode?)copy;
            }));
            c.Out.Success($"Script \"{id}\" is {(name == "enable" ? "on" : "off")} (publish the site to send it).");
        });
        var remove = Cmd("remove", "Removes a script", "site scripts remove <site> <id> --yes", "site scripts remove shop stats --yes", SitePermissions.Scripts, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site scripts remove <site> <id>"));
            var id = c.Need(1, "site scripts remove <site> <id>");
            if (!c.Confirmed($"remove the script \"{id}\"")) return 1;
            var scripts = await Current(c, Str(site["id"]));
            if (!scripts.OfType<JsonObject>().Any(s => Str(s["id"]) == id)) throw new SiteException($"no script \"{id}\"", 404, null, "not_found");
            await Save(c, Str(site["id"]), scripts.Where(s => Str(s?["id"]) != id).Select(s => s?.DeepClone()));
            c.Out.Success($"Script \"{id}\" removed.");
            return 0;
        }, false, SiteParams.Yes);
        return Group("scripts", "Scripts of a site: list, presets, add, set, enable, disable, remove", [list, presets, add, set, Toggle("enable"), Toggle("disable"), remove], list, "site scripts list shop");
    }
}

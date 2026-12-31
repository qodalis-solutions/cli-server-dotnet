using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary><c>site actions ...</c> and <c>site automations ...</c>: the buttons of a site that start a flow and everything the site does (port of the Node <c>commands/actions.ts</c>; the automations group is this server's addition: every operation of the API has a command).</summary>
internal sealed partial class SiteCommandBuilder
{
    private static readonly string[] ActionKeys = ["name", "flow", "confirm", "failure", "message", "page", "enabled", "per-visitor", "per-site", "recipe", "form"];

    /// <summary>The <c>key=value</c> words as a dictionary; a key not in <paramref name="allowed"/> (and not <c>param-…</c>) is refused.</summary>
    private static Dictionary<string, string> PairsOf(SiteCtx c, string[]? allowed = null)
    {
        var output = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in c.Pairs)
        {
            if (!(allowed ?? ActionKeys).Contains(key) && !key.StartsWith("param-", StringComparison.Ordinal)) throw new SiteException($"unknown setting \"{key}\"", 400, key, "usage");
            output[key] = value;
        }
        return output;
    }

    private static JsonObject ParamsOf(Dictionary<string, string> pairs)
    {
        var o = new JsonObject();
        foreach (var (k, v) in pairs.Where(p => p.Key.StartsWith("param-", StringComparison.Ordinal))) o[k[6..]] = v;
        return o;
    }

    /// <summary>An action by its id or its exact name (ids are random, the name is what a person remembers).</summary>
    private async Task<string> ActionIdAsync(SiteCtx c, string siteId, string reference)
    {
        var all = Objects((await S.ListActionsAsync(siteId, new Dictionary<string, string?> { ["size"] = "100" }, c.Caller))["items"]).ToList();
        var found = all.FirstOrDefault(a => Str(a["id"]) == reference) ?? all.FirstOrDefault(a => Str(a["name"]) == reference);
        return found != null ? Str(found["id"]) : throw new SiteException($"the site has no action \"{reference}\"", 404, null, "not_found");
    }

    public ICliCommandProcessor ActionsGroup()
    {
        var list = Cmd("list", "Lists the actions of a site: the flow each starts, its state and how often it was pressed", "site actions list <site> [--page n --size n] [--json]", "site actions list shop", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site actions list <site>"));
            var (_, query) = c.Paging();
            var result = await S.ListActionsAsync(Str(site["id"]), query, c.Caller);
            return c.List(result, "No actions.", [Col.Code("Id"), Col.Text("Name"), Col.Text("Flow"), Col.Text("State"), Col.Text("On"), Col.Text("Last 7 days"), Col.Text("Last pressed")],
                a => [Str(a["id"]), Str(a["name"]), Str(a["flow"]?["name"]), Str(a["flow"]?["state"]), IsTrue(a["enabled"]) ? "yes" : "no", Str(a["stats"]?["last7Days"]), Str(a["stats"]?["lastAt"])]);
        }, false, [SiteParams.JsonOut, .. SiteParams.Paging]);
        var recipes = Cmd("recipes", "Lists the ready-made choices for what a button does (and what each needs)", "site actions recipes [--json]", "site actions recipes", SitePermissions.Read, c =>
        {
            var items = (JsonArray)S.ActionRecipes(c.Caller)["items"]!;
            return Task.FromResult(c.List(new JsonObject { ["items"] = items.DeepClone(), ["total"] = items.Count }, "No recipes.", [Col.Code("Id"), Col.Text("Name"), Col.Text("Asks"), Col.Text("Ready")], r =>
            {
                var unmet = Objects(r["needs"]).FirstOrDefault(n => !IsTrue(n["installed"]) || (n["allowed"] != null && !IsTrue(n["allowed"])));
                return [Str(r["id"]), Str(r["label"]), string.Join(", ", Objects(r["fields"]).Select(f => Str(f["name"]))), unmet == null ? "yes" : Str(unmet["hint"])];
            }));
        }, false, SiteParams.JsonOut);
        var add = Act("add", "Adds an action: from a recipe (recipe=email-me param-to=... page=<site>:/path) or bound to an existing flow (flow=<name>)",
            "site actions add <site> recipe=<recipe> page=<page> [param-<field>=<value>...] [name=...] [confirm=...] [message=...] [failure=...]  |  site actions add <site> flow=<flow> name=...",
            "site actions add shop recipe=notify-me page=shop:/pricing name=\"Request a callback\" message=\"We will call you\"", SitePermissions.Edit, async c =>
            {
                var site = await c.ResolveSite(c.Need(0, "site actions add <site> ..."));
                var v = PairsOf(c);
                if (v.TryGetValue("recipe", out var recipe))
                {
                    var page = await c.ResolvePage(v.GetValueOrDefault("page") ?? throw new SiteException("page=<site>:/path is required for a recipe", 400, "page", "usage"));
                    var body = new JsonObject { ["recipe"] = recipe, ["params"] = ParamsOf(v), ["target"] = new JsonObject { ["kind"] = "button", ["pageId"] = Str(page["id"]), ["blockId"] = "", ["field"] = "" } };
                    if (v.TryGetValue("name", out var n)) body["name"] = n;
                    if (v.TryGetValue("confirm", out var cf)) body["confirm"] = cf;
                    if (v.TryGetValue("failure", out var fl)) body["failure"] = fl;
                    if (v.TryGetValue("message", out var msg)) body["success"] = new JsonObject { ["type"] = "message", ["text"] = msg };
                    var done = await S.ActionFromRecipeAsync(Str(site["id"]), body, c.Caller);
                    c.Out.Success($"Action \"{Str(done["action"]?["name"])}\" ({Str(done["action"]?["id"])}) made with its flow {Str(done["flow"]?["name"])}. Link a button to it with {{ \"type\": \"action\", \"actionId\": \"{Str(done["action"]?["id"])}\" }}.");
                    return;
                }
                if (!v.TryGetValue("flow", out var flow)) throw new SiteException("give recipe=<recipe> or flow=<flow>", 400, null, "usage");
                if (!v.TryGetValue("name", out var name)) throw new SiteException("name=<text> is required", 400, "name", "usage");
                var made = new JsonObject { ["name"] = name, ["flowId"] = flow, ["enabled"] = true };
                if (v.TryGetValue("confirm", out var confirm)) made["confirm"] = confirm;
                if (v.TryGetValue("failure", out var failure)) made["failure"] = failure;
                if (v.TryGetValue("message", out var message)) made["success"] = new JsonObject { ["message"] = message };
                var saved = await S.CreateActionAsync(Str(site["id"]), made, c.Caller);
                c.Out.Success($"Action \"{name}\" ({Str(saved["id"])}) added.");
            });
        var set = Act("set", "Changes an action (name, flow, confirm, message, failure, page, per-visitor, per-site) or the values of its recipe (param-<field>=...)", "site actions set <site> <id> key=value...", "site actions set shop callback per-visitor=3 message=\"Thanks\"", SitePermissions.Edit, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site actions set <site> <id> ..."));
            var id = await ActionIdAsync(c, Str(site["id"]), c.Need(1, "site actions set <site> <id> ..."));
            var v = PairsOf(c);
            var recipe = ParamsOf(v);
            if (recipe.Count > 0) await S.EditActionRecipeAsync(Str(site["id"]), id, new JsonObject { ["params"] = recipe }, c.Caller);
            if (v.Keys.Any(k => !k.StartsWith("param-", StringComparison.Ordinal)))
            {
                var next = (JsonObject)(await S.GetActionAsync(Str(site["id"]), id, c.Caller)).DeepClone();
                next.Remove("flow");
                next.Remove("stats");
                if (v.TryGetValue("name", out var name)) next["name"] = name;
                if (v.TryGetValue("flow", out var flow)) next["flowId"] = flow;
                if (v.TryGetValue("confirm", out var confirm)) { if (confirm == "") next.Remove("confirm"); else next["confirm"] = confirm; }
                if (v.TryGetValue("failure", out var failure)) { if (failure == "") next.Remove("failure"); else next["failure"] = failure; }
                if (v.TryGetValue("message", out var message)) { if (message == "") next.Remove("success"); else next["success"] = new JsonObject { ["message"] = message }; }
                if (v.TryGetValue("page", out var page)) next["success"] = new JsonObject { ["pageId"] = Str((await c.ResolvePage(page))["id"]) };
                if (v.ContainsKey("per-visitor") || v.ContainsKey("per-site"))
                {
                    var limit = next["limit"] as JsonObject ?? new JsonObject();
                    if (v.TryGetValue("per-visitor", out var pv)) limit["perVisitor"] = int.TryParse(pv, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pvn) ? pvn : throw new SiteException("per-visitor must be a whole number", 400);
                    if (v.TryGetValue("per-site", out var ps)) limit["perSite"] = int.TryParse(ps, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var psn) ? psn : throw new SiteException("per-site must be a whole number", 400);
                    next["limit"] = limit;
                }
                if (v.TryGetValue("enabled", out var enabled)) next["enabled"] = enabled == "true";
                await S.PutActionAsync(Str(site["id"]), id, next, c.Caller);
            }
            c.Out.Success($"Action \"{id}\" changed.");
        });
        ICliCommandProcessor Toggle(string name) => Act(name, name == "enable" ? "Turns an action on (its buttons work and are written enabled)" : "Turns an action off (its buttons are written disabled; a press answers 404)", $"site actions {name} <site> <id>", $"site actions {name} shop callback", SitePermissions.Edit, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, $"site actions {name} <site> <id>"));
            var id = await ActionIdAsync(c, Str(site["id"]), c.Need(1, $"site actions {name} <site> <id>"));
            await S.SetActionEnabledAsync(Str(site["id"]), id, new JsonObject { ["enabled"] = name == "enable" }, c.Caller);
            c.Out.Success($"Action \"{id}\" is {(name == "enable" ? "on" : "off")}.");
        });
        var remove = Cmd("remove", "Removes an action no button uses; the flows that start from it go with it (a recipe's) or are switched off", "site actions remove <site> <id> --yes", "site actions remove shop callback --yes", SitePermissions.Edit, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site actions remove <site> <id>"));
            var id = await ActionIdAsync(c, Str(site["id"]), c.Need(1, "site actions remove <site> <id>"));
            if (!c.Confirmed($"remove the action \"{id}\"")) return 1;
            await S.RemoveActionAsync(Str(site["id"]), id, c.Caller);
            c.Out.Success($"Action \"{id}\" removed.");
            return 0;
        }, false, SiteParams.Yes);
        var stats = Cmd("stats", "Shows how often an action was pressed and the last refusal", "site actions stats <site> <id> [--json]", "site actions stats shop callback", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site actions stats <site> <id>"));
            var a = await S.GetActionAsync(Str(site["id"]), await ActionIdAsync(c, Str(site["id"]), c.Need(1, "site actions stats <site> <id>")), c.Caller);
            if (c.WantsJson) { c.PrintJson(a["stats"]); return 0; }
            var s = At(a, "stats");
            c.Out.Text($"Pressed {Str(s["total"])} time(s), {Str(s["last7Days"])} in the last 7 days{(s["lastAt"] != null ? $", last at {Str(s["lastAt"])}" : "")}.");
            if (s["lastRefused"] is JsonObject last) c.Out.Text($"Last refusal: {Str(last["reason"])} at {Str(last["at"])}.");
            return 0;
        }, false, SiteParams.JsonOut);
        var test = Act("test", "Runs the action's flow once as a test (not counted, the overlap limit not applied; it really does what the flow does)", "site actions test <site> <id>", "site actions test shop callback", SitePermissions.Edit, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site actions test <site> <id>"));
            var done = await S.TestActionAsync(Str(site["id"]), await ActionIdAsync(c, Str(site["id"]), c.Need(1, "site actions test <site> <id>")), c.Caller);
            c.Out.Success($"Test run {Str(done["runId"])} started.");
        });
        var usage = Cmd("usage", "Lists the buttons (pages and parts) that use an action", "site actions usage <site> <id> [--json]", "site actions usage shop callback", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site actions usage <site> <id>"));
            var result = await S.ActionUsageAsync(Str(site["id"]), await ActionIdAsync(c, Str(site["id"]), c.Need(1, "site actions usage <site> <id>")), c.Caller);
            var items = (JsonArray)result["items"]!;
            return c.List(new JsonObject { ["items"] = items.DeepClone(), ["total"] = items.Count }, "No button uses this action.", [Col.Text("Where"), Col.Code("Block")],
                u => [u["partId"] != null ? $"part {Str(u["partName"])}" : $"page {Str(u["pageTitle"])}", Str(u["blockId"])]);
        }, false, SiteParams.JsonOut);
        return Group("actions", "Buttons that start a flow: list, recipes, add, set, enable, disable, remove, stats, test, usage", [list, recipes, add, set, Toggle("enable"), Toggle("disable"), remove, stats, test, usage], list, "site actions list shop");
    }

    public ICliCommandProcessor AutomationsGroup()
    {
        var list = Cmd("list", "Lists what a site does by itself: buttons, forms, events and schedules with their flows (what a flow was given is shown with flows:read)", "site automations list <site> [kind=action|form|event|schedule] [--page n --size n] [--json]", "site automations list shop", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site automations list <site>"));
            var (_, query) = c.Paging();
            foreach (var (k, v) in c.Pairs) if (k is "kind" or "form" or "action") query[k == "form" ? "formId" : k == "action" ? "actionId" : k] = v; else throw new SiteException($"unknown setting \"{k}\"", 400, k, "usage");
            var result = await S.AutomationsAsync(Str(site["id"]), query, c.Caller);
            return c.List(result, "Nothing yet.", [Col.Code("Id"), Col.Text("Kind"), Col.Text("When"), Col.Text("Then"), Col.Text("On"), Col.Text("Last 7 days")],
                r => [Str(r["id"]), Str(r["kind"]), Str(r["when"]?["label"]), Str(r["then"]?["text"]), IsTrue(r["enabled"]) ? "yes" : "no", Str(r["stats"]?["last7Days"])]);
        }, false, [SiteParams.JsonOut, .. SiteParams.Paging]);
        var set = Act("set", "Changes the values of a recipe-made flow of the site (param-<field>=...)", "site automations set <site> <id> param-<field>=...", "site automations set shop flow:01H... param-message=\"Hello\"", SitePermissions.Edit, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site automations set <site> <id> ..."));
            var id = c.Need(1, "site automations set <site> <id> ...");
            var recipe = ParamsOf(PairsOf(c, []));
            if (recipe.Count == 0) throw SiteCtx.Usage("site automations set <site> <id> param-<field>=...");
            await S.EditAutomationRecipeAsync(Str(site["id"]), id, new JsonObject { ["params"] = recipe }, c.Caller);
            c.Out.Success($"Automation \"{id}\" changed.");
        });
        var remove = Cmd("remove", "Removes a flow a recipe made (flow:<id>), or an action with its flows (action:<id>)", "site automations remove <site> <id> --yes", "site automations remove shop flow:01H... --yes", SitePermissions.Edit, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site automations remove <site> <id>"));
            var id = c.Need(1, "site automations remove <site> <id>");
            if (!c.Confirmed($"remove the automation \"{id}\"")) return 1;
            await S.RemoveAutomationAsync(Str(site["id"]), id, c.Caller);
            c.Out.Success($"Automation \"{id}\" removed.");
            return 0;
        }, false, SiteParams.Yes);
        var test = Act("test", "Runs a flow of the site that a form starts once as a test with sample values (field=value words set some)", "site automations test <site> <form> <flow> [<field>=<value>...]", "site automations test shop contact site-abc email=a@b.co", SitePermissions.Edit, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site automations test <site> <form> <flow>"));
            var form = c.Need(1, "site automations test <site> <form> <flow>");
            var flow = c.Need(2, "site automations test <site> <form> <flow>");
            var values = new JsonObject();
            foreach (var (k, v) in c.Pairs) values[k] = v;
            var done = await S.TestFormFlowAsync(Str(site["id"]), form, flow, new JsonObject { ["values"] = values }, c.Caller);
            c.Out.Success($"Test run {Str(done["runId"])} started.");
        });
        return Group("automations", "What a site does: list, set, remove, test", [list, set, remove, test], list, "site automations list shop");
    }
}

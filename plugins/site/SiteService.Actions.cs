using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Tasks;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// Buttons that start a flow (spec "Buttons that start a flow"): the actions of a site, the recipes that make their flows, what the site does (automations), test runs and the usage of an action.
/// The public press is in <c>SiteService.Press.cs</c>. This server does not render: a change of an action never builds the site (the Console builds and uploads a version).
/// </summary>
public sealed partial class SiteService
{
    private const int DayMs = 86_400_000;
    private const int MaxActionsPerVisitor = 100;
    private const int MaxActionsPerSite = 10_000;
    /// <summary>How long the counters of a press are kept (days).</summary>
    public const int PressKeepDays = 90;

    private IFlowsRecipes? Flows => _options.Flows?.Invoke();

    /// <summary><c>site.flows</c> of the bundle: whether this server can start a flow (without it the engine leaves the buttons out).</summary>
    public bool FlowsAvailable => Flows != null;

    private static FlowsPortCaller PortOf(SiteCaller c) => ReferenceEquals(c, SiteCaller.System) ? FlowsPortCaller.System : new FlowsPortCaller { UserId = c.UserId, UserName = c.Name, Can = c.Can };

    private static JsonObject J(params (string, JsonNode?)[] items)
    {
        var o = new JsonObject();
        foreach (var (k, v) in items) o[k] = v;
        return o;
    }

    private static JsonNode? S(string? s) => s == null ? null : JsonValue.Create(s);

    /// <summary>A refusal of the flows plugin as a site error with its status and code (its own members, <c>issues</c> among them, kept).</summary>
    private static SiteException FlowErr(FlowsPortException ex)
    {
        var extra = new Dictionary<string, JsonNode?>();
        if (ex.Details != null) foreach (var (k, v) in ex.Details) if (k is not ("error" or "message" or "field")) extra[k] = v?.DeepClone();
        return new SiteException(ex.Message, ex.Status, null, ex.Code, extra.Count > 0 ? extra : null);
    }

    private IFlowsRecipes FlowsOrThrow() => Flows ?? throw new SiteException("the flows plugin is not installed", 409, null, "flows_missing");

    private static string Str(JsonNode? n) => SiteValidation.AsString(n) ?? "";

    // ---------------------------------------------------------------- recipes

    private RecipeEnvironment EnvironmentOf(SiteCaller caller)
    {
        var flows = Flows;
        return new RecipeEnvironment(flows != null, t => flows?.StepAvailable(t) == true, caller.Can);
    }

    /// <summary><c>GET /action-recipes</c>.</summary>
    public JsonObject ActionRecipes(SiteCaller caller) => J(("items", SiteActionRecipes.Catalogue(EnvironmentOf(caller))));

    private static JsonObject ProblemsBody(List<RecipeProblem> problems) => null!;

    private static SiteException InvalidParams(string field, string message, IEnumerable<RecipeProblem>? all = null) =>
        new(message, 400, field, "invalid_params", new Dictionary<string, JsonNode?> { ["errors"] = Arr((all ?? [new RecipeProblem(field, message)]).Select(p => (JsonNode?)J(("field", p.Field), ("message", p.Message)))) });

    /// <summary><c>POST /sites/{id}/actions/from-recipe</c>: a flow made from a recipe and, for a button, the action that starts it. Needs <c>site:edit</c>.</summary>
    public async Task<JsonObject> ActionFromRecipeAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var body = Body(bodyNode);
        var recipeId = Str(body["recipe"]);
        var catalogue = SiteActionRecipes.Catalogue(EnvironmentOf(caller));
        var recipe = catalogue.OfType<JsonObject>().FirstOrDefault(r => Str(r["id"]) == recipeId);
        if (recipe == null) throw new SiteException($"there is no recipe \"{recipeId}\"", 400, "recipe", "recipe_unknown");
        var site = await RequireSiteAsync(siteId);
        var target = body["target"] as JsonObject;
        var kind = Str(target?["kind"]);
        if (target == null || kind is not ("button" or "form" or "event"))
            throw new SiteException("target must be { kind: \"button\", pageId, blockId, field }, { kind: \"form\", formId } or { kind: \"event\", event, formId? }", 400, "target", "invalid_target");
        if (!(recipe["for"] as JsonArray ?? []).Any(x => Str(x) == kind)) throw new SiteException($"the recipe \"{recipeId}\" is not for a {kind}", 400, "target", "invalid_target");
        // an event recipe does what its `do` says (notify-me when it says nothing): that effect's needs count too, the plugins it needs being there or not
        var unmet = SiteActionRecipes.UnmetNeeds(recipe);
        if (SiteActionRecipes.IsEventRecipe(recipeId))
        {
            var wanted = Str((body["params"] as JsonObject)?["do"]);
            var effect = catalogue.OfType<JsonObject>().FirstOrDefault(r => Str(r["id"]) == (wanted.Length > 0 ? wanted : "notify-me") && !SiteActionRecipes.IsEventRecipe(Str(r["id"])));
            if (effect != null) foreach (var need in SiteActionRecipes.UnmetNeeds(effect)) if (!unmet.Any(u => Str(u["plugin"]) == Str(need["plugin"]) && Str(u["hint"]) == Str(need["hint"]))) unmet.Add(need);
        }
        if (unmet.Count > 0)
            throw new SiteException($"the recipe \"{recipeId}\" needs: {string.Join(" ", unmet.Select(n => Str(n["hint"])))}", 409, null, "recipe_needs", new Dictionary<string, JsonNode?> { ["needs"] = Arr(unmet.Select(n => (JsonNode?)n.DeepClone())) });
        var (values, problems) = SiteActionRecipes.CheckParams(recipeId, body["params"]);
        if (problems.Count > 0) throw InvalidParams(problems[0].Field, problems[0].Message, problems);
        var flows = FlowsOrThrow();
        values = await ResolveRecipeParamsAsync(recipeId, values, caller);
        var success = ReadSuccess(body["success"]);
        var failure = ReadActionText(body["failure"], "failure", 300);
        var confirm = ReadActionText(body["confirm"], "confirm", 200);
        RecipeTarget recipeTarget;
        FormRecord? form = null;
        if (kind == "button")
        {
            var page = Str(target["pageId"]) is { Length: > 0 } pid && ValidId(pid) ? await Store.GetPageAsync(pid) : null;
            if (page == null || page.SiteId != site.Id) throw new SiteException("the page is not a page of this site", 400, "target", "unknown_page");
            var name = ReadActionText(body["name"], "name", 100) ?? $"Button on {page.Title}";
            recipeTarget = new RecipeTarget("action", site.Id, ActionId: NewActionId(), ActionName: name);
        }
        else if (kind == "event")
        {
            var spec = SiteActionRecipes.EventOf(recipeId)!.Value;
            if (target["event"] != null && Str(target["event"]) != spec.Event) throw new SiteException($"the recipe \"{recipeId}\" is for the event {spec.Event}", 400, "target", "invalid_target");
            if (Str(target["formId"]).Length > 0)
            {
                if (!spec.Forms) throw new SiteException($"the recipe \"{recipeId}\" is not about a form", 400, "target", "invalid_target");
                form = ValidId(Str(target["formId"])) ? await Store.GetFormAsync(Str(target["formId"])) : null;
                if (form == null || form.SiteId != site.Id) throw new SiteException("the form is not a form of this site", 400, "target", "unknown_form");
            }
            recipeTarget = new RecipeTarget("event", site.Id, FormId: form?.Id, FormName: form?.Name, Recipe: recipeId, Event: spec.Event);
        }
        else
        {
            form = ValidId(Str(target["formId"])) ? await Store.GetFormAsync(Str(target["formId"])) : null;
            if (form == null || form.SiteId != site.Id) throw new SiteException("the form is not a form of this site", 400, "target", "unknown_form");
            recipeTarget = new RecipeTarget("form", site.Id, FormId: form.Id, FormName: form.Name);
        }
        var made = SiteActionRecipes.BuildFlow(recipeId, values, recipeTarget);
        var port = PortOf(caller);
        var flow = await MakeFlowAsync(flows, port, made, recipeId, values, recipeTarget);
        try
        {
            await GrantProjectAsync(flow["id"]!.GetValue<string>(), ProjectOf(recipeId, values), caller);
        }
        catch
        {
            await TryRemoveFlowAsync(flows, flow["id"]!.GetValue<string>());
            throw;
        }
        var flowRef = J(("id", flow["id"]!.DeepClone()), ("name", flow["name"]!.DeepClone()));
        if (recipeTarget.Kind != "action") return J(("flow", flowRef));
        try
        {
            var action = J(("id", recipeTarget.ActionId), ("name", recipeTarget.ActionName), ("enabled", true), ("flowId", flow["id"]!.DeepClone()));
            if (confirm != null) action["confirm"] = confirm;
            if (success != null) action["success"] = success;
            if (failure != null) action["failure"] = failure;
            var saved = await SaveActionAsync(site.Id, caller, action, "create");
            return J(("action", saved), ("flow", flowRef), ("link", J(("type", "action"), ("actionId", recipeTarget.ActionId))));
        }
        catch
        {
            await TryRemoveFlowAsync(flows, flow["id"]!.GetValue<string>());
            throw;
        }
    }

    private static async Task TryRemoveFlowAsync(IFlowsRecipes flows, string id)
    {
        try { await flows.RemoveAsync(FlowsPortCaller.System, id, true); }
        catch (FlowsPortException) { /* the flow is gone or cannot be removed: nothing more to take back */ }
    }

    /// <summary>The values of a recipe as they are kept: <c>url</c> one the HTTP step may call now, <c>flow</c> a flow the person may read (kept as its id). Throws <c>invalid_params</c> per field.</summary>
    private async Task<Dictionary<string, string>> ResolveRecipeParamsAsync(string recipeId, Dictionary<string, string> values, SiteCaller caller)
    {
        var output = new Dictionary<string, string>(values);
        var flows = Flows;
        if (output.TryGetValue("url", out var url) && flows != null && flows.CheckHttpTarget(url) is { } why) throw InvalidParams("url", why);
        if (recipeId == "run-flow" && output.TryGetValue("flow", out var flowRef) && flows != null)
        {
            if (!caller.Can("flows:read")) throw InvalidParams("flow", "naming a flow needs flows:read");
            try { output["flow"] = (await flows.GetAsync(PortOf(caller), flowRef))["id"]!.GetValue<string>(); }
            catch (FlowsPortException) { throw InvalidParams("flow", "there is no such flow, or you may not see it"); }
        }
        return output;
    }

    /// <summary>The tasks project a recipe's flow writes to, if it makes tasks.</summary>
    private static string? ProjectOf(string recipeId, IReadOnlyDictionary<string, string> values) =>
        recipeId == "create-task" || (SiteActionRecipes.IsEventRecipe(recipeId) && values.GetValueOrDefault("do") == "create-task") ? values.GetValueOrDefault("project") : null;

    private static JsonObject MemberList(IEnumerable<JsonObject> items, string? removeFlow = null, string? addFlow = null)
    {
        var members = new JsonArray();
        foreach (var m in items.Where(m => removeFlow == null || !(Str(m["kind"]) == "flow" && Str(m["subjectId"]) == removeFlow)))
            members.Add(J(("kind", m["kind"]!.DeepClone()), ("subjectId", m["subjectId"]!.DeepClone()), ("role", m["role"]!.DeepClone())));
        if (addFlow != null) members.Add(J(("kind", "flow"), ("subjectId", addFlow), ("role", "member")));
        return J(("members", members));
    }

    /// <summary>A flow that makes tasks must be a member of the project: the recipe adds it, as the person (so only someone who may manage that project's members can), and says so in <c>recipe_needs</c> when they may not.</summary>
    private async Task GrantProjectAsync(string flowId, string? project, SiteCaller caller)
    {
        var tasks = _options.TasksMembers?.Invoke();
        if (tasks == null || project == null) return;
        try
        {
            var current = ((await tasks.GetMembersAsync(caller.UserId, caller.Name, caller.Can, project))["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            if (current.Any(m => Str(m["kind"]) == "flow" && Str(m["subjectId"]) == flowId)) return;
            await tasks.SetMembersAsync(caller.UserId, caller.Name, caller.Can, project, MemberList(current, addFlow: flowId));
        }
        catch (TasksPortException ex)
        {
            if (ex.Status == 404) throw InvalidParams("project", $"There is no project \"{project}\"", [new RecipeProblem("project", $"There is no project \"{project}\"")]);
            var hint = ex.Status == 403 ? $"Only an admin of the project {project} can let a flow add tasks to it: ask one to make this, or to make you an admin." : $"The flow could not be added to the project {project}: {ex.Message}.";
            var need = J(("plugin", "tasks"), ("installed", true), ("permission", $"admin of the project {project}"), ("allowed", false), ("hint", hint));
            throw new SiteException(hint, 409, null, "recipe_needs", new Dictionary<string, JsonNode?> { ["needs"] = Arr([need]) });
        }
    }

    /// <summary>The recipe moved to another project (or to none): the flow is a member of the new one and no longer of the old one.</summary>
    private async Task MoveProjectAsync(string flowId, string? before, string? after, SiteCaller caller)
    {
        await GrantProjectAsync(flowId, after, caller);
        var tasks = _options.TasksMembers?.Invoke();
        if (tasks == null || before == null || before == after) return;
        try
        {
            var current = ((await tasks.GetMembersAsync(caller.UserId, caller.Name, _ => true, before))["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            if (current.Any(m => Str(m["kind"]) == "flow" && Str(m["subjectId"]) == flowId)) await tasks.SetMembersAsync(caller.UserId, caller.Name, _ => true, before, MemberList(current, removeFlow: flowId));
        }
        catch (TasksPortException)
        {
            // the old project is gone or has no admin left: nothing to take the flow out of
        }
    }

    /// <summary>A flow made by a recipe: created with its marker, published and switched on; taken back when a step fails.</summary>
    private async Task<JsonObject> MakeFlowAsync(IFlowsRecipes flows, FlowsPortCaller port, (JsonObject Definition, string Title) made, string recipeId, Dictionary<string, string> values, RecipeTarget target)
    {
        var tail = target.Kind == "action" ? target.ActionId! : target.Kind == "event" ? target.Recipe + (target.FormId != null ? "-" + target.FormId[^Math.Min(6, target.FormId.Length)..].ToLowerInvariant() : "") : target.FormId![^Math.Min(8, target.FormId.Length)..].ToLowerInvariant();
        var baseName = System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace($"site-{tail}".ToLowerInvariant(), "[^a-z0-9-]", "-"), "^[^a-z]+", "s");
        baseName = baseName.Length > 52 ? baseName[..52] : baseName;
        JsonObject? flow = null;
        for (var i = 0; i < 20 && flow == null; i++)
        {
            var name = i == 0 ? baseName : $"{baseName}-{i + 1}";
            try
            {
                flow = await flows.CreateAsync(port, name, made.Title, $"Made by the site for {SiteActionRecipes.Sentence(recipeId, SiteActionRecipes.ValuesObject(values))}", made.Definition, recipeId, SiteActionRecipes.ValuesObject(values));
            }
            catch (FlowsPortException ex) when (ex.Code == "name_taken") { }
            catch (FlowsPortException ex) { throw FlowErr(ex); }
        }
        if (flow == null) throw new SiteException("a name for the flow could not be found", 409, null, "flow_name_taken");
        var id = flow["id"]!.GetValue<string>();
        try
        {
            await flows.PublishAsync(port, id);
            await flows.SetEnabledAsync(port, id, true);
        }
        catch (FlowsPortException ex)
        {
            await TryRemoveFlowAsync(flows, id);
            throw FlowErr(ex);
        }
        return flow;
    }

    // ---------------------------------------------------------------- the actions

    /// <summary>An action id nobody had and nobody will have: random, never taken from the name (a deleted action's id is never given again). The name is only the label.</summary>
    private static string NewActionId() => "act-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    private static string? ReadActionText(JsonNode? value, string field, int max)
    {
        if (value == null || (SiteValidation.AsString(value) == "")) return null;
        var s = SiteValidation.AsString(value);
        if (s == null || s.Length > max) throw new SiteException($"{field} must be text of at most {max} characters", 400, field);
        return s;
    }

    private static JsonObject? ReadSuccess(JsonNode? value)
    {
        if (value == null) return null;
        var fail = new SiteException("success must be { type: \"message\", text } or { type: \"page\", pageId }", 400, "success", "invalid_success");
        if (value is not JsonObject o) throw fail;
        var type = SiteValidation.AsString(o["type"]);
        if (type == "message" && SiteValidation.AsString(o["text"]) is { } text) return J(("message", text));
        if (type == "page" && SiteValidation.AsString(o["pageId"]) is { } page) return J(("pageId", page));
        if (SiteValidation.AsString(o["message"]) is { } message) return J(("message", message));
        if (SiteValidation.AsString(o["pageId"]) is { } pageId) return J(("pageId", pageId));
        throw fail;
    }

    /// <summary>A flow as the site reads it, as the system: its recipe marker counts only while the draft is what was published (a draft changed since is not what the recipe made).</summary>
    private async Task<JsonObject?> FlowOfAsync(IFlowsRecipes flows, string id)
    {
        try
        {
            var f = await flows.GetAsync(FlowsPortCaller.System, id);
            if (SiteValidation.AsBool(f["hasDraftChanges"]) == true) f.Remove("recipe");
            return f;
        }
        catch (FlowsPortException) { return null; }
    }

    /// <summary>The recipe values are read only by someone who may read flows (an address, a project key, a flow name may be private): the others see which recipe, not what it was given.</summary>
    private static JsonObject? RecipeView(JsonObject? flow, bool canRead) =>
        flow?["recipe"] is JsonObject r ? (canRead ? J(("id", r["recipe"]!.DeepClone()), ("params", r["params"]?.DeepClone())) : J(("id", r["recipe"]!.DeepClone()), ("params", new JsonObject()), ("masked", true))) : null;

    /// <summary>What a flow is called to someone who may not read flows: a sentence without any value (the title of a recipe flow holds the addresses it was given).</summary>
    private static string? MaskedTitle(JsonObject? flow) => flow?["recipe"] is JsonObject r ? SiteActionRecipes.Sentence(Str(r["recipe"]), (JsonObject)(r["params"] ?? new JsonObject()), true) : Str(flow?["title"]);

    private async Task<JsonObject> FlowStateAsync(IFlowsRecipes? flows, string? flowId, bool canRead)
    {
        if (string.IsNullOrEmpty(flowId)) return J(("id", null), ("name", null), ("title", null), ("state", "unbound"), ("recipe", null));
        if (flows == null) return J(("id", flowId), ("name", null), ("title", null), ("state", "no_flows"), ("recipe", null));
        var f = await FlowOfAsync(flows, flowId);
        if (f == null) return J(("id", flowId), ("name", null), ("title", null), ("state", "missing"), ("recipe", null));
        var published = f["publishedVersion"] != null;
        var state = !published ? "unpublished" : SiteValidation.AsBool(f["enabled"]) == true ? "on" : "off";
        return J(("id", f["id"]!.DeepClone()), ("name", f["name"]!.DeepClone()), ("title", canRead ? f["title"]!.DeepClone() : MaskedTitle(f)), ("state", state), ("recipe", RecipeView(f, canRead)));
    }

    private static JsonObject StatsJson(ActionStats s) => J(("total", s.Total), ("last7Days", s.Last7Days), ("lastAt", S(s.LastAt)), ("refused", s.Refused), ("lastRefused", s.LastRefused == null ? null : J(("at", s.LastRefused.At), ("reason", s.LastRefused.Reason))));

    private string WeekAgo() => SiteIds.Iso(Now.AddMilliseconds(-7.0 * DayMs));

    private async Task<JsonObject> ActionViewAsync(SiteRecord site, JsonObject a, IFlowsRecipes? flows, bool canRead)
    {
        var view = (JsonObject)a.DeepClone();
        view["flowId"] ??= null;
        view["flow"] = await FlowStateAsync(flows, Str(a["flowId"]) is { Length: > 0 } f ? f : null, canRead);
        view["stats"] = StatsJson(await ActionStatsAsync(site.Id, Str(a["id"])));
        return view;
    }

    private static JsonObject? FindAction(SiteRecord site, string actionId) => site.Actions.OfType<JsonObject>().FirstOrDefault(a => Str(a["id"]) == actionId);

    /// <summary><c>GET /sites/{id}/actions</c>: paged, with the state of each flow and the counters. Needs <c>site:read</c>.</summary>
    public async Task<JsonObject> ListActionsAsync(string siteId, IReadOnlyDictionary<string, string?>? query, SiteCaller caller)
    {
        Require(caller, SitePermissions.Read);
        var site = await RequireSiteAsync(siteId);
        var (_, size, skip) = SiteValidation.PageParams(query);
        var flows = Flows;
        var items = new JsonArray();
        foreach (var a in site.Actions.OfType<JsonObject>().Skip(skip).Take(size)) items.Add(await ActionViewAsync(site, a, flows, caller.Can("flows:read")));
        return J(("items", items), ("total", site.Actions.Count));
    }

    public async Task<JsonObject> GetActionAsync(string siteId, string actionId, SiteCaller caller)
    {
        Require(caller, SitePermissions.Read);
        var site = await RequireSiteAsync(siteId);
        var found = FindAction(site, actionId) ?? throw new SiteException("action not found", 404);
        return await ActionViewAsync(site, found, Flows, caller.Can("flows:read"));
    }

    /// <summary><c>POST /sites/{id}/actions</c>: makes an action (not from a recipe) with a new id; <c>name</c> and optionally <c>flowId</c> and the other fields. Needs <c>site:edit</c> (and <c>flows:read</c> for the flow).</summary>
    public async Task<JsonObject> CreateActionAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var body = Body(bodyNode);
        await RequireSiteAsync(siteId);
        var action = new JsonObject();
        foreach (var (k, v) in body) if (k is not ("id" or "flow" or "stats")) action[k] = v?.DeepClone();
        action["id"] = NewActionId();
        action["enabled"] = body["enabled"] == null ? true : body["enabled"]!.DeepClone();
        action["flowId"] = body["flowId"]?.DeepClone();
        var saved = await SaveActionAsync(siteId, caller, action, "create");
        return await ActionViewAsync(await RequireSiteAsync(siteId), saved, Flows, caller.Can("flows:read"));
    }

    /// <summary><c>PUT /sites/{id}/actions/{actionId}</c>: replaces an action that exists (404 for another id: ids are never chosen). Needs <c>site:edit</c>, and <c>flows:read</c> for the flow it names.</summary>
    public async Task<JsonObject> PutActionAsync(string siteId, string actionId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var body = Body(bodyNode);
        if (body["id"] != null && Str(body["id"]) != actionId) throw new SiteException("id must be the one in the address", 400, "id", "invalid_action_id");
        var site = await RequireSiteAsync(siteId);
        var existing = FindAction(site, actionId) ?? throw new SiteException("action not found (make one with POST /sites/{id}/actions: its id is given by the server)", 404, null, "not_found");
        var action = new JsonObject();
        foreach (var (k, v) in body) if (k is not ("flow" or "stats")) action[k] = v?.DeepClone();
        action["id"] = actionId;
        action["enabled"] = body["enabled"] == null ? existing["enabled"]?.DeepClone() : body["enabled"]!.DeepClone();
        action["flowId"] = !body.ContainsKey("flowId") ? existing["flowId"]?.DeepClone() : body["flowId"]?.DeepClone();
        var saved = await SaveActionAsync(siteId, caller, action, "change");
        return await ActionViewAsync(await RequireSiteAsync(siteId), saved, Flows, caller.Can("flows:read"));
    }

    /// <summary>Checks and saves one action in the site's list.</summary>
    private async Task<JsonObject> SaveActionAsync(string siteId, SiteCaller caller, JsonObject wanted, string how)
    {
        var action = wanted;
        await LockSiteAsync(siteId, async () =>
        {
            var site = await RequireSiteAsync(siteId);
            var pageIds = (await Store.ListPagesAsync(siteId)).Select(p => p.Id).ToList();
            var errors = SiteActionRules.Validate(new JsonArray((JsonNode)action.DeepClone()), pageIds);
            if (errors.Count > 0) throw new SiteException(errors[0].Message, 400, errors[0].Path, "invalid_action", new Dictionary<string, JsonNode?> { ["errors"] = SiteTheme.ErrorsJson(errors) });
            var list = site.Actions.OfType<JsonObject>().ToList();
            var present = list.Any(a => Str(a["id"]) == Str(action["id"]));
            var limit = action["limit"] as JsonObject;
            if ((SiteValidation.AsNumber(limit?["perVisitor"]) ?? 0) > MaxActionsPerVisitor || (SiteValidation.AsNumber(limit?["perSite"]) ?? 0) > MaxActionsPerSite)
                throw new SiteException($"the limits of an action are at most {MaxActionsPerVisitor} per visitor and {MaxActionsPerSite} per site an hour", 400, "limit", "invalid_action");
            if (!present && list.Count >= SiteActionRules.MaxActions) throw new SiteException($"a site has at most {SiteActionRules.MaxActions} actions", 400, "actions", "too_many_actions");
            // a flow may be named by its name: the action keeps its id
            if (how != "enabled" && Str(action["flowId"]) is { Length: > 0 } flowRef) action["flowId"] = await CheckActionFlowAsync(flowRef, caller);
            var next = present ? list.Select(a => Str(a["id"]) == Str(action["id"]) ? action : a).ToList() : [.. list, action];
            try
            {
                await Store.SaveSiteAsync(site with { Actions = new JsonArray(next.Select(a => (JsonNode?)a.DeepClone()).ToArray()), Revision = site.Revision + 1, UpdatedAt = Iso() }, false, site.Revision);
            }
            catch (SiteRevisionConflictException)
            {
                throw new SiteException("the site was changed by someone else", 409, "revision", "conflict");
            }
            await AuditAsync("site.action." + how, caller, $"site:{siteId}", $"Action \"{Str(action["name"])}\" {(how == "create" ? "made" : how == "enabled" ? (SiteValidation.AsBool(action["enabled"]) == true ? "turned on" : "turned off") : "changed")}",
                new() { ["siteId"] = siteId, ["actionId"] = Str(action["id"]), ["flowId"] = Str(action["flowId"]) is { Length: > 0 } f ? f : null, ["enabled"] = SiteValidation.AsBool(action["enabled"]) });
            return site;
        });
        return action;
    }

    /// <summary>The flow an action names must exist and be readable by the caller; it is kept as its id.</summary>
    private async Task<string> CheckActionFlowAsync(string flowRef, SiteCaller caller)
    {
        var flows = FlowsOrThrow();
        if (!caller.Can("flows:read")) throw new SiteException("naming a flow needs flows:read", 403, "flowId", "forbidden");
        try { return (await flows.GetAsync(PortOf(caller), flowRef))["id"]!.GetValue<string>(); }
        catch (FlowsPortException) { throw new SiteException("there is no such flow, or you may not see it", 400, "flowId", "unknown_flow"); }
    }

    public async Task<JsonObject> SetActionEnabledAsync(string siteId, string actionId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var body = Body(bodyNode);
        if (SiteValidation.AsBool(body["enabled"]) is not { } enabled) throw new SiteException("enabled must be true or false", 400, "enabled");
        var site = await RequireSiteAsync(siteId);
        var found = FindAction(site, actionId) ?? throw new SiteException("action not found", 404);
        if (SiteValidation.AsBool(found["enabled"]) == enabled) return await ActionViewAsync(site, found, Flows, caller.Can("flows:read"));
        var next = (JsonObject)found.DeepClone();
        next["enabled"] = enabled;
        var saved = await SaveActionAsync(siteId, caller, next, "enabled");
        return await ActionViewAsync(await RequireSiteAsync(siteId), saved, Flows, caller.Can("flows:read"));
    }

    /// <summary>The blocks of a document, depth first.</summary>
    private static IEnumerable<JsonObject> BlocksOf(JsonNode? blocks)
    {
        if (blocks is not JsonArray list) yield break;
        foreach (var b in list.OfType<JsonObject>())
        {
            yield return b;
            foreach (var child in BlocksOf(b["children"])) yield return child;
        }
    }

    private async Task<List<JsonObject>> ActionUsedByAsync(SiteRecord site, string actionId)
    {
        var needle = $"\"actionId\":{System.Text.Json.JsonSerializer.Serialize(actionId)}";
        var output = new List<JsonObject>();
        foreach (var p in await Store.ListPagesAsync(site.Id))
            foreach (var b in BlocksOf(p.Document["blocks"]))
                if ((b["settings"]?.ToJsonString() ?? "{}").Contains(needle, StringComparison.Ordinal)) output.Add(J(("pageId", p.Id), ("pageTitle", p.Title), ("blockId", b["id"]?.DeepClone())));
        foreach (var part in await Store.ListPartsAsync(site.Id))
            foreach (var b in BlocksOf(part.Document["blocks"]))
                if ((b["settings"]?.ToJsonString() ?? "{}").Contains(needle, StringComparison.Ordinal)) output.Add(J(("pageId", null), ("pageTitle", null), ("partId", part.Id), ("partName", part.Name), ("blockId", b["id"]?.DeepClone())));
        return output;
    }

    /// <summary><c>GET /sites/{id}/actions/{id}/usage</c>: the buttons that use the action, in pages and in parts.</summary>
    public async Task<JsonObject> ActionUsageAsync(string siteId, string actionId, SiteCaller caller)
    {
        Require(caller, SitePermissions.Read);
        var site = await RequireSiteAsync(siteId);
        if (FindAction(site, actionId) == null) throw new SiteException("action not found", 404);
        return J(("items", Arr((await ActionUsedByAsync(site, actionId)).Select(u => (JsonNode?)u))));
    }

    /// <summary>The flows of this site listed by the flows plugin, as rows (every page).</summary>
    private static async Task<List<JsonObject>> ScopedFlowsAsync(IFlowsRecipes flows, string siteId)
    {
        var all = new List<JsonObject>();
        for (var page = 1; ; page++)
        {
            var part = await flows.ListScopeRowsAsync("site", siteId, page, 100);
            var items = (part["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            all.AddRange(items);
            if (page * 100 >= (SiteValidation.AsNumber(part["total"]) ?? 0) || items.Count == 0) break;
        }
        return all;
    }

    private static bool FilterNames(string? filter, string actionId) => filter != null && (filter.Contains($"'{actionId}'", StringComparison.Ordinal) || filter.Contains($"\"{actionId}\"", StringComparison.Ordinal));

    /// <summary>
    /// <c>DELETE /sites/{id}/actions/{id}</c>: refused while a button uses it (409 <c>in_use</c>). The flows that start from the action go with it: one a recipe made is removed, any other one is switched off (an action that
    /// is gone starts nothing, and no enabled flow is left pointing at it). Everything that must be refused is refused first, and the flows are switched off before the action is removed: when the flows plugin
    /// fails, what was switched off is switched on again and the action stays (all or nothing).
    /// </summary>
    public async Task RemoveActionAsync(string siteId, string actionId, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var flows = Flows;
        var first = await RequireSiteAsync(siteId);
        var found = FindAction(first, actionId) ?? throw new SiteException("action not found", 404);
        var used = await ActionUsedByAsync(first, actionId);
        if (used.Count > 0) throw new SiteException($"{used.Count} button(s) still use this action", 409, null, "in_use", new Dictionary<string, JsonNode?> { ["usedBy"] = Arr(used.Select(u => (JsonNode?)u)) });
        var listening = new List<(string Id, string Name, bool Recipe, bool Enabled)>();
        if (flows != null)
        {
            // the flows of this site, and the enabled flows of any scope that start on a press: none stays on pointing at an action that is gone
            var rows = (await ScopedFlowsAsync(flows, siteId)).Concat((await flows.ListEnabledOnEventAsync(SiteConstants.ActionPressedEvent))["items"]!.AsArray().OfType<JsonObject>());
            foreach (var row in rows)
            {
                if (Str(row["trigger"]?["event"]) != SiteConstants.ActionPressedEvent || !FilterNames(Str(row["trigger"]?["filter"]), actionId) || listening.Any(l => l.Id == Str(row["id"]))) continue;
                var ours = row["scope"] is JsonObject sc && Str(sc["plugin"]) == "site" && Str(sc["id"]) == siteId;
                listening.Add((Str(row["id"]), Str(row["name"]), ours && row["recipe"] != null && SiteValidation.AsBool(row["hasDraftChanges"]) != true, SiteValidation.AsBool(row["enabled"]) == true));
            }
            if (Str(found["flowId"]) is { Length: > 0 } own && listening.All(l => l.Id != own) && await FlowOfAsync(flows, own) is { } ownFlow && ownFlow["recipe"] != null
                && await ScopeOfAsync(flows, own) is { } scope && scope == siteId)
                listening.Add((own, Str(ownFlow["name"]), true, SiteValidation.AsBool(ownFlow["enabled"]) == true));
            if (listening.Any(l => l.Recipe) && !caller.Can("flows:edit")) throw new SiteException("removing this action removes its flow, which needs flows:edit", 403, null, "forbidden");
            if (listening.Any(l => !l.Recipe && l.Enabled) && !caller.Can("flows:publish")) throw new SiteException("this action starts flows that must be switched off, which needs flows:publish", 403, null, "forbidden");
            if (listening.Any(l => l.Recipe && l.Enabled) && !caller.Can("flows:publish")) throw new SiteException("removing this action switches off its flow, which needs flows:publish", 403, null, "forbidden");
        }
        // 1. every flow that listens to the action is switched off (reversible); when one cannot be, the ones done are switched on again and nothing else changes
        var port = PortOf(caller);
        var switchedOff = new List<string>();
        if (flows != null)
        {
            try
            {
                foreach (var l in listening.Where(l => l.Enabled))
                {
                    await flows.SetEnabledAsync(port, l.Id, false);
                    switchedOff.Add(l.Id);
                }
            }
            catch (FlowsPortException ex)
            {
                await SwitchBackAsync(flows, port, switchedOff);
                throw FlowErr(ex);
            }
        }
        // 2. the action is removed
        try
        {
            await LockSiteAsync(siteId, async () =>
            {
                var site = await RequireSiteAsync(siteId);
                try
                {
                    await Store.SaveSiteAsync(site with { Actions = new JsonArray(site.Actions.OfType<JsonObject>().Where(a => Str(a["id"]) != actionId).Select(a => (JsonNode?)a.DeepClone()).ToArray()), Revision = site.Revision + 1, UpdatedAt = Iso() }, false, site.Revision);
                }
                catch (SiteRevisionConflictException)
                {
                    throw new SiteException("the site was changed by someone else", 409, "revision", "conflict");
                }
                await AuditAsync("site.action.remove", caller, $"site:{siteId}", $"Action \"{Str(found["name"])}\" removed", new() { ["siteId"] = siteId, ["actionId"] = actionId, ["flows"] = Arr(listening.Select(l => l.Name)) });
                return site;
            });
        }
        catch
        {
            if (flows != null) await SwitchBackAsync(flows, port, switchedOff);
            throw;
        }
        // counters: cleaning up only, a failure is logged
        try { await Store.DeletePressesAsync(siteId, actionId); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger?.LogWarning("site: removing the counters of the action {Action} failed: {Message}", actionId, ex.Message); }
        // 3. the flows a recipe made go (they are off already: a failure here leaves a switched-off flow, never an enabled one)
        if (flows != null)
            foreach (var l in listening.Where(l => l.Recipe))
            {
                try { await flows.RemoveAsync(port, l.Id, true); }
                catch (FlowsPortException ex) { _logger?.LogWarning("site: the flow {Flow} of the removed action {Action} could not be removed: {Message}", l.Name, actionId, ex.Message); }
            }
    }

    private async Task SwitchBackAsync(IFlowsRecipes flows, FlowsPortCaller port, IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            try { await flows.SetEnabledAsync(port, id, true); }
            catch (FlowsPortException ex) { _logger?.LogWarning("site: the flow {Flow} could not be switched on again: {Message}", id, ex.Message); }
        }
    }

    /// <summary>The site a flow is scoped to (its own scope), as the plugin id <c>site</c>'s id; null when it is scoped to something else.</summary>
    private async Task<string?> ScopeOfAsync(IFlowsRecipes flows, string flowId)
    {
        var f = await FlowOfAsync(flows, flowId);
        return f?["scope"] is JsonObject s && Str(s["plugin"]) == "site" ? Str(s["id"]) : null;
    }

    // ---------------------------------------------------------------- recipes on an action

    private async Task<JsonObject> SaveRecipeFlowAsync(IFlowsRecipes flows, SiteCaller caller, string flowId, (JsonObject Definition, string Title) made, string recipeId, Dictionary<string, string> values)
    {
        var port = PortOf(caller);
        try
        {
            var full = await flows.GetAsync(port, flowId);
            await flows.SaveDraftAsync(port, flowId, made.Title, made.Definition, (int)(SiteValidation.AsNumber(full["draftRevision"]) ?? 1), recipeId, SiteActionRecipes.ValuesObject(values));
            await flows.PublishAsync(port, flowId);
            return full;
        }
        catch (FlowsPortException ex) { throw FlowErr(ex); }
    }

    /// <summary><c>PUT /sites/{id}/actions/{id}/recipe { params }</c>: changes a recipe-made flow through the recipe's form; 409 <c>recipe_detached</c> once it was changed another way. Needs <c>site:edit</c>.</summary>
    public async Task<JsonObject> EditActionRecipeAsync(string siteId, string actionId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var body = Body(bodyNode);
        var flows = FlowsOrThrow();
        var site = await RequireSiteAsync(siteId);
        var action = FindAction(site, actionId) ?? throw new SiteException("action not found", 404);
        var flow = Str(action["flowId"]) is { Length: > 0 } fid ? await FlowOfAsync(flows, fid) : null;
        if (flow?["recipe"] is not JsonObject recipe || await ScopeOfAsync(flows, Str(flow["id"])) != siteId) throw new SiteException("the flow was changed in the flow editor: edit it there", 409, null, "recipe_detached");
        var recipeId = Str(recipe["recipe"]);
        var (values, problems) = SiteActionRecipes.CheckParams(recipeId, body["params"]);
        if (problems.Count > 0) throw InvalidParams(problems[0].Field, problems[0].Message, problems);
        values = await ResolveRecipeParamsAsync(recipeId, values, caller);
        var made = SiteActionRecipes.BuildFlow(recipeId, values, new RecipeTarget("action", siteId, ActionId: actionId, ActionName: Str(action["name"])));
        await SaveRecipeFlowAsync(flows, caller, Str(flow["id"]), made, recipeId, values);
        var before = (recipe["params"] as JsonObject)?.ToDictionary(kv => kv.Key, kv => Str(kv.Value)) ?? [];
        await MoveProjectAsync(Str(flow["id"]), ProjectOf(recipeId, before), ProjectOf(recipeId, values), caller);
        await AuditAsync("site.action.recipe", caller, $"site:{siteId}", $"Recipe of action \"{Str(action["name"])}\" changed", new() { ["siteId"] = siteId, ["actionId"] = actionId, ["flowId"] = Str(flow["id"]) });
        return await ActionViewAsync(site, action, flows, caller.Can("flows:read"));
    }

    /// <summary><c>PUT /sites/{id}/automations/{flow:&lt;id&gt;|action:&lt;id&gt;}/recipe { params }</c>: the recipe form of anything a recipe made. The flow must be scoped to this site; 409 <c>recipe_detached</c> once it was changed another way.</summary>
    public async Task<JsonObject> EditAutomationRecipeAsync(string siteId, string automationId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var (kind, reference) = SplitAutomation(automationId);
        if (kind == "action") return await EditActionRecipeAsync(siteId, reference, bodyNode, caller);
        if (kind != "flow") throw new SiteException("automation not found", 404);
        var body = Body(bodyNode);
        var flows = FlowsOrThrow();
        await RequireSiteAsync(siteId);
        var flow = await FlowOfAsync(flows, reference);
        if (flow == null || await ScopeOfAsync(flows, Str(flow["id"])) != siteId) throw new SiteException("automation not found", 404);
        if (flow["recipe"] is not JsonObject recipe) throw new SiteException("the flow was changed in the flow editor: edit it there", 409, null, "recipe_detached");
        var recipeId = Str(recipe["recipe"]);
        var (values, problems) = SiteActionRecipes.CheckParams(recipeId, body["params"]);
        if (problems.Count > 0) throw InvalidParams(problems[0].Field, problems[0].Message, problems);
        values = await ResolveRecipeParamsAsync(recipeId, values, caller);
        var evt = Str(flow["trigger"]?["event"]);
        var filter = Str(flow["trigger"]?["filter"]);
        var form = (await Store.ListFormsAsync(siteId)).FirstOrDefault(f => filter.Contains($"'{f.Id}'", StringComparison.Ordinal));
        RecipeTarget target = SiteActionRecipes.IsEventRecipe(recipeId)
            ? new RecipeTarget("event", siteId, FormId: form?.Id, FormName: form?.Name, Recipe: recipeId, Event: evt)
            : form != null ? new RecipeTarget("form", siteId, FormId: form.Id, FormName: form.Name) : throw new SiteException("this flow is not one a recipe can edit here", 409, null, "recipe_detached");
        var made = SiteActionRecipes.BuildFlow(recipeId, values, target);
        await SaveRecipeFlowAsync(flows, caller, Str(flow["id"]), made, recipeId, values);
        var before = (recipe["params"] as JsonObject)?.ToDictionary(kv => kv.Key, kv => Str(kv.Value)) ?? [];
        await MoveProjectAsync(Str(flow["id"]), ProjectOf(recipeId, before), ProjectOf(recipeId, values), caller);
        await AuditAsync("site.automation.recipe", caller, $"site:{siteId}", $"Recipe of flow \"{Str(flow["name"])}\" changed", new() { ["siteId"] = siteId, ["flowId"] = Str(flow["id"]) });
        return J(("flow", J(("id", flow["id"]!.DeepClone()), ("name", flow["name"]!.DeepClone()))), ("recipe", J(("id", recipeId), ("params", SiteActionRecipes.ValuesObject(values)))));
    }

    private static (string Kind, string Reference) SplitAutomation(string id)
    {
        var colon = id.IndexOf(':');
        return colon > 0 ? (id[..colon], id[(colon + 1)..]) : ("", id);
    }

    // ---------------------------------------------------------------- test runs

    private async Task<JsonObject> StartTestAsync(IFlowsRecipes flows, SiteCaller caller, string flowId, JsonObject payload)
    {
        try { return J(("runId", await flows.StartTestRunAsync(PortOf(caller), flowId, payload)), ("status", "queued")); }
        catch (FlowsPortException ex) { throw FlowErr(ex); }
    }

    /// <summary><c>POST /sites/{id}/actions/{id}/test</c>: a test run of the action's flow (payload <c>test: true</c>, not counted, the overlap limit not applied). A test really does the work. Needs <c>site:edit</c> and <c>flows:run</c>.</summary>
    public async Task<JsonObject> TestActionAsync(string siteId, string actionId, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var flows = FlowsOrThrow();
        var site = await RequireSiteAsync(siteId);
        var action = FindAction(site, actionId) ?? throw new SiteException("action not found", 404);
        if (Str(action["flowId"]) is not { Length: > 0 } flowId) throw new SiteException("the action has no flow yet", 409, null, "unbound");
        var fields = new JsonObject();
        foreach (var f in (action["fields"] as JsonArray ?? []).OfType<JsonObject>()) fields[Str(f["name"])] = Str(f["type"]) == "number" ? JsonValue.Create(0) : JsonValue.Create("test");
        var payload = J(("siteId", siteId), ("siteName", site.Name), ("actionId", actionId), ("actionName", Str(action["name"])), ("pageId", null), ("pagePath", ""), ("input", action["input"]?.DeepClone() ?? new JsonObject()), ("fields", fields),
            ("visitor", J(("addressHash", "test"), ("userAgent", "test"), ("language", "en"))));
        return await StartTestAsync(flows, caller, flowId, payload);
    }

    /// <summary><c>POST /sites/{id}/forms/{formId}/flows/{flowId}/test { values? }</c>: a test run of a flow of this site that a form starts, with sample values.</summary>
    public async Task<JsonObject> TestFormFlowAsync(string siteId, string formId, string flowId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var flows = FlowsOrThrow();
        var site = await RequireSiteAsync(siteId);
        var form = ValidId(formId) ? await Store.GetFormAsync(formId) : null;
        if (form == null || form.SiteId != siteId) throw new SiteException("form not found", 404);
        if (await ScopeOfAsync(flows, flowId) != siteId) throw new SiteException("the flow does not belong to this site", 404, null, "not_found");
        var given = (bodyNode as JsonObject)?["values"] as JsonObject ?? new JsonObject();
        var data = new JsonObject();
        foreach (var f in FieldsOf(form))
        {
            var g = given[f.Name];
            data[f.Name] = g is JsonValue gv && (gv.GetValueKind() is System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False) ? g.DeepClone()
                : f.Type == "checkbox" ? true : f.Type == "email" ? "test@example.com" : f.Type == "number" ? "1" : f.Type == "select" && f.Options.Count > 0 ? f.Options[0] : "test";
        }
        return await StartTestAsync(flows, caller, flowId, J(("siteId", siteId), ("siteName", site.Name), ("formId", formId), ("formName", form.Name), ("submissionId", "test"), ("data", data), ("pagePath", "")));
    }

    // ---------------------------------------------------------------- everything the site does

    /// <summary>
    /// <c>GET /sites/{id}/automations</c>: what the site does, as the rows of the Flows tab. Needs <c>site:read</c>. What a flow was given (an address, a project key, a flow name) and its last error are shown only to
    /// someone who may read flows; the others see the kind of thing it does.
    /// </summary>
    public async Task<JsonObject> AutomationsAsync(string siteId, IReadOnlyDictionary<string, string?>? query, SiteCaller caller)
    {
        Require(caller, SitePermissions.Read);
        var site = await RequireSiteAsync(siteId);
        var flows = Flows;
        var canRead = caller.Can("flows:read");
        var forms = await Store.ListFormsAsync(siteId);
        var (_, size, skip) = SiteValidation.PageParams(query);
        var rows = new List<JsonObject>();
        var week = WeekAgo();
        async Task<JsonObject?> LastRunAsync(JsonObject? flow)
        {
            if (flow?["lastRun"] is not JsonObject last) return null;
            JsonNode? error = null;
            // the text of an error can hold addresses and provider answers: only someone who may read flows sees it
            if (Str(last["status"]) == "failed" && flows != null && canRead) error = await flows.RunErrorAsync(Str(last["id"]));
            return J(("id", last["id"]!.DeepClone()), ("status", last["status"]!.DeepClone()), ("error", error));
        }
        var usedFlows = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in site.Actions.OfType<JsonObject>())
        {
            var flowId = Str(a["flowId"]);
            var flow = flowId.Length > 0 && flows != null ? await FlowOfAsync(flows, flowId) : null;
            if (flowId.Length > 0) usedFlows.Add(flowId);
            var stats = await ActionStatsAsync(siteId, Str(a["id"]));
            var recipe = RecipeView(flow, canRead);
            var used = await ActionUsedByAsync(site, Str(a["id"]));
            var when = J(("kind", "action"), ("label", Str(a["name"])), ("actionId", Str(a["id"])));
            if (used.Count > 0 && used[0]["pageId"] != null) { when["pageId"] = used[0]["pageId"]!.DeepClone(); when["pageTitle"] = used[0]["pageTitle"]?.DeepClone(); }
            rows.Add(J(
                ("id", $"action:{Str(a["id"])}"), ("kind", "action"), ("enabled", SiteValidation.AsBool(a["enabled"]) == true && flow != null && SiteValidation.AsBool(flow["enabled"]) == true),
                ("flow", flow != null ? J(("id", flow["id"]!.DeepClone()), ("name", flow["name"]!.DeepClone()), ("title", canRead ? flow["title"]!.DeepClone() : MaskedTitle(flow))) : J(("id", S(flowId.Length > 0 ? flowId : null)), ("name", null), ("title", null))),
                ("recipe", recipe), ("when", when),
                ("then", J(("text", flow?["recipe"] is JsonObject rc ? SiteActionRecipes.Sentence(Str(rc["recipe"]), (JsonObject)rc["params"]!, !canRead) : SiteActionRecipes.PlainText(Str(flow?["title"]) is { Length: > 0 } t ? t : "a flow that is not there any more")))),
                ("usedBy", Arr(used.Select(u => (JsonNode?)UsedByRow(u)))),
                ("stats", J(("last7Days", stats.Last7Days), ("lastAt", S(stats.LastAt)), ("lastRun", await LastRunAsync(flow)))),
                ("editable", recipe != null ? "recipe" : "flow")));
        }
        if (flows != null)
        {
            foreach (var raw in await ScopedFlowsAsync(flows, siteId))
            {
                var row = (JsonObject)raw.DeepClone();
                if (SiteValidation.AsBool(row["hasDraftChanges"]) == true) row.Remove("recipe");
                if (usedFlows.Contains(Str(row["id"]))) continue;
                var evt = Str(row["trigger"]?["event"]);
                var filter = Str(row["trigger"]?["filter"]);
                var formRow = evt is "site:form-submitted" or "site:submission-status-changed" ? forms.FirstOrDefault(f => filter.Contains($"'{f.Id}'", StringComparison.Ordinal)) : null;
                var kind = formRow != null && evt == "site:form-submitted" ? "form" : Str(row["trigger"]?["type"]).EndsWith("schedule", StringComparison.Ordinal) ? "schedule" : "event";
                var recipe = RecipeView(row, canRead);
                var pressed = evt == SiteConstants.ActionPressedEvent ? site.Actions.OfType<JsonObject>().FirstOrDefault(x => FilterNames(filter, Str(x["id"]))) : null;
                var label = recipe != null && SiteActionRecipes.EventOf(Str(recipe["id"])) is { } er ? er.Label : evt.Length > 0 ? SiteActionRecipes.EventLabel(evt) + (pressed != null ? $": {Str(pressed["name"])}" : "") : "An event";
                var runs = flows != null ? await flows.RunCountSinceAsync(Str(row["id"]), week) : 0;
                var when = kind == "form" ? J(("kind", kind), ("label", $"{formRow!.Name} is submitted"), ("formId", formRow.Id), ("formName", formRow.Name))
                    : kind == "schedule" ? J(("kind", kind), ("label", SiteActionRecipes.HumanSchedule(Str(row["trigger"]?["cron"]))), ("schedule", row["trigger"]?["cron"]?.DeepClone()))
                    : J(("kind", kind), ("label", label), ("event", evt));
                if (kind == "event" && formRow != null) { when["formId"] = formRow.Id; when["formName"] = formRow.Name; }
                if (kind == "event" && pressed != null) when["actionId"] = Str(pressed["id"]);
                rows.Add(J(
                    ("id", $"flow:{Str(row["id"])}"), ("kind", kind), ("enabled", SiteValidation.AsBool(row["enabled"]) == true),
                    ("flow", J(("id", row["id"]!.DeepClone()), ("name", row["name"]!.DeepClone()), ("title", canRead ? row["title"]!.DeepClone() : MaskedTitle(row)))),
                    ("recipe", recipe), ("when", when),
                    ("then", J(("text", row["recipe"] is JsonObject rc ? SiteActionRecipes.Sentence(Str(rc["recipe"]), (JsonObject)rc["params"]!, !canRead) : SiteActionRecipes.PlainText(Str(row["title"]))))),
                    ("usedBy", new JsonArray()),
                    ("stats", J(("last7Days", runs), ("lastAt", row["lastRun"]?["startedAt"]?.DeepClone()), ("lastRun", await LastRunAsync(row)))),
                    ("editable", recipe != null ? "recipe" : "flow")));
            }
        }
        var filterForm = query?.GetValueOrDefault("formId");
        var filterAction = query?.GetValueOrDefault("actionId");
        var filterKind = query?.GetValueOrDefault("kind");
        var filtered = rows.Where(r => (string.IsNullOrEmpty(filterForm) || Str(r["when"]?["formId"]) == filterForm) && (string.IsNullOrEmpty(filterAction) || Str(r["when"]?["actionId"]) == filterAction) && (string.IsNullOrEmpty(filterKind) || Str(r["kind"]) == filterKind)).ToList();
        return J(("items", Arr(filtered.Skip(skip).Take(size).Select(r => (JsonNode?)r))), ("total", filtered.Count));
    }

    private static JsonObject UsedByRow(JsonObject u)
    {
        var row = J(("pageId", u["pageId"]?.DeepClone()), ("pageTitle", u["pageTitle"]?.DeepClone()), ("blockId", u["blockId"]?.DeepClone()));
        if (u["partId"] != null) { row["partId"] = u["partId"]!.DeepClone(); row["partName"] = u["partName"]?.DeepClone(); }
        return row;
    }

    /// <summary><c>DELETE /sites/{id}/automations/{id}</c> (<c>flow:&lt;flowId&gt;</c> or <c>action:&lt;actionId&gt;</c>): removes what the site does. A flow is removed here only when it belongs to this site and a recipe made it.</summary>
    public async Task RemoveAutomationAsync(string siteId, string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var (kind, reference) = SplitAutomation(id);
        if (kind == "action") { await RemoveActionAsync(siteId, reference, caller); return; }
        if (kind != "flow") throw new SiteException("automation not found", 404);
        var flows = FlowsOrThrow();
        var site = await RequireSiteAsync(siteId);
        var flow = await FlowOfAsync(flows, reference);
        if (flow == null || await ScopeOfAsync(flows, Str(flow["id"])) != siteId) throw new SiteException("automation not found", 404);
        if (flow["recipe"] == null) throw new SiteException("only a flow a recipe made can be removed here: remove it in Flows", 409, null, "not_recipe_made");
        if (site.Actions.OfType<JsonObject>().Any(a => Str(a["flowId"]) == Str(flow["id"]))) throw new SiteException("a button starts this flow: remove its action instead", 409, null, "in_use");
        try { await flows.RemoveAsync(PortOf(caller), Str(flow["id"]), true); }
        catch (FlowsPortException ex) { throw FlowErr(ex); }
        await AuditAsync("site.automation.remove", caller, $"site:{siteId}", $"Flow \"{Str(flow["name"])}\" removed", new() { ["siteId"] = siteId, ["flowId"] = Str(flow["id"]) });
    }
}

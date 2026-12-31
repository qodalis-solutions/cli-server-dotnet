using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>What the server knows about itself when it offers the recipes: whether flows exist, which flow steps work here and whether the caller holds a permission.</summary>
public sealed record RecipeEnvironment(bool Flows, Func<string, bool> Step, Func<string, bool> Can);

/// <summary>What starts the flow: a button (<c>site:action-pressed</c> of this action), a form (<c>site:form-submitted</c> of this form) or an event of the site.</summary>
public sealed record RecipeTarget(string Kind, string SiteId, string? ActionId = null, string? ActionName = null, string? FormId = null, string? FormName = null, string? Recipe = null, string? Event = null);

/// <summary>A problem with one value of a recipe.</summary>
public sealed record RecipeProblem(string Field, string Message);

/// <summary>
/// The recipes of "Buttons that start a flow": plain choices ("Email me", "Create a task") that make a flow, so nobody has to know what an event or a trigger is (port of the Node plugin's
/// <c>action-recipes.ts</c>). A recipe is a catalogue entry (what it asks, what it needs installed) and a builder of the flow's definition. The flows plugin keeps <c>{ recipe, params }</c> on the
/// flow it made while its draft is what the builder made. What decides WHERE something goes (<c>to</c>, <c>url</c>, <c>flow</c>, <c>project</c>) is typed once, as a literal: no <c>{{ }}</c> in it.
/// </summary>
public static class SiteActionRecipes
{
    private sealed record Need(string Plugin, string? Step, string? Permission, string Hint);

    private sealed record Field(string Name, string Label, string Type, bool Required, string? Default = null, string[]? Options = null, string? Help = null);

    private sealed record Spec(string Id, string Label, string Description, string Icon, string[] For, Need[] Needs, Field[] Fields, Func<IReadOnlyDictionary<string, string>, RecipeTarget, List<(string Type, JsonObject Config)>> Steps);

    private sealed record EventSpec(string Id, string Label, string Description, string Icon, string Event, string Permission, string Filter, bool Forms, string Text);

    private static readonly EventSpec[] EventRecipes =
    [
        new("entry-approved", "An entry is approved", "When an entry of a form (a guestbook, a review) is approved.", "check", "site:submission-status-changed", "site:forms", "data.status == 'approved'", true, "An entry of the form \"{{ trigger.data.formName }}\" was approved (submission {{ trigger.data.submissionId }})."),
        new("page-not-found", "A page is not found", "When a visitor asks for an address the site does not have (sampled).", "search", "site:page-not-found", "site:read", "", false, "A visitor asked for {{ trigger.data.path }}, which the site does not have."),
        new("publish-failed", "Publishing fails", "When a publish did not work and nothing went live.", "alert", "site:publish-failed", "site:read", "", false, "Publishing failed: {{ trigger.data.error }}"),
    ];

    private static readonly string[] Effects = ["email-me", "notify-me", "create-task"];

    private static string Where(RecipeTarget t) => t.Kind switch
    {
        "action" => "The button \"{{ trigger.data.actionName }}\" was pressed{{ trigger.data.pagePath ? \" on \" + trigger.data.pagePath : \"\" }}.",
        "form" => "The form \"{{ trigger.data.formName }}\" was submitted on {{ trigger.data.pagePath }}.",
        _ => EventRecipes.First(e => e.Id == t.Recipe).Text,
    };

    private static JsonObject Obj(params (string, JsonNode?)[] items)
    {
        var o = new JsonObject();
        foreach (var (k, v) in items) o[k] = v;
        return o;
    }

    private static readonly Spec[] Recipes =
    [
        new("email-me", "Email me", "Sends an email each time.", "mail", ["button", "form"],
            [new("messaging", "messaging.send", "messaging:send", "Email needs a mail provider: set one up under Messaging.")],
            [new("to", "To", "email", true), new("subject", "Subject", "text", false, "Something happened on your site")],
            (p, t) => [("messaging.send", Obj(("channel", "email"), ("to", p["to"]), ("subject", p.GetValueOrDefault("subject") is { Length: > 0 } s ? s : "Something happened on your site"), ("body", Where(t))))]),
        new("notify-me", "Notify me in the Console", "Shows a notification in the Console each time.", "bell", ["button", "form"],
            [new("flows", "action.notify", null, "Notifications are not available on this server.")],
            [new("message", "Message", "textarea", false, Help: "Default: what happened and on which page.")],
            (p, t) => [("action.notify", Obj(("severity", "info"), ("title", t.Kind == "action" ? "{{ trigger.data.actionName }}" : t.Kind == "form" ? "Form: {{ trigger.data.formName }}" : EventRecipes.First(e => e.Id == t.Recipe).Label),
                ("message", p.GetValueOrDefault("message") is { Length: > 0 } m ? m : Where(t)), ("requiredPermission", "admin:access")))]),
        new("create-task", "Create a task", "Adds a task to a project each time.", "task", ["button", "form"],
            [new("tasks", "tasks.create", "tasks:use", "Tasks are not installed. The flow must also be a member of the project (Tasks, project members).")],
            [new("project", "Project", "project", true), new("title", "Title", "text", true, "Follow up")],
            (p, t) => [("tasks.create", Obj(("project", p["project"]), ("title", p["title"]), ("description", Where(t)), ("priority", "medium")))]),
        new("call-url", "Call a web address", "Sends a request to an address each time.", "link", ["button", "form"],
            [new("flows", "action.http", "http:request", "Calling an address is not configured on this server.")],
            [new("url", "Address", "url", true), new("method", "Method", "select", false, "POST", ["GET", "POST", "PUT", "PATCH", "DELETE"])],
            (p, _) => [("action.http", Obj(("url", p["url"]), ("method", p.GetValueOrDefault("method") is { Length: > 0 } m ? m : "POST")))]),
        new("run-flow", "Run one of my flows", "Starts a flow you already have, handing it what happened.", "flow", ["button", "form"],
            [new("flows", "control.subflow", "flows:run", "Flows are not available on this server.")],
            [new("flow", "Flow", "flow", true)],
            (p, _) => [("control.subflow", Obj(("flow", p["flow"]), ("wait", false), ("input", Obj(("event", "{{ trigger.data }}")))))]),
        new("add-row", "Add a row", "Adds a row to a table or a content type of the site.", "table", ["button", "form"],
            [new("data", "data.insert", null, "Adding rows from a flow is not available on this server yet.")],
            [new("table", "Table", "table", true), new("mapping", "Columns", "mapping", true)],
            (_, _) => []),
    ];

    public static IReadOnlyList<string> Ids => [.. Recipes.Select(r => r.Id), .. EventRecipes.Select(r => r.Id)];

    public static bool IsEventRecipe(string id) => EventRecipes.Any(e => e.Id == id);

    /// <summary>The event of an event recipe, whether a form may narrow it, and its label; null for another id.</summary>
    public static (string Event, bool Forms, string Label)? EventOf(string id) => EventRecipes.FirstOrDefault(e => e.Id == id) is { } e ? (e.Event, e.Forms, e.Label) : null;

    private static JsonObject FieldJson(Field f)
    {
        var o = Obj(("name", f.Name), ("label", f.Label), ("type", f.Type), ("required", f.Required));
        if (f.Default != null) o["default"] = f.Default;
        if (f.Options != null) o["options"] = new JsonArray(f.Options.Select(x => (JsonNode?)x).ToArray());
        if (f.Help != null) o["help"] = f.Help;
        return o;
    }

    private static Field[] EventFields() =>
    [
        new("do", "What to do", "select", true, "notify-me", [.. Effects]), new("to", "To", "email", false, Help: "For email-me."), new("subject", "Subject", "text", false, Help: "For email-me."),
        new("message", "Message", "textarea", false, Help: "For notify-me."), new("project", "Project", "project", false, Help: "For create-task."), new("title", "Title", "text", false, Help: "For create-task."),
    ];

    private static JsonObject FlowsNeed(RecipeEnvironment env) =>
        Obj(("plugin", "flows"), ("installed", env.Flows), ("permission", "flows:publish"), ("allowed", env.Can("flows:publish")), ("hint", "Flows must be installed, and you need to be allowed to publish flows."));

    /// <summary>The catalogue as the caller sees it: each need says whether it is installed and, with a permission, whether the caller holds it.</summary>
    public static JsonArray Catalogue(RecipeEnvironment env)
    {
        var list = new JsonArray();
        foreach (var r in Recipes)
        {
            var needs = new JsonArray { FlowsNeed(env) };
            foreach (var n in r.Needs)
            {
                var installed = env.Flows && (n.Step == null || env.Step(n.Step));
                var need = Obj(("plugin", n.Plugin), ("installed", installed));
                if (n.Permission != null) { need["permission"] = n.Permission; need["allowed"] = env.Can(n.Permission); }
                need["hint"] = n.Hint;
                needs.Add(need);
            }
            list.Add(Obj(("id", r.Id), ("label", r.Label), ("description", r.Description), ("icon", r.Icon), ("for", new JsonArray(r.For.Select(x => (JsonNode?)x).ToArray())), ("needs", needs), ("fields", new JsonArray(r.Fields.Select(f => (JsonNode?)FieldJson(f)).ToArray()))));
        }
        foreach (var e in EventRecipes)
            list.Add(Obj(("id", e.Id), ("label", e.Label), ("description", e.Description), ("icon", e.Icon), ("for", new JsonArray("event")), ("needs", new JsonArray { FlowsNeed(env) }), ("fields", new JsonArray(EventFields().Select(f => (JsonNode?)FieldJson(f)).ToArray()))));
        return list;
    }

    /// <summary>The needs a recipe has that are not met for this caller (empty: go ahead).</summary>
    public static List<JsonObject> UnmetNeeds(JsonObject recipe) =>
        (recipe["needs"] as JsonArray ?? []).OfType<JsonObject>().Where(n => SiteValidation.AsBool(n["installed"]) == false || SiteValidation.AsBool(n["allowed"]) == false).ToList();

    private static readonly Regex Placeholder = new(@"\{\{|\}\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Email = new($"^[^{SiteValidation.JsWhitespaceClass}@{{}}<>,;]+@[^{SiteValidation.JsWhitespaceClass}@{{}}<>,;]+\\.[^{SiteValidation.JsWhitespaceClass}@{{}}<>,;]+\\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Https = new($"^https://[^{SiteValidation.JsWhitespaceClass}]+\\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LineBreaks = new("[\r\n\u2028\u2029]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The values of a recipe's fields as text, checked (<c>invalid_params</c> carries the problems per field). Unknown names are refused.</summary>
    public static (Dictionary<string, string> Values, List<RecipeProblem> Problems) CheckParams(string recipeId, JsonNode? parameters)
    {
        var given = parameters as JsonObject ?? new JsonObject();
        if (IsEventRecipe(recipeId))
        {
            var effect = SiteValidation.AsString(given["do"]) ?? "notify-me";
            if (!Effects.Contains(effect)) return ([], [new RecipeProblem("do", $"What to do must be one of {string.Join(", ", Effects)}")]);
            var rest = new JsonObject();
            foreach (var (k, v) in given) if (k != "do") rest[k] = v?.DeepClone();
            var inner = CheckParams(effect, rest);
            var merged = new Dictionary<string, string> { ["do"] = effect };
            foreach (var (k, v) in inner.Values) merged[k] = v;
            return (merged, inner.Problems);
        }
        var spec = Recipes.First(r => r.Id == recipeId);
        var problems = new List<RecipeProblem>();
        if (parameters != null && parameters is not JsonObject) problems.Add(new RecipeProblem("params", "params must be an object"));
        foreach (var key in given.Select(kv => kv.Key)) if (spec.Fields.All(f => f.Name != key)) problems.Add(new RecipeProblem(key, $"{key} is not a field of this recipe"));
        var values = new Dictionary<string, string>();
        foreach (var f in spec.Fields)
        {
            given.TryGetPropertyValue(f.Name, out var raw);
            var str = SiteValidation.AsString(raw);
            if (raw == null || str == "")
            {
                if (f.Required) problems.Add(new RecipeProblem(f.Name, $"{f.Label} is required"));
                else if (f.Default != null) values[f.Name] = f.Default;
                continue;
            }
            if (str == null && !(f.Type == "mapping" && raw is JsonObject)) { problems.Add(new RecipeProblem(f.Name, $"{f.Label} must be text")); continue; }
            var text = str ?? raw!.ToJsonString();
            // Only subject, message and title are texts a person may write templates in; everything that decides WHERE something goes is typed once, as a literal
            var literal = f.Type is not ("text" or "textarea");
            if (f.Type == "text") text = SiteValidation.JsTrim(LineBreaks.Replace(text, " "));
            if (text.Length > (f.Type == "textarea" ? 2000 : 500)) problems.Add(new RecipeProblem(f.Name, $"{f.Label} is too long"));
            else if (literal && Placeholder.IsMatch(text)) problems.Add(new RecipeProblem(f.Name, $"{f.Label} must be written out: it cannot hold a {{{{ }}}} placeholder"));
            else if (f.Type == "email")
            {
                var addresses = text.Split(',', ';').Select(SiteValidation.JsTrim).Where(x => x.Length > 0).ToList();
                if (addresses.Count == 0 || addresses.Count > 5 || addresses.Any(a => !Email.IsMatch(a))) problems.Add(new RecipeProblem(f.Name, $"{f.Label} must be one to five email addresses"));
                else values[f.Name] = string.Join(", ", addresses);
            }
            else if (f.Type == "url" && !Https.IsMatch(text)) problems.Add(new RecipeProblem(f.Name, $"{f.Label} must be an https address"));
            else if (f.Type == "select" && f.Options?.Contains(text) != true) problems.Add(new RecipeProblem(f.Name, $"{f.Label} must be one of {string.Join(", ", f.Options!)}"));
            else values[f.Name] = text;
        }
        return (values, problems);
    }

    private static readonly Dictionary<string, string> Words = new()
    {
        ["pagePath"] = "the page", ["pageTitle"] = "the page", ["actionName"] = "the button", ["path"] = "the address", ["error"] = "the error", ["formName"] = "the form",
        ["submissionId"] = "the entry", ["siteName"] = "the site", ["status"] = "the status", ["referrer"] = "the referring page",
    };

    private static readonly Regex Braces = new($"\\{{\\{{[{SiteValidation.JsWhitespaceClass}]*([^}}]*?)[{SiteValidation.JsWhitespaceClass}]*\\}}\\}}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex FieldRef = new(@"^trigger\.data\.fields\.([A-Za-z0-9_]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DataRef = new(@"^trigger\.data\.data\.([A-Za-z0-9_]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LastWord = new($"([A-Za-z0-9_]+)[{SiteValidation.JsWhitespaceClass}]*\\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A text with its <c>{{ … }}</c> placeholders written as words ("the page", "the visitor's name"): what a person reads in a sentence.</summary>
    public static string PlainText(string text) => Braces.Replace(text, m =>
    {
        var expr = m.Groups[1].Value;
        var field = FieldRef.Match(expr) is { Success: true } f ? f : DataRef.Match(expr);
        if (field.Success) return $"the {field.Groups[1].Value.Replace('_', ' ')}";
        var last = LastWord.Match(expr) is { Success: true } l ? l.Groups[1].Value : "";
        return Words.GetValueOrDefault(last, "something");
    });

    private static readonly Dictionary<string, string> EventLabels = new()
    {
        ["site:published"] = "The site is published", ["site:page-published"] = "A page is published", ["site:page-saved"] = "A page is saved", ["site:page-unpublished"] = "A page is taken offline",
        ["site:publish-failed"] = "Publishing fails", ["site:page-not-found"] = "A page is not found", ["site:media-added"] = "A file is added", ["site:form-submitted"] = "A form is submitted",
        ["site:submission-status-changed"] = "An entry changes status", ["site:action-pressed"] = "A button is pressed", ["site:theme-applied"] = "A theme is applied",
        ["site:theme-installed"] = "A theme is installed", ["site:theme-removed"] = "A theme is removed", ["site:address-changed"] = "The address of the site changes",
    };

    /// <summary>The words for an event of the site (other events: the event's own name).</summary>
    public static string EventLabel(string evt) => EventLabels.GetValueOrDefault(evt, evt);

    private static readonly string[] Days = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    /// <summary>A cron expression in words for the usual shapes ("Every Monday at 03:00"); anything else: "On a schedule (…)".</summary>
    public static string HumanSchedule(string cron)
    {
        var f = SiteValidation.JsTrim(cron).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string Two(string n) => n.PadLeft(2, '0');
        if (f.Length == 5)
        {
            var (m, h, dom, mon, dow) = (f[0], f[1], f[2], f[3], f[4]);
            if (Regex.IsMatch(m, @"^[0-9]{1,2}\z") && Regex.IsMatch(h, @"^[0-9]{1,2}\z") && dom == "*" && mon == "*")
            {
                if (dow == "*") return $"Every day at {Two(h)}:{Two(m)}";
                if (Regex.IsMatch(dow, @"^[0-7]\z")) return $"Every {Days[int.Parse(dow) % 7]} at {Two(h)}:{Two(m)}";
            }
            if (Regex.IsMatch(m, @"^\*/[0-9]+\z") && h == "*" && dom == "*" && mon == "*" && dow == "*") return $"Every {m[2..]} minutes";
            if (Regex.IsMatch(m, @"^[0-9]{1,2}\z") && h == "*" && dom == "*" && mon == "*" && dow == "*") return m == "0" ? "Every hour" : $"Every hour at minute {m}";
        }
        return $"On a schedule ({cron})";
    }

    /// <summary>The sentence the Flows tab shows for what the recipe does (<paramref name="masked"/>: without the values, for someone who may not read flows).</summary>
    public static string Sentence(string recipeId, JsonObject parameters, bool masked = false)
    {
        if (IsEventRecipe(recipeId)) return Sentence(SiteValidation.AsString(parameters["do"]) ?? "notify-me", parameters, masked);
        string P(string name) => PlainText(SiteValidation.AsString(parameters[name]) ?? "");
        return recipeId switch
        {
            "email-me" => masked ? "send an email" : $"email {P("to")}",
            "notify-me" => "notify me in the Console",
            "create-task" => masked ? "create a task" : $"create a task \"{P("title")}\" in {P("project")}",
            "call-url" => masked ? "call an address" : $"{(P("method") is { Length: > 0 } mt ? mt : "POST")} {P("url")}",
            "run-flow" => masked ? "run a flow" : $"run the flow {P("flow")}",
            _ => recipeId,
        };
    }

    private static string Quote(string s) => $"'{s.Replace("'", "\\'")}'";

    /// <summary>The flow a recipe makes: a trigger on the event of the button (or form), the recipe's steps, an end. The permissions are the event's audience and the steps'.</summary>
    public static (JsonObject Definition, string Title) BuildFlow(string recipeId, IReadOnlyDictionary<string, string> values, RecipeTarget target)
    {
        var evt = target.Kind == "event" ? EventRecipes.First(e => e.Id == recipeId) : null;
        var spec = Recipes.First(r => r.Id == (evt != null ? values["do"] : recipeId));
        string filter = target.Kind == "event"
            ? string.Join(" && ", new[] { $"data.siteId == {Quote(target.SiteId)}" }.Concat(evt!.Filter.Length > 0 ? [evt.Filter] : []).Concat(target.FormId != null ? [$"data.formId == {Quote(target.FormId)}"] : []))
            : target.Kind == "action" ? $"data.siteId == {Quote(target.SiteId)} && data.actionId == {Quote(target.ActionId!)}" : $"data.siteId == {Quote(target.SiteId)} && data.formId == {Quote(target.FormId!)}";
        var triggerEvent = target.Kind == "event" ? target.Event! : target.Kind == "action" ? "site:action-pressed" : "site:form-submitted";
        var nodes = new List<JsonObject> { Obj(("id", "trigger"), ("type", "trigger.event"), ("config", Obj(("event", triggerEvent), ("filter", filter)))) };
        var steps = spec.Steps(values, target);
        for (var i = 0; i < steps.Count; i++) nodes.Add(Obj(("id", $"step{i + 1}"), ("type", steps[i].Type), ("config", steps[i].Config)));
        nodes.Add(Obj(("id", "done"), ("type", "control.end"), ("config", new JsonObject())));
        var edges = new JsonArray();
        for (var i = 0; i < nodes.Count - 1; i++) edges.Add(Obj(("id", $"e{i}"), ("from", nodes[i]["id"]!.GetValue<string>()), ("to", nodes[i + 1]["id"]!.GetValue<string>()), ("port", "out")));
        var permissions = new List<string> { evt != null ? evt.Permission : target.Kind == "action" ? "site:edit" : "site:forms" };
        permissions.AddRange(spec.Needs.Select(n => n.Permission).OfType<string>());
        var definition = Obj(("schema", 1), ("nodes", new JsonArray(nodes.Select(n => (JsonNode?)n).ToArray())), ("edges", edges), ("permissions", new JsonArray(permissions.Distinct().Select(p => (JsonNode?)p).ToArray())),
            ("scope", Obj(("plugin", "site"), ("id", target.SiteId))));
        var head = evt != null ? evt.Label + (target.FormName != null ? $" ({target.FormName})" : "") : target.Kind == "action" ? target.ActionName! : target.FormName!;
        var title = $"{head}: {Sentence(recipeId, ValuesObject(values))}";
        return (definition, title.Length > 200 ? title[..200] : title);
    }

    /// <summary>The values as JSON text members.</summary>
    public static JsonObject ValuesObject(IReadOnlyDictionary<string, string> values)
    {
        var o = new JsonObject();
        foreach (var (k, v) in values) o[k] = v;
        return o;
    }
}

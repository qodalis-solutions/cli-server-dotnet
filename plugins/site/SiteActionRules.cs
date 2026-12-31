using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The things a button starts (<c>site.actions</c>): port of the engine's <c>site-actions.ts</c> (<c>vectors/site-actions</c>). Checks the list a site holds and the values an action link carries in a
/// document. This server does not render: the engine of the client writes a button with an action as a small form that posts to <see cref="SiteConstants.PublicPrefix"/>/sites/{id}/actions/{actionId}.
/// </summary>
public static class SiteActionRules
{
    public const int MaxActions = 50;
    public const int MaxFields = 10;

    private static readonly Regex Id = new(@"^[A-Za-z0-9_-]{1,32}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex FlowId = new(@"^[A-Za-z0-9_.:-]{1,64}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PageId = new(@"^[A-Za-z0-9_-]{1,64}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex FieldName = new(@"^[a-z][a-z0-9_]{0,31}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex RowField = new(@"^[A-Za-z][A-Za-z0-9_]{0,63}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Control = new(@"[\u0000-\u001f\u007f]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Names the form of an action already uses (and every name of a form, an element or a node that is all lower case: a control named like one takes the property over in a browser).</summary>
    public static readonly IReadOnlyList<string> ReservedFields =
    [
        "website", "_page", "_block", "_t", "_consent", "_action",
        "action", "method", "target", "enctype", "encoding", "elements", "length", "name", "id", "submit", "reset", "autocomplete", "novalidate",
        "title", "lang", "dir", "hidden", "style", "slot", "part", "children", "attributes", "dataset", "inert", "popover", "translate", "draggable", "spellcheck", "nonce", "autofocus",
        "click", "focus", "blur", "remove", "append", "prepend", "before", "after", "closest", "matches", "contains", "normalize", "animate",
    ];

    private static string? Str(JsonNode? node, out bool lone)
    {
        lone = false;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.String) return null;
        try
        {
            return v.GetValue<string>();
        }
        catch (InvalidOperationException)
        {
            lone = true;
            return null;
        }
    }

    private static string? Str(JsonNode? node) => Str(node, out _);

    private static bool HasLoneSurrogate(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            else if (char.IsSurrogate(s[i])) return true;
        }
        return false;
    }

    /// <summary>Text of 1 to <paramref name="max"/> code points once trimmed (JavaScript's trim), without control characters or a lone surrogate.</summary>
    private static bool Text(JsonNode? node, int max)
    {
        var s = Str(node, out var lone);
        return s != null && !lone && SiteDocuments.CodePointLength(SiteValidation.JsTrim(s)) >= 1 && SiteDocuments.CodePointLength(s) <= max && !Control.IsMatch(s) && !HasLoneSurrogate(s);
    }

    private static bool IsWhole(JsonNode? node, int min, int max)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        var d = double.Parse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
        return d == Math.Floor(d) && d >= min && d <= max;
    }

    private static bool Has(JsonObject o, string key) => o.TryGetPropertyValue(key, out var v) && v != null;

    /// <summary>
    /// Checks <c>site.actions</c>. <paramref name="pageIds"/>: the site's pages (a <c>success</c> page must be one of them; null: not checked). Errors have a path like <c>actions[1].fields[0].name</c>. Codes:
    /// <c>invalid_type</c>, <c>too_many_actions</c>, <c>invalid_action</c>, <c>invalid_action_id</c>, <c>duplicate_action_id</c>, <c>invalid_action_name</c>, <c>invalid_flow_id</c>, <c>invalid_input</c>,
    /// <c>input_too_large</c>, <c>too_many_fields</c>, <c>invalid_field_name</c>, <c>duplicate_field_name</c>, <c>invalid_field_type</c>, <c>invalid_field_length</c>, <c>invalid_confirm</c>,
    /// <c>invalid_success</c>, <c>unknown_page</c>, <c>invalid_failure</c>, <c>invalid_limit</c>.
    /// </summary>
    public static List<SiteValidationError> Validate(JsonNode? actions, IEnumerable<string>? pageIds = null)
    {
        var errors = new List<SiteValidationError>();
        void Add(string path, string code, string message) => errors.Add(new SiteValidationError(path, null, code, message));
        if (actions == null) return errors;
        if (actions is not JsonArray list)
        {
            Add("actions", "invalid_type", "actions must be a list.");
            return errors;
        }
        if (list.Count > MaxActions) Add("actions", "too_many_actions", $"A site has at most {MaxActions} actions.");
        var pages = pageIds == null ? null : new HashSet<string>(pageIds, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Math.Min(list.Count, MaxActions + 1); i++)
        {
            var at = $"actions[{i}]";
            if (list[i] is not JsonObject raw)
            {
                Add(at, "invalid_action", "An action must be an object.");
                continue;
            }
            var id = Str(raw["id"]);
            if (id == null || !Id.IsMatch(id)) Add($"{at}.id", "invalid_action_id", "The id has 1 to 32 characters of A-Z, a-z, 0-9, _ and -.");
            else if (!seen.Add(id)) Add($"{at}.id", "duplicate_action_id", $"The id {id} is used twice.");
            if (!Text(raw["name"], 80)) Add($"{at}.name", "invalid_action_name", "The name has 1 to 80 characters.");
            if (SiteValidation.AsBool(raw["enabled"]) == null) Add($"{at}.enabled", "invalid_type", "enabled must be true or false.");
            if (Has(raw, "flowId") && (Str(raw["flowId"]) is not { } flow || !FlowId.IsMatch(flow))) Add($"{at}.flowId", "invalid_flow_id", "flowId is the id of a flow (1 to 64 characters).");
            if (Has(raw, "input"))
            {
                if (raw["input"] is not JsonObject input) Add($"{at}.input", "invalid_input", "input is an object of fixed values.");
                else if (input.ToJsonString(Compact).Length > 4096) Add($"{at}.input", "input_too_large", "input is at most 4 KB.");
            }
            if (Has(raw, "fields"))
            {
                if (raw["fields"] is not JsonArray fields) Add($"{at}.fields", "invalid_type", "fields must be a list.");
                else
                {
                    if (fields.Count > MaxFields) Add($"{at}.fields", "too_many_fields", $"An action has at most {MaxFields} fields.");
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    for (var j = 0; j < Math.Min(fields.Count, MaxFields + 1); j++)
                    {
                        var fp = $"{at}.fields[{j}]";
                        if (fields[j] is not JsonObject f)
                        {
                            Add(fp, "invalid_type", "A field must be an object.");
                            continue;
                        }
                        var name = Str(f["name"]);
                        if (name == null || !FieldName.IsMatch(name) || ReservedFields.Contains(name)) Add($"{fp}.name", "invalid_field_name", "A field name is a-z, 0-9 and _, starting with a letter (1 to 32 characters), and not one the form uses.");
                        else if (!names.Add(name)) Add($"{fp}.name", "duplicate_field_name", $"The field {name} is listed twice.");
                        if (Str(f["type"]) is not ("text" or "number")) Add($"{fp}.type", "invalid_field_type", "type is \"text\" or \"number\".");
                        if (!IsWhole(f["maxLength"], 1, 500)) Add($"{fp}.maxLength", "invalid_field_length", "maxLength is a whole number from 1 to 500.");
                    }
                }
            }
            if (Has(raw, "confirm") && !Text(raw["confirm"], 200)) Add($"{at}.confirm", "invalid_confirm", "confirm is a question of 1 to 200 characters.");
            if (Has(raw, "success"))
            {
                var sx = raw["success"] as JsonObject;
                if (sx != null && sx.Count == 1 && sx.ContainsKey("message") && Text(sx["message"], 300)) { /* a message */ }
                else if (sx != null && sx.Count == 1 && sx.ContainsKey("pageId") && Str(sx["pageId"]) is { } pageId && PageId.IsMatch(pageId))
                {
                    if (pages != null && !pages.Contains(pageId)) Add($"{at}.success", "unknown_page", $"The page {pageId} does not exist.");
                }
                else Add($"{at}.success", "invalid_success", "success is { \"message\": text } or { \"pageId\": a page of the site }.");
            }
            if (Has(raw, "failure") && !Text(raw["failure"], 300)) Add($"{at}.failure", "invalid_failure", "failure is a message of 1 to 300 characters.");
            if (Has(raw, "limit"))
            {
                var l = raw["limit"] as JsonObject;
                bool Ok(string key, int max) => !l!.ContainsKey(key) || l[key] == null && false || IsWhole(l[key], 1, max);
                if (l == null || !Ok("perVisitor", 1000) || !Ok("perSite", 100000) || l.Any(kv => kv.Key is not ("perVisitor" or "perSite")))
                    Add($"{at}.limit", "invalid_limit", "limit is { perVisitor: 1 to 1000, perSite: 1 to 100000 } (runs per hour).");
            }
        }
        return errors;
    }

    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Whether <paramref name="x"/> is a good value for the action field <paramref name="name"/>: text of at most 500 characters without control characters, or <c>{ from: "row", field }</c> (nothing else in it).</summary>
    public static bool ValueOk(string name, JsonNode? x)
    {
        if (!FieldName.IsMatch(name) || ReservedFields.Contains(name)) return false;
        if (x is JsonValue && Str(x, out var lone) is { } text) return text.Length <= 500 && !Control.IsMatch(text) && !lone;
        if (x is JsonValue v && v.GetValueKind() == JsonValueKind.String) return false;
        return x is JsonObject o && o.Count == 2 && Str(o["from"]) == "row" && Str(o["field"]) is { } field && RowField.IsMatch(field);
    }

    /// <summary>An action link of a document, checked as the engine's <c>validateLink</c> does (<paramref name="known"/>: the site's action ids, or null when they are not checked).</summary>
    public static void ValidateLink(JsonObject value, string path, HashSet<string>? known, Action<string, string, string> add)
    {
        var keys = value.Select(kv => kv.Key).ToList();
        if (Str(value["actionId"]) is { } actionId && keys.All(k => k is "type" or "actionId" or "values"))
        {
            if (!Id.IsMatch(actionId)) add($"{path}.actionId", "invalid_link", "An action link needs the id of an action.");
            else if (known != null && !known.Contains(actionId)) add($"{path}.actionId", "unknown_action", "The action does not exist.");
            if (value.ContainsKey("values") && value["values"] != null)
            {
                var v = value["values"];
                if (v is not JsonObject values || values.Count > 10 || values.Any(kv => !ValueOk(kv.Key, kv.Value)))
                    add($"{path}.values", "invalid_link", "values are text (500 characters) or { from: \"row\", field } for the names the action allows (at most 10).");
            }
        }
        else if (Str(value["placeholder"]) is { } placeholder && keys.All(k => k is "type" or "placeholder"))
        {
            if (!Text(value["placeholder"], 80)) add($"{path}.placeholder", "invalid_link", "The placeholder is a name of 1 to 80 characters.");
            _ = placeholder;
        }
        else add(path, "invalid_link", "An action link is { type: \"action\", actionId } (or { type: \"action\", placeholder: name } in a theme).");
    }

    /// <summary>
    /// A copy of a document in which every action link <c>{ type: "action", actionId }</c> is a placeholder <c>{ type: "action", placeholder: &lt;the action's name&gt; }</c>: what an exported theme carries (no flow, no id of
    /// the site). An action link of an unknown id becomes the placeholder "Action". The input is not changed.
    /// </summary>
    public static JsonNode? PlaceholderLinks(JsonNode? doc, JsonArray actions)
    {
        var names = actions.OfType<JsonObject>().Where(a => Str(a["id"]) != null).ToDictionary(a => Str(a["id"])!, a => a["name"], StringComparer.Ordinal);
        JsonNode? Walk(JsonNode? v, int depth)
        {
            if (depth > 40) return v?.DeepClone();
            if (v is JsonArray list) return new JsonArray(list.Select(x => Walk(x, depth + 1)).ToArray());
            if (v is JsonObject o)
            {
                if (Str(o["type"]) == "action" && Str(o["actionId"]) is { } id)
                    return new JsonObject { ["type"] = "action", ["placeholder"] = names.TryGetValue(id, out var n) && Text(n, 80) ? Str(n) : "Action" };
                var copy = new JsonObject();
                foreach (var (k, x) in o) copy[k] = Walk(x, depth + 1);
                return copy;
            }
            return v?.DeepClone();
        }
        return Walk(doc, 0);
    }

    /// <summary>The ids of the actions of a site as a list of JSON objects.</summary>
    public static IEnumerable<string> IdsOf(JsonArray actions) => actions.OfType<JsonObject>().Select(a => Str(a["id"])).OfType<string>();
}

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A problem found in the fields of an own block: where, the stable code, the message.</summary>
public sealed record SiteFieldIssue(string Path, string Code, string Message);

/// <summary>
/// The own blocks of a theme or a block pack (port of the engine's <c>theme-blocks.ts</c>): the fields are copied key by key (nothing unknown survives) and checked, the block types are
/// <c>&lt;theme id&gt;:&lt;name&gt;</c>, and <see cref="CatalogFor"/> gives the catalogue a validator uses for a site on that theme.
/// </summary>
public static class SiteThemeBlocks
{
    public static readonly Regex OwnType = new(@"^([a-z][a-z0-9-]{1,39}):([a-z][a-z0-9-]{0,39})\z", RegexOptions.CultureInvariant);
    public static readonly Regex StyleId = new(@"^[a-z][a-z0-9-]{0,31}\z", RegexOptions.CultureInvariant);
    private static readonly Regex FieldName = new(@"^[A-Za-z][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex OptionValue = new(@"^[A-Za-z0-9_-]{1,40}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ClassToken = new(@"^[A-Za-z][A-Za-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ClassNames = new("^" + SiteJsText.NotWs + "+( " + SiteJsText.NotWs + "+){0,3}\\z", RegexOptions.CultureInvariant);
    private static readonly string[] FieldTypes = ["string", "text", "markdown", "number", "boolean", "anchor", "anchorRef", "select", "media", "link", "form", "collection", "datafield", "menu", "part", "list"];
    private static readonly string[] Categories = ["layout", "content", "media", "marketing", "form"];
    public const int MaxFields = 40, MaxBlocksPerPackage = 64, MaxStylesPerBlock = 12;

    private static bool IsInt(JsonNode? v, double min, double max) =>
        v is JsonValue j && j.GetValueKind() == System.Text.Json.JsonValueKind.Number && Number(v) is { } d && d == Math.Floor(d) && d >= min && d <= max;

    internal static double? Number(JsonNode? v) =>
        v is JsonValue j && j.GetValueKind() == System.Text.Json.JsonValueKind.Number ? double.Parse(j.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) : null;

    private static string? Str(JsonNode? v) => v is JsonValue j && j.GetValueKind() == System.Text.Json.JsonValueKind.String ? j.GetValue<string>() : null;

    /// <summary>A field of an own block, copied key by key and checked; null when it is unusable (an issue is added).</summary>
    private static SiteField? SanitizeField(JsonNode? raw, string path, int depth, List<SiteFieldIssue> issues)
    {
        SiteField? Bad(string code, string message)
        {
            issues.Add(new SiteFieldIssue(path, code, message));
            return null;
        }
        if (raw is not JsonObject o) return Bad("invalid_field", "A field must be an object.");
        var name = Str(o["name"]);
        if (name == null || !FieldName.IsMatch(name) || name == "children") return Bad("invalid_field", "A field name is a letter followed by letters, digits and _ (up to 64), and is not \"children\".");
        var label = Str(o["label"]);
        if (label == null || label.Trim() == "" || SiteValidation.CodePoints(label) > 80) return Bad("invalid_field", $"The field {name} needs a label of 1 to 80 characters.");
        var type = Str(o["type"]);
        if (type == null || !FieldTypes.Contains(type)) return Bad("invalid_field", $"The field {name} has an unknown type.");
        bool? required = null;
        if (o.ContainsKey("required"))
        {
            if (o["required"] is not JsonValue rv || rv.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) return Bad("invalid_field", $"required of {name} must be true or false.");
            required = rv.GetValue<bool>();
        }
        int? maxLength = null, maxItems = null;
        foreach (var key in new[] { "maxLength", "maxItems" })
            if (o.ContainsKey(key))
            {
                if (!IsInt(o[key], 1, key == "maxItems" ? 100 : 20000)) return Bad("invalid_field", $"{key} of {name} must be a whole number{(key == "maxItems" ? " from 1 to 100" : " from 1 to 20000")}.");
                if (key == "maxItems") maxItems = (int)Number(o[key])!.Value; else maxLength = (int)Number(o[key])!.Value;
            }
        double? min = null, max = null;
        foreach (var key in new[] { "min", "max" })
            if (o.ContainsKey(key))
            {
                var d = Number(o[key]);
                if (d == null || double.IsInfinity(d.Value) || double.IsNaN(d.Value)) return Bad("invalid_field", $"{key} of {name} must be a number.");
                if (key == "min") min = d; else max = d;
            }
        bool? tokens = null;
        var deprecated = false;
        var table = false;
        foreach (var key in new[] { "tokens", "deprecated", "table" })
            if (o.ContainsKey(key))
            {
                var kind = o[key] is JsonValue kv ? kv.GetValueKind() : System.Text.Json.JsonValueKind.Null;
                var isBool = kind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False;
                if ((key == "tokens" && kind != System.Text.Json.JsonValueKind.False) || (key != "tokens" && !isBool)) return Bad("invalid_field", $"{key} of {name} is not valid.");
                if (key == "tokens") tokens = false;
                else if (key == "deprecated") deprecated = kind == System.Text.Json.JsonValueKind.True;
                else table = kind == System.Text.Json.JsonValueKind.True;
            }
        if (o.ContainsKey("itemLabel") && (Str(o["itemLabel"]) is not { } il || !FieldName.IsMatch(il))) return Bad("invalid_field", $"itemLabel of {name} is not a field name.");
        var itemLabel = Str(o["itemLabel"]);
        List<string>? options = null;
        if (type == "select")
        {
            if (o["options"] is not JsonArray opts || opts.Count < 1 || opts.Count > 50) return Bad("invalid_field", $"The select {name} needs 1 to 50 options.");
            options = [];
            foreach (var opt in opts)
            {
                if (opt is not JsonObject oo || Str(oo["value"]) is not { } value || !OptionValue.IsMatch(value) || Str(oo["label"]) is not { } ol || ol == "" || SiteValidation.CodePoints(ol) > 80 || options.Contains(value))
                    return Bad("invalid_field", $"An option of {name} needs a unique value (A-Z, a-z, 0-9, _ and -) and a label.");
                options.Add(value);
            }
        }
        string? def = null;
        if (o.ContainsKey("default"))
        {
            var d = o["default"];
            var kind = d is JsonValue dv ? dv.GetValueKind() : System.Text.Json.JsonValueKind.Null;
            var ok = type switch
            {
                "boolean" => kind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False,
                "number" => kind == System.Text.Json.JsonValueKind.Number,
                "select" => Str(d) is { } sv && options!.Contains(sv),
                "list" => false,
                _ => Str(d) is { } tv && SiteValidation.CodePoints(tv) <= 2000,
            };
            if (!ok) return Bad("invalid_field", $"The default of {name} does not fit its type.");
            def = Str(d);
        }
        List<SiteField>? itemFields = null;
        if (type == "list")
        {
            if (depth >= 1) return Bad("invalid_field", $"The list {name} cannot sit inside another list.");
            if (o["itemFields"] is not JsonArray raws || raws.Count < 1 || raws.Count > 20) return Bad("invalid_field", $"The list {name} needs 1 to 20 itemFields.");
            itemFields = [];
            for (var i = 0; i < raws.Count; i++)
            {
                var item = SanitizeField(raws[i], $"{path}.itemFields[{i}]", depth + 1, issues);
                if (item == null) return null;
                if (itemFields.Any(x => x.Name == item.Name)) return Bad("invalid_field", $"The list {name} has two item fields called {item.Name}.");
                itemFields.Add(item);
            }
            if (itemLabel != null && !itemFields.Any(x => x.Name == itemLabel)) return Bad("invalid_field", $"itemLabel of {name} names no item field.");
        }
        return new SiteField
        {
            Name = name, Label = label, Type = type, Required = required == true, MaxLength = maxLength, MaxItems = maxItems, Min = min, Max = max, Tokens = tokens, Deprecated = deprecated, Table = table,
            Options = options, Default = def, ItemFields = itemFields,
        };
    }

    /// <summary>The fields of an own block, sanitized; <c>Fields</c> is null when any of them is invalid.</summary>
    public static (IReadOnlyList<SiteField>? Fields, IReadOnlyList<SiteFieldIssue> Issues) SanitizeFields(JsonNode? raw, string path)
    {
        var issues = new List<SiteFieldIssue>();
        if (raw is not JsonArray list) return (null, [new SiteFieldIssue(path, "invalid_field", "fields must be a list.")]);
        if (list.Count > MaxFields) return (null, [new SiteFieldIssue(path, "invalid_field", $"A block has at most {MaxFields} fields.")]);
        var output = new List<SiteField>();
        for (var i = 0; i < list.Count; i++)
        {
            var f = SanitizeField(list[i], $"{path}[{i}]", 0, issues);
            if (f != null && output.Any(x => x.Name == f.Name))
            {
                issues.Add(new SiteFieldIssue($"{path}[{i}]", "invalid_field", $"Two fields are called {f.Name}."));
                return (null, issues);
            }
            if (f == null) return (null, issues);
            output.Add(f);
        }
        return (output, issues);
    }

    /// <summary>The class names of a block style: one to four tokens.</summary>
    public static bool ValidClassName(JsonNode? v) => Str(v) is { } s && ClassNames.IsMatch(s) && s.Split(' ').All(t => ClassToken.IsMatch(t));

    /// <summary>The style keys a block takes unless its definition says otherwise: all but <c>gap</c> (containers only).</summary>
    public static IReadOnlyList<string> DefaultStyles { get; } = SiteStyles.Keys.Select(k => k.Name).Where(k => k != "gap").ToList();
    public static IReadOnlyList<string> ContainerStyles { get; } = SiteStyles.Keys.Select(k => k.Name).ToList();

    /// <summary>The definition of an own block, or null when the block is unusable (bad type for its owner, bad fields).</summary>
    public static SiteBlockDefinition? OwnDefinition(JsonNode? block, string ownerId)
    {
        if (block is not JsonObject b || Str(b["type"]) is not { } type) return null;
        var m = OwnType.Match(type);
        if (!m.Success || m.Groups[1].Value != ownerId || Str(b["name"]) is not { } name || name == "") return null;
        var (fields, _) = SanitizeFields(b["fields"], "fields");
        if (fields == null) return null;
        var container = b["container"] is JsonValue c && c.GetValueKind() == System.Text.Json.JsonValueKind.True;
        return new SiteBlockDefinition { Type = type, Title = name, Container = container, Fields = fields, Styles = container ? ContainerStyles : DefaultStyles };
    }

    /// <summary>
    /// The catalogue the validator uses for a site on a theme: the engine's blocks followed by the own blocks of the theme (at most 512), each sanitized; the standard
    /// catalogue itself when the theme has none. Block styles (variants) do not change what validates, so they are not carried.
    /// </summary>
    public static SiteCatalog CatalogFor(string? themeId, IEnumerable<JsonNode?> blocks, IEnumerable<(string Id, JsonArray Blocks)>? packs = null)
    {
        var own = new List<SiteBlockDefinition>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (themeId != null)
            foreach (var b in blocks.Take(MaxBlocksPerPackage))
                if (OwnDefinition(b, themeId) is { } d && seen.Add(d.Type) && own.Count < 512) own.Add(d);
        // then the blocks of every pack, by pack id
        foreach (var (packId, packBlocks) in (packs ?? []).OrderBy(p => p.Id, StringComparer.Ordinal))
            foreach (var b in packBlocks.Take(MaxBlocksPerPackage))
                if (OwnDefinition(b, packId) is { } d && seen.Add(d.Type) && own.Count < 512) own.Add(d);
        return own.Count == 0 ? SiteCatalog.Load() : SiteCatalog.Load().Extended(own);
    }

    /// <summary>The fields of an own block as JSON, key by key (nothing unknown survives); the same copy the catalogue sends.</summary>
    public static JsonArray FieldsJson(JsonNode? fields) => new(((fields as JsonArray) ?? []).OfType<JsonObject>().Select(f => (JsonNode?)FieldJson(f)).ToArray());

    // ---------------------------------------------------------------- the catalogue as JSON (GET /catalog?site=)

    /// <summary>The block styles of a block (the engine's <c>sanitizeStyles</c>): a list of <c>{ id, name, className }</c>, at most 12; entries that are not valid are dropped.</summary>
    public static JsonArray SanitizeStylesJson(JsonNode? raw)
    {
        var output = new JsonArray();
        if (raw is not JsonArray list) return output;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in list)
            if (node is JsonObject s && Str(s["id"]) is { } id && StyleId.IsMatch(id) && Str(s["name"]) is { Length: > 0 } name && SiteValidation.CodePoints(name) <= 40 && ValidClassName(s["className"]) && output.Count < MaxStylesPerBlock && ids.Add(id))
                output.Add(new JsonObject { ["id"] = id, ["name"] = name, ["className"] = Str(s["className"]) });
        return output;
    }

    /// <summary>One field of an own block as JSON, key by key from the raw field that <see cref="SanitizeField"/> accepted (nothing else survives).</summary>
    private static JsonObject FieldJson(JsonObject raw)
    {
        var f = new JsonObject { ["name"] = Str(raw["name"]), ["label"] = Str(raw["label"]), ["type"] = Str(raw["type"]) };
        foreach (var key in new[] { "required", "maxLength", "maxItems", "min", "max", "tokens", "deprecated", "table", "itemLabel" })
            if (raw.ContainsKey(key)) f[key] = raw[key]!.DeepClone();
        if (Str(raw["type"]) == "select" && raw["options"] is JsonArray options)
            f["options"] = new JsonArray(options.Select(o => (JsonNode?)new JsonObject { ["value"] = Str(o!["value"]), ["label"] = Str(o["label"]) }).ToArray());
        if (raw.ContainsKey("default")) f["default"] = raw["default"]!.DeepClone();
        if (Str(raw["type"]) == "list" && raw["itemFields"] is JsonArray items)
            f["itemFields"] = new JsonArray(items.Select(i => (JsonNode?)FieldJson((JsonObject)i!)).ToArray());
        return f;
    }

    /// <summary>The definition of an own block as the engine's catalogue JSON (<c>ownDefinition</c>), or null when the block is unusable.</summary>
    public static JsonObject? OwnDefinitionJson(JsonNode? block, string ownerId, JsonArray variants, string kind = "theme")
    {
        if (OwnDefinition(block, ownerId) is not { } def || block is not JsonObject b) return null;
        var category = Str(b["category"]) is { Length: > 0 } c ? c : "Other";
        var json = new JsonObject
        {
            ["type"] = def.Type, ["title"] = def.Title, ["category"] = Categories.Contains(category) ? category : "content",
            ["fields"] = new JsonArray(((b["fields"] as JsonArray) ?? []).Select(f => (JsonNode?)FieldJson((JsonObject)f!)).ToArray()),
            ["styles"] = new JsonArray(def.Styles.Select(x => (JsonNode?)x).ToArray()),
            ["source"] = new JsonObject { ["kind"] = kind, ["id"] = ownerId }, ["group"] = category,
        };
        if (def.Container) json["container"] = true;
        if (Str(b["icon"]) is { } icon) json["icon"] = icon;
        if (Str(b["description"]) is { } description) json["description"] = description;
        if (b["needsStorage"] is JsonValue ns && ns.GetValueKind() == System.Text.Json.JsonValueKind.True) json["needsStorage"] = true;
        if (variants.Count > 0) json["variants"] = variants;
        return json;
    }

    /// <summary>
    /// The catalogue of a site on a theme as JSON (the engine's <c>catalogFor</c>): the engine's blocks with the theme's block styles as <c>variants</c>, followed by the own blocks of the theme
    /// (at most 512); the engine's catalogue itself when the theme has neither.
    /// </summary>
    public static JsonNode CatalogJsonFor(string? themeId, JsonNode engineCatalog, JsonArray? blocks, JsonObject? blockStyles, IEnumerable<(string Id, string Name, JsonArray Blocks)>? packs = null)
    {
        var root = (JsonObject)engineCatalog.DeepClone();
        var engineBlocks = (JsonArray)root["blocks"]!;
        var own = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        JsonArray StylesOf(string type) => blockStyles != null && blockStyles.ContainsKey(type) ? SanitizeStylesJson(blockStyles[type]) : [];
        if (themeId != null)
            foreach (var b in (blocks ?? []).Take(MaxBlocksPerPackage))
                if (b is JsonObject bo && Str(bo["type"]) is { } type && OwnDefinitionJson(b, themeId, StylesOf(type)) is { } def && own.Count < 512 && seen.Add(type)) own.Add(def);
        foreach (var (packId, packName, packBlocks) in (packs ?? []).OrderBy(p => p.Id, StringComparer.Ordinal))
            foreach (var b in packBlocks.Take(MaxBlocksPerPackage))
                if (b is JsonObject bo && Str(bo["type"]) is { } type && OwnDefinitionJson(b, packId, [], "pack") is { } def && own.Count < 512 && seen.Add(type))
                {
                    def["pack"] = new JsonObject { ["id"] = packId, ["name"] = packName };
                    own.Add(def);
                }
        var engineTypes = engineBlocks.Select(x => Str(x!["type"])).ToHashSet();
        var styled = blockStyles == null ? new HashSet<string>() : blockStyles.Select(p => p.Key).Where(t => engineTypes.Contains(t) && StylesOf(t).Count > 0).ToHashSet();
        if (own.Count == 0 && styled.Count == 0) return root;
        var output = new JsonArray();
        foreach (var e in engineBlocks)
        {
            var copy = (JsonObject)e!.DeepClone();
            if (Str(copy["type"]) is { } t && styled.Contains(t)) copy["variants"] = StylesOf(t);
            output.Add(copy);
        }
        foreach (var d in own) output.Add(d);
        root["blocks"] = output;
        return root;
    }
}

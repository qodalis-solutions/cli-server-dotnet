using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A page template of the engine (<c>blank</c>, <c>landing</c>, <c>about</c>, <c>pricing</c>, <c>contact</c>, <c>faq</c>).</summary>
public sealed record SitePageTemplate(string Id, string Name, string Description, JsonObject Document);

/// <summary>Theme tokens (the engine's <c>theme.ts</c>): validation, and the default theme and page templates copied from the engine (<c>scripts/sync-site-engine.sh</c>).</summary>
public static class SiteTheme
{
    public static readonly string[] FontKeys = ["system-sans", "system-serif", "system-mono", "humanist", "geometric", "classic"];
    public static readonly string[] Scales = ["compact", "regular", "spacious"];
    public static readonly string[] PaletteKeys = ["background", "surface", "text", "muted", "primary", "primaryText", "border"];

    private static readonly Regex Color = new("^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6})\\z", RegexOptions.Compiled);

    private static string Resource(string name)
    {
        using var stream = typeof(SiteTheme).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static readonly Lazy<JsonObject> DefaultThemeJson = new(() => (JsonObject)SiteDocuments.Parse(Resource("site.default-theme.json"))!);
    private static readonly Lazy<IReadOnlyList<SitePageTemplate>> TemplateList = new(() =>
        ((JsonArray)SiteDocuments.Parse(Resource("site.templates.json"))!).Select(t =>
        {
            var o = (JsonObject)t!;
            return new SitePageTemplate(o["id"]!.GetValue<string>(), o["name"]!.GetValue<string>(), o["description"]!.GetValue<string>(), (JsonObject)o["document"]!.DeepClone());
        }).ToList());

    private static readonly Lazy<JsonArray> PresetList = new(() => (JsonArray)SiteDocuments.Parse(Resource("site.theme-presets.json"))!);

    /// <summary>The engine's ready-made themes as <c>{ id, name, description, theme }</c> (the objects are shared: clone before use).</summary>
    public static IReadOnlyList<JsonObject> Presets => [.. PresetList.Value.OfType<JsonObject>()];

    /// <summary>A copy of the engine's default theme.</summary>
    public static JsonObject DefaultTheme() => (JsonObject)DefaultThemeJson.Value.DeepClone();

    /// <summary>The page templates (the documents are shared: clone before use).</summary>
    public static IReadOnlyList<SitePageTemplate> Templates => TemplateList.Value;

    private static void Err(List<SiteValidationError> errors, string path, string code, string message) => errors.Add(new SiteValidationError(path, null, code, message));

    private static void ValidatePalette(List<SiteValidationError> errors, JsonNode? value, string path)
    {
        if (value == null)
        {
            Err(errors, path, "required", "The palette is required.");
            return;
        }
        if (value is not JsonObject o)
        {
            Err(errors, path, "invalid_type", "The palette must be an object.");
            return;
        }
        foreach (var k in PaletteKeys)
        {
            var v = o[k];
            var text = SiteValidation.AsString(v);
            if (v == null || text == "") Err(errors, $"{path}.{k}", "required", $"{k} is required.");
            else if (text == null || !Color.IsMatch(text)) Err(errors, $"{path}.{k}", "invalid_type", $"{k} must be a color like #rgb or #rrggbb.");
        }
    }

    private static void EnumField(List<SiteValidationError> errors, JsonObject o, string name, IReadOnlyCollection<string> values)
    {
        var v = o[name];
        var text = SiteValidation.AsString(v);
        if (v == null || text == "") Err(errors, name, "required", $"{name} is required.");
        else if (text == null) Err(errors, name, "invalid_type", $"{name} must be text.");
        else if (!values.Contains(text)) Err(errors, name, "invalid_option", $"{name} is not one of the options.");
    }

    private static void NumberField(List<SiteValidationError> errors, JsonObject o, string name, double min, double max)
    {
        var v = o[name];
        if (v == null || SiteValidation.AsString(v) == "") Err(errors, name, "required", $"{name} is required.");
        else if (SiteValidation.AsNumber(v) is not { } n || double.IsNaN(n) || double.IsInfinity(n)) Err(errors, name, "invalid_type", $"{name} must be a number.");
        else if (n < min || n > max) Err(errors, name, "out_of_range", $"{name} must be between {min} and {max}.");
    }

    public static readonly string[] Schemes = ["auto", "light", "dark"];
    public static readonly string[] Buttons = ["solid", "outline", "pill"];
    public static readonly string[] Shadows = ["none", "sm", "md", "lg"];
    public static readonly string[] Densities = ["compact", "normal", "airy"];
    public static readonly double[] HeadingWeights = [400, 500, 600, 700, 800];
    public static readonly double[] FontWeights = [100, 200, 300, 400, 500, 600, 700, 800, 900];
    public const int MaxPalette = 12;
    public const int MaxCustomFonts = 4;

    /// <summary><c>[a-z0-9-]{1,32}</c>, the whole value: the id of a palette colour or a custom font.</summary>
    public static bool IsThemeId(ReadOnlySpan<char> s)
    {
        if (s.Length is < 1 or > 32) return false;
        foreach (var c in s)
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')) return false;
        return true;
    }

    /// <summary><c>[A-Za-z0-9 ._-]{1,40}</c>, the whole value: a CSS family name.</summary>
    private static bool IsFamily(string s)
    {
        if (s.Length is < 1 or > 40) return false;
        foreach (var c in s)
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or ' ' or '.' or '_' or '-')) return false;
        return true;
    }

    private static bool Absent(JsonNode? v) => v == null || SiteValidation.AsString(v) == "";

    private static void OptionalEnum(List<SiteValidationError> errors, JsonObject o, string name, IReadOnlyCollection<string> values)
    {
        var v = o[name];
        if (Absent(v)) return;
        var text = SiteValidation.AsString(v);
        if (text == null) Err(errors, name, "invalid_type", $"{name} must be text.");
        else if (!values.Contains(text)) Err(errors, name, "invalid_option", $"{name} is not one of the options.");
    }

    private static void OptionalNumberOption(List<SiteValidationError> errors, JsonObject o, string name, string path, double[] values)
    {
        var v = o[name];
        if (Absent(v)) return;
        if (SiteValidation.AsNumber(v) is not { } n || !double.IsFinite(n)) Err(errors, path, "invalid_type", $"{name} must be a number.");
        else if (!values.Contains(n)) Err(errors, path, "invalid_option", $"{name} is not one of the options.");
    }

    private static void IdField(List<SiteValidationError> errors, JsonObject o, string path, HashSet<string> seen)
    {
        var v = o["id"];
        if (Absent(v)) Err(errors, $"{path}.id", "required", "id is required.");
        else if (SiteValidation.AsString(v) is not { } id) Err(errors, $"{path}.id", "invalid_type", "id must be text.");
        else if (!IsThemeId(id)) Err(errors, $"{path}.id", "invalid_id", "An id has 1 to 32 characters of a-z, 0-9 and -.");
        else if (!seen.Add(id)) Err(errors, $"{path}.id", "duplicate_id", $"The id \"{id}\" is used twice.");
    }

    private static void ColorField(List<SiteValidationError> errors, JsonObject o, string name, string path)
    {
        var v = o[name];
        if (Absent(v)) Err(errors, path, "required", $"{name} is required.");
        else if (SiteValidation.AsString(v) is not { } c || !Color.IsMatch(c)) Err(errors, path, "invalid_type", $"{name} must be a color like #rgb or #rrggbb.");
    }

    /// <summary>The ids of <c>fonts.custom</c> that are well formed (what <c>custom:&lt;id&gt;</c> may name).</summary>
    private static HashSet<string> CustomFontIds(JsonNode? fonts)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (fonts is JsonObject f && f["custom"] is JsonArray list)
            foreach (var item in list)
                if (item is JsonObject o && SiteValidation.AsString(o["id"]) is { } id && IsThemeId(id)) ids.Add(id);
        return ids;
    }

    private static void FontField(List<SiteValidationError> errors, JsonObject o, string name, HashSet<string> custom)
    {
        var v = o[name];
        if (Absent(v)) Err(errors, name, "required", $"{name} is required.");
        else if (SiteValidation.AsString(v) is not { } text) Err(errors, name, "invalid_type", $"{name} must be text.");
        else
        {
            var isCustom = text.StartsWith("custom:", StringComparison.Ordinal) && IsThemeId(text.AsSpan(7)) && custom.Contains(text[7..]);
            if (!FontKeys.Contains(text) && !isCustom) Err(errors, name, "invalid_option", $"{name} is not one of the options.");
        }
    }

    private static void ValidatePaletteList(List<SiteValidationError> errors, JsonNode? value)
    {
        if (Absent(value)) return;
        if (value is not JsonArray list) { Err(errors, "palette", "invalid_type", "The palette colours must be a list."); return; }
        if (list.Count > MaxPalette) { Err(errors, "palette", "too_many_items", $"A theme has at most {MaxPalette} palette colours."); return; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < list.Count; i++)
        {
            var p = $"palette[{i}]";
            if (list[i] is not JsonObject c) { Err(errors, p, "invalid_type", "A palette colour must be an object."); continue; }
            IdField(errors, c, p, seen);
            var name = c["name"];
            if (Absent(name)) Err(errors, $"{p}.name", "required", "name is required.");
            else if (SiteValidation.AsString(name) is not { } text) Err(errors, $"{p}.name", "invalid_type", "name must be text.");
            else if (SiteDocuments.CodePointLength(text) > 40) Err(errors, $"{p}.name", "too_long", "name has at most 40 characters.");
            ColorField(errors, c, "light", $"{p}.light");
            ColorField(errors, c, "dark", $"{p}.dark");
        }
    }

    private static void ValidateFonts(List<SiteValidationError> errors, JsonNode? value, HashSet<string>? media)
    {
        if (Absent(value)) return;
        if (value is not JsonObject fonts) { Err(errors, "fonts", "invalid_type", "fonts must be an object."); return; }
        var node = fonts["custom"];
        if (Absent(node)) return;
        if (node is not JsonArray list) { Err(errors, "fonts.custom", "invalid_type", "The custom fonts must be a list."); return; }
        if (list.Count > MaxCustomFonts) { Err(errors, "fonts.custom", "too_many_items", $"A theme has at most {MaxCustomFonts} custom fonts."); return; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < list.Count; i++)
        {
            var p = $"fonts.custom[{i}]";
            if (list[i] is not JsonObject f) { Err(errors, p, "invalid_type", "A custom font must be an object."); continue; }
            IdField(errors, f, p, seen);
            if (Absent(f["family"])) Err(errors, $"{p}.family", "required", "family is required.");
            else if (SiteValidation.AsString(f["family"]) is not { } family || !IsFamily(family))
                Err(errors, $"{p}.family", "invalid_type", "family has 1 to 40 characters of letters, digits, space, . _ and -.");
            var m = f["media"];
            if (Absent(m)) Err(errors, $"{p}.media", "required", "media is required.");
            else if (SiteValidation.AsString(m) is not { } id) Err(errors, $"{p}.media", "invalid_type", "media must be an id.");
            else if (SiteDocuments.CodePointLength(id) > 64) Err(errors, $"{p}.media", "too_long", "media is not a valid id.");
            else if (media != null && !media.Contains(id)) Err(errors, $"{p}.media", "unknown_media", "The font file does not exist.");
            OptionalNumberOption(errors, f, "weight", $"{p}.weight", FontWeights);
        }
    }

    /// <summary>
    /// Checks the tokens (<c>validateTheme</c> of the engine): errors with the codes of the document validator, in the order colors, darkMode,
    /// darkColors, fontBody, fontHeading, scale, radius, containerWidth, buttonStyle, then the optional tokens scheme, buttons, shadow, density,
    /// headingWeight, palette, fonts. An optional token that is absent, null or '' is fine. <c>fontBody</c> and <c>fontHeading</c> may be
    /// <c>custom:&lt;id&gt;</c> of a font in <c>fonts.custom</c>. With <paramref name="mediaIds"/> (the site's <c>font/woff2</c> uploads) a font's media must be
    /// one of them (<c>unknown_media</c>); without it the media is not checked. Lengths count code points.
    /// </summary>
    public static IReadOnlyList<SiteValidationError> Validate(JsonNode? tokens, IEnumerable<string>? mediaIds = null)
    {
        var errors = new List<SiteValidationError>();
        if (tokens is not JsonObject o)
        {
            Err(errors, "", "invalid_document", "The theme must be an object.");
            return errors;
        }
        ValidatePalette(errors, o["colors"], "colors");
        EnumField(errors, o, "darkMode", ["off", "auto"]);
        ValidatePalette(errors, o["darkColors"], "darkColors");
        var custom = CustomFontIds(o["fonts"]);
        FontField(errors, o, "fontBody", custom);
        FontField(errors, o, "fontHeading", custom);
        EnumField(errors, o, "scale", Scales);
        NumberField(errors, o, "radius", 0, 24);
        NumberField(errors, o, "containerWidth", 960, 1440);
        EnumField(errors, o, "buttonStyle", ["solid", "outline"]);
        OptionalEnum(errors, o, "scheme", Schemes);
        OptionalEnum(errors, o, "buttons", Buttons);
        OptionalEnum(errors, o, "shadow", Shadows);
        OptionalEnum(errors, o, "density", Densities);
        OptionalNumberOption(errors, o, "headingWeight", "headingWeight", HeadingWeights);
        ValidatePaletteList(errors, o["palette"]);
        ValidateFonts(errors, o["fonts"], mediaIds == null ? null : new HashSet<string>(mediaIds, StringComparer.Ordinal));
        return errors;
    }

    /// <summary>The ids of the palette colours of a theme (<c>palette:&lt;id&gt;</c> in a style), for <see cref="SiteRefs.PaletteIds"/>; entries without a text id are skipped.</summary>
    public static IReadOnlyList<string> PaletteIds(JsonNode? tokens) =>
        tokens is JsonObject o && o["palette"] is JsonArray list
            ? list.Select(c => c is JsonObject co ? SiteValidation.AsString(co["id"]) : null).Where(id => id != null).Select(id => id!).ToList()
            : [];

    /// <summary>A validation error as the engine's JSON (<c>path, code, message, blockId?</c>).</summary>
    public static JsonObject ErrorJson(SiteValidationError e)
    {
        var o = new JsonObject { ["path"] = e.Path, ["code"] = e.Code, ["message"] = e.Message };
        if (e.BlockId != null) o["blockId"] = e.BlockId;
        return o;
    }

    /// <summary>A list of validation errors as a JSON array.</summary>
    public static JsonArray ErrorsJson(IEnumerable<SiteValidationError> errors) => new(errors.Select(e => (JsonNode?)ErrorJson(e)).ToArray());
}

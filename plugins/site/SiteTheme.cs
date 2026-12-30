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

    /// <summary>
    /// Checks the tokens: errors with the codes of the document validator, in the order colors, darkMode, darkColors, fontBody, fontHeading,
    /// scale, radius, containerWidth, buttonStyle.
    /// </summary>
    public static IReadOnlyList<SiteValidationError> Validate(JsonNode? tokens)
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
        EnumField(errors, o, "fontBody", FontKeys);
        EnumField(errors, o, "fontHeading", FontKeys);
        EnumField(errors, o, "scale", Scales);
        NumberField(errors, o, "radius", 0, 24);
        NumberField(errors, o, "containerWidth", 960, 1440);
        EnumField(errors, o, "buttonStyle", ["solid", "outline"]);
        return errors;
    }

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

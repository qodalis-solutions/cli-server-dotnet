using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A warning of an apply, an add, a create from a theme or an export: a stable <see cref="Code"/>, the English <see cref="Message"/> and the values it names (<see cref="Params"/>), so a client can translate it.</summary>
public sealed record ThemeWarning(string Code, string Message, JsonObject Params)
{
    public static ThemeWarning Of(string code, string message, params (string Name, JsonNode? Value)[] values)
    {
        var p = new JsonObject();
        foreach (var (name, value) in values) p[name] = value;
        return new ThemeWarning(code, message, p);
    }

    public JsonObject ToJson() => new() { ["code"] = Code, ["message"] = Message, ["params"] = Params.DeepClone() };

    public static JsonArray ToJson(IEnumerable<ThemeWarning> warnings) => new(warnings.Select(w => (JsonNode?)w.ToJson()).ToArray());

    public static JsonArray Strings(IEnumerable<string> values) => new(values.Select(s => (JsonNode?)s).ToArray());
}

/// <summary>
/// Pure helpers of applying a theme to a site (the Node plugin's <c>theme-apply.ts</c>; the rules are in "Themes rules" of its <c>CHOICES.md</c>): the tokens a theme and a scheme give,
/// the demo menus of a theme's parts mapped to the site's own, and the package paths and page links of a theme's pages mapped to the site's media and pages.
/// </summary>
public static class SiteThemeApply
{
    private static readonly Regex PackagePath = new(@"^assets/[a-z0-9._/-]+\z", RegexOptions.Compiled);

    public static bool IsPackagePath(string value) => PackagePath.IsMatch(value);

    /// <summary>The tokens of a theme with a scheme on top: the scheme's colours replace the colours one by one, any other key it names replaces the theme's.</summary>
    public static JsonObject TokensOf(JsonObject manifest, string? schemeId)
    {
        var basis = manifest["tokens"] is JsonObject t ? (JsonObject)t.DeepClone() : new JsonObject();
        var scheme = string.IsNullOrEmpty(schemeId) ? null : (manifest["schemes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(s => SiteValidation.AsString(s["id"]) == schemeId);
        if (scheme?["tokens"] is JsonObject over)
        {
            foreach (var (key, value) in over.ToList())
            {
                var current = basis[key];
                if ((key == "colors" || key == "darkColors") && value is JsonObject add)
                {
                    var merged = current is JsonObject c ? (JsonObject)c.DeepClone() : new JsonObject();
                    foreach (var (k, x) in add) merged[k] = x?.DeepClone();
                    basis[key] = merged;
                }
                else basis[key] = value?.DeepClone();
            }
        }
        return basis;
    }

    /// <summary>Keeps what the site has of its own in the tokens a theme brings: the fonts it uploaded, and the palette colours its pages still use (appended when the theme has not got them).</summary>
    public static (JsonObject Tokens, List<string> KeptColours) KeepSiteOwn(JsonObject next, JsonObject site, ISet<string> usedPalette)
    {
        var output = (JsonObject)next.DeepClone();
        if ((site["fonts"] as JsonObject)?["custom"] is JsonArray own && own.Count > 0)
        {
            var fonts = output["fonts"] is JsonObject f ? (JsonObject)f.DeepClone() : new JsonObject();
            fonts["custom"] = own.DeepClone();
            output["fonts"] = fonts;
        }
        var created = output["palette"] is not JsonArray;
        var palette = output["palette"] as JsonArray ?? new JsonArray();
        var have = palette.OfType<JsonObject>().Select(c => SiteValidation.AsString(c["id"])).Where(i => i != null).ToHashSet(StringComparer.Ordinal);
        var kept = new List<string>();
        foreach (var colour in (site["palette"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var id = SiteValidation.AsString(colour["id"]);
            if (id != null && usedPalette.Contains(id) && !have.Contains(id))
            {
                palette.Add(colour.DeepClone());
                kept.Add(id);
            }
        }
        if (created && kept.Count > 0) output["palette"] = palette;
        kept.Sort(StringComparer.Ordinal);
        return (output, kept);
    }

    /// <summary>Visits every block (a copy of the tree), children included; a visit that answers null drops the block.</summary>
    public static JsonArray Walk(JsonArray? blocks, Func<JsonObject, JsonObject?> visit)
    {
        var output = new JsonArray();
        foreach (var node in blocks ?? [])
        {
            if (node is not JsonObject block) continue;
            var mapped = visit((JsonObject)block.DeepClone());
            if (mapped == null) continue;
            if (mapped["children"] is JsonArray children) mapped["children"] = Walk(children, visit);
            output.Add(mapped);
        }
        return output;
    }

    private static JsonObject WithBlocks(JsonObject doc, JsonArray blocks)
    {
        var copy = (JsonObject)doc.DeepClone();
        copy["blocks"] = blocks;
        return copy;
    }

    /// <summary>The demo menus of a theme part (<c>header</c> and <c>footer</c>) become the site's own menus; a menu block whose menu the site has not got is left out.</summary>
    public static (JsonObject Document, int Dropped) MapMenus(JsonObject doc, string? header, string? footer)
    {
        var dropped = 0;
        var blocks = Walk(doc["blocks"] as JsonArray, b =>
        {
            if (SiteValidation.AsString(b["type"]) != "menu") return b;
            var wanted = SiteValidation.AsString((b["settings"] as JsonObject)?["menu"]);
            var id = wanted == "header" ? header : wanted == "footer" ? footer : null;
            if (id == null)
            {
                dropped++;
                return null;
            }
            var settings = b["settings"] is JsonObject s ? (JsonObject)s.DeepClone() : new JsonObject();
            settings["menu"] = id;
            b["settings"] = settings;
            return b;
        });
        return (WithBlocks(doc, blocks), dropped);
    }

    /// <summary>The package paths (<c>assets/x.svg</c>) a page document of a theme names in its settings and background images, each with the alt text the package declares for it (<c>imageAlt</c> next to the field): a string (<c>""</c> = decorative) or null when the package says nothing.</summary>
    public static List<(string Path, string? Alt)> PackagePathsOf(JsonObject doc)
    {
        var output = new List<(string Path, string? Alt)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string path, string? alt)
        {
            if (seen.Add(path)) output.Add((path, alt));
        }
        void VisitObject(JsonObject values)
        {
            foreach (var (name, value) in values)
            {
                if (SiteValidation.AsString(value) is { } text && PackagePath.IsMatch(text)) Add(text, SiteThemePackage.PackageMediaAlt(values, name));
                else if (value is JsonArray rows)
                    foreach (var row in rows)
                        if (row is JsonObject o) VisitObject(o);
            }
        }
        Walk(doc["blocks"] as JsonArray, b =>
        {
            if (b["settings"] is JsonObject settings) VisitObject(settings);
            if (b["style"] is JsonObject style)
                foreach (var (_, set) in style)
                    if (set is JsonObject keys && SiteValidation.AsString(keys["backgroundImage"]) is { } path && PackagePath.IsMatch(path)) Add(path, null);
            return b;
        });
        return output;
    }

    /// <summary>Whether a document has a form block that names no form (a page of a theme cannot know the forms of the site that will use it).</summary>
    public static bool HasOpenForm(JsonObject doc)
    {
        var open = false;
        Walk(doc["blocks"] as JsonArray, b =>
        {
            if (SiteValidation.AsString(b["type"]) == "form" && !Truthy((b["settings"] as JsonObject)?["form"])) open = true;
            return b;
        });
        return open;
    }

    /// <summary>JavaScript truthiness of a setting: absent, null, "" and false are not.</summary>
    private static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonValue v when v.TryGetValue<string>(out var s) => s != "",
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        _ => true,
    };

    /// <summary>Replaces package paths and the page ids of links in a document: <paramref name="media"/> maps a path to a media id, <paramref name="pages"/> a theme page id to the site's page id (a link to another page becomes <c>#</c>).</summary>
    public static JsonObject RemapDocument(JsonObject doc, IReadOnlyDictionary<string, string> media, IReadOnlyDictionary<string, string> pages, string? formId = null)
    {
        JsonNode? MapValue(JsonNode? value)
        {
            switch (value)
            {
                case JsonArray list:
                    return new JsonArray(list.Select(MapValue).ToArray());
                case JsonObject o:
                    if (SiteValidation.AsString(o["type"]) == "page" && o["pageId"] is JsonValue pid && pid.TryGetValue<string>(out var pageId))
                    {
                        if (pages.TryGetValue(pageId, out var mapped))
                        {
                            var copy = (JsonObject)o.DeepClone();
                            copy["pageId"] = mapped;
                            return copy;
                        }
                        return new JsonObject { ["type"] = "url", ["url"] = "#" };
                    }
                    var output = new JsonObject();
                    foreach (var (k, x) in o) output[k] = MapValue(x);
                    return output;
                case JsonValue v when v.TryGetValue<string>(out var text):
                    // a picture of the package that was not brought into the site (its type is not a site's) is left empty
                    return PackagePath.IsMatch(text) ? (media.TryGetValue(text, out var id) ? id : "") : text;
                default:
                    return value?.DeepClone();
            }
        }
        var blocks = Walk(doc["blocks"] as JsonArray, b =>
        {
            var settings = MapValue(b["settings"]) as JsonObject;
            if (SiteValidation.AsString(b["type"]) == "form" && formId != null && !Truthy(settings?["form"]))
            {
                settings ??= new JsonObject();
                settings["form"] = formId;
            }
            if (settings != null) b["settings"] = settings;
            if (b["style"] != null) b["style"] = MapValue(b["style"]);
            return b;
        });
        return WithBlocks(doc, blocks);
    }
}

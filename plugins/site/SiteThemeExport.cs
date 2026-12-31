using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A picture of the site that goes into an exported package.</summary>
public sealed record ExportMedia(byte[] Bytes, string Alt, string FileName, string ContentType);

public sealed record ExportPage(string Id, string Name, string Description, string Slug, string SeoTitle, string SeoDescription, JsonObject Document);

public sealed record ExportSection(string Id, string Name, JsonObject Document);

/// <summary>What <see cref="SiteThemeExport.Build"/> needs: the service reads the site and gives it all of this.</summary>
public sealed class ExportInput
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public required string Author { get; init; }
    public required string Description { get; init; }
    public required string EngineRange { get; init; }
    public required JsonObject Tokens { get; init; }
    public string? HeaderMenuId { get; init; }
    public string? FooterMenuId { get; init; }
    /// <summary>The manifest and files of the theme the site is on (null: the built-in look).</summary>
    public JsonObject? CurrentManifest { get; init; }
    public IReadOnlyList<(string Path, byte[] Bytes)> CurrentFiles { get; init; } = [];
    public (string Name, JsonObject Document)? Header { get; init; }
    public (string Name, JsonObject Document)? Footer { get; init; }
    public IReadOnlyList<ExportPage> Pages { get; init; } = [];
    public IReadOnlyList<ExportSection> Sections { get; init; } = [];
    public IReadOnlyDictionary<string, ExportMedia> Media { get; init; } = new Dictionary<string, ExportMedia>();
    /// <summary>The documents of every shared part of the site by id: a <c>shared</c> block is replaced by a copy of its part (a theme has no shared parts).</summary>
    public IReadOnlyDictionary<string, JsonObject> SharedParts { get; init; } = new Dictionary<string, JsonObject>();
    /// <summary>The woff2 bytes of the site's own fonts by font id (<c>tokens.fonts.custom</c>); the ones the tokens use travel in the package.</summary>
    public IReadOnlyDictionary<string, byte[]> CustomFonts { get; init; } = new Dictionary<string, byte[]>();
    public string? Licence { get; init; }
    public required SiteCatalog Catalog { get; init; }
}

/// <summary>
/// A site as a theme package (the Node plugin's <c>theme-export.ts</c>; spec "Exporting a site as a theme"): the tokens as edited, the default header and footer, the pages and shared sections chosen, the pictures they use
/// (into <c>assets/</c>), and from the theme the site is on its stylesheets, scripts, block styles, own blocks and files, so the copy keeps working alone. Forms, menu items, submissions, rows of collections, redirects and
/// addresses are not part of it: a theme is a look, not a backup. Pure: the service reads the site and installs the result.
/// </summary>
public static class SiteThemeExport
{
    private static readonly Dictionary<string, string> ImageExtensions = new(StringComparer.Ordinal)
    {
        ["image/png"] = "png", ["image/jpeg"] = "jpg", ["image/webp"] = "webp", ["image/gif"] = "gif", ["image/avif"] = "avif", ["image/svg+xml"] = "svg",
    };

    /// <summary>What a package of the site's own making does not keep of the theme it started from.</summary>
    private static readonly Regex[] Dropped =
    [
        new(@"^theme\.json\z"), new(@"^package\.json\z"), new(@"^parts/"), new(@"^pages/"), new(@"^sections/"), new(@"^README\.md\z"), new(@"^screenshots/(?!cover\.)"),
    ];

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Text(JsonNode value) => value.ToJsonString(Pretty);

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static uint[] CrcTable() => Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static readonly uint[] Table = CrcTable();

    private static uint Crc32(byte[] bytes)
    {
        var c = 0xffffffffu;
        foreach (var b in bytes) c = Table[(c ^ b) & 0xff] ^ (c >> 8);
        return c ^ 0xffffffffu;
    }

    private static byte[] Chunk(string type, byte[] data)
    {
        var output = new byte[12 + data.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(output, (uint)data.Length);
        Encoding.Latin1.GetBytes(type, 0, 4, output, 4);
        data.CopyTo(output, 8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(8 + data.Length), Crc32(output.AsSpan(4, 4 + data.Length).ToArray()));
        return output;
    }

    private static byte[] Rgb(string? hex, byte[] fallback)
    {
        var m = hex == null ? null : Regex.Match(hex, "^#([0-9a-f]{6})\\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return m is { Success: true }
            ? [byte.Parse(m.Groups[1].Value[..2], NumberStyles.HexNumber), byte.Parse(m.Groups[1].Value[2..4], NumberStyles.HexNumber), byte.Parse(m.Groups[1].Value[4..], NumberStyles.HexNumber)]
            : fallback;
    }

    /// <summary>A 1600x1000 PNG in the colours of the theme (the background and a band of the primary colour): the cover when the site has none from a theme.</summary>
    public static byte[] CoverPng(JsonObject tokens)
    {
        const int w = 1600, h = 1000;
        var colors = tokens["colors"] as JsonObject;
        var bg = Rgb(SiteValidation.AsString(colors?["background"]), [255, 255, 255]);
        var surface = Rgb(SiteValidation.AsString(colors?["surface"]), [238, 238, 238]);
        var primary = Rgb(SiteValidation.AsString(colors?["primary"]), [30, 90, 160]);
        var raw = new byte[(w * 3 + 1) * h];
        for (var y = 0; y < h; y++)
        {
            var row = y * (w * 3 + 1);
            var colour = y > h * 0.78 ? primary : y > h * 0.55 ? surface : bg;
            for (var x = 0; x < w; x++) colour.CopyTo(raw, row + 1 + x * 3);
        }
        var head = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(head, w);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(4), h);
        head[8] = 8;
        head[9] = 2;
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.SmallestSize, true)) z.Write(raw);
        return [.. new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }, .. Chunk("IHDR", head), .. Chunk("IDAT", compressed.ToArray()), .. Chunk("IEND", [])];
    }

    private static string Slug(string value, int max)
    {
        var decomposed = value.Normalize(NormalizationForm.FormKD);
        var builder = new StringBuilder();
        foreach (var c in decomposed)
            if (c is < '\u0300' or > '\u036f') builder.Append(c);
        var lower = builder.ToString().ToLowerInvariant();
        var dashed = Regex.Replace(lower, "[^a-z0-9]+", "-").Trim('-');
        var cut = dashed.Length > max ? dashed[..max] : dashed;
        return cut.TrimEnd('-');
    }

    /// <summary><c>[a-z][a-z0-9-]</c> ids of a list of names, unique (<c>about</c>, <c>about-2</c>).</summary>
    public static List<string> UniqueIds(IEnumerable<string> names, string fallback, int max = 40)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string>();
        foreach (var name in names)
        {
            var baseId = Slug(name, max - 3);
            if (baseId == "") baseId = fallback;
            var id = baseId;
            for (var i = 2; seen.Contains(id); i++) id = $"{baseId}-{i.ToString(CultureInfo.InvariantCulture)}";
            seen.Add(id);
            output.Add(id);
        }
        return output;
    }

    public static (List<ThemePackageFile> Files, List<ThemeWarning> Warnings) Build(ExportInput input)
    {
        var warnings = new List<ThemeWarning>();
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, bytes) in input.CurrentFiles)
            if (!Dropped.Any(re => re.IsMatch(path))) files[path] = bytes;

        // pictures: media id -> `assets/<name>`
        var assetOf = new Dictionary<string, string>(StringComparer.Ordinal);
        string? BringPicture(string mediaId)
        {
            if (assetOf.TryGetValue(mediaId, out var known)) return known;
            if (!input.Media.TryGetValue(mediaId, out var media) || !ImageExtensions.TryGetValue(media.ContentType, out var ext)) return null;
            var baseName = Slug(Regex.Replace(media.FileName, @"\.[A-Za-z0-9]+\z", ""), 60);
            if (baseName == "") baseName = "picture";
            var path = $"assets/{baseName}.{ext}";
            for (var i = 2; files.ContainsKey(path); i++) path = $"assets/{baseName}-{i.ToString(CultureInfo.InvariantCulture)}.{ext}";
            files[path] = media.Bytes;
            assetOf[mediaId] = path;
            return path;
        }

        var byType = input.Catalog.Blocks.ToDictionary(b => b.Type, StringComparer.Ordinal);
        var pageIds = input.Pages.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var dropped = (Menus: 0, Shared: 0, Pictures: 0);
        var inlined = 0;
        var idCounter = 0;

        // A copy of a block tree with new ids (a part used twice in one document would repeat them)
        JsonArray FreshIds(JsonArray blocks) => new(blocks.OfType<JsonObject>().Select(b =>
        {
            var copy = (JsonObject)b.DeepClone();
            copy["id"] = $"{(SiteValidation.AsString(copy["id"]) ?? "")[..Math.Min(24, (SiteValidation.AsString(copy["id"]) ?? "").Length)]}-s{++idCounter}";
            if (copy["children"] is JsonArray children) copy["children"] = FreshIds(children);
            return (JsonNode?)copy;
        }).ToArray());

        // The settings of a block turned into a package's: pictures to paths (with their alt text next to them), page links to the exported pages, no form
        JsonObject SettingsOf(IReadOnlyList<SiteField> fields, JsonObject values)
        {
            var output = (JsonObject)values.DeepClone();
            foreach (var f in fields)
            {
                if (!values.TryGetPropertyValue(f.Name, out var value)) continue;
                if (f.Type == "media")
                {
                    var path = SiteValidation.AsString(value) is { } id ? BringPicture(id) : null;
                    if (path != null)
                    {
                        output[f.Name] = path;
                        output[f.Name + "Alt"] = input.Media.TryGetValue(SiteValidation.AsString(value)!, out var m) ? m.Alt : "";
                    }
                    else
                    {
                        output.Remove(f.Name);
                        dropped.Pictures++;
                    }
                }
                else if (f.Type == "form") output.Remove(f.Name);
                else if (f.Type == "link" && value is JsonObject link && SiteValidation.AsString(link["type"]) == "page")
                    output[f.Name] = SiteValidation.AsString(link["pageId"]) is { } pid && pageIds.Contains(pid)
                        ? new JsonObject { ["type"] = "page", ["pageId"] = pid }
                        : new JsonObject { ["type"] = "url", ["url"] = "#" };
                else if (f.Type == "list" && value is JsonArray rows)
                    output[f.Name] = new JsonArray(rows.Select(row => row is JsonObject o ? (JsonNode?)SettingsOf(f.ItemFields ?? [], o) : row?.DeepClone()).ToArray());
            }
            return output;
        }

        // The own blocks of the theme the site was on are `<that id>:<name>`; in the copy they are `<new id>:<name>`
        var currentId = SiteValidation.AsString(input.CurrentManifest?["id"]);
        var oldPrefix = currentId != null && currentId != input.Id ? currentId + ":" : null;
        string Renamed(string type) => oldPrefix != null && type.StartsWith(oldPrefix, StringComparison.Ordinal) ? $"{input.Id}:{type[oldPrefix.Length..]}" : type;

        JsonArray Convert(JsonArray? blocks, int depth = 0)
        {
            var output = new JsonArray();
            foreach (var node in blocks ?? [])
            {
                if (node is not JsonObject b) continue;
                var type = SiteValidation.AsString(b["type"]) ?? "";
                byType.TryGetValue(type, out var def);
                var settings = b["settings"] is JsonObject s ? (JsonObject)s.DeepClone() : new JsonObject();
                if (type == "menu")
                {
                    var id = SiteValidation.AsString(settings["menu"]);
                    var name = id != null && id == input.HeaderMenuId ? "header" : id != null && id == input.FooterMenuId ? "footer" : null;
                    if (name == null)
                    {
                        dropped.Menus++;
                        continue;
                    }
                    settings["menu"] = name;
                }
                if (type == "shared")
                {
                    // a theme has no shared parts: the block is replaced by a copy of the part where it was used (two levels of shared inside shared at most)
                    var partId = SiteValidation.AsString(settings["part"]);
                    JsonObject? part = null;
                    if (depth < 2 && partId != null) input.SharedParts.TryGetValue(partId, out part);
                    if (part == null)
                    {
                        dropped.Shared++;
                        continue;
                    }
                    inlined++;
                    foreach (var inner in Convert(FreshIds(part["blocks"] is JsonArray pb ? (JsonArray)pb.DeepClone() : []), depth + 1)) output.Add(inner!.DeepClone());
                    continue;
                }
                var style = b["style"] is JsonObject st ? (JsonObject)st.DeepClone() : null;
                if (style != null)
                    foreach (var (_, set) in style.ToList())
                        if (set is JsonObject keys && SiteValidation.AsString(keys["backgroundImage"]) is { } bg)
                        {
                            var path = BringPicture(bg);
                            if (path != null) keys["backgroundImage"] = path; else keys.Remove("backgroundImage");
                        }
                var copy = (JsonObject)b.DeepClone();
                copy["type"] = Renamed(type);
                copy["settings"] = def != null ? SettingsOf(def.Fields, settings) : settings;
                if (style != null) copy["style"] = style;
                if (b["children"] is JsonArray children) copy["children"] = Convert(children, depth);
                output.Add(copy);
            }
            return output;
        }
        JsonObject DocumentOf(JsonObject doc)
        {
            var copy = (JsonObject)doc.DeepClone();
            copy["blocks"] = Convert(doc["blocks"] as JsonArray);
            return copy;
        }

        // parts, pages, sections
        var parts = new List<string>();
        var defaults = new JsonObject();
        foreach (var (kind, part) in new[] { ("header", input.Header), ("footer", input.Footer) })
        {
            if (part == null) continue;
            files[$"parts/{kind}.json"] = Utf8(Text(new JsonObject { ["kind"] = kind, ["name"] = part.Value.Name, ["document"] = DocumentOf(part.Value.Document) }));
            parts.Add(kind);
            defaults[kind] = kind;
        }
        foreach (var p in input.Pages)
        {
            files[$"pages/{p.Id}.json"] = Utf8(Text(new JsonObject
            {
                ["name"] = p.Name, ["description"] = p.Description, ["slug"] = p.Slug, ["seo"] = new JsonObject { ["title"] = p.SeoTitle, ["description"] = p.SeoDescription }, ["document"] = DocumentOf(p.Document),
            }));
            if (p.Slug == "/") defaults["home"] = p.Id;
        }
        foreach (var s in input.Sections)
            files[$"sections/{s.Id}.json"] = Utf8(Text(new JsonObject { ["name"] = s.Name, ["category"] = "Shared", ["blocks"] = DocumentOf(s.Document)["blocks"]!.DeepClone() }));
        if (dropped.Menus > 0) warnings.Add(ThemeWarning.Of("menu_left_out", $"{dropped.Menus} menu block(s) of other menus than the site's header and footer menu were left out", ("count", dropped.Menus)));
        if (inlined > 0) warnings.Add(ThemeWarning.Of("shared_inlined", $"{inlined} shared block(s) were replaced by a copy of their part (a theme has no shared parts)", ("count", inlined)));
        if (dropped.Shared > 0) warnings.Add(ThemeWarning.Of("shared_left_out", $"{dropped.Shared} shared block(s) were left out (the part is gone or nested too deeply)", ("count", dropped.Shared)));
        if (dropped.Pictures > 0) warnings.Add(ThemeWarning.Of("picture_left_out", $"{dropped.Pictures} picture(s) were left out (a type a package does not take, or a file that is gone)", ("count", dropped.Pictures)));

        // tokens: as edited. A package keeps its fonts in `fonts`, not in `tokens.fonts.custom`: the site's own fonts the tokens use become `fonts/site-<id>.woff2`, an `@font-face` in the
        // manifest, and a stylesheet `css/site-fonts.css` that sets the body and heading family (a font the site has but does not use is left out)
        var tokens = (JsonObject)input.Tokens.DeepClone();
        var custom = ((tokens["fonts"] as JsonObject)?["custom"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var packageFonts = new JsonArray();
        var families = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in new[] { "fontBody", "fontHeading" })
        {
            var match = Regex.Match(SiteValidation.AsString(tokens[key]) ?? "", "^custom:(.+)\\z");
            var id = match.Success ? match.Groups[1].Value : null;
            var font = id == null ? null : custom.FirstOrDefault(f => SiteValidation.AsString(f["id"]) == id);
            byte[]? bytes = null;
            if (id != null) input.CustomFonts.TryGetValue(id, out bytes);
            if (font == null || bytes == null)
            {
                if (id != null)
                {
                    warnings.Add(ThemeWarning.Of("font_not_exported", $"the font \"{id}\" of the site is gone, its text uses a standard font", ("font", id)));
                    tokens[key] = key == "fontBody" ? "humanist" : "classic";
                }
                continue;
            }
            var family = SiteValidation.AsString(font["family"]) ?? "";
            var path = $"fonts/site-{id}.woff2";
            if (!files.ContainsKey(path))
            {
                files[path] = bytes;
                var weight = font["weight"] is JsonValue wv ? wv.ToJsonString().Trim('"') : "400";
                packageFonts.Add(new JsonObject { ["family"] = family, ["file"] = path, ["weight"] = weight, ["style"] = "normal" });
                warnings.Add(ThemeWarning.Of("font_included", $"This theme includes the font {family}. Make sure its licence allows redistribution before you share the package.", ("font", family)));
                if (!string.IsNullOrEmpty(input.Licence)) files[$"licenses/site-{id}.txt"] = Utf8(input.Licence.Length > 60000 ? input.Licence[..60000] : input.Licence);
            }
            families[key] = family;
            tokens[key] = key == "fontBody" ? "humanist" : "classic";
        }
        string? fontCss = null;
        if (families.Count > 0)
        {
            static string Q(string family) => $"\"{family.Replace("\"", "").Replace("\\", "")}\"";
            var css = new StringBuilder(":root {\n");
            if (families.TryGetValue("fontBody", out var body)) css.Append($"  --qs-font-body: {Q(body)}, system-ui, sans-serif;\n");
            if (families.TryGetValue("fontHeading", out var heading)) css.Append($"  --qs-font-heading: {Q(heading)}, system-ui, sans-serif;\n");
            css.Append("}\n");
            fontCss = css.ToString();
            files["css/site-fonts.css"] = Utf8(fontCss);
        }
        tokens.Remove("fonts");

        var current = input.CurrentManifest;
        var manifest = new JsonObject
        {
            ["api"] = 1, ["id"] = input.Id, ["name"] = input.Name, ["version"] = input.Version, ["author"] = input.Author, ["description"] = input.Description,
        };
        if (SiteValidation.AsString(current?["license"]) is { Length: > 0 } license) manifest["license"] = license;
        manifest["engine"] = input.EngineRange;
        manifest["tokens"] = tokens;
        if (current?["schemes"] is JsonArray schemes) manifest["schemes"] = schemes.DeepClone();
        if (current?["fonts"] is JsonArray || packageFonts.Count > 0)
        {
            var all = new JsonArray();
            foreach (var f in (current?["fonts"] as JsonArray) ?? []) all.Add(f?.DeepClone());
            foreach (var f in packageFonts.ToList()) all.Add(f?.DeepClone());
            manifest["fonts"] = all;
        }
        if (current?["css"] is JsonArray || fontCss != null)
        {
            var all = new JsonArray();
            foreach (var f in (current?["css"] as JsonArray) ?? []) all.Add(f?.DeepClone());
            if (fontCss != null) all.Add("css/site-fonts.css");
            manifest["css"] = all;
        }
        if (current?["js"] is JsonArray js) manifest["js"] = js.DeepClone();
        if (current?["blockStyles"] is JsonNode blockStyles) manifest["blockStyles"] = blockStyles.DeepClone();
        if (current?["blocks"] is JsonArray blocks)
            manifest["blocks"] = new JsonArray(blocks.Select(b =>
            {
                if (b is not JsonObject o) return b?.DeepClone();
                var copy = (JsonObject)o.DeepClone();
                copy["type"] = Renamed(SiteValidation.AsString(o["type"]) ?? "");
                return (JsonNode?)copy;
            }).ToArray());
        if (parts.Count > 0) manifest["parts"] = new JsonArray(parts.Select(p => (JsonNode?)p).ToArray());
        if (input.Pages.Count > 0) manifest["pages"] = new JsonArray(input.Pages.Select(p => (JsonNode?)p.Id).ToArray());
        if (input.Sections.Count > 0) manifest["sections"] = new JsonArray(input.Sections.Select(s => (JsonNode?)s.Id).ToArray());
        if (defaults.Count > 0) manifest["defaults"] = defaults;
        files["theme.json"] = Utf8(Text(manifest) + "\n");
        files["package.json"] = Utf8(Text(new JsonObject
        {
            ["name"] = $"site-theme-{input.Id}", ["version"] = input.Version, ["description"] = input.Description, ["keywords"] = new JsonArray("qodalis-site-theme"),
            ["qodalis"] = new JsonObject { ["kind"] = "site-theme" }, ["license"] = SiteValidation.AsString(current?["license"]) is { Length: > 0 } l ? l : "UNLICENSED",
        }) + "\n");
        if (!new[] { "screenshots/cover.png", "screenshots/cover.jpg", "screenshots/cover.webp" }.Any(files.ContainsKey)) files["screenshots/cover.png"] = CoverPng(input.Tokens);

        return (files.Select(f => ThemePackageFile.OfBytes(f.Key, f.Value)).ToList(), warnings);
    }
}

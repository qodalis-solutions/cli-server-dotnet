using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A problem of a theme package. <see cref="Path"/> is the file (<c>theme.json</c>, <c>blocks/hero.html</c>), <c>""</c> for the package as a whole; <see cref="Field"/> the field of a manifest; <see cref="Line"/> the line of a text file.</summary>
public sealed record SiteThemeIssue(string Path, string Code, string Message, string? Field = null, int? Line = null);

/// <summary>What <c>SiteBundle.theme</c> takes (the engine's <c>BundleTheme</c>), made by <see cref="SiteThemePackage.Read"/> when the package has no error.</summary>
public sealed record SiteBundleTheme(
    string Id, string Version, IReadOnlyList<string> Css, IReadOnlyList<ThemePackageFile> Js, IReadOnlyList<ThemePackageFile> Files,
    IReadOnlyList<JsonObject> Blocks, JsonObject BlockStyles, JsonArray? Fonts);

/// <summary>The result of reading a package: the manifest as written (null when <c>theme.json</c> is missing or not an object), the errors and warnings, the bundle theme (null when there are errors).</summary>
public sealed record SiteThemePackageResult(JsonObject? Manifest, IReadOnlyList<SiteThemeIssue> Errors, IReadOnlyList<SiteThemeIssue> Warnings, SiteBundleTheme? Theme);

/// <summary>
/// Reads a theme package (the files of a folder or a zip, in memory) and checks all of it (port of the engine's <c>readThemePackage</c> and <c>checkBlockPack</c>, without the renderer; the vectors are
/// <c>vectors/site-theme/packages.json</c> and <c>packs.json</c>). The checks are the contract of the three servers; the codes are stable. Nothing is thrown for a bad package: it is <c>errors</c>.
/// The files are read by <see cref="SiteThemeZip"/>, the text files, SVGs, stylesheets, templates and documents go through <see cref="SiteSvgCheck"/>, <see cref="SiteCssCheck"/>,
/// <see cref="SiteBlockTemplate"/> and <see cref="SiteDocuments.Validate"/>.
/// </summary>
public static partial class SiteThemePackage
{
    private const int DocBytes = 64 * 1024;
    private static readonly Regex Semver = new(@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex ThemeId = new(@"^[a-z][a-z0-9-]{1,39}\z", RegexOptions.CultureInvariant);
    private static readonly Regex FileId = new(@"^[a-z0-9][a-z0-9-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex DocPath = new(@"^(?:README\.md|LICENSE|LICENSE\.md|licenses/[A-Za-z0-9][A-Za-z0-9._-]{0,59}\.txt)\z", RegexOptions.CultureInvariant);
    private static readonly (string Kind, Regex Pattern)[] PathRules =
    [
        ("package", new Regex(@"^package\.json\z", RegexOptions.CultureInvariant)),
        ("manifest", new Regex(@"^theme\.json\z", RegexOptions.CultureInvariant)),
        ("screenshot", new Regex(@"^screenshots/[a-z0-9._-]+\.(?:png|jpe?g|webp)\z", RegexOptions.CultureInvariant)),
        ("font", new Regex(@"^fonts/[a-z0-9._-]+\.woff2\z", RegexOptions.CultureInvariant)),
        ("asset", new Regex(@"^assets/(?:[a-z0-9._-]+/){0,3}[a-z0-9._-]+\.(?:png|jpe?g|gif|webp|avif|svg|ico)\z", RegexOptions.CultureInvariant)),
        ("css", new Regex(@"^css/[a-z0-9._-]+\.css\z", RegexOptions.CultureInvariant)),
        ("js", new Regex(@"^js/[a-z0-9._-]+\.js\z", RegexOptions.CultureInvariant)),
        ("block", new Regex(@"^blocks/[a-z][a-z0-9-]{0,39}\.html\z", RegexOptions.CultureInvariant)),
        ("part", new Regex(@"^parts/[a-z0-9][a-z0-9-]{0,63}\.json\z", RegexOptions.CultureInvariant)),
        ("page", new Regex(@"^pages/[a-z0-9][a-z0-9-]{0,63}\.json\z", RegexOptions.CultureInvariant)),
        ("section", new Regex(@"^sections/[a-z0-9][a-z0-9-]{0,63}\.json\z", RegexOptions.CultureInvariant)),
        ("doc", DocPath),
    ];
    private static readonly HashSet<string> TextKinds = new(StringComparer.Ordinal) { "package", "manifest", "css", "js", "block", "part", "page", "section", "doc" };
    private static readonly string[] ManifestKeys = ["api", "id", "name", "version", "author", "description", "license", "homepage", "demo", "engine", "tokens", "schemes", "fonts", "css", "js", "blockStyles", "blocks", "parts", "pages", "sections", "defaults"];
    private static readonly Regex PathChars = new(@"^[a-z0-9._/-]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex NpmName = new(@"^(?:@[a-z0-9~-][a-z0-9._~-]*/)?[a-z0-9~-][a-z0-9._~-]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex Https = new("^https://[^" + SiteJsText.WsChars + "/?#]+(?:[/?#]" + SiteJsText.NotWs + @"*)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex EngineRange = new(@"^[0-9A-Za-z.^~<>=| *-]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex Family = new(@"^[A-Za-z0-9 ._-]{1,40}\z", RegexOptions.CultureInvariant);
    private static readonly Regex FontWeight = new(@"^[1-9]00(?: [1-9]00)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Slug = new(@"^[a-z0-9][a-z0-9-]{0,62}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Cover = new(@"^screenshots/cover\.(?:png|jpe?g|webp)\z", RegexOptions.CultureInvariant);
    private static readonly Regex ColorPattern = new(@"^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6})\z", RegexOptions.CultureInvariant);
    private static readonly Regex HexColorNames = new(@"^[0-9a-f]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex ControlChars = new(@"[\u0000-\u0008\u000b\u000e-\u001f\u007f]", RegexOptions.CultureInvariant);
    private static readonly Regex RouteChars = new(@"^/[A-Za-z0-9._~/-]{0,200}\z", RegexOptions.CultureInvariant);
    private static readonly Regex TemplatePath = new(@"^blocks/[a-z][a-z0-9-]{0,39}\.html\z", RegexOptions.CultureInvariant);
    public const string MediaAltSuffix = "Alt";
    public const int MediaAltMax = 300;

    /// <summary>Why a path cannot be a path of a package, or null.</summary>
    public static string? PathProblem(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "The path is empty.";
        if (path.Length > PathLength) return $"The path has more than {PathLength} characters.";
        if (!PathChars.IsMatch(path)) return "A path has only a-z, 0-9, ., _, - and /.";
        if (path.StartsWith('/') || path.EndsWith('/') || path.Contains("//")) return "A path is relative and has no empty part.";
        if (path.Split('/').Any(s => s is "." or ".." || s.StartsWith('.'))) return "A path has no \".\", \"..\" or hidden part.";
        return null;
    }

    private static string AsciiFold(string p) => string.Create(p.Length, p, static (span, src) =>
    {
        for (var i = 0; i < src.Length; i++) span[i] = src[i] is >= 'A' and <= 'Z' ? (char)(src[i] + 32) : src[i];
    });

    /// <summary>
    /// Paths that name one file for a reader that folds ASCII case (<c>A</c>..<c>Z</c> to <c>a</c>..<c>z</c>, nothing else: paths are ASCII), or that sit below a
    /// path that is a file. Checked for the whole list, so the order does not matter; the issue is on the later path (same name) or on the path below the file.
    /// </summary>
    private static List<(string Path, string Code, string Message)> TreeProblems(IEnumerable<string> paths)
    {
        var output = new List<(string, string, string)>();
        var byFold = new Dictionary<string, string>(StringComparer.Ordinal);
        var unique = new List<string>();
        foreach (var p in paths)
        {
            var key = AsciiFold(p);
            if (byFold.TryGetValue(key, out var earlier)) output.Add((p, "duplicate_path", $"{p} and {earlier} are the same name when case is ignored."));
            else
            {
                byFold[key] = p;
                unique.Add(p);
            }
        }
        foreach (var p in unique)
        {
            var parts = AsciiFold(p).Split('/');
            for (var i = 1; i < parts.Length; i++)
            {
                if (byFold.TryGetValue(string.Join('/', parts.Take(i)), out var file))
                {
                    output.Add((p, "path_conflict", $"{p} is inside {file}, which is a file."));
                    break;
                }
            }
        }
        return output;
    }

    private static string? KindOf(string path)
    {
        foreach (var (kind, pattern) in PathRules) if (pattern.IsMatch(path)) return kind;
        return null;
    }

    private static bool Magic(string ext, byte[] b) => ext switch
    {
        "png" => b.Length > 24 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4e && b[3] == 0x47 && b[4] == 0x0d && b[5] == 0x0a && b[6] == 0x1a && b[7] == 0x0a,
        "jpg" => b.Length > 4 && b[0] == 0xff && b[1] == 0xd8 && b[2] == 0xff,
        "gif" => b.Length > 6 && b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x38,
        "webp" => b.Length > 30 && b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46 && b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50,
        "avif" => b.Length > 12 && b[4] == 0x66 && b[5] == 0x74 && b[6] == 0x79 && b[7] == 0x70,
        "ico" => b.Length > 6 && b[0] == 0 && b[1] == 0 && b[2] == 1 && b[3] == 0,
        "woff2" => b.Length > 4 && b[0] == 0x77 && b[1] == 0x4f && b[2] == 0x46 && b[3] == 0x32,
        _ => true,
    };

    private static bool HasMagic(string ext) => ext is "png" or "jpg" or "gif" or "webp" or "avif" or "ico" or "woff2";

    /// <summary>The width and height of a png, jpeg or webp image, or null.</summary>
    public static (long Width, long Height)? ImageSize(byte[] b)
    {
        long U32(int o) => ((long)b[o] << 24) | ((long)b[o + 1] << 16) | ((long)b[o + 2] << 8) | b[o + 3];
        if (Magic("png", b)) return (U32(16), U32(20));
        if (Magic("jpg", b))
        {
            var p = 2;
            while (p + 9 < b.Length)
            {
                if (b[p] != 0xff) { p++; continue; }
                var marker = b[p + 1];
                if (marker == 0xff) { p++; continue; }
                if (marker >= 0xc0 && marker <= 0xcf && marker != 0xc4 && marker != 0xc8 && marker != 0xcc) return ((b[p + 7] << 8) | b[p + 8], (b[p + 5] << 8) | b[p + 6]);
                if (marker == 0xd8 || (marker >= 0xd0 && marker <= 0xd7) || marker == 0x01) { p += 2; continue; }
                p += 2 + ((b[p + 2] << 8) | b[p + 3]);
            }
            return null;
        }
        if (Magic("webp", b))
        {
            var tag = new string(new[] { (char)b[12], (char)b[13], (char)b[14], (char)b[15] });
            if (tag == "VP8 " && b.Length > 30) return ((b[26] | (b[27] << 8)) & 0x3fff, (b[28] | (b[29] << 8)) & 0x3fff);
            if (tag == "VP8L" && b.Length > 25) return (1 + (b[21] | ((b[22] & 0x3f) << 8)), 1 + ((b[22] >> 6) | (b[23] << 2) | ((b[24] & 0x0f) << 10)));
            if (tag == "VP8X" && b.Length > 30) return (1 + (b[24] | (b[25] << 8) | (b[26] << 16)), 1 + (b[27] | (b[28] << 8) | (b[29] << 16)));
        }
        return null;
    }

    private sealed class Report
    {
        public List<SiteThemeIssue> Errors { get; } = [];
        public List<SiteThemeIssue> Warnings { get; } = [];
        public void Err(string path, string code, string message, string? field = null, int? line = null) => Errors.Add(new SiteThemeIssue(path, code, message, field, line));
        public void Warn(string path, string code, string message, string? field = null, int? line = null) => Warnings.Add(new SiteThemeIssue(path, code, message, field, line));
    }

    private sealed record Entry(ThemePackageFile File, string Kind, long Size);

    private static string? Decode(ThemePackageFile f)
    {
        if (f.Text != null) return f.Text.Length > 0 && f.Text[0] == '\uFEFF' ? f.Text[1..] : f.Text;
        try
        {
            var t = new UTF8Encoding(false, true).GetString(f.Bytes!);
            return t.Length > 0 && t[0] == '\uFEFF' ? t[1..] : t;
        }
        catch (ArgumentException) { return null; }
    }

    /// <summary>The checks every file of a theme package or of a block pack gets: text files are UTF-8 without control characters, an SVG passes the allow-list, a binary file has the magic bytes of its type. Returns the text of a text file.</summary>
    private static string? CheckFileContent(Report r, string path, string kind, ThemePackageFile content)
    {
        if (TextKinds.Contains(kind) || (kind == "asset" && path.EndsWith(".svg", StringComparison.Ordinal)))
        {
            var t = Decode(content);
            if (t == null) { r.Err(path, "invalid_encoding", "The file is not valid UTF-8 text."); return null; }
            if (ControlChars.IsMatch(t)) { r.Err(path, "invalid_character", "The file holds a control character."); return null; }
            if (kind == "asset")
            {
                var bad = SiteSvgCheck.Problem(t);
                if (bad != null) r.Err(path, "unsafe_svg", $"{bad}.");
            }
            return t;
        }
        if (content.Bytes == null) { r.Err(path, "invalid_file", "An image or a font is given as bytes."); return null; }
        var ext = path[(path.LastIndexOf('.') + 1)..];
        var key = ext == "jpeg" ? "jpg" : ext;
        if (HasMagic(key) && !Magic(key, content.Bytes)) r.Err(path, "invalid_file", $"The file is not a real {ext.ToUpperInvariant()} file.");
        return null;
    }

    /// <summary>The alt text of a picture of a theme document, which names its file by its package path: the field <c>image</c> has <c>imageAlt</c> next to it. <c>""</c> marks a decoration. Returns the text, or null when there is none (or it is not valid).</summary>
    public static string? PackageMediaAlt(JsonObject values, string field) =>
        values[field + MediaAltSuffix] is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is var s && SiteValidation.CodePoints(s) <= MediaAltMax && !ControlChars.IsMatch(s) ? s : null;

    private static string? Str(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
    private static bool IsTrue(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    private static SiteField Clone(SiteField f, bool relax) => new()
    {
        Name = f.Name, Label = f.Label, Type = f.Type, Required = relax ? false : f.Required, MaxLength = f.MaxLength, Min = f.Min, Max = f.Max, Options = f.Options,
        ItemFields = f.ItemFields?.Select(x => Relax(x)).ToList(), MaxItems = f.MaxItems, Default = f.Default, Tokens = f.Tokens, CollectionFrom = f.CollectionFrom, FieldTypes = f.FieldTypes,
        RequiredWhen = relax ? null : f.RequiredWhen, Table = f.Table, Deprecated = f.Deprecated,
    };

    private static SiteField Relax(SiteField f)
    {
        if (f.Type is "form" or "collection" or "datafield" or "menu" or "part") return Clone(f, true);
        return f.ItemFields != null ? Clone(f, false) : f;
    }

    /// <summary>Documents of a theme leave out what only a site can know: the form, collection, menu and part fields are not required.</summary>
    private static SiteCatalog Relaxed(SiteCatalog cat) => cat.WithBlocks(cat.Blocks.Select(b => new SiteBlockDefinition
    {
        Type = b.Type, Title = b.Title, Container = b.Container, AllowedChildren = b.AllowedChildren, ItemPageOnly = b.ItemPageOnly, Styles = b.Styles, Fields = b.Fields.Select(Relax).ToList(),
    }).ToList());

    private static readonly Regex SiteTextName = new(@"^[a-z][a-z0-9_]{0,39}\z", RegexOptions.CultureInvariant);

    /// <summary>A value that binds a text of the site: <c>{ "bind": { "text": "&lt;name&gt;" } }</c> and nothing else (the engine's <c>textBinding</c>).</summary>
    private static bool IsTextBinding(JsonNode? v) =>
        v is JsonObject o && o.Count == 1 && o["bind"] is JsonObject b && b.Count == 1 && Str(b["text"]) is { } name && SiteTextName.IsMatch(name);

    /// <summary>Puts a placeholder text where a text of a block is bound to a text of the site, so the validator reads the field as the text it would show.</summary>
    private static void ReplaceTextBindings(JsonArray blocks, SiteCatalog cat)
    {
        void Fields(IReadOnlyList<SiteField> fields, JsonObject values)
        {
            foreach (var f in fields)
            {
                if (f.Type is "string" or "text" or "markdown" && IsTextBinding(values[f.Name])) values[f.Name] = "x";
                else if (f.Type == "list" && values[f.Name] is JsonArray rows && f.ItemFields != null)
                    foreach (var item in rows.OfType<JsonObject>()) Fields(f.ItemFields, item);
            }
        }
        foreach (var b in blocks.OfType<JsonObject>())
        {
            if (Str(b["type"]) is { } t && cat.Find(t) is { } def && b["settings"] is JsonObject settings) Fields(def.Fields, settings);
            if (b["children"] is JsonArray children) ReplaceTextBindings(children, cat);
        }
    }

    /// <summary>A document file (<c>document</c> or <c>blocks</c>) checked against the catalogue the package gives; errors are written to <paramref name="r"/>.</summary>
    private static void CheckDocument(Report r, string path, string field, JsonNode? doc, SiteCatalog cat, HashSet<string> pageIds, HashSet<string> assets, string? part = null)
    {
        // A binding to a text of a site is a value the engine's validator takes for text; this validator does not know it, and the package rule below refuses it anyway (text_in_theme), so it is read as text here
        var checkedDoc = doc?.DeepClone();
        if (checkedDoc is JsonObject copy && copy["blocks"] is JsonArray copyBlocks) ReplaceTextBindings(copyBlocks, cat);
        foreach (var e in SiteDocuments.Validate(checkedDoc, cat, null, part == null ? null : SitePageContext.OfPart(part)))
            r.Err(path, e.Code, e.Message, $"{field}{(e.Path != "" ? "." + e.Path : "")}");
        var blocks = doc is JsonObject d && d["blocks"] is JsonArray a ? a : [];
        void CheckMedia(JsonNode? value, string at)
        {
            if (Str(value) is { Length: > 0 } s && !assets.Contains(s))
                r.Err(path, "unknown_media", $"The image \"{(s.Length > 60 ? s[..60] : s)}\" is not a file in assets/ of the package: images in a theme's documents are named by their package path.", at);
        }
        void WalkFields(IReadOnlyList<SiteField> fields, JsonObject values, string at)
        {
            foreach (var f in fields)
            {
                var v = values[f.Name];
                if (f.Type == "media")
                {
                    CheckMedia(v, $"{at}.{f.Name}");
                    if (Str(v) is { Length: > 0 } sv && assets.Contains(sv))
                    {
                        if (!values.ContainsKey(f.Name + MediaAltSuffix))
                            r.Warn(path, "missing_alt", $"The picture {sv} has no alt text: write {f.Name}{MediaAltSuffix} next to {f.Name} (an empty text, \"\", marks the picture as decoration).", $"{at}.{f.Name}{MediaAltSuffix}");
                        else if (PackageMediaAlt(values, f.Name) == null)
                            r.Err(path, "invalid_alt", $"{f.Name}{MediaAltSuffix} is the alt text of the picture: text of at most {MediaAltMax} characters, without control characters (\"\" for a decoration).", $"{at}.{f.Name}{MediaAltSuffix}");
                    }
                }
                else if (f.Type == "link" && v is JsonObject lo && Str(lo["type"]) == "page" && Str(lo["pageId"]) is { } pid && !pageIds.Contains(pid))
                    r.Err(path, "unknown_page", $"The link goes to the page \"{pid}\", which is not a page of the package.", $"{at}.{f.Name}");
                else if (f.Type == "link" && v is JsonObject ao && Str(ao["type"]) == "action" && (ao.ContainsKey("actionId") || Str(ao["placeholder"]) == null))
                    r.Err(path, "action_in_theme", "A theme carries no action: a button that does something is { \"type\": \"action\", \"placeholder\": \"<name>\" } and stays disabled until the owner of a site binds an action to it.", $"{at}.{f.Name}");
                else if (f.Type is "string" or "text" or "markdown" && IsTextBinding(v))
                    r.Err(path, "text_in_theme", "A theme carries no binding to a text of a site: it cannot know which texts a site has, and could publish one the owner kept for internal use. Write the text in the document.", $"{at}.{f.Name}");
                else if (f.Type == "list" && v is JsonArray rows && f.ItemFields != null)
                    for (var i = 0; i < rows.Count; i++)
                        if (rows[i] is JsonObject item) WalkFields(f.ItemFields, item, $"{at}.{f.Name}[{i}]");
            }
        }
        void Walk(JsonArray list, string at)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] is not JsonObject b) continue;
                var here = $"{at}[{i}]";
                var def = Str(b["type"]) is { } t ? cat.Find(t) : null;
                if (def == null && Str(b["type"]) is { } bt && SiteThemeBlocks.OwnType.IsMatch(bt))
                    r.Warn(path, "foreign_block", $"The block type {bt} is not provided by this package: a site without it shows a placeholder.", $"{here}.type");
                if (def != null && b["settings"] is JsonObject settings) WalkFields(def.Fields, settings, $"{here}.settings");
                if (b["style"] is JsonObject style && style["base"] is JsonObject sb) CheckMedia(sb["backgroundImage"], $"{here}.style.base.backgroundImage");
                if (b["children"] is JsonArray children) Walk(children, $"{here}.children");
            }
        }
        Walk(blocks, $"{field}.blocks");
    }

    private static double Channel(double v)
    {
        var s = v / 255;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    private static int[]? ParseColor(string c)
    {
        if (!ColorPattern.IsMatch(c)) return null;
        var h = c[1..].ToLowerInvariant();
        if (h.Length == 3) h = $"{h[0]}{h[0]}{h[1]}{h[1]}{h[2]}{h[2]}";
        return [Convert.ToInt32(h[..2], 16), Convert.ToInt32(h[2..4], 16), Convert.ToInt32(h[4..6], 16)];
    }

    /// <summary>The WCAG contrast ratio of two <c>#rgb</c> / <c>#rrggbb</c> colours (1 to 21; 1 when a colour is invalid).</summary>
    public static double ContrastRatio(string a, string b)
    {
        var x = ParseColor(a);
        var y = ParseColor(b);
        if (x == null || y == null) return 1;
        double Lum(int[] c) => 0.2126 * Channel(c[0]) + 0.7152 * Channel(c[1]) + 0.0722 * Channel(c[2]);
        var l1 = Lum(x);
        var l2 = Lum(y);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    private static void CheckContrast(Report r, JsonObject tokens, string field)
    {
        var sets = new List<(string At, JsonNode? Palette)> { ($"{field}.colors", tokens["colors"]) };
        if (Str(tokens["darkMode"]) != "off" || Str(tokens["scheme"]) == "dark") sets.Add(($"{field}.darkColors", tokens["darkColors"]));
        foreach (var (at, p) in sets)
            foreach (var (fg, bg) in new[] { ("text", "background"), ("muted", "background"), ("primaryText", "primary") })
                if (p is JsonObject po && Str(po[fg]) is { } fv && Str(po[bg]) is { } bv && ContrastRatio(fv, bv) < 4.5)
                    r.Warn("theme.json", "low_contrast", $"{fg} on {bg} has a contrast of {ContrastRatio(fv, bv).ToString("0.00", CultureInfo.InvariantCulture)}:1; WCAG AA asks for 4.5:1.", $"{at}.{fg}");
    }

    private static string? Text(JsonObject o, string k, Report r, string path, int max, bool required = false, string? field = null)
    {
        var v = o[k];
        var f = field ?? k;
        if (v == null || Str(v) == "")
        {
            if (required) r.Err(path, "required", $"{k} is required.", f);
            return null;
        }
        if (Str(v) is not { } s) { r.Err(path, "invalid_type", $"{k} must be text.", f); return null; }
        if (SiteValidation.CodePoints(s) > max) { r.Err(path, "too_long", $"{k} has at most {max} characters.", f); return null; }
        return s;
    }

    private static int Cmp(string a, string b) => string.CompareOrdinal(a, b);

    /// <summary>Reads and checks a theme package. <paramref name="packedSize"/> is the size of the archive the files came from (20 MB at most).</summary>
    public static SiteThemePackageResult Read(IReadOnlyList<ThemePackageFile> input, long? packedSize = null)
    {
        var r = new Report();
        SiteThemePackageResult Result(JsonObject? manifest, SiteBundleTheme? theme = null) => new(manifest, r.Errors, r.Warnings, r.Errors.Count == 0 ? theme : null);
        if (packedSize > PackedBytes) r.Err("", "package_too_large", "A package is at most 20 MB packed.");
        if (input.Count > MaxFiles)
        {
            r.Err("", "too_many_files", $"A package has at most {MaxFiles} files.");
            return Result(null);
        }
        // ---- the file list
        var files = new Dictionary<string, Entry>(StringComparer.Ordinal);
        long total = 0;
        foreach (var f in input)
        {
            var path = f.Path;
            var isDoc = DocPath.IsMatch(path);
            var bad = isDoc ? null : PathProblem(path);
            if (bad != null) { r.Err(path.Length > 80 ? path[..80] : path, "invalid_path", bad); continue; }
            if (files.ContainsKey(path)) { r.Err(path, "duplicate_path", "The package has this file twice."); continue; }
            var kind = KindOf(path);
            if (kind == null)
            {
                r.Err(path, "unknown_file", "This file is not part of a theme package: only package.json, theme.json, screenshots/, fonts/, assets/, css/, js/, blocks/, parts/, pages/ and sections/ are allowed, besides README.md, LICENSE, LICENSE.md and licenses/*.txt.");
                continue;
            }
            var size = f.Size;
            total += size;
            var limit = kind == "doc" ? DocBytes : kind is "css" or "js" ? TextFileBytes : FileBytes;
            if (size > limit)
                r.Err(path, "file_too_large", $"A {(kind == "doc" ? "README, LICENSE or licence text is at most 64 KB" : kind is "css" or "js" ? "stylesheet or script is at most 512 KB" : "file is at most 5 MB")}.");
            files[path] = new Entry(f, kind, size);
        }
        if (total > UnpackedBytes) r.Err("", "package_too_large", "A package is at most 40 MB unpacked.");
        foreach (var (path, code, message) in TreeProblems(files.Keys))
        {
            r.Err(path, code, message);
            files.Remove(path);
        }
        List<string> Kinds(string k) => files.Where(e => e.Value.Kind == k).Select(e => e.Key).Order(StringComparer.Ordinal).ToList();
        if (Kinds("css").Count > MaxCss) r.Err("css", "too_many_css", $"A package has at most {MaxCss} stylesheets.");
        if (Kinds("js").Count > MaxJs) r.Err("js", "too_many_js", $"A package has at most {MaxJs} scripts.");

        // ---- text files, and what a binary file must look like
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, e) in files.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var t = CheckFileContent(r, path, e.Kind, e.File);
            if (t != null) texts[path] = t;
        }

        // ---- package.json and theme.json
        JsonObject? ReadJson(string path)
        {
            if (!texts.TryGetValue(path, out var t))
            {
                if (!files.ContainsKey(path)) r.Err(path, "missing_file", $"The package has no {path}.");
                return null;
            }
            try
            {
                if (SiteDocuments.Parse(t) is JsonObject o) return o;
                r.Err(path, "invalid_json", "The file must hold a JSON object.");
                return null;
            }
            catch (JsonException e)
            {
                var m = e.Message;
                r.Err(path, "invalid_json", $"The file is not valid JSON: {(m.Length > 120 ? m[..120] : m)}");
                return null;
            }
        }
        var pkg = ReadJson("package.json");
        var m = ReadJson("theme.json");
        if (pkg != null)
        {
            Text(pkg, "name", r, "package.json", 214, true);
            if (Str(pkg["name"]) is { } name && !NpmName.IsMatch(name)) r.Err("package.json", "invalid_name", "The npm package name is not valid.", "name");
            if (Str(pkg["version"]) is not { } pv || !Semver.IsMatch(pv)) r.Err("package.json", "invalid_version", "version must be a semantic version (1.2.3).", "version");
            if (pkg["qodalis"] is not JsonObject q || Str(q["kind"]) != "site-theme") r.Err("package.json", "invalid_kind", "package.json needs \"qodalis\": { \"kind\": \"site-theme\" }.", "qodalis.kind");
            if (pkg["keywords"] is not JsonArray kw || !kw.Any(x => Str(x) == "qodalis-site-theme"))
                r.Warn("package.json", "missing_keyword", "Add the keyword \"qodalis-site-theme\" so the Plugin store finds the theme.", "keywords");
        }
        if (m == null)
        {
            if (!files.ContainsKey("screenshots/cover.png") && !files.ContainsKey("screenshots/cover.jpg") && !files.ContainsKey("screenshots/cover.webp"))
                r.Err("screenshots/cover.png", "missing_cover", "A theme needs a cover screenshot (screenshots/cover.png, .jpg or .webp, 1600x1000).");
            return Result(null);
        }
        foreach (var k in m.Select(p => p.Key))
            if (!ManifestKeys.Contains(k)) r.Warn("theme.json", "unknown_key", $"\"{k}\" is not a field of theme.json and is ignored.", k);
        const string MJ = "theme.json";
        var api = m["api"];
        var apiNumber = SiteThemeBlocks.Number(api);
        if (apiNumber != 1)
        {
            if (apiNumber is { } an && an == Math.Floor(an) && an > 1) r.Err(MJ, "unsupported_api", $"This theme is written for site theme api {an.ToString("0", CultureInfo.InvariantCulture)}; this engine reads api 1.", "api");
            else r.Err(MJ, "invalid_api", "api must be 1.", "api");
        }
        var id = Text(m, "id", r, MJ, 40, true);
        if (id != null && !ThemeId.IsMatch(id)) r.Err(MJ, "invalid_id", "The theme id has 2 to 40 characters of a-z, 0-9 and -, and starts with a letter.", "id");
        else if (id == "base") r.Err(MJ, "reserved_id", "\"base\" is the built-in theme and cannot be a package id.", "id");
        Text(m, "name", r, MJ, 60, true);
        var version = Text(m, "version", r, MJ, 64, true);
        if (version != null && !Semver.IsMatch(version)) r.Err(MJ, "invalid_version", "version must be a semantic version (1.2.3).", "version");
        else if (version != null && pkg != null && Str(pkg["version"]) is { } pkgVersion && pkgVersion != version)
            r.Err(MJ, "version_mismatch", $"theme.json says {version} and package.json says {pkgVersion}.", "version");
        Text(m, "author", r, MJ, 80, true);
        Text(m, "description", r, MJ, 500, true);
        Text(m, "license", r, MJ, 40);
        foreach (var k in new[] { "homepage", "demo" })
        {
            var v = Text(m, k, r, MJ, 300);
            if (v != null && !Https.IsMatch(v)) r.Err(MJ, "invalid_url", $"{k} must be an https address.", k);
        }
        var engine = Text(m, "engine", r, MJ, 64, true);
        if (engine != null && !EngineRange.IsMatch(engine)) r.Err(MJ, "invalid_engine", "engine is a version range like ^3.1.0.", "engine");

        // tokens and schemes
        var tokens = m["tokens"] as JsonObject;
        if (tokens == null) r.Err(MJ, "required", "tokens is required: the complete theme of the site builder.", "tokens");
        else
        {
            foreach (var e in SiteTheme.Validate(tokens)) r.Err(MJ, e.Code, e.Message, $"tokens{(e.Path != "" ? "." + e.Path : "")}");
            if (tokens["fonts"] is JsonObject tf && tf["custom"] is JsonArray custom && custom.Count > 0)
                r.Err(MJ, "invalid_tokens", "A theme lists its fonts in \"fonts\", not in tokens.fonts.custom (those are media of a site).", "tokens.fonts.custom");
            CheckContrast(r, tokens, "tokens");
        }
        if (m.ContainsKey("schemes"))
        {
            var raw = m["schemes"];
            if (raw is not JsonArray schemes || schemes.Count > 12) r.Err(MJ, "invalid_scheme", "schemes is a list of at most 12 colour variations.", "schemes");
            else
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < schemes.Count; i++)
                {
                    var at = $"schemes[{i}]";
                    if (schemes[i] is not JsonObject s || Str(s["id"]) is not { } sid || !SiteThemeBlocks.StyleId.IsMatch(sid) || Str(s["name"]) is not { Length: > 0 } sname || SiteValidation.CodePoints(sname) > 40 || s["tokens"] is not JsonObject st)
                        r.Err(MJ, "invalid_scheme", "A scheme is { id, name, tokens } (id a-z, 0-9, -).", at);
                    else if (!seen.Add(sid)) r.Err(MJ, "duplicate_id", $"The scheme id \"{sid}\" is used twice.", $"{at}.id");
                    else if (tokens != null)
                    {
                        var merged = (JsonObject)tokens.DeepClone();
                        foreach (var (key, value) in st) merged[key] = value?.DeepClone();
                        foreach (var e in SiteTheme.Validate(merged)) r.Err(MJ, e.Code, e.Message, $"{at}.tokens{(e.Path != "" ? "." + e.Path : "")}");
                        CheckContrast(r, merged, $"{at}.tokens");
                    }
                }
            }
        }

        // files named by the manifest
        List<string> List(string k, string kind, int max, string dir)
        {
            if (!m.ContainsKey(k)) return [];
            var v = m[k];
            if (v is not JsonArray arr || arr.Count > max) { r.Err(MJ, "invalid_type", $"{k} is a list of at most {max} paths.", k); return []; }
            var output = new List<string>();
            for (var i = 0; i < arr.Count; i++)
            {
                var at = $"{k}[{i}]";
                if (Str(arr[i]) is not { } p || (kind != "css" && kind != "js" && !FileId.IsMatch(p))) r.Err(MJ, "invalid_path", $"{k} names files of {dir}.", at);
                else
                {
                    var path = kind is "css" or "js" ? p : $"{dir}{p}.json";
                    if (!files.TryGetValue(path, out var entry)) r.Err(MJ, "missing_file", $"{path} is not in the package.", at);
                    else if (entry.Kind != kind) r.Err(MJ, "wrong_file_type", $"{path} is not a {kind} file.", at);
                    else if (output.Contains(path)) r.Err(MJ, "duplicate_path", $"{path} is listed twice.", at);
                    else output.Add(path);
                }
            }
            return output;
        }
        var cssFiles = List("css", "css", MaxCss, "css/");
        var jsFiles = List("js", "js", MaxJs, "js/");
        var partIds = List("parts", "part", 40, "parts/");
        var pageIds = List("pages", "page", 60, "pages/");
        var sectionIds = List("sections", "section", 80, "sections/");
        static string IdOf(string p) => p[(p.LastIndexOf('/') + 1)..^5];
        foreach (var (k, kind) in new[] { ("css", "css"), ("js", "js"), ("parts", "part"), ("pages", "page"), ("sections", "section") })
        {
            var listed = k switch { "css" => cssFiles, "js" => jsFiles, "parts" => partIds, "pages" => pageIds, _ => sectionIds };
            foreach (var p in Kinds(kind))
                if (!listed.Contains(p)) r.Warn(p, "unused_file", $"The file is not listed in \"{k}\" of theme.json and is not used.");
        }

        // fonts
        var fonts = new JsonArray();
        if (m.ContainsKey("fonts"))
        {
            if (m["fonts"] is not JsonArray fa || fa.Count > 16) r.Err(MJ, "invalid_font", "fonts is a list of at most 16 fonts.", "fonts");
            else
                for (var i = 0; i < fa.Count; i++)
                {
                    var at = $"fonts[{i}]";
                    if (fa[i] is not JsonObject f || Str(f["family"]) is not { } fam || !Family.IsMatch(fam) || Str(f["weight"]) is not { } fw || !FontWeight.IsMatch(fw) || (Str(f["style"]) != "normal" && Str(f["style"]) != "italic") || Str(f["file"]) is null)
                        r.Err(MJ, "invalid_font", "A font is { family (A-Z a-z 0-9 space . _ -), file, weight (\"400\" or \"300 700\"), style }.", at);
                    else if (!files.TryGetValue(Str(f["file"])!, out var fe) || fe.Kind != "font")
                        r.Err(MJ, "missing_file", $"{Str(f["file"])} is not a font file (fonts/<name>.woff2) of the package.", $"{at}.file");
                    else fonts.Add(new JsonObject { ["family"] = fam, ["file"] = Str(f["file"]), ["weight"] = fw, ["style"] = Str(f["style"]) });
                }
        }
        var assetPaths = new HashSet<string>(Kinds("asset"), StringComparer.Ordinal);

        // own blocks
        var blocks = new List<JsonObject>();
        var blockTypes = new HashSet<string>(StringComparer.Ordinal);
        if (m.ContainsKey("blocks"))
        {
            if (m["blocks"] is not JsonArray ba || ba.Count > SiteThemeBlocks.MaxBlocksPerPackage) r.Err(MJ, "invalid_block", $"blocks is a list of at most {SiteThemeBlocks.MaxBlocksPerPackage} blocks.", "blocks");
            else
            {
                for (var i = 0; i < ba.Count; i++)
                {
                    var at = $"blocks[{i}]";
                    if (ba[i] is not JsonObject b) { r.Err(MJ, "invalid_block", "A block must be an object.", at); continue; }
                    var type = Str(b["type"]) ?? "";
                    var tm = SiteThemeBlocks.OwnType.Match(type);
                    if (!tm.Success || tm.Groups[1].Value != id) { r.Err(MJ, "invalid_block_type", $"A block type is \"{id ?? "<theme id>"}:<name>\" (a-z, 0-9, -).", $"{at}.type"); continue; }
                    if (!blockTypes.Add(type)) { r.Err(MJ, "duplicate_block", $"The block type {type} is used twice.", $"{at}.type"); continue; }
                    Text(b, "name", r, MJ, 60, true, $"{at}.name");
                    Text(b, "category", r, MJ, 40, true, $"{at}.category");
                    Text(b, "icon", r, MJ, 40, false, $"{at}.icon");
                    Text(b, "description", r, MJ, 200, false, $"{at}.description");
                    var (fields, issues) = SiteThemeBlocks.SanitizeFields(b["fields"], $"{at}.fields");
                    foreach (var e in issues) r.Err(MJ, e.Code, e.Message, e.Path);
                    var template = Str(b["template"]) ?? "";
                    var expected = $"blocks/{tm.Groups[2].Value}.html";
                    if (template != expected) r.Err(MJ, "invalid_template_path", $"The template of {type} must be {expected}.", $"{at}.template");
                    else if (!files.ContainsKey(template)) r.Err(MJ, "missing_file", $"{template} is not in the package.", $"{at}.template");
                    else if (fields != null && texts.TryGetValue(template, out var src))
                    {
                        var c = SiteBlockTemplate.Compile(src, fields, IsTrue(b["container"]), p => assetPaths.Contains(p));
                        foreach (var e in c.Errors) r.Err(template, e.Code, e.Message, null, e.Line);
                        foreach (var e in c.Warnings) r.Warn(template, e.Code, e.Message, null, e.Line);
                    }
                    foreach (var k in new[] { "container", "needsStorage" })
                        if (b.ContainsKey(k) && !(b[k] is JsonValue bv && bv.GetValueKind() is JsonValueKind.True or JsonValueKind.False))
                            r.Err(MJ, "invalid_block", $"{k} must be true or false.", $"{at}.{k}");
                    if (fields != null)
                    {
                        var entry = new JsonObject { ["type"] = type, ["name"] = Str(b["name"]) ?? "", ["category"] = Str(b["category"]) ?? "", ["template"] = template, ["fields"] = b["fields"]!.DeepClone() };
                        if (IsTrue(b["container"])) entry["container"] = true;
                        if (Str(b["icon"]) is { } icon) entry["icon"] = icon;
                        if (Str(b["description"]) is { } desc) entry["description"] = desc;
                        blocks.Add(entry);
                    }
                }
                foreach (var p in Kinds("block"))
                    if (!blocks.Any(b => Str(b["template"]) == p)) r.Warn(p, "unused_file", "No block of theme.json uses this template.");
            }
        }
        else
            foreach (var p in Kinds("block")) r.Warn(p, "unused_file", "No block of theme.json uses this template.");

        // block styles
        var blockStyles = new JsonObject();
        if (m.ContainsKey("blockStyles"))
        {
            if (m["blockStyles"] is not JsonObject styles) r.Err(MJ, "invalid_block_style", "blockStyles maps a block type to a list of styles.", "blockStyles");
            else
                foreach (var type in styles.Select(p => p.Key).Order(StringComparer.Ordinal))
                {
                    var at = $"blockStyles.{type}";
                    var list = styles[type];
                    if (SiteCatalog.Load().Find(type) == null && !blockTypes.Contains(type)) r.Err(MJ, "unknown_block", $"{type} is neither a block of the catalogue nor an own block of this theme.", at);
                    else if (list is not JsonArray la || la.Count > SiteThemeBlocks.MaxStylesPerBlock) r.Err(MJ, "invalid_block_style", $"A block has at most {SiteThemeBlocks.MaxStylesPerBlock} styles.", at);
                    else
                    {
                        var ids = new HashSet<string>(StringComparer.Ordinal);
                        var ok = new JsonArray();
                        for (var i = 0; i < la.Count; i++)
                        {
                            if (la[i] is not JsonObject s || Str(s["id"]) is not { } sid || !SiteThemeBlocks.StyleId.IsMatch(sid) || Str(s["name"]) is not { Length: > 0 } sname || SiteValidation.CodePoints(sname) > 40 || !SiteThemeBlocks.ValidClassName(s["className"]))
                                r.Err(MJ, "invalid_block_style", "A block style is { id (a-z, 0-9, -), name, className (one to four class names) }.", $"{at}[{i}]");
                            else if (!ids.Add(sid)) r.Err(MJ, "duplicate_id", $"The style id \"{sid}\" is used twice for {type}.", $"{at}[{i}].id");
                            else ok.Add(new JsonObject { ["id"] = sid, ["name"] = sname, ["className"] = Str(s["className"]) });
                        }
                        blockStyles[type] = ok;
                    }
                }
        }

        // stylesheets
        foreach (var p in cssFiles)
            if (texts.TryGetValue(p, out var t))
                foreach (var e in SiteCssCheck.Process(t, "css", a => files.ContainsKey(a) ? $"/{a}" : null).Errors) r.Err(p, e.Code, e.Message, null, e.Line);

        // documents: parts, pages, sections
        var cat = Relaxed(SiteThemeBlocks.CatalogFor(id ?? "", blocks));
        var pageIdSet = new HashSet<string>(pageIds.Select(IdOf), StringComparer.Ordinal);
        foreach (var p in partIds)
        {
            var j = ReadJson(p);
            if (j == null) continue;
            var kind = Str(j["kind"]);
            if (kind is not ("header" or "footer" or "shared")) { r.Err(p, "invalid_part", "A part has \"kind\": \"header\", \"footer\" or \"shared\".", "kind"); continue; }
            Text(j, "name", r, p, 60, true);
            CheckDocument(r, p, "document", j["document"], cat, pageIdSet, assetPaths, kind);
        }
        foreach (var p in pageIds)
        {
            var j = ReadJson(p);
            if (j == null) continue;
            Text(j, "name", r, p, 80, true);
            Text(j, "description", r, p, 300);
            if (Str(j["slug"]) is not { } slug || !(slug == "/" || Slug.IsMatch(slug))) r.Err(p, "invalid_slug", "slug is \"/\" for the home page or a name of a-z, 0-9 and -.", "slug");
            if (j.ContainsKey("seo") && !(j["seo"] is JsonObject seo && (!seo.ContainsKey("title") || Str(seo["title"]) != null) && (!seo.ContainsKey("description") || Str(seo["description"]) != null)))
                r.Err(p, "invalid_type", "seo is { title?, description? }.", "seo");
            CheckDocument(r, p, "document", j["document"], cat, pageIdSet, assetPaths);
        }
        foreach (var p in sectionIds)
        {
            var j = ReadJson(p);
            if (j == null) continue;
            Text(j, "name", r, p, 60, true);
            Text(j, "category", r, p, 40, true);
            CheckDocument(r, p, "blocks", new JsonObject { ["version"] = 1, ["blocks"] = j["blocks"]?.DeepClone() }, cat, pageIdSet, assetPaths);
        }

        // defaults
        if (m.ContainsKey("defaults"))
        {
            if (m["defaults"] is not JsonObject defaults) r.Err(MJ, "invalid_type", "defaults is { header?, footer?, home? }.", "defaults");
            else
                foreach (var k in new[] { "header", "footer", "home" })
                {
                    if (!defaults.ContainsKey(k)) continue;
                    var at = $"defaults.{k}";
                    if (Str(defaults[k]) is not { } v) r.Err(MJ, "invalid_type", $"{k} names a {(k == "home" ? "page" : "part")} of the package.", at);
                    else if (k == "home" ? !pageIdSet.Contains(v) : !partIds.Contains($"parts/{v}.json"))
                        r.Err(MJ, k == "home" ? "unknown_page" : "unknown_part", $"\"{v}\" is not listed in {(k == "home" ? "pages" : "parts")}.", at);
                    else if (k != "home")
                    {
                        var j = ReadJson($"parts/{v}.json");
                        if (j != null && Str(j["kind"]) != k) r.Err(MJ, "wrong_part_kind", $"The part \"{v}\" is not a {k}.", at);
                    }
                }
        }

        // screenshots
        var shots = Kinds("screenshot");
        var cover = shots.FirstOrDefault(p => Cover.IsMatch(p));
        if (cover == null) r.Err("screenshots/cover.png", "missing_cover", "A theme needs a cover screenshot (screenshots/cover.png, .jpg or .webp, 1600x1000).");
        else
        {
            var c = files[cover].File;
            var size = c.Bytes == null ? null : ImageSize(c.Bytes);
            if (size == null) r.Err(cover, "invalid_file", "The size of the cover cannot be read.");
            else if (size.Value.Width != 1600 || size.Value.Height != 1000) r.Err(cover, "cover_size", $"The cover is {size.Value.Width}x{size.Value.Height}; it must be 1600x1000.");
        }
        if (shots.Count > MaxScreenshots) r.Err("screenshots", "too_many_screenshots", "A theme has a cover and at most 8 more screenshots.");

        if (r.Errors.Count > 0) return Result(m);
        var theme = new SiteBundleTheme(
            Str(m["id"])!, Str(m["version"])!,
            cssFiles.Select(p => texts[p]).ToList(),
            jsFiles.Select(p => ThemePackageFile.OfText(p, texts[p])).ToList(),
            files.Where(e => e.Value.Kind is "asset" or "font" or "block").OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => texts.TryGetValue(e.Key, out var t) ? ThemePackageFile.OfText(e.Key, t) : e.Value.File).ToList(),
            blocks, blockStyles, fonts.Count > 0 ? fonts : null);
        return Result(m, theme);
    }

    /// <summary>
    /// Checks a block pack as a plugin registers it (<c>site.blocks</c>; the engine's <c>checkBlockPack</c>): the same rules as the blocks, stylesheets and scripts of a theme. Block types are <c>&lt;pack id&gt;:&lt;name&gt;</c>;
    /// templates are <c>blocks/&lt;name&gt;.html</c> in <c>files</c>. <paramref name="pack"/> is the pack as JSON (<c>id</c>, <c>name</c>, <c>files</c> (<c>path</c> and text or <c>base64</c> bytes), <c>css</c>, <c>js</c>, <c>publicRoutes</c>, <c>blocks</c>).
    /// </summary>
    public static (IReadOnlyList<SiteThemeIssue> Errors, IReadOnlyList<SiteThemeIssue> Warnings) CheckBlockPack(JsonNode? pack)
    {
        var r = new Report();
        if (pack is not JsonObject p || Str(p["id"]) is not { } packId || !ThemeId.IsMatch(packId))
        {
            r.Err("", "invalid_id", "The plugin id has 2 to 40 characters of a-z, 0-9 and -, and starts with a letter.", "id");
            return (r.Errors, r.Warnings);
        }
        if (Str(p["name"]) is not { Length: > 0 } pname || SiteValidation.CodePoints(pname) > 60) r.Err("", "invalid_type", "name is 1 to 60 characters.", "name");
        var files = new Dictionary<string, ThemePackageFile>(StringComparer.Ordinal);
        long total = 0;
        foreach (var node in p["files"] as JsonArray ?? [])
        {
            var fo = node as JsonObject;
            var rawPath = fo == null ? "" : fo["path"]?.ToString() ?? "undefined";
            var bad = fo == null ? "The file is not an object." : Str(fo["path"]) is { } fp ? PathProblem(fp) : PathProblem(null);
            ThemePackageFile? content = null;
            if (fo != null && fo["content"] is { } tn && Str(tn) is { } text) content = ThemePackageFile.OfText(rawPath, text);
            else if (fo != null && fo["base64"] is { } bn && Str(bn) is { } b64) content = ThemePackageFile.OfBytes(rawPath, Convert.FromBase64String(b64));
            if (bad != null || content == null) { r.Err(rawPath.Length > 80 ? rawPath[..80] : rawPath, "invalid_path", bad ?? "The content of a file is text or bytes."); continue; }
            var kind = KindOf(rawPath);
            if (kind == null || !(kind is "asset" or "font" or "css" or "js" or "block")) r.Err(rawPath, "unknown_file", "A pack brings blocks/, css/, js/, assets/ and fonts/ files only.");
            else if (files.ContainsKey(rawPath)) r.Err(rawPath, "duplicate_path", "The pack has this file twice.");
            else
            {
                total += content.Size;
                files[rawPath] = content;
                if (content.Size > (kind is "css" or "js" ? TextFileBytes : FileBytes)) r.Err(rawPath, "file_too_large", kind is "css" or "js" ? "A stylesheet or script is at most 512 KB." : "A file is at most 5 MB.");
                else CheckFileContent(r, rawPath, kind, content);
            }
        }
        foreach (var (path, code, message) in TreeProblems(files.Keys)) r.Err(path, code, message);
        if (files.Count > MaxFiles || total > UnpackedBytes) r.Err("", "package_too_large", "A pack has at most 400 files and 40 MB.");
        string? TextOf(string path, int max)
        {
            var t = files.TryGetValue(path, out var c) ? Decode(c) : null;
            if (t == null) { r.Err(path, files.ContainsKey(path) ? "invalid_encoding" : "missing_file", files.ContainsKey(path) ? "The file is not valid UTF-8 text." : $"The pack has no file {path}."); }
            else if (Encoding.UTF8.GetByteCount(t) > max) { r.Err(path, "file_too_large", "A stylesheet or script is at most 512 KB."); return null; }
            return t;
        }
        foreach (var (kind, listNode) in new[] { ("css", p["css"]), ("js", p["js"]) })
        {
            if (p.ContainsKey(kind) && (listNode is not JsonArray la || la.Count > 8)) { r.Err("", "invalid_type", $"{kind} is a list of at most 8 paths.", kind); continue; }
            foreach (var item in listNode as JsonArray ?? [])
            {
                var path = Str(item);
                if (path == null || (files.ContainsKey(path) && KindOf(path) != kind) || (!files.ContainsKey(path) && !r.Errors.Any(e => e.Path == path)))
                {
                    var shown = path ?? item?.ToString() ?? "null";
                    r.Err(shown, path != null && files.ContainsKey(path) ? "wrong_file_type" : "missing_file", $"{shown} is not a {kind} file of the pack.", kind);
                    continue;
                }
                var t = TextOf(path, TextFileBytes);
                if (t != null && kind == "css")
                {
                    var dir = path[..path.LastIndexOf('/')];
                    foreach (var e in SiteCssCheck.Process(t, dir, a => files.ContainsKey(a) ? $"/{a}" : null).Errors) r.Err(path, e.Code, e.Message, null, e.Line);
                }
            }
        }
        if (p.ContainsKey("publicRoutes") && (p["publicRoutes"] is not JsonArray routes || routes.Count > 8 || routes.Any(x => Str(x) is not { } rs || !RouteChars.IsMatch(rs))))
            r.Err("", "invalid_route", "publicRoutes is a list of at most 8 paths, each starting with / and made of A-Z, a-z, 0-9, . _ ~ - / (at most 201 characters), for example /api/qd/<plugin>/public/form.", "publicRoutes");
        if (p["blocks"] is not JsonArray blocks || blocks.Count > SiteThemeBlocks.MaxBlocksPerPackage)
        {
            r.Err("", "invalid_block", $"blocks is a list of at most {SiteThemeBlocks.MaxBlocksPerPackage} blocks.", "blocks");
            return (r.Errors, r.Warnings);
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < blocks.Count; i++)
        {
            var at = $"blocks[{i}]";
            var bo = blocks[i] as JsonObject;
            var tm = bo != null && Str(bo["type"]) is { } bt ? SiteThemeBlocks.OwnType.Match(bt) : null;
            if (bo == null || tm == null || !tm.Success || tm.Groups[1].Value != packId) { r.Err("", "invalid_block_type", $"A block type is \"{packId}:<name>\" (a-z, 0-9, -).", $"{at}.type"); continue; }
            var type = Str(bo["type"])!;
            if (!seen.Add(type)) { r.Err("", "duplicate_block", $"The block type {type} is used twice.", $"{at}.type"); continue; }
            if (Str(bo["name"]) is not { Length: > 0 } || Str(bo["category"]) is not { Length: > 0 }) r.Err("", "required", "A block needs a name and a category.", at);
            foreach (var k in new[] { "container", "needsStorage" })
                if (bo.ContainsKey(k) && !(bo[k] is JsonValue kv && kv.GetValueKind() is JsonValueKind.True or JsonValueKind.False)) r.Err("", "invalid_block", $"{k} must be true or false.", $"{at}.{k}");
            var (fields, issues) = SiteThemeBlocks.SanitizeFields(bo["fields"], $"{at}.fields");
            foreach (var e in issues) r.Err("", e.Code, e.Message, e.Path);
            var template = Str(bo["template"]);
            if (template == null || !TemplatePath.IsMatch(template)) r.Err("", "invalid_template_path", "A template is blocks/<name>.html.", $"{at}.template");
            else if (fields != null)
            {
                var src = TextOf(template, 64 * 1024);
                if (src != null)
                {
                    var c = SiteBlockTemplate.Compile(src, fields, IsTrue(bo["container"]), a => files.ContainsKey(a) && KindOf(a) == "asset");
                    foreach (var e in c.Errors) r.Err(template, e.Code, e.Message, null, e.Line);
                    foreach (var e in c.Warnings) r.Warn(template, e.Code, e.Message, null, e.Line);
                }
            }
        }
        return (r.Errors, r.Warnings);
    }
}

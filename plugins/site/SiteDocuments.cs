using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// Page documents (<c>{ version: 1, blocks: [...] }</c>): parsing, normalization and validation, the same rules as
/// the site engine's <c>normalizeDocument</c> and <c>validateDocument</c> (its README and vectors are the contract; the
/// engine's other ported functions are <see cref="SiteTheme.Validate"/>, <see cref="SiteParts.ValidateChrome"/> and <see cref="SiteParts.ValidateParts"/>).
/// Documents are <see cref="JsonNode"/> trees so they keep their shape.
/// <para>Typical use: <c>var doc = SiteDocuments.Normalize(input, catalog); var errors = SiteDocuments.Validate(doc, catalog, refs, page);</c>
/// with <see cref="SiteRefs"/> (media, form, page, menu and palette ids, the site's parts by kind, collections) and a
/// <see cref="SitePageContext"/> (the page's kind, or the kind of the part whose document it is). Errors come in the engine's fixed order.</para>
/// </summary>
public static class SiteDocuments
{
    /// <summary>Blocks in a document, nested ones counted (<c>too_many_blocks</c>).</summary>
    public const int MaxBlocks = 500;
    /// <summary>Nesting depth: a top-level block is depth 1 (<c>too_deep</c>); a part's document counts from its own root.</summary>
    public const int MaxDepth = 6;
    /// <summary><c>shared</c> blocks in one document, at any depth (<c>too_many_shared</c>).</summary>
    public const int MaxSharedBlocks = 20;
    public const int MaxDocumentBytes = 512 * 1024;
    private const int MaxReferenceLength = 64;
    private const int MaxUrlLength = 2000;
    private const int DefaultMaxItems = 24;

    private static readonly string[] HideOn = ["mobile", "tablet", "desktop"];

    /// <summary>
    /// Parses a document. A property named <c>__proto__</c> is an ordinary property. A key repeated in one object keeps the
    /// last value (as <c>JSON.parse</c> does in the engine), it does not throw. Nesting is allowed to any depth that the parser's
    /// <paramref name="maxDepth"/> permits; normalization and validation never recurse, so deep input cannot overflow the stack.
    /// Invalid JSON throws <see cref="JsonException"/>.
    /// </summary>
    public static JsonNode? Parse(string json, int maxDepth = 4096)
    {
        // JsonNode.Parse keeps repeated keys and throws on the first lookup, so the tree is built from a JsonDocument:
        // iterative (no recursion), a repeated key replaces the value in place (first position, last value, like JSON.parse).
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = maxDepth, AllowDuplicateProperties = true });
        var root = document.RootElement;
        if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            return root.ValueKind == JsonValueKind.Null ? null : JsonValue.Create(root.Clone());
        var top = root.ValueKind == JsonValueKind.Object ? (JsonNode)new JsonObject() : new JsonArray();
        var work = new Stack<(JsonElement Element, JsonNode Node)>();
        work.Push((root, top));
        while (work.Count > 0)
        {
            var (element, node) = work.Pop();
            if (node is JsonObject o)
                foreach (var property in element.EnumerateObject())
                    o[property.Name] = Build(property.Value, work);
            else
            {
                var a = (JsonArray)node;
                foreach (var item in element.EnumerateArray()) a.Add(Build(item, work));
            }
        }
        return top;
    }

    private static JsonNode? Build(JsonElement value, Stack<(JsonElement, JsonNode)> work)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var o = new JsonObject();
                work.Push((value, o));
                return o;
            }
            case JsonValueKind.Array:
            {
                var a = new JsonArray();
                work.Push((value, a));
                return a;
            }
            case JsonValueKind.Null: return null;
            default: return JsonValue.Create(value.Clone());
        }
    }

    // ---------------------------------------------------------------- normalization

    private static readonly HashSet<string> ForbiddenKeys = new(StringComparer.Ordinal) { "__proto__", "constructor", "prototype" };

    private static string RemoveNul(string s) => s.Contains('\0') ? s.Replace("\0", "") : s;

    private static readonly string[] HeroLayoutKeys = ["centered", "split", "image-background"];
    private static readonly string[] HeroVariants = ["centered", "image-right", "image-behind"];

    /// <summary>
    /// A copy of the document (the engine's <c>normalizeDocument</c>), in four steps. Clean: every string, and every object key at every level, loses its
    /// NUL characters; a key is cleaned first and the cleaned key is then checked, so <c>__proto__</c>, <c>constructor</c> and <c>prototype</c> are never
    /// copied; two keys that become equal: the raw keys are sorted by code point and the last one wins (never the order the input listed them in, and the
    /// output lists its keys in that order). Pick: for every block of a catalogue type (by its cleaned <c>type</c>) the settings keep only the catalogue's
    /// keys (list rows: the item fields'). Move <c>hideOn</c> (a list of mobile, tablet, desktop) into <c>style</c> (base = desktop, tablet and mobile
    /// where they differ from the width above; a <c>hidden</c> the style already has wins; one that is not such a list stays for the validator).
    /// Move a hero's deprecated <c>layout</c> into <c>variant</c> when it has no variant. Nothing else changes: invalid values stay for
    /// <see cref="Validate"/>. Not an object: returned as is. No recursion over the document's depth.
    /// </summary>
    public static JsonNode? Normalize(JsonNode? document, SiteCatalog catalog)
    {
        if (document is not JsonObject) return document;
        var work = new Stack<Action>();
        var cleaned = (JsonObject)Clean(document, work)!;
        Drain(work);
        if (cleaned.TryGetPropertyValue("blocks", out var blocks) && blocks is JsonArray top)
        {
            var pending = new Stack<JsonArray>();
            pending.Push(top);
            while (pending.Count > 0)
                foreach (var b in pending.Pop())
                {
                    if (b is not JsonObject block) continue;
                    var def = TypeOf(block) is { } t ? catalog.Find(t) : null;
                    if (def != null && block.TryGetPropertyValue("settings", out var settings) && settings is JsonObject so)
                        block["settings"] = PickFields(so, def.Fields);
                    MoveHideOn(block);
                    MoveHeroLayout(block);
                    if (block.TryGetPropertyValue("children", out var children) && children is JsonArray ca) pending.Push(ca);
                }
        }
        return cleaned;
    }

    /// <summary>The key order of the engine: by code point (an astral character sorts after U+FFFF, which UTF-16 order gets wrong).</summary>
    internal sealed class CodePointComparer : IComparer<string>
    {
        public static readonly CodePointComparer Instance = new();

        public int Compare(string? a, string? b)
        {
            a ??= ""; b ??= "";
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                var p = CodePointAt(a, ref i);
                var q = CodePointAt(b, ref j);
                if (p != q) return p < q ? -1 : 1;
            }
            return i < a.Length ? 1 : j < b.Length ? -1 : 0;
        }

        private static int CodePointAt(string s, ref int i)
        {
            var c = s[i++];
            if (char.IsHighSurrogate(c) && i < s.Length && char.IsLowSurrogate(s[i])) return char.ConvertToUtf32(c, s[i++]);
            return c;
        }
    }

    /// <summary>The (name, value) pairs of an object sorted by name by code point.</summary>
    internal static List<KeyValuePair<string, JsonNode?>> SortedProperties(JsonObject o)
    {
        var list = o.ToList();
        list.Sort((x, y) => CodePointComparer.Instance.Compare(x.Key, y.Key));
        return list;
    }

    private static void MoveHeroLayout(JsonObject block)
    {
        if (TypeOf(block) != "hero" || !block.TryGetPropertyValue("settings", out var sn) || sn is not JsonObject s) return;
        if (!s.TryGetPropertyValue("layout", out var layout) || AsString(layout) is not { } l) return;
        var at = Array.IndexOf(HeroLayoutKeys, l);
        if (at < 0) return;
        if (s.TryGetPropertyValue("variant", out var variant) && !(variant == null || AsString(variant) == "")) return;
        s.Remove("layout");
        s.Remove("variant");
        s["variant"] = HeroVariants[at];
    }

    /// <summary>
    /// <c>hideOn</c> as a <c>style</c> when it is a list of mobile, tablet and desktop (otherwise it stays, for the validator). The cascade is base
    /// (desktop), then tablet, then mobile: <c>base.hidden: true</c> when desktop is listed, <c>tablet.hidden</c> when tablet differs from desktop,
    /// <c>mobile.hidden</c> when mobile differs from tablet. A <c>hidden</c> the style already has wins. The key <c>hideOn</c> is removed; when the block has a
    /// <c>style</c> that is not an object (or a set that is not), that part stays as it is.
    /// </summary>
    private static void MoveHideOn(JsonObject block)
    {
        if (!block.TryGetPropertyValue("hideOn", out var hideOn) || hideOn is not JsonArray list) return;
        var names = new List<string>();
        foreach (var item in list)
        {
            if (AsString(item) is not { } n || !HideOn.Contains(n)) return;
            names.Add(n);
        }
        var d = names.Contains("desktop");
        var t = names.Contains("tablet");
        var m = names.Contains("mobile");
        var legacy = new List<(string Set, bool Hidden)>();
        if (d) legacy.Add(("base", true));
        if (t != d) legacy.Add(("tablet", t));
        if (m != t) legacy.Add(("mobile", m));
        if (legacy.Count == 0) { block.Remove("hideOn"); return; }
        JsonObject style;
        var hadStyle = block.TryGetPropertyValue("style", out var styleNode);
        if (hadStyle)
        {
            if (styleNode is not JsonObject so) return;
            style = so;
        }
        else style = new JsonObject();
        block.Remove("hideOn");
        foreach (var (set, hidden) in legacy)
        {
            if (style.TryGetPropertyValue(set, out var existing))
            {
                if (existing is JsonObject eo && !eo.ContainsKey("hidden")) eo["hidden"] = hidden;
            }
            else style[set] = new JsonObject { ["hidden"] = hidden };
        }
        if (!hadStyle) block["style"] = style;
    }

    private static void Drain(Stack<Action> work)
    {
        while (work.Count > 0) work.Pop()();
    }

    /// <summary>Copies a value, removing NULs (values and keys) and forbidden keys; containers are filled later from <paramref name="work"/> (no recursion).</summary>
    private static JsonNode? Clean(JsonNode? value, Stack<Action> work)
    {
        switch (value)
        {
            case null: return null;
            case JsonObject o:
            {
                var copy = new JsonObject();
                work.Push(() =>
                {
                    foreach (var (k, v) in SortedProperties(o))
                    {
                        var key = RemoveNul(k);
                        if (!ForbiddenKeys.Contains(key)) copy[key] = Clean(v, work);
                    }
                });
                return copy;
            }
            case JsonArray a:
            {
                var copy = new JsonArray();
                work.Push(() =>
                {
                    foreach (var v in a) copy.Add(Clean(v, work));
                });
                return copy;
            }
            default:
                return value.GetValueKind() == JsonValueKind.String ? JsonValue.Create(RemoveNul(value.GetValue<string>())) : value.DeepClone();
        }
    }

    /// <summary>Moves the catalogue's keys out of <paramref name="raw"/> (a copy made by <see cref="Clean"/>, so it may be taken apart) into a new object.</summary>
    private static JsonObject PickFields(JsonObject raw, IReadOnlyList<SiteField> fields)
    {
        var picked = new JsonObject();
        foreach (var f in fields)
        {
            if (!raw.TryGetPropertyValue(f.Name, out _)) continue;
            raw.Remove(f.Name, out var v);
            if (f.Type == "list" && v is JsonArray rows && f.ItemFields != null)
            {
                var items = rows.ToList();
                rows.Clear();
                foreach (var row in items) rows.Add(row is JsonObject r ? PickFields(r, f.ItemFields) : row);
            }
            picked[f.Name] = v;
        }
        return picked;
    }

    private static string? TypeOf(JsonObject node) => node.TryGetPropertyValue("type", out var t) ? AsString(t) : null;

    // ---------------------------------------------------------------- JSON helpers

    private static string? AsString(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static bool IsNumber(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number;

    /// <summary>A JSON number as a double, culture-free; beyond the range of a double it is infinite (not a finite number).</summary>
    private static double NumberOf(JsonNode n) => double.Parse(n.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>Length in Unicode code points: a surrogate pair is one, a lone surrogate is one (as in JavaScript).</summary>
    internal static int CodePointLength(string s)
    {
        var n = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            n++;
        }
        return n;
    }

    private static bool IsAsciiLowerOrDigit(char c) => c is >= 'a' and <= 'z' or >= '0' and <= '9';

    private static bool IsValidId(string s)
    {
        if (s.Length is < 1 or > 32) return false;
        foreach (var c in s)
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')) return false;
        return true;
    }

    private static bool IsValidAnchor(string s)
    {
        if (s.Length is < 1 or > 64) return false;
        foreach (var c in s)
            if (!(IsAsciiLowerOrDigit(c) || c == '-')) return false;
        return s != "main" && !s.EndsWith("-sent", StringComparison.Ordinal) && !s.EndsWith("-error", StringComparison.Ordinal);
    }

    /// <summary>The scheme matches in any ASCII letter case (no culture, no Unicode case folding) and at least one character follows it.</summary>
    private static bool StartsWithAscii(string s, string lowerPrefix)
    {
        if (s.Length <= lowerPrefix.Length) return false;
        for (var i = 0; i < lowerPrefix.Length; i++)
        {
            var c = s[i];
            if (c is >= 'A' and <= 'Z') c = (char)(c + 32);
            if (c != lowerPrefix[i]) return false;
        }
        return true;
    }

    /// <summary>A link address: no character at or below U+0020 and no U+007F; starts with <c>#</c>, or <c>/</c> not followed by <c>/</c> or <c>\</c>, or http://, https://, mailto: or tel: (any case) and something after it.</summary>
    internal static bool IsValidUrl(string url)
    {
        foreach (var c in url)
            if (c <= ' ' || c == '\u007f') return false;
        if (url.Length == 0) return false;
        if (url[0] == '#') return true;
        if (url[0] == '/') return url.Length == 1 || (url[1] != '/' && url[1] != '\\');
        return StartsWithAscii(url, "http://") || StartsWithAscii(url, "https://") || StartsWithAscii(url, "mailto:") || StartsWithAscii(url, "tel:");
    }

    // ---------------------------------------------------------------- size

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static int Utf8Size(JsonNode? scalar)
    {
        if (scalar == null) return 4;
        try { return System.Text.Encoding.UTF8.GetByteCount(scalar.ToJsonString(Relaxed)); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { return 12; }
    }

    private static int Utf8Size(string s)
    {
        try { return System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(s, Relaxed)); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { return s.Length * 3 + 2; }
    }

    /// <summary>UTF-8 bytes of the compact JSON (relaxed escaping), counted without recursion; stops counting once past <paramref name="limit"/>.</summary>
    internal static long CompactSize(JsonNode? root, long limit)
    {
        long total = 0;
        var stack = new Stack<JsonNode?>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            switch (n)
            {
                case JsonObject o:
                    total += 2 + Math.Max(0, o.Count - 1);
                    foreach (var (k, v) in o) { total += Utf8Size(k) + 1; stack.Push(v); }
                    break;
                case JsonArray a:
                    total += 2 + Math.Max(0, a.Count - 1);
                    foreach (var v in a) stack.Push(v);
                    break;
                default:
                    total += Utf8Size(n);
                    break;
            }
            if (total > limit) return total;
        }
        return total;
    }

    // ---------------------------------------------------------------- validation

    private sealed class Ctx
    {
        public required SiteCatalog Catalog;
        public List<SiteValidationError> Errors = [];
        public HashSet<string> Ids = new(StringComparer.Ordinal);
        public HashSet<string> Anchors = new(StringComparer.Ordinal);
        public HashSet<string>? Media, Forms, Pages, Menus, Palette, TextNames;
        public IReadOnlyDictionary<string, string>? Parts;
        public IReadOnlyDictionary<string, SiteRefCollection>? Collections;
        public IReadOnlyDictionary<string, string>? ItemPages;
        public HashSet<string>? Actions;
        public SitePageContext Page = new();
        public SiteBlockDefinition? Def;
        public JsonObject? Settings;
        public bool PagedSeen;
        public void Add(string path, string code, string message, string? blockId = null) => Errors.Add(new SiteValidationError(path, blockId, code, message));
    }

    /// <summary>
    /// The problems of a document, in document order then catalogue field order. Run <see cref="Normalize"/> first and validate
    /// its result. <paramref name="refs"/> switches on the <c>unknown_*</c> checks (a kind missing from it is an empty list: every id of that
    /// kind is unknown; without <c>Collections</c> no collection is known). <paramref name="page"/> is the page that holds the document
    /// (null: an ordinary page); when given, the page's own errors (<c>kind</c>, <c>itemCollection</c>) come first.
    /// </summary>
    public static IReadOnlyList<SiteValidationError> Validate(JsonNode? document, SiteCatalog catalog, SiteRefs? refs = null, SitePageContext? page = null)
    {
        var ctx = new Ctx { Catalog = catalog, Page = page ?? new SitePageContext() };
        if (refs != null)
        {
            ctx.Collections = refs.Collections ?? new Dictionary<string, SiteRefCollection>();
            ctx.ItemPages = refs.ItemPages;
            ctx.Media = new HashSet<string>(refs.MediaIds, StringComparer.Ordinal);
            ctx.Forms = new HashSet<string>(refs.FormIds, StringComparer.Ordinal);
            ctx.Pages = new HashSet<string>(refs.PageIds, StringComparer.Ordinal);
            ctx.Menus = refs.MenuIds == null ? null : new HashSet<string>(refs.MenuIds, StringComparer.Ordinal);
            ctx.Parts = refs.Parts;
            ctx.Palette = refs.PaletteIds == null ? null : new HashSet<string>(refs.PaletteIds, StringComparer.Ordinal);
            ctx.TextNames = refs.TextNames == null ? null : new HashSet<string>(refs.TextNames, StringComparer.Ordinal);
            ctx.Actions = refs.ActionIds == null ? null : new HashSet<string>(refs.ActionIds, StringComparer.Ordinal);
        }
        if (page != null) ValidatePage(ctx, page);
        if (document is not JsonObject doc)
        {
            ctx.Add("", "invalid_document", "The document must be an object.");
            return ctx.Errors;
        }
        if (!(doc.TryGetPropertyValue("version", out var version) && IsNumber(version) && NumberOf(version!) == 1))
            ctx.Add("version", "invalid_document", "The document version must be 1.");
        if (!(doc.TryGetPropertyValue("blocks", out var blocksNode) && blocksNode is JsonArray blocks))
        {
            ctx.Add("blocks", "invalid_document", "The document must have a list of blocks.");
            return ctx.Errors;
        }
        if (CompactSize(doc, MaxDocumentBytes) > MaxDocumentBytes)
        {
            ctx.Add("", "too_long", "The document is larger than 512 KB.");
            return ctx.Errors;
        }
        if (CountBlocks(blocks) > MaxBlocks)
        {
            ctx.Add("blocks", "too_many_blocks", $"A document has at most {MaxBlocks} blocks.");
            return ctx.Errors;
        }
        if (CountBlocksOfType(blocks, "shared") > MaxSharedBlocks)
            ctx.Add("blocks", "too_many_shared", $"A document has at most {MaxSharedBlocks} shared blocks.");
        for (var i = 0; i < blocks.Count; i++) ValidateBlock(ctx, blocks[i], $"blocks[{i}]", 1, null);
        return ctx.Errors;
    }

    private static void ValidatePage(Ctx ctx, SitePageContext page)
    {
        var kind = page.Kind;
        var kindText = AsString(kind);
        if (kind != null && kindText != "page" && kindText != "item")
        {
            ctx.Add("kind", "invalid_option", "A page is a page or an item page.");
            return;
        }
        if (kindText != "item") return;
        var c = page.ItemCollection;
        if (IsAbsent(c)) ctx.Add("itemCollection", "required", "An item page needs a collection.");
        else if (AsString(c) is not { } id) ctx.Add("itemCollection", "invalid_type", "The collection must be text.");
        else if (!IsCollectionId(id) || (ctx.Collections != null && !ctx.Collections.ContainsKey(id)))
            ctx.Add("itemCollection", "unknown_collection", "The collection does not exist.");
        else if (ctx.Collections != null && string.IsNullOrEmpty(ctx.Collections[id].KeyField))
            ctx.Add("itemCollection", "not_an_item_collection", "The collection has no key field, so it cannot have item pages.");
    }

    private static bool IsLower(char c) => c is >= 'a' and <= 'z';
    private static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    private static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';

    /// <summary><c>[a-z][a-z0-9-]{0,31}/[a-z0-9][a-z0-9-]{0,63}</c>, the whole value.</summary>
    internal static bool IsCollectionId(string s)
    {
        var slash = s.IndexOf('/');
        if (slash < 1 || slash > 32 || s.Length - slash - 1 is < 1 or > 64) return false;
        if (!IsLower(s[0])) return false;
        for (var i = 1; i < slash; i++)
            if (!(IsAsciiLowerOrDigit(s[i]) || s[i] == '-')) return false;
        if (!IsAsciiLowerOrDigit(s[slash + 1])) return false;
        for (var i = slash + 2; i < s.Length; i++)
            if (!(IsAsciiLowerOrDigit(s[i]) || s[i] == '-')) return false;
        return true;
    }

    /// <summary><c>[A-Za-z][A-Za-z0-9_]{0,63}</c>, the whole value.</summary>
    internal static bool IsFieldName(string s)
    {
        if (s.Length is < 1 or > 64 || !IsAsciiLetter(s[0])) return false;
        for (var i = 1; i < s.Length; i++)
            if (!(IsAsciiLetter(s[i]) || IsAsciiDigit(s[i]) || s[i] == '_')) return false;
        return true;
    }

    private static int CountBlocksOfType(JsonArray top, string type)
    {
        var n = 0;
        var stack = new Stack<JsonArray>();
        stack.Push(top);
        while (stack.Count > 0)
        {
            foreach (var b in stack.Pop())
            {
                if (b is not JsonObject o) continue;
                if (AsString(o["type"]) == type) n++;
                if (o.TryGetPropertyValue("children", out var c) && c is JsonArray ca) stack.Push(ca);
            }
        }
        return n;
    }

    private static int CountBlocks(JsonArray top)
    {
        var n = 0;
        var stack = new Stack<JsonArray>();
        stack.Push(top);
        while (stack.Count > 0)
        {
            foreach (var b in stack.Pop())
            {
                n++;
                if (b is JsonObject o && o.TryGetPropertyValue("children", out var c) && c is JsonArray ca) stack.Push(ca);
            }
        }
        return n;
    }

    // Recursion here is bounded: a block's children are only entered while the depth is at most MaxDepth.
    /// <summary><c>variant</c> is a block style id of the theme: its form is checked, an id the theme does not have is not an error (a theme can change under a document).</summary>
    private static void ValidateVariant(Ctx ctx, JsonObject block, string path, string? blockId)
    {
        if (block.TryGetPropertyValue("variant", out var variant) && variant != null && !(AsString(variant) is { } v && SiteThemeBlocks.StyleId.IsMatch(v)))
            ctx.Add($"{path}.variant", "invalid_variant", "A block style id has 1 to 32 characters of a-z, 0-9 and -, and starts with a letter.", blockId);
    }

    /// <summary>A block whose type has the form of a theme's or plugin's (<c>owner:name</c>) but is not in the catalogue: only the structure is checked.</summary>
    private static void ValidateForeign(Ctx ctx, JsonObject block, string path, int depth, string? blockId)
    {
        ValidateVariant(ctx, block, path, blockId);
        if (!(block.TryGetPropertyValue("settings", out var settings) && settings is JsonObject)) ctx.Add($"{path}.settings", "invalid_document", "A block must have settings (an object).", blockId);
        if (block.TryGetPropertyValue("children", out var childrenNode))
        {
            if (childrenNode is not JsonArray children) ctx.Add($"{path}.children", "invalid_type", "children must be a list.", blockId);
            else if (children.Count > 0)
            {
                if (depth + 1 > MaxDepth) ctx.Add($"{path}.children", "too_deep", "Blocks can be nested six levels deep.", blockId);
                else
                    for (var k = 0; k < children.Count; k++) ValidateBlock(ctx, children[k], $"{path}.children[{k}]", depth + 1, null);
            }
        }
    }

    private static void ValidateBlock(Ctx ctx, JsonNode? node, string path, int depth, SiteBlockDefinition? parent)
    {
        if (node is not JsonObject block)
        {
            ctx.Add(path, "invalid_document", "A block must be an object.");
            return;
        }
        string? blockId = null;
        block.TryGetPropertyValue("id", out var idNode);
        if (AsString(idNode) is { } id && IsValidId(id) && !id.StartsWith("builtin-", StringComparison.Ordinal))
        {
            blockId = id;
            if (!ctx.Ids.Add(id)) ctx.Add($"{path}.id", "duplicate_id", $"The block id \"{id}\" is used twice.", blockId);
        }
        else ctx.Add($"{path}.id", "invalid_id", "A block id has 1 to 32 characters of A-Z, a-z, 0-9, _ and -, and does not start with \"builtin-\".");

        block.TryGetPropertyValue("type", out var typeNode);
        var def = AsString(typeNode) is { } typeName ? ctx.Catalog.Find(typeName) : null;
        if (def == null)
        {
            if (AsString(typeNode) is { } own && SiteThemeBlocks.OwnType.IsMatch(own))
            {
                // a block of a theme or a plugin the site does not have (any more): the document stays valid, the page leaves the block out
                ValidateForeign(ctx, block, path, depth, blockId);
                return;
            }
            ctx.Add($"{path}.type", "unknown_block", "Unknown block type.", blockId);
            return;
        }
        ValidateVariant(ctx, block, path, blockId);
        if (def.ItemPageOnly && AsString(ctx.Page.Kind) != "item")
            ctx.Add($"{path}.type", "item_block_outside_item_page", $"A {def.Type} block belongs on an item page.", blockId);
        if (def.Type == "shared" && !string.IsNullOrEmpty(ctx.Page.Part))
            ctx.Add($"{path}.type", "shared_in_part", "A shared block cannot be placed in a header, a footer or a shared part.", blockId);
        if (parent != null)
        {
            var allowed = parent.AllowedChildren != null ? parent.AllowedChildren.Contains(def.Type) : def.Type != "section";
            if (!allowed) ctx.Add($"{path}.type", "child_not_allowed", $"A {parent.Type} cannot contain a {def.Type}.", blockId);
        }

        if (block.TryGetPropertyValue("hideOn", out var hideOn))
        {
            if (hideOn is not JsonArray list) ctx.Add($"{path}.hideOn", "invalid_type", "hideOn must be a list.", blockId);
            else
                for (var k = 0; k < list.Count; k++)
                    if (!(AsString(list[k]) is { } v && HideOn.Contains(v)))
                        ctx.Add($"{path}.hideOn[{k}]", "invalid_option", "Use mobile, tablet or desktop.", blockId);
        }

        if (block.TryGetPropertyValue("style", out var styleNode) && styleNode != null) ValidateStyle(ctx, styleNode, $"{path}.style", def, blockId);

        block.TryGetPropertyValue("settings", out var settingsNode);
        if (settingsNode is not JsonObject settings)
            ctx.Add($"{path}.settings", "invalid_document", "A block must have settings (an object).", blockId);
        else
        {
            ctx.Def = def;
            ctx.Settings = settings;
            foreach (var field in def.Fields)
            {
                settings.TryGetPropertyValue(field.Name, out var value);
                ValidateField(ctx, field, value, $"{path}.settings.{field.Name}", blockId);
            }
            if (def.Type == "data-list") CheckDataList(ctx, settings, $"{path}.settings", blockId);
            ctx.Def = null;
            ctx.Settings = null;
        }

        if (block.TryGetPropertyValue("children", out var childrenNode))
        {
            if (childrenNode is not JsonArray children) ctx.Add($"{path}.children", "invalid_type", "children must be a list.", blockId);
            else if (children.Count > 0)
            {
                if (!def.Container) ctx.Add($"{path}.children", "not_container", $"A {def.Type} cannot have children.", blockId);
                else if (depth + 1 > MaxDepth) ctx.Add($"{path}.children", "too_deep", "Blocks can be nested six levels deep.", blockId);
                else
                    for (var k = 0; k < children.Count; k++) ValidateBlock(ctx, children[k], $"{path}.children[{k}]", depth + 1, def);
            }
        }
    }

    /// <summary>
    /// <c>style</c>: an object whose keys are <c>base</c>, <c>tablet</c> and <c>mobile</c> (any other key: <c>unknown_style</c>), each a set (null is absent) whose keys
    /// are style keys the block takes (any other key, one the block does not take included: <c>unknown_style</c>) with a value of the key (else
    /// <c>invalid_style</c>; <c>backgroundImage</c> only in <c>base</c>, a media id the site does not have is <c>unknown_media</c>, a palette colour the theme does
    /// not have is <c>invalid_style</c>). A value that is null or '' is absent. Errors come in the order base, tablet, mobile, then any other key sorted by code
    /// point; inside a set the keys are sorted by code point.
    /// </summary>
    private static void ValidateStyle(Ctx ctx, JsonNode style, string path, SiteBlockDefinition def, string? blockId)
    {
        if (style is not JsonObject so)
        {
            ctx.Add(path, "invalid_type", "The style must be an object.", blockId);
            return;
        }
        var order = new List<string>();
        foreach (var bp in SiteStyles.Breakpoints) if (so.ContainsKey(bp)) order.Add(bp);
        foreach (var (k, _) in SortedProperties(so)) if (!SiteStyles.Breakpoints.Contains(k)) order.Add(k);
        foreach (var bp in order)
        {
            if (!SiteStyles.Breakpoints.Contains(bp))
            {
                ctx.Add($"{path}.{bp}", "unknown_style", "A style has base, tablet and mobile.", blockId);
                continue;
            }
            var set = so[bp];
            if (set == null) continue;
            if (set is not JsonObject setObject)
            {
                ctx.Add($"{path}.{bp}", "invalid_type", "A style set must be an object.", blockId);
                continue;
            }
            foreach (var (key, value) in SortedProperties(setObject))
            {
                var p = $"{path}.{bp}.{key}";
                var spec = SiteStyles.Find(key);
                if (spec == null || !def.Styles.Contains(key)) ctx.Add(p, "unknown_style", $"{def.Title} has no style \"{key}\".", blockId);
                else if (IsAbsent(value)) continue;
                else if (!SiteStyles.ValueOk(spec, value)) ctx.Add(p, "invalid_style", $"Not a value of \"{key}\".", blockId);
                else if (key == "backgroundImage")
                {
                    if (bp != "base") ctx.Add(p, "invalid_style", "A background image is set for every width, not for tablet or mobile.", blockId);
                    else if (ctx.Media != null && !ctx.Media.Contains(AsString(value)!)) ctx.Add(p, "unknown_media", "The background image does not exist.", blockId);
                }
                else if (AsString(value) is { } text && text.StartsWith("palette:", StringComparison.Ordinal) && ctx.Palette != null && !ctx.Palette.Contains(text[8..]))
                    ctx.Add(p, "invalid_style", "The theme has no palette colour with that id.", blockId);
            }
        }
    }

    private static void CheckDataList(Ctx ctx, JsonObject settings, string path, string? blockId)
    {
        if (settings.TryGetPropertyValue("paged", out var paged) && paged?.GetValueKind() == JsonValueKind.True)
        {
            if (ctx.PagedSeen) ctx.Add($"{path}.paged", "multiple_paged_lists", "A page can have only one paged list.", blockId);
            ctx.PagedSeen = true;
        }
        settings.TryGetPropertyValue("linkTo", out var linkTo);
        settings.TryGetPropertyValue("itemPage", out var itemPage);
        if (AsString(linkTo) == "item" && ctx.ItemPages != null && itemPage is JsonObject link
            && AsString(link["type"]) == "page" && AsString(link["pageId"]) is { Length: > 0 } pageId)
        {
            var known = ctx.Pages == null || ctx.Pages.Contains(pageId);
            settings.TryGetPropertyValue("collection", out var collection);
            if (known && !(ctx.ItemPages.TryGetValue(pageId, out var of) && AsString(collection) == of))
                ctx.Add($"{path}.itemPage.pageId", "not_an_item_collection", "The linked page is not an item page of this collection.", blockId);
        }
    }

    /// <summary>The collection a <c>datafield</c> reads from, or null when it cannot be told.</summary>
    private static string? FieldCollection(Ctx ctx, SiteField field)
    {
        if (field.CollectionFrom != null)
            return ctx.Settings != null && ctx.Settings.TryGetPropertyValue(field.CollectionFrom, out var v) ? AsString(v) : null;
        return AsString(ctx.Page.Kind) == "item" ? AsString(ctx.Page.ItemCollection) : null;
    }

    private static bool IsRequired(Ctx ctx, SiteField field)
    {
        if (field.Required) return true;
        if (field.RequiredWhen is not { } w || ctx.Settings == null || ctx.Def == null) return false;
        ctx.Settings.TryGetPropertyValue(w.Field, out var v);
        if (IsAbsent(v)) return ctx.Def.Fields.FirstOrDefault(f => f.Name == w.Field)?.Default is { } d && w.Values.Contains(d);
        return AsString(v) is { } s && w.Values.Contains(s);
    }

    private static bool IsAbsent(JsonNode? v) => v == null || (v is JsonValue jv && jv.GetValueKind() == JsonValueKind.String && jv.GetValue<string>().Length == 0);

    private static void ValidateField(Ctx ctx, SiteField field, JsonNode? value, string path, string? blockId)
    {
        if (IsAbsent(value) || (field.Type == "list" && value is JsonArray { Count: 0 }))
        {
            if (IsRequired(ctx, field)) ctx.Add(path, "required", $"{field.Label} is required.", blockId);
            return;
        }
        switch (field.Type)
        {
            case "string" or "text" or "markdown":
            {
                // a binding to a named text of the site stands in for the text (checked when the site's texts are known)
                if (SiteNamedTexts.Binding(value) is { } bound)
                {
                    if (ctx.TextNames != null && !ctx.TextNames.Contains(bound)) ctx.Add(path, "unknown_text", "The site has no text with this name.", blockId);
                    return;
                }
                if (AsString(value) is not { } s) { ctx.Add(path, "invalid_type", $"{field.Label} must be text.", blockId); return; }
                if (field.Type == "string" && s.AsSpan().IndexOfAny('\r', '\n') >= 0)
                { ctx.Add(path, "invalid_type", $"{field.Label} must be one line.", blockId); return; }
                var max = field.MaxLength ?? field.Type switch { "string" => 300, "text" => 2000, _ => 20000 };
                if (CodePointLength(s) > max) { ctx.Add(path, "too_long", $"{field.Label} has at most {max} characters.", blockId); return; }
                if (field.Table && SiteTables.TooBig(s))
                    ctx.Add(path, "too_many_items", $"{field.Label} has at most {SiteTables.MaxRows} rows and {SiteTables.MaxColumns} columns.", blockId);
                return;
            }
            case "anchor":
                if (AsString(value) is not { } a) ctx.Add(path, "invalid_type", $"{field.Label} must be text.", blockId);
                else if (!IsValidAnchor(a)) ctx.Add(path, "invalid_anchor", $"{field.Label} has 1 to 64 characters of a-z, 0-9 and -, and is not \"main\" or a name ending in -sent or -error.", blockId);
                else if (!ctx.Anchors.Add(a)) ctx.Add(path, "duplicate_anchor", $"The anchor \"{a}\" is used twice.", blockId);
                return;
            case "anchorRef":
                // a reference: the same name rules as an anchor, but it is not declared, so it never repeats
                if (AsString(value) is not { } ar) ctx.Add(path, "invalid_type", $"{field.Label} must be text.", blockId);
                else if (!IsValidAnchor(ar)) ctx.Add(path, "invalid_anchor", $"{field.Label} has 1 to 64 characters of a-z, 0-9 and -, and is not \"main\" or a name ending in -sent or -error.", blockId);
                return;
            case "number":
            {
                if (!IsNumber(value) || !double.IsFinite(NumberOf(value!))) { ctx.Add(path, "invalid_type", $"{field.Label} must be a number.", blockId); return; }
                var d = NumberOf(value!);
                if ((field.Min is { } min && d < min) || (field.Max is { } max && d > max)) ctx.Add(path, "out_of_range", $"{field.Label} is out of range.", blockId);
                return;
            }
            case "boolean":
                if (value!.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) ctx.Add(path, "invalid_type", $"{field.Label} must be true or false.", blockId);
                return;
            case "select":
                if (AsString(value) is not { } o) ctx.Add(path, "invalid_type", $"{field.Label} must be text.", blockId);
                else if (!(field.Options ?? []).Contains(o)) ctx.Add(path, "invalid_option", $"{field.Label} is not one of the options.", blockId);
                return;
            case "media" or "form":
            {
                if (AsString(value) is not { } r) { ctx.Add(path, "invalid_type", $"{field.Label} must be an id.", blockId); return; }
                if (CodePointLength(r) > MaxReferenceLength) { ctx.Add(path, "too_long", $"{field.Label} is not a valid id.", blockId); return; }
                var known = field.Type == "media" ? ctx.Media : ctx.Forms;
                if (known != null && !known.Contains(r))
                    ctx.Add(path, field.Type == "media" ? "unknown_media" : "unknown_form", $"{field.Label} does not exist.", blockId);
                return;
            }
            case "menu":
                if (AsString(value) is not { } menu) ctx.Add(path, "invalid_type", $"{field.Label} must be an id.", blockId);
                else if (CodePointLength(menu) > MaxReferenceLength) ctx.Add(path, "too_long", $"{field.Label} is not a valid id.", blockId);
                else if (ctx.Menus != null && !ctx.Menus.Contains(menu)) ctx.Add(path, "unknown_menu", $"{field.Label} does not exist.", blockId);
                return;
            case "part":
                if (AsString(value) is not { } part) ctx.Add(path, "invalid_type", $"{field.Label} must be an id.", blockId);
                else if (CodePointLength(part) > MaxReferenceLength) ctx.Add(path, "too_long", $"{field.Label} is not a valid id.", blockId);
                else if (ctx.Parts != null)
                {
                    if (!ctx.Parts.TryGetValue(part, out var partKind)) ctx.Add(path, "unknown_part", $"{field.Label} does not exist.", blockId);
                    else if (partKind != "shared") ctx.Add(path, "wrong_part_kind", $"{field.Label} is not a shared part.", blockId);
                }
                return;
            case "collection":
                if (AsString(value) is not { } cid) ctx.Add(path, "invalid_type", $"{field.Label} must be text.", blockId);
                else if (!IsCollectionId(cid) || (ctx.Collections != null && !ctx.Collections.ContainsKey(cid)))
                    ctx.Add(path, "unknown_collection", $"{field.Label} does not exist.", blockId);
                return;
            case "datafield":
            {
                if (AsString(value) is not { } name) { ctx.Add(path, "invalid_type", $"{field.Label} must be text.", blockId); return; }
                if (!IsFieldName(name)) { ctx.Add(path, "unknown_field", $"{field.Label} is not a field name.", blockId); return; }
                var id = FieldCollection(ctx, field);
                if (id != null && ctx.Collections != null && ctx.Collections.TryGetValue(id, out var info))
                {
                    var f = info.Fields.FirstOrDefault(x => x.Name == name);
                    if (f == null || (field.FieldTypes != null && !field.FieldTypes.Contains(f.Type)))
                        ctx.Add(path, "unknown_field", $"{field.Label} is not a usable field of the collection.", blockId);
                }
                return;
            }
            case "link":
                ValidateLink(ctx, field, value, path, blockId);
                return;
            case "list":
            {
                if (value is not JsonArray rows) { ctx.Add(path, "invalid_type", $"{field.Label} must be a list.", blockId); return; }
                var max = field.MaxItems ?? DefaultMaxItems;
                if (rows.Count > max) { ctx.Add(path, "too_many_items", $"{field.Label} has at most {max} items.", blockId); return; }
                for (var i = 0; i < rows.Count; i++)
                {
                    var p = $"{path}[{i}]";
                    if (rows[i] is not JsonObject row) { ctx.Add(p, "invalid_type", "A list item must be an object.", blockId); continue; }
                    foreach (var f in field.ItemFields ?? [])
                    {
                        row.TryGetPropertyValue(f.Name, out var cell);
                        ValidateField(ctx, f, cell, $"{p}.{f.Name}", blockId);
                    }
                }
                return;
            }
        }
    }

    private static void ValidateLink(Ctx ctx, SiteField field, JsonNode? value, string path, string? blockId)
    {
        if (value is not JsonObject link) { ctx.Add(path, "invalid_type", $"{field.Label} must be a link.", blockId); return; }
        link.TryGetPropertyValue("type", out var typeNode);
        switch (AsString(typeNode))
        {
            case "page":
                link.TryGetPropertyValue("pageId", out var pageId);
                if (AsString(pageId) is not { Length: > 0 } page) ctx.Add($"{path}.pageId", "invalid_link", "A page link needs a page id.", blockId);
                else if (ctx.Pages != null && !ctx.Pages.Contains(page)) ctx.Add($"{path}.pageId", "unknown_page", "The linked page does not exist.", blockId);
                break;
            case "url":
                link.TryGetPropertyValue("url", out var urlNode);
                if (AsString(urlNode) is not { } url || !IsValidUrl(url))
                    ctx.Add($"{path}.url", "invalid_link", "Use an http(s), mailto or tel address, a path starting with / or an anchor.", blockId);
                else if (CodePointLength(url) > MaxUrlLength) ctx.Add($"{path}.url", "too_long", "The address has at most 2000 characters.", blockId);
                break;
            case "action":
                SiteActionRules.ValidateLink(link, path, ctx.Actions, (p, code, message) => ctx.Add(p, code, message, blockId));
                break;
            default:
                ctx.Add($"{path}.type", "invalid_type", "A link is a page, a url or an action.", blockId);
                break;
        }
    }
}

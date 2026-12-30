using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// Page documents (<c>{ version: 1, blocks: [...] }</c>): parsing, normalization and validation, the same rules as
/// the site engine's <c>normalizeDocument</c> and <c>validateDocument</c> (its README and vectors are the contract).
/// Documents are <see cref="JsonNode"/> trees so they keep their shape.
/// </summary>
public static class SiteDocuments
{
    public const int MaxBlocks = 300;
    public const int MaxDepth = 3;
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

    /// <summary>
    /// A copy of the document without the settings keys the catalogue does not define (list rows: the keys of the item fields),
    /// without NUL characters in any string or key, and without the keys <c>__proto__</c>, <c>constructor</c> and <c>prototype</c>
    /// at any level. Nothing else changes: invalid values stay for <see cref="Validate"/>. Not an object: returned as is.
    /// </summary>
    public static JsonNode? Normalize(JsonNode? document, SiteCatalog catalog)
    {
        if (document is not JsonObject root) return document;
        var outRoot = new JsonObject();
        var work = new Stack<Action>();
        foreach (var (key, value) in root)
        {
            if (ForbiddenKeys.Contains(key)) continue;
            var name = RemoveNul(key);
            if (key == "blocks" && value is JsonArray blocks)
            {
                var copy = new JsonArray();
                outRoot[name] = copy;
                work.Push(() => NormalizeBlocks(blocks, copy, catalog, work));
            }
            else outRoot[name] = Clean(value, work);
        }
        Drain(work);
        return outRoot;
    }

    private static void Drain(Stack<Action> work)
    {
        while (work.Count > 0) work.Pop()();
    }

    /// <summary>Copies a value, removing NULs and forbidden keys; containers are filled later from <paramref name="work"/> (no recursion).</summary>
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
                    foreach (var (k, v) in o)
                        if (!ForbiddenKeys.Contains(k)) copy[RemoveNul(k)] = Clean(v, work);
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
                if (value.GetValueKind() == JsonValueKind.String)
                {
                    var s = value.GetValue<string>();
                    return JsonValue.Create(RemoveNul(s));
                }
                return value.DeepClone();
        }
    }

    private static void NormalizeBlocks(JsonArray blocks, JsonArray into, SiteCatalog catalog, Stack<Action> work)
    {
        foreach (var block in blocks)
        {
            if (block is not JsonObject node) { into.Add(Clean(block, work)); continue; }
            var copy = new JsonObject();
            into.Add(copy);
            var def = TypeOf(node) is { } t ? catalog.Find(t) : null;
            work.Push(() =>
            {
                foreach (var (k, v) in node)
                {
                    if (ForbiddenKeys.Contains(k)) continue;
                    if (k == "settings" && v is JsonObject settings && def != null)
                        copy[k] = NormalizeFields(settings, def.Fields, work);
                    else if (k == "children" && v is JsonArray children)
                    {
                        var childCopy = new JsonArray();
                        copy[k] = childCopy;
                        work.Push(() => NormalizeBlocks(children, childCopy, catalog, work));
                    }
                    else copy[RemoveNul(k)] = Clean(v, work);
                }
            });
        }
    }

    private static JsonObject NormalizeFields(JsonObject raw, IReadOnlyList<SiteField> fields, Stack<Action> work)
    {
        var copy = new JsonObject();
        foreach (var f in fields)
        {
            if (!raw.TryGetPropertyValue(f.Name, out var v)) continue;
            if (f.Type == "list" && v is JsonArray rows)
            {
                var listCopy = new JsonArray();
                copy[f.Name] = listCopy;
                foreach (var row in rows)
                    listCopy.Add(row is JsonObject r && f.ItemFields != null ? NormalizeFields(r, f.ItemFields, work) : Clean(row, work));
            }
            else copy[f.Name] = Clean(v, work);
        }
        return copy;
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
        public HashSet<string>? Media, Forms, Pages;
        public void Add(string path, string code, string message, string? blockId = null) => Errors.Add(new SiteValidationError(path, blockId, code, message));
    }

    /// <summary>
    /// The problems of a document, in document order then catalogue field order. Run <see cref="Normalize"/> first and validate
    /// its result. <paramref name="refs"/> switches on the <c>unknown_media</c>, <c>unknown_form</c> and <c>unknown_page</c> checks.
    /// </summary>
    public static IReadOnlyList<SiteValidationError> Validate(JsonNode? document, SiteCatalog catalog, SiteRefs? refs = null)
    {
        var ctx = new Ctx { Catalog = catalog };
        if (refs != null)
        {
            ctx.Media = new HashSet<string>(refs.MediaIds, StringComparer.Ordinal);
            ctx.Forms = new HashSet<string>(refs.FormIds, StringComparer.Ordinal);
            ctx.Pages = new HashSet<string>(refs.PageIds, StringComparer.Ordinal);
        }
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
        for (var i = 0; i < blocks.Count; i++) ValidateBlock(ctx, blocks[i], $"blocks[{i}]", 1, null);
        return ctx.Errors;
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
    private static void ValidateBlock(Ctx ctx, JsonNode? node, string path, int depth, SiteBlockDefinition? parent)
    {
        if (node is not JsonObject block)
        {
            ctx.Add(path, "invalid_document", "A block must be an object.");
            return;
        }
        string? blockId = null;
        block.TryGetPropertyValue("id", out var idNode);
        if (AsString(idNode) is { } id && IsValidId(id))
        {
            blockId = id;
            if (!ctx.Ids.Add(id)) ctx.Add($"{path}.id", "duplicate_id", $"The block id \"{id}\" is used twice.", blockId);
        }
        else ctx.Add($"{path}.id", "invalid_id", "A block id has 1 to 32 characters of A-Z, a-z, 0-9, _ and -.");

        block.TryGetPropertyValue("type", out var typeNode);
        var def = AsString(typeNode) is { } typeName ? ctx.Catalog.Find(typeName) : null;
        if (def == null)
        {
            ctx.Add($"{path}.type", "unknown_block", "Unknown block type.", blockId);
            return;
        }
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

        block.TryGetPropertyValue("settings", out var settingsNode);
        if (settingsNode is not JsonObject settings)
            ctx.Add($"{path}.settings", "invalid_document", "A block must have settings (an object).", blockId);
        else
            foreach (var field in def.Fields)
            {
                settings.TryGetPropertyValue(field.Name, out var value);
                ValidateField(ctx, field, value, $"{path}.settings.{field.Name}", blockId);
            }

        if (block.TryGetPropertyValue("children", out var childrenNode))
        {
            if (childrenNode is not JsonArray children) ctx.Add($"{path}.children", "invalid_type", "children must be a list.", blockId);
            else if (children.Count > 0)
            {
                if (!def.Container) ctx.Add($"{path}.children", "not_container", $"A {def.Type} cannot have children.", blockId);
                else if (depth + 1 > MaxDepth) ctx.Add($"{path}.children", "too_deep", "Blocks can be nested three levels deep.", blockId);
                else
                    for (var k = 0; k < children.Count; k++) ValidateBlock(ctx, children[k], $"{path}.children[{k}]", depth + 1, def);
            }
        }
    }

    private static bool IsAbsent(JsonNode? v) => v == null || (v is JsonValue jv && jv.GetValueKind() == JsonValueKind.String && jv.GetValue<string>().Length == 0);

    private static void ValidateField(Ctx ctx, SiteField field, JsonNode? value, string path, string? blockId)
    {
        if (IsAbsent(value) || (field.Type == "list" && value is JsonArray { Count: 0 }))
        {
            if (field.Required) ctx.Add(path, "required", $"{field.Label} is required.", blockId);
            return;
        }
        switch (field.Type)
        {
            case "string" or "text" or "markdown":
            {
                if (AsString(value) is not { } s) { ctx.Add(path, "invalid_type", $"{field.Label} must be text.", blockId); return; }
                if (field.Type == "string" && s.AsSpan().IndexOfAny('\r', '\n') >= 0)
                { ctx.Add(path, "invalid_type", $"{field.Label} must be one line.", blockId); return; }
                var max = field.MaxLength ?? field.Type switch { "string" => 300, "text" => 2000, _ => 20000 };
                if (CodePointLength(s) > max) ctx.Add(path, "too_long", $"{field.Label} has at most {max} characters.", blockId);
                return;
            }
            case "anchor":
                if (AsString(value) is not { } a) ctx.Add(path, "invalid_type", $"{field.Label} must be text.", blockId);
                else if (!IsValidAnchor(a)) ctx.Add(path, "invalid_anchor", $"{field.Label} has 1 to 64 characters of a-z, 0-9 and -, and is not \"main\" or a name ending in -sent or -error.", blockId);
                else if (!ctx.Anchors.Add(a)) ctx.Add(path, "duplicate_anchor", $"The anchor \"{a}\" is used twice.", blockId);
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
            default:
                ctx.Add($"{path}.type", "invalid_type", "A link is a page or a url.", blockId);
                break;
        }
    }
}

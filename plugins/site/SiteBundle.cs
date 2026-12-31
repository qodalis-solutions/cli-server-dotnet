using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>The media, form, page, part, menu and palette ids a document points at.</summary>
public sealed class SiteDocumentRefs
{
    /// <summary>Media of <c>media</c> fields and of a style's <c>backgroundImage</c>.</summary>
    public HashSet<string> Media { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Forms { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Pages { get; } = new(StringComparer.Ordinal);
    /// <summary>Part ids of <c>part</c> fields (<c>shared</c> blocks).</summary>
    public HashSet<string> Parts { get; } = new(StringComparer.Ordinal);
    /// <summary>Menu ids of <c>menu</c> fields.</summary>
    public HashSet<string> Menus { get; } = new(StringComparer.Ordinal);
    /// <summary>Palette colour ids of <c>palette:&lt;id&gt;</c> style values.</summary>
    public HashSet<string> Palettes { get; } = new(StringComparer.Ordinal);
}

/// <summary>References of documents, canonical JSON and the stamp of a bundle (the Node plugin's <c>bundle.ts</c>).</summary>
public static class SiteBundles
{
    /// <summary>
    /// The media, form, page, part, menu and palette ids a document points at (by the catalogue's field types, also inside list rows; the style of every
    /// block too: a <c>backgroundImage</c> is a media id, <c>palette:&lt;id&gt;</c> a palette colour). Reads the document as it is: normalize first so a legacy
    /// <c>hideOn</c> is a style (it names no reference anyway).
    /// </summary>
    public static SiteDocumentRefs CollectRefs(JsonNode? document, SiteCatalog? catalog = null)
    {
        catalog ??= SiteCatalog.Load();
        var refs = new SiteDocumentRefs();
        void VisitValue(SiteField field, JsonNode? value)
        {
            if (value == null) return;
            var text = SiteValidation.AsString(value);
            if (field.Type == "media" && !string.IsNullOrEmpty(text)) refs.Media.Add(text);
            else if (field.Type == "form" && !string.IsNullOrEmpty(text)) refs.Forms.Add(text);
            else if (field.Type == "part" && !string.IsNullOrEmpty(text)) refs.Parts.Add(text);
            else if (field.Type == "menu" && !string.IsNullOrEmpty(text)) refs.Menus.Add(text);
            else if (field.Type == "link" && value is JsonObject link && SiteValidation.AsString(link["type"]) == "page" && SiteValidation.AsString(link["pageId"]) is { } pageId) refs.Pages.Add(pageId);
            else if (field.Type == "list" && value is JsonArray rows)
            {
                foreach (var row in rows)
                    if (row is JsonObject o)
                        foreach (var f in field.ItemFields ?? []) VisitValue(f, o[f.Name]);
            }
        }
        void Visit(JsonNode? blocks)
        {
            if (blocks is not JsonArray list) return;
            foreach (var node in list)
            {
                if (node is not JsonObject block) continue;
                var def = SiteValidation.AsString(block["type"]) is { } type ? catalog.Find(type) : null;
                var settings = block["settings"] as JsonObject;
                foreach (var field in def?.Fields ?? []) VisitValue(field, settings?[field.Name]);
                if (block["style"] is JsonObject style)
                    foreach (var (_, set) in style)
                        if (set is JsonObject keys)
                            foreach (var (key, value) in keys)
                            {
                                if (SiteValidation.AsString(value) is not { Length: > 0 } text) continue;
                                if (key == "backgroundImage") refs.Media.Add(text);
                                else if (text.StartsWith("palette:", StringComparison.Ordinal)) refs.Palettes.Add(text[8..]);
                            }
                Visit(block["children"]);
            }
        }
        if (document is JsonObject doc) Visit(doc["blocks"]);
        return refs;
    }

    private static readonly JsonSerializerOptions StringOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>JSON with the keys of every object sorted (ordinal), compact: the same value gives the same text whatever the order its keys were made in.</summary>
    public static string CanonicalJson(JsonNode? value)
    {
        var sb = new StringBuilder();
        Write(sb, value);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                break;
            case JsonObject o:
                sb.Append('{');
                var first = true;
                foreach (var key in o.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(JsonSerializer.Serialize(key, StringOptions)).Append(':');
                    Write(sb, o[key]);
                }
                sb.Append('}');
                break;
            case JsonArray a:
                sb.Append('[');
                for (var i = 0; i < a.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    Write(sb, a[i]);
                }
                sb.Append(']');
                break;
            default:
                var number = SiteValidation.AsNumber(node);
                if (number is { } d)
                    sb.Append(d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture));
                else if (SiteValidation.AsString(node) is { } s) sb.Append(JsonSerializer.Serialize(s, StringOptions));
                else sb.Append(node.ToJsonString());
                break;
        }
    }

    /// <summary>SHA-256 of the text (UTF-8) in lowercase hex.</summary>
    public static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The stamp of a bundle: SHA-256 of its canonical serialization (what the server made, so a client's build can be checked against it).</summary>
    public static string StampOf(JsonNode bundle) => Sha256(CanonicalJson(bundle));

    /// <summary>
    /// The stamp the server gives a bundle: <c>sha256(StampOf(bundle) + ":" + sourceRevision)</c>, byte-equal to the Node plugin's (the counter read before the bundle was made). It covers the content of the bundle and the feeds
    /// outside it, so a change that feeds the pages between the bundle and the upload makes it stale.
    /// </summary>
    public static string StampOf(JsonNode bundle, int sourceRevision) => Sha256($"{StampOf(bundle)}:{sourceRevision}");
}

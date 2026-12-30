using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// Parts of a site (headers, footers, shared blocks) and the <c>header</c> / <c>footer</c> choices of the site and its pages: the engine's
/// <c>validateChrome</c> and <c>validateParts</c> (vectors <c>parts.json</c>).
/// <para>A page says <c>default</c> (the site's header or footer, or the built-in one), <c>none</c> or the id of a part of that kind; the site says null
/// (the built-in one) or the id of a part. The documents of parts are validated with <see cref="SiteDocuments.Validate"/> and
/// <see cref="SitePageContext.OfPart"/>. Snippets and page templates are library items the servers keep and never send to the engine.</para>
/// </summary>
public static class SiteParts
{
    /// <summary>The kinds of part the engine renders and a bundle may hold.</summary>
    public static readonly string[] BundleKinds = ["header", "footer", "shared"];

    /// <summary>The kinds the server also keeps as library items: never in a bundle, never a reference of a block or a page.</summary>
    public static readonly string[] LibraryKinds = ["snippet", "template"];

    /// <summary>The two kinds that make up the chrome of a page (<c>header</c> and <c>footer</c>).</summary>
    public static bool IsChromeKind(string kind) => kind is "header" or "footer";

    private const int MaxReferenceLength = 64;

    private static bool IsPartId(string s)
    {
        if (s.Length is < 1 or > 64) return false;
        foreach (var c in s)
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')) return false;
        return true;
    }

    private static bool IsAbsent(JsonNode? v) => v == null || SiteValidation.AsString(v) == "";

    /// <summary>
    /// The <c>header</c> and <c>footer</c> of a page, or, with <paramref name="site"/> true, of the site. Errors, <c>header</c> first, at <c>header</c> or <c>footer</c>:
    /// not text: <c>invalid_type</c>; longer than 64 code points: <c>too_long</c>; with <paramref name="parts"/> (part id to kind) given, not a part: <c>unknown_part</c>, a part of
    /// another kind: <c>wrong_part_kind</c>. A page's <c>default</c> and <c>none</c> are fine (not for the site: there they are ids like any other). Null and '' are absent.
    /// </summary>
    public static IReadOnlyList<SiteValidationError> ValidateChrome(JsonNode? value, IReadOnlyDictionary<string, string>? parts = null, bool site = false)
    {
        var errors = new List<SiteValidationError>();
        var o = value as JsonObject;
        foreach (var kind in new[] { "header", "footer" })
        {
            var x = o?[kind];
            if (IsAbsent(x)) continue;
            if (SiteValidation.AsString(x) is not { } id) errors.Add(new SiteValidationError(kind, null, "invalid_type", $"The {kind} must be text."));
            else if (!site && id is "default" or "none") continue;
            else if (SiteDocuments.CodePointLength(id) > MaxReferenceLength) errors.Add(new SiteValidationError(kind, null, "too_long", $"The {kind} is not a valid id."));
            else if (parts != null)
            {
                if (!parts.TryGetValue(id, out var partKind)) errors.Add(new SiteValidationError(kind, null, "unknown_part", $"The {kind} does not exist."));
                else if (partKind != kind) errors.Add(new SiteValidationError(kind, null, "wrong_part_kind", $"That part is not a {kind}."));
            }
        }
        return errors;
    }

    /// <summary>
    /// The list of parts of a site (null: nothing to check): not a list: <c>invalid_type</c> at <c>parts</c>; per entry, at <c>parts[i]</c>: not an object: <c>invalid_type</c>;
    /// <c>id</c> missing: <c>required</c>, not text: <c>invalid_type</c>, not <c>[A-Za-z0-9_-]{1,64}</c>: <c>invalid_id</c>, used before: <c>duplicate_id</c> (at <c>.id</c>); <c>kind</c> missing:
    /// <c>required</c>, not header, footer or shared: <c>invalid_option</c> (at <c>.kind</c>; so a snippet or template is refused: they are not parts of a bundle).
    /// </summary>
    public static IReadOnlyList<SiteValidationError> ValidateParts(JsonNode? parts)
    {
        var errors = new List<SiteValidationError>();
        if (parts == null) return errors;
        if (parts is not JsonArray list) return [new SiteValidationError("parts", null, "invalid_type", "The parts must be a list.")];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < list.Count; i++)
        {
            var b = $"parts[{i}]";
            if (list[i] is not JsonObject p) { errors.Add(new SiteValidationError(b, null, "invalid_type", "A part must be an object.")); continue; }
            var id = p["id"];
            if (IsAbsent(id)) errors.Add(new SiteValidationError($"{b}.id", null, "required", "id is required."));
            else if (SiteValidation.AsString(id) is not { } text) errors.Add(new SiteValidationError($"{b}.id", null, "invalid_type", "id must be text."));
            else if (!IsPartId(text)) errors.Add(new SiteValidationError($"{b}.id", null, "invalid_id", "An id has 1 to 64 characters of a-z, A-Z, 0-9, _ and -."));
            else if (!seen.Add(text)) errors.Add(new SiteValidationError($"{b}.id", null, "duplicate_id", $"The id \"{text}\" is used twice."));
            var kind = p["kind"];
            if (IsAbsent(kind)) errors.Add(new SiteValidationError($"{b}.kind", null, "required", "kind is required."));
            else if (SiteValidation.AsString(kind) is not { } k || !BundleKinds.Contains(k))
                errors.Add(new SiteValidationError($"{b}.kind", null, "invalid_option", "A part is a header, a footer or a shared part."));
        }
        return errors;
    }
}

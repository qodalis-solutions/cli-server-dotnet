using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The named texts of a site (<c>site.texts</c>) and the bindings to them (port of the engine's <c>site-texts.ts</c>). A block field of type string, text or markdown can hold
/// <c>{ "bind": { "text": "name" } }</c> instead of a text; the build shows the text of the site then. This server does not render, so it only checks and stores the texts and puts them in the bundle.
/// </summary>
public static class SiteNamedTexts
{
    public const int MaxTexts = 100;
    public const int MaxLength = 2000;

    /// <summary>A text name: a-z, 0-9 and _, starting with a letter, 1 to 40 characters (<c>\z</c>, not <c>$</c>: no trailing new line).</summary>
    public static readonly Regex NamePattern = new(@"^[a-z][a-z0-9_]{0,39}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Control = new(@"[\u0000-\u0008\u000b-\u001f\u007f]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A text value of a JSON node: null when it is not a string; <paramref name="loneSurrogate"/> true when it is a string that holds a lone surrogate (which a parsed .NET node cannot give out).</summary>
    private static string? ValueOf(JsonNode? node, out bool loneSurrogate)
    {
        loneSurrogate = false;
        if (node is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.String) return null;
        try
        {
            return v.GetValue<string>();
        }
        catch (InvalidOperationException)
        {
            loneSurrogate = true;
            return null;
        }
    }

    private static bool HasLoneSurrogate(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            else if (char.IsSurrogate(s[i])) return true;
        }
        return false;
    }

    private static SiteValidationError Error(string path, string code, string message) => new(path, null, code, message);

    /// <summary>Checks one text (<c>null</c>: valid): at most 2000 characters, no control characters (new lines are fine), no lone surrogate.</summary>
    public static bool ValueIsValid(string? value) =>
        value != null && SiteDocuments.CodePointLength(value) <= MaxLength && !Control.IsMatch(value) && !HasLoneSurrogate(value);

    /// <summary>
    /// Checks <c>site.texts</c>, an object of named texts (the engine's <c>validateSiteTexts</c>): null node or absent is valid. Codes: <c>invalid_type</c>, <c>too_many_texts</c>,
    /// <c>invalid_text_name</c>, <c>invalid_text_value</c>.
    /// </summary>
    public static IReadOnlyList<SiteValidationError> Validate(JsonNode? texts, bool absent = false)
    {
        var errors = new List<SiteValidationError>();
        if (absent) return errors;
        if (texts is not JsonObject o) return [Error("texts", "invalid_type", "texts must be an object of named texts.")];
        if (o.Count > MaxTexts) errors.Add(Error("texts", "too_many_texts", $"A site has at most {MaxTexts} texts."));
        foreach (var (name, node) in o.Take(MaxTexts + 1))
        {
            if (!NamePattern.IsMatch(name))
            {
                errors.Add(Error($"texts.{(name.Length > 40 ? name[..40] : name)}", "invalid_text_name", "A text name is a-z, 0-9 and _, starting with a letter (1 to 40 characters)."));
                continue;
            }
            var value = ValueOf(node, out var lone);
            if (lone || !ValueIsValid(value))
                errors.Add(Error($"texts.{name}", "invalid_text_value", $"A text is at most {MaxLength} characters, without control characters."));
        }
        return errors;
    }

    /// <summary>The same check for the texts a site holds (a dictionary).</summary>
    public static IReadOnlyList<SiteValidationError> Validate(IReadOnlyDictionary<string, string> texts)
    {
        var node = new JsonObject();
        foreach (var (name, value) in texts) node[name] = value;
        return Validate(node);
    }

    /// <summary>The name a field value binds to (<c>{ "bind": { "text": "name" } }</c>), or null when the value is not a binding.</summary>
    public static string? Binding(JsonNode? value)
    {
        if (value is not JsonObject o || o.Count != 1 || o["bind"] is not JsonObject b) return null;
        return b.Count == 1 && ValueOf(b["text"], out _) is { } name && NamePattern.IsMatch(name) ? name : null;
    }
}

using System.Text;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Abstractions.Config;

/// <summary>
/// Validation, parsing and formatting of config values (JSON), the same rules on every server.
/// </summary>
public static class CliConfigValues
{
    private static readonly Regex DurationPattern = new(@"^(\d+)(ms|s|m|h|d)$", RegexOptions.CultureInvariant);
    private static readonly Regex UrlScheme = new(@"^[a-z][a-z0-9+.-]*://", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly (string Unit, long Ms)[] Units = [("d", 86_400_000), ("h", 3_600_000), ("m", 60_000), ("s", 1_000)];

    private static readonly HashSet<string> True = ["true", "yes", "on", "1"];
    private static readonly HashSet<string> False = ["false", "no", "off", "0"];

    /// <summary>
    /// A <c>duration</c> setting's value in milliseconds: a whole number and one unit, <c>ms</c>, <c>s</c>, <c>m</c>,
    /// <c>h</c> or <c>d</c> (<c>500ms</c>, <c>30s</c>, <c>15m</c>, <c>12h</c>, <c>7d</c>); null when it is not one.
    /// </summary>
    public static long? ParseDuration(JsonNode? value) =>
        value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? ParseDuration(v.GetValue<string>()) : null;

    /// <inheritdoc cref="ParseDuration(JsonNode?)"/>
    public static long? ParseDuration(string? text)
    {
        if (text == null) return null;
        var match = DurationPattern.Match(text.Trim());
        if (!match.Success || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            return null;
        var unit = match.Groups[2].Value switch
        {
            "ms" => 1L,
            "s" => 1_000L,
            "m" => 60_000L,
            "h" => 3_600_000L,
            _ => 86_400_000L,
        };
        try
        {
            return checked(n * unit);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>Milliseconds as a duration in the largest unit that divides them (<c>90000</c> → <c>90s</c>, <c>3600000</c> → <c>1h</c>).</summary>
    public static string FormatDuration(double ms)
    {
        if (double.IsNaN(ms) || double.IsInfinity(ms) || ms < 0) throw new ArgumentOutOfRangeException(nameof(ms), $"invalid duration: {ms}");
        var whole = (long)Math.Round(ms);
        if (whole == 0) return "0s";
        foreach (var (unit, size) in Units)
        {
            if (whole % size == 0) return $"{whole / size}{unit}";
        }
        return $"{whole}ms";
    }

    /// <summary>A duration of a <see cref="TimeSpan"/> (<see cref="FormatDuration(double)"/>).</summary>
    public static string FormatDuration(TimeSpan span) => FormatDuration(span.TotalMilliseconds);

    /// <summary>True for <c>{ "secretRef": "&lt;name&gt;" }</c>, the value that points a secret setting at a shared secret.</summary>
    public static bool IsSecretRef(JsonNode? value) =>
        value is JsonObject o && o.Count == 1 && o["secretRef"] is JsonValue v && v.TryGetValue<string>(out _);

    /// <summary>True for null, <c>''</c> and <c>[]</c>.</summary>
    public static bool IsEmpty(JsonNode? value) =>
        value == null
        || (value is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Length == 0)
        || (value is JsonArray a && a.Count == 0);

    /// <summary>The string of a JSON string; null for anything else.</summary>
    public static string? AsString(JsonNode? value) =>
        value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>The number of a JSON number; null for anything else.</summary>
    public static double? AsNumber(JsonNode? value)
    {
        if (value is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return null;
        return double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;
    }

    /// <summary>The boolean of a JSON boolean; null for anything else.</summary>
    public static bool? AsBoolean(JsonNode? value) =>
        value is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? v.GetValueKind() == JsonValueKind.True : null;

    /// <summary>The items of a JSON array of strings; null for anything else.</summary>
    public static List<string>? AsStringList(JsonNode? value)
    {
        if (value is not JsonArray array) return null;
        var items = new List<string>(array.Count);
        foreach (var item in array)
        {
            var s = AsString(item);
            if (s == null) return null;
            items.Add(s);
        }
        return items;
    }

    /// <summary>True for a whole number.</summary>
    public static bool IsInteger(JsonNode? value) => AsNumber(value) is { } d && Math.Abs(d % 1) == 0;

    /// <summary>A JSON array of strings.</summary>
    public static JsonArray StringList(IEnumerable<string> items) => new(items.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());

    /// <summary>A JSON value of a .NET value (strings, numbers, booleans, string lists, nodes).</summary>
    public static JsonNode? From(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        IEnumerable<string> list => StringList(list),
        _ => JsonSerializer.SerializeToNode(value),
    };

    /// <summary>A copy of a JSON value (so callers never share arrays or objects with a store).</summary>
    public static JsonNode? Clone(JsonNode? value) => value?.DeepClone();

    /// <summary>True when two JSON values are equal.</summary>
    public static bool AreEqual(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

    private static bool Matches(string pattern, string value)
    {
        try
        {
            return Regex.IsMatch(value, EndOfInput(pattern), RegexOptions.None, TimeSpan.FromSeconds(1));
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// The pattern with every <c>$</c> outside a character class turned into <c>\z</c>: in .NET <c>$</c> also matches before a
    /// final line break, in JavaScript it does not (<c>billing\n</c> must not match <c>^[a-z]+$</c>).
    /// </summary>
    internal static string EndOfInput(string pattern)
    {
        if (!pattern.Contains('$')) return pattern;
        var sb = new StringBuilder(pattern.Length + 4);
        var inClass = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length) { sb.Append(c).Append(pattern[++i]); continue; }
            if (c == '[') inClass = true;
            else if (c == ']') inClass = false;
            if (c == '$' && !inClass) sb.Append("\\z");
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Num(double d) => d.ToString(CultureInfo.InvariantCulture);

    private static bool IsJson(JsonNode? value, int depth = 0)
    {
        if (depth > 32) return false;
        return value switch
        {
            null => true,
            JsonArray a => a.All(v => IsJson(v, depth + 1)),
            JsonObject o => o.All(p => IsJson(p.Value, depth + 1)),
            JsonValue v => v.GetValueKind() != JsonValueKind.Number || AsNumber(v) != null,
            _ => false,
        };
    }

    /// <summary>
    /// Checks a new value against an entry's type and validation rules; the error message, or null when valid. A null
    /// value resets the setting: refused only for a <c>required</c> entry without a default. The rules:
    /// <list type="bullet">
    /// <item><c>string</c>, <c>secret</c>: a string; <c>min</c>/<c>max</c> its length, <c>pattern</c>, <c>options</c>.</item>
    /// <item><c>url</c>: an absolute URL (<c>scheme://...</c>); <c>min</c>/<c>max</c> length, <c>pattern</c>.</item>
    /// <item><c>number</c>: a finite number; <c>min</c>/<c>max</c> its value.</item>
    /// <item><c>boolean</c>: true or false. <c>enum</c>: one of <c>options</c>.</item>
    /// <item><c>string[]</c>: an array of strings; <c>min</c>/<c>max</c> the item count, <c>pattern</c> and <c>options</c> each item.</item>
    /// <item><c>duration</c>: <c>&lt;integer&gt;&lt;ms|s|m|h|d&gt;</c>; <c>min</c>/<c>max</c> in milliseconds.</item>
    /// <item><c>json</c>: any JSON value. <c>required</c>: not <c>''</c>, not <c>[]</c>.</item>
    /// </list>
    /// </summary>
    public static string? Validate(string type, CliConfigValidation? validation, JsonNode? defaultValue, JsonNode? value,
        CliConfigConnectionDeclaration? connection = null, CliConfigItems? rows = null)
    {
        var rules = validation ?? new CliConfigValidation();
        if (value == null)
            return rules.Required == true && IsEmpty(defaultValue) ? "is required" : null;
        if (rules.Required == true && IsEmpty(value)) return "is required";

        string? LengthRules(string text)
        {
            if (rules.Min is { } min && text.Length < min) return $"must be at least {Num(min)} characters";
            if (rules.Max is { } max && text.Length > max) return $"must be at most {Num(max)} characters";
            if (rules.Pattern != null && !Matches(rules.Pattern, text)) return $"must match {rules.Pattern}";
            return null;
        }

        switch (type)
        {
            case CliConfigEntryTypes.String:
            case CliConfigEntryTypes.Secret:
            {
                // A secret setting may point at a shared secret of the vault: { "secretRef": "<name>" }
                if (type == CliConfigEntryTypes.Secret && value is JsonObject)
                {
                    if (!IsSecretRef(value)) return "must be a string or { \"secretRef\": \"<name>\" }";
                    var named = value["secretRef"]!.GetValue<string>().Split('#')[0];
                    // `db@prod` names an environment record: refused like a secret that is not there
                    if (named.Contains('@')) return Qodalis.Cli.Abstractions.Secrets.CliSecretReferences.Refusal;
                    return Qodalis.Cli.Abstractions.Secrets.CliSecretConstants.IsValidName(named) ? null : "secretRef must be the name of a secret";
                }
                if (AsString(value) is not { } text) return "must be a string";
                var error = LengthRules(text);
                if (error != null) return error;
                if (rules.Options is { Count: > 0 } options && text != "" && !options.Contains(text))
                    return $"must be one of: {string.Join(", ", options)}";
                return null;
            }
            case CliConfigEntryTypes.Url:
            {
                if (AsString(value) is not { } text) return "must be a string";
                if (text == "") return null;
                if (!Uri.TryCreate(text, UriKind.Absolute, out _) || !UrlScheme.IsMatch(text)) return "must be an absolute URL";
                return LengthRules(text);
            }
            case CliConfigEntryTypes.Number:
            {
                if (AsNumber(value) is not { } n) return "must be a number";
                if (rules.Min is { } min && n < min) return $"must be at least {Num(min)}";
                if (rules.Max is { } max && n > max) return $"must be at most {Num(max)}";
                return null;
            }
            case CliConfigEntryTypes.Boolean:
                return AsBoolean(value) != null ? null : "must be true or false";
            case CliConfigEntryTypes.Enum:
            {
                if (AsString(value) is not { } text) return "must be a string";
                var options = rules.Options ?? [];
                return options.Contains(text) ? null : $"must be one of: {string.Join(", ", options)}";
            }
            case CliConfigEntryTypes.StringList:
            {
                if (AsStringList(value) is not { } items) return "must be a list of strings";
                if (rules.Min is { } min && items.Count < min) return $"must have at least {Num(min)} items";
                if (rules.Max is { } max && items.Count > max) return $"must have at most {Num(max)} items";
                foreach (var item in items)
                {
                    if (rules.Pattern != null && !Matches(rules.Pattern, item)) return $"'{item}' must match {rules.Pattern}";
                    if (rules.Options is { Count: > 0 } options && !options.Contains(item))
                        return $"'{item}' must be one of: {string.Join(", ", options)}";
                }
                return null;
            }
            case CliConfigEntryTypes.Duration:
            {
                if (ParseDuration(value) is not { } ms) return "must be a duration such as 500ms, 30s, 15m, 12h or 7d";
                if (rules.Min is { } min && ms < min) return $"must be at least {FormatDuration(min)}";
                if (rules.Max is { } max && ms > max) return $"must be at most {FormatDuration(max)}";
                return null;
            }
            case CliConfigEntryTypes.Json:
                if (!IsJson(value)) return "must be a JSON value";
                return rows != null ? ValidateItems(rows, value) : null;
            case CliConfigEntryTypes.Connection:
            {
                if (AsString(value) is not { } name) return "must be a connection name";
                if (name == "") return null;
                // none is a value of every connection setting: no connection (what the plugin did before there were connections)
                if (name == "none") return null;
                if (name == "default") return "must be a connection name, or empty for the default one";
                return CliConfigChoiceConstants.ConnectionName.IsMatch(name) ? null : "must be a connection name: letters, digits, _, . and - (at most 64 characters)";
            }
            default:
                return $"unknown type {type}";
        }
    }

    /// <summary>
    /// Checks the rows of a <c>json</c> setting declared with <c>items</c>: an array of objects (with <c>keyField</c>: an object of objects keyed by that field, a row's own
    /// <c>keyField</c> value, when present, equal to its key). Every field is checked with its type and rules; a missing <c>required</c> field and a field the declaration
    /// does not know are errors. The message names the row and the field: <c>[2].name: is required</c> (the index counts from 0; with <c>keyField</c> the row's key stands
    /// in its place: <c>[main].endpoint: ...</c>).
    /// </summary>
    public static string? ValidateItems(CliConfigItems items, JsonNode? value)
    {
        var rows = new List<(string Id, JsonNode? Row)>();
        if (items.KeyField != null)
        {
            if (value is not JsonObject keyed) return $"must be an object keyed by {items.KeyField}";
            foreach (var (k, row) in keyed) rows.Add((k, row));
        }
        else
        {
            if (value is not JsonArray array) return "must be a list of rows";
            for (var i = 0; i < array.Count; i++) rows.Add((i.ToString(CultureInfo.InvariantCulture), array[i]));
        }
        var known = items.Fields.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, node) in rows)
        {
            var at = $"[{id}]";
            if (node is not JsonObject row) return $"{at}: must be an object";
            if (items.KeyField != null)
            {
                if (row.TryGetPropertyValue(items.KeyField, out var own) && own != null && AsString(own) != id)
                    return $"{at}.{items.KeyField}: must equal the key '{id}'";
                var keyDefinition = items.Fields.FirstOrDefault(f => f.Key == items.KeyField);
                if (keyDefinition != null && ValidateField(keyDefinition, JsonValue.Create(id)) is { } keyError) return $"{at}.{items.KeyField}: {keyError}";
            }
            foreach (var key in row.Select(p => p.Key)) if (!known.Contains(key)) return $"{at}.{key}: unknown field";
            foreach (var field in items.Fields)
            {
                var has = row.TryGetPropertyValue(field.Key, out var present);
                if (field.Key == items.KeyField && !has) continue;
                if ((!has || present == null || AsString(present) == "") && (field.Required || field.Validation?.Required == true) && IsEmpty(field.Default))
                    return $"{at}.{field.Key}: is required";
                if (!has) continue;
                if (ValidateField(field, present) is { } error) return $"{at}.{field.Key}: {error}";
            }
        }
        return null;
    }

    private static string? ValidateField(CliConfigSettingDefinition field, JsonNode? value) =>
        Validate(field.Type, field.Validation, field.Default, value, field.Connection, field.Items);

    /// <summary>Validates a value against an entry (<see cref="Validate(string, CliConfigValidation?, JsonNode?, JsonNode?, CliConfigConnectionDeclaration?, CliConfigItems?)"/>).</summary>
    public static string? Validate(CliConfigEntry entry, JsonNode? value) =>
        Validate(entry.Type, entry.Validation, entry.Default, value, entry.Connection, entry.Items);

    /// <summary>
    /// A value typed in the terminal (<c>config set cors.cors.allowedOrigins a,b</c>) as the entry's type:
    /// <c>number</c> parsed, <c>boolean</c> from true/false/yes/no/on/off/1/0, <c>string[]</c> from a JSON array or a
    /// comma-separated list, <c>json</c> parsed, anything else as typed. Throws <see cref="FormatException"/> with the
    /// reason when the text does not parse.
    /// </summary>
    public static JsonNode? ParseInput(string type, string text)
    {
        var trimmed = text.Trim();
        switch (type)
        {
            case CliConfigEntryTypes.Number:
            {
                if (trimmed == "" || !double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n))
                    throw new FormatException("must be a number");
                return n % 1 == 0 && Math.Abs(n) < 9e15 ? JsonValue.Create((long)n) : JsonValue.Create(n);
            }
            case CliConfigEntryTypes.Boolean:
            {
                var lower = trimmed.ToLowerInvariant();
                if (True.Contains(lower)) return JsonValue.Create(true);
                if (False.Contains(lower)) return JsonValue.Create(false);
                throw new FormatException("must be true or false");
            }
            case CliConfigEntryTypes.StringList:
            {
                if (trimmed.StartsWith('['))
                {
                    JsonNode? parsed;
                    try
                    {
                        parsed = JsonNode.Parse(trimmed);
                    }
                    catch (JsonException)
                    {
                        throw new FormatException("must be a JSON array or a comma-separated list");
                    }
                    if (parsed is not JsonArray) throw new FormatException("must be a JSON array or a comma-separated list");
                    return parsed;
                }
                return StringList(trimmed == "" ? [] : trimmed.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0));
            }
            case CliConfigEntryTypes.Json:
                try
                {
                    return JsonNode.Parse(trimmed);
                }
                catch (JsonException)
                {
                    throw new FormatException("must be JSON");
                }
            default:
                return JsonValue.Create(text);
        }
    }

    /// <summary>The entry type of a value of a free key (a <c>custom</c> section): number, boolean, string[], json or string.</summary>
    public static string InferType(JsonNode? value) => value switch
    {
        JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => CliConfigEntryTypes.Boolean,
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => CliConfigEntryTypes.Number,
        JsonArray => AsStringList(value) != null ? CliConfigEntryTypes.StringList : CliConfigEntryTypes.Json,
        JsonObject => CliConfigEntryTypes.Json,
        _ => CliConfigEntryTypes.String,
    };
}

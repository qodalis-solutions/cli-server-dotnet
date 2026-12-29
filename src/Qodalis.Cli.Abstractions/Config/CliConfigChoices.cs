using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Abstractions.Config;

// Choice providers, the connection setting type and the hints a form takes (spec 2026-12-28-connections-and-secrets-design.md, 2.5 and 3b). The same JSON on
// the Node, .NET and Python servers.

/// <summary>One option a choice provider offers for a setting (the Console shows <c>label</c>, <c>description</c> and <c>badge</c>, stores <c>value</c>).</summary>
public sealed class CliConfigChoice
{
    [JsonPropertyName("value")] public required string Value { get; init; }

    [JsonPropertyName("label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; init; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonPropertyName("group")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Group { get; init; }

    [JsonPropertyName("badge")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Badge { get; init; }

    [JsonPropertyName("disabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Disabled { get; init; }
}

/// <summary>A setting whose value is picked from a provider's list: <c>string</c> (one) or <c>string[]</c> (several).</summary>
public sealed class CliConfigChoicesDeclaration
{
    /// <summary>The id the provider was registered with (<c>AddChoiceProvider(id, ...)</c>): <c>connections</c>, <c>permissions</c>, <c>docker.hosts</c>.</summary>
    [JsonPropertyName("provider")] public required string Provider { get; init; }

    /// <summary>Passed to the provider as <c>params</c> (as text).</summary>
    [JsonPropertyName("params")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonNode?>? Params { get; init; }

    /// <summary>The list is a suggestion: a value that is not in it is accepted (patterns and names that do not exist yet).</summary>
    [JsonPropertyName("allowCustom")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AllowCustom { get; init; }

    /// <summary>For a flow step input, a job input or a parameter: takes a provider parameter from another input of the same form. The client resolves it; the server only carries it.</summary>
    [JsonPropertyName("paramsFrom")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? ParamsFrom { get; init; }
}

/// <summary>How a provider is registered.</summary>
public sealed class CliChoiceProviderOptions
{
    /// <summary>The caller must hold any one of these permissions; without it the answer is an empty list (not an error), so a form degrades to free text.</summary>
    public IReadOnlyList<string>? Permission { get; init; }

    /// <summary>Replaces a provider of the same id (a plugin that starts again).</summary>
    public bool Replace { get; init; }
}

/// <summary>What a choice provider is asked.</summary>
public sealed class CliConfigChoiceRequest
{
    /// <summary>The text the person typed; the registry filters the answer by it on <c>value</c> and <c>label</c>.</summary>
    public string? Q { get; init; }

    public IReadOnlyDictionary<string, string> Params { get; init; } = new Dictionary<string, string>();

    /// <summary>Who asks: a list never shows what the caller may not see or grant.</summary>
    public CliConfigContext? Caller { get; init; }
}

/// <summary>A choice provider: the options, for the caller.</summary>
public delegate Task<IReadOnlyList<CliConfigChoice>> CliConfigChoiceProvider(CliConfigChoiceRequest request);

/// <summary>A setting that is shown only while another setting of the same section has a value (a hidden setting is not required and keeps its stored value).</summary>
[JsonConverter(typeof(CliConfigVisibleWhenConverter))]
public sealed class CliConfigVisibleWhen
{
    /// <summary>A setting of the same section.</summary>
    [JsonPropertyName("key")] public required string Key { get; init; }

    [JsonPropertyName("equals")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode? EqualsValue { get; init; }

    /// <summary>Holds when the setting has no value (<c>"equals": null</c> on the wire): a switch never set counts as off.</summary>
    [JsonIgnore]
    public bool EqualsNull { get; init; }

    [JsonPropertyName("in")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<JsonNode?>? In { get; init; }

    [JsonPropertyName("notEmpty")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? NotEmpty { get; init; }

    /// <summary>The text starts with one of these (<c>tcp://</c>, <c>https://</c>). A Console that does not know it shows the setting whenever the other conditions hold.</summary>
    [JsonPropertyName("startsWith")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? StartsWith { get; init; }

    /// <summary>Holds when any one of these holds (each on its own setting): for a setting several others switch on. A Console that does not know it shows the setting.</summary>
    [JsonPropertyName("anyOf")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CliConfigVisibleWhen>? AnyOf { get; init; }

    /// <summary>Whether the condition holds, given the value of a setting of the section.</summary>
    public bool Holds(Func<string, JsonNode?> valueOf)
    {
        var value = valueOf(Key);
        if (EqualsValue != null && !JsonNode.DeepEquals(value, EqualsValue)) return false;
        if (EqualsNull && value != null && value.GetValueKind() != System.Text.Json.JsonValueKind.Null) return false;
        if (In != null && !In.Any(v => JsonNode.DeepEquals(v, value))) return false;
        if (NotEmpty == true && CliConfigValues.IsEmpty(value)) return false;
        if (StartsWith != null && !(CliConfigValues.AsString(value) is { } text && StartsWith.Any(prefix => text.StartsWith(prefix, StringComparison.Ordinal)))) return false;
        if (AnyOf != null && !AnyOf.Any(c => c.Holds(valueOf))) return false;
        return true;
    }
}

/// <summary>A <c>json</c> setting edited as rows: one input per field; the stored value stays the same JSON (an array, or with <see cref="KeyField"/> an object keyed by that field).</summary>
public sealed class CliConfigItems
{
    public required List<CliConfigSettingDefinition> Fields { get; init; }

    public string? KeyField { get; init; }

    /// <summary>The declaration as the API and the manifest carry it: the fields as data (their functions left out).</summary>
    public JsonObject ToJson()
    {
        var fields = new JsonArray();
        foreach (var field in Fields) fields.Add(field.ToData());
        var o = new JsonObject { ["fields"] = fields };
        if (KeyField != null) o["keyField"] = KeyField;
        return o;
    }
}

/// <summary>A <c>connection</c> setting: which connection it takes (resolution, existence and kind checks come with the connections service).</summary>
/// <summary>A <c>connection</c> setting of a stored provider and what it names now.</summary>
public sealed record CliConnectionSetting(string Section, string Key, string Value, CliConfigConnectionDeclaration Connection, bool RequiresRestart);

public sealed class CliConfigConnectionDeclaration
{
    /// <summary>The kind of connection (<c>sql</c>, <c>redis</c>, ...).</summary>
    [JsonPropertyName("kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; init; }

    /// <summary>The connection types it accepts.</summary>
    [JsonPropertyName("types")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Types { get; init; }

    /// <summary>The Console offers <c>None</c> on the form. <c>none</c> is a valid value of every connection setting; this says the form shows it.</summary>
    [JsonPropertyName("optional")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Optional { get; init; }

    /// <summary>What <c>none</c> is called where the choice provider lists it (<c>None (in memory)</c>); without it the provider offers <c>None</c>.</summary>
    [JsonPropertyName("noneLabel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NoneLabel { get; init; }

    /// <summary>The old settings this one replaces: the per-plugin upgrade step converts them once.</summary>
    [JsonPropertyName("legacy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CliConnectionLegacy? Legacy { get; init; }
}

/// <summary>How an old plugin version's settings become a connection (the per-plugin upgrade step; the old keys are no longer settings, their stored values are read raw).</summary>
public sealed class CliConnectionLegacy
{
    /// <summary>The old key that held the URL, connection string or file.</summary>
    [JsonPropertyName("from")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? From { get; init; }

    /// <summary>A fixed connection type.</summary>
    [JsonPropertyName("type")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Type { get; init; }

    /// <summary>The old key that held the dialect (the connection type).</summary>
    [JsonPropertyName("typeFrom")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TypeFrom { get; init; }

    /// <summary>The type when the old key holds nothing (the old setting's default).</summary>
    [JsonPropertyName("typeDefault")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TypeDefault { get; init; }

    /// <summary>The old key that held the connection's name; the plugin id when it is absent or not a valid name.</summary>
    [JsonPropertyName("nameFrom")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NameFrom { get; init; }

    /// <summary>The name when the old key holds nothing (the old setting's default).</summary>
    [JsonPropertyName("nameDefault")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NameDefault { get; init; }

    /// <summary>Old key to connection field (a MongoDB database, an Elasticsearch node).</summary>
    [JsonPropertyName("extra")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? Extra { get; init; }

    /// <summary>Connection fields the old plugin filled in itself when its settings held nothing for them (SQLite's file in its data folder): used when the plugin had other settings stored.</summary>
    [JsonPropertyName("fieldDefaults")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? FieldDefaults { get; init; }

    /// <summary>What an empty old value resolved to: <c>none</c>, <c>default</c>, or a fixed connection name (written only when that connection exists).</summary>
    [JsonPropertyName("emptyMeans")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? EmptyMeans { get; init; }

    /// <summary>
    /// .NET only: what an empty old value resolved to by the old connection type (the old <c>typeFrom</c> value, else <c>typeDefault</c>, else <c>type</c>) as a connection name, written
    /// only when that connection exists; checked before <see cref="EmptyMeans"/>. An EF Core store whose old dialect was <c>mssql</c> with an empty connection string used the
    /// <c>database-mssql</c> plugin's connection: <c>{ "mssql": "database-mssql", "postgres": "database-postgres" }</c>.
    /// </summary>
    [JsonPropertyName("emptyMeansByType")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? EmptyMeansByType { get; init; }
}

/// <summary>
/// What a data explorer provider plugin converts when it moves from settings (one source: its name, a connection string, readOnly, timeoutMs, maxRows) to source types: the connection
/// the old keys described becomes a connection (<see cref="Connection"/>) and the rest a stored source that keeps the old name, once, in the per-plugin upgrade.
/// </summary>
public sealed class CliLegacySourceDeclaration
{
    /// <summary>The old key that held the source's name.</summary>
    public required string NameFrom { get; init; }

    /// <summary>The name when the old key holds nothing (the old setting's default).</summary>
    public string? NameDefault { get; init; }

    /// <summary>The old key that held the description.</summary>
    public string? DescriptionFrom { get; init; }

    /// <summary>Old key to source field (<c>readOnly</c>, <c>timeoutMs</c>, <c>maxRows</c>).</summary>
    public IReadOnlyDictionary<string, string> Options { get; init; } = new Dictionary<string, string>();

    /// <summary>How the old keys become a connection (the same declaration a <c>connection</c> setting has).</summary>
    public CliConnectionLegacy? Connection { get; init; }

    /// <summary>
    /// .NET only: old values of the type key (<see cref="CliConnectionLegacy.TypeFrom"/>) this plugin does not serve, by value, with the package that does (an old SQLite plugin settings file
    /// that named <c>postgres</c>): such an install is left as it is with a warning, never converted.
    /// </summary>
    public IReadOnlyDictionary<string, string>? OtherEngines { get; init; }
}

/// <summary>What a stored <c>connection</c> value stands for now (<c>resolved</c> of the config API entry).</summary>
public sealed record CliConfigResolvedConnection(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("isDefault")] bool IsDefault);

/// <summary>What the connections service adds to the config API (set by the core once it exists; until then a <c>connection</c> setting is checked for syntax only).</summary>
public interface ICliConfigConnectionHook
{
    /// <summary>The reason a name is not accepted by the declaration (it does not exist, wrong kind), or null.</summary>
    Task<string?> CheckAsync(CliConfigConnectionDeclaration declaration, string value);

    /// <summary>What the stored value stands for (<c>''</c> is the default of the kind, <c>none</c> nothing); null for nothing.</summary>
    CliConfigResolvedConnection? Resolve(CliConfigConnectionDeclaration declaration, string value);
}

/// <summary>Constants of the choice providers and of the <c>connection</c> setting type.</summary>
public static class CliConfigChoiceConstants
{
    /// <summary>The most options one answer carries.</summary>
    public const int MaxChoices = 50;

    /// <summary>The id of a choice provider: lower-case letters, digits, <c>_</c>, <c>-</c> and <c>.</c> (<c>docker.hosts</c>).</summary>
    public static readonly Regex ProviderId = new("^[a-z0-9][a-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant);

    /// <summary>A connection name: letters, digits, <c>_</c>, <c>.</c> and <c>-</c> (never <c>none</c> or <c>default</c>).</summary>
    public static readonly Regex ConnectionName = new("^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant);
}

/// <summary>Writes a condition as Node does (key, equals, in, notEmpty, startsWith, anyOf), <c>"equals": null</c> included.</summary>
public sealed class CliConfigVisibleWhenConverter : JsonConverter<CliConfigVisibleWhen>
{
    public override CliConfigVisibleWhen? Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        var node = JsonNode.Parse(ref reader) as JsonObject ?? throw new System.Text.Json.JsonException("a visibleWhen is an object");
        return From(node, options);
    }

    private static CliConfigVisibleWhen From(JsonObject o, System.Text.Json.JsonSerializerOptions options) => new()
    {
        Key = o["key"]!.GetValue<string>(),
        EqualsValue = o["equals"]?.DeepClone(),
        EqualsNull = o.ContainsKey("equals") && o["equals"] == null,
        In = o["in"] is JsonArray a ? a.Select(v => v?.DeepClone()).ToList() : null,
        NotEmpty = o["notEmpty"]?.GetValue<bool>(),
        StartsWith = o["startsWith"] is JsonArray s ? s.Select(v => v!.GetValue<string>()).ToList() : null,
        AnyOf = o["anyOf"] is JsonArray any ? any.Select(v => From(v!.AsObject(), options)).ToList() : null,
    };

    public override void Write(System.Text.Json.Utf8JsonWriter writer, CliConfigVisibleWhen value, System.Text.Json.JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("key", value.Key);
        if (value.EqualsNull) writer.WriteNull("equals");
        else if (value.EqualsValue != null) { writer.WritePropertyName("equals"); value.EqualsValue.WriteTo(writer); }
        if (value.In != null)
        {
            writer.WriteStartArray("in");
            foreach (var v in value.In) { if (v == null) writer.WriteNullValue(); else v.WriteTo(writer); }
            writer.WriteEndArray();
        }
        if (value.NotEmpty != null) writer.WriteBoolean("notEmpty", value.NotEmpty.Value);
        if (value.StartsWith != null)
        {
            writer.WriteStartArray("startsWith");
            foreach (var v in value.StartsWith) writer.WriteStringValue(v);
            writer.WriteEndArray();
        }
        if (value.AnyOf != null)
        {
            writer.WriteStartArray("anyOf");
            foreach (var c in value.AnyOf) Write(writer, c, options);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }
}

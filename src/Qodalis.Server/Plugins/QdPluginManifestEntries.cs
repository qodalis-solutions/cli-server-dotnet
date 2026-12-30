using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Plugins;

namespace Qodalis.Server.Plugins;

/// <summary>
/// The settings of a plugin as <c>qodalis.json</c> carries them (<c>config.entries</c>, the Node manifest's <c>QdPluginConfigManifestEntry</c>: the same
/// camelCase fields) and as the server declares them in C# (<see cref="QdConfigSettingDefinition"/>): the two directions of the one mapping, so the file a
/// plugin ships is what its code declares (the generator writes it, a test fails when it is behind).
/// </summary>
public static class QdPluginManifestEntries
{
    private static string? Str(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static bool Flag(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    private static T? Read<T>(JsonNode? node) where T : class
    {
        if (node == null) return null;
        try
        {
            return node.Deserialize<T>();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The definition a manifest entry stands for (null when it has no key). A field of the wrong type is ignored.</summary>
    public static QdConfigSettingDefinition? DefinitionOf(JsonObject entry)
    {
        if (Str(entry["key"]) is not { Length: > 0 } key) return null;
        QdConfigItems? items = null;
        if (entry["items"] is JsonObject rows && rows["fields"] is JsonArray fields)
            items = new QdConfigItems { Fields = [.. fields.OfType<JsonObject>().Select(DefinitionOf).OfType<QdConfigSettingDefinition>()], KeyField = Str(rows["keyField"]) };
        return new QdConfigSettingDefinition
        {
            Key = key,
            Label = Str(entry["label"]),
            Description = Str(entry["description"]),
            Type = Str(entry["type"]) ?? QdConfigEntryTypes.String,
            Default = entry["default"]?.DeepClone(),
            Source = Str(entry["source"]),
            Mutable = entry["mutable"] is not JsonValue m || m.GetValueKind() != JsonValueKind.False,
            RequiresRestart = Flag(entry["requiresRestart"]),
            Sensitive = Flag(entry["sensitive"]),
            Required = Flag(entry["required"]),
            Validation = Read<QdConfigValidation>(entry["validation"]),
            Editor = Str(entry["editor"]),
            Choices = Read<QdConfigChoicesDeclaration>(entry["choices"]),
            Connection = Read<QdConfigConnectionDeclaration>(entry["connection"]),
            Placeholder = Str(entry["placeholder"]),
            Unit = Str(entry["unit"]),
            Group = Str(entry["group"]),
            Advanced = Flag(entry["advanced"]),
            VisibleWhen = Read<QdConfigVisibleWhen>(entry["visibleWhen"]),
            Items = items,
        };
    }

    /// <summary>
    /// The <c>config</c> object of a manifest for these settings, as <c>qdPluginConfigManifest</c> writes it on the Node server (same fields, same order):
    /// <c>entries</c>, and <c>needsConfiguration: true</c> when a setting is required with an empty default.
    /// </summary>
    public static JsonObject ConfigOf(IEnumerable<QdConfigSettingDefinition> settings, IReadOnlyCollection<string>? setupRequired = null)
    {
        var entries = new JsonArray();
        var needs = false;
        foreach (var s in settings)
        {
            var sensitive = s.Type == QdConfigEntryTypes.Secret || s.Sensitive;
            var required = s.Required || s.Validation?.Required == true || setupRequired?.Contains(s.Key) == true;
            var e = new JsonObject { ["key"] = s.Key };
            if (s.Label != null) e["label"] = s.Label;
            if (s.Description != null) e["description"] = s.Description;
            e["type"] = s.Type;
            e["default"] = sensitive ? null : s.Default?.DeepClone();
            if (s.Validation != null) e["validation"] = JsonSerializer.SerializeToNode(s.Validation);
            if (required) e["required"] = true;
            if (s.RequiresRestart) e["requiresRestart"] = true;
            if (sensitive) e["sensitive"] = true;
            if (!string.IsNullOrEmpty(s.Editor)) e["editor"] = s.Editor;
            if (s.Choices != null) e["choices"] = JsonSerializer.SerializeToNode(s.Choices);
            if (s.Connection != null) e["connection"] = JsonSerializer.SerializeToNode(s.Connection);
            if (s.Placeholder != null) e["placeholder"] = s.Placeholder;
            if (s.Unit != null) e["unit"] = s.Unit;
            if (s.Group != null) e["group"] = s.Group;
            if (s.Advanced) e["advanced"] = true;
            if (s.VisibleWhen != null) e["visibleWhen"] = JsonSerializer.SerializeToNode(s.VisibleWhen);
            if (s.Items != null) e["items"] = s.Items.ToJson();
            entries.Add(e);
            if (required && IsEmptyDefault(e["default"])) needs = true;
        }
        var config = new JsonObject { ["entries"] = entries };
        if (needs) config["needsConfiguration"] = true;
        return config;
    }

    private static bool IsEmptyDefault(JsonNode? value) => value == null
        || (value is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Trim().Length == 0)
        || (value is JsonArray a && a.Count == 0);
}

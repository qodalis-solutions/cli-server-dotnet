using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Config;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>A setting of a Console plugin (<c>qodalis.config.entries</c> of its package.json, <c>config.entries</c> of its version record).</summary>
public sealed class ConsolePluginConfigEntry
{
    [JsonPropertyName("key")] public required string Key { get; init; }

    [JsonPropertyName("label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; init; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    /// <summary>One of <see cref="ConsolePluginConfigs.Types"/> (every config entry type but <c>secret</c>).</summary>
    [JsonPropertyName("type")] public required string Type { get; init; }

    /// <summary>Null when none.</summary>
    [JsonPropertyName("default")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public JsonNode? Default { get; init; }

    [JsonPropertyName("validation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QdConfigValidation? Validation { get; init; }

    /// <summary>The error of <paramref name="value"/> for this setting (the config providers' validation), or null.</summary>
    public string? Check(JsonNode? value) => QdConfigValues.Validate(Type, Validation, Default, value);
}

/// <summary>A Console plugin's settings.</summary>
public sealed class ConsolePluginConfig
{
    [JsonPropertyName("entries")] public required IReadOnlyList<ConsolePluginConfigEntry> Entries { get; init; }

    public ConsolePluginConfigEntry? Entry(string key) => Entries.FirstOrDefault(e => e.Key == key);
}

/// <summary>A Console plugin's settings the marketplace published are not acceptable: <see cref="Exception.Message"/> says why.</summary>
public sealed class ConsolePluginConfigException(string message) : Exception(message);

/// <summary>The rules of a Console plugin's settings, the same as the marketplace's.</summary>
public static partial class ConsolePluginConfigs
{
    /// <summary>The config provider of the Console plugins' settings: one section per installed plugin with settings.</summary>
    public const string ProviderId = "console-plugins";

    /// <summary>The most settings a Console plugin may declare.</summary>
    public const int MaxEntries = 50;

    /// <summary>The most bytes a Console plugin's <c>config</c> may have as JSON.</summary>
    public const int MaxBytes = 32 * 1024;

    /// <summary>The types a setting may have: every config entry type but <c>secret</c> (a Console plugin runs in the browser).</summary>
    public static readonly IReadOnlyList<string> Types =
    [
        QdConfigEntryTypes.String, QdConfigEntryTypes.Number, QdConfigEntryTypes.Boolean, QdConfigEntryTypes.StringList,
        QdConfigEntryTypes.Enum, QdConfigEntryTypes.Json, QdConfigEntryTypes.Duration, QdConfigEntryTypes.Url,
    ];

    /// <summary>A setting's key: a letter, then letters, digits, <c>_</c>, <c>.</c> and <c>-</c> (at most 64).</summary>
    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9_.-]{0,63}\z")]
    public static partial Regex Key();

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static bool IsString(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String;

    private static string Text(JsonNode? node) => node switch
    {
        null => "null",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => node.ToJsonString(Compact),
    };

    private static bool ValidRegex(string pattern)
    {
        try
        {
            _ = new Regex(pattern);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>A setting's validation rules, checked and copied (unknown rules dropped). Throws with the reason.</summary>
    private static QdConfigValidation? ParseValidation(JsonNode? raw, string key)
    {
        if (raw == null) return null;
        if (raw is not JsonObject o) throw new ConsolePluginConfigException($"{key}: validation must be an object");
        var rules = new QdConfigValidation();
        foreach (var rule in new[] { "min", "max" })
        {
            if (!o.TryGetPropertyValue(rule, out var value)) continue;
            if (value is not JsonValue v || v.GetValueKind() != JsonValueKind.Number || !double.IsFinite(v.GetValue<double>()))
                throw new ConsolePluginConfigException($"{key}: validation.{rule} must be a number");
            if (rule == "min") rules.Min = v.GetValue<double>();
            else rules.Max = v.GetValue<double>();
        }
        if (rules.Min > rules.Max) throw new ConsolePluginConfigException($"{key}: validation.min is above validation.max");
        if (o.TryGetPropertyValue("pattern", out var pattern))
        {
            if (!IsString(pattern) || pattern!.GetValue<string>().Length > 500 || !ValidRegex(pattern.GetValue<string>()))
                throw new ConsolePluginConfigException($"{key}: validation.pattern must be a regular expression");
            rules.Pattern = pattern.GetValue<string>();
        }
        if (o.TryGetPropertyValue("options", out var options))
        {
            if (options is not JsonArray list || list.Count > 200 || list.Any(i => !IsString(i)))
                throw new ConsolePluginConfigException($"{key}: validation.options must be a list of strings");
            rules.Options = list.Select(i => i!.GetValue<string>()).ToList();
        }
        if (o.TryGetPropertyValue("required", out var required))
        {
            if (required is not JsonValue r || r.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                throw new ConsolePluginConfigException($"{key}: validation.required must be true or false");
            rules.Required = r.GetValue<bool>();
        }
        return rules.Min == null && rules.Max == null && rules.Pattern == null && rules.Options == null && rules.Required == null ? null : rules;
    }

    /// <summary>
    /// A Console plugin's <c>config</c> as the marketplace publishes it (<c>{ entries: [...] }</c>), checked as strictly
    /// as the marketplace does: at most 50 entries with unique keys (<c>^[a-zA-Z][a-zA-Z0-9_.-]{0,63}$</c>), the types of
    /// the config providers but <c>secret</c> (a Console plugin runs in the browser: it cannot keep one), an
    /// <c>enum</c> with its options, defaults that pass their own validation, at most 32 KB of JSON. Null for no settings
    /// (null or no entries); throws <see cref="ConsolePluginConfigException"/> with the reason for a bad one. Unknown
    /// fields are dropped.
    /// </summary>
    public static ConsolePluginConfig? Parse(JsonNode? raw)
    {
        try
        {
            return ParseConfig(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            // JSON the parser accepted but cannot read (duplicate keys, ...)
            throw new ConsolePluginConfigException("config must be JSON");
        }
    }

    private static ConsolePluginConfig? ParseConfig(JsonNode? raw)
    {
        if (raw == null) return null;
        if (raw is not JsonObject o) throw new ConsolePluginConfigException("config must be an object");
        if (Encoding.UTF8.GetByteCount(raw.ToJsonString(Compact)) > MaxBytes) throw new ConsolePluginConfigException("config is larger than 32 KB");
        var rawEntries = o["entries"] ?? new JsonArray();
        if (rawEntries is not JsonArray list) throw new ConsolePluginConfigException("config.entries must be a list");
        if (list.Count > MaxEntries) throw new ConsolePluginConfigException($"config has more than {MaxEntries} entries");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<ConsolePluginConfigEntry>();
        foreach (var node in list)
        {
            if (node is not JsonObject e) throw new ConsolePluginConfigException("every config entry must be an object");
            var keyNode = e["key"];
            if (!IsString(keyNode) || !Key().IsMatch(keyNode!.GetValue<string>()))
                throw new ConsolePluginConfigException($"invalid config key: {Text(keyNode)}");
            var key = keyNode.GetValue<string>();
            if (!keys.Add(key)) throw new ConsolePluginConfigException($"duplicate config key: {key}");
            var typeNode = e["type"];
            if (IsString(typeNode) && typeNode!.GetValue<string>() == QdConfigEntryTypes.Secret)
                throw new ConsolePluginConfigException($"{key}: secret settings are not allowed (a Console plugin runs in the browser)");
            if (!IsString(typeNode) || !Types.Contains(typeNode!.GetValue<string>()))
                throw new ConsolePluginConfigException($"{key}: unknown type {Text(typeNode)}");
            var type = typeNode.GetValue<string>();
            foreach (var field in new[] { "label", "description" })
            {
                if (e[field] != null && !IsString(e[field])) throw new ConsolePluginConfigException($"{key}: {field} must be a string");
            }
            var validation = ParseValidation(e["validation"], key);
            if (type == QdConfigEntryTypes.Enum && validation?.Options is not { Count: > 0 })
                throw new ConsolePluginConfigException($"{key}: an enum needs validation.options");
            var entry = new ConsolePluginConfigEntry
            {
                Key = key,
                Label = IsString(e["label"]) ? e["label"]!.GetValue<string>() : null,
                Description = IsString(e["description"]) ? e["description"]!.GetValue<string>() : null,
                Type = type,
                Default = e["default"]?.DeepClone(),
                Validation = validation,
            };
            if (entry.Check(entry.Default) is { } error) throw new ConsolePluginConfigException($"{key}: the default {error}");
            entries.Add(entry);
        }
        return entries.Count > 0 ? new ConsolePluginConfig { Entries = entries } : null;
    }

    /// <summary>
    /// Values given for a plugin's settings (<c>config</c> of an install or update): per-key errors, the config
    /// providers' validation (<c>unknown setting</c>, the type and rules); empty when valid. Null keeps a setting at its default.
    /// </summary>
    public static Dictionary<string, string> ValidateValues(ConsolePluginConfig? config, IEnumerable<KeyValuePair<string, JsonNode?>> values)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            if (config?.Entry(key) is not { } entry) errors[key] = "unknown setting";
            else if (entry.Check(value) is { } error) errors[key] = error;
        }
        return errors;
    }
}

/// <summary>
/// <c>console-plugins</c>: the settings of the Console plugins installed from
/// the marketplace, one section per plugin with settings (its page id, its title), the entries of the installed version
/// with their defaults. Writable through the config API, the <c>config</c> command and MCP like any provider (validation,
/// versions, audit, <c>config:changed</c>). Its store is resolved the usual way: the host's store for
/// <c>console-plugins</c>, else the server's default store.
/// </summary>
public sealed class ConsolePluginsConfigProvider : IQdConfigProvider, IQdConfigWriter, IQdConfigStoreAttachable, IQdReloadableConfigProvider
{
    private sealed record PluginSection(string Id, string Title, ConsolePluginConfig Config, string? Description);

    // Sections in the order the plugins were registered
    private readonly List<PluginSection> _sections = [];
    private readonly Dictionary<string, QdConfigStoredSection> _cache = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    /// <summary>Reloads and saves of one section run one at a time (contract 36).</summary>
    private readonly QdSectionQueue _queue = new();
    private IQdConfigStore? _attached;
    private IQdConfigStore? _fallback;

    public string Id => ConsolePluginConfigs.ProviderId;
    public string Title => "Console plugins";
    public string? Description => "Settings of the Console plugins installed from the plugin store";

    /// <summary>Where the copy of the old values is logged (the admin plugin sets it).</summary>
    public ILogger Logger { get; set; } = NullLogger.Instance;
    public int Order => 85;

    /// <summary>Changes are saved to its config store.</summary>
    public QdConfigProviderStorage? Storage { get; } = QdConfigStoreHelpers.StoreStorage();

    /// <summary>The admin plugin subscribes to <c>config:changed</c> for this provider (contract 35.2); the core leaves it to it.</summary>
    public string? ReloadSource => "admin";

    /// <summary>Another copy changed a section: reads it again from the store. Whether the values differ; a store that cannot be read keeps the old ones and throws.</summary>
    public Task<bool> ReloadSectionAsync(string sectionId, CancellationToken cancellationToken = default)
    {
        if (Section(sectionId) == null) return Task.FromResult(false);
        return _queue.RunAsync(sectionId, () => ReloadNowAsync(sectionId, cancellationToken));
    }

    private async Task<bool> ReloadNowAsync(string sectionId, CancellationToken cancellationToken)
    {
        var fresh = await Store.ReadAsync(Id, sectionId, cancellationToken);
        QdConfigStoredSection? old;
        lock (_lock)
        {
            old = _cache.GetValueOrDefault(sectionId);
            // A snapshot with another version than the one this copy holds is applied, not only a greater one: a store that lost a section counts again from 1 (contract 38)
            if (old != null && fresh.Version == old.Version) return false;
            _cache[sectionId] = fresh;
        }
        static string Json(QdConfigStoredSection s) => new JsonObject(s.Values.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone()))).ToJsonString();
        return old == null || Json(old) != Json(fresh);
    }

    /// <summary>The store of the sections and the version of each this copy holds, for the periodic comparison with the store (contract 36).</summary>
    public QdHeldConfigVersions HeldVersions()
    {
        lock (_lock) return new QdHeldConfigVersions(Store, _sections.Select(s => (s.Id, _cache.TryGetValue(s.Id, out var c) ? c.Version : 0L)).ToList());
    }

    /// <summary>The store the server attached; null before the provider is registered.</summary>
    public IQdConfigStore? ConfigStore
    {
        get
        {
            lock (_lock) return _attached;
        }
    }

    /// <inheritdoc />
    public async Task AttachStoreAsync(IQdConfigStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        string[] sections;
        lock (_lock)
        {
            _attached = store;
            _cache.Clear();
            sections = _sections.Select(s => s.Id).ToArray();
        }
        foreach (var section in sections) await StoredAsync(section, cancellationToken);
    }

    private IQdConfigStore Store
    {
        get
        {
            lock (_lock) return _attached ?? (_fallback ??= new InMemoryConfigStore());
        }
    }

    /// <summary>The kind of the store its values are kept in (<c>memory</c>, <c>file</c>, ...), as <c>config:changed</c> carries it.</summary>
    public string StoreKind => QdConfigStoreHelpers.Describe(Store).Kind;

    private async Task<QdConfigStoredSection> StoredAsync(string sectionId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(sectionId, out var cached)) return cached;
        }
        var store = Store;
        var stored = await store.ReadAsync(Id, sectionId, cancellationToken);
        lock (_lock)
        {
            // A save or a reload that finished while this first read was running holds a newer version: it stays
            if (_cache.TryGetValue(sectionId, out var held) && held.Version >= stored.Version) return held;
            _cache[sectionId] = stored;
        }
        return stored;
    }

    private PluginSection? Section(string id)
    {
        lock (_lock) return _sections.FirstOrDefault(s => s.Id == id);
    }

    /// <summary>Adds or replaces a plugin's section.</summary>
    public void SetSection(string id, string title, ConsolePluginConfig config, string? description = null)
    {
        lock (_lock)
        {
            var section = new PluginSection(id, title, config, description);
            var index = _sections.FindIndex(s => s.Id == id);
            if (index >= 0) _sections[index] = section;
            else _sections.Add(section);
        }
    }

    /// <summary>Removes a plugin's section (its stored values stay unless <see cref="ClearAsync"/>ed).</summary>
    public void RemoveSection(string id)
    {
        lock (_lock) _sections.RemoveAll(s => s.Id == id);
    }

    public bool HasSection(string id) => Section(id) != null;

    /// <summary>A plugin's settings, as its section declares them.</summary>
    public ConsolePluginConfig? ConfigOf(string id) => Section(id)?.Config;

    /// <summary>The values stored for a section (the settings changed from their defaults), whether it exists or not.</summary>
    public async Task<Dictionary<string, JsonNode?>> StoredValuesAsync(string sectionId, CancellationToken cancellationToken = default) =>
        (await StoredAsync(sectionId, cancellationToken)).Values.ToDictionary(p => p.Key, p => p.Value?.DeepClone(), StringComparer.Ordinal);

    /// <summary>A section's effective values (stored over defaults) and its version; null for no section.</summary>
    public async Task<(JsonObject Values, string Version)?> ValuesAsync(string sectionId, CancellationToken cancellationToken = default)
    {
        if (Section(sectionId) is not { } section) return null;
        var stored = await StoredAsync(sectionId, cancellationToken);
        var values = new JsonObject();
        foreach (var entry in section.Config.Entries)
            values[entry.Key] = (stored.Values.TryGetValue(entry.Key, out var v) ? v : entry.Default)?.DeepClone();
        return (values, stored.Version.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Writes changes to a section's stored values (null removes a key) without the config service's checks; the new version.</summary>
    public Task<string> WriteAsync(string sectionId, IReadOnlyDictionary<string, JsonNode?> changes, CancellationToken cancellationToken = default) =>
        _queue.RunAsync(sectionId, async () =>
        {
            var stored = await Store.WriteAsync(Id, sectionId, changes, null, cancellationToken);
            lock (_lock) _cache[sectionId] = stored;
            return stored.Version.ToString(CultureInfo.InvariantCulture);
        });

    /// <summary>Deletes every value stored for a section; the keys removed (none: nothing written, version null).</summary>
    public async Task<(IReadOnlyList<string> Keys, string? Version)> ClearAsync(string sectionId, CancellationToken cancellationToken = default)
    {
        var keys = (await StoredAsync(sectionId, cancellationToken)).Values.Keys.ToList();
        if (keys.Count == 0) return (keys, null);
        var version = await WriteAsync(sectionId, keys.ToDictionary(k => k, _ => (JsonNode?)null), cancellationToken);
        return (keys, version);
    }

    public async Task<IReadOnlyList<QdConfigSection>> GetSectionsAsync(QdConfigContext context, CancellationToken cancellationToken = default)
    {
        PluginSection[] sections;
        lock (_lock) sections = [.. _sections];
        var result = new List<QdConfigSection>();
        foreach (var section in sections)
        {
            var stored = await StoredAsync(section.Id, cancellationToken);
            var source = Store.Source;
            result.Add(new QdConfigSection
            {
                Id = section.Id,
                Title = section.Title,
                Description = section.Description,
                Version = stored.Version.ToString(CultureInfo.InvariantCulture),
                Entries = section.Config.Entries.Select(entry =>
                {
                    var overridden = stored.Values.TryGetValue(entry.Key, out var value);
                    return new QdConfigEntry
                    {
                        Key = entry.Key,
                        Label = entry.Label,
                        Description = entry.Description,
                        Type = entry.Type,
                        Value = (overridden ? value : entry.Default)?.DeepClone(),
                        Default = entry.Default?.DeepClone(),
                        Source = overridden ? source : QdConfigSources.Default,
                        Mutable = true,
                        Validation = entry.Validation?.Clone(),
                    };
                }).ToList(),
            });
        }
        return result;
    }

    public Task<IReadOnlyDictionary<string, string>> ValidateAsync(string sectionId, IReadOnlyDictionary<string, JsonNode?> changes,
        QdConfigContext context, CancellationToken cancellationToken = default)
    {
        var errors = new Dictionary<string, string>();
        if (Section(sectionId) is { } section)
        {
            foreach (var key in changes.Keys)
            {
                if (section.Config.Entry(key) == null) errors[key] = "unknown setting";
            }
        }
        return Task.FromResult<IReadOnlyDictionary<string, string>>(errors);
    }

    public Task<QdConfigUpdateResult> UpdateAsync(string sectionId, IReadOnlyDictionary<string, JsonNode?> changes,
        string? expectedVersion, QdConfigContext context, CancellationToken cancellationToken = default)
    {
        if (Section(sectionId) == null) return Task.FromException<QdConfigUpdateResult>(new ArgumentException($"unknown config section: {Id}.{sectionId}"));
        return _queue.RunAsync(sectionId, () => UpdateNowAsync(sectionId, changes, expectedVersion, cancellationToken));
    }

    private async Task<QdConfigUpdateResult> UpdateNowAsync(string sectionId, IReadOnlyDictionary<string, JsonNode?> changes,
        string? expectedVersion, CancellationToken cancellationToken)
    {
        long? expected = null;
        if (expectedVersion != null)
        {
            if (!long.TryParse(expectedVersion, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                throw new QdConfigConflictException((await StoredAsync(sectionId, cancellationToken)).Version.ToString(CultureInfo.InvariantCulture));
            expected = parsed;
        }
        var stored = await Store.WriteAsync(Id, sectionId, changes, expected, cancellationToken);
        lock (_lock) _cache[sectionId] = stored;
        return new QdConfigUpdateResult
        {
            Applied = changes.Keys.ToList(),
            RequiresRestart = false,
            Version = stored.Version.ToString(CultureInfo.InvariantCulture),
        };
    }
}

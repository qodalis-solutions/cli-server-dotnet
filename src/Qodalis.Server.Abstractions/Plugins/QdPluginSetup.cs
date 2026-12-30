using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Config;

namespace Qodalis.Server.Abstractions.Plugins;

// The setup wizard of a server plugin installed from the Plugin store (spec 2026-12-30-plugin-setup-wizard-design.md).
// The plan is derived from the settings a package declares (`qodalis.json`, its `config.entries`) plus an optional `setup`
// block; the same pure function runs on the three servers and is checked by the shared vectors
// (plugin-setup-vectors.json). Ported from the Node server (`plugin-setup.ts`).

/// <summary>A permission a plugin wants granted, with the groups the wizard preselects.</summary>
public sealed class QdPluginSetupPermission
{
    [JsonPropertyName("name")] public required string Name { get; init; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    /// <summary>Groups preselected in the wizard; one that does not exist on the server is dropped.</summary>
    [JsonPropertyName("groups")] public IReadOnlyList<string> Groups { get; init; } = [];
}

/// <summary>The optional <c>setup</c> block of a server plugin's <c>qodalis.json</c> (unknown fields are ignored).</summary>
public sealed class QdPluginSetupManifest
{
    /// <summary>One or two sentences at the top of the first step (plain text, at most 500 characters).</summary>
    public string? Intro { get; init; }

    /// <summary>The same per language (<c>{ "ro": "..." }</c>).</summary>
    public IReadOnlyDictionary<string, string>? Intros { get; init; }

    /// <summary>An <c>https</c> link shown as "Setup guide".</summary>
    public string? Docs { get; init; }

    /// <summary>At most 20; ignored (the step is left out) when the server has no users plugin.</summary>
    public IReadOnlyList<QdPluginSetupPermission>? Permissions { get; init; }
}

/// <summary>Where the setup of an installed plugin stands.</summary>
public static class QdPluginSetupStates
{
    public const string Pending = "pending";
    public const string Skipped = "skipped";
    public const string Done = "done";
}

/// <summary>The <c>setup</c> field of an installed plugin's record.</summary>
public sealed class QdPluginSetupRecord
{
    /// <summary><see cref="QdPluginSetupStates"/>.</summary>
    [JsonPropertyName("state")] public required string State { get; init; }

    /// <summary>ISO 8601 UTC of the last change of the state.</summary>
    [JsonPropertyName("at")] public required string At { get; init; }

    /// <summary>Who installed, skipped or finished.</summary>
    [JsonPropertyName("by")] public required string By { get; init; }
}

/// <summary>The steps of a plan, in their fixed order.</summary>
public static class QdPluginSetupStepIds
{
    public const string Connections = "connections";
    public const string Secrets = "secrets";
    public const string Settings = "settings";
    public const string Permissions = "permissions";
}

/// <summary>One step of a plan.</summary>
public sealed class QdPluginSetupStep
{
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>The setting keys of the step; for <c>permissions</c>, the permission names.</summary>
    [JsonPropertyName("keys")] public required IReadOnlyList<string> Keys { get; init; }
}

/// <summary>What <see cref="QdPluginSetup.Plan"/> returns.</summary>
public sealed class QdPluginSetupPlan
{
    [JsonPropertyName("hasSetup")] public bool HasSetup { get; init; }
    [JsonPropertyName("steps")] public IReadOnlyList<QdPluginSetupStep> Steps { get; init; } = [];
}

/// <summary>What the plan depends on besides the package.</summary>
public sealed class QdPluginSetupPlanOptions
{
    /// <summary>The server has a users plugin: without one the <c>permissions</c> step is left out.</summary>
    public bool UsersPlugin { get; init; }

    /// <summary>The caller holds <c>groups:update</c>: without it the <c>permissions</c> step is left out. Default true.</summary>
    public bool CanUpdateGroups { get; init; } = true;

    /// <summary>The permissions the caller holds (as granted, wildcards allowed); null: every permission may be granted.</summary>
    public IReadOnlyList<string>? Held { get; init; }
}

/// <summary>
/// An answer the server keeps for a plugin that has not loaded yet: a value, the name of a <c>setup:&lt;id&gt;:&lt;key&gt;</c>
/// secret in the vault (a secret typed as a value: the file never holds it), or a reference to a saved secret.
/// </summary>
public sealed class QdPluginSetupAnswer
{
    /// <summary>A plain value (any JSON, null allowed).</summary>
    public JsonNode? Value { get; init; }

    /// <summary>True when <see cref="Value"/> is the answer.</summary>
    public bool HasValue { get; init; }

    /// <summary>The vault secret that holds a typed secret.</summary>
    public string? Secret { get; init; }

    /// <summary>A shared secret the answer points at.</summary>
    public string? SecretRef { get; init; }

    public static QdPluginSetupAnswer OfValue(JsonNode? value) => new() { Value = value, HasValue = true };
    public static QdPluginSetupAnswer OfSecret(string name) => new() { Secret = name };
    public static QdPluginSetupAnswer OfSecretRef(string name) => new() { SecretRef = name };
}

/// <summary>The kept answers (<c>&lt;data dir&gt;/server-plugins/setup-answers.json</c>, mode 0600), by plugin id, each under its manifest key.</summary>
public interface IQdPluginSetupAnswers
{
    IReadOnlyDictionary<string, QdPluginSetupAnswer> Get(string plugin);

    /// <summary>Adds the answers; a null removes that key.</summary>
    Task PutAsync(string plugin, IReadOnlyDictionary<string, QdPluginSetupAnswer?> answers);

    /// <summary>Removes the plugin's whole entry.</summary>
    Task DeleteAsync(string plugin);
}

/// <summary>The setup plan of a server plugin (pure: no I/O, the same on every server, checked by the shared vectors).</summary>
public static class QdPluginSetup
{
    /// <summary>The longest intro (characters).</summary>
    public const int MaxIntro = 500;

    /// <summary>The most permissions a <c>setup</c> block may ask for.</summary>
    public const int MaxPermissions = 20;

    private static readonly Regex PermissionName = new(@"^[A-Za-z0-9_.*-]+(:[A-Za-z0-9_.*-]+)+$", RegexOptions.CultureInvariant);
    private static readonly Regex HttpsLink = new(@"^https://[^\s/]+\S*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The name of the vault secret that holds a typed secret answer until its plugin loads.</summary>
    public static string SecretName(string plugin, string key) => $"setup:{plugin}:{key}";

    /// <summary>The prefix of every such secret of a plugin.</summary>
    public static string SecretPrefix(string plugin) => $"setup:{plugin}:";

    private static string? Str(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static bool IsTrue(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    /// <summary>
    /// The <c>setup</c> block, or null when there is none or it is malformed (a malformed block is ignored as a whole;
    /// <paramref name="onIgnored"/> hears why, so the caller can log it). Never throws.
    /// </summary>
    public static QdPluginSetupManifest? Parse(JsonNode? raw, Action<string>? onIgnored = null)
    {
        if (raw is null) return null;
        QdPluginSetupManifest? Ignore(string reason)
        {
            onIgnored?.Invoke(reason);
            return null;
        }
        if (raw is not JsonObject o) return Ignore("the setup block is not an object");
        string? intro = null;
        Dictionary<string, string>? intros = null;
        string? docs = null;
        List<QdPluginSetupPermission>? permissions = null;
        if (o.TryGetPropertyValue("intro", out var rawIntro))
        {
            if (Str(rawIntro) is not { } text || text.Length > MaxIntro) return Ignore("intro is not a text of at most 500 characters");
            if (text.Trim().Length > 0) intro = text;
        }
        if (o.TryGetPropertyValue("intros", out var rawIntros))
        {
            if (rawIntros is not JsonObject map) return Ignore("intros is not an object");
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (lang, node) in map)
            {
                if (Str(node) is not { } text || text.Length > MaxIntro) return Ignore($"intros.{lang} is not a text of at most 500 characters");
                if (text.Trim().Length > 0) found[lang] = text;
            }
            if (found.Count > 0) intros = found;
        }
        if (o.TryGetPropertyValue("docs", out var rawDocs))
        {
            if (Str(rawDocs) is not { } link || !HttpsLink.IsMatch(link)) return Ignore("docs is not an https link");
            docs = link;
        }
        if (o.TryGetPropertyValue("permissions", out var rawPermissions))
        {
            if (rawPermissions is not JsonArray list) return Ignore("permissions is not a list");
            if (list.Count > MaxPermissions) return Ignore($"permissions has more than {MaxPermissions} entries");
            var found = new List<QdPluginSetupPermission>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in list)
            {
                if (item is not JsonObject p || Str(p["name"]) is not { } name || !PermissionName.IsMatch(name)) return Ignore("a permission has no valid name");
                string? description = null;
                if (p.TryGetPropertyValue("description", out var rawDescription))
                {
                    if (Str(rawDescription) is not { } d || d.Length > 200) return Ignore($"the description of {name} is not a text of at most 200 characters");
                    if (d.Trim().Length > 0) description = d;
                }
                var groups = new List<string>();
                if (p.TryGetPropertyValue("groups", out var rawGroups))
                {
                    if (rawGroups is not JsonArray g || g.Any(x => Str(x) is not { } s || s.Trim().Length == 0)) return Ignore($"the groups of {name} are not a list of names");
                    groups = [.. g.Select(x => Str(x)!).Distinct(StringComparer.Ordinal)];
                }
                if (!seen.Add(name)) continue;
                found.Add(new QdPluginSetupPermission { Name = name, Description = description, Groups = groups });
            }
            if (found.Count > 0) permissions = found;
        }
        return new QdPluginSetupManifest { Intro = intro, Intros = intros, Docs = docs, Permissions = permissions };
    }

    /// <summary>The <c>setup</c> block of a manifest object, or null.</summary>
    public static QdPluginSetupManifest? ParseOf(JsonObject? manifest, Action<string>? onIgnored = null) =>
        manifest != null && manifest.TryGetPropertyValue("setup", out var raw) ? Parse(raw, onIgnored) : null;

    private static bool IsEmptyValue(JsonNode? v) => v is null
        || (v is JsonValue s && s.GetValueKind() == JsonValueKind.String && s.GetValue<string>().Trim().Length == 0)
        || (v is JsonArray a && a.Count == 0);

    /// <summary>The declared settings of a manifest (<c>config.entries</c>; entries without a string key are ignored).</summary>
    public static IReadOnlyList<JsonObject> DeclaredEntries(JsonObject manifest) =>
        manifest["config"] is JsonObject config && config["entries"] is JsonArray entries
            ? [.. entries.OfType<JsonObject>().Where(e => Str(e["key"]) is { Length: > 0 })]
            : [];

    /// <summary>A <c>secret</c> or <c>sensitive</c> entry.</summary>
    public static bool IsSecretEntry(JsonObject e) => Str(e["type"]) == QdConfigEntryTypes.Secret || IsTrue(e["sensitive"]);

    /// <summary>A required entry with an empty default (the rule <c>needsConfiguration</c> uses).</summary>
    public static bool IsRequiredEmpty(JsonObject e) => IsTrue(e["required"]) && IsEmptyValue(e["default"]);

    /// <summary>
    /// Turns a package's manifest into the setup plan. A plugin has setup when a setting is required with an empty default, or is a
    /// <c>connection</c>, a <c>secret</c> or <c>sensitive</c>, or its <c>setup</c> block has an intro or a permission; then the steps
    /// (each left out when empty): <c>connections</c>, <c>secrets</c>, <c>settings</c> (required first, then the others, <c>advanced</c> last),
    /// <c>permissions</c>.
    /// </summary>
    public static QdPluginSetupPlan Plan(JsonNode? manifest, QdPluginSetupPlanOptions? options = null)
    {
        options ??= new QdPluginSetupPlanOptions();
        if (manifest is not JsonObject qodalis) return new QdPluginSetupPlan();
        var entries = DeclaredEntries(qodalis);
        var setup = ParseOf(qodalis);
        var hasSetup = entries.Any(e => IsRequiredEmpty(e) || Str(e["type"]) == QdConfigEntryTypes.Connection || IsSecretEntry(e))
            || !string.IsNullOrEmpty(setup?.Intro) || setup?.Intros != null || (setup?.Permissions?.Count ?? 0) > 0;
        if (!hasSetup) return new QdPluginSetupPlan();
        var steps = new List<QdPluginSetupStep>();
        void Add(string id, List<string> keys)
        {
            if (keys.Count > 0) steps.Add(new QdPluginSetupStep { Id = id, Keys = keys });
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = entries.Where(e => seen.Add(Str(e["key"])!)).ToList();
        bool Connection(JsonObject e) => Str(e["type"]) == QdConfigEntryTypes.Connection;
        Add(QdPluginSetupStepIds.Connections, [.. unique.Where(Connection).Select(e => Str(e["key"])!)]);
        Add(QdPluginSetupStepIds.Secrets, [.. unique.Where(e => !Connection(e) && IsSecretEntry(e)).Select(e => Str(e["key"])!)]);
        var rest = unique.Where(e => !Connection(e) && !IsSecretEntry(e)).ToList();
        bool Required(JsonObject e) => IsTrue(e["required"]);
        bool Advanced(JsonObject e) => IsTrue(e["advanced"]);
        Add(QdPluginSetupStepIds.Settings, [.. rest.Where(Required).Concat(rest.Where(e => !Required(e) && !Advanced(e))).Concat(rest.Where(e => !Required(e) && Advanced(e))).Select(e => Str(e["key"])!)]);
        if (options.UsersPlugin && options.CanUpdateGroups)
        {
            var grantable = (setup?.Permissions ?? []).Where(p => options.Held == null || QdConfigContext.HasQdPermission(options.Held, p.Name));
            Add(QdPluginSetupStepIds.Permissions, [.. grantable.Select(p => p.Name)]);
        }
        return new QdPluginSetupPlan { HasSetup = true, Steps = steps };
    }
}

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Config;

namespace Qodalis.Server.Abstractions.Connections;

/// <summary>Names the connections service shares with the rest of the server.</summary>
public static class QdConnectionConstants
{
    /// <summary>The core service id of the connections service.</summary>
    public const string ServiceId = "connections";

    /// <summary>The event that tells the other copies of a server a connection changed (<c>{ name, change, origin }</c>, never a value).</summary>
    public const string ChangedEvent = "connections:changed";

    /// <summary>What a connection name looks like: starts with a letter or digit, then letters, digits, <c>_ . -</c>, at most 64 characters.</summary>
    public static readonly Regex NamePattern = new("^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The managed secret that holds a secret field of a connection: <c>connection:&lt;name&gt;:&lt;key&gt;</c>.</summary>
    public static string SecretName(string connection, string key) => $"connection:{connection}:{key}";

    /// <summary>True for <c>{ "secretRef": "&lt;name&gt;" }</c>: a secret field pointing at a shared secret.</summary>
    public static bool IsSecretRef(JsonNode? value) =>
        value is JsonObject o && o.Count == 1 && o.TryGetPropertyValue("secretRef", out var r) && r is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0;
}

/// <summary>A connection type: a form (its fields), the kind of system it reaches and a way to build the driver's connection string.</summary>
public sealed class QdConnectionTypeDescriptor
{
    public required string Id { get; init; }
    public required string Title { get; init; }

    /// <summary><c>sql</c>, <c>redis</c>, <c>mongodb</c>, ... (a new string for a new kind). One default per kind.</summary>
    public required string Kind { get; init; }

    /// <summary>For <c>sql</c>: the dialect the <c>databases</c> plugin opens it with.</summary>
    public string? Dialect { get; init; }

    /// <summary>The form; a field of type <c>secret</c> is kept in the vault.</summary>
    public required IReadOnlyList<QdConfigSettingDefinition> Fields { get; init; }

    /// <summary>The connection string the server's own drivers take, from the settings with defaults and secrets resolved (and the data folder); null: none can be composed.</summary>
    public Func<JsonObject, string?, string?>? Compose { get; init; }

    public int? DefaultPort { get; init; }

    /// <summary>
    /// Rewrites the fields a person or an old setting submits before they are checked and stored (a patch: only the keys sent). A URL field that holds
    /// <c>user:password@</c> gets them moved to the type's own fields, so a credential is never kept in a plain field.
    /// </summary>
    public Func<JsonObject, JsonObject>? Normalize { get; init; }
}

/// <summary>Where a connection comes from.</summary>
public static class QdConnectionOrigins
{
    public const string Stored = "stored";
    public const string Code = "code";
    public const string Plugin = "plugin";
}

/// <summary>The last test of a connection.</summary>
public sealed record QdConnectionLastTest(bool Ok, string At, string? Message = null)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["ok"] = Ok, ["at"] = At };
        if (Message != null) o["message"] = Message;
        return o;
    }

    public static QdConnectionLastTest? FromJson(JsonNode? node) =>
        node is JsonObject o && o["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var b) && o["at"] is JsonValue at && at.TryGetValue<string>(out var a)
            ? new QdConnectionLastTest(b, a, o["message"] is JsonValue m && m.TryGetValue<string>(out var s) ? s : null)
            : null;
}

/// <summary>A connection as the API shows it: never a secret value.</summary>
public sealed class QdConnectionRecord
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public required string Kind { get; init; }
    public string? Description { get; init; }

    /// <summary>The plain fields, with the type's defaults filled in.</summary>
    public required JsonObject Settings { get; init; }

    /// <summary>Every secret field of the type: whether it holds a value and, when it points at a shared secret, which.</summary>
    public required IReadOnlyDictionary<string, (bool IsSet, string? SecretRef)> Secrets { get; init; }

    public bool IsDefault { get; init; }
    public required string Origin { get; init; }

    /// <summary>Registered as a live object (no fields, no connection string).</summary>
    public bool Opaque { get; init; }

    /// <summary>Grows with every change.</summary>
    public long Version { get; init; }

    public required string CreatedAt { get; init; }
    public required string UpdatedAt { get; init; }
    public QdConnectionLastTest? LastTest { get; init; }

    /// <summary>The JSON of the API, keys in Node's order.</summary>
    public JsonObject ToJson()
    {
        var secrets = new JsonObject();
        foreach (var (key, s) in Secrets)
        {
            var o = new JsonObject { ["isSet"] = s.IsSet };
            if (s.SecretRef != null) o["secretRef"] = s.SecretRef;
            secrets[key] = o;
        }
        var json = new JsonObject { ["name"] = Name, ["type"] = Type, ["kind"] = Kind };
        if (!string.IsNullOrEmpty(Description)) json["description"] = Description;
        json["settings"] = Settings.DeepClone();
        json["secrets"] = secrets;
        json["isDefault"] = IsDefault;
        json["origin"] = Origin;
        if (Opaque) json["opaque"] = true;
        json["version"] = Version;
        json["createdAt"] = CreatedAt;
        json["updatedAt"] = UpdatedAt;
        if (LastTest != null) json["lastTest"] = LastTest.ToJson();
        return json;
    }
}

/// <summary>What a consumer opens: secrets resolved, the connection string composed.</summary>
public sealed class QdResolvedConnection
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public required string Kind { get; init; }
    public JsonObject Settings { get; init; } = [];
    public string? ConnectionString { get; init; }
    public bool Opaque { get; init; }

    /// <summary>The text of a field (empty when it is not set).</summary>
    public string Text(string key) => Settings[key] is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToString()) : "";
}

/// <summary>What a test answers.</summary>
public sealed record QdConnectionTestResult(bool Ok, string? Level, string? Message, string? ServerVersion, long LatencyMs)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["ok"] = Ok };
        if (Level != null) o["level"] = Level;
        if (Message != null) o["message"] = Message;
        if (ServerVersion != null) o["serverVersion"] = ServerVersion;
        o["latencyMs"] = LatencyMs;
        return o;
    }
}

/// <summary>What a tester answers; the core adds <c>LatencyMs</c> when the tester leaves it out and scrubs the texts.</summary>
public sealed record QdConnectionTestOutcome(bool Ok, string? Message = null, string? ServerVersion = null, string? Level = null, long? LatencyMs = null);

/// <summary>Tries a connection with the driver (a plugin's tester, registered per type).</summary>
public delegate Task<QdConnectionTestOutcome> QdConnectionTester(QdResolvedConnection connection);

/// <summary>A connection to create: a secret field takes text, <c>{ secretRef }</c> (a shared secret) or null (cleared).</summary>
public sealed class QdConnectionInput
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public string? Description { get; init; }
    public JsonObject Settings { get; init; } = [];
    public bool? Default { get; init; }

    /// <summary>The connection never becomes the default of its kind on its own (the upgrade of old settings creates connections this way). Wins over <see cref="Default"/>.</summary>
    public bool NoDefault { get; init; }
}

/// <summary>Where a connection is used.</summary>
public sealed record QdConnectionUse(string Kind, string? Provider = null, string? Section = null, string? Key = null, string? Source = null, string? Plugin = null,
    bool RequiresRestart = false, bool Implicit = false)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["kind"] = Kind };
        if (Provider != null) o["provider"] = Provider;
        if (Section != null) o["section"] = Section;
        if (Key != null) o["key"] = Key;
        if (Source != null) o["source"] = Source;
        if (Plugin != null) o["plugin"] = Plugin;
        if (RequiresRestart) o["requiresRestart"] = true;
        if (Implicit) o["implicit"] = true;
        return o;
    }
}

/// <summary>What changed about a connection.</summary>
public static class QdConnectionChanges
{
    public const string Created = "created";
    public const string Updated = "updated";
    public const string Deleted = "deleted";
    public const string Default = "default";
}

/// <summary>A connection as the store keeps it: the plain fields and, per secret field, whether it points at a shared secret (else it is the managed <c>connection:&lt;name&gt;:&lt;key&gt;</c>).</summary>
public sealed class QdStoredConnection
{
    public required string Name { get; set; }
    public required string Type { get; set; }
    public required string Kind { get; set; }
    public string? Description { get; set; }
    public JsonObject Settings { get; set; } = [];

    /// <summary>Per secret field: the shared secret it points at, or null when it is the managed one.</summary>
    public Dictionary<string, string?> Secrets { get; set; } = [];

    public long Version { get; set; }
    public required string CreatedAt { get; set; }
    public required string UpdatedAt { get; set; }
    public QdConnectionLastTest? LastTest { get; set; }

    public QdStoredConnection Clone() => FromJson(ToJson())!;

    /// <summary>The JSON the file holds, keys in Node's order.</summary>
    public JsonObject ToJson()
    {
        var secrets = new JsonObject();
        foreach (var (key, reference) in Secrets) secrets[key] = reference == null ? new JsonObject() : new JsonObject { ["secretRef"] = reference };
        var o = new JsonObject { ["name"] = Name, ["type"] = Type, ["kind"] = Kind };
        if (!string.IsNullOrEmpty(Description)) o["description"] = Description;
        o["settings"] = Settings.DeepClone();
        o["secrets"] = secrets;
        o["version"] = Version;
        o["createdAt"] = CreatedAt;
        o["updatedAt"] = UpdatedAt;
        if (LastTest != null) o["lastTest"] = LastTest.ToJson();
        return o;
    }

    public static QdStoredConnection? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o || o["name"] is not JsonValue n || !n.TryGetValue<string>(out var name)) return null;
        string Text(string key, string fallback = "") => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : fallback;
        var record = new QdStoredConnection
        {
            Name = name,
            Type = Text("type"),
            Kind = Text("kind"),
            Description = o["description"] is JsonValue d && d.TryGetValue<string>(out var ds) ? ds : null,
            Settings = o["settings"] is JsonObject s ? (JsonObject)s.DeepClone() : [],
            Version = o["version"] is JsonValue ver && ver.TryGetValue<long>(out var vn) ? vn : 1,
            CreatedAt = Text("createdAt"),
            UpdatedAt = Text("updatedAt"),
            LastTest = QdConnectionLastTest.FromJson(o["lastTest"]),
        };
        if (o["secrets"] is JsonObject secrets)
            foreach (var (key, value) in secrets)
                record.Secrets[key] = value is JsonObject so && so["secretRef"] is JsonValue r && r.TryGetValue<string>(out var rs) && rs.Length > 0 ? rs : null;
        return record;
    }
}

/// <summary>Everything the store holds.</summary>
public sealed class QdConnectionDocument
{
    public List<QdStoredConnection> Items { get; init; } = [];

    /// <summary>Kind to the name of its default stored connection.</summary>
    public Dictionary<string, string> Defaults { get; init; } = [];

    /// <summary>Ids of the plugins whose settings were converted to connections.</summary>
    public List<string> Upgraded { get; init; } = [];
}

/// <summary>Where the records are kept: a JSON file, or the server's shared settings store.</summary>
public interface IQdConnectionStore
{
    /// <summary>True when several copies of a server see the same records.</summary>
    bool Shared { get; }

    Task<QdConnectionDocument> LoadAsync();

    /// <summary><paramref name="expectedVersion"/>: the version the stored record must have now (0: it must not exist); else <see cref="QdConnectionException"/> <c>version_conflict</c>.</summary>
    Task PutItemAsync(QdStoredConnection record, long? expectedVersion = null);

    Task<bool> DeleteItemAsync(string name);

    Task PutDefaultsAsync(IReadOnlyDictionary<string, string> defaults);

    Task PutUpgradedAsync(IReadOnlyList<string> upgraded);
}

/// <summary>Why a connections call failed (<see cref="Code"/> is what the API answers with).</summary>
public sealed class QdConnectionException(string code, string message, IReadOnlyDictionary<string, string>? fields = null, IReadOnlyList<QdConnectionUse>? usedBy = null) : Exception(message)
{
    /// <summary><c>invalid</c>, <c>exists</c>, <c>not_found</c>, <c>in_use</c>, <c>read_only_origin</c>, <c>default_in_code</c> or <c>version_conflict</c>.</summary>
    public string Code { get; } = code;

    public IReadOnlyDictionary<string, string>? Fields { get; } = fields;
    public IReadOnlyList<QdConnectionUse>? UsedBy { get; } = usedBy;
}

/// <summary>The connections service as consumers see it.</summary>
public interface IQdConnections
{
    IReadOnlyList<QdConnectionTypeDescriptor> Types();

    /// <summary>The records, sorted by name; with <paramref name="page"/> or <paramref name="size"/> only that page (total counts every match).</summary>
    (IReadOnlyList<QdConnectionRecord> Items, int Total) List(int? page = null, int? size = null, string? q = null, string? kind = null, string? type = null);

    QdConnectionRecord? Get(string name);
    QdConnectionRecord? DefaultOf(string kind);

    /// <summary>Synchronous. Empty or null: the default of the kind; <c>none</c>: nothing.</summary>
    QdResolvedConnection? Resolve(string? name, string? kind = null, IReadOnlyList<string>? types = null);

    Task<QdConnectionRecord> CreateAsync(QdConnectionInput input);
    Task<(QdConnectionRecord Record, IReadOnlyList<QdConnectionUse> RestartNeeded)> UpdateAsync(string name, string? description, JsonObject settings, long expectedVersion);
    Task<bool> DeleteAsync(string name, bool force = false);
    Task SetDefaultAsync(string name);
    Task<QdConnectionTestResult> TestAsync(string name);
    Task<QdConnectionTestResult> TestAsync(string type, JsonObject settings, string? name = null);
    IReadOnlyList<QdConnectionUse> UsedBy(string name);
    IDisposable AddUsageProvider(Func<string, IReadOnlyList<QdConnectionUse>> provider);

    /// <summary>
    /// A connection a host or plugin declares in code: kept in memory only, never written to the store. <paramref name="connectionString"/> gives an opaque connection's live connection string
    /// (read each time, never stored or shown); <paramref name="fallbackDefault"/> makes it the default of its kind while no other default exists (the first one registered wins; it never fixes the default).
    /// </summary>
    void RegisterExternal(string name, string type, string kind, string origin, bool opaque = false, JsonObject? settings = null, bool isDefault = false, string? description = null,
        Func<string?>? connectionString = null, bool fallbackDefault = false);

    IDisposable OnChange(Action<string, string> listener);
}

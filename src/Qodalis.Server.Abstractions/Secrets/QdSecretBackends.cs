using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;

namespace Qodalis.Server.Abstractions.Secrets;

/// <summary>The core service id of the mounts service (<c>secrets.mounts</c>).</summary>
public static class QdSecretMountServices
{
    public const string Mounts = "secrets.mounts";
}

/// <summary>What a backend can do. <c>List: false</c> is a backend that cannot enumerate (its mount then lists nothing).</summary>
public sealed record QdSecretBackendCapabilities(bool Write, bool Versions, bool List)
{
    public JsonObject ToJson() => new() { ["write"] = Write, ["versions"] = Versions, ["list"] = List };
}

/// <summary>A secret a backend holds, as <c>List</c> or <c>Get</c> answers: the content as the vault holds it (a <c>Value</c> for <c>text</c>, <c>Fields</c> for the other types).</summary>
public sealed class QdSecretBackendItem
{
    /// <summary>The backend's own name (a path with <c>/</c>, any characters); the mount maps it to a vault name.</summary>
    public required string Name { get; set; }

    public string? Type { get; set; }
    public string? Value { get; set; }
    public JsonObject? Fields { get; set; }

    /// <summary>The backend's version of it.</summary>
    public long? Version { get; set; }

    public string? CreatedAt { get; set; }
    public string? UpdatedAt { get; set; }
    public string? ExpiresAt { get; set; }
    public string? Description { get; set; }

    public QdSecretBackendItem Clone() => new()
    {
        Name = Name, Type = Type, Value = Value, Fields = Fields?.DeepClone() as JsonObject, Version = Version, CreatedAt = CreatedAt, UpdatedAt = UpdatedAt, ExpiresAt = ExpiresAt, Description = Description,
    };
}

/// <summary>One version a backend keeps of a secret: never a value.</summary>
public sealed record QdSecretBackendVersion(long Version, string? CreatedAt = null, string? CreatedBy = null, bool? Current = null, bool? Deleted = null);

/// <summary>What a backend's client answers to <c>HealthAsync</c>. A message never holds a credential.</summary>
public sealed record QdSecretBackendHealth(bool Ok, string? Message = null, string? ServerVersion = null);

/// <summary>What a mount tells a backend when it connects.</summary>
public sealed class QdSecretBackendContext
{
    /// <summary>The mount's id.</summary>
    public required string Mount { get; init; }

    /// <summary>The mount may not write, whatever the backend can do.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>Calls longer than this fail.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    public required IQdSecretBackendLogger Logger { get; init; }
}

/// <summary>The three levels a backend logs at (a message never holds a credential).</summary>
public interface IQdSecretBackendLogger
{
    void Debug(string message);
    void Info(string message);
    void Warn(string message);
}

/// <summary>A backend connected with the settings of one mount. Calls throw an exception whose message holds no credential.</summary>
public interface IQdSecretBackendClient : IDisposable
{
    Task<QdSecretBackendHealth> HealthAsync(CancellationToken cancellationToken = default);

    /// <summary>Everything under <paramref name="prefix"/> (<c>""</c>: everything), nested folders included, each with its content (the mount keeps them all in memory).</summary>
    Task<IReadOnlyList<QdSecretBackendItem>> ListAsync(string prefix, CancellationToken cancellationToken = default);

    /// <summary>One secret, or null when the backend has none of that name.</summary>
    Task<QdSecretBackendItem?> GetAsync(string name, CancellationToken cancellationToken = default);

    Task PutAsync(string name, QdSecretBackendItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException("this backend cannot write");

    Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException("this backend cannot delete");

    Task<IReadOnlyList<QdSecretBackendVersion>> VersionsAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException("this backend keeps no versions");

    Task<QdSecretBackendItem?> GetVersionAsync(string name, long version, CancellationToken cancellationToken = default) => throw new NotSupportedException("this backend keeps no versions");

    void IDisposable.Dispose() { }
}

/// <summary>A kind of external vault (HashiCorp Vault, AWS Secrets Manager, Azure Key Vault): a form and a way to connect with what it holds.</summary>
public interface IQdSecretBackend
{
    string Id { get; }
    string Title { get; }
    string? Description => null;

    /// <summary>The form of a mount of this backend; a field of type <c>secret</c> is kept in the vault as a managed secret.</summary>
    IReadOnlyList<QdConfigSettingDefinition> Settings { get; }

    QdSecretBackendCapabilities Capabilities { get; }

    /// <summary>Connects with the settings (secrets resolved); does not call the backend yet. Throws on settings it cannot use.</summary>
    IQdSecretBackendClient Connect(IReadOnlyDictionary<string, JsonNode?> settings, QdSecretBackendContext context);
}

public static class QdSecretMountStates
{
    public const string Pending = "pending";
    public const string Ok = "ok";
    public const string Stale = "stale";
    public const string Error = "error";
    public static readonly string[] All = [Pending, Ok, Stale, Error];
}

/// <summary>A mount as the store keeps it: the JSON document itself, so its key order is the order Node writes (id, path, backend, description, settings, secrets, refreshSeconds, maxStaleSeconds, readOnly, version, createdAt, updatedAt, lastTest).</summary>
public sealed class QdSecretMountRecord(JsonObject json)
{
    public JsonObject Json { get; } = json;

    public string Id => Json["id"]!.GetValue<string>();
    public string Path => Json["path"]!.GetValue<string>();
    public string Backend => Json["backend"]!.GetValue<string>();
    public string? Description => Json["description"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    public JsonObject Settings => (Json["settings"] as JsonObject) ?? [];
    public JsonObject Secrets => (Json["secrets"] as JsonObject) ?? [];
    public int RefreshSeconds => (int)Whole("refreshSeconds");
    public int MaxStaleSeconds => (int)Whole("maxStaleSeconds");
    public bool ReadOnly => Json["readOnly"]?.GetValue<bool>() ?? false;
    public long Version => Whole("version");

    private long Whole(string key) => long.Parse(Json[key]!.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
    public string CreatedAt => Json["createdAt"]!.GetValue<string>();
    public string UpdatedAt => Json["updatedAt"]!.GetValue<string>();
    public JsonObject? LastTest => Json["lastTest"] as JsonObject;

    /// <summary>The shared secret a secret field points at (<c>{ secretRef }</c>), or null: the field is the managed <c>mount:&lt;id&gt;:&lt;key&gt;</c>.</summary>
    public string? SecretRefOf(string key) => Secrets[key] is JsonObject o && o["secretRef"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public QdSecretMountRecord Clone() => new((JsonObject)Json.DeepClone());
}

/// <summary>The metadata the server keeps itself about a mounted secret (the dates and the description; never a value). Key: the vault name.</summary>
public sealed class QdSecretMountMeta(JsonObject json)
{
    public JsonObject Json { get; } = json;

    public string? Description => Str("description");
    public string? ExpiresAt => Str("expiresAt");
    public int? RotateEveryDays => Json["rotateEveryDays"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;
    public string? OnExpiry => Str("onExpiry");
    public string? RotatedAt => Str("rotatedAt");
    public bool IsEmpty => Json.Count == 0;

    private string? Str(string key) => Json[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public QdSecretMountMeta Clone() => new((JsonObject)Json.DeepClone());
}

/// <summary>Everything the mount store holds.</summary>
public sealed record QdSecretMountDocument(IReadOnlyList<QdSecretMountRecord> Items, IReadOnlyDictionary<string, QdSecretMountMeta> Meta);

/// <summary>Where the mounts are kept: a JSON file in the data folder, or the server's shared settings store. A value from a backend is in neither.</summary>
public interface IQdSecretMountStore
{
    bool Shared { get; }
    Task<QdSecretMountDocument> LoadAsync();
    Task PutItemAsync(QdSecretMountRecord record, long? expectedVersion = null);
    Task<bool> DeleteItemAsync(string id);
    Task PutMetaAsync(string name, QdSecretMountMeta? meta);
}

/// <summary>Why a mount call failed (<see cref="QdSecretException.Code"/> is what the API answers with): <c>invalid</c>, <c>exists</c>, <c>not_found</c>, <c>read_only_origin</c>, <c>version_conflict</c>, <c>overlaps</c>, <c>not_empty</c>, <c>unavailable</c>.</summary>
public sealed class QdSecretMountException(string code, string message, IReadOnlyDictionary<string, string>? fields = null) : QdSecretException(code, message)
{
    public IReadOnlyDictionary<string, string>? Fields { get; } = fields;
}

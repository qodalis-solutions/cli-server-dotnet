using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;

namespace Qodalis.Server.Abstractions.DataExplorer;

// Data explorer sources managed at run time (spec 2026-12-28-connections-and-secrets-design.md, section 3): a source type (what a provider plugin brings),
// a source record (what a person or the upgrade step stores) and where the records are kept. The same JSON as the Node and Python servers.

/// <summary>Constants of the stored data explorer sources.</summary>
public static class DataExplorerSourceConstants
{
    /// <summary>The id under which the manager of the stored sources is shared (<c>QdBuilder.PluginServices</c>; the upgrade step of a provider plugin converts its old source through it).</summary>
    public const string ServiceId = "data-explorer.sources";

    /// <summary>The name pattern of a source (the one saved queries and permissions refer to).</summary>
    public const string NamePattern = "^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$";

    public const string Stored = "stored";
    public const string Code = "code";
    public const string Plugin = "plugin";

    public const bool DefaultReadOnly = true;
    public const int DefaultTimeoutMs = 30000;
    public const int DefaultMaxRows = 1000;

    /// <summary>The masking modes a record may name.</summary>
    public static readonly string[] MaskingModes = ["off", "results", "strict"];
}

/// <summary>What a provider plugin registers: a way to open a source on a connection of one of <see cref="ConnectionTypes"/> (<c>QdBuilder.AddDataExplorerSourceType</c>).</summary>
public sealed class DataExplorerSourceType
{
    /// <summary>The id (<c>postgres</c>, <c>mongodb</c>).</summary>
    public required string Type { get; init; }

    public required string Title { get; init; }

    /// <summary>The connection types this type can open.</summary>
    public required IReadOnlyList<string> ConnectionTypes { get; init; }

    public DataExplorerLanguage Language { get; init; } = DataExplorerLanguage.Sql;
    public DataExplorerDialect? Dialect { get; init; }
    public DataExplorerKind? Kind { get; init; }
    public DataExplorerOutputFormat DefaultOutputFormat { get; init; } = DataExplorerOutputFormat.Table;
    public DataExplorerTerms? Terms { get; init; }
    public IReadOnlyList<DataExplorerTemplate>? Templates { get; init; }

    /// <summary>The type's own settings for the source form (the same definitions plugin settings use).</summary>
    public IReadOnlyList<QdConfigSettingDefinition>? Settings { get; init; }

    /// <summary>Builds the provider for a source on its connection (it opens nothing until it is used). A provider that holds something open implements <see cref="IAsyncDisposable"/> or <see cref="IDisposable"/>.</summary>
    public required Func<QdResolvedConnection, DataExplorerSourceRecord, IDataExplorerProvider> Create { get; init; }

    /// <summary>
    /// The provider's cheapest check that the source answers; it returns the server's version when it can tell. Without it the provider's schema is read. Throws when it fails.
    /// </summary>
    public Func<IDataExplorerProvider, Task<string?>>? Check { get; init; }
}

/// <summary>A stored source: it points at a connection by name and never holds a credential.</summary>
public class DataExplorerSourceRecord
{
    public required string Name { get; set; }
    public string? Description { get; set; }
    public required string Type { get; set; }
    public required string Connection { get; set; }
    public bool ReadOnly { get; set; } = DataExplorerSourceConstants.DefaultReadOnly;
    public int TimeoutMs { get; set; } = DataExplorerSourceConstants.DefaultTimeoutMs;
    public int MaxRows { get; set; } = DataExplorerSourceConstants.DefaultMaxRows;

    /// <summary><c>off</c>, <c>results</c> or <c>strict</c>; null: the default.</summary>
    public string? Masking { get; set; }

    public List<string>? MaskColumns { get; set; }
    public List<string>? DropColumns { get; set; }
    public List<string>? AllowedObjects { get; set; }
    public List<string>? RequiredPermissions { get; set; }
    public List<string>? ExportPermissions { get; set; }
    public bool? Audit { get; set; }

    /// <summary><c>stored</c>, <c>code</c> or <c>plugin</c>.</summary>
    public string Origin { get; set; } = DataExplorerSourceConstants.Stored;

    public long Version { get; set; }
    public required string CreatedAt { get; set; }
    public required string UpdatedAt { get; set; }

    public DataExplorerSourceRecord Clone() => (DataExplorerSourceRecord)MemberwiseClone();

    private static void AddList(JsonObject o, string key, List<string>? list)
    {
        if (list is { Count: > 0 }) o[key] = new JsonArray(list.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
    }

    /// <summary>The JSON of the API and the file, keys in the order Node writes them.</summary>
    public virtual JsonObject ToJson()
    {
        var o = new JsonObject { ["name"] = Name };
        if (!string.IsNullOrEmpty(Description)) o["description"] = Description;
        o["type"] = Type;
        o["connection"] = Connection;
        o["readOnly"] = ReadOnly;
        o["timeoutMs"] = TimeoutMs;
        o["maxRows"] = MaxRows;
        if (!string.IsNullOrEmpty(Masking)) o["masking"] = Masking;
        AddList(o, "maskColumns", MaskColumns);
        AddList(o, "dropColumns", DropColumns);
        AddList(o, "allowedObjects", AllowedObjects);
        AddList(o, "requiredPermissions", RequiredPermissions);
        AddList(o, "exportPermissions", ExportPermissions);
        if (Audit != null) o["audit"] = Audit;
        o["origin"] = Origin;
        o["version"] = Version;
        o["createdAt"] = CreatedAt;
        o["updatedAt"] = UpdatedAt;
        return o;
    }

    private static List<string>? ListOf(JsonNode? node) =>
        node is JsonArray a ? [.. a.Select(v => v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null).OfType<string>()] : null;

    private static string? TextOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>A record read back from a file or the settings store, or null when it is not one (a damaged entry is dropped). Its origin is <c>stored</c>.</summary>
    public static DataExplorerSourceRecord? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        var name = TextOf(o["name"]);
        var type = TextOf(o["type"]);
        var connection = TextOf(o["connection"]);
        var created = TextOf(o["createdAt"]);
        var updated = TextOf(o["updatedAt"]);
        if (name == null || type == null || connection == null || created == null || updated == null) return null;
        if (o["version"] is not JsonValue version || !version.TryGetValue<double>(out var versionNumber)) return null;
        double Number(string key, double fallback) => o[key] is JsonValue v && v.TryGetValue<double>(out var n) ? n : fallback;
        return new DataExplorerSourceRecord
        {
            Name = name,
            Description = TextOf(o["description"]),
            Type = type,
            Connection = connection,
            ReadOnly = o["readOnly"] is JsonValue ro && ro.TryGetValue<bool>(out var readOnly) ? readOnly : DataExplorerSourceConstants.DefaultReadOnly,
            TimeoutMs = (int)Number("timeoutMs", DataExplorerSourceConstants.DefaultTimeoutMs),
            MaxRows = (int)Number("maxRows", DataExplorerSourceConstants.DefaultMaxRows),
            Masking = TextOf(o["masking"]),
            MaskColumns = ListOf(o["maskColumns"]),
            DropColumns = ListOf(o["dropColumns"]),
            AllowedObjects = ListOf(o["allowedObjects"]),
            RequiredPermissions = ListOf(o["requiredPermissions"]),
            ExportPermissions = ListOf(o["exportPermissions"]),
            Audit = o["audit"] is JsonValue au && au.TryGetValue<bool>(out var audit) ? audit : null,
            Origin = DataExplorerSourceConstants.Stored,
            Version = (long)versionNumber,
            CreatedAt = created,
            UpdatedAt = updated,
        };
    }
}

/// <summary>A source as the admin API lists it: the record, whether it is open and why not.</summary>
public sealed class DataExplorerSourceState : DataExplorerSourceRecord
{
    /// <summary><c>ready</c> or <c>error</c>.</summary>
    public string State { get; set; } = "ready";

    /// <summary>Why the source is not ready (never a connection string or a password).</summary>
    public string? Message { get; set; }

    public override JsonObject ToJson()
    {
        var o = base.ToJson();
        o["state"] = State;
        if (!string.IsNullOrEmpty(Message)) o["message"] = Message;
        return o;
    }
}

/// <summary>Where the source records are kept (a JSON file, or the server's shared settings store).</summary>
public interface IDataExplorerSourceStore
{
    /// <summary>True when several copies of a server see the same records.</summary>
    bool Shared { get; }

    Task<IReadOnlyList<DataExplorerSourceRecord>> ListAsync();

    Task<DataExplorerSourceRecord?> GetAsync(string name);

    /// <summary><paramref name="expectedVersion"/>: the version the stored record must have now (0: it must not exist), else <see cref="DataExplorerSourceException"/> <c>version_conflict</c>.</summary>
    Task PutAsync(DataExplorerSourceRecord record, long? expectedVersion = null);

    Task<bool> DeleteAsync(string name);
}

/// <summary>Why a sources call failed (<see cref="Code"/> is what the admin API answers with).</summary>
public sealed class DataExplorerSourceException(string code, string message, IReadOnlyDictionary<string, string>? fields = null) : Exception(message)
{
    /// <summary><c>invalid</c>, <c>exists</c>, <c>not_found</c>, <c>read_only_origin</c> or <c>version_conflict</c>.</summary>
    public string Code { get; } = code;

    public IReadOnlyDictionary<string, string>? Fields { get; } = fields;
}

/// <summary>What the per-plugin upgrade hands the manager for a provider plugin's old source: its name, the connection it became and the old settings.</summary>
public sealed class DataExplorerLegacySource
{
    public required string Name { get; init; }

    /// <summary>The connection the source reads.</summary>
    public string? Connection { get; init; }

    public string? Description { get; init; }

    /// <summary>The old settings under the source fields' names (<c>readOnly</c>, <c>timeoutMs</c>, <c>maxRows</c>).</summary>
    public JsonObject Settings { get; init; } = [];
}

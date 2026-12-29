using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>A record as JSON, in the key order and with the names every server writes (Node's <c>JSON.stringify</c> of the record).</summary>
public static class CliSecretRecordJson
{
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly HashSet<string> Known =
    [
        "name", "description", "owner", "managed", "version", "createdAt", "updatedAt", "rotatedAt", "kid", "wrappedKey", "value", "format", "type", "fields",
        "certificate", "file", "expiresAt", "rotateEveryDays", "onExpiry", "versionBy", "versionComment", "history", "environment", "rules", "inherit",
    ];

    public static JsonArray RulesToJson(IEnumerable<CliSecretRule> rules) =>
        new(rules.Select(r => (JsonNode?)new JsonObject
        {
            ["subject"] = new JsonObject { ["kind"] = r.Subject.Kind, ["id"] = r.Subject.Id },
            ["actions"] = new JsonArray(r.Actions.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
        }).ToArray());

    public static List<CliSecretRule> RulesFromJson(JsonNode? node) =>
        node is JsonArray array
            ? [.. array.OfType<JsonObject>().Select(o => o["subject"] is JsonObject s && Text(s, "kind") is { } kind && Text(s, "id") is { } id
                ? new CliSecretRule { Subject = new CliSecretRuleSubject { Kind = kind, Id = id }, Actions = Names(o["actions"]) }
                : null).OfType<CliSecretRule>()]
            : [];

    /// <summary>A folder record as JSON, in the order Node writes it: path, description, rules, inherit, createdAt, updatedAt.</summary>
    public static JsonObject FolderToJson(CliSecretFolderRecord folder)
    {
        var json = new JsonObject { ["path"] = folder.Path };
        if (!string.IsNullOrEmpty(folder.Description)) json["description"] = folder.Description;
        json["rules"] = RulesToJson(folder.Rules);
        json["inherit"] = folder.Inherit;
        if (folder.CreatedAt != null) json["createdAt"] = folder.CreatedAt;
        if (folder.UpdatedAt != null) json["updatedAt"] = folder.UpdatedAt;
        return json;
    }

    public static CliSecretFolderRecord? FolderFromJson(JsonNode? node) =>
        node is JsonObject o && Text(o, "path") is { } path
            ? new CliSecretFolderRecord
            {
                Path = path, Description = Text(o, "description"), Rules = RulesFromJson(o["rules"]), Inherit = !(o["inherit"] is JsonValue i && i.TryGetValue<bool>(out var keep) && !keep),
                CreatedAt = Text(o, "createdAt"), UpdatedAt = Text(o, "updatedAt"),
            }
            : null;

    public static JsonObject ToJson(CliSecretRecord record)
    {
        JsonObject json;
        if (record.Format == null)
        {
            // A first-round record is written as it was (until its first change makes it a second-round one)
            json = new JsonObject { ["name"] = record.Name };
            if (record.Description != null) json["description"] = record.Description;
            json["owner"] = record.Owner;
            json["managed"] = record.Managed;
            json["version"] = record.Version;
            json["createdAt"] = record.CreatedAt;
            json["updatedAt"] = record.UpdatedAt;
            json["rotatedAt"] = record.RotatedAt;
            json["kid"] = record.Kid;
            json["wrappedKey"] = record.WrappedKey;
            json["value"] = record.Value;
        }
        else
        {
            json = new JsonObject { ["name"] = record.Name };
            if (record.Environment != null) json["environment"] = record.Environment;
            json["owner"] = record.Owner;
            json["managed"] = record.Managed;
            json["createdAt"] = record.CreatedAt;
            json["updatedAt"] = record.UpdatedAt;
            json["format"] = record.Format;
            json["type"] = record.Type ?? CliSecretTypes.Text;
            if (record.Description != null) json["description"] = record.Description;
            if (record.ExpiresAt != null) json["expiresAt"] = record.ExpiresAt;
            if (record.RotateEveryDays != null) json["rotateEveryDays"] = record.RotateEveryDays;
            if (record.OnExpiry != null) json["onExpiry"] = record.OnExpiry;
            json["version"] = record.Version;
            json["rotatedAt"] = record.RotatedAt;
            json["kid"] = record.Kid;
            json["wrappedKey"] = record.WrappedKey;
            json["value"] = record.Value;
            json["fields"] = new JsonArray((record.Fields ?? []).Select(f => (JsonNode?)JsonValue.Create(f)).ToArray());
            if (record.Certificate is { } c)
                json["certificate"] = new JsonObject { ["subject"] = c.Subject, ["issuer"] = c.Issuer, ["notBefore"] = c.NotBefore, ["notAfter"] = c.NotAfter, ["fingerprint256"] = c.Fingerprint256 };
            if (record.File is { } f) json["file"] = new JsonObject { ["fileName"] = f.FileName, ["contentType"] = f.ContentType, ["size"] = f.Size };
            if (record.VersionBy != null) json["versionBy"] = record.VersionBy;
            if (record.VersionComment != null) json["versionComment"] = record.VersionComment;
            if (record.History is { Count: > 0 } history) json["history"] = new JsonArray(history.Select(h => (JsonNode?)HistoryJson(h)).ToArray());
            if (record.Rules is { Count: > 0 } rules) json["rules"] = RulesToJson(rules);
            if (record.Inherit == false) json["inherit"] = false;
        }
        if (record.Extra != null)
            foreach (var (key, value) in record.Extra) json[key] = value?.DeepClone();
        return json;
    }

    private static JsonObject HistoryJson(CliSecretHistoryEntry h)
    {
        var json = new JsonObject { ["version"] = h.Version, ["kid"] = h.Kid, ["wrappedKey"] = h.WrappedKey, ["value"] = h.Value, ["createdAt"] = h.CreatedAt };
        if (h.CreatedBy != null) json["createdBy"] = h.CreatedBy;
        if (h.Comment != null) json["comment"] = h.Comment;
        json["fields"] = new JsonArray(h.Fields.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray());
        return json;
    }

    public static string ToText(CliSecretRecord record) => ToJson(record).ToJsonString(Compact);

    private static string? Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long Whole(JsonNode? n)
    {
        if (n is JsonValue v && (v.TryGetValue<long>(out var l) || (v.TryGetValue<double>(out var d) && (l = (long)d) == d))) return l;
        return 0;
    }

    private static List<string> Names(JsonNode? n) => n is JsonArray a ? [.. a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>()] : [];

    /// <summary>The record in <paramref name="node"/>; null when it is not an object with a string name.</summary>
    public static CliSecretRecord? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o || Text(o, "name") is not { } name) return null;
        var record = new CliSecretRecord
        {
            Name = name,
            Description = Text(o, "description"),
            Owner = Text(o, "owner"),
            Managed = o["managed"] is JsonValue m && m.TryGetValue<bool>(out var b) && b,
            Version = Whole(o["version"]),
            CreatedAt = Text(o, "createdAt") ?? string.Empty,
            UpdatedAt = Text(o, "updatedAt") ?? string.Empty,
            RotatedAt = Text(o, "rotatedAt") ?? string.Empty,
            Kid = Text(o, "kid") ?? string.Empty,
            WrappedKey = Text(o, "wrappedKey") ?? string.Empty,
            Value = Text(o, "value") ?? string.Empty,
        };
        record.Environment = Text(o, "environment");
        if (o["rules"] is JsonArray) record.Rules = RulesFromJson(o["rules"]);
        if (o["inherit"] is JsonValue inherit && inherit.TryGetValue<bool>(out var keep) && !keep) record.Inherit = false;
        if (o["format"] != null) record.Format = (int)Whole(o["format"]);
        if (Text(o, "type") is { } type) record.Type = type;
        if (o["fields"] is JsonArray) record.Fields = Names(o["fields"]);
        if (o["certificate"] is JsonObject c)
            record.Certificate = new CliSecretCertificateInfo(Text(c, "subject") ?? "", Text(c, "issuer") ?? "", Text(c, "notBefore") ?? "", Text(c, "notAfter") ?? "", Text(c, "fingerprint256") ?? "");
        if (o["file"] is JsonObject f) record.File = new CliSecretFileInfo(Text(f, "fileName") ?? "", Text(f, "contentType") ?? "", Whole(f["size"]));
        record.ExpiresAt = Text(o, "expiresAt");
        if (o["rotateEveryDays"] != null) record.RotateEveryDays = (int)Whole(o["rotateEveryDays"]);
        record.OnExpiry = Text(o, "onExpiry");
        record.VersionBy = Text(o, "versionBy");
        record.VersionComment = Text(o, "versionComment");
        if (o["history"] is JsonArray history)
            record.History = [.. history.OfType<JsonObject>().Select(h => new CliSecretHistoryEntry
            {
                Version = Whole(h["version"]), Kid = Text(h, "kid") ?? "", WrappedKey = Text(h, "wrappedKey") ?? "", Value = Text(h, "value") ?? "",
                CreatedAt = Text(h, "createdAt") ?? "", CreatedBy = Text(h, "createdBy"), Comment = Text(h, "comment"), Fields = Names(h["fields"]),
            })];
        var extra = new JsonObject();
        foreach (var (key, value) in o) if (!Known.Contains(key)) extra[key] = value?.DeepClone();
        if (extra.Count > 0) record.Extra = extra;
        return record;
    }

    public static CliSecretRecord? FromText(string? text)
    {
        if (text == null) return null;
        try { return FromJson(JsonNode.Parse(text)); }
        catch (JsonException) { return null; }
    }
}

internal static class CliSecretStoreChecks
{
    public static void CheckVersion(string name, CliSecretRecord? current, long? expectedVersion)
    {
        if (expectedVersion is { } expected && (current?.Version ?? 0) != expected) throw new CliSecretConflictException(name);
    }
}

/// <summary>
/// Records in a JSON file <c>{ "format": 1, "items": [...] }</c>: read once, rewritten on every change (temporary file, then rename, mode 0600). A file that does
/// not parse, or is empty (a write that was cut off), is moved to <c>&lt;file&gt;.corrupt-&lt;time&gt;</c> and the store starts empty. The file is flushed to the disk before the rename.
/// A <paramref name="readOnly"/> store (the copy the plugins read while they register) never moves or writes a file.
/// </summary>
public sealed class JsonFileSecretStore(string file, ILogger? logger = null, bool readOnly = false) : ICliSecretStore
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly object _lock = new();
    private OrderedDictionary<string, CliSecretRecord>? _items;
    private OrderedDictionary<string, CliSecretFolderRecord>? _folders;

    public string File { get; } = file;

    /// <summary>The key a record is stored under.</summary>
    private static string KeyOf(CliSecretRecord record) => CliSecretRuleKinds.KeyOf(record.Name, record.Environment);

    public bool Shared => false;

    private OrderedDictionary<string, CliSecretRecord> Load()
    {
        if (_items != null) return _items;
        var items = new OrderedDictionary<string, CliSecretRecord>();
        var folders = new OrderedDictionary<string, CliSecretFolderRecord>();
        if (System.IO.File.Exists(File))
        {
            var text = System.IO.File.ReadAllText(File);
            try
            {
                if (text.Length == 0) throw new JsonException("the file is empty");
                var parsed = JsonNode.Parse(text);
                if (parsed is not (JsonObject or JsonArray)) throw new JsonException("not a secrets file");
                var list = parsed is JsonObject root ? root["items"] : null;
                if (list != null && list is not JsonArray) throw new JsonException("not a secrets file");
                var folderList = parsed is JsonObject top ? top["folders"] : null;
                if (folderList != null && folderList is not JsonArray) throw new JsonException("not a secrets file");
                foreach (var node in (JsonArray?)list ?? [])
                    if (CliSecretRecordJson.FromJson(node) is { } record) items[KeyOf(record)] = record;
                foreach (var node in (JsonArray?)folderList ?? [])
                    if (CliSecretRecordJson.FolderFromJson(node) is { } folder) folders[folder.Path] = folder;
            }
            catch (JsonException e)
            {
                items.Clear();
                folders.Clear();
                if (readOnly)
                {
                    logger?.LogWarning("{Text}", $"secrets file {File} is corrupt ({CliLogSafe.Scrub(e.Message)}); read as empty, the server moves it when it starts");
                }
                else
                {
                    var aside = $"{File}.corrupt-{DateTime.UtcNow:yyyy-MM-ddTHH-mm-ss-fffZ}";
                    System.IO.File.Move(File, aside);
                    logger?.LogWarning("{Text}", $"secrets file {File} is corrupt ({CliLogSafe.Scrub(e.Message)}); moved to {Path.GetFileName(aside)}, starting empty");
                }
            }
        }
        _items = items;
        _folders = folders;
        return items;
    }

    private void Save(OrderedDictionary<string, CliSecretRecord> items, OrderedDictionary<string, CliSecretFolderRecord>? folders = null)
    {
        folders ??= _folders ?? [];
        if (readOnly)
        {
            _items = items;
            _folders = folders;
            return;
        }
        var full = Path.GetFullPath(File);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var root = new JsonObject { ["format"] = 1, ["items"] = new JsonArray(items.Values.Select(r => (JsonNode?)CliSecretRecordJson.ToJson(r)).ToArray()) };
        if (folders.Count > 0) root["folders"] = new JsonArray(folders.Values.Select(f => (JsonNode?)CliSecretRecordJson.FolderToJson(f)).ToArray());
        // A name of its own per save: two stores of one file (two hosts of one process) never share a temp file
        var temp = $"{File}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        using (var stream = new FileStream(temp, CliSecretFiles.Private(FileMode.Create)))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(root.ToJsonString(Indented) + "\n"));
            // On the disk before the rename: a crash must leave the old file or the whole new one, never an empty file
            stream.Flush(true);
        }
        if (!OperatingSystem.IsWindows()) System.IO.File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        System.IO.File.Move(temp, File, true);
    }

    public Task<IReadOnlyList<CliSecretRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<CliSecretRecord>>([.. Load().Values.Select(r => r.Clone())]);
    }

    public Task<CliSecretRecord?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        lock (_lock) return Task.FromResult(Load().TryGetValue(name, out var r) ? r.Clone() : null);
    }

    public Task PutAsync(CliSecretRecord record, long? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var items = Load();
            var key = KeyOf(record);
            CliSecretStoreChecks.CheckVersion(key, items.GetValueOrDefault(key), expectedVersion);
            var next = new OrderedDictionary<string, CliSecretRecord>(items) { [key] = record.Clone() };
            Save(next);
            _items = next;
        }
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var items = Load();
            if (!items.ContainsKey(name)) return Task.FromResult(false);
            var next = new OrderedDictionary<string, CliSecretRecord>(items);
            next.Remove(name);
            Save(next);
            _items = next;
            return Task.FromResult(true);
        }
    }

    public bool SupportsFolders => true;

    public Task<IReadOnlyList<CliSecretFolderRecord>> ListFoldersAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            Load();
            return Task.FromResult<IReadOnlyList<CliSecretFolderRecord>>([.. _folders!.Values.Select(f => f.Clone())]);
        }
    }

    public Task PutFolderAsync(CliSecretFolderRecord folder, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var items = Load();
            var next = new OrderedDictionary<string, CliSecretFolderRecord>(_folders!) { [folder.Path] = folder.Clone() };
            Save(items, next);
            _folders = next;
        }
        return Task.CompletedTask;
    }

    public Task<bool> DeleteFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var items = Load();
            if (!_folders!.ContainsKey(path)) return Task.FromResult(false);
            var next = new OrderedDictionary<string, CliSecretFolderRecord>(_folders);
            next.Remove(path);
            Save(items, next);
            _folders = next;
            return Task.FromResult(true);
        }
    }
}

/// <summary>
/// Records in the server's settings store (provider <c>qcli.secrets</c>, section <c>items</c>, one key per name holding the record's JSON): copies of a server sharing the
/// store share the records.
/// </summary>
public sealed class ConfigStoreSecretStore(ICliConfigStore store) : ICliSecretStore
{
    public const string Provider = "qcli.secrets";
    public const string Section = "items";
    private const int MaxAttempts = 5;

    public bool Shared => true;

    private static CliSecretRecord? Parse(JsonNode? value) => value is JsonValue v && v.TryGetValue<string>(out var text) ? CliSecretRecordJson.FromText(text) : null;

    public async Task<IReadOnlyList<CliSecretRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        var section = await store.ReadAsync(Provider, Section, cancellationToken);
        return [.. section.Values.Values.Select(Parse).OfType<CliSecretRecord>()];
    }

    public async Task<CliSecretRecord?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        var section = await store.ReadAsync(Provider, Section, cancellationToken);
        return section.Values.TryGetValue(name, out var v) ? Parse(v) : null;
    }

    public async Task PutAsync(CliSecretRecord record, long? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var section = await store.ReadAsync(Provider, Section, cancellationToken);
            var key = CliSecretRuleKinds.KeyOf(record.Name, record.Environment);
            CliSecretStoreChecks.CheckVersion(key, section.Values.TryGetValue(key, out var current) ? Parse(current) : null, expectedVersion);
            try
            {
                await store.WriteAsync(Provider, Section, new Dictionary<string, JsonNode?> { [key] = JsonValue.Create(CliSecretRecordJson.ToText(record)) }, section.Version, cancellationToken);
                return;
            }
            // Another copy wrote another name meanwhile: look again (the version check above still guards this name)
            catch (CliConfigConflictException) when (attempt < MaxAttempts) { }
        }
    }

    public async Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var section = await store.ReadAsync(Provider, Section, cancellationToken);
            if (!section.Values.ContainsKey(name)) return false;
            try
            {
                await store.WriteAsync(Provider, Section, new Dictionary<string, JsonNode?> { [name] = null }, section.Version, cancellationToken);
                return true;
            }
            catch (CliConfigConflictException) when (attempt < MaxAttempts) { }
        }
    }

    public const string FoldersSection = "folders";

    public bool SupportsFolders => true;

    public async Task<IReadOnlyList<CliSecretFolderRecord>> ListFoldersAsync(CancellationToken cancellationToken = default)
    {
        var section = await store.ReadAsync(Provider, FoldersSection, cancellationToken);
        var output = new List<CliSecretFolderRecord>();
        foreach (var value in section.Values.Values)
        {
            // A damaged folder record is skipped
            try
            {
                if (value is JsonValue v && v.TryGetValue<string>(out var text) && CliSecretRecordJson.FolderFromJson(JsonNode.Parse(text)) is { } folder) output.Add(folder);
            }
            catch (JsonException) { }
        }
        return output;
    }

    public async Task PutFolderAsync(CliSecretFolderRecord folder, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var section = await store.ReadAsync(Provider, FoldersSection, cancellationToken);
            try
            {
                await store.WriteAsync(Provider, FoldersSection, new Dictionary<string, JsonNode?> { [folder.Path] = JsonValue.Create(CliSecretRecordJson.FolderToJson(folder).ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) }, section.Version, cancellationToken);
                return;
            }
            catch (CliConfigConflictException) when (attempt < MaxAttempts) { }
        }
    }

    public async Task<bool> DeleteFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var section = await store.ReadAsync(Provider, FoldersSection, cancellationToken);
            if (!section.Values.ContainsKey(path)) return false;
            try
            {
                await store.WriteAsync(Provider, FoldersSection, new Dictionary<string, JsonNode?> { [path] = null }, section.Version, cancellationToken);
                return true;
            }
            catch (CliConfigConflictException) when (attempt < MaxAttempts) { }
        }
    }
}

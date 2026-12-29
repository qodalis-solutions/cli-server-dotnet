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

    public static JsonObject ToJson(CliSecretRecord record)
    {
        var json = new JsonObject { ["name"] = record.Name };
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
        return json;
    }

    public static string ToText(CliSecretRecord record) => ToJson(record).ToJsonString(Compact);

    private static string? Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>The record in <paramref name="node"/>; null when it is not an object with a string name.</summary>
    public static CliSecretRecord? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o || Text(o, "name") is not { } name) return null;
        long version = 0;
        if (o["version"] is JsonValue v && (v.TryGetValue<long>(out var l) || (v.TryGetValue<double>(out var d) && (l = (long)d) == d))) version = l;
        return new CliSecretRecord
        {
            Name = name,
            Description = Text(o, "description"),
            Owner = Text(o, "owner"),
            Managed = o["managed"] is JsonValue m && m.TryGetValue<bool>(out var b) && b,
            Version = version,
            CreatedAt = Text(o, "createdAt") ?? string.Empty,
            UpdatedAt = Text(o, "updatedAt") ?? string.Empty,
            RotatedAt = Text(o, "rotatedAt") ?? string.Empty,
            Kid = Text(o, "kid") ?? string.Empty,
            WrappedKey = Text(o, "wrappedKey") ?? string.Empty,
            Value = Text(o, "value") ?? string.Empty,
        };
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

    public string File { get; } = file;

    public bool Shared => false;

    private OrderedDictionary<string, CliSecretRecord> Load()
    {
        if (_items != null) return _items;
        var items = new OrderedDictionary<string, CliSecretRecord>();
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
                foreach (var node in (JsonArray?)list ?? [])
                    if (CliSecretRecordJson.FromJson(node) is { } record) items[record.Name] = record;
            }
            catch (JsonException e)
            {
                items.Clear();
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
        return items;
    }

    private void Save(OrderedDictionary<string, CliSecretRecord> items)
    {
        if (readOnly)
        {
            _items = items;
            return;
        }
        var full = Path.GetFullPath(File);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var root = new JsonObject { ["format"] = 1, ["items"] = new JsonArray(items.Values.Select(r => (JsonNode?)CliSecretRecordJson.ToJson(r)).ToArray()) };
        var temp = $"{File}.{Environment.ProcessId}.tmp";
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
            CliSecretStoreChecks.CheckVersion(record.Name, items.GetValueOrDefault(record.Name), expectedVersion);
            var next = new OrderedDictionary<string, CliSecretRecord>(items) { [record.Name] = record.Clone() };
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
            CliSecretStoreChecks.CheckVersion(record.Name, section.Values.TryGetValue(record.Name, out var current) ? Parse(current) : null, expectedVersion);
            try
            {
                await store.WriteAsync(Provider, Section, new Dictionary<string, JsonNode?> { [record.Name] = JsonValue.Create(CliSecretRecordJson.ToText(record)) }, section.Version, cancellationToken);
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
}

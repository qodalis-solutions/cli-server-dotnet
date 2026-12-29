using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

internal static class CliSecretMountStoreChecks
{
    public static void CheckVersion(string id, CliSecretMountRecord? current, long? expected)
    {
        if (expected != null && (current?.Version ?? 0) != expected) throw new CliSecretMountException("version_conflict", $"the mount {id} was changed meanwhile");
    }

    public static Dictionary<string, CliSecretMountMeta> MetaOf(JsonNode? node)
    {
        var output = new Dictionary<string, CliSecretMountMeta>();
        if (node is JsonObject o) foreach (var (k, v) in o) if (v is JsonObject m) output[k] = new CliSecretMountMeta((JsonObject)m.DeepClone());
        return output;
    }

    public static JsonObject MetaJson(IReadOnlyDictionary<string, CliSecretMountMeta> meta)
    {
        var o = new JsonObject();
        foreach (var (k, v) in meta) o[k] = v.Json.DeepClone();
        return o;
    }

    public static CliSecretMountRecord? RecordOf(JsonNode? node) => node is JsonObject o && o["id"] is JsonValue v && v.TryGetValue<string>(out _) ? new CliSecretMountRecord((JsonObject)o.DeepClone()) : null;

    public static CliSecretMountDocument Copy(IEnumerable<CliSecretMountRecord> items, IReadOnlyDictionary<string, CliSecretMountMeta> meta) =>
        new([.. items.Select(r => r.Clone())], meta.ToDictionary(p => p.Key, p => p.Value.Clone()));
}

/// <summary>
/// Mounts in a JSON file <c>{ "format": 1, "items": [...], "meta": { &lt;vault name&gt;: {...} } }</c> in the data folder (the file Node writes): read once, rewritten on every change
/// (temporary file, then rename, mode 0600). It holds the mounts' plain settings and the local dates and descriptions of mounted secrets, never a value that came from a backend.
/// A file that does not parse is moved to <c>&lt;file&gt;.corrupt-&lt;time&gt;</c> and the store starts empty.
/// </summary>
public sealed class JsonFileSecretMountStore(string file, ILogger? logger = null) : ICliSecretMountStore
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly object _lock = new();
    private (OrderedDictionary<string, CliSecretMountRecord> Items, Dictionary<string, CliSecretMountMeta> Meta)? _doc;

    public string File { get; } = file;
    public bool Shared => false;

    private (OrderedDictionary<string, CliSecretMountRecord> Items, Dictionary<string, CliSecretMountMeta> Meta) Read()
    {
        if (_doc is { } cached) return cached;
        var doc = (Items: new OrderedDictionary<string, CliSecretMountRecord>(), Meta: new Dictionary<string, CliSecretMountMeta>());
        if (System.IO.File.Exists(File))
        {
            var text = System.IO.File.ReadAllText(File);
            try
            {
                var parsed = string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text);
                if (parsed is not JsonObject root || (root["items"] != null && root["items"] is not JsonArray)) throw new JsonException("not a mounts file");
                foreach (var node in (JsonArray?)root["items"] ?? [])
                    if (CliSecretMountStoreChecks.RecordOf(node) is { } record) doc.Items[record.Id] = record;
                doc.Meta = CliSecretMountStoreChecks.MetaOf(root["meta"]);
            }
            catch (JsonException e)
            {
                doc = (new OrderedDictionary<string, CliSecretMountRecord>(), new Dictionary<string, CliSecretMountMeta>());
                var aside = $"{File}.corrupt-{DateTime.UtcNow:yyyy-MM-ddTHH-mm-ss-fffZ}";
                System.IO.File.Move(File, aside);
                logger?.LogWarning("{Text}", $"mounts file {File} is corrupt ({CliLogSafe.Scrub(e.Message)}); moved to {Path.GetFileName(aside)}, starting empty");
            }
        }
        _doc = doc;
        return doc;
    }

    private void Save((OrderedDictionary<string, CliSecretMountRecord> Items, Dictionary<string, CliSecretMountMeta> Meta) doc)
    {
        var full = Path.GetFullPath(File);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var root = new JsonObject
        {
            ["format"] = 1,
            ["items"] = new JsonArray(doc.Items.Values.Select(r => (JsonNode?)r.Json.DeepClone()).ToArray()),
            ["meta"] = CliSecretMountStoreChecks.MetaJson(doc.Meta),
        };
        var temp = $"{File}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        using (var stream = new FileStream(temp, CliSecretFiles.Private(FileMode.Create)))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(root.ToJsonString(Indented) + "\n"));
            stream.Flush(true);
        }
        if (!OperatingSystem.IsWindows()) System.IO.File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        System.IO.File.Move(temp, File, true);
        _doc = doc;
    }

    public Task<CliSecretMountDocument> LoadAsync()
    {
        lock (_lock)
        {
            var doc = Read();
            return Task.FromResult(CliSecretMountStoreChecks.Copy(doc.Items.Values, doc.Meta));
        }
    }

    public Task PutItemAsync(CliSecretMountRecord record, long? expectedVersion = null)
    {
        lock (_lock)
        {
            var doc = Read();
            CliSecretMountStoreChecks.CheckVersion(record.Id, doc.Items.GetValueOrDefault(record.Id), expectedVersion);
            var items = new OrderedDictionary<string, CliSecretMountRecord>(doc.Items) { [record.Id] = record.Clone() };
            Save((items, doc.Meta));
        }
        return Task.CompletedTask;
    }

    public Task<bool> DeleteItemAsync(string id)
    {
        lock (_lock)
        {
            var doc = Read();
            if (!doc.Items.ContainsKey(id)) return Task.FromResult(false);
            var items = new OrderedDictionary<string, CliSecretMountRecord>(doc.Items);
            items.Remove(id);
            Save((items, doc.Meta));
            return Task.FromResult(true);
        }
    }

    public Task PutMetaAsync(string name, CliSecretMountMeta? meta)
    {
        lock (_lock)
        {
            var doc = Read();
            var next = new Dictionary<string, CliSecretMountMeta>(doc.Meta);
            if (meta is { IsEmpty: false }) next[name] = meta.Clone();
            else next.Remove(name);
            Save((doc.Items, next));
        }
        return Task.CompletedTask;
    }
}

/// <summary>Mounts in the server's settings store (provider <c>qcli.secrets</c>, section <c>mounts</c>): a key <c>item.&lt;id&gt;</c> per mount and the key <c>meta</c> (JSON). Copies sharing the store share the mounts.</summary>
public sealed class ConfigStoreSecretMountStore(ICliConfigStore store) : ICliSecretMountStore
{
    public const string Provider = "qcli.secrets";
    public const string Section = "mounts";
    private const string ItemPrefix = "item.";
    private const int MaxAttempts = 5;

    public bool Shared => true;

    private static JsonNode? Json(JsonNode? value)
    {
        if (value is not JsonValue v || !v.TryGetValue<string>(out var text)) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    public async Task<CliSecretMountDocument> LoadAsync()
    {
        var section = await store.ReadAsync(Provider, Section);
        var items = new List<CliSecretMountRecord>();
        foreach (var (key, value) in section.Values)
            if (key.StartsWith(ItemPrefix, StringComparison.Ordinal) && CliSecretMountStoreChecks.RecordOf(Json(value)) is { } record) items.Add(record);
        var meta = section.Values.TryGetValue("meta", out var m) ? CliSecretMountStoreChecks.MetaOf(Json(m)) : [];
        return new CliSecretMountDocument(items, meta);
    }

    private async Task<bool> ChangeAsync(Func<IReadOnlyDictionary<string, JsonNode?>, Dictionary<string, JsonNode?>?> build)
    {
        for (var attempt = 0; ; attempt++)
        {
            var section = await store.ReadAsync(Provider, Section);
            var changes = build(section.Values);
            if (changes == null) return false;
            try
            {
                await store.WriteAsync(Provider, Section, changes, section.Version);
                return true;
            }
            catch (CliConfigConflictException) when (attempt < MaxAttempts) { }
        }
    }

    public async Task PutItemAsync(CliSecretMountRecord record, long? expectedVersion = null) =>
        await ChangeAsync(values =>
        {
            CliSecretMountStoreChecks.CheckVersion(record.Id, values.TryGetValue(ItemPrefix + record.Id, out var current) ? CliSecretMountStoreChecks.RecordOf(Json(current)) : null, expectedVersion);
            return new Dictionary<string, JsonNode?> { [ItemPrefix + record.Id] = record.Json.ToJsonString() };
        });

    public Task<bool> DeleteItemAsync(string id) =>
        ChangeAsync(values => values.ContainsKey(ItemPrefix + id) ? new Dictionary<string, JsonNode?> { [ItemPrefix + id] = null } : null);

    public async Task PutMetaAsync(string name, CliSecretMountMeta? meta) =>
        await ChangeAsync(values =>
        {
            var all = values.TryGetValue("meta", out var current) ? CliSecretMountStoreChecks.MetaOf(Json(current)) : [];
            if (meta is { IsEmpty: false }) all[name] = meta.Clone();
            else all.Remove(name);
            return new Dictionary<string, JsonNode?> { ["meta"] = CliSecretMountStoreChecks.MetaJson(all).ToJsonString() };
        });
}

/// <summary>Mounts in memory only (tests, and a host that keeps none).</summary>
public sealed class MemorySecretMountStore : ICliSecretMountStore
{
    private readonly object _lock = new();
    private readonly OrderedDictionary<string, CliSecretMountRecord> _items = [];
    private readonly Dictionary<string, CliSecretMountMeta> _meta = [];

    public bool Shared => false;

    public Task<CliSecretMountDocument> LoadAsync()
    {
        lock (_lock) return Task.FromResult(CliSecretMountStoreChecks.Copy(_items.Values, _meta));
    }

    public Task PutItemAsync(CliSecretMountRecord record, long? expectedVersion = null)
    {
        lock (_lock)
        {
            CliSecretMountStoreChecks.CheckVersion(record.Id, _items.GetValueOrDefault(record.Id), expectedVersion);
            _items[record.Id] = record.Clone();
        }
        return Task.CompletedTask;
    }

    public Task<bool> DeleteItemAsync(string id)
    {
        lock (_lock) return Task.FromResult(_items.Remove(id));
    }

    public Task PutMetaAsync(string name, CliSecretMountMeta? meta)
    {
        lock (_lock)
        {
            if (meta is { IsEmpty: false }) _meta[name] = meta.Clone();
            else _meta.Remove(name);
        }
        return Task.CompletedTask;
    }
}

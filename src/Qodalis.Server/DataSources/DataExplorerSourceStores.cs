using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.DataSources;

internal static class DataExplorerSourceStoreChecks
{
    /// <summary>The stored version must be <paramref name="expected"/> (0: the record must not exist).</summary>
    public static void CheckVersion(string name, DataExplorerSourceRecord? current, long? expected)
    {
        if (expected != null && (current?.Version ?? 0) != expected)
            throw new DataExplorerSourceException("version_conflict", $"the source {name} was changed meanwhile");
    }
}

/// <summary>
/// Records in a JSON file <c>{ "format": 1, "items": [...] }</c> (the file Node writes): read once, rewritten on every change (temporary file, flushed, renamed, mode 0600).
/// A file that does not parse is moved to <c>&lt;file&gt;.corrupt-&lt;time&gt;</c> and the store starts empty.
/// </summary>
public sealed class JsonFileDataExplorerSourceStore(string file, ILogger? logger = null) : IDataExplorerSourceStore
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly object _lock = new();
    private OrderedDictionary<string, DataExplorerSourceRecord>? _items;

    public string File { get; } = file;

    public bool Shared => false;

    private OrderedDictionary<string, DataExplorerSourceRecord> Read()
    {
        if (_items != null) return _items;
        var items = new OrderedDictionary<string, DataExplorerSourceRecord>();
        if (System.IO.File.Exists(File))
        {
            var text = System.IO.File.ReadAllText(File);
            try
            {
                if (text.Length == 0) throw new JsonException("the file is empty");
                if (JsonNode.Parse(text) is not JsonObject root || (root["items"] != null && root["items"] is not JsonArray)) throw new JsonException("not a sources file");
                foreach (var node in (JsonArray?)root["items"] ?? [])
                    if (DataExplorerSourceRecord.FromJson(node) is { } record) items[record.Name] = record;
            }
            catch (JsonException e)
            {
                items = [];
                var aside = $"{File}.corrupt-{DateTime.UtcNow:yyyy-MM-ddTHH-mm-ss-fffZ}";
                System.IO.File.Move(File, aside);
                logger?.LogWarning("{Text}", $"data sources file {File} is corrupt ({QdLogSafe.Scrub(e.Message)}); moved to {Path.GetFileName(aside)}, starting empty");
            }
        }
        _items = items;
        return items;
    }

    private void Save(OrderedDictionary<string, DataExplorerSourceRecord> items)
    {
        var full = Path.GetFullPath(File);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var root = new JsonObject { ["format"] = 1, ["items"] = new JsonArray(items.Values.Select(r => (JsonNode?)r.ToJson()).ToArray()) };
        var temp = $"{File}.{Environment.ProcessId}.tmp";
        using (var stream = new FileStream(temp, QdSecretFiles.Private(FileMode.Create)))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(root.ToJsonString(Indented) + "\n"));
            // On the disk before the rename: a crash must leave the old file or the whole new one
            stream.Flush(true);
        }
        if (!OperatingSystem.IsWindows()) System.IO.File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        System.IO.File.Move(temp, File, true);
        _items = items;
    }

    public Task<IReadOnlyList<DataExplorerSourceRecord>> ListAsync()
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<DataExplorerSourceRecord>>([.. Read().Values.Select(r => r.Clone())]);
    }

    public Task<DataExplorerSourceRecord?> GetAsync(string name)
    {
        lock (_lock) return Task.FromResult(Read().GetValueOrDefault(name)?.Clone());
    }

    public Task PutAsync(DataExplorerSourceRecord record, long? expectedVersion = null)
    {
        lock (_lock)
        {
            var current = Read();
            DataExplorerSourceStoreChecks.CheckVersion(record.Name, current.GetValueOrDefault(record.Name), expectedVersion);
            Save(new OrderedDictionary<string, DataExplorerSourceRecord>(current) { [record.Name] = record.Clone() });
        }
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string name)
    {
        lock (_lock)
        {
            var current = Read();
            if (!current.ContainsKey(name)) return Task.FromResult(false);
            var items = new OrderedDictionary<string, DataExplorerSourceRecord>(current);
            items.Remove(name);
            Save(items);
            return Task.FromResult(true);
        }
    }
}

/// <summary>
/// Records in the server's settings store (provider <c>qd.data-sources</c>, section <c>items</c>): one key <c>item.&lt;name&gt;</c> per record holding its JSON. Copies of a
/// server sharing the store share the records.
/// </summary>
public sealed class ConfigStoreDataExplorerSourceStore(IQdConfigStore store) : IDataExplorerSourceStore
{
    public const string Provider = "qd.data-sources";
    public const string Section = "items";
    private const string ItemPrefix = "item.";
    private const int MaxAttempts = 5;

    public bool Shared => true;

    private static DataExplorerSourceRecord? Parse(JsonNode? value)
    {
        if (value is not JsonValue v || !v.TryGetValue<string>(out var text)) return null;
        try { return DataExplorerSourceRecord.FromJson(JsonNode.Parse(text)); }
        catch (JsonException) { return null; }
    }

    public async Task<IReadOnlyList<DataExplorerSourceRecord>> ListAsync()
    {
        var section = await store.ReadAsync(Provider, Section);
        return [.. section.Values.Where(kv => kv.Key.StartsWith(ItemPrefix, StringComparison.Ordinal)).Select(kv => Parse(kv.Value)).OfType<DataExplorerSourceRecord>()];
    }

    public async Task<DataExplorerSourceRecord?> GetAsync(string name)
    {
        var section = await store.ReadAsync(Provider, Section);
        return section.Values.TryGetValue(ItemPrefix + name, out var value) ? Parse(value) : null;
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
            // Another copy wrote another key meanwhile: look again (the version check in the builder still guards the record)
            catch (QdConfigConflictException) when (attempt < MaxAttempts) { }
        }
    }

    public async Task PutAsync(DataExplorerSourceRecord record, long? expectedVersion = null) =>
        await ChangeAsync(values =>
        {
            DataExplorerSourceStoreChecks.CheckVersion(record.Name, values.TryGetValue(ItemPrefix + record.Name, out var current) ? Parse(current) : null, expectedVersion);
            return new Dictionary<string, JsonNode?> { [ItemPrefix + record.Name] = record.ToJson().ToJsonString() };
        });

    public Task<bool> DeleteAsync(string name) =>
        ChangeAsync(values => values.ContainsKey(ItemPrefix + name) ? new Dictionary<string, JsonNode?> { [ItemPrefix + name] = null } : null);
}

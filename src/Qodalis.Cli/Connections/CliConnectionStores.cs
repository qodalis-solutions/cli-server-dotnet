using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Connections;

internal static class CliConnectionStoreChecks
{
    public static void CheckVersion(string name, CliStoredConnection? current, long? expected)
    {
        if (expected != null && (current?.Version ?? 0) != expected) throw new CliConnectionException("version_conflict", $"the connection {name} was changed meanwhile");
    }

    public static Dictionary<string, string> DefaultsOf(JsonNode? node)
    {
        var output = new Dictionary<string, string>();
        if (node is JsonObject o) foreach (var (k, v) in o) if (v is JsonValue jv && jv.TryGetValue<string>(out var s)) output[k] = s;
        return output;
    }

    public static List<string> IdsOf(JsonNode? node) =>
        node is JsonArray a ? [.. a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>()] : [];
}

/// <summary>
/// Records in a JSON file <c>{ "format": 1, "items": [...], "defaults": { &lt;kind&gt;: &lt;name&gt; }, "upgraded": [...] }</c> (the file Node writes): read once, rewritten on every
/// change (temporary file, flushed to the disk, then renamed, mode 0600). A file that does not parse, or is empty (a write that was cut off), is moved to
/// <c>&lt;file&gt;.corrupt-&lt;time&gt;</c> and the store starts empty. A <paramref name="readOnly"/> store (the copy the plugins read while they register) never moves or writes a file.
/// </summary>
public sealed class JsonFileConnectionStore(string file, ILogger? logger = null, bool readOnly = false) : ICliConnectionStore
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly object _lock = new();
    private (OrderedDictionary<string, CliStoredConnection> Items, Dictionary<string, string> Defaults, List<string> Upgraded)? _doc;

    public string File { get; } = file;

    public bool Shared => false;

    private (OrderedDictionary<string, CliStoredConnection> Items, Dictionary<string, string> Defaults, List<string> Upgraded) Read()
    {
        if (_doc is { } cached) return cached;
        var doc = (Items: new OrderedDictionary<string, CliStoredConnection>(), Defaults: new Dictionary<string, string>(), Upgraded: new List<string>());
        if (System.IO.File.Exists(File))
        {
            var text = System.IO.File.ReadAllText(File);
            try
            {
                if (text.Length == 0) throw new JsonException("the file is empty");
                var parsed = JsonNode.Parse(text);
                if (parsed is not JsonObject root || (root["items"] != null && root["items"] is not JsonArray)) throw new JsonException("not a connections file");
                foreach (var node in (JsonArray?)root["items"] ?? [])
                    if (CliStoredConnection.FromJson(node) is { } record) doc.Items[record.Name] = record;
                doc.Defaults = CliConnectionStoreChecks.DefaultsOf(root["defaults"]);
                doc.Upgraded = CliConnectionStoreChecks.IdsOf(root["upgraded"]);
            }
            catch (JsonException e)
            {
                doc = (new OrderedDictionary<string, CliStoredConnection>(), new Dictionary<string, string>(), new List<string>());
                if (readOnly)
                {
                    logger?.LogWarning("{Text}", $"connections file {File} is corrupt ({Qodalis.Cli.Secrets.CliLogSafe.Scrub(e.Message)}); read as empty, the server moves it when it starts");
                }
                else
                {
                    var aside = $"{File}.corrupt-{DateTime.UtcNow:yyyy-MM-ddTHH-mm-ss-fffZ}";
                    System.IO.File.Move(File, aside);
                    logger?.LogWarning("{Text}", $"connections file {File} is corrupt ({Qodalis.Cli.Secrets.CliLogSafe.Scrub(e.Message)}); moved to {Path.GetFileName(aside)}, starting empty");
                }
            }
        }
        _doc = doc;
        return doc;
    }

    private void Save((OrderedDictionary<string, CliStoredConnection> Items, Dictionary<string, string> Defaults, List<string> Upgraded) doc)
    {
        if (readOnly)
        {
            _doc = doc;
            return;
        }
        var full = Path.GetFullPath(File);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var defaults = new JsonObject();
        foreach (var (kind, name) in doc.Defaults) defaults[kind] = name;
        var root = new JsonObject
        {
            ["format"] = 1,
            ["items"] = new JsonArray(doc.Items.Values.Select(r => (JsonNode?)r.ToJson()).ToArray()),
            ["defaults"] = defaults,
            ["upgraded"] = new JsonArray(doc.Upgraded.Select(u => (JsonNode?)JsonValue.Create(u)).ToArray()),
        };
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
        _doc = doc;
    }

    public Task<CliConnectionDocument> LoadAsync()
    {
        lock (_lock)
        {
            var doc = Read();
            return Task.FromResult(new CliConnectionDocument { Items = [.. doc.Items.Values.Select(r => r.Clone())], Defaults = new Dictionary<string, string>(doc.Defaults), Upgraded = [.. doc.Upgraded] });
        }
    }

    public Task PutItemAsync(CliStoredConnection record, long? expectedVersion = null)
    {
        lock (_lock)
        {
            var doc = Read();
            CliConnectionStoreChecks.CheckVersion(record.Name, doc.Items.GetValueOrDefault(record.Name), expectedVersion);
            var items = new OrderedDictionary<string, CliStoredConnection>(doc.Items) { [record.Name] = record.Clone() };
            Save((items, doc.Defaults, doc.Upgraded));
        }
        return Task.CompletedTask;
    }

    public Task<bool> DeleteItemAsync(string name)
    {
        lock (_lock)
        {
            var doc = Read();
            if (!doc.Items.ContainsKey(name)) return Task.FromResult(false);
            var items = new OrderedDictionary<string, CliStoredConnection>(doc.Items);
            items.Remove(name);
            Save((items, doc.Defaults, doc.Upgraded));
            return Task.FromResult(true);
        }
    }

    public Task PutDefaultsAsync(IReadOnlyDictionary<string, string> defaults)
    {
        lock (_lock)
        {
            var doc = Read();
            Save((doc.Items, new Dictionary<string, string>(defaults), doc.Upgraded));
        }
        return Task.CompletedTask;
    }

    public Task PutUpgradedAsync(IReadOnlyList<string> upgraded)
    {
        lock (_lock)
        {
            var doc = Read();
            Save((doc.Items, doc.Defaults, [.. upgraded]));
        }
        return Task.CompletedTask;
    }
}

/// <summary>
/// Records in the server's settings store (provider <c>qcli.connections</c>, section <c>items</c>): one key <c>item.&lt;name&gt;</c> per record holding its JSON, and the keys
/// <c>defaults</c> and <c>upgraded</c>. Copies of a server sharing the store share the records.
/// </summary>
public sealed class ConfigStoreConnectionStore(ICliConfigStore store) : ICliConnectionStore
{
    public const string Provider = "qcli.connections";
    public const string Section = "items";
    private const string ItemPrefix = "item.";
    private const int MaxAttempts = 5;

    public bool Shared => true;

    private static CliStoredConnection? Parse(JsonNode? value) =>
        value is JsonValue v && v.TryGetValue<string>(out var text) ? Try(() => CliStoredConnection.FromJson(JsonNode.Parse(text))) : null;

    private static JsonNode? Json(JsonNode? value) => value is JsonValue v && v.TryGetValue<string>(out var text) ? Try(() => JsonNode.Parse(text)) : null;

    private static T? Try<T>(Func<T?> parse)
    {
        try { return parse(); }
        catch (JsonException) { return default; }
    }

    public async Task<CliConnectionDocument> LoadAsync()
    {
        var section = await store.ReadAsync(Provider, Section);
        var document = new CliConnectionDocument
        {
            Defaults = CliConnectionStoreChecks.DefaultsOf(section.Values.TryGetValue("defaults", out var d) ? Json(d) : null),
            Upgraded = CliConnectionStoreChecks.IdsOf(section.Values.TryGetValue("upgraded", out var u) ? Json(u) : null),
        };
        foreach (var (key, value) in section.Values)
            if (key.StartsWith(ItemPrefix, StringComparison.Ordinal) && Parse(value) is { } record) document.Items.Add(record);
        return document;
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
            catch (CliConfigConflictException) when (attempt < MaxAttempts) { }
        }
    }

    public async Task PutItemAsync(CliStoredConnection record, long? expectedVersion = null) =>
        await ChangeAsync(values =>
        {
            CliConnectionStoreChecks.CheckVersion(record.Name, values.TryGetValue(ItemPrefix + record.Name, out var current) ? Parse(current) : null, expectedVersion);
            return new Dictionary<string, JsonNode?> { [ItemPrefix + record.Name] = record.ToJson().ToJsonString() };
        });

    public Task<bool> DeleteItemAsync(string name) =>
        ChangeAsync(values => values.ContainsKey(ItemPrefix + name) ? new Dictionary<string, JsonNode?> { [ItemPrefix + name] = null } : null);

    public async Task PutDefaultsAsync(IReadOnlyDictionary<string, string> defaults)
    {
        var json = new JsonObject();
        foreach (var (kind, name) in defaults) json[kind] = name;
        await ChangeAsync(_ => new Dictionary<string, JsonNode?> { ["defaults"] = json.ToJsonString() });
    }

    public async Task PutUpgradedAsync(IReadOnlyList<string> upgraded) =>
        await ChangeAsync(_ => new Dictionary<string, JsonNode?> { ["upgraded"] = new JsonArray(upgraded.Select(u => (JsonNode?)JsonValue.Create(u)).ToArray()).ToJsonString() });
}

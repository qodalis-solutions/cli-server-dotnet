using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Jobs.Definitions;

/// <summary>A stored runtime job: the definition, its revision (the optimistic-lock counter) and the version it was last saved as. Dates are ISO text (<c>2026-12-24T10:00:00.000Z</c>).</summary>
public sealed record JobDefinitionRecord(
    string Name,
    JsonObject Definition,
    int Revision,
    int Version,
    string CreatedAt,
    string? CreatedBy,
    string UpdatedAt,
    string? UpdatedBy)
{
    /// <summary>A copy that shares no JSON with this one.</summary>
    public JobDefinitionRecord Copy() => this with { Definition = (JsonObject)Definition.DeepClone() };
}

/// <summary>A saved version of a definition (every save is a version).</summary>
public sealed record JobDefinitionVersionRecord(string Name, int Version, JsonObject Definition, string SavedAt, string? SavedBy, string? Note)
{
    public JobDefinitionVersionRecord Copy() => this with { Definition = (JsonObject)Definition.DeepClone() };

    public JobDefinitionVersionRow ToRow() => new(Name, Version, SavedAt, SavedBy, Note);
}

/// <summary>A version without its definition: what a versions list gives.</summary>
public sealed record JobDefinitionVersionRow(string Name, int Version, string SavedAt, string? SavedBy, string? Note);

/// <summary>A page of a list: the items of the page and the total.</summary>
public sealed record JobDefinitionPage<T>(IReadOnlyList<T> Items, int Total);

/// <summary>
/// Where the definitions of runtime jobs are kept (memory, a JSON file, or a database with <c>AddEfCoreJobStorage</c>). Run history is the scheduler's, not the store's.
/// Every method that changes the data is atomic.
/// </summary>
public interface IQdJobDefinitionStore
{
    /// <summary><c>memory</c>, <c>json</c> or <c>sql</c>.</summary>
    string Kind { get; }

    /// <summary>Completes when the store can be used (a file read, tables created); throws when it cannot.</summary>
    Task ReadyAsync(CancellationToken ct = default);

    /// <summary>Every definition, by name (UTF-16 code unit order).</summary>
    Task<IReadOnlyList<JobDefinitionRecord>> ListAsync(CancellationToken ct = default);

    Task<JobDefinitionRecord?> GetAsync(string name, CancellationToken ct = default);

    /// <summary>False when the name exists. Inserts the first version too.</summary>
    Task<bool> InsertAsync(JobDefinitionRecord record, JobDefinitionVersionRecord version, CancellationToken ct = default);

    /// <summary>
    /// Replaces the record when its revision is <paramref name="expectedRevision"/> (the new one is <c>record.Revision</c>; <c>CreatedAt</c> and <c>CreatedBy</c> are kept) and adds the version.
    /// False on a revision mismatch or when the name is gone; nothing is changed then.
    /// </summary>
    Task<bool> UpdateAsync(JobDefinitionRecord record, int expectedRevision, JobDefinitionVersionRecord version, CancellationToken ct = default);

    /// <summary>Deletes the definition and its versions (nothing when the name is unknown).</summary>
    Task RemoveAsync(string name, CancellationToken ct = default);

    /// <summary>The versions of a definition, newest first.</summary>
    Task<JobDefinitionPage<JobDefinitionVersionRow>> ListVersionsAsync(string name, int skip, int size, CancellationToken ct = default);

    Task<JobDefinitionVersionRecord?> GetVersionAsync(string name, int version, CancellationToken ct = default);
}

/// <summary>Definitions in memory (the default without a data directory; lost on a restart). Callers never share JSON with the store.</summary>
public class InMemoryJobDefinitionStore : IQdJobDefinitionStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, JobDefinitionRecord> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<JobDefinitionVersionRecord>> _versions = new(StringComparer.Ordinal);

    public virtual string Kind => "memory";

    public virtual Task ReadyAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Called, under the store's lock, after each change (the JSON store writes its file). A change and its file never interleave with another change.</summary>
    protected virtual void Changed() { }

    /// <summary>Puts a record read from storage in place, without a change notice (the JSON store's load).</summary>
    protected void Load(IEnumerable<JobDefinitionRecord> records, IEnumerable<JobDefinitionVersionRecord> versions)
    {
        lock (_gate)
        {
            foreach (var record in records) _records[record.Name] = record;
            foreach (var version in versions)
            {
                if (!_versions.TryGetValue(version.Name, out var list)) _versions[version.Name] = list = [];
                list.Add(version);
            }
        }
    }

    /// <summary>The content to write to disk: every record and version.</summary>
    protected (List<JobDefinitionRecord> Records, List<JobDefinitionVersionRecord> Versions) Snapshot() =>
        ([.. _records.Values], [.. _versions.Values.SelectMany(v => v)]);

    public Task<IReadOnlyList<JobDefinitionRecord>> ListAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<JobDefinitionRecord>>([.. _records.Values.OrderBy(r => r.Name, StringComparer.Ordinal).Select(r => r.Copy())]);
    }

    public Task<JobDefinitionRecord?> GetAsync(string name, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_records.TryGetValue(name, out var found) ? found.Copy() : null);
    }

    public Task<bool> InsertAsync(JobDefinitionRecord record, JobDefinitionVersionRecord version, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_records.ContainsKey(record.Name)) return Task.FromResult(false);
            _records[record.Name] = record.Copy();
            _versions[record.Name] = [version.Copy()];
            Changed();
            return Task.FromResult(true);
        }
    }

    public Task<bool> UpdateAsync(JobDefinitionRecord record, int expectedRevision, JobDefinitionVersionRecord version, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_records.TryGetValue(record.Name, out var current) || current.Revision != expectedRevision) return Task.FromResult(false);
            _records[record.Name] = record.Copy() with { CreatedAt = current.CreatedAt, CreatedBy = current.CreatedBy };
            if (!_versions.TryGetValue(record.Name, out var list)) _versions[record.Name] = list = [];
            list.Add(version.Copy());
            Changed();
            return Task.FromResult(true);
        }
    }

    public Task RemoveAsync(string name, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _records.Remove(name);
            _versions.Remove(name);
            Changed();
        }
        return Task.CompletedTask;
    }

    public Task<JobDefinitionPage<JobDefinitionVersionRow>> ListVersionsAsync(string name, int skip, int size, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var all = (_versions.TryGetValue(name, out var list) ? list : []).OrderByDescending(v => v.Version).ToList();
            return Task.FromResult(new JobDefinitionPage<JobDefinitionVersionRow>([.. all.Skip(skip).Take(size).Select(v => v.ToRow())], all.Count));
        }
    }

    public Task<JobDefinitionVersionRecord?> GetVersionAsync(string name, int version, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_versions.TryGetValue(name, out var list) ? list.FirstOrDefault(v => v.Version == version)?.Copy() : null);
    }
}

/// <summary>
/// Definitions in a JSON file (<c>&lt;dataDir&gt;/jobs/definitions.json</c>, the file of the Node and Python servers): loaded once, written after every change through a temp file and a
/// rename (the file is never half written). Revisions are checked in memory, so one server instance owns the file.
/// </summary>
public sealed class JsonJobDefinitionStore : InMemoryJobDefinitionStore
{
    private readonly Lazy<Task> _ready;

    public JsonJobDefinitionStore(string dataDir)
    {
        File = Path.Combine(dataDir, "jobs", "definitions.json");
        _ready = new Lazy<Task>(() => Task.Run(Read));
    }

    public string File { get; }

    public override string Kind => "json";

    public override Task ReadyAsync(CancellationToken ct = default) => _ready.Value;

    private void Read()
    {
        string text;
        try
        {
            text = System.IO.File.ReadAllText(File);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(text);
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException($"{File} is not valid JSON: {e.Message}", e);
        }
        var root = parsed as JsonObject ?? throw new InvalidOperationException($"{File} is not valid JSON: it is not an object");
        var records = (root["definitions"] as JsonArray ?? []).OfType<JsonObject>().Select(Record).ToList();
        var versions = (root["versions"] as JsonArray ?? []).OfType<JsonObject>().Select(Version).ToList();
        Load(records, versions);
    }

    private static string? Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int Number(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;

    private static JobDefinitionRecord Record(JsonObject o) => new(Text(o, "name") ?? "", (JsonObject)(o["definition"] as JsonObject ?? new JsonObject()).DeepClone(), Number(o, "revision"), Number(o, "version"),
        Text(o, "createdAt") ?? "", Text(o, "createdBy"), Text(o, "updatedAt") ?? "", Text(o, "updatedBy"));

    private static JobDefinitionVersionRecord Version(JsonObject o) => new(Text(o, "name") ?? "", Number(o, "version"), (JsonObject)(o["definition"] as JsonObject ?? new JsonObject()).DeepClone(),
        Text(o, "savedAt") ?? "", Text(o, "savedBy"), Text(o, "note"));

    protected override void Changed()
    {
        var (records, versions) = Snapshot();
        var body = new JsonObject
        {
            ["definitions"] = new JsonArray([.. records.Select(r => (JsonNode)new JsonObject
            {
                ["name"] = r.Name, ["definition"] = r.Definition.DeepClone(), ["revision"] = r.Revision, ["version"] = r.Version,
                ["createdAt"] = r.CreatedAt, ["createdBy"] = r.CreatedBy, ["updatedAt"] = r.UpdatedAt, ["updatedBy"] = r.UpdatedBy,
            })]),
            ["versions"] = new JsonArray([.. versions.Select(v => (JsonNode)new JsonObject
            {
                ["name"] = v.Name, ["version"] = v.Version, ["definition"] = v.Definition.DeepClone(), ["savedAt"] = v.SavedAt, ["savedBy"] = v.SavedBy, ["note"] = v.Note,
            })]),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        var temp = $"{File}.{Environment.ProcessId}.tmp";
        System.IO.File.WriteAllText(temp, body.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        System.IO.File.Move(temp, File, overwrite: true);
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Qodalis.Server.Services;

/// <summary>
/// Keeps saved queries in memory (lost on a restart). The JSON file store extends it: every change calls
/// <see cref="PersistAsync"/>, and a change whose persist fails is undone.
/// </summary>
public class MemoryDataExplorerSavedQueryStore : IDataExplorerSavedQueryStore
{
    /// <summary>The queries by id; guarded by <see cref="Gate"/>.</summary>
    protected readonly Dictionary<string, DataExplorerSavedQuery> Items = new(StringComparer.Ordinal);

    /// <summary>Guards <see cref="Items"/> and the persisting of a change.</summary>
    protected readonly SemaphoreSlim Gate = new(1, 1);

    private readonly TimeProvider _time;

    /// <summary>Initializes a new store.</summary>
    /// <param name="time">The clock (the system clock by default).</param>
    public MemoryDataExplorerSavedQueryStore(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public virtual string Kind => "memory";

    /// <inheritdoc />
    public virtual Task Ready => Task.CompletedTask;

    /// <summary>Writes the current state somewhere (nothing in memory). Called under <see cref="Gate"/>.</summary>
    protected virtual Task PersistAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public async Task<DataExplorerSavedQueryPage> ListAsync(DataExplorerSavedQueryFilter filter, CancellationToken cancellationToken = default)
    {
        await Ready;
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var all = Items.Values.Where(filter.Matches).ToList();
            all.Sort(DataExplorerSavedQueryRules.Compare);
            var skip = (filter.Page - 1) * filter.Size;
            return new DataExplorerSavedQueryPage(all.Skip(skip).Take(filter.Size).Select(q => q.Copy()).ToList(), all.Count);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<DataExplorerSavedQuery?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        await Ready;
        await Gate.WaitAsync(cancellationToken);
        try
        {
            return Items.TryGetValue(id, out var found) ? found.Copy() : null;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<DataExplorerSavedQuery> CreateAsync(DataExplorerSavedQueryInput input, DataExplorerSavedQueryOwner owner, CancellationToken cancellationToken = default)
    {
        await Ready;
        var now = DataExplorerSavedQueryRules.Iso(_time.GetUtcNow());
        var record = new DataExplorerSavedQuery
        {
            Id = Guid.NewGuid().ToString(),
            Name = input.Name,
            Description = input.Description,
            Source = input.Source,
            Language = input.Language,
            Query = input.Query,
            Parameters = input.Parameters?.DeepClone().AsObject(),
            Shared = input.Shared,
            OwnerId = owner.Id,
            OwnerName = owner.Name,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1,
        };
        await Gate.WaitAsync(cancellationToken);
        try
        {
            Items[record.Id] = record;
            try
            {
                await PersistAsync(cancellationToken);
            }
            catch
            {
                Items.Remove(record.Id);
                throw;
            }
            return record.Copy();
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<DataExplorerSavedQueryUpdate> UpdateAsync(string id, DataExplorerSavedQueryInput input, int expectedVersion, CancellationToken cancellationToken = default)
    {
        await Ready;
        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (!Items.TryGetValue(id, out var current)) return DataExplorerSavedQueryUpdate.NotFound();
            if (current.Version != expectedVersion) return DataExplorerSavedQueryUpdate.Conflict(current.Copy());
            var next = new DataExplorerSavedQuery
            {
                Id = current.Id,
                Name = input.Name,
                Description = input.Description,
                Source = input.Source,
                Language = input.Language,
                Query = input.Query,
                Parameters = input.Parameters?.DeepClone().AsObject(),
                Shared = input.Shared,
                OwnerId = current.OwnerId,
                OwnerName = current.OwnerName,
                CreatedAt = current.CreatedAt,
                UpdatedAt = DataExplorerSavedQueryRules.Iso(_time.GetUtcNow()),
                Version = current.Version + 1,
            };
            Items[id] = next;
            try
            {
                await PersistAsync(cancellationToken);
            }
            catch
            {
                Items[id] = current;
                throw;
            }
            return DataExplorerSavedQueryUpdate.Updated(next.Copy());
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        await Ready;
        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (!Items.Remove(id, out var current)) return false;
            try
            {
                await PersistAsync(cancellationToken);
            }
            catch
            {
                Items[id] = current;
                throw;
            }
            return true;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<int> CountByOwnerAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        await Ready;
        await Gate.WaitAsync(cancellationToken);
        try
        {
            return Items.Values.Count(q => q.OwnerId == ownerId);
        }
        finally
        {
            Gate.Release();
        }
    }
}

/// <summary>
/// Keeps saved queries in memory and in one JSON file, rewritten as a whole through a temp file and a rename after each
/// change (writes are serialised). A missing file is an empty store; a corrupt one is renamed to
/// <c>saved-queries.corrupt-&lt;timestamp&gt;.json</c> and the store starts empty. One server process owns the file.
/// </summary>
public sealed class JsonDataExplorerSavedQueryStore : MemoryDataExplorerSavedQueryStore
{
    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _file;

    /// <summary>Opens the store: reads the file now.</summary>
    /// <param name="file">The file (one server owns it).</param>
    /// <param name="logger">Told once when the file was corrupt and has been moved aside.</param>
    /// <param name="time">The clock (the system clock by default).</param>
    public JsonDataExplorerSavedQueryStore(string file, ILogger? logger = null, TimeProvider? time = null) : base(time)
    {
        _file = file;
        Load(logger);
    }

    /// <inheritdoc />
    public override string Kind => "json";

    private void Load(ILogger? logger)
    {
        if (!File.Exists(_file)) return;
        try
        {
            var parsed = JsonNode.Parse(File.ReadAllText(_file));
            if (parsed is not JsonObject root || root["items"] is not JsonArray list) throw new InvalidDataException("no items list");
            foreach (var entry in list)
            {
                if (RecordOf(entry) is { } record) Items[record.Id] = record;
            }
        }
        catch (Exception ex)
        {
            Items.Clear();
            var moved = Path.Combine(Path.GetDirectoryName(_file) ?? string.Empty, $"saved-queries.corrupt-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.json");
            try
            {
                File.Move(_file, moved);
                logger?.LogWarning("saved queries: {File} is not readable ({Error}); moved to {Moved}, starting empty", _file, ex.Message, moved);
            }
            catch (Exception moveError)
            {
                logger?.LogWarning("saved queries: {File} is not readable and could not be moved aside ({Error}); starting empty", _file, moveError.Message);
            }
        }
    }

    /// <summary>A record from the file in the current shape, or <c>null</c> when it is not one (a damaged entry is dropped).</summary>
    private static DataExplorerSavedQuery? RecordOf(JsonNode? node)
    {
        if (node is not JsonObject v) return null;
        string? Text(string key) => v[key] is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;
        var (id, name, query, language, ownerId, createdAt, updatedAt) = (Text("id"), Text("name"), Text("query"), Text("language"), Text("ownerId"), Text("createdAt"), Text("updatedAt"));
        if (id == null || name == null || query == null || language == null || ownerId == null || createdAt == null || updatedAt == null) return null;
        if (v["version"] is not JsonValue version || !version.TryGetValue<double>(out var versionNumber)) return null;
        return new DataExplorerSavedQuery
        {
            Id = id,
            Name = name,
            Description = Text("description") ?? string.Empty,
            Source = Text("source"),
            Language = language,
            Query = query,
            Parameters = v["parameters"] is JsonObject parameters ? parameters.DeepClone().AsObject() : null,
            Shared = v["shared"] is JsonValue shared && shared.TryGetValue<bool>(out var isShared) && isShared,
            OwnerId = ownerId,
            OwnerName = Text("ownerName") ?? string.Empty,
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
            Version = (int)versionNumber,
        };
    }

    /// <inheritdoc />
    protected override async Task PersistAsync(CancellationToken cancellationToken)
    {
        var content = new JsonObject
        {
            ["format"] = 1,
            ["items"] = JsonSerializer.SerializeToNode(Items.Values.Select(q => q.Copy()).ToList(), FileJson),
        };
        var directory = Path.GetDirectoryName(_file);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temp = $"{_file}.{Environment.ProcessId}.tmp";
        await File.WriteAllTextAsync(temp, content.ToJsonString(FileJson), cancellationToken);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, _file, overwrite: true);
    }
}

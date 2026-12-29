using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Connections;
using Qodalis.Server.Secrets;
using Qodalis.Server.Services;

namespace Qodalis.Server.DataSources;

/// <summary>What the manager needs of its host.</summary>
public sealed class DataExplorerSourceManagerOptions
{
    public required Func<DataExplorerRegistry> Registry { get; init; }
    public required IDataExplorerSourceStore Store { get; init; }
    public required IQdConnections Connections { get; init; }

    /// <summary>The source types the provider plugins registered.</summary>
    public required Func<IReadOnlyList<DataExplorerSourceType>> Types { get; init; }

    /// <summary>The rules of the data explorer plugin for every source.</summary>
    public Func<IReadOnlyList<DataExplorerSourcePolicy>> Policies { get; init; } = () => [];

    /// <summary>Stops the running requests of a source (it was changed or removed).</summary>
    public Action<string> CancelRunning { get; init; } = _ => { };

    public required ILogger Logger { get; init; }

    /// <summary>How often a shared store is read again (copies of a server see each other's sources).</summary>
    public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// The manager of the data explorer's stored sources (design 3.2 and 3.3): it keeps the records in a store, opens each one on the connection it names through the source type of
/// its provider plugin, and keeps the live registry in step: a source created, changed or deleted, or a connection that changed, applies at once. A source that cannot be opened
/// stays in the list with state <c>error</c> and a message that holds no credential.
/// </summary>
public sealed partial class DataExplorerSourceManager(DataExplorerSourceManagerOptions options)
{
    private sealed class Slot
    {
        public required DataExplorerSourceRecord Record { get; set; }
        public string State { get; set; } = "error";
        public string? Message { get; set; } = "not opened yet";
        public IDataExplorerProvider? Provider { get; set; }
    }

    private const int MaxListItems = 200;
    private const int MaxListItemLength = 200;

    [GeneratedRegex(DataExplorerSourceConstants.NamePattern)]
    private static partial Regex NameRule();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.-]*://\S*", RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly string _since = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
    private Task? _loading;
    private bool _started;
    private IDisposable? _listening;
    private Timer? _timer;
    private IDisposable? _usage;

    /// <summary>Starts offering the sources' usage to the connections (a connection a source reads cannot be deleted without force).</summary>
    public DataExplorerSourceManager Attach()
    {
        _usage ??= options.Connections.AddUsageProvider(UsageOf);
        return this;
    }

    private static string Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";

    // Start

    private Task Load() => _loading ??= LoadAsync();

    private async Task LoadAsync()
    {
        var records = await options.Store.ListAsync();
        lock (_gate)
            foreach (var record in records)
                if (!_slots.ContainsKey(record.Name)) _slots[record.Name] = new Slot { Record = record };
    }

    /// <summary>
    /// Opens every stored source (once the source types are registered); called again after plugins were loaded later, it retries the sources that were in error.
    /// Never throws: a source that cannot be opened is listed with its reason.
    /// </summary>
    public async Task StartAsync()
    {
        await Load();
        if (!_started)
        {
            _started = true;
            _listening = options.Connections.OnChange((name, _) => ConnectionChanged(name));
            // Copies of a server sharing the store see each other's sources within 30 seconds
            if (options.Store.Shared)
                _timer = new Timer(_ => _ = RefreshQuietly(), null, options.RefreshInterval, options.RefreshInterval);
        }
        foreach (var slot in Slots())
            if (slot.State == "error" || slot.Provider == null) Open(slot);
    }

    private async Task RefreshQuietly()
    {
        try { await RefreshAsync(); }
        catch (Exception e) { options.Logger.LogWarning("data sources: the store could not be read: {Error}", QdLogSafe.Message(e)); }
    }

    private List<Slot> Slots()
    {
        lock (_gate) return [.. _slots.Values];
    }

    /// <summary>Stops listening to the connections and lets the providers close what they hold; the records stay.</summary>
    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        _listening?.Dispose();
        _listening = null;
        _usage?.Dispose();
        _usage = null;
        _started = false;
        foreach (var slot in Slots())
        {
            var provider = slot.Provider;
            slot.Provider = null;
            if (provider != null) Dispose(slot.Record.Name, provider);
        }
    }

    /// <summary>True when there is a stored source.</summary>
    public bool HasStored
    {
        get { lock (_gate) return _slots.Count > 0; }
    }

    /// <summary>Re-reads the store (another copy changed a record).</summary>
    public async Task RefreshAsync()
    {
        var records = await options.Store.ListAsync();
        var names = records.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var record in records)
        {
            Slot? slot;
            Slot? added = null;
            lock (_gate)
            {
                if (!_slots.TryGetValue(record.Name, out slot)) _slots[record.Name] = added = new Slot { Record = record };
            }
            if (added != null)
            {
                if (_started) Open(added);
            }
            else if (slot!.Record.Version != record.Version)
            {
                slot.Record = record;
                if (_started) Open(slot);
            }
        }
        foreach (var slot in Slots())
        {
            if (names.Contains(slot.Record.Name)) continue;
            Close(slot);
            lock (_gate) _slots.Remove(slot.Record.Name);
        }
    }

    // Opening

    private List<DataExplorerSourceType> TypesFor(string connectionType) =>
        [.. options.Types().Where(t => t.ConnectionTypes.Contains(connectionType))];

    /// <summary>Makes <paramref name="message"/> safe to show: no secret of the connection, no URL with a credential.</summary>
    private string Scrub(string? message, QdResolvedConnection? resolved)
    {
        var secrets = new List<string>();
        if (resolved != null)
        {
            if (!string.IsNullOrEmpty(resolved.ConnectionString)) secrets.Add(resolved.ConnectionString);
            var fields = options.Connections.Types().FirstOrDefault(t => t.Id == resolved.Type)?.Fields ?? [];
            foreach (var field in fields)
                if (field.Type == Qodalis.Server.Abstractions.Config.QdConfigEntryTypes.Secret && resolved.Text(field.Key) is { Length: > 0 } value) secrets.Add(value);
        }
        return Address().Replace(QdConnectionTesting.ScrubMessage(message, secrets), "[address]");
    }

    private DataExplorerProviderOptions ProviderOptions(DataExplorerSourceRecord record, DataExplorerSourceType type)
    {
        var o = new DataExplorerProviderOptions
        {
            Name = record.Name,
            Description = string.IsNullOrEmpty(record.Description) ? type.Title : record.Description,
            Language = type.Language,
            Dialect = type.Dialect,
            DefaultOutputFormat = type.DefaultOutputFormat,
            Kind = type.Kind,
            Terms = type.Terms,
            Templates = type.Templates is { } t ? [.. t] : [],
            Timeout = record.TimeoutMs,
            MaxRows = record.MaxRows,
            ReadOnly = record.ReadOnly,
            MaskColumns = [.. record.MaskColumns ?? []],
            DropColumns = [.. record.DropColumns ?? []],
            AllowedObjects = [.. record.AllowedObjects ?? []],
            RequiredPermissions = [.. record.RequiredPermissions ?? []],
            ExportPermissions = [.. record.ExportPermissions ?? []],
        };
        if (record.Masking is { } masking) o.Masking = Enum.Parse<DataExplorerMaskingMode>(masking, true);
        if (record.Audit is { } audit) o.Audit = audit;
        // The rules the data explorer plugin sets for every source apply to the ones made here too
        foreach (var policy in options.Policies()) policy.Apply(o);
        return o;
    }

    private sealed record Found(string Message, QdResolvedConnection? Resolved = null, DataExplorerSourceType? Type = null);

    /// <summary>What stops a source from opening (an empty message: nothing).</summary>
    private Found Problem(DataExplorerSourceRecord record)
    {
        var connections = options.Connections;
        var known = connections.Get(record.Connection);
        if (known == null) return new Found($"the connection {record.Connection} does not exist");
        var type = options.Types().FirstOrDefault(t => t.Type == record.Type);
        if (type == null) return new Found($"the source type {record.Type} is not installed (install its provider plugin)");
        if (!type.ConnectionTypes.Contains(known.Type)) return new Found($"the source type {record.Type} cannot open {known.Type} connections");
        var resolved = connections.Resolve(record.Connection);
        if (resolved == null) return new Found($"the connection {record.Connection} cannot be opened");
        foreach (var (key, info) in known.Secrets)
            if (info.IsSet && string.IsNullOrEmpty(resolved.Text(key)))
                return new Found($"a secret of the connection {record.Connection} cannot be read with this server's keys", resolved);
        return new Found("", resolved, type);
    }

    /// <summary>(Re)opens a slot: builds its provider and puts it in the registry, or records why not.</summary>
    private void Open(Slot slot)
    {
        var record = slot.Record;
        var old = slot.Provider;
        var registry = options.Registry();
        Found? found = null;
        try
        {
            found = Problem(record);
            if (found.Message.Length > 0 || found.Type == null || found.Resolved == null) throw new InvalidOperationException(found.Message);
            var provider = found.Type.Create(found.Resolved, record);
            registry.Replace(provider, ProviderOptions(record, found.Type), new DataExplorerRegistryMeta(DataExplorerSourceConstants.Stored, record.Type, record.Connection));
            slot.Provider = provider;
            slot.State = "ready";
            slot.Message = null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A source that cannot be opened is not offered for queries
            if (old != null && registry.Get(record.Name) is { } current && ReferenceEquals(current.Provider, old)) registry.Remove(record.Name);
            slot.Provider = null;
            slot.State = "error";
            slot.Message = Scrub(string.IsNullOrEmpty(e.Message) ? "the source could not be opened" : e.Message, found?.Resolved);
            options.Logger.LogWarning("data source {Source} is not ready: {Message}", record.Name, slot.Message);
        }
        if (old != null && !ReferenceEquals(old, slot.Provider)) Dispose(record.Name, old);
    }

    private void Dispose(string name, IDataExplorerProvider provider)
    {
        options.CancelRunning(name);
        _ = CloseProvider(provider);
    }

    private static async Task CloseProvider(object provider)
    {
        try
        {
            if (provider is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
            else if (provider is IDisposable disposable) disposable.Dispose();
        }
        catch { /* closing is best effort */ }
    }

    private void Close(Slot slot)
    {
        if (slot.Provider != null)
        {
            options.Registry().Remove(slot.Record.Name);
            Dispose(slot.Record.Name, slot.Provider);
        }
        slot.Provider = null;
    }

    private void ConnectionChanged(string name)
    {
        foreach (var slot in Slots())
        {
            if (slot.Record.Connection != name) continue;
            options.CancelRunning(slot.Record.Name);
            Open(slot);
        }
    }

    private IReadOnlyList<QdConnectionUse> UsageOf(string connection) =>
        [.. Slots().Where(s => s.Record.Connection == connection).Select(s => new QdConnectionUse("source", Source: s.Record.Name))];

    // Reads

    private static DataExplorerSourceState StateOf(Slot slot)
    {
        var r = slot.Record;
        return new DataExplorerSourceState
        {
            Name = r.Name, Description = r.Description, Type = r.Type, Connection = r.Connection, ReadOnly = r.ReadOnly, TimeoutMs = r.TimeoutMs, MaxRows = r.MaxRows,
            Masking = r.Masking, MaskColumns = r.MaskColumns?.ToList(), DropColumns = r.DropColumns?.ToList(), AllowedObjects = r.AllowedObjects?.ToList(),
            RequiredPermissions = r.RequiredPermissions?.ToList(), ExportPermissions = r.ExportPermissions?.ToList(), Audit = r.Audit,
            Origin = r.Origin, Version = r.Version, CreatedAt = r.CreatedAt, UpdatedAt = r.UpdatedAt, State = slot.State, Message = slot.Message,
        };
    }

    /// <summary>The sources of the registry that are not stored (declared in code or by a plugin), as the list shows them.</summary>
    private List<DataExplorerSourceState> Foreign() =>
        [.. options.Registry().Entries().Where(e => e.Origin != DataExplorerSourceConstants.Stored).Select(e =>
        {
            var o = e.Options;
            var ruled = o.MaskColumns.Count > 0 || o.DropColumns.Count > 0;
            return new DataExplorerSourceState
            {
                Name = o.Name,
                Description = string.IsNullOrEmpty(o.Description) ? null : o.Description,
                Type = e.Type ?? (o.Dialect?.ToString().ToLowerInvariant() ?? o.Language.ToString().ToLowerInvariant()),
                Connection = "",
                ReadOnly = o.ReadOnly,
                TimeoutMs = o.Timeout > 0 ? o.Timeout : DataExplorerSourceConstants.DefaultTimeoutMs,
                MaxRows = o.HasMaxRows ? o.MaxRows : DataExplorerSourceConstants.DefaultMaxRows,
                Masking = ruled ? o.Masking.ToString().ToLowerInvariant() : null,
                MaskColumns = o.MaskColumns.Count > 0 ? [.. o.MaskColumns] : null,
                DropColumns = o.DropColumns.Count > 0 ? [.. o.DropColumns] : null,
                AllowedObjects = o.AllowedObjects.Count > 0 ? [.. o.AllowedObjects] : null,
                RequiredPermissions = o.RequiredPermissions.Count > 0 ? [.. o.RequiredPermissions] : null,
                ExportPermissions = o.ExportPermissions.Count > 0 ? [.. o.ExportPermissions] : null,
                Audit = o.Audit ? null : false,
                Origin = e.Origin ?? DataExplorerSourceConstants.Code,
                Version = 1,
                CreatedAt = _since,
                UpdatedAt = _since,
                State = "ready",
            };
        })];

    private List<DataExplorerSourceState> All() =>
        [.. Slots().Select(StateOf).Concat(Foreign()).OrderBy(s => s.Name.ToLowerInvariant(), StringComparer.Ordinal)];

    /// <summary>The sources, stored ones and those declared elsewhere, sorted by name; with <paramref name="size"/> only that page (<c>Total</c> counts every match).</summary>
    public (IReadOnlyList<DataExplorerSourceState> Items, int Total) List(int? page = null, int? size = null, string? q = null)
    {
        var filter = (q ?? "").Trim().ToLowerInvariant();
        var matching = All().Where(s => filter.Length == 0 || new[] { s.Name, s.Description, s.Type, s.Connection }.Any(v => v != null && v.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToList();
        var take = size is > 0 ? size.Value : Math.Max(matching.Count, 1);
        var skip = ((page is > 0 ? page.Value : 1) - 1) * take;
        return ([.. matching.Skip(skip).Take(take)], matching.Count);
    }

    /// <summary>The installed source types as <c>GET /source-types</c> shows them.</summary>
    public IReadOnlyList<DataExplorerSourceType> Types() => options.Types();

    public DataExplorerSourceState? Get(string name)
    {
        Slot? slot;
        lock (_gate) _slots.TryGetValue(name, out slot);
        return slot != null ? StateOf(slot) : Foreign().FirstOrDefault(s => s.Name == name);
    }

    // Writes

    private async Task<T> Serial<T>(Func<Task<T>> run)
    {
        await _writes.WaitAsync();
        try { return await run(); }
        finally { _writes.Release(); }
    }

    private const string NameHelp = "a name is letters, digits, _, . and -, at most 64, starting with a letter or digit";

    private static DataExplorerSourceException Invalid(Dictionary<string, string> fields) =>
        new("invalid", "the source is not valid", fields);

    private static bool IsInteger(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<long>(out value)) return true;
        if (v.TryGetValue<double>(out var d) && d == Math.Floor(d) && Math.Abs(d) < 9e15) { value = (long)d; return true; }
        return false;
    }

    /// <summary>The record the input describes (validated), over <paramref name="existing"/> for a change; throws <c>invalid</c> with a message per field.</summary>
    private DataExplorerSourceRecord Build(JsonObject input, string name, DataExplorerSourceRecord? existing = null)
    {
        var fields = new Dictionary<string, string>();
        var connection = input.ContainsKey("connection") ? Text(input["connection"]) : existing?.Connection ?? "";
        string? connectionType = null;
        if (connection.Length == 0) fields["connection"] = "a source names the connection it reads";
        else if (connection is "default" or "none") fields["connection"] = $"a source names its connection: {connection} is not a connection";
        else if (options.Connections.Get(connection) is { } known) connectionType = known.Type;
        else fields["connection"] = $"the connection {connection} does not exist";
        var type = input.ContainsKey("type") ? Text(input["type"]) : existing?.Type ?? "";
        if (connectionType != null)
        {
            var fitting = TypesFor(connectionType);
            if (type.Length > 0)
            {
                var named = options.Types().FirstOrDefault(t => t.Type == type);
                if (named == null) fields["type"] = $"the source type {type} is not installed";
                else if (!named.ConnectionTypes.Contains(connectionType)) fields["type"] = $"the source type {type} cannot open {connectionType} connections";
            }
            else if (fitting.Count == 1) type = fitting[0].Type;
            else if (fitting.Count == 0) fields["type"] = $"no installed source type opens {connectionType} connections";
            else fields["type"] = $"several source types open {connectionType} connections ({string.Join(", ", fitting.Select(t => t.Type))}): choose one";
        }
        int Number(string key, int min, int max, int fallback)
        {
            var node = input.ContainsKey(key) ? input[key] : null;
            if (!input.ContainsKey(key)) return key == "timeoutMs" ? existing?.TimeoutMs ?? fallback : existing?.MaxRows ?? fallback;
            if (!IsInteger(node, out var value) || value < min || value > max)
            {
                fields[key] = $"{key} is a whole number from {min} to {max}";
                return fallback;
            }
            return (int)value;
        }
        var timeoutMs = Number("timeoutMs", 1, 3_600_000, DataExplorerSourceConstants.DefaultTimeoutMs);
        var maxRows = Number("maxRows", 1, 1_000_000, DataExplorerSourceConstants.DefaultMaxRows);
        var readOnly = existing?.ReadOnly ?? DataExplorerSourceConstants.DefaultReadOnly;
        if (input.ContainsKey("readOnly"))
        {
            if (input["readOnly"] is JsonValue ro && ro.TryGetValue<bool>(out var flag)) readOnly = flag;
            else fields["readOnly"] = "readOnly is true or false";
        }
        var masking = existing?.Masking;
        if (input.ContainsKey("masking"))
        {
            if (input["masking"] == null) masking = null;
            else if (input["masking"] is JsonValue m && m.TryGetValue<string>(out var mode) && DataExplorerSourceConstants.MaskingModes.Contains(mode)) masking = mode;
            else fields["masking"] = $"masking is one of {string.Join(", ", DataExplorerSourceConstants.MaskingModes)}";
        }
        List<string>? List(string key, List<string>? kept)
        {
            if (!input.ContainsKey(key)) return kept;
            if (input[key] == null) return null;
            if (input[key] is not JsonArray array || array.Count > MaxListItems
                || array.Any(v => v is not JsonValue jv || !jv.TryGetValue<string>(out var s) || s.Trim().Length == 0 || s.Length > MaxListItemLength))
            {
                fields[key] = $"{key} is a list of at most {MaxListItems} texts";
                return kept;
            }
            return [.. array.Select(v => v!.GetValue<string>().Trim())];
        }
        var maskColumns = List("maskColumns", existing?.MaskColumns);
        var dropColumns = List("dropColumns", existing?.DropColumns);
        var allowedObjects = List("allowedObjects", existing?.AllowedObjects);
        var requiredPermissions = List("requiredPermissions", existing?.RequiredPermissions);
        var exportPermissions = List("exportPermissions", existing?.ExportPermissions);
        var audit = existing?.Audit;
        if (input.ContainsKey("audit"))
        {
            if (input["audit"] == null) audit = null;
            else if (input["audit"] is JsonValue au && au.TryGetValue<bool>(out var auditFlag)) audit = auditFlag;
            else fields["audit"] = "audit is true or false";
        }
        var description = input.ContainsKey("description") ? (input["description"] == null ? "" : Text(input["description"])) : existing?.Description ?? "";
        if (description.Length > 500) fields["description"] = "the description is at most 500 characters";
        if (fields.Count > 0) throw Invalid(fields);
        var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        List<string>? NonEmpty(List<string>? list) => list is { Count: > 0 } ? list : null;
        return new DataExplorerSourceRecord
        {
            Name = name,
            Description = description.Length > 0 ? description : null,
            Type = type,
            Connection = connection,
            ReadOnly = readOnly,
            TimeoutMs = timeoutMs,
            MaxRows = maxRows,
            Masking = masking,
            MaskColumns = NonEmpty(maskColumns),
            DropColumns = NonEmpty(dropColumns),
            AllowedObjects = NonEmpty(allowedObjects),
            RequiredPermissions = NonEmpty(requiredPermissions),
            ExportPermissions = NonEmpty(exportPermissions),
            Audit = audit,
            Origin = DataExplorerSourceConstants.Stored,
            Version = (existing?.Version ?? 0) + 1,
            CreatedAt = existing?.CreatedAt ?? now,
            UpdatedAt = now,
        };
    }

    private bool Taken(string name)
    {
        lock (_gate) if (_slots.ContainsKey(name)) return true;
        return options.Registry().Get(name) != null;
    }

    public Task<DataExplorerSourceState> CreateAsync(JsonObject input) => Serial(async () =>
    {
        await Load();
        var name = Text(input["name"]);
        if (!NameRule().IsMatch(name))
        {
            // checked with the other fields, so the person sees every problem at once
            var fields = new Dictionary<string, string> { ["name"] = NameHelp };
            try { Build(input, "x"); }
            catch (DataExplorerSourceException e) when (e.Fields != null) { foreach (var (k, v) in e.Fields) fields[k] = v; }
            throw Invalid(fields);
        }
        var record = Build(input, name);
        if (Taken(name)) throw new DataExplorerSourceException("exists", $"a data source named {name} exists already");
        await options.Store.PutAsync(record, 0);
        var slot = new Slot { Record = record };
        lock (_gate) _slots[name] = slot;
        Open(slot);
        return StateOf(slot);
    });

    public Task<DataExplorerSourceState> UpdateAsync(string name, JsonObject input, long expectedVersion) => Serial(async () =>
    {
        await Load();
        Slot? slot;
        lock (_gate) _slots.TryGetValue(name, out slot);
        if (slot == null)
        {
            if (options.Registry().Get(name) != null) throw new DataExplorerSourceException("read_only_origin", $"{name} is declared in code or by a plugin and cannot be changed here");
            throw new DataExplorerSourceException("not_found", $"no data source named {name}");
        }
        if (slot.Record.Version != expectedVersion) throw new DataExplorerSourceException("version_conflict", $"the source {name} was changed meanwhile");
        var record = Build(input, name, slot.Record);
        await options.Store.PutAsync(record, expectedVersion);
        slot.Record = record;
        options.CancelRunning(name);
        Open(slot);
        return StateOf(slot);
    });

    public Task<bool> DeleteAsync(string name) => Serial(async () =>
    {
        await Load();
        Slot? slot;
        lock (_gate) _slots.TryGetValue(name, out slot);
        if (slot == null)
        {
            if (options.Registry().Get(name) != null) throw new DataExplorerSourceException("read_only_origin", $"{name} is declared in code or by a plugin and cannot be deleted here");
            return false;
        }
        await options.Store.DeleteAsync(name);
        lock (_gate) _slots.Remove(name);
        Close(slot);
        return true;
    });

    /// <summary>
    /// Stores a source the upgrade step made from a provider plugin's old settings (the source keeps its name, so saved queries and permissions that name it keep working). The type is
    /// the one installed for the connection, else the connection's own type. A name that exists already is left as is.
    /// </summary>
    public Task CreateStoredAsync(DataExplorerLegacySource legacy) => Serial(async () =>
    {
        await Load();
        lock (_gate) if (_slots.ContainsKey(legacy.Name)) return true;
        var known = string.IsNullOrEmpty(legacy.Connection) ? null : options.Connections.Get(legacy.Connection);
        var type = (known != null ? TypesFor(known.Type).FirstOrDefault()?.Type : null) ?? known?.Type ?? "";
        var s = legacy.Settings;
        var input = new JsonObject { ["name"] = legacy.Name };
        if (!string.IsNullOrEmpty(legacy.Description)) input["description"] = legacy.Description;
        if (!string.IsNullOrEmpty(legacy.Connection)) input["connection"] = legacy.Connection;
        if (type.Length > 0) input["type"] = type;
        if (s["readOnly"] is JsonValue ro && ro.TryGetValue<bool>(out _)) input["readOnly"] = s["readOnly"]!.DeepClone();
        if (s["timeoutMs"] is JsonValue t && IsInteger(t, out _)) input["timeoutMs"] = s["timeoutMs"]!.DeepClone();
        if (s["maxRows"] is JsonValue m && IsInteger(m, out _)) input["maxRows"] = s["maxRows"]!.DeepClone();
        var built = Build(input, legacy.Name);
        await options.Store.PutAsync(built, 0);
        var slot = new Slot { Record = built };
        lock (_gate) _slots[legacy.Name] = slot;
        if (_started) Open(slot);
        return true;
    });

    /// <summary>Undoes <see cref="CreateStoredAsync"/> when a later write of the upgrade fails.</summary>
    public async Task<bool> DeleteStoredAsync(string name)
    {
        lock (_gate) if (!_slots.ContainsKey(name)) return false;
        return await DeleteAsync(name);
    }

    /// <summary>Opens a provider on the connection and runs the type's cheapest check, before anything is saved. Never throws.</summary>
    public async Task<QdConnectionTestResult> TestAsync(string? connection, string? type)
    {
        var clock = Stopwatch.StartNew();
        QdConnectionTestResult Done(bool ok, string? message = null, string? version = null) => new(ok, null, message, version, clock.ElapsedMilliseconds);
        QdResolvedConnection? resolved = null;
        IDataExplorerProvider? provider = null;
        try
        {
            var name = (connection ?? "").Trim();
            var known = name.Length > 0 ? options.Connections.Get(name) : null;
            if (known == null) return Done(false, $"the connection {(name.Length > 0 ? name : "(none)")} does not exist");
            var fitting = TypesFor(known.Type);
            var chosen = !string.IsNullOrEmpty(type) ? options.Types().FirstOrDefault(t => t.Type == type) : fitting.Count == 1 ? fitting[0] : null;
            if (chosen == null)
                return Done(false, !string.IsNullOrEmpty(type) ? $"the source type {type} is not installed"
                    : fitting.Count > 0 ? $"several source types open {known.Type} connections: send the type" : $"no installed source type opens {known.Type} connections");
            if (!chosen.ConnectionTypes.Contains(known.Type)) return Done(false, $"the source type {chosen.Type} cannot open {known.Type} connections");
            resolved = options.Connections.Resolve(name);
            if (resolved == null) return Done(false, $"the connection {name} cannot be opened");
            var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var probe = new DataExplorerSourceRecord { Name = "test", Type = chosen.Type, Connection = name, CreatedAt = now, UpdatedAt = now, Version = 1 };
            provider = chosen.Create(resolved, probe);
            string? version = null;
            if (chosen.Check != null) version = await chosen.Check(provider);
            else await provider.GetSchemaAsync(ProviderOptions(probe, chosen), CancellationToken.None);
            return Done(true, null, string.IsNullOrEmpty(version) ? null : Scrub(version, resolved));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Done(false, Scrub(string.IsNullOrEmpty(e.Message) ? "the source could not be opened" : e.Message, resolved));
        }
        finally
        {
            if (provider != null) await CloseProvider(provider);
        }
    }
}

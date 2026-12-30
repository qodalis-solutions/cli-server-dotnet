using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Connections;

/// <summary>What <see cref="QdConnections"/> is built from.</summary>
public sealed class QdConnectionsOptions
{
    public required IQdConnectionStore Store { get; init; }

    /// <summary>The vault: secret fields are its managed secrets <c>connection:&lt;name&gt;:&lt;key&gt;</c> (the unscoped service).</summary>
    public required QdSecrets Secrets { get; init; }

    public required ILogger Logger { get; init; }

    /// <summary>The data folder (a relative sqlite file resolves under <c>&lt;dataDir&gt;/connections/</c>).</summary>
    public string? DataDir { get; init; }

    /// <summary>Tells the other copies (the <c>connections:changed</c> event); called after every write of this service.</summary>
    public Action<string, string>? Publish { get; init; }

    /// <summary>How often a shared store is read again for the writes of other copies.</summary>
    public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The time limit of a test.</summary>
    public TimeSpan TestTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// The connections service: stored records plus the ones code and plugins declare, held in memory so consumers resolve them synchronously. Secret fields live in the
/// vault; a record holds only references. A shared store is read again every <see cref="QdConnectionsOptions.RefreshInterval"/> for the writes of other copies.
/// </summary>
public sealed class QdConnections : IQdConnections, IDisposable
{
    /// <summary>A connection declared in code or by a plugin: in memory only.</summary>
    private sealed class External
    {
        public required string Name { get; init; }
        public required string Type { get; init; }
        public required string Kind { get; init; }
        public required string Origin { get; init; }
        public bool Opaque { get; init; }

        /// <summary>A live connection string of an opaque connection, read each time it is asked for: never stored, never shown.</summary>
        public Func<string?>? ConnectionString { get; init; }

        public string? Description { get; init; }
        public JsonObject Settings { get; init; } = [];

        /// <summary>Secret fields: a literal (kept in memory, never shown) or a reference to a shared secret.</summary>
        public Dictionary<string, JsonNode> Secrets { get; init; } = [];

        public required string CreatedAt { get; init; }
        public QdConnectionLastTest? LastTest { get; set; }
    }

    private abstract record SecretOp(string Key);
    private sealed record SetOp(string Key, string Value) : SecretOp(Key);
    private sealed record RefOp(string Key, string Reference) : SecretOp(Key);
    private sealed record ClearOp(string Key) : SecretOp(Key);
    private sealed record Plan(JsonObject Settings, Dictionary<string, string?> Secrets, List<SecretOp> Ops);

    private static readonly HashSet<string> ReservedNames = new(StringComparer.Ordinal) { "none", "default" };

    private readonly QdConnectionsOptions _options;
    private readonly object _gate = new();
    private Dictionary<string, QdStoredConnection> _stored = [];
    private Dictionary<string, string> _defaults = [];
    private List<string> _upgraded = [];

    /// <summary>
    /// The format of the upgrade record. Its meaning changed once (2: an upgraded plugin holds an explicit value in every connection setting, never an empty one): a record without this entry
    /// is read as empty, so an install that ran the first format upgrades again.
    /// </summary>
    private const string UpgradeFormat = "format:2";

    /// <summary>Recorded once the defaults were chosen after the upgrade of every plugin of a start (a start that stopped before it chooses them again).</summary>
    private const string UpgradeSettled = "settled";

    /// <summary><c>era:&lt;ISO time&gt;</c>: the connections era began (the one global marker, written once). From then on a plugin without an upgrade record is new.</summary>
    private const string UpgradeEra = "era:";

    /// <summary>What the connections and secrets features write into the data folder: it does not tell that the server existed before them.</summary>
    private static readonly HashSet<string> FeatureFiles = new(StringComparer.Ordinal) { "connections.json", "secrets.json", "secrets.key", "secrets-usage.json" };

    private bool _settled;
    private string? _eraSince;
    private bool _eraPersisted;
    private bool? _eraDecided;

    /// <summary>Something to record is not written yet (a server with no connections creates no file): the first connection or upgraded plugin writes it.</summary>
    private bool _recordPending;
    private readonly Dictionary<string, External> _externals = [];
    private readonly Dictionary<string, string> _codeDefaults = [];

    /// <summary>Per kind, the connection that is its default only while nothing else is (first registered wins): never fixes the default, an administrator's choice wins over it.</summary>
    private readonly Dictionary<string, string> _fallbackDefaults = [];
    private readonly Dictionary<string, QdConnectionTypeDescriptor> _types = [];
    private readonly Dictionary<string, QdConnectionTester> _testers = [];
    private readonly List<Func<string, IReadOnlyList<QdConnectionUse>>> _usageProviders = [];
    private readonly List<Action<string, string>> _listeners = [];
    private readonly SemaphoreSlim _writes = new(1, 1);
    private Timer? _timer;
    private long _lastStamp;

    public QdConnections(QdConnectionsOptions options)
    {
        _options = options;
        foreach (var type in QdConnectionTypes.Builtin) _types[type.Id] = type;
    }

    // Lifecycle

    /// <summary>Loads the store; a shared one is then read again every refresh interval.</summary>
    public async Task StartAsync()
    {
        await LoadAsync(false);
        Stop();
        if (_options.Store.Shared)
            _timer = new Timer(_ => _ = RefreshQuietlyAsync(), null, _options.RefreshInterval, _options.RefreshInterval);
    }

    /// <summary>What a log call may say about a failure: the message without the vault's values, the literals of the code connections and any password or connection string in it.</summary>
    private string Safe(Exception e)
    {
        string?[] literals;
        lock (_gate)
            literals = [.. _externals.Values.SelectMany(x => x.Secrets.Values).Select(v => v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null)];
        return QdLogSafe.MessageWith(e, _options.Secrets, literals);
    }

    private async Task RefreshQuietlyAsync()
    {
        try { await RefreshAsync(); }
        catch (Exception e) { _options.Logger.LogWarning("connections: refresh failed: {Error}", Safe(e)); }
    }

    /// <summary>Reads the store again (writes of other copies) and announces what differs.</summary>
    public Task RefreshAsync() => LoadAsync(true);

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    public void Dispose() => Stop();

    private async Task LoadAsync(bool notify)
    {
        var doc = await _options.Store.LoadAsync();
        Dictionary<string, QdStoredConnection> before;
        Dictionary<string, string> beforeDefaults;
        lock (_gate)
        {
            before = _stored;
            beforeDefaults = _defaults;
            _stored = doc.Items.ToDictionary(r => r.Name, StringComparer.Ordinal);
            _defaults = doc.Defaults;
            var formatted = doc.Upgraded.Contains(UpgradeFormat);
            _upgraded = formatted ? [.. doc.Upgraded.Where(id => id != UpgradeFormat && id != UpgradeSettled && !id.StartsWith(UpgradeEra, StringComparison.Ordinal))] : [];
            _settled = formatted && doc.Upgraded.Contains(UpgradeSettled);
            var era = formatted ? doc.Upgraded.FirstOrDefault(id => id.StartsWith(UpgradeEra, StringComparison.Ordinal)) : null;
            if (era != null)
            {
                _eraSince = era[UpgradeEra.Length..];
                _eraPersisted = true;
            }
        }
        if (!notify) return;
        foreach (var (name, record) in _stored)
        {
            if (!before.TryGetValue(name, out var old)) Emit(name, QdConnectionChanges.Created);
            else if (old.Version != record.Version || old.UpdatedAt != record.UpdatedAt) Emit(name, QdConnectionChanges.Updated);
        }
        foreach (var name in before.Keys) if (!_stored.ContainsKey(name)) Emit(name, QdConnectionChanges.Deleted);
        foreach (var (kind, name) in _defaults)
            if ((!beforeDefaults.TryGetValue(kind, out var was) || was != name) && _stored.ContainsKey(name)) Emit(name, QdConnectionChanges.Default);
    }

    private void Emit(string name, string change)
    {
        Action<string, string>[] listeners;
        lock (_gate) listeners = [.. _listeners];
        foreach (var listener in listeners)
        {
            try { listener(name, change); }
            catch (Exception e) { _options.Logger.LogWarning("connections: a change listener failed: {Error}", Safe(e)); }
        }
    }

    private void Changed(string name, string change)
    {
        Emit(name, change);
        _options.Publish?.Invoke(name, change);
    }

    public IDisposable OnChange(Action<string, string> listener)
    {
        lock (_gate) _listeners.Add(listener);
        return new Handle(() => { lock (_gate) _listeners.Remove(listener); });
    }

    private sealed class Handle(Action remove) : IDisposable
    {
        public void Dispose() => remove();
    }

    /// <summary>Writes of this service run one after the other.</summary>
    private async Task<T> WriteAsync<T>(Func<Task<T>> body)
    {
        await _writes.WaitAsync();
        try { return await body(); }
        finally { _writes.Release(); }
    }

    /// <summary>A timestamp that grows with every call, so "oldest" is well defined within one copy.</summary>
    private string Stamp()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var next = Math.Max(now, Interlocked.Read(ref _lastStamp) + 1);
        Interlocked.Exchange(ref _lastStamp, next);
        return DateTimeOffset.FromUnixTimeMilliseconds(next).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
    }

    // Types and testers

    public IReadOnlyList<QdConnectionTypeDescriptor> Types()
    {
        lock (_gate) return [.. _types.Values];
    }

    /// <summary>Adds a type (a plugin's: any kind). Throws when the id is taken.</summary>
    public void AddType(QdConnectionTypeDescriptor descriptor)
    {
        if (descriptor == null || string.IsNullOrEmpty(descriptor.Id) || !System.Text.RegularExpressions.Regex.IsMatch(descriptor.Id, "^[a-z0-9][a-z0-9_.-]{0,63}$"))
            throw new ArgumentException($"invalid connection type id: {descriptor?.Id}");
        if (string.IsNullOrEmpty(descriptor.Kind)) throw new ArgumentException($"connection type {descriptor.Id} needs a kind");
        lock (_gate)
        {
            if (_types.ContainsKey(descriptor.Id)) throw new InvalidOperationException($"connection type already registered: {descriptor.Id}");
            _types[descriptor.Id] = descriptor;
        }
    }

    /// <summary>Registers what tries a connection of the type (a driver plugin's). Throws when the type already has one.</summary>
    public void AddTester(string type, QdConnectionTester tester)
    {
        lock (_gate)
        {
            if (_testers.ContainsKey(type)) throw new InvalidOperationException($"a connection tester is already registered for {type}");
            _testers[type] = tester;
        }
    }

    /// <summary>True when a plugin registered a tester for the type (else a test only checks that the host answers).</summary>
    public bool Testable(string type)
    {
        lock (_gate) return _testers.ContainsKey(type);
    }

    private QdConnectionTypeDescriptor? Descriptor(string type)
    {
        lock (_gate) return _types.GetValueOrDefault(type);
    }

    // Reads

    private static IEnumerable<string> SecretKeys(QdConnectionTypeDescriptor? descriptor, IEnumerable<string>? fallback = null) =>
        descriptor != null ? descriptor.Fields.Where(f => f.Type == QdConfigEntryTypes.Secret).Select(f => f.Key) : fallback ?? [];

    private static IEnumerable<QdConfigSettingDefinition> PlainFields(QdConnectionTypeDescriptor d) => d.Fields.Where(f => f.Type != QdConfigEntryTypes.Secret);

    private bool Described(string secret) => _options.Secrets.DescribeSync(secret) != null;

    private QdConnectionRecord RecordOf(QdStoredConnection rec)
    {
        var d = Descriptor(rec.Type);
        var secrets = new Dictionary<string, (bool, string?)>();
        foreach (var key in SecretKeys(d, rec.Secrets.Keys))
        {
            if (!rec.Secrets.TryGetValue(key, out var reference)) secrets[key] = (false, null);
            else if (reference != null) secrets[key] = (Described(reference), reference);
            else secrets[key] = (Described(QdConnectionConstants.SecretName(rec.Name, key)), null);
        }
        return new QdConnectionRecord
        {
            Name = rec.Name,
            Type = rec.Type,
            Kind = rec.Kind,
            Description = string.IsNullOrEmpty(rec.Description) ? null : rec.Description,
            Settings = d != null ? QdConnectionTypes.WithFieldDefaults(PlainFields(d), rec.Settings) : (JsonObject)rec.Settings.DeepClone(),
            Secrets = secrets,
            IsDefault = DefaultName(rec.Kind) == rec.Name,
            Origin = QdConnectionOrigins.Stored,
            Version = rec.Version,
            CreatedAt = rec.CreatedAt,
            UpdatedAt = rec.UpdatedAt,
            LastTest = rec.LastTest,
        };
    }

    private QdConnectionRecord ExternalRecord(External e)
    {
        var d = Descriptor(e.Type);
        var secrets = new Dictionary<string, (bool, string?)>();
        foreach (var key in SecretKeys(d, e.Secrets.Keys))
        {
            if (!e.Secrets.TryGetValue(key, out var value)) secrets[key] = (false, null);
            else if (value is JsonObject o) secrets[key] = (Described(o["secretRef"]!.GetValue<string>()), o["secretRef"]!.GetValue<string>());
            else secrets[key] = (true, null);
        }
        return new QdConnectionRecord
        {
            Name = e.Name,
            Type = e.Type,
            Kind = e.Kind,
            Description = string.IsNullOrEmpty(e.Description) ? null : e.Description,
            Settings = e.Opaque || d == null ? (JsonObject)e.Settings.DeepClone() : QdConnectionTypes.WithFieldDefaults(PlainFields(d), e.Settings),
            Secrets = e.Opaque ? new Dictionary<string, (bool, string?)>() : secrets,
            IsDefault = DefaultName(e.Kind) == e.Name,
            Origin = e.Origin,
            Opaque = e.Opaque,
            Version = 1,
            CreatedAt = e.CreatedAt,
            UpdatedAt = e.CreatedAt,
            LastTest = e.LastTest,
        };
    }

    /// <summary>The name of a kind's default: the one code fixed, else the stored one, else the fallback one a plugin registered (each only if it still exists).</summary>
    private string? DefaultName(string kind, bool withFallback = true)
    {
        lock (_gate)
        {
            if (_codeDefaults.TryGetValue(kind, out var code) && Has(code)) return code;
            if (_defaults.TryGetValue(kind, out var name) && Has(name)) return name;
            return withFallback && _fallbackDefaults.TryGetValue(kind, out var fallback) && Has(fallback) ? fallback : null;
        }
    }

    /// <summary>True when the default of the kind is fixed by code (<c>default: true</c> of a code or plugin connection that exists); a fallback default does not count.</summary>
    public bool DefaultInCode(string kind)
    {
        lock (_gate) return _codeDefaults.TryGetValue(kind, out var code) && _externals.ContainsKey(code);
    }

    /// <summary>True when the default of the kind is only a fallback (a plugin's first connection, while no code or stored default exists): a consumer that wants an explicit choice may ignore it.</summary>
    public bool DefaultIsFallback(string kind) => DefaultName(kind) is { } name && DefaultName(kind, withFallback: false) != name;

    private bool Has(string name)
    {
        lock (_gate) return _stored.ContainsKey(name) || _externals.ContainsKey(name);
    }

    public QdConnectionRecord? Get(string name)
    {
        lock (_gate)
        {
            if (_stored.TryGetValue(name, out var rec)) return RecordOf(rec);
            return _externals.TryGetValue(name, out var ext) ? ExternalRecord(ext) : null;
        }
    }

    private List<QdConnectionRecord> All()
    {
        lock (_gate)
            return [.. _stored.Values.Select(RecordOf).Concat(_externals.Values.Select(ExternalRecord)).OrderBy(r => r.Name, StringComparer.Ordinal)];
    }

    public (IReadOnlyList<QdConnectionRecord> Items, int Total) List(int? page = null, int? size = null, string? q = null, string? kind = null, string? type = null)
    {
        var all = All()
            .Where(r => string.IsNullOrEmpty(kind) || r.Kind == kind)
            .Where(r => string.IsNullOrEmpty(type) || r.Type == type)
            .Where(r => string.IsNullOrEmpty(q)
                || new[] { r.Name, r.Description, r.Type }.Any(t => t != null && t.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (page == null && size == null) return (all, all.Count);
        var s = Math.Max(1, size ?? 20);
        var p = Math.Max(1, page ?? 1);
        return ([.. all.Skip((p - 1) * s).Take(s)], all.Count);
    }

    public QdConnectionRecord? DefaultOf(string kind) => DefaultName(kind) is { } name ? Get(name) : null;

    /// <summary>The kind a lookup by <paramref name="types"/> stands for (the first known type's).</summary>
    public string? KindOfTypes(IReadOnlyList<string>? types)
    {
        foreach (var t in types ?? []) if (Descriptor(t) is { } d) return d.Kind;
        return null;
    }

    public QdResolvedConnection? Resolve(string? name, string? kind = null, IReadOnlyList<string>? types = null)
    {
        if (name == "none") return null;
        var target = name;
        if (string.IsNullOrEmpty(target))
        {
            var k = kind ?? KindOfTypes(types);
            if (k == null) return null;
            target = DefaultName(k);
        }
        if (string.IsNullOrEmpty(target)) return null;
        var rec = Get(target);
        if (rec == null) return null;
        if (!string.IsNullOrEmpty(kind) && rec.Kind != kind) return null;
        if (types is { Count: > 0 } && !types.Contains(rec.Type)) return null;
        return ResolveRecord(target);
    }

    /// <summary>What a <c>connection</c> setting with this declaration and stored value stands for: <c>""</c> the default of its kind, <c>none</c> nothing.</summary>
    public QdResolvedConnection? ResolveDeclared(QdConfigConnectionDeclaration declaration, string value)
    {
        if (value == "none") return null;
        var kind = declaration.Kind ?? KindOfTypes(declaration.Types);
        return Resolve(value, kind, declaration.Types);
    }

    /// <summary>The value of a secret field of a stored or external connection: the vault's (empty when it cannot be read), a literal, or null when unset.</summary>
    private string? SecretValue(string name, string key)
    {
        lock (_gate)
        {
            if (_stored.TryGetValue(name, out var rec))
            {
                if (!rec.Secrets.TryGetValue(key, out var reference)) return null;
                return _options.Secrets.Use($"connection:{name}").Get(reference ?? QdConnectionConstants.SecretName(name, key)) ?? "";
            }
            if (!_externals.TryGetValue(name, out var ext) || !ext.Secrets.TryGetValue(key, out var value)) return null;
            return value is JsonObject o ? _options.Secrets.Use($"connection:{name}").Get(o["secretRef"]!.GetValue<string>()) ?? "" : value.GetValue<string>();
        }
    }

    /// <summary>
    /// The live connection string of an opaque connection a plugin holds (a database added in code), read from the plugin each time; null for any other connection.
    /// <see cref="Resolve"/> still gives an opaque connection no connection string: only a consumer that keeps its own tables in it asks for this. Exceptions of the provider propagate.
    /// </summary>
    public string? LiveConnectionString(string name)
    {
        Func<string?>? provider;
        lock (_gate) provider = _externals.TryGetValue(name, out var ext) && ext.Opaque ? ext.ConnectionString : null;
        return provider?.Invoke();
    }

    private QdResolvedConnection? ResolveRecord(string name)
    {
        string type, kind;
        JsonObject plain;
        IEnumerable<string> secretKeys;
        lock (_gate)
        {
            if (_externals.TryGetValue(name, out var ext) && ext.Opaque) return new QdResolvedConnection { Name = name, Type = ext.Type, Kind = ext.Kind, Opaque = true };
            if (_externals.TryGetValue(name, out ext))
            {
                (type, kind, plain, secretKeys) = (ext.Type, ext.Kind, ext.Settings, ext.Secrets.Keys.ToList());
            }
            else if (_stored.TryGetValue(name, out var rec))
            {
                (type, kind, plain, secretKeys) = (rec.Type, rec.Kind, rec.Settings, rec.Secrets.Keys.ToList());
            }
            else return null;
        }
        var d = Descriptor(type);
        var secretValues = new Dictionary<string, string>();
        foreach (var key in SecretKeys(d, secretKeys))
            if (SecretValue(name, key) is { } value) secretValues[key] = value;
        return BuildResolved(name, type, kind, plain, secretValues);
    }

    private QdResolvedConnection BuildResolved(string name, string type, string kind, JsonObject plain, Dictionary<string, string> secretValues)
    {
        var d = Descriptor(type);
        var settings = d != null ? QdConnectionTypes.WithFieldDefaults(d.Fields, plain) : (JsonObject)plain.DeepClone();
        foreach (var (key, value) in secretValues) settings[key] = value;
        var connectionString = d != null ? QdConnectionTypes.Compose(d, settings, _options.DataDir) : null;
        EnsureFolder(type, settings);
        return new QdResolvedConnection { Name = name, Type = type, Kind = kind, Settings = settings, ConnectionString = connectionString };
    }

    /// <summary>A relative sqlite file lives under <c>&lt;dataDir&gt;/connections/</c>: its folder (0700) exists before anything opens the file.</summary>
    private void EnsureFolder(string type, JsonObject settings)
    {
        if (type != "sqlite" || string.IsNullOrEmpty(_options.DataDir)) return;
        var file = settings["file"] is JsonValue v && v.TryGetValue<string>(out var f) ? f : "";
        if (file.Length == 0 || Path.IsPathRooted(file)) return;
        var folder = Path.GetDirectoryName(QdConnectionTypes.SqliteFile(settings, _options.DataDir)!)!;
        try
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
            else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception e) { _options.Logger.LogWarning("connections: could not create {Folder}: {Error}", folder, Safe(e)); }
    }

    // Usage

    public IDisposable AddUsageProvider(Func<string, IReadOnlyList<QdConnectionUse>> provider)
    {
        lock (_gate) _usageProviders.Add(provider);
        return new Handle(() => { lock (_gate) _usageProviders.Remove(provider); });
    }

    public IReadOnlyList<QdConnectionUse> UsedBy(string name)
    {
        Func<string, IReadOnlyList<QdConnectionUse>>[] providers;
        lock (_gate) providers = [.. _usageProviders];
        return [.. providers.SelectMany(p => p(name))];
    }

    /// <summary>The connections that point at a shared secret or hold the managed secret <c>connection:&lt;name&gt;:&lt;key&gt;</c>: the vault's usage of that secret.</summary>
    public IReadOnlyList<QdSecretUse> SecretUsage(string secretName)
    {
        lock (_gate)
            return [.. _stored.Values
                .Where(rec => rec.Secrets.Any(kv => (kv.Value ?? QdConnectionConstants.SecretName(rec.Name, kv.Key)) == secretName))
                .Select(rec => new QdSecretUse("connection", Connection: rec.Name))];
    }

    /// <summary>
    /// Points the connections that refer to a renamed shared secret at its new name (a folder of secrets was renamed). Does not wait for the write queue: the vault holds
    /// its own while it calls this. The result's undo puts the records back.
    /// </summary>
    public async Task<QdSecretRewriteResult> RewriteSecretRefsAsync(IReadOnlyDictionary<string, string> renames)
    {
        var changed = new List<(QdStoredConnection Before, QdStoredConnection After)>();
        async Task RollbackAsync()
        {
            for (var i = changed.Count - 1; i >= 0; i--)
            {
                var (before, after) = changed[i];
                var back = before.Clone();
                back.Version = after.Version + 1;
                try { await _options.Store.PutItemAsync(back, after.Version); } catch { /* best effort */ }
                lock (_gate) _stored[back.Name] = back;
                ResolveRecord(back.Name);
                Changed(back.Name, QdConnectionChanges.Updated);
            }
        }
        try
        {
            QdStoredConnection[] records;
            lock (_gate) records = [.. _stored.Values];
            foreach (var rec in records)
            {
                var secrets = new Dictionary<string, string?>();
                var touched = false;
                foreach (var (key, own) in rec.Secrets)
                {
                    if (own != null && renames.TryGetValue(own, out var to)) { secrets[key] = to; touched = true; }
                    else secrets[key] = own;
                }
                if (!touched) continue;
                var after = rec.Clone();
                after.Secrets = secrets;
                after.Version = rec.Version + 1;
                after.UpdatedAt = Stamp();
                await _options.Store.PutItemAsync(after, rec.Version);
                lock (_gate) _stored[rec.Name] = after;
                ResolveRecord(rec.Name);
                Changed(rec.Name, QdConnectionChanges.Updated);
                changed.Add((rec, after));
            }
        }
        catch
        {
            await RollbackAsync();
            throw;
        }
        return new QdSecretRewriteResult(changed.Count, "connections", RollbackAsync);
    }

    // Upgrade bookkeeping (the per-plugin step of a later task)

    public IReadOnlyList<string> Upgraded()
    {
        lock (_gate) return [.. _upgraded];
    }

    public Task MarkUpgradedAsync(string id) => WriteAsync(async () =>
    {
        List<string> next;
        lock (_gate)
        {
            if (_upgraded.Contains(id)) return 0;
            next = [.. _upgraded, id];
        }
        await WriteRecordAsync(next);
        lock (_gate) _upgraded = next;
        return 0;
    });

    /// <summary>True once the upgrade of every plugin of a start has finished and the defaults were chosen (<see cref="SettleUpgradeAsync"/>).</summary>
    public bool IsUpgradeSettled
    {
        get { lock (_gate) return _settled; }
    }

    /// <summary>
    /// Whether the server existed before the connections feature: its data folder holds a file or folder other than what the feature itself writes. A folder that does not exist or is empty is a
    /// fresh server. Taken before the start writes anything.
    /// </summary>
    public static bool ServerExistedBefore(string dataDir)
    {
        try { return Directory.EnumerateFileSystemEntries(dataDir).Any(path => !FeatureFiles.Contains(Path.GetFileName(path))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Whether the plugins loading in this start predate connections, decided once for the whole server. <paramref name="serverExisted"/> is the snapshot of the data folder taken before the start wrote
    /// anything. With the era marker recorded, a plugin without an upgrade record was installed after the feature (new). Without it: a fresh server begins its era now (the marker goes out with the first
    /// write; every plugin is new), a server that existed before the feature is in its first start with the feature: every plugin of it keeps what it used, and the marker is written after
    /// <see cref="SettleUpgradeAsync"/>.
    /// </summary>
    public bool DecideEra(bool serverExisted)
    {
        lock (_gate)
        {
            if (_eraDecided is { } decided) return decided;
            if (_eraSince != null) _eraDecided = false;
            else if (!serverExisted)
            {
                _eraSince = DateTime.UtcNow.ToString("o");
                _eraDecided = false;
            }
            else _eraDecided = true;
            return _eraDecided.Value;
        }
    }

    /// <summary>The time the connections era began, once recorded or decided.</summary>
    public string? Era()
    {
        lock (_gate) return _eraSince;
    }

    /// <summary>
    /// The end of the upgrade of every plugin of a start: every kind that has stored connections and no default gets the first created one as its default. The upgrade made its connections
    /// without promoting them (<see cref="QdConnectionInput.NoDefault"/>), so no plugin that was still waiting for its upgrade could resolve to one; every plugin that existed holds an
    /// explicit value by now, the default only serves plugins installed later. Recorded: it runs once. On a server that existed before the feature this is also where the era marker is written.
    /// </summary>
    public Task SettleUpgradeAsync() => WriteAsync(async () =>
    {
        List<string> promoted = [];
        Dictionary<string, string>? next = null;
        lock (_gate)
        {
            if (_settled && _eraPersisted && !_recordPending) return 0;
            if (!_settled && _stored.Count > 0)
            {
                next = new Dictionary<string, string>(_defaults);
                var first = new Dictionary<string, QdStoredConnection>();
                foreach (var rec in _stored.Values.OrderBy(r => r.CreatedAt, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal))
                    first.TryAdd(rec.Kind, rec);
                foreach (var (kind, rec) in first)
                {
                    if (DefaultName(kind, withFallback: false) != null || _codeDefaults.ContainsKey(kind)) continue;
                    next[kind] = rec.Name;
                    promoted.Add(rec.Name);
                }
            }
        }
        if (promoted.Count > 0) await _options.Store.PutDefaultsAsync(next!);
        bool mustWrite;
        List<string> ids;
        lock (_gate)
        {
            if (promoted.Count > 0) _defaults = next!;
            _settled = true;
            if (_eraDecided == true && _eraSince == null) _eraSince = DateTime.UtcNow.ToString("o");
            ids = [.. _upgraded];
            // A server with nothing to record writes no file (a data folder that does not exist stays missing), unless the server existed before the feature
            mustWrite = _eraDecided == true || _stored.Count > 0 || (_eraSince != null && !_eraPersisted && !string.IsNullOrEmpty(_options.DataDir) && Directory.Exists(_options.DataDir));
        }
        if (mustWrite) await WriteRecordAsync(ids);
        else _recordPending = true;
        foreach (var name in promoted) Changed(name, QdConnectionChanges.Default);
        return 0;
    });

    /// <summary>What the store keeps of the upgrade: the format, the era marker, whether the defaults were chosen, the upgraded plugins.</summary>
    private IReadOnlyList<string> UpgradeRecord(IEnumerable<string> ids)
    {
        bool settled;
        string? era;
        lock (_gate) (settled, era) = (_settled, _eraSince);
        return [UpgradeFormat, .. era != null ? [UpgradeEra + era] : Array.Empty<string>(), .. settled ? [UpgradeSettled] : Array.Empty<string>(), .. ids];
    }

    private async Task WriteRecordAsync(IEnumerable<string> ids)
    {
        await _options.Store.PutUpgradedAsync(UpgradeRecord(ids));
        lock (_gate) _eraPersisted = _eraSince != null;
        _recordPending = false;
    }

    // Writes

    private static QdConnectionException Invalid(IReadOnlyDictionary<string, string> fields) =>
        new("invalid", fields.Count == 0 ? "invalid connection" : string.Join("; ", fields.Select(kv => $"{kv.Key} {kv.Value}")), fields);

    /// <summary>Why a connection name is refused, or null.</summary>
    public static string? NameProblem(string? name)
    {
        if (name == null || !QdConnectionConstants.NamePattern.IsMatch(name)) return "a name starts with a letter or digit and holds letters, digits, _ . and - (at most 64 characters)";
        return ReservedNames.Contains(name.ToLowerInvariant()) ? $"{name} is reserved" : null;
    }

    private static bool IsEmptyValue(JsonNode? v) =>
        v == null || (v is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length == 0) || (v is JsonArray a && a.Count == 0);

    /// <summary>Applies a patch to the fields of a connection (nothing stored yet) and checks the result: the new settings, the new secret references and what to do in the vault.</summary>
    private Plan MakePlan(QdConnectionTypeDescriptor d, QdStoredConnection? existing, JsonObject patch, QdSecretPerson? caller = null)
    {
        var errors = new Dictionary<string, string>();
        var settings = existing != null ? (JsonObject)existing.Settings.DeepClone() : [];
        var secrets = existing != null ? new Dictionary<string, string?>(existing.Secrets) : [];
        var ops = new List<SecretOp>();
        foreach (var (key, raw) in d.Normalize != null ? d.Normalize(patch) : patch)
        {
            var f = d.Fields.FirstOrDefault(x => x.Key == key);
            if (f == null)
            {
                errors[key] = "unknown field";
                continue;
            }
            if (f.Type == QdConfigEntryTypes.Secret)
            {
                if (raw == null || (raw is JsonValue empty && empty.TryGetValue<string>(out var es) && es.Length == 0))
                {
                    secrets.Remove(key);
                    ops.Add(new ClearOp(key));
                }
                else if (raw is JsonValue sv && sv.TryGetValue<string>(out var text))
                {
                    if (Check(f, raw) is { } problem) errors[key] = problem;
                    else
                    {
                        secrets[key] = null;
                        ops.Add(new SetOp(key, text));
                    }
                }
                else if (QdConnectionConstants.IsSecretRef(raw))
                {
                    var reference = raw!["secretRef"]!.GetValue<string>();
                    if (RefProblem(reference, caller) is { } problem) errors[key] = problem;
                    else
                    {
                        secrets[key] = reference;
                        ops.Add(new RefOp(key, reference));
                    }
                }
                else errors[key] = "must be text or { \"secretRef\": \"<name>\" }";
                continue;
            }
            if (IsEmptyValue(raw) && !(raw is JsonValue bv && bv.GetValueKind() is JsonValueKind.True or JsonValueKind.False))
            {
                settings.Remove(key);
                continue;
            }
            if (QdConnectionConstants.IsSecretRef(raw))
            {
                errors[key] = "is not a secret field";
                continue;
            }
            if (Check(f, raw) is { } fieldProblem) errors[key] = fieldProblem;
            else settings[key] = raw!.DeepClone();
        }
        // Credentials go where the address says: a changed address does not take the stored credentials along
        if (existing != null)
            foreach (var key in QdSecretReferenceRules.SecretsToEnterAgain(d.Fields, existing.Settings, [.. existing.Secrets.Keys], settings, d.Normalize != null ? d.Normalize(patch) : patch))
                errors[key] = QdSecretReferenceRules.EndpointChanged;
        bool IsSet(QdConfigSettingDefinition f) => f.Type == QdConfigEntryTypes.Secret ? secrets.ContainsKey(f.Key) : !IsEmptyValue(settings[f.Key]) || !IsEmptyValue(f.Default);
        var connectionString = d.Fields.FirstOrDefault(f => f.Key == "connectionString");
        var overridden = connectionString != null && connectionString.Validation?.Required != true && IsSet(connectionString);
        foreach (var f in d.Fields)
        {
            if (errors.ContainsKey(f.Key) || f.Validation?.Required != true) continue;
            if (overridden && f.Key != "connectionString") continue;
            if (!IsSet(f)) errors[f.Key] = "is required";
        }
        if (errors.Count > 0) throw Invalid(errors);
        return new Plan(settings, secrets, ops);
    }

    private static string? Check(QdConfigSettingDefinition f, JsonNode? value) => QdConfigValues.Validate(f.Type, f.Validation, f.Default, value, f.Connection, f.Items);

    /// <summary>
    /// Why a shared secret cannot be pointed at, or null. For a person (not an administrator) the answer is one message whether the secret is missing, hidden, not theirs to use or
    /// not shareable: they must be allowed to <c>use</c> it in their own view. An administrator and the server's own code get the reason.
    /// </summary>
    private string? RefProblem(string name, QdSecretPerson? caller = null) => QdSecretReferenceRules.Problem(_options.Secrets, name, caller, n =>
    {
        var info = _options.Secrets.DescribeSync(n);
        if (info == null) return $"there is no secret {n}";
        if (info.Managed) return $"{n} is managed by the server and cannot be used by a connection";
        if (info.Owner != null) return $"{n} belongs to the plugin {info.Owner}";
        if (!info.Readable) return $"{n} cannot be read with this server's keys (it needs {info.Kid})";
        return null;
    });

    /// <summary>Runs the vault side of a plan; returns an undo for the writes it made.</summary>
    private async Task<Func<Task>> ApplyOpsAsync(string name, IEnumerable<SecretOp> ops)
    {
        var vault = _options.Secrets;
        var written = new List<string>();
        try
        {
            foreach (var op in ops)
            {
                var secret = QdConnectionConstants.SecretName(name, op.Key);
                if (op is SetOp set)
                {
                    await vault.SetAsync(secret, set.Value, QdSecretSetOptions.OwnedBy(null, $"Connection {name}: {op.Key}", managed: true));
                    written.Add(secret);
                }
                else if (vault.DescribeSync(secret) != null) await vault.DeleteAsync(secret);
            }
        }
        catch
        {
            await UndoAsync(written);
            throw;
        }
        return () => UndoAsync(written);
    }

    private async Task UndoAsync(List<string> written)
    {
        foreach (var secret in written)
        {
            try { await _options.Secrets.DeleteAsync(secret); }
            catch { /* the record is gone or the vault is down: nothing more to undo */ }
        }
    }

    public Task<QdConnectionRecord> CreateAsync(QdConnectionInput input) => CreateAsync(input, null);

    /// <summary>Creates a connection; a <paramref name="caller"/> (a person) may only point it at a secret they may use.</summary>
    public Task<QdConnectionRecord> CreateAsync(QdConnectionInput input, QdSecretPerson? caller) => WriteAsync(async () =>
    {
        if (NameProblem(input?.Name) is { } nameProblem) throw Invalid(new Dictionary<string, string> { ["name"] = nameProblem });
        var d = Descriptor(input!.Type) ?? throw Invalid(new Dictionary<string, string> { ["type"] = $"unknown connection type {input.Type}" });
        if (Has(input.Name)) throw new QdConnectionException("exists", $"there is already a connection {input.Name}");
        if (input.Default == true && DefaultInCode(d.Kind)) throw new QdConnectionException("default_in_code", $"the default {d.Kind} connection is set in code");
        var plan = MakePlan(d, null, input.Settings, caller);
        var now = Stamp();
        var record = new QdStoredConnection
        {
            Name = input.Name,
            Type = d.Id,
            Kind = d.Kind,
            Description = string.IsNullOrEmpty(input.Description) ? null : input.Description,
            Settings = plan.Settings,
            Secrets = plan.Secrets,
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var undo = await ApplyOpsAsync(input.Name, plan.Ops);
        try
        {
            await _options.Store.PutItemAsync(record, 0);
        }
        catch (Exception e)
        {
            await undo();
            if (e is QdConnectionException { Code: "version_conflict" }) throw new QdConnectionException("exists", $"there is already a connection {input.Name}");
            throw;
        }
        lock (_gate) _stored[record.Name] = record;
        if (_recordPending)
        {
            List<string> ids;
            lock (_gate) ids = [.. _upgraded];
            await WriteRecordAsync(ids);
        }
        // resolving makes the folder of a relative sqlite file
        ResolveRecord(record.Name);
        var defaultChange = !input.NoDefault && await DefaultAfterCreateAsync(record, input.Default == true);
        Changed(record.Name, QdConnectionChanges.Created);
        if (defaultChange) Changed(record.Name, QdConnectionChanges.Default);
        return RecordOf(record);
    });

    /// <summary>The first stored connection of a kind becomes its default (unless code fixed it); <c>default: true</c> moves it. True when the default changed.</summary>
    private async Task<bool> DefaultAfterCreateAsync(QdStoredConnection record, bool asked)
    {
        // A fallback default does not count: the first stored connection of a kind becomes its default as before
        var current = DefaultName(record.Kind, withFallback: false);
        if (current == record.Name) return false;
        if (!asked && current != null) return false;
        lock (_gate) if (!asked && _codeDefaults.ContainsKey(record.Kind)) return false;
        Dictionary<string, string> next;
        lock (_gate) next = new Dictionary<string, string>(_defaults) { [record.Kind] = record.Name };
        await _options.Store.PutDefaultsAsync(next);
        lock (_gate) _defaults = next;
        return true;
    }

    public Task<(QdConnectionRecord Record, IReadOnlyList<QdConnectionUse> RestartNeeded)> UpdateAsync(string name, string? description, JsonObject settings, long expectedVersion) => UpdateAsync(name, description, settings, expectedVersion, null);

    /// <summary>Updates a connection; a <paramref name="caller"/> (a person) may only point it at a secret they may use.</summary>
    public Task<(QdConnectionRecord Record, IReadOnlyList<QdConnectionUse> RestartNeeded)> UpdateAsync(string name, string? description, JsonObject settings, long expectedVersion, QdSecretPerson? caller) => WriteAsync(async () =>
    {
        QdStoredConnection existing;
        lock (_gate)
        {
            if (_externals.ContainsKey(name)) throw new QdConnectionException("read_only_origin", $"{name} is declared in code or by a plugin and cannot be changed here");
            existing = _stored.TryGetValue(name, out var found) ? found : throw new QdConnectionException("not_found", $"there is no connection {name}");
        }
        if (existing.Version != expectedVersion) throw new QdConnectionException("version_conflict", $"the connection {name} was changed meanwhile");
        var d = Descriptor(existing.Type) ?? throw Invalid(new Dictionary<string, string> { ["type"] = $"the connection type {existing.Type} is not installed" });
        var plan = MakePlan(d, existing, settings, caller);
        var next = existing.Clone();
        next.Settings = plan.Settings;
        next.Secrets = plan.Secrets;
        next.Version = existing.Version + 1;
        next.UpdatedAt = Stamp();
        if (description != null) next.Description = description.Length > 0 ? description : null;
        await ApplyOpsAsync(name, plan.Ops);
        await _options.Store.PutItemAsync(next, existing.Version);
        lock (_gate) _stored[name] = next;
        ResolveRecord(name);
        Changed(name, QdConnectionChanges.Updated);
        IReadOnlyList<QdConnectionUse> restart = settings.Count > 0 ? [.. UsedBy(name).Where(u => u.RequiresRestart)] : [];
        return (RecordOf(next), restart);
    });

    public Task<bool> DeleteAsync(string name, bool force = false) => WriteAsync(async () =>
    {
        QdStoredConnection? existing;
        lock (_gate)
        {
            if (_externals.ContainsKey(name)) throw new QdConnectionException("read_only_origin", $"{name} is declared in code or by a plugin and cannot be deleted here");
            existing = _stored.GetValueOrDefault(name);
        }
        if (existing == null) return false;
        // A setting that is empty and only falls back to the default does not name the connection: deleting it leaves that setting as it was before the connection existed
        var uses = UsedBy(name).Where(u => !u.Implicit).ToList();
        if (uses.Count > 0 && !force) throw new QdConnectionException("in_use", $"{name} is used by {uses.Count} setting(s) or source(s)", usedBy: uses);
        var vault = _options.Secrets;
        foreach (var (key, reference) in existing.Secrets)
        {
            var secret = QdConnectionConstants.SecretName(name, key);
            if (reference == null && vault.DescribeSync(secret) != null) await vault.DeleteAsync(secret);
        }
        await _options.Store.DeleteItemAsync(name);
        string? promoted = null;
        Dictionary<string, string>? nextDefaults = null;
        lock (_gate)
        {
            _stored.Remove(name);
            if (_defaults.TryGetValue(existing.Kind, out var current) && current == name)
            {
                nextDefaults = new Dictionary<string, string>(_defaults);
                var oldest = _stored.Values.Where(r => r.Kind == existing.Kind)
                    .OrderBy(r => r.CreatedAt, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal).FirstOrDefault();
                if (oldest != null)
                {
                    nextDefaults[existing.Kind] = oldest.Name;
                    promoted = oldest.Name;
                }
                else nextDefaults.Remove(existing.Kind);
            }
        }
        if (nextDefaults != null)
        {
            await _options.Store.PutDefaultsAsync(nextDefaults);
            lock (_gate) _defaults = nextDefaults;
        }
        Changed(name, QdConnectionChanges.Deleted);
        if (promoted != null) Changed(promoted, QdConnectionChanges.Default);
        return true;
    });

    public Task SetDefaultAsync(string name) => WriteAsync(async () =>
    {
        var rec = Get(name) ?? throw new QdConnectionException("not_found", $"there is no connection {name}");
        if (DefaultInCode(rec.Kind)) throw new QdConnectionException("default_in_code", $"the default {rec.Kind} connection is set in code");
        if (DefaultName(rec.Kind, withFallback: false) == name) return 0;
        Dictionary<string, string> next;
        lock (_gate) next = new Dictionary<string, string>(_defaults) { [rec.Kind] = name };
        await _options.Store.PutDefaultsAsync(next);
        lock (_gate) _defaults = next;
        Changed(name, QdConnectionChanges.Default);
        return 0;
    });

    public void RegisterExternal(string name, string type, string kind, string origin, bool opaque = false, JsonObject? settings = null, bool isDefault = false, string? description = null, Func<string?>? connectionString = null, bool fallbackDefault = false)
    {
        if (NameProblem(name) is { } nameProblem) throw Invalid(new Dictionary<string, string> { ["name"] = nameProblem });
        var d = Descriptor(type);
        var secretKeys = SecretKeys(d).ToHashSet(StringComparer.Ordinal);
        var plain = new JsonObject();
        var secrets = new Dictionary<string, JsonNode>();
        if (!opaque)
        {
            var source = settings ?? [];
            foreach (var (key, value) in d?.Normalize != null ? d.Normalize(source) : source)
            {
                if (IsEmptyValue(value)) continue;
                if (secretKeys.Contains(key) || QdConnectionConstants.IsSecretRef(value))
                    secrets[key] = QdConnectionConstants.IsSecretRef(value) ? new JsonObject { ["secretRef"] = value!["secretRef"]!.GetValue<string>() } : JsonValue.Create(value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value!.ToJsonString())!;
                else plain[key] = value!.DeepClone();
            }
        }
        bool replaced;
        lock (_gate)
        {
            if (_stored.ContainsKey(name)) throw new QdConnectionException("exists", $"there is already a connection {name}");
            replaced = _externals.TryGetValue(name, out var previous);
            _externals[name] = new External
            {
                Name = name, Type = type, Kind = kind, Origin = origin, Opaque = opaque, Description = string.IsNullOrEmpty(description) ? null : description,
                Settings = plain, Secrets = secrets, CreatedAt = previous?.CreatedAt ?? Stamp(),
                ConnectionString = opaque ? connectionString : null,
            };
            if (isDefault) _codeDefaults[kind] = name;
            if (fallbackDefault && (!_fallbackDefaults.TryGetValue(kind, out var held) || !Has(held))) _fallbackDefaults[kind] = name;
        }
        Emit(name, replaced ? QdConnectionChanges.Updated : QdConnectionChanges.Created);
    }

    // Testing

    public Task<QdConnectionTestResult> TestAsync(string name)
    {
        if (!Has(name)) throw new QdConnectionException("not_found", $"there is no connection {name}");
        return RunTestAsync(ResolveRecord(name), name);
    }

    public Task<QdConnectionTestResult> TestAsync(string type, JsonObject settings, string? name = null) => TestAsync(type, settings, name, null);

    /// <summary>Tests unsaved settings; a <paramref name="caller"/> (a person) may only use a secret they may use.</summary>
    public Task<QdConnectionTestResult> TestAsync(string type, JsonObject settings, string? name, QdSecretPerson? caller)
    {
        var d = Descriptor(type) ?? throw Invalid(new Dictionary<string, string> { ["type"] = $"unknown connection type {type}" });
        QdStoredConnection? existing;
        lock (_gate) existing = !string.IsNullOrEmpty(name) ? _stored.GetValueOrDefault(name) : null;
        var usable = existing != null && existing.Type == d.Id ? existing : null;
        var plan = MakePlan(d, usable, settings, caller);
        var values = new Dictionary<string, string>();
        foreach (var key in SecretKeys(d))
        {
            var op = plan.Ops.LastOrDefault(o => o.Key == key);
            if (op is SetOp set) values[key] = set.Value;
            else if (op is RefOp reference)
            {
                // Read as the connection would read it, not as the vault: the rules of the vault judge the reference
                var value = _options.Secrets.Use($"connection:{(string.IsNullOrEmpty(name) ? "(test)" : name)}", record: false).Get(reference.Reference);
                if (value == null) throw Invalid(new Dictionary<string, string> { [key] = QdSecretReferenceRules.Refusal });
                values[key] = value;
            }
            else if (op is not ClearOp && usable != null && usable.Secrets.ContainsKey(key)) values[key] = SecretValue(usable.Name, key) ?? "";
        }
        return RunTestAsync(BuildResolved(name ?? "", d.Id, d.Kind, plan.Settings, values), null);
    }

    private async Task<QdConnectionTestResult> RunTestAsync(QdResolvedConnection? resolved, string? named)
    {
        if (resolved == null) throw new QdConnectionException("not_found", "there is no such connection");
        var secretValues = SecretsOf(resolved);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var limit = _options.TestTimeout;
        QdConnectionTester? tester;
        lock (_gate) tester = _testers.GetValueOrDefault(resolved.Type);
        QdConnectionTestOutcome outcome;
        try
        {
            var run = tester != null
                ? tester(resolved)
                : resolved.Opaque
                    ? Task.FromResult(new QdConnectionTestOutcome(false, "This connection was registered as a live object and cannot be tested: no installed plugin has a tester for its type"))
                    : QdConnectionTesting.TestReachableAsync(resolved, Descriptor(resolved.Type), (int)limit.TotalMilliseconds);
            var finished = await Task.WhenAny(run, Task.Delay(limit));
            outcome = finished == run ? await run : new QdConnectionTestOutcome(false, $"timed out after {(long)limit.TotalMilliseconds} ms");
        }
        catch (Exception e)
        {
            outcome = new QdConnectionTestOutcome(false, string.IsNullOrEmpty(e.Message) ? "the test failed" : e.Message);
        }
        var result = new QdConnectionTestResult(
            outcome.Ok,
            outcome.Level,
            string.IsNullOrEmpty(outcome.Message) ? null : QdConnectionTesting.ScrubMessage(outcome.Message, secretValues),
            string.IsNullOrEmpty(outcome.ServerVersion) ? null : QdConnectionTesting.ScrubMessage(outcome.ServerVersion, secretValues),
            outcome.LatencyMs ?? started.ElapsedMilliseconds);
        if (named != null) await KeepLastTestAsync(named, result);
        return result;
    }

    /// <summary>Every secret value the connection holds, for scrubbing messages.</summary>
    private List<string> SecretsOf(QdResolvedConnection resolved)
    {
        var d = Descriptor(resolved.Type);
        var values = SecretKeys(d).Select(k => resolved.Text(k)).ToList();
        if (!string.IsNullOrEmpty(resolved.ConnectionString)) values.Add(resolved.ConnectionString);
        return [.. values.Where(v => v.Length > 0)];
    }

    private async Task KeepLastTestAsync(string name, QdConnectionTestResult result)
    {
        var last = new QdConnectionLastTest(result.Ok, DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), result.Message);
        lock (_gate)
        {
            if (_externals.TryGetValue(name, out var ext))
            {
                ext.LastTest = last;
                return;
            }
        }
        await WriteAsync(async () =>
        {
            QdStoredConnection? rec;
            lock (_gate) rec = _stored.GetValueOrDefault(name);
            if (rec == null) return 0;
            var next = rec.Clone();
            next.LastTest = last;
            try
            {
                await _options.Store.PutItemAsync(next, rec.Version);
                lock (_gate) _stored[name] = next;
            }
            catch (QdConnectionException)
            {
                // The record changed meanwhile: the next test keeps its result
            }
            return 0;
        });
    }
}

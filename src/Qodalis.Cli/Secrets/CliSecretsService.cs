using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>What <see cref="CliSecrets"/> is built from.</summary>
public sealed class CliSecretsOptions
{
    public required ICliSecretStore Store { get; set; }

    public required CliSecretKeys Keys { get; set; }

    public required ILogger Logger { get; set; }

    /// <summary>Tells the other copies (the <c>secrets:changed</c> event); called after every write of this service.</summary>
    public Action<string, CliSecretChange>? Publish { get; set; }

    /// <summary>The same, for a change that names its kind (<c>mount</c>): another copy then reads the mounts again instead of the vault.</summary>
    public Action<string, CliSecretChange, string>? PublishKind { get; set; }

    /// <summary>How often a shared store is read again for the writes of other copies (default 30 seconds).</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets every value of 8+ characters, so the server can mask it in logs and output.</summary>
    public Action<string>? Redact { get; set; }

    /// <summary>How many replaced versions a secret keeps (the setting <c>secrets.keepVersions</c>; default 10, clamped to 0 to 50).</summary>
    public Func<int>? KeepVersions { get; set; }

    /// <summary>The window of <c>due_soon</c> in days (the setting <c>secrets.dueSoonDays</c>; default 14).</summary>
    public Func<double>? DueSoonDays { get; set; }

    /// <summary>The name of this copy of the server on a shared store (default: a new id): a rename journal says whose it is.</summary>
    public string? InstanceId { get; set; }

    /// <summary>The clock (ms since the epoch); tests move it.</summary>
    public Func<long>? Clock { get; set; }

    /// <summary>Counts the run-time use of the secrets (see <see cref="CliSecrets.Use"/>).</summary>
    public CliSecretUsageStore? Usage { get; set; }

    /// <summary>Where the generator of <see cref="CliSecrets.RotateAsync"/> takes randomness (default: the system's).</summary>
    public ICliSecretRandom? Random { get; set; }

    /// <summary>Creates the master key on the first write of a vault that has none (file store only); its result replaces <see cref="Keys"/>.</summary>
    public Func<CliSecretKeys>? GenerateKey { get; set; }

    /// <summary>The server's environment (spec 1b.6): <c>secret://name</c> resolves to the value of this environment when it has one, else the base.</summary>
    public string? Environment { get; set; }

    /// <summary>The known environments (the setting <c>secrets.environments</c>); the server's own is always known.</summary>
    public Func<IReadOnlyList<string>>? Environments { get; set; }
}

/// <summary>What the Console and <c>GET /secrets/status</c> show about the keys and the records.</summary>
public sealed record CliSecretsStatus(string KeySource, string? Kid, IReadOnlyList<string> PreviousKids, int Unreadable, int NeedsRekey, bool Writable);

/// <summary>The body of <see cref="CliSecrets.RotateAsync"/>: a new value, generated here or given.</summary>
public sealed class CliSecretRotate
{
    public JsonObject? Generate { get; init; }

    /// <summary>The field to change in a login (default <c>password</c>) or keyvalue secret.</summary>
    public string? Field { get; init; }

    public string? Value { get; init; }
    public string? Comment { get; init; }
    public string? By { get; init; }
}

/// <summary>The counts of the page header (managed secrets are not counted: they belong to settings and connections).</summary>
public sealed record CliSecretsOverview(int Total, IReadOnlyDictionary<string, int> ByType, IReadOnlyDictionary<string, int> ByStatus, int Unreadable, int NeverUsed, string KeySource, string? Kid, int NeedsRekey);

/// <summary>A view of the vault for one consumer: reads like the vault and counts each successful read as that consumer's use.</summary>
public sealed class CliSecretConsumerView(CliSecrets vault, string consumer, bool record = true)
{
    private readonly CliSecretMachine _subject = CliSecretAccess.SubjectOfConsumer(consumer);

    public string? Get(string name, string? field = null) => vault.Counted(name, field, consumer, _subject, record);

    public string? Resolve(string valueOrReference) =>
        CliSecretReferences.Parse(valueOrReference) is { } reference ? vault.Counted(reference.Name, reference.Field, consumer, _subject, record) : valueOrReference;
}

/// <summary>What <see cref="CliSecrets.RekeyAsync"/> did.</summary>
public sealed record CliSecretsRekeyResult(int Rewrapped, int Unreadable);

/// <summary>
/// The secrets vault: records in an <see cref="ICliSecretStore"/>, sealed with the master key (<see cref="CliSecretCrypto.Seal"/>), every readable value kept decrypted
/// in memory so settings can read it synchronously. A record that cannot be opened (wrong or lost key, failed authentication) is listed as unreadable with the
/// <c>kid</c> it needs and left as it is. Writes run one after the other.
/// </summary>
public sealed partial class CliSecrets : ICliSecrets
{
    /// <summary>Values shorter than this are not passed to <see cref="CliSecretsOptions.Redact"/> (they would mask ordinary text).</summary>
    public const int RedactMinLength = 8;

    private delegate void Listener(string name, CliSecretChange change, string? owner, bool managed);

    private readonly CliSecretsOptions _options;
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly object _listenersLock = new();
    private readonly List<Listener> _listeners = [];
    private readonly HashSet<string> _redacted = [];
    private volatile ConcurrentDictionary<string, CliSecretRecord> _records = new();
    private volatile ConcurrentDictionary<string, string> _values = new();
    private volatile CliSecretKeys _keys;

    /// <summary>Base name to the environments that have a record of their own.</summary>
    private volatile Dictionary<string, string[]> _envIndex = [];

    private volatile ConcurrentDictionary<string, CliSecretFolderRecord> _folderRecs = new();

    /// <summary>True while any folder or secret has rules or does not inherit: without it nothing is checked (a server with no rules is as before).</summary>
    private volatile bool _ruled;

    /// <summary>The server's environment, if it has one.</summary>
    public string? Environment { get; }
    private const int DefaultKeepVersions = 10;
    private const string NameMessage = "a secret name is a path of 1 to 8 segments of letters, digits and _ . - (at most 64 characters each, 200 in all), or a first-round name with letters, digits and _ . : -";
    private Timer? _timer;
    private int _refreshing;

    /// <summary>The folder record that holds the journal of a folder rename that is under way.</summary>
    internal const string RenameJournal = "$rename-journal";

    /// <summary>A rename journal of another copy that has not been refreshed for this long belongs to a copy that is gone: any copy may recover it.</summary>
    internal const long RenameJournalStaleMs = 120_000;

    /// <summary>How often the copy that renames refreshes its journal while it writes.</summary>
    private const long RenameHeartbeatMs = 20_000;

    private readonly string _instance;

    /// <summary>True while this copy renames a folder (its own journal is not recovered meanwhile).</summary>
    private volatile bool _renaming;

    /// <summary>The renames of a rename that was completed for a dead copy: the rewriters registered next rewrite their references (for a minute).</summary>
    private volatile IReadOnlyDictionary<string, string>? _pendingRenames;

    public CliSecrets(CliSecretsOptions options)
    {
        _options = options;
        _keys = options.Keys;
        _instance = options.InstanceId ?? Guid.NewGuid().ToString();
        Environment = options.Environment;
    }

    /// <summary>The key a record is held under.</summary>
    private static string KeyOf(CliSecretRecord record) => CliSecretRuleKinds.KeyOf(record.Name, record.Environment);

    private ILogger Log => _options.Logger;

    private long NowMs() => _options.Clock?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private string Now() => CliSecretExpiry.Iso(NowMs());

    private double DueSoon()
    {
        var n = _options.DueSoonDays?.Invoke() ?? CliSecretExpiry.DefaultDueSoonDays;
        return double.IsFinite(n) && n >= 0 ? n : CliSecretExpiry.DefaultDueSoonDays;
    }

    /// <summary>The expiry date that counts: the secret's own, else a certificate's <c>notAfter</c>.</summary>
    private static string? ExpiresOf(CliSecretRecord record) => record.ExpiresAt ?? record.Certificate?.NotAfter;

    private (string Status, string? RotationDueAt) Dated(CliSecretRecord record) =>
        CliSecretExpiry.StatusOf(NowMs(), record.RotatedAt, ExpiresOf(record), record.RotateEveryDays, DueSoon());

    private byte[]? Current => _keys.Current;

    private bool Writable => _options.Store.Shared ? Current != null && _keys.Source != "generated" : Current != null || _options.GenerateKey != null;

    /// <summary>Loads every record and decrypts the readable ones into memory; a shared store is then read again every <see cref="CliSecretsOptions.RefreshInterval"/>.</summary>
    public async Task StartAsync()
    {
        if (_keys.Source == "generated") WarnGenerated();
        else if (_keys.Source == "none" && _options.Store.Shared)
            Warn("secrets: no master key (QCLI_SECRETS_KEY): the vault holds nothing and writes to it are refused");
        try { await RecoverRenameAsync(); }
        catch (Exception e) { Warn($"secrets: could not recover an interrupted rename: {e.Message}"); }
        await LoadAsync(false);
        Stop();
        if (_options.Store.Shared)
            _timer = new Timer(_ => _ = RefreshQuietlyAsync(), null, _options.RefreshInterval, _options.RefreshInterval);
    }

    private async Task RefreshQuietlyAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try { await RefreshAsync(); }
        catch (Exception e) { Warn($"secrets: refresh failed: {e.Message}"); }
        finally { Interlocked.Exchange(ref _refreshing, 0); }
    }

    private void Warn(string text) => Log.LogWarning("{Text}", CliLogSafe.ScrubWith(text, this, null));

    /// <summary>The values the vault holds in memory (what a log call must not carry).</summary>
    internal string[] ValueSnapshot() => [.. _values.Values];

    private void WarnGenerated() => Warn(_options.Store.Shared
        ? "secrets: the master key was generated and sits in the data folder, which copies sharing this settings store do not share: set QCLI_SECRETS_KEY; the vault is read-only until then"
        : "secrets: the master key was generated and is kept in secrets.key next to the data it protects (it guards a leaked settings file, not a leaked data folder): set QCLI_SECRETS_KEY to keep it elsewhere");

    /// <summary>Reads the store again (writes of other copies) and fires <see cref="OnChange"/> for what differs.</summary>
    public async Task RefreshAsync()
    {
        // The journal of a rename whose copy is gone is recovered by whichever copy sees it first (not while this copy renames)
        if (_options.Store.Shared && !_renaming)
        {
            try { await RecoverRenameAsync(); }
            catch (Exception e) { Warn($"secrets: could not recover an interrupted rename: {e.Message}"); }
        }
        await LoadAsync(true);
    }

    /// <summary>
    /// A folder rename writes its journal first (a folder record at <see cref="RenameJournal"/>): while it says <c>writing</c> the new names are not all there and the old ones are
    /// untouched, so a restart removes the new ones; once it says <c>deleting</c> the new names are complete and a restart removes the old ones. Either way the folder ends under
    /// one name only.
    /// </summary>
    private async Task RecoverRenameAsync()
    {
        var store = _options.Store;
        if (!store.SupportsFolders) return;
        var entry = (await store.ListFoldersAsync()).FirstOrDefault(f => f.Path == RenameJournal);
        if (entry == null) return;
        JsonObject data = [];
        try { data = JsonNode.Parse(entry.Description ?? "{}") as JsonObject ?? []; }
        catch { /* An unreadable journal says nothing to undo */ }
        // Several copies share a shared store: a journal that another copy keeps fresh is that copy's rename in progress and is left alone. Only the journal of this copy, or one
        // nobody has refreshed for a while (its copy is gone), is recovered. A store of one copy has nobody else.
        if (store.Shared && data["instance"]?.GetValue<string>() != _instance && data["heartbeat"] is JsonValue beat && beat.TryGetValue<long>(out var at) && NowMs() - at <= RenameJournalStaleMs) return;
        var phase = data["phase"]?.GetValue<string>();
        var forward = phase == "deleting";
        static List<string> Strings(JsonNode? n) => n is JsonArray a ? [.. a.Select(x => x?.GetValue<string>() ?? "")] : [];
        if (phase == "writing" || forward)
        {
            foreach (var key in Strings(data[forward ? "olds" : "news"]))
            {
                try { await store.DeleteAsync(key); }
                catch (Exception e) { Warn($"secrets: could not clean up {key} after an interrupted rename: {e.Message}"); }
            }
            foreach (var path in Strings(data[forward ? "oldFolders" : "newFolders"]))
            {
                try { await store.DeleteFolderAsync(path); } catch { /* best effort */ }
            }
            Warn($"secrets: a folder rename was interrupted and has been {(forward ? "completed" : "undone")}");
            // Completed: the references name the new folder now, as the rename would have left them
            if (forward && data["renames"] is JsonArray pairs && pairs.Count > 0)
            {
                var map = new Dictionary<string, string>();
                foreach (var pair in pairs.OfType<JsonArray>().Where(p => p.Count == 2)) map[pair[0]!.GetValue<string>()] = pair[1]!.GetValue<string>();
                var pending = _pendingRenames = map;
                _ = Task.Delay(TimeSpan.FromSeconds(60)).ContinueWith(_ => { if (ReferenceEquals(_pendingRenames, pending)) _pendingRenames = null; });
            }
        }
        await store.DeleteFolderAsync(RenameJournal);
    }

    /// <summary>Stops the refresh timer.</summary>
    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private async Task LoadAsync(bool notify)
    {
        var stored = await _options.Store.ListAsync();
        var folders = new ConcurrentDictionary<string, CliSecretFolderRecord>((await _options.Store.ListFoldersAsync()).Where(f => f.Path != RenameJournal).Select(f => KeyValuePair.Create(f.Path, f)));
        var records = new ConcurrentDictionary<string, CliSecretRecord>();
        var values = new ConcurrentDictionary<string, string>();
        var before = _records;
        foreach (var record in stored)
        {
            var key = KeyOf(record);
            records[key] = record;
            try
            {
                values[key] = CliSecretCrypto.Open(record, _keys.Keys);
            }
            catch (CliSecretUnreadableException e)
            {
                if (!notify || !before.TryGetValue(key, out var known) || known.Version != record.Version)
                    Warn(e.Reason == "unknown_key"
                        ? $"secrets: {key} is unreadable: it needs the master key {e.Kid} (QCLI_SECRETS_KEY or QCLI_SECRETS_KEY_PREVIOUS)"
                        : $"secrets: {key} is unreadable: it failed authentication");
            }
        }
        _records = records;
        _values = values;
        PutMountedBack();
        _folderRecs = folders;
        Reindex();
        foreach (var (key, value) in values) RedactSealed(records[key].Type ?? CliSecretTypes.Text, value);
        if (!notify) return;
        static bool Same(CliSecretRecord? a, CliSecretRecord? b) =>
            a != null && b != null && a.Version == b.Version && a.Kid == b.Kid && a.Value == b.Value && a.WrappedKey == b.WrappedKey && a.UpdatedAt == b.UpdatedAt;
        foreach (var (key, record) in records)
            if (!Same(before.GetValueOrDefault(key), record)) Emit(record.Name, CliSecretChange.Set, record.Owner, record.Managed);
        foreach (var (key, record) in before)
            if (!records.ContainsKey(key)) Emit(record.Name, CliSecretChange.Deleted, record.Owner, record.Managed);
    }

    /// <summary>Rebuilds what is derived from the records: the environments of each secret and whether any rule exists.</summary>
    private void Reindex()
    {
        var index = new Dictionary<string, List<string>>();
        var ruled = false;
        foreach (var record in _records.Values)
        {
            if (record.Environment != null)
            {
                if (!index.TryGetValue(record.Name, out var list)) index[record.Name] = list = [];
                list.Add(record.Environment);
            }
            if ((record.Rules?.Count ?? 0) > 0 || record.Inherit == false) ruled = true;
        }
        foreach (var folder in _folderRecs.Values)
            if (folder.Rules.Count > 0 || !folder.Inherit) ruled = true;
        _envIndex = index.ToDictionary(p => p.Key, p => p.Value.Order(StringComparer.Ordinal).ToArray());
        _ruled = ruled;
    }

    /// <summary>The environments the server knows: the setting plus its own.</summary>
    public IReadOnlyList<string> KnownEnvironments()
    {
        var listed = (_options.Environments?.Invoke() ?? CliSecretEnvironments.ParseKnown(CliSecretEnvironments.Default)).Where(CliSecretRuleKinds.IsValidEnvironment).ToList();
        if (Environment != null && !listed.Contains(Environment)) listed.Add(Environment);
        return listed;
    }

    private void Redact(string value)
    {
        if (value.Length < RedactMinLength || _options.Redact == null) return;
        lock (_redacted)
        {
            if (!_redacted.Add(value)) return;
        }
        _options.Redact(value);
    }

    private void Emit(string name, CliSecretChange change, string? owner, bool managed)
    {
        Listener[] listeners;
        lock (_listenersLock) listeners = [.. _listeners];
        foreach (var listener in listeners)
        {
            try { listener(name, change, owner, managed); }
            catch (Exception e) { Warn($"secrets: a change listener failed: {e.Message}"); }
        }
    }

    /// <summary>Every string a record's text holds must never be printed: the text, or every string inside the fields.</summary>
    private void RedactSealed(string type, string sealedText)
    {
        if (type == CliSecretTypes.Text) { Redact(sealedText); return; }
        var fields = CliSecretTypeContent.FieldsOfSealed(type, sealedText);
        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonValue v when v.TryGetValue<string>(out var text): Redact(text); break;
                case JsonArray a: foreach (var item in a) Walk(item); break;
                case JsonObject o: foreach (var (_, item) in o) Walk(item); break;
            }
        }
        Walk(type == CliSecretTypes.Json ? fields?["$"] : fields);
    }

    private CliSecretInfo Info(CliSecretRecord record, bool fallback = false)
    {
        var (status, due) = Dated(record);
        // An environment value shares the description and the owner of its secret
        var shared = record.Environment != null ? _records.GetValueOrDefault(record.Name) : null;
        return new()
        {
            Name = record.Name, Environment = record.Environment, Description = shared != null ? shared.Description : record.Description, Owner = shared != null ? shared.Owner : record.Owner,
            Managed = record.Managed, Version = record.Version,
            CreatedAt = record.CreatedAt, UpdatedAt = record.UpdatedAt, RotatedAt = record.RotatedAt, Kid = record.Kid, Readable = Served(KeyOf(record)),
            Type = record.Type ?? CliSecretTypes.Text, Fields = [.. record.Fields ?? []], Certificate = record.Certificate, File = record.File,
            ExpiresAt = ExpiresOf(record), ExpiresAtOwn = record.ExpiresAt != null, RotateEveryDays = record.RotateEveryDays, RotationDueAt = due, OnExpiry = record.OnExpiry ?? CliSecretOnExpiry.Warn,
            Status = status, LastUsedAt = _options.Usage?.LastUsedAt(record.Name),
            Environments = record.Environment != null ? null : [.. _envIndex.GetValueOrDefault(record.Name) ?? []], Fallback = fallback,
            Mount = record.Mount, Stale = record.Mount != null && MountFlags(record.Mount).Stale, MountReadOnly = record.Mount != null && MountFlags(record.Mount).ReadOnly, Missing = record.Missing,
        };
    }

    /// <summary>True when the secret expired and is set to <c>block</c>: it is then unresolved.</summary>
    private bool Blocked(string name) =>
        _records.TryGetValue(name, out var record) && record.OnExpiry == CliSecretOnExpiry.Block && Dated(record).Status == CliSecretStatuses.Expired;

    // ICliSecrets

    public Task<string?> GetAsync(string name, string? field = null) => Task.FromResult(Get(name, field));

    public string? Get(string name, string? field = null) => Get(name, field, false);

    /// <summary><c>exact</c>: the record named (a secret or its value of one environment), not what this server's environment resolves it to.</summary>
    public string? Get(string name, string? field, bool exact)
    {
        // A reference never names an environment record (`db@prod`): that is unresolved, like a secret that is not there. Only an exact read (a route that asked for the record) takes one
        if (!exact && name.Contains('@')) return null;
        var key = exact ? name : ResolveKey(name);
        if (!_values.TryGetValue(key, out var sealedText) || Blocked(key) || !Served(key)) return null;
        var type = _records.TryGetValue(key, out var r) ? r.Type ?? CliSecretTypes.Text : CliSecretTypes.Text;
        return type == CliSecretTypes.Text ? (field == null ? sealedText : null) : CliSecretTypeContent.Read(type, sealedText, field);
    }

    /// <summary>
    /// The record a name resolves to on this server: the value of its environment when it has one (even one that cannot be opened: no silent fallback to the
    /// base), else the base. A key that names an environment (<c>name@env</c>) is itself.
    /// </summary>
    private string ResolveKey(string name)
    {
        if (Environment != null && !name.Contains('@'))
        {
            var own = CliSecretRuleKinds.KeyOf(name, Environment);
            if (_records.ContainsKey(own)) return own;
        }
        return name;
    }

    public Task<string?> ResolveAsync(string valueOrReference) => Task.FromResult(Resolve(valueOrReference));

    public string? Resolve(string valueOrReference) =>
        CliSecretReferences.Parse(valueOrReference) is { } reference ? Get(reference.Name, reference.Field) : valueOrReference;

    public Task<CliSecretInfo?> DescribeAsync(string name) => Task.FromResult(_records.TryGetValue(name, out var r) ? Info(r) : null);

    /// <summary><see cref="DescribeAsync"/> without waiting (the records are in memory).</summary>
    public CliSecretInfo? DescribeSync(string name) => _records.TryGetValue(name, out var r) ? Info(r) : null;

    /// <summary>A view for one consumer (<c>flow:&lt;id&gt;</c>, <c>setting:...</c>, <c>connection:&lt;name&gt;</c>, <c>plugin:&lt;id&gt;</c>): reads like the service and counts each use.</summary>
    public CliSecretConsumerView Use(string consumer, bool record = true) => new(this, consumer, record);

    internal string? Counted(string name, string? field, string consumer, CliSecretSubject? subject = null, bool record = true)
    {
        if (subject != null && !Permit(name, subject, CliSecretRuleKinds.Use).Allowed) return null;
        var value = Get(name, field);
        if (value != null && record) _options.Usage?.Record(CliSecretRuleKinds.SplitKey(name).Name, consumer);
        return value;
    }

    /// <summary>The consumers that used the secret in the last 90 days, the most recent first.</summary>
    public IReadOnlyList<CliSecretUsageRow> UsageOf(string name) => _options.Usage?.Consumers(name) ?? [];

    /// <summary>Every record as the list shows it (unpaged; the expiry check reads this).</summary>
    public IReadOnlyList<CliSecretInfo> ListSync() => [.. _records.Values.Select(r => Info(r))];

    /// <summary>The counts of the page header (managed secrets are not counted).</summary>
    public CliSecretsOverview Overview(Func<CliSecretRecord, bool>? visible = null)
    {
        var byType = CliSecretTypes.All.ToDictionary(t => t, _ => 0);
        var byStatus = CliSecretStatuses.All.ToDictionary(t => t, _ => 0);
        int total = 0, unreadable = 0, neverUsed = 0;
        foreach (var record in _records.Values)
        {
            if (record.Managed || record.Environment != null || (visible != null && !visible(record))) continue;
            total++;
            byType[record.Type ?? CliSecretTypes.Text]++;
            byStatus[Dated(record).Status]++;
            if (!Served(KeyOf(record))) unreadable++;
            if (LastUsed(record.Name) == null) neverUsed++;
        }
        var status = Status(visible);
        return new CliSecretsOverview(total, byType, byStatus, unreadable, neverUsed, status.KeySource, status.Kid, status.NeedsRekey);
    }

    private readonly List<Func<string, IReadOnlyList<CliSecretUse>>> _usageProviders = [];

    /// <summary>Adds a source of "who uses this secret": the settings (core) and the connections (a later task) each add theirs. Dispose the result to remove it.</summary>
    public IDisposable AddUsageProvider(Func<string, IReadOnlyList<CliSecretUse>> provider)
    {
        lock (_usageProviders) _usageProviders.Add(provider);
        return new Subscription(() => { lock (_usageProviders) _usageProviders.Remove(provider); });
    }

    /// <summary>The settings and connections that refer to the secret.</summary>
    public IReadOnlyList<CliSecretUse> Usages(string name)
    {
        Func<string, IReadOnlyList<CliSecretUse>>[] providers;
        lock (_usageProviders) providers = [.. _usageProviders];
        return [.. providers.SelectMany(p => p(name))];
    }

    public Task<CliSecretPage> ListAsync(CliSecretFilter? filter = null) => Task.FromResult(ListWhere(filter ?? new CliSecretFilter(), _ => true));

    /// <summary><see cref="ListAsync"/> for the records the predicate lets through (a caller's view: a secret it may not read is not listed and not counted).</summary>
    public CliSecretPage ListVisible(CliSecretFilter filter, Func<CliSecretRecord, bool> visible) => ListWhere(filter, visible);

    /// <summary>The key a list is sorted on (a text, so dates sort as they read); null sorts last.</summary>
    private string? SortKey(CliSecretRecord record, string key) => key switch
    {
        "updatedAt" => record.UpdatedAt,
        "name" => record.Name,
        "expiresAt" => ExpiresOf(record),
        _ => LastUsed(record.Name),
    };

    private string StatusOf(CliSecretRecord record) => Dated(record).Status;

    /// <summary>When the secret was last used (the usage counters, 90 days back).</summary>
    private string? LastUsed(string name) => _options.Usage?.LastUsedAt(name);

    private bool InFolder(CliSecretRecord record, string folder, bool direct)
    {
        if (folder.StartsWith('$'))
        {
            var prefix = folder == "$settings" ? "config:" : folder == "$connections" ? "connection:" : null;
            return prefix != null && record.Name.StartsWith(prefix, StringComparison.Ordinal);
        }
        var own = CliSecretConstants.FolderOf(record.Name);
        if (direct) return own == folder;
        return folder == "" || own == folder || own.StartsWith(folder + "/", StringComparison.Ordinal);
    }

    private CliSecretPage ListWhere(CliSecretFilter filter, Func<CliSecretRecord, bool> visible)
    {
        bool Text(CliSecretRecord r) => string.IsNullOrWhiteSpace(filter.Q)
            || r.Name.Contains(filter.Q.Trim(), StringComparison.OrdinalIgnoreCase)
            || (r.Description?.Contains(filter.Q.Trim(), StringComparison.OrdinalIgnoreCase) ?? false);
        var sort = filter.Sort ?? "name";
        var sign = filter.Dir == "desc" ? -1 : 1;
        var resolved = filter.Resolved && filter.Environment != null;
        var source = resolved
            ? _records.Values.Where(r => r.Environment == null).Select(r => _records.GetValueOrDefault(CliSecretRuleKinds.KeyOf(r.Name, filter.Environment)) ?? r)
            : _records.Values.Where(r => filter.Environment == null ? r.Environment == null : r.Environment == filter.Environment);
        var all = source
            .Where(visible)
            .Where(Text)
            .Where(r => filter.SharedOnly ? r.Owner == null : filter.Owner == null || r.Owner == filter.Owner)
            .Where(r => filter.Managed == null || r.Managed == filter.Managed)
            .Where(r => filter.Type == null || (r.Type ?? CliSecretTypes.Text) == filter.Type)
            .Where(r => filter.Readable == null || Served(KeyOf(r)) == filter.Readable)
            .Where(r => filter.Folder == null || InFolder(r, filter.Folder, filter.Direct))
            .Where(r => filter.Status == null || StatusOf(r) == filter.Status)
            .Where(r => !filter.NeverUsed || LastUsed(r.Name) == null)
            .ToList();
        all.Sort((a, b) =>
        {
            var ka = SortKey(a, sort);
            var kb = SortKey(b, sort);
            // What has no value sorts last, whichever way; ties by name
            if (ka == null && kb != null) return 1;
            if (ka != null && kb == null) return -1;
            if (ka != null && kb != null && ka != kb) return string.CompareOrdinal(ka, kb) * sign;
            return string.CompareOrdinal(a.Name, b.Name) * (sort == "name" ? sign : 1);
        });
        var infos = all.Select(r => Info(r, resolved && r.Environment == null)).ToList();
        if (filter.Page == null && filter.Size == null) return new CliSecretPage(infos, infos.Count);
        var size = filter.Size ?? 20;
        var page = filter.Page ?? 1;
        return new CliSecretPage([.. infos.Skip((page - 1) * size).Take(size)], infos.Count);
    }

    /// <summary>
    /// The folders: every prefix of a secret's path (with how many secrets are below it) and every folder with a record of its own, even an empty one, with its
    /// description. Managed secrets are not counted. <paramref name="visible"/> leaves out what a caller may not read, and a folder it would then show empty.
    /// </summary>
    public IReadOnlyList<CliSecretFolderInfo> Folders(Func<CliSecretRecord, bool>? visible = null, Func<string, bool>? folderVisible = null)
    {
        var counts = new Dictionary<string, int>();
        foreach (var record in _records.Values)
        {
            if (record.Managed || record.Environment != null || (visible != null && !visible(record))) continue;
            var parts = CliSecretConstants.FolderOf(record.Name).Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i2 = 1; i2 <= parts.Length; i2++)
            {
                var path = string.Join('/', parts.Take(i2));
                counts[path] = counts.GetValueOrDefault(path) + 1;
            }
        }
        var output = new Dictionary<string, CliSecretFolderInfo>();
        foreach (var (path, count) in counts) output[path] = new CliSecretFolderInfo(path, count);
        // A mount's folder is there even when the backend holds nothing
        foreach (var (id, mountPath) in _mountHost?.Paths() ?? [])
        {
            if (counts.GetValueOrDefault(mountPath) == 0 && folderVisible != null && !folderVisible(mountPath)) continue;
            var mp = mountPath.Split('/');
            for (var i2 = 1; i2 < mp.Length; i2++)
            {
                var above = string.Join('/', mp.Take(i2));
                if (!output.ContainsKey(above)) output[above] = new CliSecretFolderInfo(above, 0);
            }
            output[mountPath] = new CliSecretFolderInfo(mountPath, counts.GetValueOrDefault(mountPath), null, false, id);
        }
        foreach (var folder in _folderRecs.Values)
        {
            if (folder.Path == CliSecretRuleKinds.RootFolder) continue;
            if (counts.GetValueOrDefault(folder.Path) == 0 && folderVisible != null && !folderVisible(folder.Path)) continue;
            var parts = folder.Path.Split('/');
            for (var i2 = 1; i2 < parts.Length; i2++)
            {
                var above = string.Join('/', parts.Take(i2));
                if (!output.ContainsKey(above)) output[above] = new CliSecretFolderInfo(above, 0);
            }
            output[folder.Path] = new CliSecretFolderInfo(folder.Path, counts.GetValueOrDefault(folder.Path), string.IsNullOrEmpty(folder.Description) ? null : folder.Description, true, output.GetValueOrDefault(folder.Path)?.Mount);
        }
        return [.. output.Values.OrderBy(f => f.Path, StringComparer.Ordinal)];
    }

    /// <summary>How many managed secrets the two built-in folders hold.</summary>
    public (int Settings, int Connections) ManagedCounts()
    {
        int settings = 0, connections = 0;
        foreach (var record in _records.Values)
        {
            if (record.Name.StartsWith("config:", StringComparison.Ordinal)) settings++;
            else if (record.Name.StartsWith("connection:", StringComparison.Ordinal)) connections++;
        }
        return (settings, connections);
    }

    public Task<CliSecretInfo> SetAsync(string name, string value, CliSecretSetOptions? options = null)
    {
        if (value == null) throw new CliSecretValueException("a secret value is a string");
        return PutAsync(name, AsPut(options, value));
    }

    /// <summary>The options of a <see cref="CliSecretSetOptions"/> as a put of a text value.</summary>
    private static CliSecretPut AsPut(CliSecretSetOptions? options, string value, string? owner = null, bool scoped = false) => new()
    {
        Value = value, Description = options?.Description, OwnerSet = scoped || (options?.OwnerSet ?? false), Owner = scoped ? owner : options?.Owner,
        Managed = scoped ? false : options?.Managed, By = options?.By, Comment = options?.Comment, Dates = options?.Dates,
    };

    public async Task<CliSecretInfo> PutAsync(string name, CliSecretPut input) => (await Write(() => PutNowAsync(name, input))).Info;

    private async Task<CliSecretInfo> PutInfoAsync(string name, CliSecretPut input) => (await PutNowAsync(name, input)).Info;

    /// <summary><see cref="PutAsync"/>, and what it did (an API decides its audit entry from this, never from timestamps).</summary>
    public Task<(CliSecretInfo Info, CliSecretPutChange Change)> PutWithChangeAsync(string name, CliSecretPut input) => Write(() => PutNowAsync(name, input));

    public Task<bool> DeleteAsync(string name) => Write(() => DeleteNowAsync(name));

    /// <summary>Writes of this service run one after the other.</summary>
    private async Task<T> Write<T>(Func<Task<T>> action)
    {
        await _writes.WaitAsync();
        try { return await action(); }
        finally { _writes.Release(); }
    }

    private int KeepVersionCount()
    {
        var n = _options.KeepVersions?.Invoke() ?? DefaultKeepVersions;
        return Math.Min(50, Math.Max(0, n));
    }

    /// <summary>A write needs the master key (made now for a file store that has none) and a vault that may write.</summary>
    private byte[] SealingKey()
    {
        if (Current == null && !_options.Store.Shared && _options.GenerateKey != null)
        {
            _keys = _options.GenerateKey();
            WarnGenerated();
        }
        var key = Current ?? throw new CliSecretNoKeyException();
        if (!Writable) throw new CliSecretNoKeyException("the secrets vault is read-only: the master key was generated on this copy; set QCLI_SECRETS_KEY (the same on every copy)");
        return key;
    }

    private async Task<(CliSecretInfo Info, CliSecretPutChange Change)> PutNowAsync(string key, CliSecretPut input)
    {
        var splitName = CliSecretRuleKinds.SplitKey(key).Name;
        if (CliSecretConstants.IsValidName(splitName) && _mountHost?.MountAt(splitName) is { } mountId) return await PutMountedAsync(mountId, key, input);
        var plan = PreparePut(key, input);
        return await CommitAsync(key, plan.Existing, plan.Type, plan.Managed, input, plan.Changed ? plan.Content : null, plan.BaseRecord);
    }

    /// <summary>What a put has checked and built before anything is stored (<see cref="PreviewPutAsync"/> stops here).</summary>
    private sealed record PutPlan(CliSecretRecord? Existing, string Type, bool Managed, CliSecretRecord? BaseRecord, SecretContent? Content, bool Changed);

    private PutPlan PreparePut(string key, CliSecretPut input)
    {
        var (name, environment) = CliSecretRuleKinds.SplitKey(key);
        if (!CliSecretConstants.IsValidName(name)) throw new CliSecretValueException(NameMessage);
        CliSecretRecord? baseRecord = null;
        if (environment != null)
        {
            if (!CliSecretRuleKinds.IsValidEnvironment(environment)) throw new CliSecretFieldsException("env", "an environment is lower case letters, digits and - (1 to 32 characters)");
            var known = KnownEnvironments();
            if (!known.Contains(environment))
                throw new CliSecretFieldsException("env", $"unknown environment {environment}: the known ones are {(known.Count > 0 ? string.Join(", ", known) : "(none)")} (setting secrets.environments)");
            if (!_records.TryGetValue(name, out baseRecord)) throw new CliSecretException("no_base", $"there is no secret {name}: create it before giving it a value for {environment}");
            if (baseRecord.Managed) throw new CliSecretValueException($"{name} is managed by the server and has no environment values", "managed");
        }
        _records.TryGetValue(key, out var existing);
        var managed = environment != null ? false : input.Managed ?? existing?.Managed ?? false;
        if (!managed && environment == null && CliSecretConstants.ReservedPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
            throw new CliSecretValueException($"names starting with {string.Join(" or ", CliSecretConstants.ReservedPrefixes)} are reserved for managed secrets");
        if (existing == null && environment == null && CliSecretConstants.ReservedNames.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new CliSecretValueException($"{name} is the name of a route of the API: choose another name");
        if (existing == null && environment == null && CliSecretConstants.ReservedFirstSegments.Contains(name.Split('/')[0], StringComparer.OrdinalIgnoreCase)) throw new CliSecretValueException($"{name.Split('/')[0]} is the name of a route of the API: a secret's name cannot start with it, choose another name");
        if (input.Type != null && !CliSecretTypes.All.Contains(input.Type))
            throw new CliSecretFieldsException("type", $"must be one of {string.Join(", ", CliSecretTypes.All)}");
        var existingType = existing == null ? null : existing.Type ?? CliSecretTypes.Text;
        var writesContent = input.Value != null || input.Fields != null;
        // An environment value has the type of its secret
        var type = baseRecord != null ? baseRecord.Type ?? CliSecretTypes.Text : input.Type ?? existingType ?? CliSecretTypes.Text;
        if (baseRecord != null && input.Type != null && input.Type != type) throw new CliSecretTypeChangeException(name, type, input.Type);
        if (existing == null && baseRecord == null && input.Type == null && input.Fields != null && input.Value == null)
            throw new CliSecretFieldsException("type", "a type is required to create a secret from fields");
        if (existing != null && existingType != type) throw new CliSecretTypeChangeException(name, existingType!, type);
        if (existing != null && input.Value != null && type != CliSecretTypes.Text) throw new CliSecretTypeChangeException(name, type, CliSecretTypes.Text);
        if (input.ExpectedVersion is { } expected && expected != (existing?.Version ?? 0)) throw new CliSecretVersionConflictException(name, expected, existing?.Version ?? 0);
        if (existing == null && !writesContent) throw new CliSecretValueException("value is required to create a secret");
        if (existing == null && input.Type is { } t && t != CliSecretTypes.Text && input.Fields == null) throw new CliSecretFieldsException("fields", "fields are required to create a secret of this type");
        if (type == CliSecretTypes.Text && input.Fields != null) throw new CliSecretFieldsException("fields", "a text secret takes a value, not fields");
        if (type != CliSecretTypes.Text && input.Value != null) throw new CliSecretFieldsException("value", $"a {type} secret takes fields, not a value");

        SecretContent? content = null;
        if (writesContent)
        {
            JsonObject? current = null;
            if (type != CliSecretTypes.Text && existing != null)
            {
                if (!_values.TryGetValue(key, out var sealedText)) throw new CliSecretUnreadableException("unknown_key", existing.Kid);
                current = CliSecretTypeContent.FieldsOfSealed(type, sealedText);
            }
            content = CliSecretTypeContent.Build(type, type == CliSecretTypes.Text ? new JsonObject { ["value"] = input.Value } : input.Fields!, current);
        }
        var changed = content != null && (existing == null || !_values.TryGetValue(key, out var old) || old != content.Sealed);
        return new PutPlan(existing, type, managed, baseRecord, content, changed);
    }

    /// <summary>Stores the record: a new version when <paramref name="content"/> is given (the replaced envelope goes to the history), else only its metadata, and only when that changed.</summary>
    private async Task<(CliSecretInfo Info, CliSecretPutChange Change)> CommitAsync(string key, CliSecretRecord? existing, string type, bool managed, CliSecretSetOptions input, SecretContent? content, CliSecretRecord? baseRecord = null)
    {
        var (name, environment) = CliSecretRuleKinds.SplitKey(key);
        // What an environment value shares with its secret: description and owner
        var description = baseRecord != null ? null : input.Description != null ? (input.Description == "" ? null : input.Description) : existing?.Description;
        var owner = baseRecord != null ? baseRecord.Owner : input.OwnerSet ? input.Owner : existing?.Owner;
        var dates = DatesOf(input.Dates, existing);
        var metadataChanged = existing != null && (description != existing.Description || owner != existing.Owner || managed != existing.Managed
            || dates.ExpiresAt != existing.ExpiresAt || dates.RotateEveryDays != existing.RotateEveryDays || dates.OnExpiry != existing.OnExpiry);
        if (existing != null && content == null && !metadataChanged) return (Info(existing), CliSecretPutChange.None);
        var sealKey = SealingKey();
        var now = Now();
        var record = existing?.Clone() ?? new CliSecretRecord { Name = name, Kid = "", WrappedKey = "", Value = "", CreatedAt = "", UpdatedAt = "", RotatedAt = "" };
        record.Name = name;
        record.Environment = environment;
        record.Owner = owner;
        record.Managed = managed;
        record.CreatedAt = existing?.CreatedAt ?? now;
        record.UpdatedAt = now;
        record.Format = 2;
        record.Type = type;
        record.Description = description;
        record.ExpiresAt = dates.ExpiresAt;
        record.RotateEveryDays = dates.RotateEveryDays;
        record.OnExpiry = dates.OnExpiry;
        if (content != null)
        {
            var version = (existing?.Version ?? 0) + 1;
            var sealedSecret = CliSecretCrypto.Seal(key, version, content.Sealed, sealKey);
            record.Version = version;
            record.RotatedAt = now;
            record.Kid = sealedSecret.Kid;
            record.WrappedKey = sealedSecret.WrappedKey;
            record.Value = sealedSecret.Value;
            record.Fields = content.FieldNames;
            record.Certificate = content.Certificate;
            record.File = content.File;
            record.VersionBy = string.IsNullOrEmpty(input.By) ? null : input.By;
            record.VersionComment = string.IsNullOrEmpty(input.Comment) ? null : input.Comment;
            var history = existing == null ? [] : new[] { HistoryEntryOf(existing) }.Concat(existing.History ?? []).Take(KeepVersionCount()).ToList();
            record.History = history.Count > 0 ? history : null;
        }
        else
        {
            record.Fields = [.. existing!.Fields ?? []];
        }
        await _options.Store.PutAsync(record, existing?.Version ?? 0);
        _records[key] = record;
        if (environment != null && existing == null) Reindex();
        if (content != null)
        {
            _values[key] = content.Sealed;
            RedactSealed(type, content.Sealed);
        }
        Emit(name, CliSecretChange.Set, record.Owner, record.Managed);
        _options.Publish?.Invoke(name, CliSecretChange.Set);
        return (Info(record), existing == null ? CliSecretPutChange.Created : content != null ? (metadataChanged ? CliSecretPutChange.Both : CliSecretPutChange.Value) : CliSecretPutChange.Metadata);
    }

    private const string DatePattern = @"^\d{4}-\d{2}-\d{2}([T ]\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:?\d{2})?)?$";

    /// <summary>The dates of a write: what it gives, else what the record had; null removes one. Throws <see cref="CliSecretFieldsException"/> for a bad one.</summary>
    private static (string? ExpiresAt, int? RotateEveryDays, string? OnExpiry) DatesOf(CliSecretDates? input, CliSecretRecord? existing)
    {
        var problems = new Dictionary<string, string>();
        var expiresAt = existing?.ExpiresAt;
        if (input is { ExpiresAtSet: true })
        {
            if (input.ExpiresAt == null) expiresAt = null;
            else if (ParseDate(input.ExpiresAt) is { } ms) expiresAt = CliSecretExpiry.Iso(ms);
            else problems["expiresAt"] = "must be a date in ISO 8601 form (2027-01-31 or 2027-01-31T12:00:00Z)";
        }
        var every = existing?.RotateEveryDays;
        if (input is { RotateEveryDaysSet: true })
        {
            if (input.RotateEveryDays == null) every = null;
            else if (input.RotateEveryDays != Math.Floor(input.RotateEveryDays.Value) || input.RotateEveryDays < 1 || input.RotateEveryDays > 3650) problems["rotateEveryDays"] = "must be a whole number of days from 1 to 3650";
            else every = (int)input.RotateEveryDays.Value;
        }
        var onExpiry = existing?.OnExpiry;
        if (input?.OnExpiry != null)
        {
            if (!CliSecretOnExpiry.All.Contains(input.OnExpiry)) problems["onExpiry"] = $"must be one of {string.Join(", ", CliSecretOnExpiry.All)}";
            else onExpiry = input.OnExpiry == CliSecretOnExpiry.Warn ? null : input.OnExpiry;
        }
        if (problems.Count > 0) throw new CliSecretFieldsException(problems);
        return (expiresAt, every, onExpiry);
    }

    /// <summary>An ISO 8601 date (or date and time; without a zone it is UTC) as milliseconds; null when it is none.</summary>
    private static long? ParseDate(string text)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(text, DatePattern)) return null;
        var t = text.Replace(' ', 'T');
        if (t.Length > 10 && !System.Text.RegularExpressions.Regex.IsMatch(t, "(Z|[+-]\\d{2}:?\\d{2})$")) t += "Z";
        t = System.Text.RegularExpressions.Regex.Replace(t, "([+-]\\d{2})(\\d{2})$", "$1:$2");
        return DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.ToUnixTimeMilliseconds() : null;
    }

    /// <summary>A new version with a value made here (<c>Generate</c>) or given (<c>Value</c>); the value is not returned.</summary>
    public async Task<CliSecretInfo> RotateAsync(string name, CliSecretRotate input)
    {
        if (!_records.TryGetValue(name, out var record)) throw new CliSecretNotFoundException($"no secret {name}");
        if ((input.Generate == null) == (input.Value == null)) throw new CliSecretFieldsException("generate", "give either generate (the options of a generated value) or value");
        if (input.Value != null && input.Value == "") throw new CliSecretFieldsException("value", "must be a text");
        var type = record.Type ?? CliSecretTypes.Text;
        var value = input.Value ?? CliSecretGenerator.Generate(input.Generate, _options.Random).Value;
        var comment = input.Comment ?? "rotated";
        if (type == CliSecretTypes.Text)
        {
            if (input.Field != null) throw new CliSecretFieldsException("field", "a text secret has no fields");
            return await PutAsync(name, new CliSecretPut { Value = value, By = input.By, Comment = comment });
        }
        if (type is CliSecretTypes.Login or CliSecretTypes.KeyValue)
        {
            var field = input.Field ?? (type == CliSecretTypes.Login ? "password" : null);
            if (field == null) throw new CliSecretFieldsException("field", "name the field to rotate");
            return await PutAsync(name, new CliSecretPut { Fields = new JsonObject { [field] = value }, By = input.By, Comment = comment });
        }
        throw new CliSecretFieldsException("field", $"a {type} secret cannot be rotated here: replace its content");
    }

    /// <summary>The envelope of the current version as a history entry.</summary>
    private static CliSecretHistoryEntry HistoryEntryOf(CliSecretRecord record) => new()
    {
        Version = record.Version, Kid = record.Kid, WrappedKey = record.WrappedKey, Value = record.Value, CreatedAt = record.RotatedAt,
        CreatedBy = record.VersionBy, Comment = record.VersionComment, Fields = [.. record.Fields ?? []],
    };

    private async Task<bool> DeleteNowAsync(string key)
    {
        var (name, environment) = CliSecretRuleKinds.SplitKey(key);
        if (_mountHost?.MountAt(name) is { } mountId)
        {
            if (environment != null || !_records.ContainsKey(name)) return false;
            var done = await _mountHost.RemoveSecretAsync(mountId, name);
            if (done) _options.Usage?.Forget(name);
            return done;
        }
        // Deleting a secret deletes its values of every environment
        if (environment == null)
            foreach (var env in _envIndex.GetValueOrDefault(name) ?? [])
            {
                var envKey = CliSecretRuleKinds.KeyOf(name, env);
                await _options.Store.DeleteAsync(envKey);
                _records.TryRemove(envKey, out _);
                _values.TryRemove(envKey, out _);
            }
        _records.TryGetValue(key, out var existing);
        var deleted = await _options.Store.DeleteAsync(key);
        _records.TryRemove(key, out _);
        _values.TryRemove(key, out _);
        Reindex();
        if (environment == null) _options.Usage?.Forget(name);
        if (!deleted && existing == null) return false;
        Emit(name, CliSecretChange.Deleted, existing?.Owner, existing?.Managed ?? false);
        _options.Publish?.Invoke(name, CliSecretChange.Deleted);
        return true;
    }

    // Versions

    private static CliSecretRecord AsRecord(string key, CliSecretHistoryEntry e) => new()
    {
        Name = CliSecretRuleKinds.SplitKey(key).Name, Environment = CliSecretRuleKinds.SplitKey(key).Environment, Version = e.Version, Kid = e.Kid, WrappedKey = e.WrappedKey, Value = e.Value, CreatedAt = "", UpdatedAt = "", RotatedAt = "",
    };

    /// <summary>The sealed text of a version (the current one from memory, an old one opened from the history).</summary>
    private (CliSecretRecord Record, string Sealed) OpenVersion(string name, long version)
    {
        if (!_records.TryGetValue(name, out var record)) throw new CliSecretNotFoundException($"no secret {name}");
        if (version == record.Version)
        {
            if (!_values.TryGetValue(name, out var current)) throw new CliSecretUnreadableException("unknown_key", record.Kid);
            return (record, current);
        }
        var entry = record.History?.FirstOrDefault(h => h.Version == version) ?? throw new CliSecretNotFoundException($"{name} has no version {version}");
        return (record, CliSecretCrypto.Open(AsRecord(name, entry), _keys.Keys));
    }

    private string? TryOpen(string name, CliSecretHistoryEntry entry)
    {
        try { return CliSecretCrypto.Open(AsRecord(name, entry), _keys.Keys); }
        catch (CliSecretUnreadableException) { return null; }
    }

    /// <summary>The fields whose value differs between two sealed texts of a type, in the order of the newer one, the removed ones last.</summary>
    private static List<string> ChangedBetween(string type, string newer, string older)
    {
        if (newer == older) return [];
        if (type == CliSecretTypes.Text) return ["value"];
        var a = CliSecretTypeContent.FieldsOfSealed(type, newer);
        var b = CliSecretTypeContent.FieldsOfSealed(type, older);
        if (a == null || b == null) return [];
        if (type == CliSecretTypes.Json)
        {
            if (a["$"] is not JsonObject da || b["$"] is not JsonObject db) return ["$"];
            return ChangedBetween(CliSecretTypes.KeyValue, CliSecretTypeContent.Canonical(da), CliSecretTypeContent.Canonical(db));
        }
        var changed = new List<string>();
        foreach (var (key, value) in a)
            if (CliSecretTypeContent.Canonical(value) != CliSecretTypeContent.Canonical(b[key])) changed.Add(key);
        foreach (var (key, _) in b)
            if (!a.ContainsKey(key)) changed.Add(key);
        return changed;
    }

    public Task<CliSecretVersionPage> VersionsAsync(string name, int? page = null, int? size = null)
    {
        if (!_records.TryGetValue(name, out var record)) throw new CliSecretNotFoundException($"no secret {name}");
        if (record.Mount != null) return MountedVersionsAsync(record, page, size);
        var type = record.Type ?? CliSecretTypes.Text;
        var chain = new List<(CliSecretHistoryEntry Entry, string? Sealed, bool Current)> { (HistoryEntryOf(record), _values.GetValueOrDefault(name), true) };
        chain.AddRange((record.History ?? []).Select(e => (e, TryOpen(name, e), false)));
        var all = new List<CliSecretVersionInfo>();
        for (var i = 0; i < chain.Count; i++)
        {
            var c = chain[i];
            List<string> changed = [];
            if (i + 1 < chain.Count)
            {
                var before = chain[i + 1];
                if (c.Sealed != null && before.Sealed != null) changed = ChangedBetween(type, c.Sealed, before.Sealed);
            }
            else if (c.Entry.Version == 1) changed = type == CliSecretTypes.Text ? ["value"] : [.. c.Entry.Fields];
            all.Add(new CliSecretVersionInfo(c.Entry.Version, c.Entry.CreatedAt, c.Entry.CreatedBy, c.Entry.Comment, c.Current, [.. c.Entry.Fields], changed, c.Sealed != null));
        }
        if (page == null && size == null) return Task.FromResult(new CliSecretVersionPage(all, all.Count));
        var s = size ?? all.Count;
        var p = page ?? 1;
        return Task.FromResult(new CliSecretVersionPage([.. all.Skip((p - 1) * s).Take(s)], all.Count));
    }

    public Task<string> RevealVersionAsync(string name, long version, string? field = null)
    {
        if (_records.TryGetValue(name, out var mounted) && mounted.Mount != null) return RevealMountedVersionAsync(mounted, version, field);
        var (record, sealedText) = OpenVersion(name, version);
        var type = record.Type ?? CliSecretTypes.Text;
        var value = type == CliSecretTypes.Text ? (field == null ? sealedText : null) : CliSecretTypeContent.Read(type, sealedText, field);
        return Task.FromResult(value ?? throw new CliSecretNotFoundException($"{name} has no field {field}"));
    }

    public Task<CliSecretInfo> RestoreAsync(string name, long version, CliSecretSetOptions? options = null) => Write(async () =>
    {
        if (_records.TryGetValue(name, out var mounted) && mounted.Mount != null) return await RestoreMountedAsync(mounted, version, options);
        var (record, sealedText) = OpenVersion(name, version);
        var type = record.Type ?? CliSecretTypes.Text;
        var fields = CliSecretTypeContent.FieldsOfSealed(type, sealedText)
            ?? throw new CliSecretValueException($"version {version} of {name} cannot be read as a {type} secret");
        var content = CliSecretTypeContent.Build(type, fields);
        if (_values.GetValueOrDefault(name) == content.Sealed) return Info(record);
        return (await CommitAsync(name, record, type, record.Managed, new CliSecretSetOptions
        {
            Description = options?.Description, OwnerSet = options?.OwnerSet ?? false, Owner = options?.Owner, By = options?.By,
            Comment = string.IsNullOrEmpty(options?.Comment) ? $"restored from v{version}" : options!.Comment,
        }, content)).Info;
    });

    public Task DeleteVersionAsync(string name, long version) => Write(async () =>
    {
        if (!_records.TryGetValue(name, out var record)) throw new CliSecretNotFoundException($"no secret {name}");
        if (record.Mount != null) throw new CliSecretException("mounted", $"{name} is in the mount {record.Mount}: versions are deleted in the backend");
        if (version == record.Version) throw new CliSecretValueException("the current version cannot be deleted");
        var before = record.History ?? [];
        var history = before.Where(h => h.Version != version).ToList();
        if (history.Count == before.Count) throw new CliSecretNotFoundException($"{name} has no version {version}");
        var next = record.Clone();
        next.Format = 2;
        next.History = history.Count > 0 ? history : null;
        await _options.Store.PutAsync(next, record.Version);
        _records[name] = next;
        Emit(name, CliSecretChange.Set, next.Owner, next.Managed);
        _options.PublishKind?.Invoke(name, CliSecretChange.Set, "metadata");
        return true;
    });

    public IDisposable OnChange(Action<string, CliSecretChange> listener) => Subscribe((n, c, _, _) => listener(n, c));

    private Subscription Subscribe(Listener listener)
    {
        lock (_listenersLock) _listeners.Add(listener);
        return new Subscription(() =>
        {
            lock (_listenersLock) _listeners.Remove(listener);
        });
    }

    private sealed class Subscription(Action remove) : IDisposable
    {
        public void Dispose() => remove();
    }

    /// <summary>The keys and the records, as <c>GET /secrets/status</c> shows them.</summary>
    public CliSecretsStatus Status(Func<CliSecretRecord, bool>? visible = null)
    {
        var kid = Current != null ? CliSecretCrypto.Kid(Current) : null;
        int unreadable = 0, needsRekey = 0;
        foreach (var record in _records.Values)
        {
            if (visible != null && !visible(record)) continue;
            if (record.Mount != null)
            {
                if (!Served(KeyOf(record))) unreadable++;
                continue;
            }
            if (!_values.ContainsKey(KeyOf(record))) unreadable++;
            else if (kid != null && (record.Kid != kid || (record.History ?? []).Any(h => h.Kid != kid && _keys.Keys.ContainsKey(h.Kid)))) needsRekey++;
        }
        return new CliSecretsStatus(_keys.Source, kid, [.. _keys.Keys.Keys.Where(k => k != kid)], unreadable, needsRekey, Writable);
    }

    /// <summary>Wraps the data key of every readable record (and of each version in its history) that sits under a previous master key under the current one; values are not re-encrypted.</summary>
    public Task<CliSecretsRekeyResult> RekeyAsync() => Write(async () =>
    {
        var key = Current;
        if (key == null || !Writable) throw new CliSecretNoKeyException();
        var kid = CliSecretCrypto.Kid(key);
        int rewrapped = 0, unreadable = 0;
        foreach (var record in _records.Values.ToList())
        {
            if (record.Mount != null) continue;
            if (!_values.ContainsKey(KeyOf(record))) { unreadable++; continue; }
            var next = record;
            if (record.Kid != kid) next = CliSecretCrypto.Rewrap(record, _keys.Keys, key);
            List<CliSecretHistoryEntry>? history = null;
            var historyChanged = false;
            if (record.History != null)
            {
                history = [];
                foreach (var h in record.History)
                {
                    if (h.Kid == kid || !_keys.Keys.ContainsKey(h.Kid)) { history.Add(h); continue; }
                    try
                    {
                        var wrapped = CliSecretCrypto.Rewrap(AsRecord(KeyOf(record), h), _keys.Keys, key);
                        var copy = h.Clone();
                        copy.Kid = wrapped.Kid;
                        copy.WrappedKey = wrapped.WrappedKey;
                        history.Add(copy);
                        historyChanged = true;
                    }
                    catch (CliSecretUnreadableException) { history.Add(h); }
                }
            }
            if (ReferenceEquals(next, record) && !historyChanged) continue;
            if (historyChanged) { next = next.Clone(); next.History = history; }
            await _options.Store.PutAsync(next, record.Version);
            _records[KeyOf(record)] = next;
            rewrapped++;
        }
        return new CliSecretsRekeyResult(rewrapped, unreadable);
    });

    /// <summary>A view for one plugin: reads shared secrets and its own, writes and deletes its own only.</summary>
    public ICliSecrets Scoped(string pluginId) => new ScopedView(this, pluginId);

    private sealed class ScopedView(CliSecrets vault, string pluginId) : ICliSecrets
    {
        private readonly CliSecretMachine _subject = new("plugin", pluginId);

        // A plugin sees what it owns and what is shared, unless a rule cuts it off (spec 1b.4)
        private bool Mine(CliSecretRecord? record) =>
            record != null && (record.Owner == pluginId || (record.Owner == null && !record.Managed)) && vault.Permit(record.Name, _subject, CliSecretRuleKinds.Use).Allowed;

        private bool Sees(string name) => vault._records.TryGetValue(name, out var r) && Mine(r);

        private void MustSee(string name)
        {
            if (!Sees(name)) throw new CliSecretNotFoundException($"no secret {name}");
        }

        private void MustOwn(string name)
        {
            if (vault._records.TryGetValue(name, out var existing) && (existing.Owner != pluginId || existing.Managed)) throw new CliSecretScopeException(name);
            if (existing != null) return;
            // A new name: not inside a mount (that writes to an outside backend), and not where the rules of the folders above do not let this plugin write
            if (vault._mountHost?.MountAt(name) != null || !vault.Permit(name, _subject, CliSecretRuleKinds.Write).Allowed) throw new CliSecretScopeException(name);
        }

        public Task<string?> GetAsync(string name, string? field = null) => Task.FromResult(Get(name, field));

        public string? Get(string name, string? field = null) => Sees(name) ? vault.Counted(name, field, $"plugin:{pluginId}") : null;

        public Task<string?> ResolveAsync(string valueOrReference) => Task.FromResult(Resolve(valueOrReference));

        public string? Resolve(string valueOrReference) =>
            CliSecretReferences.Parse(valueOrReference) is { } reference ? Get(reference.Name, reference.Field) : valueOrReference;

        public Task<CliSecretInfo?> DescribeAsync(string name) => Task.FromResult(vault._records.TryGetValue(name, out var r) && Mine(r) ? vault.Info(r) : null);

        public Task<CliSecretPage> ListAsync(CliSecretFilter? filter = null) => Task.FromResult(vault.ListWhere(filter ?? new CliSecretFilter(), Mine));

        public Task<CliSecretInfo> SetAsync(string name, string value, CliSecretSetOptions? options = null) => vault.Write(() =>
        {
            MustOwn(name);
            return vault.PutInfoAsync(name, AsPut(options, value, pluginId, true));
        });

        public Task<CliSecretInfo> PutAsync(string name, CliSecretPut input) => vault.Write(() =>
        {
            MustOwn(name);
            return vault.PutInfoAsync(name, new CliSecretPut
            {
                Type = input.Type, Value = input.Value, Fields = input.Fields, ExpectedVersion = input.ExpectedVersion, Description = input.Description,
                By = input.By, Comment = input.Comment, OwnerSet = true, Owner = pluginId, Managed = false, Dates = input.Dates,
            });
        });

        public Task<bool> DeleteAsync(string name) => vault.Write(() =>
        {
            if (!vault._records.TryGetValue(name, out var existing)) return Task.FromResult(false);
            if (existing.Owner != pluginId || existing.Managed) throw new CliSecretScopeException(name);
            return vault.DeleteNowAsync(name);
        });

        public Task<CliSecretVersionPage> VersionsAsync(string name, int? page = null, int? size = null)
        {
            MustSee(name);
            return vault.VersionsAsync(name, page, size);
        }

        public Task<string> RevealVersionAsync(string name, long version, string? field = null)
        {
            MustSee(name);
            return vault.RevealVersionAsync(name, version, field);
        }

        public Task<CliSecretInfo> RestoreAsync(string name, long version, CliSecretSetOptions? options = null)
        {
            MustSee(name);
            MustOwn(name);
            return vault.RestoreAsync(name, version, options);
        }

        public Task DeleteVersionAsync(string name, long version)
        {
            MustSee(name);
            MustOwn(name);
            return vault.DeleteVersionAsync(name, version);
        }

        public IDisposable OnChange(Action<string, CliSecretChange> listener) => vault.Subscribe((n, c, owner, managed) =>
        {
            if (owner == pluginId || (owner == null && !managed)) listener(n, c);
        });
    }
}

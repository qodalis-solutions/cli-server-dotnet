using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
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

    /// <summary>How often a shared store is read again for the writes of other copies (default 30 seconds).</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets every value of 8+ characters, so the server can mask it in logs and output.</summary>
    public Action<string>? Redact { get; set; }

    /// <summary>Creates the master key on the first write of a vault that has none (file store only); its result replaces <see cref="Keys"/>.</summary>
    public Func<CliSecretKeys>? GenerateKey { get; set; }
}

/// <summary>What the Console and <c>GET /secrets/status</c> show about the keys and the records.</summary>
public sealed record CliSecretsStatus(string KeySource, string? Kid, IReadOnlyList<string> PreviousKids, int Unreadable, int NeedsRekey, bool Writable);

/// <summary>What <see cref="CliSecrets.RekeyAsync"/> did.</summary>
public sealed record CliSecretsRekeyResult(int Rewrapped, int Unreadable);

/// <summary>
/// The secrets vault: records in an <see cref="ICliSecretStore"/>, sealed with the master key (<see cref="CliSecretCrypto.Seal"/>), every readable value kept decrypted
/// in memory so settings can read it synchronously. A record that cannot be opened (wrong or lost key, failed authentication) is listed as unreadable with the
/// <c>kid</c> it needs and left as it is. Writes run one after the other.
/// </summary>
public sealed class CliSecrets : ICliSecrets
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
    private Timer? _timer;
    private int _refreshing;

    public CliSecrets(CliSecretsOptions options)
    {
        _options = options;
        _keys = options.Keys;
    }

    private ILogger Log => _options.Logger;

    private static string Now() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private byte[]? Current => _keys.Current;

    private bool Writable => _options.Store.Shared ? Current != null && _keys.Source != "generated" : Current != null || _options.GenerateKey != null;

    /// <summary>Loads every record and decrypts the readable ones into memory; a shared store is then read again every <see cref="CliSecretsOptions.RefreshInterval"/>.</summary>
    public async Task StartAsync()
    {
        if (_keys.Source == "generated") WarnGenerated();
        else if (_keys.Source == "none" && _options.Store.Shared)
            Warn("secrets: no master key (QCLI_SECRETS_KEY): the vault holds nothing and writes to it are refused");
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
    public Task RefreshAsync() => LoadAsync(true);

    /// <summary>Stops the refresh timer.</summary>
    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private async Task LoadAsync(bool notify)
    {
        var stored = await _options.Store.ListAsync();
        var records = new ConcurrentDictionary<string, CliSecretRecord>();
        var values = new ConcurrentDictionary<string, string>();
        var before = _records;
        foreach (var record in stored)
        {
            records[record.Name] = record;
            try
            {
                values[record.Name] = CliSecretCrypto.Open(record, _keys.Keys);
            }
            catch (CliSecretUnreadableException e)
            {
                if (!notify || !before.TryGetValue(record.Name, out var known) || known.Version != record.Version)
                    Warn(e.Reason == "unknown_key"
                        ? $"secrets: {record.Name} is unreadable: it needs the master key {e.Kid} (QCLI_SECRETS_KEY or QCLI_SECRETS_KEY_PREVIOUS)"
                        : $"secrets: {record.Name} is unreadable: it failed authentication");
            }
        }
        _records = records;
        _values = values;
        foreach (var value in values.Values) Redact(value);
        if (!notify) return;
        static bool Same(CliSecretRecord? a, CliSecretRecord? b) =>
            a != null && b != null && a.Version == b.Version && a.Kid == b.Kid && a.Value == b.Value && a.WrappedKey == b.WrappedKey;
        foreach (var (name, record) in records)
            if (!Same(before.GetValueOrDefault(name), record)) Emit(name, CliSecretChange.Set, record.Owner, record.Managed);
        foreach (var (name, record) in before)
            if (!records.ContainsKey(name)) Emit(name, CliSecretChange.Deleted, record.Owner, record.Managed);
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

    private CliSecretInfo Info(CliSecretRecord record) => new()
    {
        Name = record.Name, Description = record.Description, Owner = record.Owner, Managed = record.Managed, Version = record.Version,
        CreatedAt = record.CreatedAt, UpdatedAt = record.UpdatedAt, RotatedAt = record.RotatedAt, Kid = record.Kid, Readable = _values.ContainsKey(record.Name),
    };

    // ICliSecrets

    public Task<string?> GetAsync(string name) => Task.FromResult(Get(name));

    public string? Get(string name) => _values.TryGetValue(name, out var v) ? v : null;

    public Task<string?> ResolveAsync(string valueOrReference) => Task.FromResult(Resolve(valueOrReference));

    public string? Resolve(string valueOrReference) =>
        CliSecretReferences.IsReference(valueOrReference) ? Get(CliSecretReferences.NameOf(valueOrReference)) : valueOrReference;

    public Task<CliSecretInfo?> DescribeAsync(string name) => Task.FromResult(_records.TryGetValue(name, out var r) ? Info(r) : null);

    /// <summary><see cref="DescribeAsync"/> without waiting (the records are in memory).</summary>
    public CliSecretInfo? DescribeSync(string name) => _records.TryGetValue(name, out var r) ? Info(r) : null;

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

    private CliSecretPage ListWhere(CliSecretFilter filter, Func<CliSecretRecord, bool> visible)
    {
        bool Text(CliSecretRecord r) => string.IsNullOrWhiteSpace(filter.Q)
            || r.Name.Contains(filter.Q.Trim(), StringComparison.OrdinalIgnoreCase)
            || (r.Description?.Contains(filter.Q.Trim(), StringComparison.OrdinalIgnoreCase) ?? false);
        var all = _records.Values
            .Where(visible)
            .Where(Text)
            .Where(r => filter.SharedOnly ? r.Owner == null : filter.Owner == null || r.Owner == filter.Owner)
            .Where(r => filter.Managed == null || r.Managed == filter.Managed)
            .OrderBy(r => r.Name, StringComparer.Ordinal)
            .Select(Info)
            .ToList();
        if (filter.Page == null && filter.Size == null) return new CliSecretPage(all, all.Count);
        var size = filter.Size ?? 20;
        var page = filter.Page ?? 1;
        return new CliSecretPage([.. all.Skip((page - 1) * size).Take(size)], all.Count);
    }

    public Task<CliSecretInfo> SetAsync(string name, string value, CliSecretSetOptions? options = null) => Write(() => SetNowAsync(name, value, options ?? new CliSecretSetOptions()));

    public Task<bool> DeleteAsync(string name) => Write(() => DeleteNowAsync(name));

    /// <summary>Writes of this service run one after the other.</summary>
    private async Task<T> Write<T>(Func<Task<T>> action)
    {
        await _writes.WaitAsync();
        try { return await action(); }
        finally { _writes.Release(); }
    }

    private async Task<CliSecretInfo> SetNowAsync(string name, string value, CliSecretSetOptions options)
    {
        if (!CliSecretConstants.IsValidName(name))
            throw new CliSecretValueException("a secret name starts with a letter or digit and holds letters, digits and _ . : - (at most 160 characters)");
        if (value == null) throw new CliSecretValueException("a secret value is a string");
        if (Encoding.UTF8.GetByteCount(value) > CliSecretConstants.MaxValueBytes) throw new CliSecretValueException("a secret value is at most 64 KiB");
        _records.TryGetValue(name, out var existing);
        var managed = options.Managed ?? existing?.Managed ?? false;
        if (!managed && CliSecretConstants.ReservedPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
            throw new CliSecretValueException($"names starting with {string.Join(" or ", CliSecretConstants.ReservedPrefixes)} are reserved for managed secrets");
        if (Current == null && !_options.Store.Shared && _options.GenerateKey != null)
        {
            _keys = _options.GenerateKey();
            WarnGenerated();
        }
        var key = Current ?? throw new CliSecretNoKeyException();
        if (!Writable) throw new CliSecretNoKeyException("the secrets vault is read-only: the master key was generated on this copy; set QCLI_SECRETS_KEY (the same on every copy)");
        var now = Now();
        var version = (existing?.Version ?? 0) + 1;
        var sealedSecret = CliSecretCrypto.Seal(name, version, value, key);
        var record = new CliSecretRecord
        {
            Name = name,
            Description = options.Description ?? existing?.Description,
            Owner = options.OwnerSet ? options.Owner : existing?.Owner,
            Managed = managed,
            Version = version,
            CreatedAt = existing?.CreatedAt ?? now,
            UpdatedAt = now,
            RotatedAt = existing != null && _values.TryGetValue(name, out var old) && old == value ? existing.RotatedAt : now,
            Kid = sealedSecret.Kid, WrappedKey = sealedSecret.WrappedKey, Value = sealedSecret.Value,
        };
        await _options.Store.PutAsync(record, existing?.Version ?? 0);
        _records[name] = record;
        _values[name] = value;
        Redact(value);
        Emit(name, CliSecretChange.Set, record.Owner, record.Managed);
        _options.Publish?.Invoke(name, CliSecretChange.Set);
        return Info(record);
    }

    private async Task<bool> DeleteNowAsync(string name)
    {
        _records.TryGetValue(name, out var existing);
        var deleted = await _options.Store.DeleteAsync(name);
        _records.TryRemove(name, out _);
        _values.TryRemove(name, out _);
        if (!deleted && existing == null) return false;
        Emit(name, CliSecretChange.Deleted, existing?.Owner, existing?.Managed ?? false);
        _options.Publish?.Invoke(name, CliSecretChange.Deleted);
        return true;
    }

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
    public CliSecretsStatus Status()
    {
        var kid = Current != null ? CliSecretCrypto.Kid(Current) : null;
        int unreadable = 0, needsRekey = 0;
        foreach (var record in _records.Values)
        {
            if (!_values.ContainsKey(record.Name)) unreadable++;
            else if (kid != null && record.Kid != kid) needsRekey++;
        }
        return new CliSecretsStatus(_keys.Source, kid, [.. _keys.Keys.Keys.Where(k => k != kid)], unreadable, needsRekey, Writable);
    }

    /// <summary>Wraps the data key of every readable record that sits under a previous master key under the current one; values are not re-encrypted.</summary>
    public Task<CliSecretsRekeyResult> RekeyAsync() => Write(async () =>
    {
        var key = Current;
        if (key == null || !Writable) throw new CliSecretNoKeyException();
        var kid = CliSecretCrypto.Kid(key);
        int rewrapped = 0, unreadable = 0;
        foreach (var record in _records.Values.ToList())
        {
            if (!_values.ContainsKey(record.Name)) { unreadable++; continue; }
            if (record.Kid == kid) continue;
            var next = CliSecretCrypto.Rewrap(record, _keys.Keys, key);
            await _options.Store.PutAsync(next, record.Version);
            _records[record.Name] = next;
            rewrapped++;
        }
        return new CliSecretsRekeyResult(rewrapped, unreadable);
    });

    /// <summary>A view for one plugin: reads shared secrets and its own, writes and deletes its own only.</summary>
    public ICliSecrets Scoped(string pluginId) => new ScopedView(this, pluginId);

    private sealed class ScopedView(CliSecrets vault, string pluginId) : ICliSecrets
    {
        private bool Mine(CliSecretRecord? record) => record != null && (record.Owner == pluginId || (record.Owner == null && !record.Managed));

        private bool Sees(string name) => vault._records.TryGetValue(name, out var r) && Mine(r);

        public Task<string?> GetAsync(string name) => Task.FromResult(Get(name));

        public string? Get(string name) => Sees(name) ? vault.Get(name) : null;

        public Task<string?> ResolveAsync(string valueOrReference) => Task.FromResult(Resolve(valueOrReference));

        public string? Resolve(string valueOrReference) => CliSecretReferences.IsReference(valueOrReference) ? Get(CliSecretReferences.NameOf(valueOrReference)) : valueOrReference;

        public Task<CliSecretInfo?> DescribeAsync(string name) => Task.FromResult(vault._records.TryGetValue(name, out var r) && Mine(r) ? vault.Info(r) : null);

        public Task<CliSecretPage> ListAsync(CliSecretFilter? filter = null) => Task.FromResult(vault.ListWhere(filter ?? new CliSecretFilter(), Mine));

        public Task<CliSecretInfo> SetAsync(string name, string value, CliSecretSetOptions? options = null) => vault.Write(() =>
        {
            if (vault._records.TryGetValue(name, out var existing) && (existing.Owner != pluginId || existing.Managed)) throw new CliSecretScopeException(name);
            return vault.SetNowAsync(name, value, new CliSecretSetOptions { Description = options?.Description, OwnerSet = true, Owner = pluginId, Managed = false });
        });

        public Task<bool> DeleteAsync(string name) => vault.Write(() =>
        {
            if (!vault._records.TryGetValue(name, out var existing)) return Task.FromResult(false);
            if (existing.Owner != pluginId || existing.Managed) throw new CliSecretScopeException(name);
            return vault.DeleteNowAsync(name);
        });

        public IDisposable OnChange(Action<string, CliSecretChange> listener) => vault.Subscribe((n, c, owner, managed) =>
        {
            if (owner == pluginId || (owner == null && !managed)) listener(n, c);
        });
    }
}

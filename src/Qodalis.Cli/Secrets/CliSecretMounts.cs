using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Connections;

namespace Qodalis.Cli.Secrets;

/// <summary>A secret of a mount handed to the vault by <see cref="CliSecretMounts"/>: what the backend holds (in memory only) and what the server keeps beside it.</summary>
public sealed class CliSecretMountedEntry
{
    public required string Name { get; init; }
    public required string Type { get; init; }

    /// <summary>What is sealed for the type; null for a secret the backend no longer has.</summary>
    public string? Sealed { get; init; }

    public required List<string> FieldNames { get; init; }
    public CliSecretCertificateInfo? Certificate { get; init; }
    public CliSecretFileInfo? File { get; init; }
    public long Version { get; init; }
    public required string CreatedAt { get; init; }
    public required string UpdatedAt { get; init; }
    public required string RotatedAt { get; init; }
    public string? BackendExpiresAt { get; init; }
    public string? BackendDescription { get; init; }
    public required CliSecretMountMeta Meta { get; init; }
    public bool Missing { get; init; }
}

/// <summary>What the mount host tells the vault about a mount on every read.</summary>
public sealed record CliSecretMountStatus(bool Serving, bool Stale, bool Writable, bool ReadOnly, bool Versions);

/// <summary>What the vault asks of its mounts (see <see cref="CliSecretMounts"/>).</summary>
public interface ICliSecretMountHost
{
    string? MountAt(string name);
    IReadOnlyList<string> Overlapping(string path);
    IReadOnlyList<(string Id, string Path)> Paths();
    CliSecretMountStatus? Status(string id);
    Task PutSecretAsync(string id, string name, string type, string? value, JsonObject? fields);
    Task<bool> RemoveSecretAsync(string id, string name);
    Task SetMetaAsync(string name, CliSecretMountMeta? meta);
    CliSecretMountMeta? MetaOf(string name);
    Task<IReadOnlyList<CliSecretBackendVersion>> VersionsOfAsync(string id, string name);
    Task<CliSecretBackendItem?> VersionContentAsync(string id, string name, long version);
}

/// <summary>What <see cref="CliSecretMounts"/> is built from.</summary>
public sealed class CliSecretMountsOptions
{
    public required CliSecrets Secrets { get; init; }
    public required ICliSecretMountStore Store { get; init; }

    /// <summary>The backends installed now (plugins add theirs as they start).</summary>
    public required Func<IReadOnlyList<ICliSecretBackend>> Backends { get; init; }

    public required ILogger Logger { get; init; }
    public Func<long>? Clock { get; init; }

    /// <summary>A call to a backend that takes longer fails (default 10 seconds).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Tells the other copies a mount's configuration changed (<c>secrets:changed</c>, kind <c>mount</c>): the mount id and <c>created</c>, <c>updated</c> or <c>deleted</c>.</summary>
    public Action<string, string>? Publish { get; init; }

    /// <summary>Called when a mount's state changed (the health list and the notification): the info and the previous state.</summary>
    public Action<CliSecretMountInfo, string?>? OnState { get; init; }

    /// <summary>Starts a repeating timer (tests record the interval and never fire).</summary>
    public Func<TimeSpan, Func<Task>, IDisposable>? Timers { get; init; }
}

/// <summary>A mount as the API shows it: never a secret value.</summary>
public sealed class CliSecretMountInfo(JsonObject json)
{
    public JsonObject Json { get; } = json;
    public string Id => Json["id"]!.GetValue<string>();
    public string Path => Json["path"]!.GetValue<string>();
    public string Backend => Json["backend"]!.GetValue<string>();
    public string Origin => Json["origin"]!.GetValue<string>();
    public string State => Json["state"]!.GetValue<string>();
    public int Count => Json["count"]!.GetValue<int>();
    public int Skipped => Json["skipped"]!.GetValue<int>();
    public bool Writable => Json["writable"]!.GetValue<bool>();
    public bool ReadOnly => Json["readOnly"]!.GetValue<bool>();
    public long Version => Json["version"]!.GetValue<long>();
    public int RefreshSeconds => Json["refreshSeconds"]!.GetValue<int>();
    public string? LastError => Json["lastError"]?.GetValue<string>();
    public string? LastRefreshAt => Json["lastRefreshAt"]?.GetValue<string>();
    public string? Description => Json["description"]?.GetValue<string>();
    public JsonObject? LastTest => Json["lastTest"] as JsonObject;
}

/// <summary>The result of <see cref="CliSecretMounts.TestAsync(string)"/>.</summary>
public sealed record CliSecretMountTestResult(bool Ok, string? Message, string? ServerVersion, int? Secrets, long LatencyMs)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["ok"] = Ok };
        if (Message != null) o["message"] = Message;
        if (ServerVersion != null) o["serverVersion"] = ServerVersion;
        if (Secrets != null) o["secrets"] = Secrets;
        o["latencyMs"] = LatencyMs;
        return o;
    }
}

/// <summary>
/// The mounts of the vault (spec 1b.8): folders bound to external backends. A mount reads its backend's secrets into the memory of the vault at start and every
/// <c>refreshSeconds</c> (and on demand); what it holds is never written to a file. While the backend cannot be reached the last values are served, marked stale,
/// until <c>maxStaleSeconds</c> after the last good read. Its configuration lives in a store like the connections', its credentials as managed secrets.
/// </summary>
public sealed partial class CliSecretMounts : ICliSecretMountHost
{
    public const int DefaultRefreshSeconds = 300;
    public const int MinRefreshSeconds = 30;
    public const int MaxRefreshSeconds = 86_400;
    public const int DefaultMaxStaleSeconds = 86_400;
    public const int MinMaxStaleSeconds = 60;
    public const int MaxMaxStaleSeconds = 2_592_000;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentPattern();

    private sealed class Cached
    {
        public required string From { get; init; }
        public required CliSecretBackendItem Item { get; init; }
        public required SecretContent Content { get; init; }
        public required long FirstSeen { get; init; }
        public required long ChangedAt { get; init; }
    }

    private sealed class Runtime
    {
        public required CliSecretMountRecord Record { get; set; }
        public required string Origin { get; init; }

        /// <summary>Code and plugin mounts: the settings as given (a secret field as text or a <c>{ secretRef }</c>), kept in memory only.</summary>
        public JsonObject? External { get; init; }

        public ICliSecretBackendClient? Client { get; set; }
        public IDisposable? Timer { get; set; }
        public Task? Refreshing { get; set; }
        public long? AttemptAt { get; set; }
        public bool? AttemptOk { get; set; }
        public long? SuccessAt { get; set; }
        public string? Error { get; set; }
        public Dictionary<string, Cached> Cache { get; set; } = [];
        public int Skipped { get; set; }
        public string? Reported { get; set; }
    }

    private abstract record SecretOp(string Key);
    private sealed record SetOp(string Key, string Value) : SecretOp(Key);
    private sealed record RefOp(string Key, string Ref) : SecretOp(Key);
    private sealed record ClearOp(string Key) : SecretOp(Key);

    private readonly CliSecretMountsOptions _options;
    private readonly object _lock = new();
    private readonly Dictionary<string, Runtime> _runtimes = [];
    private readonly SemaphoreSlim _writes = new(1, 1);
    private Dictionary<string, CliSecretMountMeta> _meta = [];
    private long _lastStamp;
    private volatile bool _started;

    public CliSecretMounts(CliSecretMountsOptions options)
    {
        _options = options;
        options.Secrets.AttachMounts(this);
        options.Secrets.AddUsageProvider(SecretUsage);
        options.Secrets.AddRenameRewriter(RewriteSecretRefsAsync);
    }

    private long Now() => _options.Clock?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private string Stamp()
    {
        lock (_lock)
        {
            var t = Math.Max(Now(), _lastStamp + 1);
            _lastStamp = t;
            return CliSecretExpiry.Iso(t);
        }
    }

    private async Task<T> Write<T>(Func<Task<T>> fn)
    {
        await _writes.WaitAsync();
        try { return await fn(); }
        finally { _writes.Release(); }
    }

    private static readonly CliSecretMountMeta NoMeta = new([]);

    // Names

    public static string MountSecretName(string id, string key) => $"mount:{id}:{key}";

    private static bool Safe(Rune r) => r.Value < 128 && (char.IsAsciiLetterOrDigit((char)r.Value) || r.Value is '.' or '_' or '-');

    /// <summary>
    /// The vault name of a backend's secret (fixture <c>mountNames</c>): the backend's name is split on <c>/</c>, empty segments dropped, a character (a code point) outside
    /// <c>[A-Za-z0-9._-]</c> becomes <c>_</c>, <c>-</c>, <c>.</c> and <c>..</c> become <c>_</c>, a segment is cut to 64; the result sits under the mount's path. Null when nothing is left or the full name is not a valid secret name.
    /// </summary>
    public static string? MountedName(string mountPath, string from)
    {
        var segments = new List<string>();
        foreach (var raw in from.Split('/'))
        {
            if (raw.Length == 0) continue;
            var seg = new StringBuilder();
            foreach (var r in raw.EnumerateRunes()) seg.Append(Safe(r) ? (char)r.Value : '_');
            var text = seg.ToString();
            if (text is "-" or "." or "..") text = "_";
            segments.Add(text.Length > 64 ? text[..64] : text);
        }
        if (segments.Count == 0) return null;
        var full = $"{mountPath}/{string.Join('/', segments)}";
        return CliSecretConstants.IsValidName(full) ? full : null;
    }

    /// <summary>The names a backend lists, mapped: the first of two that give the same vault name (backend names in code unit order) is kept.</summary>
    public static (List<(string Name, string From)> Kept, List<string> Skipped) MapMountedNames(string mountPath, IEnumerable<string> names)
    {
        var kept = new List<(string, string)>();
        var skipped = new List<string>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var from in names.OrderBy(n => n, StringComparer.Ordinal))
        {
            var name = MountedName(mountPath, from);
            if (name == null || !taken.Add(name)) { skipped.Add(from); continue; }
            kept.Add((name, from));
        }
        return (kept, skipped);
    }

    /// <summary>Why a path cannot be a mount's, or null: 1 to 7 segments of a name (a secret needs at least one more), at most 150 characters.</summary>
    public static string? MountPathProblem(string? path)
    {
        const string message = "a mount path is a folder of 1 to 7 segments of letters, digits and _ . - (at most 64 characters each)";
        if (string.IsNullOrEmpty(path) || path.Length > 150) return message;
        var parts = path.Split('/');
        if (parts.Length > 7 || !parts.All(p => SegmentPattern().IsMatch(p) && p != "-" && p != "." && p != "..")) return message;
        return null;
    }

    // Life cycle

    /// <summary>Loads the stored mounts and reads each of them once (a backend that cannot be reached leaves its mount in error; the server still starts).</summary>
    public async Task StartAsync()
    {
        _started = true;
        var doc = await _options.Store.LoadAsync();
        _meta = doc.Meta.ToDictionary(p => p.Key, p => p.Value);
        foreach (var record in doc.Items) Add(record, "stored", null);
        Runtime[] stored;
        lock (_lock) stored = [.. _runtimes.Values.Where(r => r.Origin == "stored")];
        await Task.WhenAll(stored.Select(r => RefreshRuntimeAsync(r).ContinueWith(_ => { })));
    }

    /// <summary>Stops the timers; what the mounts hold stays served until its age runs out.</summary>
    public void Stop()
    {
        lock (_lock)
            foreach (var rt in _runtimes.Values) Unschedule(rt);
    }

    /// <summary>Reads the store again (a change by another copy) and what it holds that this copy lacks.</summary>
    public async Task ReloadAsync()
    {
        var doc = await _options.Store.LoadAsync();
        _meta = doc.Meta.ToDictionary(p => p.Key, p => p.Value);
        var seen = new HashSet<string>();
        foreach (var record in doc.Items)
        {
            seen.Add(record.Id);
            Runtime? rt;
            lock (_lock) _runtimes.TryGetValue(record.Id, out rt);
            if (rt is { Origin: "stored" } && rt.Record.Version == record.Version) continue;
            if (rt != null) Drop(rt, false);
            var added = Add(record, "stored", null);
            _ = RefreshRuntimeAsync(added).ContinueWith(_ => { });
        }
        Runtime[] gone;
        lock (_lock) gone = [.. _runtimes.Values.Where(r => r.Origin == "stored" && !seen.Contains(r.Record.Id))];
        foreach (var rt in gone) Drop(rt, true);
    }

    /// <summary>A backend was added (a plugin started): the mounts that waited for it read now.</summary>
    public async Task BackendsChangedAsync()
    {
        Runtime[] waiting;
        lock (_lock) waiting = [.. _runtimes.Values.Where(r => r.AttemptOk == false || r.AttemptAt == null)];
        await Task.WhenAll(waiting.Select(r => RefreshRuntimeAsync(r).ContinueWith(_ => { })));
    }

    private Runtime Add(CliSecretMountRecord record, string origin, JsonObject? external)
    {
        var rt = new Runtime { Record = record, Origin = origin, External = external };
        lock (_lock) _runtimes[record.Id] = rt;
        Schedule(rt);
        return rt;
    }

    private void Schedule(Runtime rt)
    {
        Unschedule(rt);
        if (!_started) return;
        var every = TimeSpan.FromSeconds(rt.Record.RefreshSeconds);
        Func<Task> tick = async () => { try { await RefreshRuntimeAsync(rt); } catch { /* the state says what happened */ } };
        rt.Timer = _options.Timers != null ? _options.Timers(every, tick) : new RepeatingTimer(every, tick);
    }

    private sealed class RepeatingTimer : IDisposable
    {
        private readonly Timer _timer;

        public RepeatingTimer(TimeSpan every, Func<Task> tick) => _timer = new Timer(_ => _ = tick(), null, every, every);

        public void Dispose() => _timer.Dispose();
    }

    private static void Unschedule(Runtime rt)
    {
        rt.Timer?.Dispose();
        rt.Timer = null;
    }

    private void Drop(Runtime rt, bool forget)
    {
        Unschedule(rt);
        DisposeClient(rt);
        lock (_lock) _runtimes.Remove(rt.Record.Id);
        if (forget) _options.Secrets.ClearMounted(rt.Record.Id);
    }

    private static void DisposeClient(Runtime rt)
    {
        var client = rt.Client;
        rt.Client = null;
        try { client?.Dispose(); }
        catch { /* a client that fails to close is gone anyway */ }
    }

    // Reading the backend

    private ICliSecretBackend? BackendOf(string id) => _options.Backends().FirstOrDefault(b => b.Id == id);

    /// <summary>The settings of a mount as the backend takes them: defaults filled, the secret fields resolved from their managed secrets or references.</summary>
    private (Dictionary<string, JsonNode?> Settings, List<string> SecretValues) SettingsOf(Runtime rt, ICliSecretBackend backend)
    {
        var settings = new Dictionary<string, JsonNode?>();
        var secretValues = new List<string>();
        foreach (var f in backend.Settings)
        {
            if (f.Type == CliConfigEntryTypes.Secret)
            {
                string? value = null;
                if (rt.External != null)
                {
                    var raw = rt.External[f.Key];
                    value = CliConfigValues.IsSecretRef(raw) ? _options.Secrets.Get(raw!["secretRef"]!.GetValue<string>()) : raw is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
                }
                else if (rt.Record.Secrets.ContainsKey(f.Key))
                    value = _options.Secrets.Get(rt.Record.SecretRefOf(f.Key) ?? MountSecretName(rt.Record.Id, f.Key));
                if (value != null)
                {
                    settings[f.Key] = value;
                    secretValues.Add(value);
                }
                continue;
            }
            var given = rt.External != null ? rt.External[f.Key] : rt.Record.Settings[f.Key];
            var chosen = given != null && !CliConfigValues.IsSecretRef(given) ? given : f.Default;
            if (chosen != null) settings[f.Key] = chosen.DeepClone();
        }
        return (settings, secretValues);
    }

    private ICliSecretBackendClient ClientOf(Runtime rt, ICliSecretBackend backend)
    {
        var (settings, _) = SettingsOf(rt, backend);
        return rt.Client ??= backend.Connect(settings, new CliSecretBackendContext { Mount = rt.Record.Id, ReadOnly = rt.Record.ReadOnly, Timeout = _options.Timeout, Logger = new LogAdapter(_options.Logger) });
    }

    private sealed class LogAdapter(ILogger logger) : ICliSecretBackendLogger
    {
        public void Debug(string message) => logger.LogDebug("{Message}", CliLogSafe.Scrub(message));
        public void Info(string message) => logger.LogInformation("{Message}", CliLogSafe.Scrub(message));
        public void Warn(string message) => logger.LogWarning("{Message}", CliLogSafe.Scrub(message));
    }

    private List<string> SecretValuesOf(Runtime rt) => BackendOf(rt.Record.Backend) is { } backend ? SettingsOf(rt, backend).SecretValues : [];

    private string Scrub(Runtime rt, Exception err)
    {
        var raw = err is AggregateException { InnerException: { } inner } ? inner.Message : err.Message;
        var text = CliConnectionTesting.ScrubMessage(string.IsNullOrEmpty(raw) ? "the backend did not answer" : raw, SecretValuesOf(rt));
        return text.Length > 500 ? text[..500] : text;
    }

    private async Task<T> Timed<T>(Func<CancellationToken, Task<T>> call, string what)
    {
        using var cts = new CancellationTokenSource(_options.Timeout);
        var task = call(cts.Token);
        try { return await task.WaitAsync(_options.Timeout); }
        catch (TimeoutException) { throw new TimeoutException($"{what} timed out after {(long)_options.Timeout.TotalMilliseconds} ms"); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { throw new TimeoutException($"{what} timed out after {(long)_options.Timeout.TotalMilliseconds} ms"); }
    }

    private Task Timed(Func<CancellationToken, Task> call, string what) => Timed<bool>(async ct => { await call(ct); return true; }, what);

    /// <summary>Checks and builds what the vault holds of an item; null when it cannot be one.</summary>
    private static SecretContent? ContentOf(CliSecretBackendItem item)
    {
        var type = item.Type ?? (item.Fields != null ? CliSecretTypes.KeyValue : CliSecretTypes.Text);
        try { return CliSecretTypeContent.Build(type, type == CliSecretTypes.Text ? new JsonObject { ["value"] = item.Value ?? "" } : (item.Fields?.DeepClone() as JsonObject ?? [])); }
        catch { return null; }
    }

    private Task RefreshRuntimeAsync(Runtime rt)
    {
        lock (_lock)
        {
            if (rt.Refreshing != null) return rt.Refreshing;
            var run = AttemptAsync(rt).ContinueWith(_ =>
            {
                lock (_lock) rt.Refreshing = null;
            }, TaskScheduler.Default);
            rt.Refreshing = run;
            return run;
        }
    }

    private async Task AttemptAsync(Runtime rt)
    {
        try
        {
            var backend = BackendOf(rt.Record.Backend) ?? throw new InvalidOperationException($"the backend {rt.Record.Backend} is not installed");
            var client = ClientOf(rt, backend);
            var listed = await Timed(ct => client.ListAsync("", ct), "listing the secrets");
            var (kept, skipped) = MapMountedNames(rt.Record.Path, listed.Select(i => i.Name));
            var byFrom = new Dictionary<string, CliSecretBackendItem>(StringComparer.Ordinal);
            foreach (var i in listed) byFrom.TryAdd(i.Name, i);
            var next = new Dictionary<string, Cached>();
            var bad = 0;
            var now = Now();
            var previous = rt.Cache;
            for (var at = 0; at < kept.Count; at += 8)
            {
                var batch = kept.Skip(at).Take(8).ToList();
                var results = await Task.WhenAll(batch.Select(async k =>
                {
                    var item = byFrom[k.From];
                    if (item.Value == null && item.Fields == null) item = await Timed(ct => client.GetAsync(k.From, ct), $"reading {k.From}") ?? item;
                    return (k.Name, k.From, Item: item, Content: ContentOf(item));
                }));
                foreach (var (name, from, item, content) in results)
                {
                    if (content == null) { bad++; continue; }
                    previous.TryGetValue(name, out var prev);
                    next[name] = new Cached { From = from, Item = item, Content = content, FirstSeen = prev?.FirstSeen ?? now, ChangedAt = prev != null && prev.Content.Sealed == content.Sealed ? prev.ChangedAt : now };
                }
            }
            rt.Cache = next;
            rt.Skipped = skipped.Count + bad;
            rt.SuccessAt = Now();
            rt.AttemptOk = true;
            rt.Error = null;
        }
        catch (Exception err)
        {
            rt.AttemptOk = false;
            rt.Error = Scrub(rt, err);
            // A client that failed may hold a dead session: the next try connects again
            DisposeClient(rt);
            _options.Logger.LogWarning("secrets: the mount {Mount} could not be read: {Error}", rt.Record.Id, rt.Error);
        }
        rt.AttemptAt = Now();
        Sync(rt);
        Report(rt);
    }

    /// <summary>Hands what the mount holds to the vault.</summary>
    private void Sync(Runtime rt)
    {
        var path = rt.Record.Path;
        var entries = new List<CliSecretMountedEntry>();
        var meta = _meta;
        foreach (var (name, c) in rt.Cache)
        {
            var m = meta.GetValueOrDefault(name) ?? NoMeta;
            entries.Add(new CliSecretMountedEntry
            {
                Name = name, Type = c.Content.Type, Sealed = c.Content.Sealed, FieldNames = c.Content.FieldNames, Certificate = c.Content.Certificate, File = c.Content.File,
                Version = c.Item.Version ?? 1, CreatedAt = c.Item.CreatedAt ?? CliSecretExpiry.Iso(c.FirstSeen), UpdatedAt = c.Item.UpdatedAt ?? CliSecretExpiry.Iso(c.ChangedAt),
                RotatedAt = c.Item.UpdatedAt ?? CliSecretExpiry.Iso(c.ChangedAt),
                BackendExpiresAt = string.IsNullOrEmpty(c.Item.ExpiresAt) ? null : c.Item.ExpiresAt, BackendDescription = string.IsNullOrEmpty(c.Item.Description) ? null : c.Item.Description, Meta = m,
            });
        }
        // Local metadata of a secret the backend no longer has: kept, listed as missing
        if (rt.SuccessAt is { } successAt)
            foreach (var (name, m) in meta)
                if (name.StartsWith(path + "/", StringComparison.Ordinal) && !rt.Cache.ContainsKey(name))
                {
                    var at = CliSecretExpiry.Iso(successAt);
                    entries.Add(new CliSecretMountedEntry { Name = name, Type = CliSecretTypes.Text, FieldNames = [], Version = 1, CreatedAt = at, UpdatedAt = at, RotatedAt = at, Meta = m, Missing = true });
                }
        _options.Secrets.SetMounted(rt.Record.Id, entries);
    }

    private void Report(Runtime rt)
    {
        var info = InfoOf(rt);
        var previous = rt.Reported;
        if (previous == info.State) return;
        rt.Reported = info.State;
        try { _options.OnState?.Invoke(info, previous); }
        catch (Exception err) { _options.Logger.LogWarning("secrets: a mount state listener failed: {Error}", err.Message); }
    }

    // State

    private (string State, bool Serving, bool Stale) StateOf(Runtime rt)
    {
        if (rt.SuccessAt is not { } successAt) return (rt.AttemptAt == null ? CliSecretMountStates.Pending : CliSecretMountStates.Error, false, false);
        var tooOld = Now() - successAt > rt.Record.MaxStaleSeconds * 1000L;
        if (tooOld) return (CliSecretMountStates.Error, false, true);
        if (rt.AttemptOk == false) return (CliSecretMountStates.Stale, true, true);
        return (CliSecretMountStates.Ok, true, false);
    }

    private bool WritableOf(Runtime rt) => !rt.Record.ReadOnly && BackendOf(rt.Record.Backend)?.Capabilities.Write == true;

    // The vault's side (ICliSecretMountHost)

    /// <summary>The mount a name sits in (or is the path of).</summary>
    public string? MountAt(string name)
    {
        lock (_lock)
            foreach (var rt in _runtimes.Values)
                if (name == rt.Record.Path || name.StartsWith(rt.Record.Path + "/", StringComparison.Ordinal)) return rt.Record.Id;
        return null;
    }

    /// <summary>The mounts whose path is <paramref name="path"/>, inside it or above it.</summary>
    public IReadOnlyList<string> Overlapping(string path)
    {
        lock (_lock)
            return [.. _runtimes.Values.Where(r => r.Record.Path == path || r.Record.Path.StartsWith(path + "/", StringComparison.Ordinal) || path.StartsWith(r.Record.Path + "/", StringComparison.Ordinal)).Select(r => r.Record.Id)];
    }

    public IReadOnlyList<(string Id, string Path)> Paths()
    {
        lock (_lock) return [.. _runtimes.Values.Select(r => (r.Record.Id, r.Record.Path))];
    }

    /// <summary>What the vault needs to know of a mount on every read.</summary>
    public CliSecretMountStatus? Status(string id)
    {
        Runtime? rt;
        lock (_lock) _runtimes.TryGetValue(id, out rt);
        if (rt == null) return null;
        var s = StateOf(rt);
        var caps = BackendOf(rt.Record.Backend)?.Capabilities;
        var writable = WritableOf(rt);
        return new CliSecretMountStatus(s.Serving, s.Stale, writable, !writable, caps?.Versions == true);
    }

    private Runtime RuntimeOf(string id)
    {
        lock (_lock)
            return _runtimes.TryGetValue(id, out var rt) ? rt : throw new CliSecretMountException("not_found", $"there is no mount {id}");
    }

    private ICliSecretBackendClient ClientForWrite(Runtime rt)
    {
        var backend = BackendOf(rt.Record.Backend) ?? throw new CliSecretException("backend", $"the backend {rt.Record.Backend} is not installed");
        return ClientOf(rt, backend);
    }

    private CliSecretException Refusal(Runtime rt, string what)
    {
        var backend = BackendOf(rt.Record.Backend);
        var why = rt.Record.ReadOnly ? $"the mount {rt.Record.Id} is read-only" : backend == null ? $"the backend {rt.Record.Backend} is not installed" : $"{backend.Title} cannot {what} here";
        return new CliSecretException("mounted", $"{why}: change it in the backend");
    }

    private CliSecretException BackendError(Runtime rt, Exception err) => new("backend", Scrub(rt, err));

    /// <summary>Writes a secret to the backend (a new one or a new value) and takes the answer into the cache.</summary>
    public async Task PutSecretAsync(string id, string name, string type, string? value, JsonObject? fields)
    {
        var rt = RuntimeOf(id);
        if (!WritableOf(rt)) throw Refusal(rt, "write");
        var from = rt.Cache.TryGetValue(name, out var existing) ? existing.From : name[(rt.Record.Path.Length + 1)..];
        if (from.Length == 0 || name == rt.Record.Path) throw new CliSecretValueException($"{name} is the mount itself: a secret has a name below it");
        try
        {
            var client = ClientForWrite(rt);
            var item = new CliSecretBackendItem { Name = from, Type = type, Value = value, Fields = fields?.DeepClone() as JsonObject };
            try { await Timed(ct => client.PutAsync(from, item, ct), $"writing {from}"); }
            catch (NotSupportedException) { throw Refusal(rt, "write"); }
            CliSecretBackendItem? written = null;
            try { written = await Timed(ct => client.GetAsync(from, ct), $"reading {from}"); }
            catch { /* the write went through: what the backend answers is only the confirmation */ }
            var kept = written ?? new CliSecretBackendItem { Name = from, Type = type, Value = value, Fields = fields?.DeepClone() as JsonObject, Version = (existing?.Item.Version ?? 0) + 1 };
            var built = ContentOf(kept) ?? throw new InvalidOperationException("the backend answered with a secret the vault cannot hold");
            var now = Now();
            var next = new Dictionary<string, Cached>(rt.Cache)
            {
                [name] = new Cached { From = from, Item = kept, Content = built, FirstSeen = existing?.FirstSeen ?? now, ChangedAt = now },
            };
            rt.Cache = next;
        }
        catch (CliSecretException) { throw; }
        catch (Exception err) { throw BackendError(rt, err); }
        Sync(rt);
    }

    /// <summary>Deletes a secret in the backend; a secret the backend no longer has (listed as missing) only loses its local metadata.</summary>
    public async Task<bool> RemoveSecretAsync(string id, string name)
    {
        var rt = RuntimeOf(id);
        if (rt.Cache.TryGetValue(name, out var cached))
        {
            if (!WritableOf(rt)) throw Refusal(rt, "delete");
            try
            {
                var client = ClientForWrite(rt);
                try { await Timed(ct => client.DeleteAsync(cached.From, ct), $"deleting {cached.From}"); }
                catch (NotSupportedException) { throw Refusal(rt, "delete"); }
            }
            catch (CliSecretException) { throw; }
            catch (Exception err) { throw BackendError(rt, err); }
            var next = new Dictionary<string, Cached>(rt.Cache);
            next.Remove(name);
            rt.Cache = next;
        }
        else if (!_meta.ContainsKey(name)) return false;
        await SetMetaAsync(name, null);
        Sync(rt);
        return true;
    }

    /// <summary>Keeps the dates and the description of a mounted secret here (never in the backend). Null removes them all.</summary>
    public async Task SetMetaAsync(string name, CliSecretMountMeta? meta)
    {
        var clean = meta == null ? null : new CliSecretMountMeta(new JsonObject(meta.Json.Where(p => p.Value != null).Select(p => KeyValuePair.Create<string, JsonNode?>(p.Key, p.Value!.DeepClone()))));
        var keep = clean is { IsEmpty: false };
        await _options.Store.PutMetaAsync(name, keep ? clean : null);
        var copy = new Dictionary<string, CliSecretMountMeta>(_meta);
        if (keep) copy[name] = clean!;
        else copy.Remove(name);
        _meta = copy;
        if (MountAt(name) is { } id)
        {
            Runtime? rt;
            lock (_lock) _runtimes.TryGetValue(id, out rt);
            if (rt != null) Sync(rt);
        }
    }

    public CliSecretMountMeta? MetaOf(string name) => _meta.GetValueOrDefault(name);

    /// <summary>The versions the backend keeps (a backend that keeps none is a 409 for the caller: see <see cref="Status"/>).</summary>
    public async Task<IReadOnlyList<CliSecretBackendVersion>> VersionsOfAsync(string id, string name)
    {
        var rt = RuntimeOf(id);
        var client = ClientForWrite(rt);
        if (!rt.Cache.TryGetValue(name, out var cached)) throw Refusal(rt, "list versions");
        try { return await Timed(ct => client.VersionsAsync(cached.From, ct), "listing versions"); }
        catch (NotSupportedException) { throw Refusal(rt, "list versions"); }
        catch (Exception err) { throw BackendError(rt, err); }
    }

    public async Task<CliSecretBackendItem?> VersionContentAsync(string id, string name, long version)
    {
        var rt = RuntimeOf(id);
        var client = ClientForWrite(rt);
        if (!rt.Cache.TryGetValue(name, out var cached)) throw Refusal(rt, "read a version");
        try { return await Timed(ct => client.GetVersionAsync(cached.From, version, ct), $"reading version {version}"); }
        catch (NotSupportedException) { throw Refusal(rt, "read a version"); }
        catch (Exception err) { throw BackendError(rt, err); }
    }

    // Configuration

    public IReadOnlyList<ICliSecretBackend> Backends() => _options.Backends();

    private CliSecretMountInfo InfoOf(Runtime rt)
    {
        var backend = BackendOf(rt.Record.Backend);
        var s = StateOf(rt);
        var r = rt.Record;
        var secrets = new JsonObject();
        var settings = new JsonObject();
        foreach (var f in backend?.Settings ?? [])
        {
            if (f.Type != CliConfigEntryTypes.Secret) continue;
            if (rt.External != null)
            {
                var o = new JsonObject { ["isSet"] = !CliConfigValues.IsEmpty(rt.External[f.Key]) };
                if (CliConfigValues.IsSecretRef(rt.External[f.Key])) o["secretRef"] = rt.External[f.Key]!["secretRef"]!.GetValue<string>();
                secrets[f.Key] = o;
            }
            else
            {
                var o = new JsonObject { ["isSet"] = r.Secrets.ContainsKey(f.Key) };
                if (r.SecretRefOf(f.Key) is { } sr) o["secretRef"] = sr;
                secrets[f.Key] = o;
            }
        }
        foreach (var f in backend?.Settings ?? [])
        {
            if (f.Type == CliConfigEntryTypes.Secret) continue;
            var given = rt.External != null ? rt.External[f.Key] : r.Settings[f.Key];
            settings[f.Key] = (given ?? f.Default)?.DeepClone();
        }
        var o2 = new JsonObject { ["id"] = r.Id, ["path"] = r.Path, ["backend"] = r.Backend };
        if (backend != null) o2["backendTitle"] = backend.Title;
        if (!string.IsNullOrEmpty(r.Description)) o2["description"] = r.Description;
        o2["origin"] = rt.Origin;
        o2["settings"] = settings;
        o2["secrets"] = secrets;
        o2["refreshSeconds"] = r.RefreshSeconds;
        o2["maxStaleSeconds"] = r.MaxStaleSeconds;
        o2["writable"] = WritableOf(rt);
        o2["readOnly"] = r.ReadOnly;
        o2["state"] = s.State;
        if (rt.SuccessAt is { } sa) o2["lastRefreshAt"] = CliSecretExpiry.Iso(sa);
        if (rt.AttemptAt is { } at) o2["lastAttemptAt"] = CliSecretExpiry.Iso(at);
        if (!string.IsNullOrEmpty(rt.Error) && rt.AttemptOk == false) o2["lastError"] = rt.Error;
        o2["count"] = rt.Cache.Count;
        o2["skipped"] = rt.Skipped;
        o2["capabilities"] = (backend?.Capabilities ?? new CliSecretBackendCapabilities(false, false, false)).ToJson();
        o2["version"] = r.Version;
        o2["createdAt"] = r.CreatedAt;
        o2["updatedAt"] = r.UpdatedAt;
        if (r.LastTest != null) o2["lastTest"] = r.LastTest.DeepClone();
        return new CliSecretMountInfo(o2);
    }

    public CliSecretMountInfo? Get(string id)
    {
        Runtime? rt;
        lock (_lock) _runtimes.TryGetValue(id, out rt);
        return rt == null ? null : InfoOf(rt);
    }

    public (List<CliSecretMountInfo> Items, int Total) List(int? page = null, int? size = null, string? q = null)
    {
        Runtime[] all;
        lock (_lock) all = [.. _runtimes.Values];
        var needle = q?.ToLowerInvariant();
        var items = all.Select(InfoOf)
            .Where(m => needle == null || m.Id.ToLowerInvariant().Contains(needle) || m.Path.ToLowerInvariant().Contains(needle) || (m.Description ?? "").ToLowerInvariant().Contains(needle))
            .OrderBy(m => m.Path, StringComparer.Ordinal).ToList();
        if (page == null && size == null) return (items, items.Count);
        var s = size ?? 20;
        var p = page ?? 1;
        return ([.. items.Skip((p - 1) * s).Take(s)], items.Count);
    }

    /// <summary>The page header's view: id, path, backend, state and count.</summary>
    public JsonArray Summaries()
    {
        Runtime[] all;
        lock (_lock) all = [.. _runtimes.Values];
        var array = new JsonArray();
        foreach (var rt in all)
        {
            var i = InfoOf(rt);
            var o = new JsonObject { ["id"] = i.Id, ["path"] = i.Path, ["backend"] = i.Backend, ["state"] = i.State, ["count"] = i.Count };
            if (StateOf(rt).Stale) o["stale"] = true;
            if (i.LastRefreshAt != null) o["lastRefreshAt"] = i.LastRefreshAt;
            array.Add(o);
        }
        return array;
    }

    /// <summary>The mounts that point at a shared secret (the vault's usage of it).</summary>
    public IReadOnlyList<CliSecretUse> SecretUsage(string secretName)
    {
        var uses = new List<CliSecretUse>();
        Runtime[] all;
        lock (_lock) all = [.. _runtimes.Values];
        foreach (var rt in all)
        {
            var holds = rt.Record.Secrets.Select(p => p.Key).Any(k => rt.Record.SecretRefOf(k) == secretName)
                || (rt.External?.Any(p => CliConfigValues.IsSecretRef(p.Value) && p.Value!["secretRef"]!.GetValue<string>() == secretName) ?? false);
            if (holds) uses.Add(new CliSecretUse("mount", Mount: rt.Record.Id));
        }
        return uses;
    }

    private static CliSecretMountException Invalid(Dictionary<string, string> fields)
    {
        var message = string.Join("; ", fields.Select(p => $"{p.Key} {p.Value}"));
        return new CliSecretMountException("invalid", message.Length > 0 ? message : "invalid mount", fields);
    }

    private string? RefProblem(string name)
    {
        if (name.Contains('@')) return $"there is no secret {name}";
        var info = _options.Secrets.DescribeSync(name);
        if (info == null) return $"there is no secret {name}";
        if (info.Managed) return $"{name} is managed by the server and cannot be used by a mount";
        if (info.Mount != null) return $"{name} is itself in a mount";
        if (info.Owner != null) return $"{name} belongs to the plugin {info.Owner}";
        if (!info.Readable) return $"{name} cannot be read with this server's keys";
        return null;
    }

    private static string Text(JsonNode? v) => v is JsonValue jv ? (jv.TryGetValue<string>(out var s) ? s : jv.ToString()) : "";

    private static bool IsString(JsonNode? v) => v is JsonValue jv && jv.TryGetValue<string>(out _);

    /// <summary>Applies a patch to the settings of a mount and checks the result.</summary>
    private (JsonObject Settings, JsonObject Secrets, List<SecretOp> Ops) Plan(ICliSecretBackend backend, CliSecretMountRecord? existing, JsonObject? patch)
    {
        var errors = new Dictionary<string, string>();
        var settings = (JsonObject)(existing?.Settings.DeepClone() ?? new JsonObject());
        var secrets = (JsonObject)(existing?.Secrets.DeepClone() ?? new JsonObject());
        var ops = new List<SecretOp>();
        foreach (var (key, raw) in patch ?? [])
        {
            var f = backend.Settings.FirstOrDefault(x => x.Key == key);
            if (f == null) { errors[key] = "unknown field"; continue; }
            if (f.Type == CliConfigEntryTypes.Secret)
            {
                if (raw == null || (IsString(raw) && Text(raw) == ""))
                {
                    secrets.Remove(key);
                    ops.Add(new ClearOp(key));
                }
                else if (IsString(raw))
                {
                    var problem = CliConfigValues.Validate(f.Type, f.Validation, f.Default, raw);
                    if (problem != null) errors[key] = problem;
                    else
                    {
                        secrets[key] = new JsonObject();
                        ops.Add(new SetOp(key, Text(raw)));
                    }
                }
                else if (CliConfigValues.IsSecretRef(raw))
                {
                    var reference = raw!["secretRef"]!.GetValue<string>();
                    var problem = RefProblem(reference);
                    if (problem != null) errors[key] = problem;
                    else
                    {
                        secrets[key] = new JsonObject { ["secretRef"] = reference };
                        ops.Add(new RefOp(key, reference));
                    }
                }
                else errors[key] = "must be text or { \"secretRef\": \"<name>\" }";
                continue;
            }
            if (raw == null || (IsString(raw) && Text(raw) == "")) { settings.Remove(key); continue; }
            if (CliConfigValues.IsSecretRef(raw)) { errors[key] = "is not a secret field"; continue; }
            var p = CliConfigValues.Validate(f.Type, f.Validation, f.Default, raw);
            if (p != null) errors[key] = p;
            else settings[key] = raw.DeepClone();
        }
        // Credentials go where the address says: a changed address does not take the stored credentials along
        if (existing != null)
            foreach (var key in CliSecretReferenceRules.SecretsToEnterAgain(backend.Settings, existing.Settings, [.. existing.Secrets.Select(p => p.Key)], settings, patch ?? []))
                errors[key] = CliSecretReferenceRules.EndpointChanged;
        foreach (var f in backend.Settings)
        {
            if (errors.ContainsKey(f.Key) || f.Validation?.Required != true) continue;
            var set = f.Type == CliConfigEntryTypes.Secret ? secrets.ContainsKey(f.Key) : !CliConfigValues.IsEmpty(settings[f.Key]) || !CliConfigValues.IsEmpty(f.Default);
            if (!set) errors[f.Key] = "is required";
        }
        if (errors.Count > 0) throw Invalid(errors);
        return (settings, secrets, ops);
    }

    private async Task<Func<Task>> ApplyOpsAsync(string id, List<SecretOp> ops)
    {
        var vault = _options.Secrets;
        var written = new List<string>();
        async Task Undo()
        {
            foreach (var name in written)
            {
                try { await vault.DeleteAsync(name); }
                catch { /* best effort */ }
            }
        }
        try
        {
            foreach (var op in ops)
            {
                var name = MountSecretName(id, op.Key);
                if (op is SetOp set)
                {
                    await vault.SetAsync(name, set.Value, CliSecretSetOptions.OwnedBy(null, $"Mount {id}: {op.Key}", true));
                    written.Add(name);
                }
                else if (vault.DescribeSync(name) != null) await vault.DeleteAsync(name);
            }
        }
        catch
        {
            await Undo();
            throw;
        }
        return Undo;
    }

    private static int? WholeOf(JsonNode? v)
    {
        if (v is JsonValue jv && jv.TryGetValue<double>(out var d) && d == Math.Floor(d) && Math.Abs(d) < int.MaxValue) return (int)d;
        return null;
    }

    private (int RefreshSeconds, int MaxStaleSeconds) Limits(JsonObject input, CliSecretMountRecord? existing)
    {
        var errors = new Dictionary<string, string>();
        int Whole(string key, int min, int max, int fallback)
        {
            if (!input.ContainsKey(key) || input[key] == null && !input.ContainsKey(key)) return fallback;
            var v = input[key];
            if (WholeOf(v) is not { } n || n < min || n > max)
            {
                errors[key] = $"is a whole number of seconds from {min} to {max}";
                return fallback;
            }
            return n;
        }
        var refresh = Whole("refreshSeconds", MinRefreshSeconds, MaxRefreshSeconds, existing?.RefreshSeconds ?? DefaultRefreshSeconds);
        var stale = Whole("maxStaleSeconds", MinMaxStaleSeconds, MaxMaxStaleSeconds, existing?.MaxStaleSeconds ?? DefaultMaxStaleSeconds);
        if (!errors.ContainsKey("maxStaleSeconds") && stale < refresh) errors["maxStaleSeconds"] = "cannot be shorter than refreshSeconds";
        if (errors.Count > 0) throw Invalid(errors);
        return (refresh, stale);
    }

    private void CheckPath(string path, string? ownId = null)
    {
        var problem = MountPathProblem(path);
        if (problem != null) throw Invalid(new Dictionary<string, string> { ["path"] = problem });
        lock (_lock)
            foreach (var rt in _runtimes.Values)
            {
                if (rt.Record.Id == ownId) continue;
                var other = rt.Record.Path;
                if (other == path || other.StartsWith(path + "/", StringComparison.Ordinal) || path.StartsWith(other + "/", StringComparison.Ordinal))
                    throw new CliSecretMountException("overlaps", $"the path {path} overlaps the mount {rt.Record.Id} ({other}): mounts do not nest");
            }
        var builtin = _options.Secrets.ListSync().Any(i => i.Environment == null && i.Mount == null && (i.Name == path || i.Name.StartsWith(path + "/", StringComparison.Ordinal)));
        if (builtin) throw new CliSecretMountException("not_empty", $"the folder {path} already holds secrets of the vault: move them away first");
    }

    private static string IdOf(JsonObject input)
    {
        var id = IsString(input["id"]) ? Text(input["id"]) : Text(input["path"]).Replace('/', '-');
        if (id == "test" || !IdPattern().IsMatch(id))
            throw Invalid(new Dictionary<string, string> { ["id"] = id == "test" ? "is reserved (a route)" : "is letters, digits and _ . - (1 to 64 characters, starting with a letter or digit)" });
        return id;
    }

    /// <summary>
    /// Makes a mount: <c>id</c>, <c>path</c>, <c>backend</c>, <c>description</c>, <c>settings</c> (a secret field as text or a <c>{ secretRef }</c>), <c>refreshSeconds</c>, <c>maxStaleSeconds</c>, <c>readOnly</c>.
    /// <paramref name="deferFirstRefresh"/> makes it without reading its secrets yet (the first refresh is then the next one).
    /// </summary>
    public async Task<CliSecretMountInfo> CreateAsync(JsonObject input, bool deferFirstRefresh = false)
    {
        var created = await Write(async () =>
        {
            if (input == null) throw Invalid(new Dictionary<string, string> { ["body"] = "must be an object" });
            var path = input["path"];
            var pathProblem = IsString(path) ? MountPathProblem(Text(path)) : MountPathProblem(null);
            if (pathProblem != null) throw Invalid(new Dictionary<string, string> { ["path"] = pathProblem });
            var id = IdOf(input);
            lock (_lock)
                if (_runtimes.ContainsKey(id)) throw new CliSecretMountException("exists", $"there is already a mount {id}");
            var backend = BackendOf(Text(input["backend"])) ?? throw Invalid(new Dictionary<string, string> { ["backend"] = $"unknown backend {Text(input["backend"])}" });
            CheckPath(Text(path));
            var limits = Limits(input, null);
            if (input["readOnly"] != null && !(input["readOnly"] is JsonValue ro && ro.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) throw Invalid(new Dictionary<string, string> { ["readOnly"] = "must be true or false" });
            if (input["description"] != null && !IsString(input["description"])) throw Invalid(new Dictionary<string, string> { ["description"] = "must be text" });
            var plan = Plan(backend, null, input["settings"] as JsonObject);
            var now = Stamp();
            var json = new JsonObject { ["id"] = id, ["path"] = Text(path), ["backend"] = backend.Id };
            if (Text(input["description"]) is { Length: > 0 } d) json["description"] = d;
            json["settings"] = plan.Settings;
            json["secrets"] = plan.Secrets;
            json["refreshSeconds"] = limits.RefreshSeconds;
            json["maxStaleSeconds"] = limits.MaxStaleSeconds;
            json["readOnly"] = input["readOnly"] is JsonValue r && r.GetValueKind() == System.Text.Json.JsonValueKind.True;
            json["version"] = 1;
            json["createdAt"] = now;
            json["updatedAt"] = now;
            var record = new CliSecretMountRecord(json);
            var undo = await ApplyOpsAsync(id, plan.Ops);
            try { await _options.Store.PutItemAsync(record, 0); }
            catch (Exception err)
            {
                await undo();
                if (err is CliSecretMountException { Code: "version_conflict" }) throw new CliSecretMountException("exists", $"there is already a mount {id}");
                throw;
            }
            var rt = Add(record, "stored", null);
            _options.Publish?.Invoke(id, "created");
            return rt;
        });
        if (!deferFirstRefresh) { try { await RefreshRuntimeAsync(created); } catch { /* the state says what happened */ } }
        return InfoOf(created);
    }

    /// <summary>A mount declared in code or by a plugin: in memory only, never stored, read-only for the API. Its secrets are read at the next refresh (or now, when started).</summary>
    public void RegisterExternal(string id, string path, string backend, string origin, JsonObject? settings = null, string? description = null, int? refreshSeconds = null, int? maxStaleSeconds = null, bool readOnly = false)
    {
        var pathProblem = MountPathProblem(path);
        if (pathProblem != null) throw new InvalidOperationException($"mount {id}: {pathProblem}");
        if (!IdPattern().IsMatch(id)) throw new InvalidOperationException($"mount {id}: not a valid id");
        lock (_lock)
            if (_runtimes.ContainsKey(id)) throw new InvalidOperationException($"there is already a mount {id}");
        CheckPath(path);
        var limitInput = new JsonObject();
        if (refreshSeconds != null) limitInput["refreshSeconds"] = refreshSeconds;
        if (maxStaleSeconds != null) limitInput["maxStaleSeconds"] = maxStaleSeconds;
        var limits = Limits(limitInput, null);
        var now = Stamp();
        var json = new JsonObject { ["id"] = id, ["path"] = path, ["backend"] = backend };
        if (!string.IsNullOrEmpty(description)) json["description"] = description;
        json["settings"] = new JsonObject();
        json["secrets"] = new JsonObject();
        json["refreshSeconds"] = limits.RefreshSeconds;
        json["maxStaleSeconds"] = limits.MaxStaleSeconds;
        json["readOnly"] = readOnly;
        json["version"] = 1;
        json["createdAt"] = now;
        json["updatedAt"] = now;
        var rt = Add(new CliSecretMountRecord(json), origin, (JsonObject?)settings?.DeepClone() ?? []);
        if (_started) _ = RefreshRuntimeAsync(rt).ContinueWith(_ => { });
    }

    /// <summary>Changes a mount: <c>description</c>, <c>settings</c>, <c>refreshSeconds</c>, <c>maxStaleSeconds</c>, <c>readOnly</c>; <paramref name="expectedVersion"/> is the version the caller saw.</summary>
    public async Task<CliSecretMountInfo> UpdateAsync(string id, JsonObject patch, long expectedVersion)
    {
        var rt = await Write(async () =>
        {
            var rt = RuntimeOf(id);
            if (rt.Origin != "stored") throw new CliSecretMountException("read_only_origin", $"the mount {id} is declared in {(rt.Origin == "code" ? "code" : "a plugin")} and cannot be changed here");
            if (rt.Record.Version != expectedVersion) throw new CliSecretMountException("version_conflict", $"the mount {id} was changed meanwhile");
            var backend = BackendOf(rt.Record.Backend) ?? throw new CliSecretMountException("unavailable", $"the backend {rt.Record.Backend} is not installed");
            var limits = Limits(patch, rt.Record);
            if (patch["readOnly"] != null && !(patch["readOnly"] is JsonValue ro && ro.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) throw Invalid(new Dictionary<string, string> { ["readOnly"] = "must be true or false" });
            if (patch["description"] != null && !IsString(patch["description"])) throw Invalid(new Dictionary<string, string> { ["description"] = "must be text" });
            var plan = Plan(backend, rt.Record, patch["settings"] as JsonObject);
            var undo = await ApplyOpsAsync(id, plan.Ops);
            var next = rt.Record.Clone();
            if (patch["description"] != null)
            {
                if (Text(patch["description"]) is { Length: > 0 } d) next.Json["description"] = d;
                else next.Json.Remove("description");
            }
            next.Json["settings"] = plan.Settings;
            next.Json["secrets"] = plan.Secrets;
            next.Json["refreshSeconds"] = limits.RefreshSeconds;
            next.Json["maxStaleSeconds"] = limits.MaxStaleSeconds;
            next.Json["readOnly"] = patch["readOnly"] is JsonValue r ? r.GetValue<bool>() : rt.Record.ReadOnly;
            next.Json["version"] = rt.Record.Version + 1;
            next.Json["updatedAt"] = Stamp();
            try { await _options.Store.PutItemAsync(next, rt.Record.Version); }
            catch
            {
                await undo();
                throw;
            }
            rt.Record = next;
            DisposeClient(rt);
            Schedule(rt);
            _options.Publish?.Invoke(id, "updated");
            return rt;
        });
        try { await RefreshRuntimeAsync(rt); } catch { /* the state says what happened */ }
        return InfoOf(rt);
    }

    public Task<bool> DeleteAsync(string id) => Write(async () =>
    {
        Runtime? rt;
        lock (_lock) _runtimes.TryGetValue(id, out rt);
        if (rt == null) return false;
        if (rt.Origin != "stored") throw new CliSecretMountException("read_only_origin", $"the mount {id} is declared in {(rt.Origin == "code" ? "code" : "a plugin")} and cannot be removed here");
        await _options.Store.DeleteItemAsync(id);
        foreach (var (key, _) in rt.Record.Secrets)
        {
            var name = MountSecretName(id, key);
            if (rt.Record.SecretRefOf(key) == null && _options.Secrets.DescribeSync(name) != null)
            {
                try { await _options.Secrets.DeleteAsync(name); }
                catch { /* best effort */ }
            }
        }
        foreach (var name in _meta.Keys.Where(n => n.StartsWith(rt.Record.Path + "/", StringComparison.Ordinal)).ToList())
        {
            await _options.Store.PutMetaAsync(name, null);
            var copy = new Dictionary<string, CliSecretMountMeta>(_meta);
            copy.Remove(name);
            _meta = copy;
        }
        Drop(rt, true);
        _options.Publish?.Invoke(id, "deleted");
        return true;
    });

    /// <summary>Reads the mount's backend now (the "Refresh now" of the Console).</summary>
    public async Task<CliSecretMountInfo> RefreshAsync(string id)
    {
        var rt = RuntimeOf(id);
        await RefreshRuntimeAsync(rt);
        return InfoOf(rt);
    }

    public Task<CliSecretMountTestResult> TestAsync(string id) => TestCoreAsync(id, null);

    /// <summary>Tries a backend with settings that are not saved yet: <c>{ backend, settings, id? }</c> (with an <c>id</c> the saved settings of that mount fill what is left out).</summary>
    public Task<CliSecretMountTestResult> TestAsync(JsonObject target) => TestCoreAsync(null, target);

    private async Task<CliSecretMountTestResult> TestCoreAsync(string? id, JsonObject? target)
    {
        Runtime rt;
        Runtime? named = null;
        if (id != null)
        {
            named = RuntimeOf(id);
            rt = named;
        }
        else
        {
            var backendId = Text(target?["backend"]);
            var backend = BackendOf(backendId) ?? throw Invalid(new Dictionary<string, string> { ["backend"] = $"unknown backend {backendId}" });
            Runtime? existing = null;
            if (IsString(target!["id"])) lock (_lock) _runtimes.TryGetValue(Text(target["id"]), out existing);
            var baseRecord = existing != null && existing.Record.Backend == backend.Id && existing.Origin == "stored" ? existing.Record : null;
            var plan = Plan(backend, baseRecord, target["settings"] as JsonObject);
            var external = (JsonObject)plan.Settings.DeepClone();
            foreach (var f in backend.Settings)
            {
                if (f.Type != CliConfigEntryTypes.Secret) continue;
                var op = plan.Ops.LastOrDefault(o => o.Key == f.Key);
                if (op is SetOp set) external[f.Key] = set.Value;
                else if (op is RefOp reference) external[f.Key] = new JsonObject { ["secretRef"] = reference.Ref };
                else if (op is not ClearOp && baseRecord != null && baseRecord.Secrets.ContainsKey(f.Key))
                {
                    var v = _options.Secrets.Get(baseRecord.SecretRefOf(f.Key) ?? MountSecretName(baseRecord.Id, f.Key));
                    if (v != null) external[f.Key] = v;
                }
            }
            var now = Stamp();
            var json = new JsonObject
            {
                ["id"] = IsString(target["id"]) ? Text(target["id"]) : "(test)", ["path"] = "(test)", ["backend"] = backend.Id, ["settings"] = new JsonObject(), ["secrets"] = new JsonObject(),
                ["refreshSeconds"] = 300, ["maxStaleSeconds"] = 3600, ["readOnly"] = true, ["version"] = 0, ["createdAt"] = now, ["updatedAt"] = now,
            };
            rt = new Runtime { Record = new CliSecretMountRecord(json), Origin = "code", External = external };
        }
        var started = DateTimeOffset.UtcNow;
        CliSecretMountTestResult outcome;
        var found = BackendOf(rt.Record.Backend);
        try
        {
            if (found == null) throw new InvalidOperationException($"the backend {rt.Record.Backend} is not installed");
            var settings = SettingsOf(rt, found).Settings;
            var client = named != null ? ClientOf(rt, found) : found.Connect(settings, new CliSecretBackendContext { Mount = rt.Record.Id, ReadOnly = true, Timeout = _options.Timeout, Logger = new LogAdapter(_options.Logger) });
            try
            {
                var health = await Timed(ct => client.HealthAsync(ct), "the health check");
                if (!health.Ok) outcome = new CliSecretMountTestResult(false, Scrub(rt, new InvalidOperationException(health.Message ?? "the backend says it is not healthy")), null, null, 0);
                else
                {
                    var listed = await Timed(ct => client.ListAsync("", ct), "listing the secrets");
                    outcome = new CliSecretMountTestResult(true, null, string.IsNullOrEmpty(health.ServerVersion) ? null : Scrub(rt, new InvalidOperationException(health.ServerVersion)), listed.Count, 0);
                }
            }
            finally
            {
                if (named == null)
                {
                    try { client.Dispose(); }
                    catch { /* best effort */ }
                }
            }
        }
        catch (Exception err)
        {
            outcome = new CliSecretMountTestResult(false, Scrub(rt, err), null, null, 0);
        }
        var result = outcome with { LatencyMs = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds };
        if (named is { Origin: "stored" })
        {
            var lastTest = new JsonObject { ["ok"] = result.Ok, ["at"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") };
            if (result.Message != null) lastTest["message"] = result.Message;
            var next = named.Record.Clone();
            next.Json["lastTest"] = lastTest;
            named.Record = next;
            try { await Write(async () => { await _options.Store.PutItemAsync(next); return true; }); }
            catch { /* the last test is a convenience */ }
        }
        return result;
    }

    /// <summary>Rewrites the references to shared secrets that a folder rename moved.</summary>
    public async Task<CliSecretRewriteResult> RewriteSecretRefsAsync(IReadOnlyDictionary<string, string> renames)
    {
        var changed = new List<(CliSecretMountRecord Before, CliSecretMountRecord After)>();
        async Task Rollback()
        {
            changed.Reverse();
            foreach (var (before, after) in changed)
            {
                var back = before.Clone();
                back.Json["version"] = after.Version + 1;
                try { await _options.Store.PutItemAsync(back, after.Version); }
                catch { /* best effort */ }
                lock (_lock) if (_runtimes.TryGetValue(back.Id, out var rt)) rt.Record = back;
            }
        }
        try
        {
            Runtime[] all;
            lock (_lock) all = [.. _runtimes.Values];
            foreach (var rt in all)
            {
                if (rt.Origin != "stored") continue;
                var secrets = new JsonObject();
                var touched = false;
                foreach (var (key, own) in rt.Record.Secrets)
                {
                    if (rt.Record.SecretRefOf(key) is { } reference && renames.TryGetValue(reference, out var to))
                    {
                        secrets[key] = new JsonObject { ["secretRef"] = to };
                        touched = true;
                    }
                    else secrets[key] = own?.DeepClone();
                }
                if (!touched) continue;
                var after = rt.Record.Clone();
                after.Json["secrets"] = secrets;
                after.Json["version"] = rt.Record.Version + 1;
                after.Json["updatedAt"] = Stamp();
                await _options.Store.PutItemAsync(after, rt.Record.Version);
                changed.Add((rt.Record, after));
                rt.Record = after;
            }
        }
        catch
        {
            await Rollback();
            throw;
        }
        return new CliSecretRewriteResult(changed.Count, "mounts", Rollback);
    }
}

using System.Collections.Concurrent;

namespace Qodalis.Server.Definitions;

/// <summary>What <see cref="DefinitionSourceSyncOptions{TItem, T}.Resolve"/> gets.</summary>
public sealed class DefinitionResolveContext<TItem>
{
    public required DefinitionSourceState Source { get; init; }
    public required IReadOnlyList<TItem> Items { get; init; }

    /// <summary>Which other <c>code</c> source owns a key (for conflicts).</summary>
    public required Func<string, (string Source, string? Detail)?> OwnerOf { get; init; }
}

public sealed class DefinitionApplyContext<T>
{
    public required DefinitionSourceState Source { get; init; }
    public required DefinitionDiff<T> Diff { get; init; }
    public required bool Startup { get; init; }
}

public sealed record DefinitionSourceErrorEvent(string Source, string Message, bool Startup);

public sealed class DefinitionSourceSyncOptions<TItem, T>
{
    /// <summary>The prefix of messages: <c>Flows</c> gives <c>Flows: source &lt;id&gt;: &lt;detail&gt;: &lt;path&gt;: &lt;reason&gt;</c>.</summary>
    public required string Label { get; init; }

    /// <summary>
    /// Turns a source's items into keyed definitions: validate, parse, hash. Throw <see cref="DefinitionSourceException"/> for a fault in an item.
    /// </summary>
    public required Func<DefinitionResolveContext<TItem>, CancellationToken, ValueTask<IReadOnlyList<ResolvedDefinition<T>>>> Resolve { get; init; }

    /// <summary>Applies a good load. Throwing makes it a failed load: the previous set stays.</summary>
    public required Func<DefinitionApplyContext<T>, CancellationToken, ValueTask> Apply { get; init; }

    /// <summary>A new distinct fault (once per message).</summary>
    public Action<DefinitionSourceErrorEvent>? OnError { get; init; }

    /// <summary>The first good load after a fault.</summary>
    public Action<string>? OnRecovered { get; init; }

    /// <summary>A source was removed (its definitions are gone with it).</summary>
    public Func<string, IReadOnlyList<ResolvedDefinition<T>>, ValueTask>? OnRemoved { get; init; }

    public Action<string>? Warn { get; init; }
    public Action<string>? Info { get; init; }

    /// <summary>Time goes through this (the debounce timers, the load times); a test moves it.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    public string? StateDir { get; init; }

    public TimeSpan WatchDebounce { get; init; } = TimeSpan.FromMilliseconds(DefinitionSourceIds.DebounceMilliseconds);

    /// <summary>Ids no source may take (<c>code</c>).</summary>
    public IReadOnlyCollection<string> ReservedIds { get; init; } = [];

    /// <summary>
    /// A content fingerprint of an item (the hash of a file's text). When every item's fingerprint equals that of the last good load, the load changes
    /// nothing and is neither resolved (no reparse) nor applied. Null: every load is resolved.
    /// </summary>
    public Func<TItem, string?>? ItemFingerprint { get; init; }
}

/// <summary>
/// Loads sources atomically, resolves their items into keyed definitions, diffs them against the previous load (added, changed, removed by key and
/// content hash), debounces change signals (500 ms through the injected <see cref="TimeProvider"/>, one load per burst), keeps the previous set when a
/// reload fails, tracks the state of each source and enforces <c>FailOnError</c> at startup. The watchers are armed before the first load, so a
/// change made during it is picked up by one more load. Loads of one source never overlap; every background load is tracked and awaited on dispose.
/// </summary>
public sealed class DefinitionSourceSync<TItem, T> : IDisposable, IAsyncDisposable
{
    private sealed class Entry(IDefinitionSource<TItem> source, string? group)
    {
        public IDefinitionSource<TItem> Source { get; } = source;
        public string? Group { get; } = group;
        public string Kind { get; } = source.Kind ?? "custom";
        public string Title { get; } = source.Title ?? source.Id;
        public DefinitionMode Mode { get; } = source.Mode;
        public bool FailOnError { get; } = source.FailOnError;
        public Dictionary<string, ResolvedDefinition<T>> Set { get; set; } = [];
        public string? Fingerprint { get; set; }
        public DateTimeOffset? LastLoadedAt { get; set; }
        public (string Message, DateTimeOffset At)? Error { get; set; }
        public IDisposable? Watching { get; set; }
        public ITimer? Debounce { get; set; }
        public Task Queue { get; set; } = Task.CompletedTask;
        public bool Removed { get; set; }
        public object Gate { get; } = new();
        public long Seq { get; init; }
    }

    private readonly DefinitionSourceSyncOptions<TItem, T> _options;
    private readonly Dictionary<string, Entry> _entries = [];
    private readonly Dictionary<string, string> _loggedErrors = [];
    private readonly ConcurrentDictionary<Task, byte> _background = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _lock = new();
    private long _sequence;
    private bool _disposed;

    // The first loads of StartAsync: a watcher-triggered or manual load waits for them, so which source owns a key is decided by the order the
    // sources were added, not by timing. Such a load must not join the source's own queue before (the first loads would wait behind it).
    private volatile bool _firstPending;
    private Task _firstLoads = Task.CompletedTask;

    public DefinitionSourceSync(DefinitionSourceSyncOptions<TItem, T> options) => _options = options;

    public bool HasStarted { get; private set; }

    // ------------------------------------------------------------ registration

    public void Add(IDefinitionSource<TItem> source, string? group = null)
    {
        if (source == null || source.Id == null || !DefinitionSourceIds.Pattern().IsMatch(source.Id))
            throw new ArgumentException("a definition source needs an id matching ^[a-z0-9][a-z0-9._-]{0,63}$");
        if (!Enum.IsDefined(source.Mode)) throw new ArgumentException($"the definition source \"{source.Id}\" has an unknown mode \"{source.Mode}\"");
        lock (_lock)
        {
            if (_entries.ContainsKey(source.Id) || _options.ReservedIds.Contains(source.Id)) throw new ArgumentException($"the definition source id \"{source.Id}\" is already taken");
            _entries[source.Id] = new Entry(source, group) { Seq = ++_sequence };
        }
    }

    /// <summary>Adds a source after the start: loaded at once with reload semantics (a failure is reported, it does not throw).</summary>
    public async Task AddLateAsync(IDefinitionSource<TItem> source, string? group = null, CancellationToken cancellationToken = default)
    {
        Add(source, group);
        var entry = Get(source.Id)!;
        // Armed before the first load: a change signalled during it schedules one more load after it
        Watch(entry);
        await LoadAsync(entry, false, cancellationToken);
    }

    /// <summary>Removes the sources of a group; <c>OnRemoved</c> hears what they held.</summary>
    public async Task RemoveGroupAsync(string group, CancellationToken cancellationToken = default)
    {
        List<Entry> doomed;
        lock (_lock) doomed = [.. _entries.Values.OrderBy(e => e.Seq).Where(e => e.Group == group)];
        foreach (var e in doomed)
        {
            Stop(e);
            e.Removed = true;
            lock (_lock)
            {
                _entries.Remove(e.Source.Id);
                _loggedErrors.Remove(e.Source.Id);
            }
            DisposeSource(e);
            if (_options.OnRemoved != null) await _options.OnRemoved(e.Source.Id, [.. e.Set.Values]);
        }
    }

    // ------------------------------------------------------------ lifecycle

    /// <summary>Loads every source in the order added; throws the first fault of a source with <c>FailOnError</c> (and stops watching).</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        // The watchers are armed before the first load: a file edited between the load and a later arming would never be seen until the next
        // edit. A signal that arrives during the load is debounced into one more load queued after it.
        List<Entry> entries;
        lock (_lock) entries = [.. _entries.Values.OrderBy(e => e.Seq)];
        foreach (var entry in entries) Watch(entry);
        var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _firstLoads = firstDone.Task;
        _firstPending = true;
        try
        {
            try
            {
                foreach (var entry in entries) await LoadAsync(entry, true, cancellationToken);
            }
            finally
            {
                _firstPending = false;
                firstDone.TrySetResult();
            }
        }
        catch
        {
            foreach (var entry in entries) Stop(entry);
            throw;
        }
        HasStarted = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stopping.Cancel(); } catch (ObjectDisposedException) { }
        List<Entry> entries;
        lock (_lock) entries = [.. _entries.Values.OrderBy(e => e.Seq)];
        foreach (var e in entries)
        {
            Stop(e);
            DisposeSource(e);
        }
    }

    /// <summary>Stops everything and waits for the loads in flight.</summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        await WhenIdleAsync();
    }

    /// <summary>Completes when no background (debounced) load is running or waiting; a test awaits it after moving the clock.</summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            var tasks = _background.Keys.ToArray();
            if (tasks.Length == 0) return;
            try { await Task.WhenAll(tasks); } catch { /* logged where it happened */ }
        }
    }

    private static void DisposeSource(Entry e) => (e.Source as IDisposable)?.Dispose();

    private void Stop(Entry e)
    {
        lock (e.Gate)
        {
            e.Watching?.Dispose();
            e.Watching = null;
            e.Debounce?.Dispose();
            e.Debounce = null;
        }
    }

    private void Watch(Entry e)
    {
        lock (e.Gate)
        {
            if (e.Watching != null || e.Removed || _disposed) return;
            try
            {
                e.Watching = e.Source.Watch(() => Signal(e));
            }
            catch (Exception ex)
            {
                _options.Warn?.Invoke($"{_options.Label}: source {e.Source.Id}: watching failed: {ex.Message}");
            }
        }
    }

    /// <summary>A change signal: (re)starts the debounce; one load follows the last signal of a burst.</summary>
    private void Signal(Entry e)
    {
        lock (e.Gate)
        {
            if (e.Removed || _disposed) return;
            if (e.Debounce == null) e.Debounce = _options.Time.CreateTimer(_ => OnDebounced(e), null, _options.WatchDebounce, Timeout.InfiniteTimeSpan);
            else e.Debounce.Change(_options.WatchDebounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnDebounced(Entry e)
    {
        if (e.Removed || _disposed) return;
        Track(Task.Run(async () =>
        {
            try
            {
                await LoadAsync(e, false, _stopping.Token);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _options.Warn?.Invoke($"{_options.Label}: source {e.Source.Id}: reload failed: {ex.Message}");
            }
        }));
    }

    private void Track(Task task)
    {
        _background[task] = 0;
        _ = task.ContinueWith(t => _background.TryRemove(t, out _), TaskScheduler.Default);
    }

    // ------------------------------------------------------------ reads

    private Entry? Get(string id)
    {
        lock (_lock) return _entries.GetValueOrDefault(id);
    }

    private DefinitionSourceState State(Entry e) => new(e.Source.Id, e.Title, e.Kind, e.Mode, e.Set.Count, e.LastLoadedAt, e.Error?.Message);

    public IReadOnlyList<DefinitionSourceState> List()
    {
        lock (_lock) return [.. _entries.Values.OrderBy(e => e.Seq).Select(State)];
    }

    public DefinitionSourceState? GetState(string id) => Get(id) is { } e ? State(e) : null;

    public bool Has(string id) => Get(id) != null;

    /// <summary>The definitions of the last good load of a source.</summary>
    public IReadOnlyList<ResolvedDefinition<T>> DefinitionsOf(string id) => Get(id) is { } e ? [.. e.Set.Values] : [];

    /// <summary>Sources that failed their last load, with the time of the fault.</summary>
    public IReadOnlyList<DefinitionSourceFault> Errors()
    {
        lock (_lock) return [.. _entries.Values.OrderBy(e => e.Seq).Where(e => e.Error != null).Select(e => new DefinitionSourceFault(e.Source.Id, e.Title, e.Error!.Value.Message, e.Error.Value.At))];
    }

    /// <summary>Which <c>code</c> source holds a key, optionally ignoring one source.</summary>
    public (string Source, string? Detail)? OwnerOf(string key, string? except = null)
    {
        lock (_lock)
        {
            foreach (var e in _entries.Values.OrderBy(e => e.Seq))
            {
                if (e.Source.Id == except || e.Mode != DefinitionMode.Code) continue;
                if (e.Set.TryGetValue(key, out var d)) return (e.Source.Id, d.Detail);
            }
        }
        return null;
    }

    // ------------------------------------------------------------ loading

    /// <summary>Reloads one source now. A failing load throws <see cref="DefinitionReloadException"/> (the previous set stays).</summary>
    public async Task<DefinitionSourceState> ReloadAsync(string id, CancellationToken cancellationToken = default)
    {
        var entry = Get(id) ?? throw new DefinitionSourceNotFoundException(id);
        await LoadAsync(entry, false, cancellationToken);
        if (entry.Error is { } error) throw new DefinitionReloadException(error.Message, id);
        return State(entry);
    }

    private Task LoadAsync(Entry entry, bool startup, CancellationToken ct)
    {
        // A watcher or manual load that comes while StartAsync is still loading waits for it
        if (!startup && _firstPending) return _firstLoads.ContinueWith(_ => LoadAsync(entry, false, ct), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        Task run;
        lock (entry.Gate)
        {
            run = entry.Queue.ContinueWith(_ => LoadNowAsync(entry, startup, ct), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            entry.Queue = run.ContinueWith(static _ => { }, TaskScheduler.Default);
        }
        return run;
    }

    private async Task LoadNowAsync(Entry entry, bool startup, CancellationToken ct)
    {
        if (entry.Removed) return;
        ct.ThrowIfCancellationRequested();
        var id = entry.Source.Id;
        try
        {
            var items = await entry.Source.LoadAsync(new DefinitionLoadContext { Warn = m => _options.Warn?.Invoke(m), Info = m => _options.Info?.Invoke(m), StateDir = _options.StateDir }, ct)
                ?? throw new DefinitionSourceException("", "", "load() must return a list");
            var fingerprint = Fingerprint(items);
            if (fingerprint != null && entry.Error == null && entry.Fingerprint == fingerprint && entry.LastLoadedAt != null)
            {
                // Nothing changed in any item: no reparse, no apply
                entry.LastLoadedAt = _options.Time.GetUtcNow();
                return;
            }
            var resolved = await _options.Resolve(new DefinitionResolveContext<TItem> { Source = State(entry), Items = items, OwnerOf = key => OwnerOf(key, id) }, ct);
            var seen = new Dictionary<string, string?>();
            foreach (var d in resolved)
            {
                if (seen.TryGetValue(d.Key, out var first))
                    throw new DefinitionSourceException(d.Detail ?? "", "", $"duplicate \"{d.Key}\"{(first != null ? $" (also in {first})" : "")}");
                seen[d.Key] = d.Detail;
            }
            var diff = Diff(entry, resolved);
            await _options.Apply(new DefinitionApplyContext<T> { Source = State(entry), Diff = diff, Startup = startup }, ct);
            entry.Set = resolved.ToDictionary(d => d.Key);
            entry.Fingerprint = fingerprint;
            entry.LastLoadedAt = _options.Time.GetUtcNow();
            var hadError = entry.Error != null;
            entry.Error = null;
            lock (_lock) _loggedErrors.Remove(id);
            if (diff.Added.Count + diff.Changed.Count + diff.Removed.Count > 0)
                _options.Info?.Invoke($"{_options.Label}: source {id}: {diff.Added.Count} added, {diff.Changed.Count} changed, {diff.Removed.Count} removed");
            if (hadError) _options.OnRecovered?.Invoke(id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var message = MessageOf(id, ex);
            if (startup && entry.FailOnError) throw new InvalidOperationException(message, ex);
            entry.Error = (message, _options.Time.GetUtcNow());
            bool fresh;
            lock (_lock)
            {
                fresh = !_loggedErrors.TryGetValue(id, out var last) || last != message;
                if (fresh) _loggedErrors[id] = message;
            }
            if (fresh)
            {
                _options.Warn?.Invoke(message);
                _options.OnError?.Invoke(new DefinitionSourceErrorEvent(id, message, startup));
            }
        }
    }

    private string? Fingerprint(IReadOnlyList<TItem> items)
    {
        if (_options.ItemFingerprint == null) return null;
        var parts = new string[items.Count];
        for (var i = 0; i < parts.Length; i++)
        {
            if (_options.ItemFingerprint(items[i]) is not { } part) return null;
            parts[i] = part;
        }
        return string.Join('\n', parts);
    }

    private static DefinitionDiff<T> Diff(Entry entry, IReadOnlyList<ResolvedDefinition<T>> resolved)
    {
        var next = new HashSet<string>(resolved.Select(d => d.Key));
        var added = new List<ResolvedDefinition<T>>();
        var changed = new List<ResolvedDefinition<T>>();
        var unchanged = 0;
        foreach (var d in resolved)
        {
            if (!entry.Set.TryGetValue(d.Key, out var old)) added.Add(d);
            else if (old.Hash != d.Hash) changed.Add(d);
            else unchanged++;
        }
        var removed = entry.Set.Values.Where(d => !next.Contains(d.Key)).ToList();
        return new DefinitionDiff<T> { All = resolved, Added = added, Changed = changed, Removed = removed, Unchanged = unchanged };
    }

    private string MessageOf(string id, Exception ex)
    {
        var label = _options.Label;
        string Format(string detail, string path, string reason) => string.Join(": ", new[] { $"{label}: source {id}", detail, path, reason }.Where(p => !string.IsNullOrEmpty(p)));
        if (ex is DefinitionSourceException e) return Format(e.Detail, e.Path, e.Reason);
        return ex.Message.StartsWith($"{label}: source ", StringComparison.Ordinal) ? ex.Message : Format("", "", ex.Message);
    }
}

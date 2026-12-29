using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Definitions;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>A source row of <c>GET /sources</c>: the state of one definition source.</summary>
public sealed record FlowSourceRow(
    string Id,
    string Title,
    string Kind,
    string Mode,
    int Flows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastLoadedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error,
    bool Reloadable);

/// <summary>A source of file text read as flow items (the file's hash lets an unchanged file skip the reader).</summary>
internal sealed class FlowFileSource(IDefinitionSource<FileItem> inner) : IDefinitionSource<FlowSourceItem>
{
    public string Id => inner.Id;
    public string? Title => inner.Title;
    public DefinitionMode Mode => inner.Mode;
    public string Kind => inner.Kind;
    public bool FailOnError => inner.FailOnError;

    public async Task<IReadOnlyList<FlowSourceItem>> LoadAsync(DefinitionLoadContext context, CancellationToken cancellationToken) =>
        [.. (await inner.LoadAsync(context, cancellationToken)).Select(f => FlowSourceItem.FromText(f.Text, f.Detail, f.Hash))];

    public IDisposable? Watch(Action onChange) => inner.Watch(onChange);
}

/// <summary>The options of the built-in flow file sources.</summary>
public sealed record FlowFilesOptions
{
    public string? Id { get; init; }
    public string? Title { get; init; }
    public DefinitionMode Mode { get; init; } = DefinitionMode.Code;
    public bool FailOnError { get; init; } = true;

    /// <summary>Relative patterns resolve from here (default: the current directory).</summary>
    public string? BaseDir { get; init; }

    /// <summary>Directory sources: also read the sub-directories.</summary>
    public bool Recursive { get; init; }

    /// <summary>Folder sources: the folder of the package directory (default <c>flows</c>).</summary>
    public string Folder { get; init; } = "flows";
}

/// <summary>The built-in sources of flow files (<c>*.flow.yaml</c>, <c>*.flow.yml</c>, <c>*.flow.json</c>).</summary>
public static class FlowDefinitionSources
{
    public static readonly IReadOnlyList<string> FileExtensions = [".flow.yaml", ".flow.yml", ".flow.json"];

    private static FileSourceOptions Files(FlowFilesOptions o) => new() { Id = o.Id, Title = o.Title, Mode = o.Mode, FailOnError = o.FailOnError, Extensions = FileExtensions, BaseDir = o.BaseDir };

    /// <summary>Flow files by path or glob (<c>*</c>, <c>**</c>). Watched.</summary>
    public static IDefinitionSource<FlowSourceItem> FromFiles(IEnumerable<string> patterns, FlowFilesOptions? options = null) =>
        new FlowFileSource(new FilesDefinitionTextSource(patterns, Files(options ?? new())));

    /// <summary>Every flow file of a directory (and its sub-directories with <c>Recursive</c>). Watched.</summary>
    public static IDefinitionSource<FlowSourceItem> FromDirectory(string directory, FlowFilesOptions? options = null)
    {
        options ??= new();
        return new FlowFileSource(new DirectoryDefinitionTextSource(directory, new DirectorySourceOptions
        {
            Id = options.Id, Title = options.Title, Mode = options.Mode, FailOnError = options.FailOnError, Extensions = FileExtensions, BaseDir = options.BaseDir, Recursive = options.Recursive,
        }));
    }

    /// <summary>The <c>flows/</c> folder of a package directory (the directory itself when it has none). The id is <c>embedded.&lt;name&gt;</c>.</summary>
    public static IDefinitionSource<FlowSourceItem> FromPackageDirectory(string directory, FlowFilesOptions? options = null)
    {
        options ??= new();
        return new FlowFileSource(new FolderDefinitionTextSource(directory, options.Folder, Files(options)));
    }

    /// <summary>The flow resources of an assembly (names ending <c>.flow.yaml</c>, <c>.flow.yml</c> or <c>.flow.json</c>, optionally starting with a prefix).</summary>
    public static IDefinitionSource<FlowSourceItem> FromEmbedded(Assembly assembly, string? prefix = null, FlowFilesOptions? options = null) =>
        new FlowFileSource(new EmbeddedDefinitionTextSource(assembly, prefix, Files(options ?? new())));
}

/// <summary>
/// The sources the plugin settings describe (files, directory): <see cref="Factory"/> answers the sources and a signature of the settings that made them,
/// and the plugin calls <see cref="Changed"/> when a setting changes so the sources are rebuilt (a no-op when the signature is the same).
/// </summary>
public sealed class FlowDefinitionSettings(Func<(string Signature, IReadOnlyList<IDefinitionSource<FlowSourceItem>> Sources)> factory)
{
    internal Func<(string Signature, IReadOnlyList<IDefinitionSource<FlowSourceItem>> Sources)> Factory { get; } = factory;

    internal Action? OnChanged { get; set; }

    public void Changed() => OnChanged?.Invoke();
}

/// <summary>What <see cref="FlowSources"/> needs.</summary>
public sealed class FlowSourcesOptions
{
    public required FlowsService Service { get; init; }
    public required IFlowsStore Store { get; init; }
    public IQdEventBus? EventBus { get; init; }
    public Func<IQdNotifications?>? Notifications { get; init; }
    public ILogger? Logger { get; init; }
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>Where the names of seeded flows are kept (<c>seeded.json</c>) with a database store.</summary>
    public string? StateDir { get; init; }

    public TimeSpan? WatchDebounce { get; init; }

    /// <summary>The sources other plugins share, read at start and on <c>server:plugins-changed</c>.</summary>
    public Func<IEnumerable<IFlowDefinitionSourceProvider>>? Providers { get; init; }
}

/// <summary>
/// Flow definition sources (spec section 12 on top of <c>2026-12-20-report-definition-sources-design.md</c>): flows from code, files, a directory, a package
/// or a source another plugin shares. The loading, diffing, watching and error handling is the shared <see cref="DefinitionSourceSync{TItem, T}"/> of the
/// abstractions; this class reads flows from the items (the YAML reader) and applies them to the store through the service.
/// </summary>
public sealed class FlowSources : IFlowSourcesPort, IAsyncDisposable, IDisposable
{
    public const string AttentionKind = "flows.source";
    public const string NotificationPrefix = "flows:source:";
    public const string SourceErrorEvent = "flow:source-error";

    /// <summary>The source id of flows added with <c>AddFlow</c>.</summary>
    public const string CodeSource = "code";

    private sealed record SourceFlow(string Name, string Title, string Description, bool? Enabled, JsonObject Definition, string? Detail);

    private readonly FlowSourcesOptions _options;
    private readonly FlowsService _service;
    private readonly IQdEventBus? _bus;
    private readonly DefinitionSourceSync<FlowSourceItem, SourceFlow> _sync;
    private readonly List<FlowSourceItem> _codeItems = [];
    private readonly object _lock = new();
    private readonly SemaphoreSlim _seededGate = new(1, 1);
    private readonly HashSet<string> _warned = [];
    private readonly ConcurrentDictionary<Task, byte> _background = new();
    private readonly CancellationTokenSource _stopping = new();
    private Dictionary<string, HashSet<string>>? _seeded;
    private FlowDefinitionSettings? _settings;
    private string? _settingsSignature;
    private readonly Dictionary<string, HashSet<string>> _pluginGroups = [];
    private bool _started;
    private bool _disposed;

    public FlowSources(FlowSourcesOptions options)
    {
        _options = options;
        _service = options.Service;
        _bus = options.EventBus.ForSource("flows");
        _sync = new DefinitionSourceSync<FlowSourceItem, SourceFlow>(new DefinitionSourceSyncOptions<FlowSourceItem, SourceFlow>
        {
            Label = "Flows",
            Resolve = ResolveAsync,
            Apply = ApplyAsync,
            OnError = e => Raise(e.Source, e.Message, e.Startup),
            OnRecovered = source => Resolved(source),
            OnRemoved = (source, removed) => new ValueTask(_service.MarkSourceFlowsMissingAsync(source, removed.Select(d => d.Key))),
            Warn = m => options.Logger?.LogWarning("{Message}", m),
            Info = m => options.Logger?.LogInformation("{Message}", m),
            Time = options.TimeProvider ?? TimeProvider.System,
            StateDir = options.StateDir,
            WatchDebounce = options.WatchDebounce ?? TimeSpan.FromMilliseconds(DefinitionSourceIds.DebounceMilliseconds),
            ItemFingerprint = FlowSourceItem.Fingerprint,
        });
        _sync.Add(new DelegateDefinitionSource<FlowSourceItem>(CodeSource, (_, _) => Task.FromResult<IReadOnlyList<FlowSourceItem>>(CodeItems()), title: CodeSource, kind: "code"));
    }

    private IReadOnlyList<FlowSourceItem> CodeItems()
    {
        lock (_lock) return [.. _codeItems];
    }

    // ------------------------------------------------------------ registration

    /// <summary>A flow written in code (an item of the <c>code</c> source).</summary>
    public void AddCode(FlowSourceItem item)
    {
        lock (_lock) _codeItems.Add(item);
    }

    /// <summary>A flow written in code: YAML text.</summary>
    public void AddCode(string yaml)
    {
        lock (_lock) _codeItems.Add(FlowSourceItem.FromText(yaml, $"code[{_codeItems.Count}]"));
    }

    /// <inheritdoc cref="AddCode(string)"/>
    public void AddCode(JsonNode definition)
    {
        lock (_lock) _codeItems.Add(FlowSourceItem.FromDefinition(definition, $"code[{_codeItems.Count}]"));
    }

    /// <summary>Adds a source before the start; it loads with the others.</summary>
    public void Add(IDefinitionSource<FlowSourceItem> source, string? group = null)
    {
        CheckId(source);
        _sync.Add(source, group);
    }

    /// <summary>Adds a source after the start: loaded at once with reload semantics (a fault is reported, not thrown).</summary>
    public async Task AddLateAsync(IDefinitionSource<FlowSourceItem> source, string? group = null, CancellationToken ct = default)
    {
        CheckId(source);
        if (_started) await _sync.AddLateAsync(source, group, ct);
        else _sync.Add(source, group);
    }

    private static void CheckId(IDefinitionSource<FlowSourceItem> source)
    {
        if (source?.Id is CodeSource or "ui") throw new ArgumentException($"the definition source id \"{source.Id}\" is reserved");
    }

    /// <summary>Removes the sources of a group (a plugin that went away); their flows are marked missing.</summary>
    public Task RemoveGroupAsync(string group, CancellationToken ct = default) => _sync.RemoveGroupAsync(group, ct);

    public bool HasSource(string id) => _sync.Has(id);

    /// <summary>The sources the plugin settings describe (files, directory); rebuilt by <see cref="RefreshSettingsSourcesAsync"/> when a setting changes.</summary>
    public void UseSettingsSources(FlowDefinitionSettings settings)
    {
        _settings = settings;
        settings.OnChanged = RequestSettingsRefresh;
        var current = settings.Factory();
        _settingsSignature = current.Signature;
        foreach (var source in current.Sources) _sync.Add(source, "settings");
    }

    private void RequestSettingsRefresh()
    {
        if (_disposed) return;
        Track(Task.Run(async () =>
        {
            try
            {
                await RefreshSettingsSourcesAsync(_stopping.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _options.Logger?.LogWarning("flows: definition settings: {Message}", ex.Message);
            }
        }));
    }

    /// <summary>Rebuilds the settings-made sources when their settings changed (a no-op when they did not).</summary>
    public async Task RefreshSettingsSourcesAsync(CancellationToken ct = default)
    {
        if (_settings == null) return;
        var next = _settings.Factory();
        if (next.Signature == _settingsSignature) return;
        _settingsSignature = next.Signature;
        await _sync.RemoveGroupAsync("settings", ct);
        foreach (var source in next.Sources)
        {
            if (_started)
            {
                try
                {
                    await _sync.AddLateAsync(source, "settings", ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _options.Logger?.LogWarning("flows: definition source {Source}: {Message}", source.Id, ex.Message);
                }
            }
            else _sync.Add(source, "settings");
        }
    }

    /// <summary>The sources other plugins share: collected at start and on <c>server:plugins-changed</c>. A clash or a bad id is logged.</summary>
    public async Task CollectPluginSourcesAsync(bool late = true, CancellationToken ct = default)
    {
        if (_options.Providers == null) return;
        var found = _options.Providers().GroupBy(p => p.PluginId, StringComparer.Ordinal)
            .Select(g => (Plugin: g.Key, Sources: g.SelectMany(p => p.Sources).ToList())).Where(p => p.Sources.Count > 0).ToList();
        var present = new HashSet<string>(found.Select(f => f.Plugin), StringComparer.Ordinal);
        foreach (var plugin in _pluginGroups.Keys.Where(p => !present.Contains(p)).ToList())
        {
            _pluginGroups.Remove(plugin);
            await _sync.RemoveGroupAsync($"plugin:{plugin}", ct);
        }
        foreach (var (plugin, sources) in found)
        {
            if (!_pluginGroups.TryGetValue(plugin, out var have)) _pluginGroups[plugin] = have = [];
            foreach (var source in sources)
            {
                if (have.Contains(source.Id)) continue;
                try
                {
                    CheckId(source);
                    if (late && _started) await _sync.AddLateAsync(source, $"plugin:{plugin}", ct);
                    else _sync.Add(source, $"plugin:{plugin}");
                    have.Add(source.Id);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    _options.Logger?.LogWarning("flows: the plugin {Plugin} shares a wrong definition source: {Message}", plugin, ex.Message);
                }
            }
        }
    }

    // ------------------------------------------------------------ lifecycle

    /// <summary>Loads every source; a fault in one with <c>FailOnError</c> throws (the host then fails to start).</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _options.Store.ReadyAsync(ct);
        await CollectPluginSourcesAsync(late: false, ct);
        await _sync.StartAsync(ct);
        _started = true;
        // flows of a source that is no longer configured: disabled and marked missing
        var orphaned = await _service.OrphanedSourceFlowsAsync(source => _sync.Has(source), ct);
        foreach (var group in orphaned.GroupBy(o => o.OriginSource)) await _service.MarkSourceFlowsMissingAsync(group.Key, group.Select(o => o.Name), ct);
        try
        {
            _options.Notifications?.Invoke()?.ResolveMissing(NotificationPrefix, _sync.Errors().Select(e => $"{NotificationPrefix}{e.Source}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _options.Logger?.LogWarning("flows: resolving the source notifications: {Message}", ex.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stopping.Cancel(); } catch (ObjectDisposedException) { }
        _sync.Dispose();
    }

    /// <summary>Stops the watchers and timers and waits for the loads and notifications in flight.</summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _sync.WhenIdleAsync();
        while (true)
        {
            var tasks = _background.Keys.ToArray();
            if (tasks.Length == 0) break;
            try { await Task.WhenAll(tasks); } catch { /* logged where it happened */ }
        }
    }

    /// <summary>Completes when no debounced load or background work is running (tests await it after moving the clock).</summary>
    public async Task WhenIdleAsync()
    {
        await _sync.WhenIdleAsync();
        while (true)
        {
            var tasks = _background.Keys.ToArray();
            if (tasks.Length == 0) return;
            try { await Task.WhenAll(tasks); } catch { /* logged where it happened */ }
        }
    }

    private void Track(Task task)
    {
        _background[task] = 0;
        task.ContinueWith(t => _background.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // ------------------------------------------------------------ reads

    public IReadOnlyList<FlowSourceRow> List() => [.. _sync.List().Select(Row)];

    private static FlowSourceRow Row(DefinitionSourceState s) => new(s.Id, s.Title, s.Kind, s.Mode == DefinitionMode.Seed ? "seed" : "code", s.Count,
        s.LastLoadedAt == null ? null : FlowTime.Iso(s.LastLoadedAt.Value), s.Error, s.Kind != "code");

    public string? TitleOf(string source) => _sync.GetState(source)?.Title;

    /// <summary>"Needs attention": the sources that failed their last load.</summary>
    public IReadOnlyList<QdAttentionItem> Attention() =>
        [.. _sync.Errors().Select(e => new QdAttentionItem
        {
            Id = $"{AttentionKind}:{e.Source}", Level = QdAttentionLevels.Error, Title = $"Flow source \"{e.Title}\" failed to load", Detail = e.Message, Time = e.At, Source = AttentionKind,
        })];

    /// <summary>Reloads a source now: 404 unknown, 409 <c>not_reloadable</c> for code, 422 <c>source_error</c> when the load fails (the previous flows stay).</summary>
    public async Task<FlowSourceRow> ReloadAsync(string id, CancellationToken ct = default)
    {
        if (id == CodeSource) throw new FlowsException(409, "not_reloadable", "flows added in code are not reloadable");
        try
        {
            return Row(await _sync.ReloadAsync(id, ct));
        }
        catch (DefinitionSourceNotFoundException)
        {
            throw FlowsException.NotFound("source");
        }
        catch (DefinitionReloadException ex)
        {
            throw new FlowsException(422, "source_error", ex.Message, null, new JsonObject { ["source"] = id });
        }
    }

    // ------------------------------------------------------------ errors

    private void Resolved(string source)
    {
        try
        {
            _options.Notifications?.Invoke()?.Resolve($"{NotificationPrefix}{source}");
        }
        catch (Exception ex)
        {
            _options.Logger?.LogWarning("flows: resolving the notification of source {Source}: {Message}", source, ex.Message);
        }
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];

    private void Raise(string source, string message, bool startup)
    {
        var title = _sync.GetState(source)?.Title ?? source;
        try
        {
            _options.Notifications?.Invoke()?.Notify(new QdNotificationInput
            {
                Key = $"{NotificationPrefix}{source}", Kind = AttentionKind, Severity = QdNotificationSeverities.Error, Title = Cut($"Flow source \"{title}\" failed to load", 200),
                Message = Cut(message, 2000), RequiredPermission = FlowsPermissions.Admin, Data = new JsonObject { ["source"] = source },
            });
        }
        catch (Exception ex)
        {
            _options.Logger?.LogWarning("flows: raising the notification of source {Source}: {Message}", source, ex.Message);
        }
        if (_bus == null || _disposed) return;
        Track(Task.Run(async () =>
        {
            try
            {
                await _bus.PublishAsync(SourceErrorEvent, new Dictionary<string, object?> { ["source"] = source, ["message"] = message, ["startup"] = startup },
                    QdEventAudience.WithPermission(FlowsPermissions.Admin));
            }
            catch (Exception ex)
            {
                _options.Logger?.LogWarning("flows: publishing {Event}: {Message}", SourceErrorEvent, ex.Message);
            }
        }));
    }

    // ------------------------------------------------------------ reading and applying

    private async ValueTask<IReadOnlyList<ResolvedDefinition<SourceFlow>>> ResolveAsync(DefinitionResolveContext<FlowSourceItem> context, CancellationToken ct)
    {
        var (source, items, ownerOf) = (context.Source, context.Items, context.OwnerOf);
        var output = new List<ResolvedDefinition<SourceFlow>>();
        foreach (var item in items)
        {
            var text = item.Text ?? item.Definition?.ToJsonString();
            if (text == null) throw new DefinitionSourceException(item.Detail, "", "the item has neither text nor definition");
            var read = _service.ReadSourceText(text);
            if (read.Errors.Count > 0)
            {
                var first = read.Errors[0];
                throw new DefinitionSourceException(item.Detail, $"line {first.Line}, column {first.Column}", first.Message);
            }
            foreach (var doc in read.Flows)
            {
                if (source.Mode == DefinitionMode.Code) await CheckConflictAsync(source.Id, doc.Name, item.Detail, ownerOf, ct);
                var description = doc.Description ?? "";
                var hash = Sha256(FlowsService.Stable(new JsonObject
                {
                    ["definition"] = doc.Definition.DeepClone(), ["title"] = doc.Title, ["description"] = description, ["enabled"] = doc.Enabled == null ? null : JsonValue.Create(doc.Enabled.Value),
                }));
                output.Add(new ResolvedDefinition<SourceFlow>(doc.Name, hash,
                    new SourceFlow(doc.Name, doc.Title, description, doc.Enabled, (JsonObject)doc.Definition.DeepClone(), source.Id == CodeSource ? null : item.Detail), item.Detail));
            }
        }
        return output;
    }

    private static string Sha256(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>Another code source, or a flow of the Console, already has the name.</summary>
    private async Task CheckConflictAsync(string sourceId, string name, string detail, Func<string, (string Source, string? Detail)?> ownerOf, CancellationToken ct)
    {
        if (ownerOf(name) is { } other)
            throw new DefinitionSourceException(detail, "", $"the name \"{name}\" is also defined by {(other.Source == CodeSource ? "code" : $"source {other.Source}{(other.Detail != null ? $" ({other.Detail})" : "")}")}");
        var existing = await _service.FindForSourceAsync(name, ct);
        if (existing == null) return;
        if (existing.Origin == FlowOrigins.Ui) throw new DefinitionSourceException(detail, "", $"the name \"{name}\" is also used by a flow of the Console");
        // a code flow another source still owns (it has not loaded yet); one whose source is gone is taken over
        if (existing.OriginSource != null && existing.OriginSource != sourceId && _sync.Has(existing.OriginSource) && !existing.Missing)
            throw new DefinitionSourceException(detail, "", $"the name \"{name}\" is also defined by source {existing.OriginSource}");
    }

    private async ValueTask ApplyAsync(DefinitionApplyContext<SourceFlow> context, CancellationToken ct)
    {
        var (source, diff) = (context.Source, context.Diff);
        if (source.Mode == DefinitionMode.Code)
        {
            foreach (var d in diff.Added.Concat(diff.Changed))
            {
                var f = d.Value;
                await _service.ApplySourceFlowAsync(new SourceFlowInput(f.Name, f.Title, f.Description, f.Definition, f.Enabled, d.Hash, source.Id, f.Detail), ct);
            }
            // also flows stored from an earlier run that the source no longer lists (a file deleted while the server was down)
            var listed = diff.All.Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
            var gone = (await _service.SourceFlowNamesAsync(source.Id, ct)).Where(name => !listed.Contains(name)).ToList();
            await _service.MarkSourceFlowsMissingAsync(source.Id, gone, ct);
            return;
        }
        var created = 0;
        foreach (var d in diff.All)
        {
            if (await IsSeededAsync(source.Id, d.Key, ct)) continue;
            if (_sync.OwnerOf(d.Key) is { } owner)
            {
                WarnOnce($"{source.Id}:{d.Key}", $"flows: source {source.Id}: \"{d.Key}\" is skipped, it is a code flow (source {owner.Source})");
                continue;
            }
            var f = d.Value;
            if (!await _service.SeedFlowAsync(new SourceFlowInput(f.Name, f.Title, f.Description, f.Definition, f.Enabled, "", source.Id, f.Detail), ct)) continue;
            await MarkSeededAsync(source.Id, d.Key, ct);
            created++;
        }
        if (created > 0) _options.Logger?.LogInformation("flows: source {Source}: {Count} flow(s) seeded", source.Id, created);
    }

    private void WarnOnce(string key, string message)
    {
        lock (_lock)
        {
            if (!_warned.Add(key)) return;
        }
        _options.Logger?.LogWarning("{Message}", message);
    }

    // ------------------------------------------------------------ seeded names (seeded:<source>)

    private bool PersistSeededNames => !string.IsNullOrEmpty(_options.StateDir) && _options.Store.Kind != "memory";

    private string SeededFile => Path.Combine(_options.StateDir!, "seeded.json");

    private async Task<HashSet<string>> SeededNamesAsync(string source, CancellationToken ct)
    {
        if (_seeded == null)
        {
            _seeded = [];
            if (PersistSeededNames)
            {
                try
                {
                    var parsed = JsonNode.Parse(await File.ReadAllTextAsync(SeededFile, ct)) as JsonObject;
                    foreach (var (key, value) in parsed ?? [])
                        if (value is JsonArray list)
                            _seeded[key.StartsWith("seeded:", StringComparison.Ordinal) ? key["seeded:".Length..] : key] =
                                [.. list.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>()];
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    // none yet
                }
            }
        }
        if (!_seeded.TryGetValue(source, out var set)) _seeded[source] = set = [];
        return set;
    }

    private async Task<bool> IsSeededAsync(string source, string name, CancellationToken ct)
    {
        await _seededGate.WaitAsync(ct);
        try
        {
            return (await SeededNamesAsync(source, ct)).Contains(name);
        }
        finally
        {
            _seededGate.Release();
        }
    }

    private async Task MarkSeededAsync(string source, string name, CancellationToken ct)
    {
        await _seededGate.WaitAsync(ct);
        try
        {
            (await SeededNamesAsync(source, ct)).Add(name);
            if (!PersistSeededNames) return;
            var body = new JsonObject();
            foreach (var (key, names) in _seeded!.OrderBy(e => e.Key, StringComparer.Ordinal)) body[$"seeded:{key}"] = new JsonArray([.. names.Order(StringComparer.Ordinal).Select(n => (JsonNode?)JsonValue.Create(n))]);
            try
            {
                Directory.CreateDirectory(_options.StateDir!);
                await File.WriteAllTextAsync(SeededFile, body.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _options.Logger?.LogWarning("flows: the seeded names could not be kept: {Message}", ex.Message);
            }
        }
        finally
        {
            _seededGate.Release();
        }
    }
}

/// <summary>Starts the definition sources when the host starts (a source with <c>FailOnError</c> that fails stops it), follows <c>server:plugins-changed</c> and disposes them on stop.</summary>
internal sealed class FlowSourcesHost(FlowSources sources, IQdEventBus bus, ILogger? logger = null) : IHostedService
{
    private IDisposable? _subscription;
    private readonly ConcurrentDictionary<Task, byte> _collecting = new();

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await sources.StartAsync(cancellationToken);
        _subscription = bus.ForSource(FlowsEvents.Source)!.Subscribe(FlowPluginStepsStarter.PluginsChangedEvent, (_, _) =>
        {
            var task = Task.Run(async () =>
            {
                try
                {
                    await sources.CollectPluginSourcesAsync(late: true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning("flows: collecting the plugin definition sources: {Message}", ex.Message);
                }
            });
            _collecting[task] = 0;
            task.ContinueWith(t => _collecting.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return Task.CompletedTask;
        }, new QdEventSubscribeOptions { Title = "Collects the steps and definition sources other plugins share", System = true });
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _subscription = null;
        try { await Task.WhenAll(_collecting.Keys.ToArray()).WaitAsync(cancellationToken); } catch (Exception) { /* logged where it happened */ }
        await sources.DisposeAsync();
    }
}

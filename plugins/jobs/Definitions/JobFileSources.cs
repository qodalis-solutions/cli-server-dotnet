using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Definitions;

namespace Qodalis.Server.Plugin.Jobs.Definitions;

/// <summary>The built-in sources of job files (<c>*.job.yaml</c>, <c>*.job.yml</c>, <c>*.job.json</c>). A job file is always read-only: there is no definition mode.</summary>
public static class JobDefinitionSources
{
    public static readonly IReadOnlyList<string> FileExtensions = [".job.yaml", ".job.yml", ".job.json"];

    private static FileSourceOptions Files(JobFilesOptions o) => new() { Id = o.Id, Title = o.Title, Mode = DefinitionMode.Code, FailOnError = o.FailOnError, Extensions = FileExtensions, BaseDir = o.BaseDir };

    /// <summary>Job files by path or glob (<c>*</c>, <c>**</c>). Watched.</summary>
    public static IDefinitionSource<FileItem> FromFiles(IEnumerable<string> patterns, JobFilesOptions? options = null) => new FilesDefinitionTextSource(patterns, Files(options ?? new()));

    /// <summary>Every job file of a directory (and its sub-directories with <c>Recursive</c>). Watched.</summary>
    public static IDefinitionSource<FileItem> FromDirectory(string directory, JobFilesOptions? options = null)
    {
        options ??= new();
        return new DirectoryDefinitionTextSource(directory, new DirectorySourceOptions
        {
            Id = options.Id, Title = options.Title, Mode = DefinitionMode.Code, FailOnError = options.FailOnError, Extensions = FileExtensions, BaseDir = options.BaseDir, Recursive = options.Recursive,
        });
    }

    /// <summary>The <c>jobs/</c> folder of a package directory (the directory itself when it has none). The id is <c>embedded.&lt;name&gt;</c>.</summary>
    public static IDefinitionSource<FileItem> FromPackageDirectory(string directory, JobFilesOptions? options = null)
    {
        options ??= new();
        return new FolderDefinitionTextSource(directory, options.Folder, Files(options));
    }

    /// <summary>The job resources of an assembly (names ending <c>.job.yaml</c>, <c>.job.yml</c> or <c>.job.json</c>, optionally starting with a prefix).</summary>
    public static IDefinitionSource<FileItem> FromEmbedded(Assembly assembly, string? prefix = null, JobFilesOptions? options = null) =>
        new EmbeddedDefinitionTextSource(assembly, prefix, Files(options ?? new()));
}

/// <summary>The options of the built-in job file sources.</summary>
public sealed record JobFilesOptions
{
    public string? Id { get; init; }
    public string? Title { get; init; }
    public bool FailOnError { get; init; } = true;

    /// <summary>Relative patterns resolve from here (default: the current directory).</summary>
    public string? BaseDir { get; init; }

    /// <summary>Directory sources: also read the sub-directories.</summary>
    public bool Recursive { get; init; }

    /// <summary>Folder sources: the folder of the package directory (default <c>jobs</c>).</summary>
    public string Folder { get; init; } = "jobs";
}

/// <summary>The sources the plugin settings describe: the signature of the settings that made them, so a change rebuilds them (a no-op when it is the same).</summary>
public sealed class JobDefinitionSettings(Func<(string Signature, IReadOnlyList<IDefinitionSource<FileItem>> Sources)> factory)
{
    internal Func<(string Signature, IReadOnlyList<IDefinitionSource<FileItem>> Sources)> Factory { get; } = factory;

    internal Action? OnChanged { get; set; }

    public void Changed() => OnChanged?.Invoke();
}

/// <summary>A source row: the state of one definition source.</summary>
public sealed record JobSourceRow(string Id, string Title, string Kind, int Jobs, DateTimeOffset? LastLoadedAt, string? Error);

/// <summary>What <see cref="JobFileSources"/> needs.</summary>
public sealed class JobFileSourcesOptions
{
    public required JobDefinitionsService Service { get; init; }
    public Func<IQdNotifications?>? Notifications { get; init; }
    public IQdEventBus? EventBus { get; init; }
    public ILogger? Logger { get; init; }
    public TimeProvider? TimeProvider { get; init; }
    public TimeSpan? WatchDebounce { get; init; }
}

/// <summary>
/// Jobs from files (contract section 17 and 12): <c>*.job.yaml</c>, <c>*.job.yml</c>, <c>*.job.json</c> by path, glob or directory. The loading, diffing, watching and
/// error handling is the shared <see cref="DefinitionSourceSync{TItem, T}"/> of the abstractions. A file job is read-only (<c>origin: file</c>), follows its file, and keeps the
/// last good version when the file breaks.
/// </summary>
public sealed class JobFileSources : IDisposable, IAsyncDisposable
{
    public const string AttentionKind = "jobs.source";
    public const string NotificationPrefix = "jobs:source:";
    public const string SourceErrorEvent = "job:source-error";

    private readonly JobFileSourcesOptions _options;
    private readonly JobDefinitionsService _service;
    private readonly IQdEventBus? _bus;
    private readonly DefinitionSourceSync<FileItem, JsonObject> _sync;
    private readonly ConcurrentDictionary<Task, byte> _background = new();
    private readonly CancellationTokenSource _stopping = new();
    private JobDefinitionSettings? _settings;
    private string? _settingsSignature;
    private bool _started;
    private bool _disposed;

    public JobFileSources(JobFileSourcesOptions options)
    {
        _options = options;
        _service = options.Service;
        _bus = options.EventBus.ForSource(JobsEvents.Source);
        _sync = new DefinitionSourceSync<FileItem, JsonObject>(new DefinitionSourceSyncOptions<FileItem, JsonObject>
        {
            Label = "Jobs",
            Resolve = ResolveAsync,
            Apply = (context, _) =>
            {
                foreach (var d in context.Diff.Added.Concat(context.Diff.Changed)) _service.ApplyFileJob(d.Value, context.Source.Id, d.Detail ?? "");
                foreach (var d in context.Diff.Removed) _service.RemoveFileJob(d.Key);
                return ValueTask.CompletedTask;
            },
            OnError = e => Raise(e.Source, e.Message, e.Startup),
            OnRecovered = source => Resolved(source),
            OnRemoved = (_, removed) =>
            {
                foreach (var d in removed) _service.RemoveFileJob(d.Key);
                return ValueTask.CompletedTask;
            },
            Warn = m => options.Logger?.LogWarning("{Message}", m),
            Info = m => options.Logger?.LogInformation("{Message}", m),
            Time = options.TimeProvider ?? TimeProvider.System,
            WatchDebounce = options.WatchDebounce ?? TimeSpan.FromMilliseconds(DefinitionSourceIds.DebounceMilliseconds),
            ItemFingerprint = FileItem.Fingerprint,
        });
    }

    /// <summary>Adds a source before the start; it loads with the others.</summary>
    public void Add(IDefinitionSource<FileItem> source, string? group = null)
    {
        if (_started) throw new InvalidOperationException("definition sources are added before the plugin starts");
        _sync.Add(source, group);
    }

    /// <summary>Adds a source after the start: loaded at once with reload semantics (a fault is reported, not thrown).</summary>
    public async Task AddLateAsync(IDefinitionSource<FileItem> source, string? group = null, CancellationToken ct = default)
    {
        if (_started) await _sync.AddLateAsync(source, group, ct);
        else _sync.Add(source, group);
    }

    public Task RemoveGroupAsync(string group, CancellationToken ct = default) => _sync.RemoveGroupAsync(group, ct);

    public bool HasSource(string id) => _sync.Has(id);

    /// <summary>The sources the plugin settings describe; rebuilt by <see cref="RefreshSettingsSourcesAsync"/> when a setting changes.</summary>
    public void UseSettingsSources(JobDefinitionSettings settings)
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
                _options.Logger?.LogWarning("jobs: definition settings: {Message}", ex.Message);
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
                    _options.Logger?.LogWarning("jobs: definition source {Source}: {Message}", source.Id, ex.Message);
                }
            }
            else _sync.Add(source, "settings");
        }
    }

    /// <summary>Loads every source; a fault of one with <c>FailOnError</c> throws (the plugin then fails to start).</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _sync.StartAsync(ct);
        _started = true;
        try
        {
            _options.Notifications?.Invoke()?.ResolveMissing(NotificationPrefix, _sync.Errors().Select(e => $"{NotificationPrefix}{e.Source}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _options.Logger?.LogWarning("jobs: resolving the source notifications: {Message}", ex.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stopping.Cancel(); } catch (ObjectDisposedException) { }
        _sync.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await WhenIdleAsync();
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

    public IReadOnlyList<JobSourceRow> List() => [.. _sync.List().Select(s => new JobSourceRow(s.Id, s.Title, s.Kind, s.Count, s.LastLoadedAt, s.Error))];

    /// <summary>Reloads one source now (a failing load throws <see cref="DefinitionReloadException"/>, the previous jobs stay).</summary>
    public async Task<JobSourceRow> ReloadAsync(string id, CancellationToken ct = default)
    {
        var s = await _sync.ReloadAsync(id, ct);
        return new JobSourceRow(s.Id, s.Title, s.Kind, s.Count, s.LastLoadedAt, s.Error);
    }

    /// <summary>"Needs attention": the sources that failed their last load.</summary>
    public IReadOnlyList<QdAttentionItem> Attention() =>
        [.. _sync.Errors().Select(e => new QdAttentionItem
        {
            Id = $"{AttentionKind}:{e.Source}", Level = QdAttentionLevels.Error, Title = $"Job source \"{e.Title}\" failed to load", Detail = e.Message, Time = e.At, Source = AttentionKind,
        })];

    // ------------------------------------------------------------ errors

    private void Resolved(string source)
    {
        try
        {
            _options.Notifications?.Invoke()?.Resolve($"{NotificationPrefix}{source}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _options.Logger?.LogWarning("jobs: resolving the notification of source {Source}: {Message}", source, ex.Message);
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
                Key = $"{NotificationPrefix}{source}", Kind = AttentionKind, Severity = QdNotificationSeverities.Error, Title = Cut($"Job source \"{title}\" failed to load", 200),
                Message = Cut(message, 2000), RequiredPermission = JobsPermissions.Manage, Data = new JsonObject { ["source"] = source },
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _options.Logger?.LogWarning("jobs: raising the notification of source {Source}: {Message}", source, ex.Message);
        }
        if (_bus == null || _disposed) return;
        Track(Task.Run(async () =>
        {
            try
            {
                await _bus.PublishAsync(SourceErrorEvent, new Dictionary<string, object?> { ["source"] = source, ["message"] = message, ["startup"] = startup },
                    QdEventAudience.WithPermission(JobsPermissions.Manage));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _options.Logger?.LogWarning("jobs: publishing {Event}: {Message}", SourceErrorEvent, ex.Message);
            }
        }));
    }

    // ------------------------------------------------------------ reading

    /// <summary>The definition as text with its keys sorted, so the same job hashes the same whatever the order of its file.</summary>
    private static string Stable(JsonNode? value) => value switch
    {
        JsonArray a => $"[{string.Join(',', a.Select(Stable))}]",
        JsonObject o => "{" + string.Join(',', o.Where(p => p.Value != null).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{JsonValue.Create(p.Key)!.ToJsonString()}:{Stable(p.Value)}")) + "}",
        null => "null",
        _ => value.ToJsonString(),
    };

    private async ValueTask<IReadOnlyList<ResolvedDefinition<JsonObject>>> ResolveAsync(DefinitionResolveContext<FileItem> context, CancellationToken ct)
    {
        var output = new List<ResolvedDefinition<JsonObject>>();
        foreach (var item in context.Items)
        {
            var read = JobYaml.Read(item.Text, _service.FileContext());
            if (read.Errors.Count > 0)
            {
                var first = read.Errors[0];
                throw new DefinitionSourceException(item.Detail, $"line {first.Line}, column {first.Column}", first.Message);
            }
            foreach (var job in read.Jobs)
            {
                if (context.OwnerOf(job.Name) is { } other)
                    throw new DefinitionSourceException(item.Detail, "", $"the name \"{job.Name}\" is also defined by source {other.Source}{(other.Detail != null ? $" ({other.Detail})" : "")}");
                if (await _service.HasUiJobAsync(job.Name, ct)) throw new DefinitionSourceException(item.Detail, "", $"the name \"{job.Name}\" is also used by a job of the Console");
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Stable(job.Definition)))).ToLowerInvariant();
                output.Add(new ResolvedDefinition<JsonObject>(job.Name, hash, job.Definition, item.Detail));
            }
        }
        return output;
    }
}

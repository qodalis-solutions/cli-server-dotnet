using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Health;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>One definition source as the API lists it (<c>GET /reports/definition-sources</c>).</summary>
public sealed class ReportDefinitionSourceInfo
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";

    /// <summary><c>code</c>, <c>plugins</c>, <c>configuration</c>, <c>files</c>, <c>directory</c>, <c>embedded</c>, <c>url</c> or <c>custom</c>.</summary>
    public string Kind { get; set; } = "";

    /// <summary><c>code</c> or <c>seed</c>.</summary>
    public string Mode { get; set; } = "code";

    public int Reports { get; set; }
    public string? LastLoadedAt { get; set; }

    /// <summary>The last fault (the previous set stays in use); null when the last load worked.</summary>
    public string? Error { get; set; }
}

internal sealed class SourceState
{
    public required IReportDefinitionSource Source { get; init; }
    public required string Kind { get; init; }
    public bool FailOnError { get; init; } = true;
    public bool FromSettings { get; init; }
    public Dictionary<string, ReportDefinition> Loaded { get; set; } = [];
    public DateTimeOffset? LastLoadedAt { get; set; }
    public DateTimeOffset? ErrorAt { get; set; }
    public string? Error { get; set; }
    public IDisposable? Watching { get; set; }
    public Timer? Debounce { get; set; }
    public string Id => Source.Id;
}

/// <summary>The ids a seed source made Console reports of, per source (kept in the plugin's state folder), so a deleted one is not made again.</summary>
internal sealed class SeededIds(string? stateDir, bool persist)
{
    private readonly object _gate = new();
    private Dictionary<string, HashSet<string>>? _all;

    private string? PathOf => stateDir == null || !persist ? null : Path.Combine(stateDir, "seeded.json");

    private Dictionary<string, HashSet<string>> Load()
    {
        if (_all != null) return _all;
        _all = [];
        try
        {
            if (PathOf is { } p && File.Exists(p))
                foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(p)) ?? []) _all[k.StartsWith("seeded:", StringComparison.Ordinal) ? k[7..] : k] = [.. v];
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
        }
        return _all;
    }

    public bool Has(string source, string id)
    {
        lock (_gate) return Load().TryGetValue(source, out var set) && set.Contains(id);
    }

    public void Add(string source, string id)
    {
        lock (_gate)
        {
            var all = Load();
            if (!all.TryGetValue(source, out var set)) all[source] = set = [];
            if (!set.Add(id)) return;
            if (PathOf is not { } p) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllText(p, JsonSerializer.Serialize(all.ToDictionary(kv => $"seeded:{kv.Key}", kv => kv.Value.Order(StringComparer.Ordinal).ToList())));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}

public sealed partial class ReportsService
{
    public const string SourceErrorEvent = "reports:source-error";

    private readonly List<SourceState> _sources = [];
    private readonly SemaphoreSlim _sourcesGate = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _owners = new();
    private SeededIds? _seeded;
    private string? _settingsFingerprint;
    private Timer? _settingsTimer;
    private DateTimeOffset? _startedAt;
    private bool _started;
    private string _addOrigin = "code";

    /// <summary>The seeded ids are kept in the state folder only with a durable store: with the in-memory one the reports are gone after a restart and may be seeded again.</summary>
    private SeededIds Seeded => _seeded ??= new SeededIds(_options.StateDir, Store is not InMemoryReportsStore);

    private ReportDefinitionLoadContext LoadContext() => new()
    {
        Logger = _services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Reports") ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
        Services = _services,
        StateDir = _options.StateDir,
        ContentRoot = _services.GetService<IHostEnvironment>()?.ContentRootPath ?? Directory.GetCurrentDirectory(),
    };

    // ------------------------------------------------------------ start and stop

    /// <summary>
    /// Builds the definition sources (code options, DI, the settings) and loads each. A fault in a source whose <c>failOnError</c> is true
    /// (the default but for a URL) throws: the server does not start. Then every source is watched.
    /// </summary>
    internal async Task StartDefinitionSourcesAsync(CancellationToken ct)
    {
        _startedAt = Now;
        var ctx = LoadContext();
        var ids = new HashSet<string>(StringComparer.Ordinal) { "code", "plugins" };
        void Add(SourceState st)
        {
            if (!ids.Add(st.Id)) throw new InvalidOperationException($"Reports: the definition source id \"{st.Id}\" is used twice");
            if (st.Source is IReportsAttachedSource a) a.Attach(ctx);
            if (st.Source is IReportsTimedSource t) t.Time = _time;
            _sources.Add(st);
        }
        foreach (var r in _options.DefinitionSources)
        {
            var source = r.Create(_services);
            Add(new SourceState { Source = source, Kind = (source as IReportsSourceKind)?.Kind ?? "custom", FailOnError = r.FailOnError });
        }
        foreach (var source in _services.GetServices<IReportDefinitionSource>()) Add(new SourceState { Source = source, Kind = (source as IReportsSourceKind)?.Kind ?? "custom" });
        foreach (var st in _sources)
        {
            CheckSourceId(st.Source);
            if (st.Id is "code" or "plugins") throw new InvalidOperationException($"Reports: the definition source id \"{st.Id}\" is taken");
        }
        foreach (var st in SettingsSources(Settings, ids, ctx)) _sources.Add(st);
        _settingsFingerprint = Fingerprint(Settings);

        foreach (var st in _sources.ToList()) await LoadStateAsync(st, true, ct);
        foreach (var st in _sources) StartWatching(st);
        _started = true;
        _settingsTimer = new Timer(_ => _ = SyncSettingsSafeAsync(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public void AddDefinitionSource(IReportDefinitionSource source, bool failOnError = false) =>
        _ = AddDefinitionSourceAsync(source, failOnError).ContinueWith(t => Warn($"adding the definition source \"{source.Id}\" failed", t.Exception?.GetBaseException()), TaskContinuationOptions.OnlyOnFaulted);

    public async Task AddDefinitionSourceAsync(IReportDefinitionSource source, bool failOnError = false)
    {
        if (!_started)
        {
            _options.DefinitionSources.Add(new(_ => source, failOnError));
            return;
        }
        CheckSourceId(source);
        SourceState st;
        lock (_sources)
        {
            if (source.Id is "code" or "plugins" || _sources.Any(s => s.Id == source.Id)) throw new InvalidOperationException($"Reports: the definition source id \"{source.Id}\" is taken");
            st = new SourceState { Source = source, Kind = (source as IReportsSourceKind)?.Kind ?? "custom", FailOnError = failOnError };
            if (source is IReportsAttachedSource a) a.Attach(LoadContext());
            if (source is IReportsTimedSource t) t.Time = _time;
            _sources.Add(st);
        }
        await LoadStateAsync(st, false, CancellationToken.None);
        StartWatching(st);
    }

    private static void CheckSourceId(IReportDefinitionSource source)
    {
        if (!ReportsModel.IdPattern().IsMatch(source.Id))
            throw new InvalidOperationException($"Reports: \"{source.Id}\" is not a valid definition source id (^[a-z0-9][a-z0-9._-]{{0,63}}$)");
    }

    internal void StopDefinitionSources()
    {
        _settingsTimer?.Dispose();
        _settingsTimer = null;
        foreach (var st in _sources) StopState(st);
    }

    private static void StopState(SourceState st)
    {
        st.Watching?.Dispose();
        st.Watching = null;
        st.Debounce?.Dispose();
        st.Debounce = null;
        (st.Source as IDisposable)?.Dispose();
    }

    private void StartWatching(SourceState st)
    {
        st.Watching = ChangeToken.OnChange(
            () => st.Source.Watch() ?? new CancellationChangeToken(CancellationToken.None),
            () =>
            {
                lock (st)
                {
                    st.Debounce?.Dispose();
                    st.Debounce = new Timer(_ => _ = ReloadSafeAsync(st), null, _options.DefinitionDebounceMilliseconds, Timeout.Infinite);
                }
            });
    }

    private async Task ReloadSafeAsync(SourceState st)
    {
        try
        {
            await LoadStateAsync(st, false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Warn($"reloading the definition source \"{st.Id}\" failed", ex);
        }
    }

    // ------------------------------------------------------------ settings

    private static string Fingerprint(ReportsSettings s) =>
        JsonSerializer.Serialize(new { s.DefinitionFiles, s.DefinitionDirectory, s.DefinitionUrls, s.DefinitionUrlToken, s.DefinitionMode });

    private IEnumerable<SourceState> SettingsSources(ReportsSettings s, HashSet<string> ids, ReportDefinitionLoadContext ctx)
    {
        var mode = string.Equals(s.DefinitionMode, "seed", StringComparison.OrdinalIgnoreCase) ? ReportDefinitionMode.Seed : ReportDefinitionMode.Code;
        var made = new List<SourceState>();
        if (s.DefinitionFiles.Count > 0)
            made.Add(new SourceState { Source = new FilesDefinitionSource("settings.files", s.DefinitionFiles, _options.DataDir, mode, "definition files"), Kind = "files", FromSettings = true });
        if (!string.IsNullOrWhiteSpace(s.DefinitionDirectory))
            made.Add(new SourceState { Source = new DirectoryDefinitionSource("settings.directory", s.DefinitionDirectory.Trim(), false, _options.DataDir, mode, "definition directory"), Kind = "directory", FromSettings = true });
        var headers = string.IsNullOrWhiteSpace(s.DefinitionUrlToken) ? null : new Dictionary<string, string> { ["Authorization"] = $"Bearer {s.DefinitionUrlToken.Trim()}" };
        var used = new HashSet<string>();
        foreach (var url in s.DefinitionUrls.Where(u => !string.IsNullOrWhiteSpace(u)))
        {
            var host = Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ? uri.Host : "url";
            var id = $"settings.url.{ReportsSourceNames.Sanitize(host)}";
            for (var n = 2; used.Contains(id); n++) id = $"settings.url.{ReportsSourceNames.Sanitize(host)}-{n}";
            used.Add(id);
            made.Add(new SourceState { Source = new UrlDefinitionSource(id, url.Trim(), TimeSpan.FromMinutes(15), headers, mode), Kind = "url", FailOnError = false, FromSettings = true });
        }
        foreach (var st in made)
        {
            if (!ids.Add(st.Id)) continue;
            if (st.Source is IReportsAttachedSource a) a.Attach(ctx);
            if (st.Source is IReportsTimedSource t) t.Time = _time;
            yield return st;
        }
    }

    /// <summary>Rebuilds the sources the settings make when the settings changed (the Console edits them live).</summary>
    internal async Task SyncSettingsSourcesAsync(CancellationToken ct = default)
    {
        if (!_started) return;
        var settings = Settings;
        var fingerprint = Fingerprint(settings);
        if (fingerprint == _settingsFingerprint) return;
        _settingsFingerprint = fingerprint;
        List<SourceState> old;
        lock (_sources) old = _sources.Where(s => s.FromSettings).ToList();
        foreach (var st in old)
        {
            StopState(st);
            await _sourcesGate.WaitAsync(ct);
            try
            {
                if (st.Source.Mode == ReportDefinitionMode.Code) RemoveFromCode(st, []);
            }
            finally
            {
                _sourcesGate.Release();
            }
            lock (_sources) _sources.Remove(st);
        }
        var ids = new HashSet<string>(_sources.Select(s => s.Id)) { "code", "plugins" };
        var made = SettingsSources(settings, ids, LoadContext()).ToList();
        foreach (var st in made)
        {
            lock (_sources) _sources.Add(st);
            await LoadStateAsync(st, false, ct);
            StartWatching(st);
        }
    }

    private async Task SyncSettingsSafeAsync()
    {
        try
        {
            await SyncSettingsSourcesAsync();
        }
        catch (Exception ex)
        {
            Warn("rebuilding the definition sources from the settings failed", ex);
        }
    }

    // ------------------------------------------------------------ loading

    private static string SourceMessage(SourceState st, Exception ex) => $"Reports: source {st.Id}: {ex.Message}";

    private async Task LoadStateAsync(SourceState st, bool startup, CancellationToken ct)
    {
        string? publish = null;
        await _sourcesGate.WaitAsync(ct);
        try
        {
            try
            {
                var loaded = await st.Source.LoadAsync(LoadContext(), ct);
                var set = Validated(st, loaded);
                var summary = await ApplyAsync(st, set, ct);
                st.LastLoadedAt = Now;
                st.Error = null;
                st.ErrorAt = null;
                if (!startup && summary != "") _logger?.LogInformation("reports: definition source {Source} reloaded: {Summary}", st.Id, summary);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var message = SourceMessage(st, ex);
                if (startup && st.FailOnError) throw new InvalidOperationException(message, ex);
                var distinct = st.Error != message;
                st.Error = message;
                st.ErrorAt = Now;
                if (distinct)
                {
                    _logger?.LogError("{Message}", message + (startup ? " (its reports are left out)" : " (the previous set stays)"));
                    publish = message;
                }
            }
        }
        finally
        {
            _sourcesGate.Release();
        }
        if (publish != null) await PublishSourceErrorAsync(st, publish, startup);
    }

    private async Task PublishSourceErrorAsync(SourceState st, string message, bool startup)
    {
        if ((_services.GetService(typeof(IQdEventBus)) as IQdEventBus).ForSource(ReportsEvents.Source) is not { } bus) return;
        try
        {
            await bus.PublishAsync(SourceErrorEvent, new Dictionary<string, object?> { ["source"] = st.Id, ["message"] = message, ["startup"] = startup }, QdEventAudience.WithPermission(ReportsPermissions.Admin));
        }
        catch (Exception ex)
        {
            Warn("publishing the definition source error failed", ex);
        }
    }

    /// <summary>The definitions a source returned, checked like <c>AddReport</c>'s and made ready (origin fields set), unique by id.</summary>
    private Dictionary<string, ReportDefinition> Validated(SourceState st, IReadOnlyList<ReportDefinition> loaded)
    {
        var set = new Dictionary<string, ReportDefinition>(StringComparer.Ordinal);
        foreach (var raw in loaded)
        {
            var detail = raw.OriginDetail;
            ReportDefinition def;
            try
            {
                def = ReportsValidation.Validate(raw);
            }
            catch (ReportException e) when (e.Code == "invalid_definition")
            {
                throw new ReportDefinitionSourceException(detail, e.Extra.TryGetValue("path", out var p) ? p?.ToString() : "", e.Message);
            }
            def.Origin = "code";
            if (def.Version < 1) def.Version = 1;
            def.OriginSource = st.Id;
            def.OriginTitle = st.Source.Title ?? st.Id;
            def.OriginDetail = detail;
            if (set.TryGetValue(def.Id, out var first)) throw new ReportDefinitionSourceException(detail, "id", $"duplicate id \"{def.Id}\" (also in {first.OriginDetail})");
            set[def.Id] = def;
        }
        return set;
    }

    private string Describe(string owner, string id) => owner switch
    {
        "code" or "plugins" => owner,
        _ => $"source {owner}" + (_sources.FirstOrDefault(s => s.Id == owner)?.Loaded.GetValueOrDefault(id)?.OriginDetail is { Length: > 0 } detail ? $" ({detail})" : ""),
    };

    private static string Summary(int added, int changed, int removed) =>
        added + changed + removed == 0 ? "" : $"{added} added, {changed} changed, {removed} removed";

    private async Task<string> ApplyAsync(SourceState st, Dictionary<string, ReportDefinition> set, CancellationToken ct)
    {
        if (st.Source.Mode == ReportDefinitionMode.Seed)
        {
            st.Loaded = set;
            var made = 0;
            foreach (var def in set.Values)
            {
                if (_codeReports.ContainsKey(def.Id))
                {
                    WarnOnce($"seed:{st.Id}:{def.Id}", $"the source \"{st.Id}\" seeds \"{def.Id}\", which is a code report: skipped");
                    continue;
                }
                if (Seeded.Has(st.Id, def.Id) || await Store.GetDefinitionAsync(def.Id, ct) != null) continue;
                var seeded = Stamp(def, ReportsCaller.System(), 1, null, def);
                if (!await Store.SaveDefinitionAsync(seeded, null, ct)) continue;
                Seeded.Add(st.Id, def.Id);
                made++;
                await AuditAsync("reports.report.seed", ReportsCaller.System($"definition source {st.Id}"), $"reports:report/{def.Id}", $"Report seeded: {def.Title}", new() { ["id"] = def.Id, ["source"] = st.Id });
            }
            return made == 0 ? "" : $"{made} seeded";
        }

        foreach (var def in set.Values)
            if (_owners.TryGetValue(def.Id, out var owner) && owner != st.Id)
                throw new ReportDefinitionSourceException(def.OriginDetail, "id", $"the id \"{def.Id}\" is also defined by {Describe(owner, def.Id)}");
        return RemoveFromCode(st, set);
    }

    /// <summary>Makes <paramref name="set"/> the code reports of a source: adds and replaces, removes the ones it no longer has.</summary>
    private string RemoveFromCode(SourceState st, Dictionary<string, ReportDefinition> set)
    {
        int added = 0, changed = 0, removed = 0;
        foreach (var id in st.Loaded.Keys.Where(k => !set.ContainsKey(k)).ToList())
        {
            _codeReports.TryRemove(id, out _);
            _owners.TryRemove(id, out _);
            removed++;
        }
        foreach (var (id, def) in set)
        {
            if (!_codeReports.TryGetValue(id, out var current)) added++;
            else if (JsonSerializer.Serialize(current, ReportsJson.Options) != JsonSerializer.Serialize(def, ReportsJson.Options)) changed++;
            _codeReports[id] = def;
            _owners[id] = st.Id;
        }
        st.Loaded = set;
        return Summary(added, changed, removed);
    }

    // ------------------------------------------------------------ the API's face

    private ReportDefinitionSourceInfo InfoOf(SourceState st) => new()
    {
        Id = st.Id,
        Title = st.Source.Title ?? st.Id,
        Kind = st.Kind,
        Mode = st.Source.Mode == ReportDefinitionMode.Seed ? "seed" : "code",
        Reports = st.Loaded.Count,
        LastLoadedAt = st.LastLoadedAt is { } t ? Iso(t) : null,
        Error = st.Error,
    };

    public async Task<IReadOnlyList<ReportDefinitionSourceInfo>> DefinitionSourcesAsync(ReportsCaller caller, CancellationToken ct = default)
    {
        Require(caller, ReportsPermissions.Admin);
        await SyncSettingsSafeAsync();
        var list = new List<ReportDefinitionSourceInfo>
        {
            new() { Id = "code", Title = "code", Kind = "code", Reports = _owners.Count(o => o.Value == "code"), LastLoadedAt = _startedAt is { } s ? Iso(s) : null },
            new() { Id = "plugins", Title = "plugins", Kind = "plugins", Reports = _owners.Count(o => o.Value == "plugins"), LastLoadedAt = _startedAt is { } p ? Iso(p) : null },
        };
        lock (_sources) list.AddRange(_sources.Select(InfoOf));
        return list;
    }

    /// <summary>Loads one source now; a fault comes back in the row's <c>error</c> (the previous set stays).</summary>
    public async Task<ReportDefinitionSourceInfo> ReloadDefinitionSourceAsync(string id, ReportsCaller caller, CancellationToken ct = default)
    {
        Require(caller, ReportsPermissions.Admin);
        SourceState? st;
        lock (_sources) st = _sources.FirstOrDefault(s => s.Id == id);
        if (st == null)
        {
            if (id is "code" or "plugins") throw ReportException.Of("not_reloadable", $"the source \"{id}\" has nothing to reload");
            throw ReportException.Of("not_found", $"the definition source \"{id}\" does not exist");
        }
        await LoadStateAsync(st, false, ct);
        if (st.Error != null) throw ReportException.Of("source_error", st.Error, ("source", id));
        return InfoOf(st);
    }

    /// <summary>The "needs attention" items: one per source whose last load failed.</summary>
    internal IReadOnlyList<QdAttentionItem> SourceAttention()
    {
        lock (_sources)
            return _sources.Where(s => s.Error != null).Select(s => new QdAttentionItem
            {
                Id = $"reports.source:{s.Id}",
                Level = QdAttentionLevels.Error,
                Title = $"Report source \"{s.Source.Title ?? s.Id}\" failed to load",
                Detail = s.Error,
                Time = s.ErrorAt,
                Path = "/reports",
                Source = "reports.source",
            }).ToList();
    }
}

/// <summary>"Needs attention" from the reports plugin: a definition source that failed to (re)load (kind <c>reports.source</c>, cleared by the next good load).</summary>
internal sealed class ReportsAttentionProvider(IServiceProvider services) : IQdAttentionProvider
{
    public string Source => "reports.source";

    public Task<IReadOnlyList<QdAttentionItem>> GetAsync(CancellationToken cancellationToken) =>
        Task.FromResult(services.GetService<ReportsService>()?.SourceAttention() ?? []);
}

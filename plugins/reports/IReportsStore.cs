namespace Qodalis.Server.Plugin.Reports;

/// <summary>The reports plugin's storage: in memory (default) or a database's tables (<c>QdReport*</c>, contract section 9).</summary>
public interface IReportsStore
{
    /// <summary>Completes once the store is usable (the tables exist).</summary>
    Task EnsureReadyAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ReportDefinition>> ListDefinitionsAsync(CancellationToken cancellationToken = default);
    Task<ReportDefinition?> GetDefinitionAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Inserts (<paramref name="expectedVersion"/> null) or updates when the stored version is <paramref name="expectedVersion"/>; false when it is not (stale) or the id exists on insert.</summary>
    Task<bool> SaveDefinitionAsync(ReportDefinition definition, int? expectedVersion = null, CancellationToken cancellationToken = default);
    Task<bool> DeleteDefinitionAsync(string id, CancellationToken cancellationToken = default);

    Task SaveRunAsync(StoredRun run, CancellationToken cancellationToken = default);

    /// <summary>Replaces the files list of a stored run, and its rows when <paramref name="data"/> is given.</summary>
    Task UpdateRunAsync(string id, List<ReportFile>? files, Dictionary<string, List<object?[]>>? data, CancellationToken cancellationToken = default);
    Task<StoredRun?> GetRunAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Overwrites a stored run (a run handed to a worker finishing: status, summary, rows, files); nothing when it does not exist.</summary>
    Task ReplaceRunAsync(StoredRun run, CancellationToken cancellationToken = default);

    /// <summary>The runs handed to workers in these statuses (<c>queued</c>, <c>running</c>), oldest first.</summary>
    Task<IReadOnlyList<StoredRun>> ListWorkAsync(IReadOnlyCollection<string> statuses, int limit, CancellationToken cancellationToken = default);

    /// <summary>Takes a <c>queued</c> run for <paramref name="worker"/>: true when this call took it (atomic: two workers never both win).</summary>
    Task<bool> ClaimRunAsync(string id, string worker, CancellationToken cancellationToken = default);

    /// <summary>Writes (replaces) a worker's heartbeat row.</summary>
    Task SaveWorkerAsync(ReportWorker worker, CancellationToken cancellationToken = default);
    Task DeleteWorkerAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ReportWorker>> ListWorkersAsync(CancellationToken cancellationToken = default);

    /// <summary>A report's runs, newest first.</summary>
    Task<(IReadOnlyList<StoredRun> Items, int Total)> ListRunsAsync(string reportId, int skip, int take, CancellationToken cancellationToken = default);

    /// <summary>Deletes the runs started before <paramref name="before"/> (ISO text), or all of a report's with <paramref name="reportId"/>; returns their ids (for their files).</summary>
    Task<IReadOnlyList<string>> DeleteRunsAsync(string? before = null, string? reportId = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ReportSchedule>> ListSchedulesAsync(string? reportId = null, CancellationToken cancellationToken = default);
    Task<ReportSchedule?> GetScheduleAsync(string id, CancellationToken cancellationToken = default);
    Task SaveScheduleAsync(ReportSchedule schedule, CancellationToken cancellationToken = default);
    Task<bool> DeleteScheduleAsync(string id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ListFavoritesAsync(string userId, CancellationToken cancellationToken = default);
    Task SetFavoriteAsync(string userId, string reportId, bool favorite, CancellationToken cancellationToken = default);
    Task DeleteFavoritesAsync(string reportId, CancellationToken cancellationToken = default);

    /// <summary>
    /// A setting shared by every process on this store: inserts <paramref name="candidate"/> under <paramref name="key"/> when there is no
    /// row yet (atomically, so two processes starting together agree) and returns the stored value. Null (the default) for a store that is not
    /// shared between processes; the signed links' secret then stays in the plugin's state directory.
    /// </summary>
    Task<string?> EnsureSharedSettingAsync(string key, string candidate, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
}

/// <summary>Keeps everything in memory (lost on a restart).</summary>
public sealed class InMemoryReportsStore : IReportsStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _definitions = [];
    private readonly Dictionary<string, string> _runs = [];
    private readonly Dictionary<string, string> _schedules = [];
    private readonly Dictionary<string, HashSet<string>> _favorites = [];
    private readonly Dictionary<string, string> _workers = [];
    private readonly Dictionary<string, string> _claims = [];

    // stored as JSON text: what a caller gets is a copy, like a database
    private static string Ser<T>(T v) => System.Text.Json.JsonSerializer.Serialize(v, ReportsJson.Options);
    private static T De<T>(string s) => System.Text.Json.JsonSerializer.Deserialize<T>(s, ReportsJson.Options)!;

    public Task EnsureReadyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<ReportDefinition>> ListDefinitionsAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<ReportDefinition>>(_definitions.Values.Select(De<ReportDefinition>).ToList());
    }

    public Task<ReportDefinition?> GetDefinitionAsync(string id, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult(_definitions.TryGetValue(id, out var d) ? De<ReportDefinition>(d) : null);
    }

    public Task<bool> SaveDefinitionAsync(ReportDefinition definition, int? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var current = _definitions.TryGetValue(definition.Id, out var c) ? De<ReportDefinition>(c) : null;
            if (expectedVersion == null ? current != null : current?.Version != expectedVersion) return Task.FromResult(false);
            _definitions[definition.Id] = Ser(definition);
            return Task.FromResult(true);
        }
    }

    public Task<bool> DeleteDefinitionAsync(string id, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult(_definitions.Remove(id));
    }

    public Task SaveRunAsync(StoredRun run, CancellationToken cancellationToken = default)
    {
        lock (_gate) _runs[run.Id] = Ser(run);
        return Task.CompletedTask;
    }

    public Task UpdateRunAsync(string id, List<ReportFile>? files, Dictionary<string, List<object?[]>>? data, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(id, out var s)) return Task.CompletedTask;
            var run = De<StoredRun>(s);
            if (files != null) run.Files = files;
            if (data != null) run.Data = data;
            _runs[id] = Ser(run);
        }
        return Task.CompletedTask;
    }

    public Task ReplaceRunAsync(StoredRun run, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            if (_runs.ContainsKey(run.Id)) _runs[run.Id] = Ser(run);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoredRun>> ListWorkAsync(IReadOnlyCollection<string> statuses, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<StoredRun>>(_runs.Values.Select(De<StoredRun>).Where(r => statuses.Contains(r.Status)).OrderBy(r => r.StartedAt, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal).Take(limit).ToList());
    }

    public Task<bool> ClaimRunAsync(string id, string worker, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(id, out var s)) return Task.FromResult(false);
            var run = De<StoredRun>(s);
            if (run.Status != "queued") return Task.FromResult(false);
            run.Status = "running";
            _runs[id] = Ser(run);
            _claims[id] = worker;
            return Task.FromResult(true);
        }
    }

    public Task SaveWorkerAsync(ReportWorker worker, CancellationToken cancellationToken = default)
    {
        lock (_gate) _workers[worker.Id] = Ser(worker);
        return Task.CompletedTask;
    }

    public Task DeleteWorkerAsync(string id, CancellationToken cancellationToken = default)
    {
        lock (_gate) _workers.Remove(id);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ReportWorker>> ListWorkersAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<ReportWorker>>(_workers.Values.Select(De<ReportWorker>).ToList());
    }

    public Task<StoredRun?> GetRunAsync(string id, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult(_runs.TryGetValue(id, out var r) ? De<StoredRun>(r) : null);
    }

    public Task<(IReadOnlyList<StoredRun> Items, int Total)> ListRunsAsync(string reportId, int skip, int take, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var all = _runs.Values.Select(De<StoredRun>).Where(r => r.ReportId == reportId).OrderByDescending(r => r.StartedAt, StringComparer.Ordinal).ToList();
            return Task.FromResult<(IReadOnlyList<StoredRun>, int)>((all.Skip(skip).Take(take).ToList(), all.Count));
        }
    }

    public Task<IReadOnlyList<string>> DeleteRunsAsync(string? before = null, string? reportId = null, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var ids = _runs.Values.Select(De<StoredRun>)
                .Where(r => (before != null && string.CompareOrdinal(r.StartedAt, before) < 0) || (reportId != null && r.ReportId == reportId)).Select(r => r.Id).ToList();
            foreach (var id in ids) _runs.Remove(id);
            return Task.FromResult<IReadOnlyList<string>>(ids);
        }
    }

    public Task<IReadOnlyList<ReportSchedule>> ListSchedulesAsync(string? reportId = null, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<ReportSchedule>>(_schedules.Values.Select(De<ReportSchedule>).Where(s => reportId == null || s.ReportId == reportId).OrderBy(s => s.CreatedAt, StringComparer.Ordinal).ToList());
    }

    public Task<ReportSchedule?> GetScheduleAsync(string id, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult(_schedules.TryGetValue(id, out var s) ? De<ReportSchedule>(s) : null);
    }

    public Task SaveScheduleAsync(ReportSchedule schedule, CancellationToken cancellationToken = default)
    {
        lock (_gate) _schedules[schedule.Id] = Ser(schedule);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteScheduleAsync(string id, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult(_schedules.Remove(id));
    }

    public Task<IReadOnlyList<string>> ListFavoritesAsync(string userId, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<string>>(_favorites.TryGetValue(userId, out var set) ? set.ToList() : []);
    }

    public Task SetFavoriteAsync(string userId, string reportId, bool favorite, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_favorites.TryGetValue(userId, out var set)) _favorites[userId] = set = [];
            if (favorite) set.Add(reportId);
            else set.Remove(reportId);
        }
        return Task.CompletedTask;
    }

    public Task DeleteFavoritesAsync(string reportId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            foreach (var set in _favorites.Values) set.Remove(reportId);
        return Task.CompletedTask;
    }
}

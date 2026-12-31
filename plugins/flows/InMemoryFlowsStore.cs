using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// Flows in memory (lost on a restart; the default without a database). Keeps the 1,000 newest finished runs and their steps. Every method runs to
/// completion under one lock, so each is atomic. Callers never share objects with the store.
/// </summary>
public sealed class InMemoryFlowsStore : IFlowsStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, FlowRecord> _flows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _hooks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, FlowVersionRecord>> _versions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FlowRunRecord> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedDictionary<int, FlowRunStepRecord>> _steps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _dedup = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FlowActionRecord> _actions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FlowTaskRecord> _tasks = new(StringComparer.Ordinal);

    public string Kind => "memory";

    public Task ReadyAsync(CancellationToken ct = default) => Task.CompletedTask;

    private static Task<T> Done<T>(T value) => Task.FromResult(value);

    private static FlowPage<T> Page<T>(List<T> all, FlowPageRequest paging) => new([.. all.Skip(paging.Skip).Take(paging.Size)], all.Count);

    // ------------------------------------------------------------------ tasks for people

    private static bool Matches(FlowTaskRecord task, FlowTaskMine mine)
    {
        if (task.ClaimedBy?.Id == mine.UserId) return true;
        var have = mine.Keys.ToHashSet();
        return FlowActorRules.Keys(task.Actors).Any(have.Contains);
    }

    public Task<bool> InsertTaskAsync(FlowTaskRecord task, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_tasks.Values.Any(t => t.RunId == task.RunId && t.NodeId == task.NodeId && t.Visit == task.Visit)) return Done(false);
            _tasks[task.Id] = task.Copy();
            return Done(true);
        }
    }

    public Task<FlowTaskRecord?> GetTaskAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_tasks.TryGetValue(id, out var t) ? t.Copy() : null);
    }

    public Task<FlowTaskRecord?> GetTaskByVisitAsync(string runId, string nodeId, int visit, CancellationToken ct = default)
    {
        lock (_lock) return Done(_tasks.Values.FirstOrDefault(t => t.RunId == runId && t.NodeId == nodeId && t.Visit == visit)?.Copy());
    }

    public Task<FlowPage<FlowTaskRecord>> ListTasksAsync(FlowTaskQuery query, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var rows = _tasks.Values
                .Select(t => AsRead(t, query.Now))
                .Where(t => query.Status == null || query.Status.Contains(t.Status))
                .Where(t => string.IsNullOrEmpty(query.Flow) || t.FlowId == query.Flow || t.FlowName == query.Flow)
                .Where(t => string.IsNullOrEmpty(query.Run) || t.RunId == query.Run)
                .Where(t => query.Mine == null || Matches(t, query.Mine))
                .OrderByDescending(t => t.CreatedAt, StringComparer.Ordinal).ThenByDescending(t => t.Id, StringComparer.Ordinal)
                .Select(t => t.Copy()).ToList();
            return Done(Page(rows, query.Paging));
        }
    }

    /// <summary>An open task past its due time reads as expired (the transition itself is written by the sweep or an action).</summary>
    private static FlowTaskRecord AsRead(FlowTaskRecord task, string? now) =>
        now != null && task.Status == FlowTaskStatuses.Open && task.DueAt != null && string.CompareOrdinal(task.DueAt, now) <= 0 ? task with { Status = FlowTaskStatuses.Expired } : task;

    public Task<FlowTaskCounts> CountTasksAsync(FlowTaskMine mine, string? now = null, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var open = _tasks.Values.Where(t => t.Status == FlowTaskStatuses.Open && !(now != null && t.DueAt != null && string.CompareOrdinal(t.DueAt, now) <= 0) && Matches(t, mine)).ToList();
            return Done(new FlowTaskCounts(open.Count, open.Count(t => t.ClaimedBy?.Id == mine.UserId), open.Count(t => t.ClaimedBy != null && t.ClaimedBy.Id != mine.UserId)));
        }
    }

    public Task<IReadOnlyList<string>> OpenTaskPermissionsAsync(CancellationToken ct = default)
    {
        lock (_lock) return Done<IReadOnlyList<string>>([.. _tasks.Values.Where(t => t.Status == FlowTaskStatuses.Open && !string.IsNullOrEmpty(t.Actors.Permission)).Select(t => t.Actors.Permission!).Distinct(StringComparer.Ordinal)]);
    }

    public Task<bool> ClaimTaskAsync(string id, FlowTaskPerson by, string at, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_tasks.TryGetValue(id, out var t) || t.Status != FlowTaskStatuses.Open || (t.ClaimedBy != null && t.ClaimedBy.Id != by.Id)) return Done(false);
            _tasks[id] = t with { ClaimedBy = by, ClaimedAt = at };
            return Done(true);
        }
    }

    public Task<bool> ReleaseTaskAsync(string id, string? byId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_tasks.TryGetValue(id, out var t) || t.Status != FlowTaskStatuses.Open || t.ClaimedBy == null || (byId != null && t.ClaimedBy.Id != byId)) return Done(false);
            _tasks[id] = t with { ClaimedBy = null, ClaimedAt = null };
            return Done(true);
        }
    }

    public Task<bool> CompleteTaskAsync(string id, FlowTaskPerson by, FlowTaskAnswer done, string at, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_tasks.TryGetValue(id, out var t) || t.Status != FlowTaskStatuses.Open || (t.ClaimedBy != null && t.ClaimedBy.Id != by.Id)) return Done(false);
            _tasks[id] = t with
            {
                Status = FlowTaskStatuses.Completed, CompletedBy = by, CompletedAt = at, Outcome = done.Outcome, Values = (JsonObject?)done.Values?.DeepClone(), Comment = done.Comment, RemindAt = null,
            };
            return Done(true);
        }
    }

    public Task<bool> CloseTaskAsync(string id, string status, string at, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_tasks.TryGetValue(id, out var t) || t.Status != FlowTaskStatuses.Open) return Done(false);
            _tasks[id] = t with { Status = status, CompletedAt = at, RemindAt = null };
            return Done(true);
        }
    }

    public Task<IReadOnlyList<FlowTaskRecord>> CloseTasksOfRunAsync(string runId, string at, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var closed = new List<FlowTaskRecord>();
            foreach (var t in _tasks.Values.Where(t => t.RunId == runId && t.Status == FlowTaskStatuses.Open).ToList())
            {
                var next = t with { Status = FlowTaskStatuses.Cancelled, CompletedAt = at, RemindAt = null };
                _tasks[t.Id] = next;
                closed.Add(next.Copy());
            }
            return Done<IReadOnlyList<FlowTaskRecord>>(closed);
        }
    }

    public Task<bool> ReassignTaskAsync(string id, FlowActors actors, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_tasks.TryGetValue(id, out var t) || t.Status != FlowTaskStatuses.Open) return Done(false);
            _tasks[id] = t with { Actors = actors, ClaimedBy = null, ClaimedAt = null };
            return Done(true);
        }
    }

    public Task<IReadOnlyList<FlowTaskRecord>> DueTasksAsync(string now, int limit, CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<FlowTaskRecord>>([.. _tasks.Values.Where(t => t.Status == FlowTaskStatuses.Open && t.DueAt != null && string.CompareOrdinal(t.DueAt, now) <= 0)
                .OrderBy(t => t.DueAt, StringComparer.Ordinal).Take(limit).Select(t => t.Copy())]);
    }

    public Task<IReadOnlyList<FlowTaskRecord>> RemindableTasksAsync(string now, int limit, CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<FlowTaskRecord>>([.. _tasks.Values.Where(t => t.Status == FlowTaskStatuses.Open && t.RemindAt != null && string.CompareOrdinal(t.RemindAt, now) <= 0).Take(limit).Select(t => t.Copy())]);
    }

    public Task ClearRemindAsync(string id, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_tasks.TryGetValue(id, out var t)) _tasks[id] = t with { RemindAt = null };
            return Task.CompletedTask;
        }
    }

    // ------------------------------------------------------------------ custom actions

    public Task<FlowPage<FlowActionRecord>> ListActionsAsync(string? q, FlowPageRequest paging, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var needle = q?.Trim().ToLowerInvariant();
            var rows = _actions.Values
                .Where(a => string.IsNullOrEmpty(needle) || a.Name.ToLowerInvariant().Contains(needle, StringComparison.Ordinal) || a.Title.ToLowerInvariant().Contains(needle, StringComparison.Ordinal))
                .OrderBy(a => a.Name, StringComparer.Ordinal).Select(a => a.Copy()).ToList();
            return Done(Page(rows, paging));
        }
    }

    public Task<IReadOnlyList<FlowActionRecord>> AllActionsAsync(CancellationToken ct = default)
    {
        lock (_lock) return Done<IReadOnlyList<FlowActionRecord>>([.. _actions.Values.OrderBy(a => a.Name, StringComparer.Ordinal).Select(a => a.Copy())]);
    }

    public Task<FlowActionRecord?> GetActionAsync(string idOrName, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_actions.TryGetValue(idOrName, out var byId)) return Done<FlowActionRecord?>(byId.Copy());
            return Done<FlowActionRecord?>(_actions.Values.FirstOrDefault(a => a.Name == idOrName)?.Copy());
        }
    }

    public Task InsertActionAsync(FlowActionRecord action, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_actions.Values.Any(a => a.Name == action.Name)) throw new FlowNameTakenException(action.Name);
            _actions[action.Id] = action.Copy();
            return Task.CompletedTask;
        }
    }

    public Task<bool> UpdateActionAsync(FlowActionRecord action, int expectedRevision, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_actions.TryGetValue(action.Id, out var current) || current.Revision != expectedRevision) return Done(false);
            _actions[action.Id] = action.Copy() with { Revision = expectedRevision + 1, CreatedAt = current.CreatedAt, CreatedBy = current.CreatedBy };
            return Done(true);
        }
    }

    public Task DeleteActionAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) _actions.Remove(id);
        return Task.CompletedTask;
    }

    public Task<FlowChangeStamp> ActionStampAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            var latest = _actions.Values.Select(a => a.UpdatedAt).DefaultIfEmpty().Max(StringComparer.Ordinal);
            // The sum of the revisions is part of the stamp, as in the database store
            return Done(new FlowChangeStamp(_actions.Count, latest == null ? null : $"{latest}#{_actions.Values.Sum(a => (long)a.Revision)}"));
        }
    }

    // ------------------------------------------------------------------ flows

    public Task<FlowPage<FlowListRow>> ListFlowsAsync(FlowListQuery query, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var needle = query.Q?.Trim().ToLowerInvariant();
            var rows = _flows.Values
                .Where(f => string.IsNullOrEmpty(needle) || f.Name.ToLowerInvariant().Contains(needle, StringComparison.Ordinal) || f.Title.ToLowerInvariant().Contains(needle, StringComparison.Ordinal))
                .Where(f => query.Enabled == null || f.Enabled == query.Enabled)
                .Where(f => query.Scope == null || f.Scope == query.Scope)
                .Where(f => string.IsNullOrEmpty(query.Origin) || (query.Origin is FlowOrigins.Ui or FlowOrigins.Code ? f.Origin == query.Origin : f.OriginSource == query.Origin))
                .OrderBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => f.ToListRow())
                .ToList();
            return Done(Page(rows, query.Paging));
        }
    }

    public Task<IReadOnlyList<FlowTriggerRow>> ListTriggerFlowsAsync(CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<FlowTriggerRow>>([.. _flows.Values.Where(f => f.Enabled && f.PublishedVersion != null).Select(f => new FlowTriggerRow(f.Id, f.Name, f.PublishedVersion!.Value, f.Trigger, f.Limits, f.LastTriggerError != null))]);
    }

    public Task<FlowRecord?> GetFlowAsync(string idOrName, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_flows.TryGetValue(idOrName, out var byId)) return Done<FlowRecord?>(byId.Copy());
            return Done<FlowRecord?>(_flows.Values.FirstOrDefault(f => f.Name == idOrName)?.Copy());
        }
    }

    private bool NameTaken(string name, string exceptId) => _flows.Values.Any(f => f.Name == name && f.Id != exceptId);

    public Task InsertFlowAsync(FlowRecord flow, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_flows.ContainsKey(flow.Id)) throw new InvalidOperationException($"flow {flow.Id} exists");
            if (NameTaken(flow.Name, flow.Id)) throw new FlowNameTakenException(flow.Name);
            _flows[flow.Id] = flow.Copy();
            return Task.CompletedTask;
        }
    }

    public Task<bool> UpdateFlowAsync(FlowRecord flow, int expectedRevision, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_flows.TryGetValue(flow.Id, out var current) || current.DraftRevision != expectedRevision) return Done(false);
            if (NameTaken(flow.Name, flow.Id)) throw new FlowNameTakenException(flow.Name);
            _flows[flow.Id] = flow.Copy() with { DraftRevision = expectedRevision + 1, CreatedAt = current.CreatedAt, CreatedBy = current.CreatedBy, LastRun = current.LastRun, LastTriggerError = current.LastTriggerError };
            return Done(true);
        }
    }

    public Task<bool> RecordTriggerErrorAsync(string flowId, FlowTriggerError error, TimeSpan minInterval, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_flows.TryGetValue(flowId, out var flow)) return Done(false);
            if (flow.LastTriggerError is { } current
                && DateTimeOffset.TryParse(error.At, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                && DateTimeOffset.TryParse(current.At, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var was)
                && at - was < minInterval) return Done(false);
            _flows[flowId] = flow with { LastTriggerError = error };
            return Done(true);
        }
    }

    public Task<int> ClearTriggerErrorAsync(IReadOnlyCollection<string> flowIds, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var cleared = 0;
            foreach (var id in flowIds)
            {
                if (!_flows.TryGetValue(id, out var flow) || flow.LastTriggerError == null) continue;
                _flows[id] = flow with { LastTriggerError = null };
                cleared++;
            }
            return Done(cleared);
        }
    }

    public Task<bool> SetFlowStateAsync(string id, FlowStatePatch patch, FlowStamp stamp, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_flows.TryGetValue(id, out var f)) return Done(false);
            _flows[id] = f with
            {
                Enabled = patch.Enabled ?? f.Enabled,
                Missing = patch.Missing ?? f.Missing,
                EnabledBySource = patch.EnabledBySource ?? f.EnabledBySource,
                PublishedVersion = patch.PublishedVersion is { } pv ? pv.Value : f.PublishedVersion,
                HasDraftChanges = patch.DraftChanged ?? f.HasDraftChanges,
                Trigger = patch.Trigger ?? f.Trigger,
                Limits = patch.Limits ?? f.Limits,
                Runners = patch.Runners is { } rn ? rn.Value : f.Runners,
                Scope = patch.Scope is { } sc ? sc.Value : f.Scope,
                Recipe = patch.Recipe is { } rc ? rc.Value : f.Recipe,
                ContentHash = patch.ContentHash is { } ch ? ch.Value : f.ContentHash,
                Origin = patch.Origin ?? f.Origin,
                OriginSource = patch.OriginSource is { } os ? os.Value : f.OriginSource,
                OriginDetail = patch.OriginDetail is { } od ? od.Value : f.OriginDetail,
                UpdatedAt = stamp.UpdatedAt,
                UpdatedBy = stamp.UpdatedBy is { } ub ? ub.Value : f.UpdatedBy,
            };
            return Done(true);
        }
    }

    public Task DeleteFlowAsync(string id, CancellationToken ct = default)
    {
        lock (_lock)
        {
            foreach (var token in _hooks.Where(h => h.Value == id).Select(h => h.Key).ToList()) _hooks.Remove(token);
            _flows.Remove(id);
            _versions.Remove(id);
            foreach (var run in _runs.Values.Where(r => r.FlowId == id).ToList())
            {
                foreach (var wait in _eventWaits.Values.Where(w => w.RunId == run.Id).Select(w => w.Id).ToList()) _eventWaits.Remove(wait);
                RemoveRun(run.Id);
            }
            return Task.CompletedTask;
        }
    }

    public Task<string?> FlowOfHookAsync(string token, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(_hooks.GetValueOrDefault(token));
    }

    public Task<string?> HookOfFlowAsync(string flowId, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(_hooks.FirstOrDefault(h => h.Value == flowId).Key);
    }

    public Task<bool> SetHookAsync(string flowId, string token, string at, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_hooks.TryGetValue(token, out var owner) && owner != flowId) return Task.FromResult(false);
            foreach (var old in _hooks.Where(h => h.Value == flowId).Select(h => h.Key).ToList()) _hooks.Remove(old);
            _hooks[token] = flowId;
            return Task.FromResult(true);
        }
    }

    private readonly Dictionary<string, FlowEventWaitRow> _eventWaits = new(StringComparer.Ordinal);

    public Task AddEventWaitAsync(FlowEventWaitRow wait, CancellationToken ct = default)
    {
        lock (_lock)
        {
            foreach (var old in _eventWaits.Values.Where(w => w.RunId == wait.RunId && w.StepId == wait.StepId && w.TokenId == wait.TokenId).Select(w => w.Id).ToList()) _eventWaits.Remove(old);
            _eventWaits[wait.Id] = wait;
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FlowEventWaitRow>> ListEventWaitsAsync(IReadOnlyCollection<string> types, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<FlowEventWaitRow>>([.. _eventWaits.Values.Where(w => types.Contains(w.Type)).OrderBy(w => w.CreatedAt, StringComparer.Ordinal)]);
    }

    public Task<int> DeleteEventWaitsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(ids.Count(id => _eventWaits.Remove(id)));
    }

    public Task InsertEventWaitsAsync(IReadOnlyList<FlowEventWaitRow> waits, CancellationToken ct = default)
    {
        if (waits.Count == 0) return Task.CompletedTask;
        var first = waits[0];
        lock (_lock)
        {
            foreach (var old in _eventWaits.Values.Where(w => w.RunId == first.RunId && w.StepId == first.StepId && w.TokenId == first.TokenId).Select(w => w.Id).ToList()) _eventWaits.Remove(old);
            foreach (var wait in waits) _eventWaits[wait.Id] = wait;
        }
        return Task.CompletedTask;
    }

    public Task<int> DeleteEventWaitsOfRunAsync(string runId, string? stepId = null, CancellationToken ct = default, string? tokenId = null)
    {
        lock (_lock)
        {
            var ids = _eventWaits.Values.Where(w => w.RunId == runId && (stepId == null || w.StepId == stepId) && (tokenId == null || w.TokenId == tokenId)).Select(w => w.Id).ToList();
            foreach (var id in ids) _eventWaits.Remove(id);
            return Task.FromResult(ids.Count);
        }
    }

    public Task<IReadOnlyList<FlowEventWaitCount>> EventWaitCountsAsync(int limit, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var counts = new Dictionary<(string FlowId, string Type), FlowEventWaitCount>();
            foreach (var w in _eventWaits.Values)
            {
                if (!_runs.TryGetValue(w.RunId, out var run) || !_flows.TryGetValue(run.FlowId, out var flow)) continue;
                counts[(flow.Id, w.Type)] = counts.TryGetValue((flow.Id, w.Type), out var known) ? known with { Count = known.Count + 1 } : new(flow.Id, flow.Name, w.Type, 1);
            }
            return Task.FromResult<IReadOnlyList<FlowEventWaitCount>>([.. counts.Values.OrderBy(c => c.FlowName, StringComparer.Ordinal).ThenBy(c => c.Type, StringComparer.Ordinal).Take(limit)]);
        }
    }

    public Task<int> CountEventWaitsAsync(string? runId = null, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(_eventWaits.Values.Count(w => runId == null || w.RunId == runId));
    }

    public Task<FlowChangeStamp> ChangeStampAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            string? latest = null;
            foreach (var f in _flows.Values) if (latest == null || string.CompareOrdinal(f.UpdatedAt, latest) > 0) latest = f.UpdatedAt;
            return Done(new FlowChangeStamp(_flows.Count, latest));
        }
    }

    // ------------------------------------------------------------------ versions

    public Task InsertVersionAsync(FlowVersionRecord version, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_versions.TryGetValue(version.FlowId, out var byNumber)) _versions[version.FlowId] = byNumber = [];
            if (byNumber.ContainsKey(version.Version)) throw new InvalidOperationException($"version {version.Version} of {version.FlowId} exists");
            byNumber[version.Version] = version.Copy();
            return Task.CompletedTask;
        }
    }

    public Task<FlowVersionRecord?> GetVersionAsync(string flowId, int version, CancellationToken ct = default)
    {
        lock (_lock) return Done(_versions.TryGetValue(flowId, out var by) && by.TryGetValue(version, out var v) ? v.Copy() : null);
    }

    public Task<FlowPage<FlowVersionListRow>> ListVersionsAsync(string flowId, FlowPageRequest paging, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var rows = (_versions.TryGetValue(flowId, out var by) ? by.Values.AsEnumerable() : [])
                .OrderByDescending(v => v.Version)
                .Select(v => new FlowVersionListRow { FlowId = v.FlowId, Version = v.Version, Note = v.Note, PublishedAt = v.PublishedAt, PublishedBy = v.PublishedBy })
                .ToList();
            return Done(Page(rows, paging));
        }
    }

    // ------------------------------------------------------------------ runs

    private void TouchLastRun(FlowRunRecord run)
    {
        if (!_flows.TryGetValue(run.FlowId, out var flow)) return;
        var at = run.StartedAt ?? run.CreatedAt;
        if (flow.LastRun == null || flow.LastRun.Id == run.Id || string.CompareOrdinal(flow.LastRun.StartedAt, at) <= 0)
            _flows[run.FlowId] = flow with { LastRun = new FlowLastRun(run.Id, run.Status, at) };
    }

    /// <summary>Signals that came before their step parked (see <see cref="SignalRunAsync"/>): run id to <c>[{ nodeId, visit, result }]</c>.</summary>
    private readonly Dictionary<string, System.Text.Json.Nodes.JsonArray> _kept = [];

    private void RemoveRun(string id)
    {
        _kept.Remove(id);
        if (_runs.TryGetValue(id, out var run) && run.DedupKey != null) _dedup.Remove(run.DedupKey);
        _runs.Remove(id);
        _steps.Remove(id);
        // The tasks of a run go with it
        foreach (var task in _tasks.Values.Where(t => t.RunId == id).ToList()) _tasks.Remove(task.Id);
    }

    /// <summary>Keeps the newest 1,000 finished runs (by completion).</summary>
    private void Trim()
    {
        var finished = _runs.Values.Where(r => FlowRunStatuses.Finished.Contains(r.Status)).OrderBy(r => r.CompletedAt ?? r.CreatedAt, StringComparer.Ordinal).ToList();
        if (finished.Count <= FlowStoreLimits.MemoryFinishedRunCap) return;
        foreach (var run in finished.Take(finished.Count - FlowStoreLimits.MemoryFinishedRunCap)) RemoveRun(run.Id);
    }

    private bool Add(FlowRunRecord run)
    {
        if (_runs.ContainsKey(run.Id)) throw new InvalidOperationException($"run {run.Id} exists");
        if (run.DedupKey != null && _dedup.ContainsKey(run.DedupKey)) return false;
        _runs[run.Id] = run.Copy();
        if (run.DedupKey != null) _dedup[run.DedupKey] = run.Id;
        TouchLastRun(run);
        return true;
    }

    public Task<bool> InsertRunAsync(FlowRunRecord run, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var added = Add(run);
            if (added) Trim();
            return Done(added);
        }
    }

    public Task<int> InsertRunsAsync(IReadOnlyList<FlowRunRecord> runs, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var added = 0;
            foreach (var run in runs) if (Add(run)) added++;
            if (added > 0) Trim();
            return Done(added);
        }
    }

    private Dictionary<string, int> Active(IReadOnlyCollection<string>? flowIds)
    {
        var only = flowIds == null ? null : new HashSet<string>(flowIds, StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var run in _runs.Values)
        {
            if (!FlowRunStatuses.Slot.Contains(run.Status) || (only != null && !only.Contains(run.FlowId))) continue;
            counts[run.FlowId] = counts.GetValueOrDefault(run.FlowId) + 1;
        }
        return counts;
    }

    public Task<IReadOnlyDictionary<string, int>> ActiveRunCountsAsync(IReadOnlyCollection<string>? flowIds = null, CancellationToken ct = default)
    {
        lock (_lock) return Done<IReadOnlyDictionary<string, int>>(Active(flowIds));
    }

    public Task<IReadOnlyDictionary<string, FlowRunCounts>> RunCountsAsync(IReadOnlyCollection<string> flowIds, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var only = new HashSet<string>(flowIds, StringComparer.Ordinal);
            var queued = new Dictionary<string, int>(StringComparer.Ordinal);
            var active = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var run in _runs.Values)
            {
                if (!only.Contains(run.FlowId) || !FlowRunStatuses.Active.Contains(run.Status)) continue;
                var bucket = run.Status == FlowRunStatuses.Queued ? queued : active;
                bucket[run.FlowId] = bucket.GetValueOrDefault(run.FlowId) + 1;
            }
            return Done<IReadOnlyDictionary<string, FlowRunCounts>>(queued.Keys.Concat(active.Keys).Distinct().ToDictionary(k => k, k => new FlowRunCounts(queued.GetValueOrDefault(k), active.GetValueOrDefault(k)), StringComparer.Ordinal));
        }
    }

    public Task<int> QueuedRunCountAsync(string flowId, CancellationToken ct = default)
    {
        lock (_lock) return Done(_runs.Values.Count(r => r.FlowId == flowId && r.Status == FlowRunStatuses.Queued));
    }

    public Task<int> UnfinishedRunCountAsync(string flowId, CancellationToken ct = default)
    {
        lock (_lock) return Done(_runs.Values.Count(r => r.FlowId == flowId && FlowRunStatuses.Active.Contains(r.Status)));
    }

    public Task<IReadOnlyList<FlowRunRecord>> ClaimRunsAsync(string now, int limit, FlowClaim claim, Func<string, int> maxConcurrent, CancellationToken ct = default)
    {
        lock (_lock)
        {
            bool Due(FlowRunRecord r) =>
                r.Status == FlowRunStatuses.Queued
                || (r.Status == FlowRunStatuses.Waiting && r.WakeAt != null && string.CompareOrdinal(r.WakeAt, now) <= 0)
                || (r.Status == FlowRunStatuses.Running && (r.LeaseUntil == null || string.CompareOrdinal(r.LeaseUntil, now) < 0));
            var cap = Math.Max(limit * FlowStoreLimits.ClaimCandidateFactor, FlowStoreLimits.ClaimCandidateMinimum);
            var candidates = _runs.Values.Where(Due).OrderBy(r => r.CreatedAt, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal).Take(cap).ToList();
            var queuedFlows = candidates.Where(r => r.Status == FlowRunStatuses.Queued && !r.CancelRequested).Select(r => r.FlowId).Distinct().ToList();
            var active = Active(queuedFlows);
            var picked = new List<FlowRunRecord>();
            var taken = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var run in candidates)
            {
                if (picked.Count >= limit) break;
                // A run with a cancel requested needs no slot: the engine only ends it
                if (run.Status == FlowRunStatuses.Queued && !run.CancelRequested)
                {
                    if (active.GetValueOrDefault(run.FlowId) + taken.GetValueOrDefault(run.FlowId) >= maxConcurrent(run.FlowId)) continue;
                    taken[run.FlowId] = taken.GetValueOrDefault(run.FlowId) + 1;
                }
                picked.Add(run);
            }
            var claimed = new List<FlowRunRecord>();
            foreach (var run in picked)
            {
                // The run resumes: it waits for nothing now
                var updated = run with { Status = FlowRunStatuses.Running, ClaimToken = claim.Token, LeaseUntil = claim.LeaseUntil, WaitKind = null, WaitNodeId = null, WaitSince = null, WaitRef = null, WaitDetail = null, WaitData = null };
                _runs[run.Id] = updated;
                claimed.Add(updated.Copy());
            }
            return Done<IReadOnlyList<FlowRunRecord>>(claimed);
        }
    }

    public Task<bool> SaveRunAsync(FlowRunRecord run, string claimToken, FlowStepWrites? steps = null, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_runs.TryGetValue(run.Id, out var current) || current.ClaimToken != claimToken) return Done(false);
            var saved = run.Copy() with { CancelRequested = current.CancelRequested };
            // A signal that came while the step executed is handed to it as it parks (one write, so no order loses it); kept signals go with a finished run
            if (_kept.TryGetValue(run.Id, out var kept))
            {
                if (FlowRunStatuses.Finished.Contains(saved.Status)) _kept.Remove(run.Id);
                else if (saved.Status == FlowRunStatuses.Waiting && FlowSignals.TakeKept(kept, saved.State))
                {
                    saved = saved with { WakeAt = FlowTime.Epoch };
                    if (kept.Count == 0) _kept.Remove(run.Id);
                }
            }
            // A run parked while its row has a cancel requested is due at once
            if (saved.Status == FlowRunStatuses.Waiting && current.CancelRequested) saved = saved with { WakeAt = FlowTime.Epoch };
            _runs[run.Id] = saved;
            if (current.DedupKey != run.DedupKey)
            {
                if (current.DedupKey != null) _dedup.Remove(current.DedupKey);
                if (run.DedupKey != null) _dedup[run.DedupKey] = run.Id;
            }
            if (!_steps.TryGetValue(run.Id, out var rows)) _steps[run.Id] = rows = [];
            foreach (var step in (steps?.Insert ?? []).Concat(steps?.Update ?? [])) rows[step.Seq] = step.Copy();
            // The flow's row is written when a run starts and when it ends, not at every checkpoint
            if (current.StartedAt == null || FlowRunStatuses.Finished.Contains(run.Status)) TouchLastRun(run);
            Trim();
            return Done(true);
        }
    }

    public Task<bool> RenewLeaseAsync(string runId, string claimToken, string leaseUntil, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_runs.TryGetValue(runId, out var run) || run.ClaimToken != claimToken || run.Status != FlowRunStatuses.Running) return Done(false);
            _runs[runId] = run with { LeaseUntil = leaseUntil };
            return Done(true);
        }
    }

    public Task<bool> ReleaseClaimAsync(string runId, string claimToken, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_runs.TryGetValue(runId, out var run) || run.ClaimToken != claimToken) return Done(false);
            _runs[runId] = run with { ClaimToken = null, LeaseUntil = null };
            return Done(true);
        }
    }

    public Task<FlowRunRecord?> GetRunByDedupKeyAsync(string key, CancellationToken ct = default)
    {
        lock (_lock) return Done(_dedup.TryGetValue(key, out var id) && _runs.TryGetValue(id, out var run) ? run.Copy() : null);
    }

    public Task<FlowRunRecord?> GetRunAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_runs.TryGetValue(id, out var run) ? run.Copy() : null);
    }

    public Task<FlowPage<FlowRunListRow>> ListRunsAsync(FlowRunQuery query, CancellationToken ct = default)
    {
        lock (_lock)
        {
            // The flows whose active runs fill their maxConcurrentRuns (for the kinds queue and worker)
            var atLimit = new HashSet<string>(StringComparer.Ordinal);
            if (query.WaitingFor?.Any(k => k is FlowWaitKinds.Queue or FlowWaitKinds.Worker) == true)
                foreach (var (id, n) in Active(null))
                    if (n >= (_flows.TryGetValue(id, out var f) ? f.Limits.MaxConcurrentRuns : int.MaxValue)) atLimit.Add(id);
            var rows = _runs.Values
                .Where(r => string.IsNullOrEmpty(query.FlowId) || r.FlowId == query.FlowId)
                .Where(r => query.Status == null || query.Status.Contains(r.Status))
                .Where(r => string.IsNullOrEmpty(query.From) || string.CompareOrdinal(r.CreatedAt, query.From) >= 0)
                .Where(r => string.IsNullOrEmpty(query.To) || string.CompareOrdinal(r.CreatedAt, query.To) < 0)
                .Where(r => query.WaitingFor == null || WaitMatches(r, query.WaitingFor, query.WorkerBefore, atLimit))
                .Where(r => string.IsNullOrEmpty(query.WaitingBefore) || (r.WaitSince != null && string.CompareOrdinal(r.WaitSince, query.WaitingBefore) <= 0))
                .Where(r => query.Debug == null || r.Debug == query.Debug)
                .ToList();
            rows = query.Sort == "waiting"
                ? [.. rows.OrderBy(r => r.WaitSince ?? "9999", StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal)]
                : [.. rows.OrderByDescending(r => r.CreatedAt, StringComparer.Ordinal).ThenByDescending(r => r.Id, StringComparer.Ordinal)];
            return Done(Page([.. rows.Select(r => r.ToListRow())], query.Paging));
        }
    }

    public Task<FlowStatsRows> RunStatsAsync(FlowStatsQuery query, CancellationToken ct = default)
    {
        lock (_lock)
        {
            int queued = 0, running = 0, waiting = 0;
            string? waitingSince = null;
            var byFlow = new Dictionary<(string, string, string), FlowStatsFlowGroup>();
            var byBucket = new Dictionary<(string, string), FlowStatsBucketGroup>();
            var finished = new List<(string Id, string FlowId, string StartedAt, string CompletedAt)>();
            var length = query.BucketSeconds == 60 ? 16 : 13;
            var rest = query.BucketSeconds == 60 ? ":00.000Z" : ":00:00.000Z";
            foreach (var run in _runs.Values)
            {
                switch (run.Status)
                {
                    case FlowRunStatuses.Queued: queued++; break;
                    case FlowRunStatuses.Running: running++; break;
                    case FlowRunStatuses.Waiting:
                        waiting++;
                        if (run.WaitSince != null && (waitingSince == null || string.CompareOrdinal(run.WaitSince, waitingSince) < 0)) waitingSince = run.WaitSince;
                        break;
                }
                if (string.CompareOrdinal(run.CreatedAt, query.From) < 0 || string.CompareOrdinal(run.CreatedAt, query.To) >= 0) continue;
                var done = run.CompletedAt ?? run.CreatedAt;
                var key = (run.FlowId, run.FlowName, run.Status);
                byFlow[key] = byFlow.TryGetValue(key, out var g)
                    ? g with { Runs = g.Runs + 1, LastCreatedAt = Later(g.LastCreatedAt, run.CreatedAt), LastDoneAt = Later(g.LastDoneAt, done) }
                    : new FlowStatsFlowGroup(run.FlowId, run.FlowName, run.Status, 1, run.CreatedAt, done);
                var at = run.CreatedAt[..length] + rest;
                byBucket[(at, run.Status)] = byBucket.TryGetValue((at, run.Status), out var b) ? b with { Runs = b.Runs + 1 } : new FlowStatsBucketGroup(at, run.Status, 1);
                if (FlowRunStatuses.Finished.Contains(run.Status) && run.StartedAt != null && run.CompletedAt != null) finished.Add((run.Id, run.FlowId, run.StartedAt, run.CompletedAt));
            }
            finished.Sort((a, b) => { var c = string.CompareOrdinal(b.CompletedAt, a.CompletedAt); return c != 0 ? c : string.CompareOrdinal(b.Id, a.Id); });
            return Done(new FlowStatsRows(_flows.Count, _flows.Values.Count(f => f.Enabled), new FlowStatsNow(queued, running, waiting, waitingSince), [.. byFlow.Values], [.. byBucket.Values],
                [.. finished.Take(query.SampleLimit).Select(f => new FlowStatsSample(f.FlowId, f.StartedAt, f.CompletedAt))]));
        }
    }

    private static string Later(string a, string b) => string.CompareOrdinal(b, a) > 0 ? b : a;

    public Task<IReadOnlyDictionary<string, string?>> LastFailureCodesAsync(IReadOnlyCollection<string> flowIds, string from, string to, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var wanted = flowIds.ToHashSet(StringComparer.Ordinal);
            var latest = new Dictionary<string, FlowRunRecord>(StringComparer.Ordinal);
            foreach (var run in _runs.Values)
            {
                if (!wanted.Contains(run.FlowId) || run.Status is not (FlowRunStatuses.Failed or FlowRunStatuses.TimedOut) || string.CompareOrdinal(run.CreatedAt, from) < 0 || string.CompareOrdinal(run.CreatedAt, to) >= 0) continue;
                if (latest.TryGetValue(run.FlowId, out var best))
                {
                    var c = string.CompareOrdinal(run.CompletedAt ?? run.CreatedAt, best.CompletedAt ?? best.CreatedAt);
                    if (c < 0 || (c == 0 && string.CompareOrdinal(run.Id, best.Id) < 0)) continue;
                }
                latest[run.FlowId] = run;
            }
            return Done<IReadOnlyDictionary<string, string?>>(latest.ToDictionary(p => p.Key, p => (string?)(p.Value.Error?["code"] is JsonValue v && v.TryGetValue<string>(out var code) ? code : null), StringComparer.Ordinal));
        }
    }

    private static bool WaitMatches(FlowRunRecord r, IReadOnlyList<string> kinds, string? workerBefore, HashSet<string> atLimit)
    {
        if (r.WaitKind != null && kinds.Contains(r.WaitKind)) return true;
        if (r.Status != FlowRunStatuses.Queued) return false;
        if (kinds.Contains(FlowWaitKinds.Queue) && atLimit.Contains(r.FlowId)) return true;
        return kinds.Contains(FlowWaitKinds.Worker) && !atLimit.Contains(r.FlowId) && (workerBefore == null || string.CompareOrdinal(r.CreatedAt, workerBefore) < 0);
    }

    public Task<bool> RequestCancelAsync(string runId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_runs.TryGetValue(runId, out var run) || !FlowRunStatuses.Active.Contains(run.Status)) return Done(false);
            // A waiting run is due at once (as in the SQL stores, whose claim query never looks at the flag): its wake time is the epoch
            _runs[runId] = run with { CancelRequested = true, WakeAt = run.Status == FlowRunStatuses.Waiting ? FlowTime.Epoch : run.WakeAt };
            return Done(true);
        }
    }

    public Task<bool> IsCancelRequestedAsync(string runId, CancellationToken ct = default)
    {
        lock (_lock) return Done(_runs.TryGetValue(runId, out var run) && run.CancelRequested);
    }

    public Task<FlowRunRecord?> RetryRunAsync(string runId, System.Text.Json.Nodes.JsonObject state, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_runs.TryGetValue(runId, out var run) || run.Status is not (FlowRunStatuses.Failed or FlowRunStatuses.TimedOut)) return Done<FlowRunRecord?>(null);
            var updated = run with
            {
                Status = FlowRunStatuses.Queued, State = (System.Text.Json.Nodes.JsonObject)state.DeepClone(), Output = null, Error = null, StartedAt = null, CompletedAt = null, WakeAt = null,
                ClaimToken = null, LeaseUntil = null, CancelRequested = false,
            };
            _runs[runId] = updated;
            TouchLastRun(updated);
            return Done<FlowRunRecord?>(updated.Copy());
        }
    }

    public Task<FlowSignalOutcome> SignalRunAsync(string runId, string nodeId, int visit, Qodalis.Server.Abstractions.Flows.FlowSignalResult result, string wakeAt, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_runs.TryGetValue(runId, out var run) || FlowRunStatuses.Finished.Contains(run.Status)) return Done(FlowSignalOutcome.NotWaiting);
            if (run.State["tokens"] is not System.Text.Json.Nodes.JsonArray { Count: > 0 } tokens || tokens[0] is not System.Text.Json.Nodes.JsonObject tok || !FlowSignals.IsAt(tok, nodeId, visit))
                return Done(FlowSignalOutcome.NotWaiting);
            if (run.Status == FlowRunStatuses.Waiting && FlowSignals.Delivers(tok, nodeId, visit))
            {
                var state = (System.Text.Json.Nodes.JsonObject)run.State.DeepClone();
                ((System.Text.Json.Nodes.JsonObject)((System.Text.Json.Nodes.JsonArray)state["tokens"]!)[0]!)["result"] = FlowSignals.ToJson(result);
                _runs[runId] = run with { State = state, WakeAt = wakeAt };
                return Done(FlowSignalOutcome.Delivered);
            }
            if (FlowSignals.IsWaiting(tok)) return Done(FlowSignalOutcome.NotWaiting);
            // The step made something answerable and has not parked yet: keep the signal for the park (SaveRunAsync hands it over)
            if (!_kept.TryGetValue(runId, out var kept)) _kept[runId] = kept = [];
            if (!kept.Any(k => k is System.Text.Json.Nodes.JsonObject o && FlowModel.Text(o, "nodeId") == nodeId && Qodalis.Server.Expressions.FlowExpression.IsNumber(o["visit"], out var v) && (int)v == visit))
                kept.Add(new System.Text.Json.Nodes.JsonObject { ["nodeId"] = nodeId, ["visit"] = visit, ["result"] = FlowSignals.ToJson(result) });
            return Done(FlowSignalOutcome.Recorded);
        }
    }

    public Task<FlowPage<FlowRunStepRecord>> ListStepsAsync(string runId, FlowPageRequest paging, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var rows = (_steps.TryGetValue(runId, out var by) ? by.Values.AsEnumerable() : []).Select(s => s.Copy()).ToList();
            return Done(Page(rows, paging));
        }
    }

    public Task<IReadOnlyList<FlowRunStepRecord>> ListStepsByStatusAsync(string runId, IReadOnlyCollection<string> statuses, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var rows = (_steps.TryGetValue(runId, out var by) ? by.Values.AsEnumerable() : []).Where(s => statuses.Contains(s.Status)).OrderBy(s => s.Seq).Select(s => s.Copy()).ToList();
            return Done<IReadOnlyList<FlowRunStepRecord>>(rows);
        }
    }

    public Task<int> PruneRunsAsync(string before, int batchSize = FlowStoreLimits.PruneBatchSize, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var old = _runs.Values.Where(r => FlowRunStatuses.Finished.Contains(r.Status) && r.CompletedAt != null && string.CompareOrdinal(r.CompletedAt, before) < 0).ToList();
            foreach (var run in old) RemoveRun(run.Id);
            return Done(old.Count);
        }
    }
}

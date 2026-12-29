namespace Qodalis.Server.Plugin.Tasks;

/// <summary>The projects and tasks in memory: lost on a restart (development, tests). Every operation runs under one lock, so each write is atomic.</summary>
public sealed class InMemoryTasksStore : ITasksStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ProjectRecord> _projects = [];
    private List<MemberRecord> _members = [];
    private readonly Dictionary<string, StatusRecord> _statuses = [];
    private readonly Dictionary<string, LabelRecord> _labels = [];
    private readonly Dictionary<string, TaskRecord> _tasks = [];
    private readonly Dictionary<string, CommentRecord> _comments = [];
    private List<ActivityRecord> _activity = [];
    private readonly List<(string TaskId, string UserId)> _watchers = [];
    private List<MentionRecord> _mentions = [];
    private readonly Dictionary<string, string> _reminderRuns = [];

    public string Kind => "memory";

    public Task ReadyAsync() => Task.CompletedTask;

    private static Task<T> Done<T>(T value) => Task.FromResult(value);

    private static Page<T> PageOf<T>(IReadOnlyList<T> all, TasksPageRequest paging) => new([.. all.Skip(paging.Skip).Take(paging.Size)], all.Count);

    private static int ByRank(TaskRecord a, TaskRecord b) => TasksRanks.CompareByRankThenId(a.Rank, a.Id, b.Rank, b.Id);

    // ------------------------------------------------------------------ helpers

    private IEnumerable<MemberRecord> MembersOf(string projectId) => _members.Where(m => m.ProjectId == projectId);

    private bool Visible(ProjectRecord project, AccessScope scope)
    {
        if (scope.All || (!project.Private && !scope.MembersOnly)) return true;
        var groups = new HashSet<string>((scope.Groups ?? []).Select(g => g.ToLowerInvariant()), StringComparer.Ordinal);
        return MembersOf(project.Id).Any(m => m.Kind == "user" ? m.SubjectId == scope.UserId : m.Kind == "group" && groups.Contains(m.SubjectId.ToLowerInvariant()));
    }

    private string? CategoryOf(string statusId) => _statuses.TryGetValue(statusId, out var s) ? s.Category : null;

    private TaskRow Row(TaskRecord task) => new(task, _tasks.Values.Count(t => t.ParentId == task.Id && t.DeletedAt == null),
        task.ParentId != null && _tasks.TryGetValue(task.ParentId, out var parent) ? parent.Number : null);

    private List<TaskRecord> Column(string statusId, string? exclude = null) =>
        [.. _tasks.Values.Where(t => t.StatusId == statusId && t.DeletedAt == null && t.Id != exclude).OrderBy(t => t, Comparer<TaskRecord>.Create(ByRank))];

    private void Renumber(string statusId)
    {
        var column = Column(statusId);
        var ranks = TasksRanks.Spread(column.Count);
        for (var i = 0; i < column.Count; i++) _tasks[column[i].Id] = column[i] with { Rank = ranks[i] };
    }

    // ------------------------------------------------------------------ projects

    public Task CreateProjectAsync(ProjectRecord project, IReadOnlyList<StatusRecord> statuses, IReadOnlyList<MemberRecord> members)
    {
        lock (_gate)
        {
            if (_projects.Values.Any(p => p.Key == project.Key)) throw new KeyTakenException(project.Key);
            _projects[project.Id] = project;
            foreach (var s in statuses) _statuses[s.Id] = s;
            _members.AddRange(members);
        }
        return Task.CompletedTask;
    }

    public Task<ProjectRecord?> GetProjectByIdAsync(string id)
    {
        lock (_gate) return Done(_projects.GetValueOrDefault(id));
    }

    public Task<ProjectRecord?> GetProjectByKeyAsync(string key)
    {
        lock (_gate) return Done(_projects.Values.FirstOrDefault(p => p.Key == key));
    }

    public Task<IReadOnlyList<ProjectRecord>> GetProjectsAsync(IReadOnlyCollection<string> ids)
    {
        lock (_gate) return Done<IReadOnlyList<ProjectRecord>>([.. ids.Select(id => _projects.GetValueOrDefault(id)).Where(p => p != null).Select(p => p!)]);
    }

    public Task<Page<ProjectRow>> ListProjectsAsync(ProjectListQuery query)
    {
        lock (_gate)
        {
            var needle = query.Q?.Trim().ToLowerInvariant();
            var all = _projects.Values
                .Where(p => Visible(p, query.Scope))
                .Where(p => query.Archived == "all" || (query.Archived == "true" ? p.ArchivedAt != null : p.ArchivedAt == null))
                .Where(p => string.IsNullOrEmpty(needle) || p.Name.ToLowerInvariant().Contains(needle, StringComparison.Ordinal) || p.Key.ToLowerInvariant().Contains(needle, StringComparison.Ordinal)
                    || p.Description.ToLowerInvariant().Contains(needle, StringComparison.Ordinal))
                .OrderBy(p => p.Name.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
            var page = PageOf(all, query.Paging);
            return Done(new Page<ProjectRow>([.. page.Items.Select(p =>
            {
                var live = _tasks.Values.Where(t => t.ProjectId == p.Id && t.DeletedAt == null).ToList();
                return new ProjectRow(p, live.Count, live.Count(t => CategoryOf(t.StatusId) != "done"));
            })], page.Total));
        }
    }

    public Task<Updated<ProjectRecord>> UpdateProjectAsync(string id, int? expectedVersion, ProjectPatch patch, string now)
    {
        lock (_gate)
        {
            if (!_projects.TryGetValue(id, out var project)) return Done(Updated<ProjectRecord>.NotFound);
            if (expectedVersion != null && project.Version != expectedVersion) return Done(Updated<ProjectRecord>.Conflict(project));
            var next = project with
            {
                Name = patch.Name ?? project.Name, Description = patch.Description ?? project.Description, Private = patch.Private ?? project.Private,
                ArchivedAt = patch.SetArchivedAt ? patch.ArchivedAt : project.ArchivedAt, Version = project.Version + 1, UpdatedAt = now,
            };
            _projects[id] = next;
            return Done(Updated<ProjectRecord>.Success(next));
        }
    }

    public Task DeleteProjectAsync(string id)
    {
        lock (_gate)
        {
            RemoveTasks([.. _tasks.Values.Where(t => t.ProjectId == id).Select(t => t.Id)]);
            foreach (var key in _statuses.Where(s => s.Value.ProjectId == id).Select(s => s.Key).ToList()) _statuses.Remove(key);
            foreach (var key in _labels.Where(l => l.Value.ProjectId == id).Select(l => l.Key).ToList()) _labels.Remove(key);
            _members = [.. _members.Where(m => m.ProjectId != id)];
            _projects.Remove(id);
        }
        return Task.CompletedTask;
    }

    private void RemoveTasks(HashSet<string> ids)
    {
        foreach (var id in ids) _tasks.Remove(id);
        foreach (var key in _comments.Where(c => ids.Contains(c.Value.TaskId)).Select(c => c.Key).ToList()) _comments.Remove(key);
        _activity = [.. _activity.Where(a => !ids.Contains(a.TaskId))];
        _watchers.RemoveAll(w => ids.Contains(w.TaskId));
        _mentions = [.. _mentions.Where(m => !ids.Contains(m.TaskId))];
    }

    public Task<IReadOnlyList<MemberRecord>> GetMembersAsync(string projectId)
    {
        lock (_gate) return Done<IReadOnlyList<MemberRecord>>([.. MembersOf(projectId).OrderBy(m => m.Kind, StringComparer.Ordinal).ThenBy(m => m.SubjectId, StringComparer.Ordinal)]);
    }

    public Task<IReadOnlyList<MemberRecord>> GetMembersOfAsync(IReadOnlyCollection<string> projectIds)
    {
        lock (_gate)
        {
            var wanted = new HashSet<string>(projectIds);
            return Done<IReadOnlyList<MemberRecord>>([.. _members.Where(m => wanted.Contains(m.ProjectId))]);
        }
    }

    public Task ReplaceMembersAsync(string projectId, IReadOnlyList<MemberRecord> members, string now)
    {
        lock (_gate) _members = [.. _members.Where(m => m.ProjectId != projectId), .. members];
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> MemberSubjectsAsync(string kind)
    {
        lock (_gate) return Done<IReadOnlyList<string>>([.. _members.Where(m => m.Kind == kind).Select(m => m.SubjectId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
    }

    public Task<IReadOnlyList<string>> RemoveMembersOfAsync(string kind, string subjectId)
    {
        lock (_gate)
        {
            var gone = _members.Where(m => m.Kind == kind && m.SubjectId == subjectId).ToList();
            _members = [.. _members.Where(m => !(m.Kind == kind && m.SubjectId == subjectId))];
            return Done<IReadOnlyList<string>>([.. gone.Select(m => m.ProjectId).Distinct(StringComparer.Ordinal)]);
        }
    }

    public Task<IReadOnlyList<MemberRecord>> MembershipsOfAsync(string kind, string subjectId)
    {
        lock (_gate) return Done<IReadOnlyList<MemberRecord>>([.. _members.Where(m => m.Kind == kind && m.SubjectId == subjectId)]);
    }

    // ------------------------------------------------------------------ workflow

    public Task<IReadOnlyList<StatusRecord>> ListStatusesAsync(string projectId)
    {
        lock (_gate) return Done<IReadOnlyList<StatusRecord>>([.. _statuses.Values.Where(s => s.ProjectId == projectId).OrderBy(s => s.Position).ThenBy(s => s.Id, StringComparer.Ordinal)]);
    }

    public Task<IReadOnlyList<StatusRecord>> GetStatusesAsync(IReadOnlyCollection<string> ids)
    {
        lock (_gate) return Done<IReadOnlyList<StatusRecord>>([.. ids.Select(id => _statuses.GetValueOrDefault(id)).Where(s => s != null).Select(s => s!)]);
    }

    public Task InsertStatusAsync(StatusRecord status, string now)
    {
        lock (_gate) _statuses[status.Id] = status;
        return Task.CompletedTask;
    }

    public Task UpdateStatusAsync(StatusRecord status, CompletedEffect completed, string now)
    {
        lock (_gate)
        {
            if (!_statuses.TryGetValue(status.Id, out var current)) return Task.CompletedTask;
            _statuses[status.Id] = status with { Position = current.Position };
            if (completed == CompletedEffect.Keep) return Task.CompletedTask;
            foreach (var t in _tasks.Values.Where(t => t.StatusId == status.Id && t.DeletedAt == null).ToList())
            {
                _tasks[t.Id] = t with
                {
                    CompletedAt = completed switch { CompletedEffect.Set => t.CompletedAt ?? now, CompletedEffect.Clear => null, _ => t.CompletedAt },
                    Version = t.Version + 1, UpdatedAt = now,
                };
            }
        }
        return Task.CompletedTask;
    }

    public Task ReorderStatusesAsync(string projectId, IReadOnlyList<string> ids, string now)
    {
        lock (_gate)
        {
            for (var i = 0; i < ids.Count; i++)
                if (_statuses.TryGetValue(ids[i], out var s) && s.ProjectId == projectId) _statuses[s.Id] = s with { Position = i };
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MovedTask>> DeleteStatusAsync(string projectId, string id, string moveTo, CompletedEffect completed, string now)
    {
        lock (_gate)
        {
            foreach (var sid in new[] { id, moveTo }) if (!_statuses.TryGetValue(sid, out var s) || s.ProjectId != projectId) throw new StatusGoneException(sid);
            // Every task of the status, deleted ones too (they keep a status), in their order, after the last task of the target
            var moving = _tasks.Values.Where(t => t.StatusId == id && t.ProjectId == projectId).OrderBy(t => t, Comparer<TaskRecord>.Create(ByRank)).ToList();
            string? last = Column(moveTo).LastOrDefault()?.Rank;
            var longRank = false;
            var moved = new List<TaskRecord>();
            foreach (var t in moving)
            {
                last = TasksRanks.After(last);
                longRank |= last.Length > TasksRanks.MaxLength;
                var next = t with
                {
                    StatusId = moveTo, Rank = last, Version = t.Version + 1, UpdatedAt = now,
                    CompletedAt = completed switch { CompletedEffect.Set => t.CompletedAt ?? now, CompletedEffect.Clear => null, _ => t.CompletedAt },
                };
                _tasks[t.Id] = next;
                moved.Add(next);
            }
            _statuses.Remove(id);
            // Positions stay a gapless order
            var rest = _statuses.Values.Where(s => s.ProjectId == projectId).OrderBy(s => s.Position).ToList();
            for (var i = 0; i < rest.Count; i++) _statuses[rest[i].Id] = rest[i] with { Position = i };
            if (longRank) Renumber(moveTo);
            return Done<IReadOnlyList<MovedTask>>([.. moved.Where(t => t.DeletedAt == null).Select(t => new MovedTask(t.Id, t.Number, t.Version))]);
        }
    }

    // ------------------------------------------------------------------ labels

    public Task<IReadOnlyList<LabelRecord>> ListLabelsAsync(string projectId)
    {
        lock (_gate) return Done<IReadOnlyList<LabelRecord>>([.. _labels.Values.Where(l => l.ProjectId == projectId).OrderBy(l => l.Name.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(l => l.Id, StringComparer.Ordinal)]);
    }

    public Task<IReadOnlyList<LabelRecord>> GetLabelsAsync(IReadOnlyCollection<string> ids)
    {
        lock (_gate) return Done<IReadOnlyList<LabelRecord>>([.. ids.Select(id => _labels.GetValueOrDefault(id)).Where(l => l != null).Select(l => l!)]);
    }

    public Task InsertLabelAsync(LabelRecord label, string now)
    {
        lock (_gate) _labels[label.Id] = label;
        return Task.CompletedTask;
    }

    public Task UpdateLabelAsync(LabelRecord label, string now)
    {
        lock (_gate) if (_labels.ContainsKey(label.Id)) _labels[label.Id] = label;
        return Task.CompletedTask;
    }

    public Task DeleteLabelAsync(string projectId, string id)
    {
        lock (_gate)
        {
            if (!_labels.TryGetValue(id, out var label) || label.ProjectId != projectId) return Task.CompletedTask;
            _labels.Remove(id);
            foreach (var t in _tasks.Values.Where(t => t.Labels.Contains(id)).ToList()) _tasks[t.Id] = t with { Labels = [.. t.Labels.Where(l => l != id)] };
        }
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ tasks

    public Task<int> CountFlowTasksAsync(string? sourceRefPrefix = null, string? reporterId = null, string? since = null)
    {
        lock (_gate)
            return Done(_tasks.Values.Count(t => t.Source == "flows" && (sourceRefPrefix != null
                ? !string.IsNullOrEmpty(t.SourceRef) && (t.SourceRef == sourceRefPrefix || t.SourceRef.StartsWith(sourceRefPrefix + ":", StringComparison.Ordinal))
                : t.ReporterId == reporterId && string.CompareOrdinal(t.CreatedAt, since ?? "") >= 0)));
    }

    public Task<CreatedTask> CreateTaskOnceAsync(NewTask input, string now)
    {
        lock (_gate)
        {
            var t = input.Task;
            if (!_projects.TryGetValue(t.ProjectId, out var project)) throw new InvalidOperationException("unknown project");
            // A step of a flow that runs again finds the task it made (its key is <runId>:<nodeId>:<visit>): nothing is written
            if (input.DedupeBySourceRef && t.Source == "flows" && !string.IsNullOrEmpty(t.SourceRef)
                && _tasks.Values.FirstOrDefault(x => x.ProjectId == t.ProjectId && x.Source == "flows" && x.SourceRef == t.SourceRef && x.DeletedAt == null) is { } there)
                return Done(new CreatedTask(there, true));
            if (_tasks.ContainsKey(t.Id)) throw new InvalidOperationException($"duplicate task id {t.Id}");
            if (!_statuses.TryGetValue(t.StatusId, out var status) || status.ProjectId != t.ProjectId) throw new StatusGoneException(t.StatusId);
            // Everything that can fail is checked above: the number is taken only for an insert that happens
            var number = project.NextNumber;
            _projects[project.Id] = project with { NextNumber = number + 1 };
            var rank = input.Rank ?? TasksRanks.After(Column(t.StatusId).LastOrDefault()?.Rank);
            var task = t with
            {
                Rank = rank, Number = number, Version = 1, DeletedAt = null, UpdatedAt = t.CreatedAt,
                Assignees = [.. t.Assignees.Order(StringComparer.Ordinal)], Labels = [.. t.Labels.Order(StringComparer.Ordinal)],
            };
            _tasks[task.Id] = task;
            if (input.Rank == null && rank.Length > TasksRanks.MaxLength) Renumber(task.StatusId);
            _activity.AddRange(input.Activity);
            foreach (var userId in input.Watchers) AddWatcher(task.Id, userId);
            _mentions.AddRange(input.Mentions);
            return Done(new CreatedTask(_tasks[task.Id]));
        }
    }

    private void AddWatcher(string taskId, string userId)
    {
        if (!_watchers.Any(w => w.TaskId == taskId && w.UserId == userId)) _watchers.Add((taskId, userId));
    }

    public Task<TaskRecord?> GetTaskByIdAsync(string id)
    {
        lock (_gate) return Done(_tasks.TryGetValue(id, out var t) && t.DeletedAt == null ? t : null);
    }

    public Task<TaskRecord?> GetTaskByNumberAsync(string projectId, int number)
    {
        lock (_gate) return Done(_tasks.Values.FirstOrDefault(t => t.ProjectId == projectId && t.Number == number && t.DeletedAt == null));
    }

    private bool Matches(TaskRecord t, TaskQuery q)
    {
        if (t.DeletedAt != null) return false;
        if (!_projects.TryGetValue(t.ProjectId, out var project) || !Visible(project, q.Scope)) return false;
        if (q.ProjectId != null && t.ProjectId != q.ProjectId) return false;
        _statuses.TryGetValue(t.StatusId, out var status);
        if (q.StatusId != null && t.StatusId != q.StatusId) return false;
        if (q.StatusName != null && (status == null || TasksRules.LooseName(status.Name) != TasksRules.LooseName(q.StatusName))) return false;
        if (q.Category == "open" ? status?.Category == "done" : q.Category != null && status?.Category != q.Category) return false;
        if (q.AssigneeId != null && !t.Assignees.Contains(q.AssigneeId)) return false;
        if (q.ReporterId != null && t.ReporterId != q.ReporterId) return false;
        if (q.LabelId != null && !t.Labels.Contains(q.LabelId)) return false;
        if (q.LabelName != null && !t.Labels.Any(id => _labels.TryGetValue(id, out var l) && l.Name.ToLowerInvariant() == q.LabelName.ToLowerInvariant())) return false;
        if (q.Priority != null && t.Priority != q.Priority) return false;
        if (q.ParentId == "none" ? t.ParentId != null : q.ParentId != null && t.ParentId != q.ParentId) return false;
        if (q.Due != null)
        {
            if (q.Due == "none")
            {
                if (t.DueAt != null) return false;
            }
            else
            {
                if (t.DueAt == null) return false;
                if (q.Due == "overdue" && !(string.CompareOrdinal(t.DueAt, q.StartOfToday) < 0 && status?.Category != "done")) return false;
                if (q.Due == "today" && !(string.CompareOrdinal(t.DueAt, q.StartOfToday) >= 0 && string.CompareOrdinal(t.DueAt, q.EndOfToday) < 0)) return false;
                if (q.Due == "week" && !(string.CompareOrdinal(t.DueAt, q.StartOfToday) >= 0 && string.CompareOrdinal(t.DueAt, q.EndOfWeek) < 0)) return false;
            }
        }
        if ((q.DueFrom != null || q.DueTo != null) && (t.DueAt == null || (q.DueFrom != null && string.CompareOrdinal(t.DueAt, q.DueFrom) < 0) || (q.DueTo != null && string.CompareOrdinal(t.DueAt, q.DueTo) >= 0))) return false;
        var needle = q.Q?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(needle))
        {
            var refMatch = q.QRef is { } r && project.Key == r.Key && t.Number == r.Number;
            if (!refMatch && !t.Title.ToLowerInvariant().Contains(needle, StringComparison.Ordinal) && !t.Description.ToLowerInvariant().Contains(needle, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    public Task<Page<TaskRow>> ListTasksAsync(TaskQuery query)
    {
        lock (_gate)
        {
            string KeyOf(TaskRow r) => _projects.TryGetValue(r.Task.ProjectId, out var p) ? p.Key : "";
            var all = _tasks.Values.Where(t => Matches(t, query)).Select(Row).ToList();
            all.Sort((a, b) => TaskOrder.Compare(a, b, query.Sort, KeyOf));
            return Done(PageOf(all, query.Paging));
        }
    }

    public Task<IReadOnlyList<BoardColumn>> BoardAsync(string projectId, int perStatus)
    {
        lock (_gate)
        {
            var output = new List<BoardColumn>();
            foreach (var s in _statuses.Values.Where(s => s.ProjectId == projectId).OrderBy(s => s.Position).ThenBy(s => s.Id, StringComparer.Ordinal))
            {
                var column = Column(s.Id);
                output.Add(new BoardColumn(s.Id, column.Count, [.. column.Take(perStatus).Select(Row)]));
            }
            return Done<IReadOnlyList<BoardColumn>>(output);
        }
    }

    public Task<Page<TaskRow>> BoardPageAsync(string projectId, string statusId, TasksPageRequest paging)
    {
        lock (_gate)
        {
            if (!_statuses.TryGetValue(statusId, out var status) || status.ProjectId != projectId) return Done(new Page<TaskRow>([], 0));
            var page = PageOf(Column(statusId), paging);
            return Done(new Page<TaskRow>([.. page.Items.Select(Row)], page.Total));
        }
    }

    public Task<Updated<TaskRecord>> UpdateTaskAsync(string id, TaskChange change)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task) || task.DeletedAt != null) return Done(Updated<TaskRecord>.NotFound);
            // A task written into a status (a move into the status it is in too): the status must still be one of the task's project
            var target = change.Place?.StatusId ?? change.StatusId;
            if (target != null && (!_statuses.TryGetValue(target, out var targetStatus) || targetStatus.ProjectId != task.ProjectId)) throw new StatusGoneException(target);
            if (change.ExpectedVersion != null && task.Version != change.ExpectedVersion) return Done(Updated<TaskRecord>.Conflict(task));
            var renumberAfter = change.RenumberColumn;
            var rank = task.Rank;
            if (change.Place is { } place)
            {
                var plan = TasksRules.PlanPlacement(() => WindowOf(place.StatusId, id, place.Before, place.After), () => Renumber(place.StatusId));
                rank = plan.Rank;
                renumberAfter |= plan.Renumber;
            }
            // Renumbering may have changed the stored rank of the task itself (it is in the column when it stays there)
            var current = _tasks[id];
            var next = current with
            {
                Title = change.Title ?? current.Title, Description = change.Description ?? current.Description, StatusId = change.StatusId ?? current.StatusId,
                Priority = change.Priority ?? current.Priority, ParentId = change.SetParent ? change.ParentId : current.ParentId, DueAt = change.SetDue ? change.DueAt : current.DueAt,
                StartAt = change.SetStart ? change.StartAt : current.StartAt, CompletedAt = change.SetCompleted ? change.CompletedAt : current.CompletedAt,
                Rank = change.Place != null ? rank : current.Rank, Version = current.Version + 1, UpdatedAt = change.Now,
                Assignees = change.Assignees != null ? [.. change.Assignees.Order(StringComparer.Ordinal)] : current.Assignees,
                Labels = change.Labels != null ? [.. change.Labels.Order(StringComparer.Ordinal)] : current.Labels,
            };
            _tasks[id] = next;
            _activity.AddRange(change.Activity);
            foreach (var userId in change.Watchers) AddWatcher(id, userId);
            _mentions.AddRange(change.Mentions);
            if (renumberAfter) Renumber(next.StatusId);
            return Done(Updated<TaskRecord>.Success(_tasks[id]));
        }
    }

    public Task<int> CountSubtasksAsync(string taskId)
    {
        lock (_gate) return Done(_tasks.Values.Count(t => t.ParentId == taskId && t.DeletedAt == null));
    }

    public Task<Updated<TaskRecord>> SoftDeleteTaskAsync(string id, int? expectedVersion, ActivityRecord activity, string now)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task) || task.DeletedAt != null) return Done(Updated<TaskRecord>.NotFound);
            if (expectedVersion != null && task.Version != expectedVersion) return Done(Updated<TaskRecord>.Conflict(task));
            foreach (var sub in _tasks.Values.Where(t => t.ParentId == id && t.DeletedAt == null).ToList()) _tasks[sub.Id] = sub with { DeletedAt = now, Version = sub.Version + 1, UpdatedAt = now };
            _tasks[id] = task with { DeletedAt = now, Version = task.Version + 1, UpdatedAt = now };
            _activity.Add(activity);
            return Done(Updated<TaskRecord>.Success(_tasks[id]));
        }
    }

    public Task<int> PurgeDeletedAsync(string before)
    {
        lock (_gate)
        {
            var ids = new HashSet<string>(_tasks.Values.Where(t => t.DeletedAt != null && string.CompareOrdinal(t.DeletedAt, before) < 0).Select(t => t.Id));
            RemoveTasks(ids);
            return Done(ids.Count);
        }
    }

    // ------------------------------------------------------------------ the place of a task in a column

    private MoveWindow WindowOf(string statusId, string? excludeId, string? before, string? after)
    {
        var column = Column(statusId, excludeId);
        static Anchor AnchorOf(TaskRecord t) => new(t.Id, t.Rank);
        Anchor? last = column.Count > 0 ? AnchorOf(column[^1]) : null;
        BeforeInfo? b = null;
        AfterInfo? a = null;
        var bi = before != null ? column.FindIndex(t => t.Id == before) : -1;
        if (bi >= 0) b = new BeforeInfo(AnchorOf(column[bi]), bi > 0 ? AnchorOf(column[bi - 1]) : null);
        var ai = after != null ? column.FindIndex(t => t.Id == after) : -1;
        if (ai >= 0) a = new AfterInfo(AnchorOf(column[ai]), ai < column.Count - 1 ? AnchorOf(column[ai + 1]) : null);
        return new MoveWindow { Last = last, Before = b, After = a };
    }

    public Task<MoveWindow> ColumnWindowAsync(string statusId, string? excludeId, string? before, string? after)
    {
        lock (_gate) return Done(WindowOf(statusId, excludeId, before, after));
    }

    public Task RenumberColumnAsync(string statusId, string now)
    {
        lock (_gate) Renumber(statusId);
        return Task.CompletedTask;
    }

    public Task<Anchor?> LastRankAsync(string statusId)
    {
        lock (_gate)
        {
            var last = Column(statusId).LastOrDefault();
            return Done(last == null ? null : new Anchor(last.Id, last.Rank));
        }
    }

    // ------------------------------------------------------------------ comments, activity, watchers, mentions

    public Task<CommentRecord?> InsertCommentAsync(CommentRecord comment, ActivityRecord activity, IReadOnlyList<MentionRecord> mentions, IReadOnlyList<string> watchers)
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(comment.SourceRef) && _comments.Values.FirstOrDefault(c => c.TaskId == comment.TaskId && c.SourceRef == comment.SourceRef && c.DeletedAt == null) is { } there)
                return Done<CommentRecord?>(there);
            _comments[comment.Id] = comment;
            _activity.Add(activity);
            _mentions.AddRange(mentions);
            foreach (var userId in watchers) AddWatcher(comment.TaskId, userId);
        }
        return Done<CommentRecord?>(null);
    }

    public Task<CommentRecord?> GetCommentAsync(string id)
    {
        lock (_gate) return Done(_comments.GetValueOrDefault(id));
    }

    public Task<CommentRecord?> UpdateCommentAsync(string id, CommentPatch patch, ActivityRecord activity, IReadOnlyList<MentionRecord> mentions, string now)
    {
        lock (_gate)
        {
            if (!_comments.TryGetValue(id, out var c)) return Done<CommentRecord?>(null);
            var next = c with
            {
                Body = patch.Body ?? c.Body, EditedAt = patch.SetEditedAt ? patch.EditedAt : c.EditedAt, DeletedAt = patch.SetDeletedAt ? patch.DeletedAt : c.DeletedAt, UpdatedAt = now,
            };
            _comments[id] = next;
            _activity.Add(activity);
            _mentions.AddRange(mentions);
            return Done<CommentRecord?>(next);
        }
    }

    public Task<Page<CommentRecord>> ListCommentsAsync(string taskId, TasksPageRequest paging)
    {
        lock (_gate)
        {
            var all = _comments.Values.Where(c => c.TaskId == taskId).OrderBy(c => c.CreatedAt, StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
            return Done(PageOf(all, paging));
        }
    }

    public Task<Page<ActivityRecord>> ListActivityAsync(string taskId, TasksPageRequest paging)
    {
        lock (_gate)
        {
            var all = _activity.Where(a => a.TaskId == taskId).OrderByDescending(a => a.At, StringComparer.Ordinal).ThenByDescending(a => a.Id, StringComparer.Ordinal).ToList();
            return Done(PageOf(all, paging));
        }
    }

    public Task AddWatchersAsync(string taskId, IReadOnlyList<string> userIds, string now)
    {
        lock (_gate) foreach (var userId in userIds) AddWatcher(taskId, userId);
        return Task.CompletedTask;
    }

    public Task RemoveWatcherAsync(string taskId, string userId)
    {
        lock (_gate) _watchers.RemoveAll(w => w.TaskId == taskId && w.UserId == userId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListWatchersAsync(string taskId)
    {
        lock (_gate) return Done<IReadOnlyList<string>>([.. _watchers.Where(w => w.TaskId == taskId).Select(w => w.UserId).Order(StringComparer.Ordinal)]);
    }

    public Task<int> MarkMentionsReadAsync(string userId, AccessScope scope, string now, IReadOnlyList<string>? taskIds = null)
    {
        lock (_gate)
        {
            var wanted = taskIds != null ? new HashSet<string>(taskIds) : null;
            var n = 0;
            for (var i = 0; i < _mentions.Count; i++)
            {
                var m = _mentions[i];
                if (m.UserId != userId || m.ReadAt != null || (wanted != null && !wanted.Contains(m.TaskId))) continue;
                if (!_tasks.TryGetValue(m.TaskId, out var task) || task.DeletedAt != null || !_projects.TryGetValue(task.ProjectId, out var project) || !Visible(project, scope)) continue;
                _mentions[i] = m with { ReadAt = now };
                n++;
            }
            return Done(n);
        }
    }

    public Task<bool> ClaimReminderRunAsync(string day, string now)
    {
        lock (_gate)
        {
            if (_reminderRuns.ContainsKey(day)) return Done(false);
            _reminderRuns[day] = now;
            return Done(true);
        }
    }

    public Task<int> PruneReminderRunsAsync(string before)
    {
        lock (_gate)
        {
            var old = _reminderRuns.Where(r => string.CompareOrdinal(r.Value, before) < 0).Select(r => r.Key).ToList();
            foreach (var day in old) _reminderRuns.Remove(day);
            return Done(old.Count);
        }
    }

    // ------------------------------------------------------------------ my work

    private List<(TaskRecord Task, string? At)> MyTasks(string kind, MyWorkQuery q)
    {
        bool Open(TaskRecord t) => t.DeletedAt == null && CategoryOf(t.StatusId) != "done" && _projects.TryGetValue(t.ProjectId, out var p) && p.ArchivedAt == null && Visible(p, q.Scope);
        switch (kind)
        {
            case "assigned": return [.. _tasks.Values.Where(t => Open(t) && t.Assignees.Contains(q.UserId)).Select(t => (t, (string?)null))];
            case "due": return [.. _tasks.Values.Where(t => Open(t) && t.Assignees.Contains(q.UserId) && t.DueAt != null && string.CompareOrdinal(t.DueAt, q.DueBefore) < 0).Select(t => (t, (string?)null))];
            case "watching": return [.. _tasks.Values.Where(t => Open(t) && _watchers.Any(w => w.TaskId == t.Id && w.UserId == q.UserId)).Select(t => (t, (string?)null))];
            case "mentioned":
                var seen = new Dictionary<string, (TaskRecord Task, string? At)>();
                foreach (var m in _mentions.Where(x => x.UserId == q.UserId && x.ReadAt == null).OrderByDescending(x => x.At, StringComparer.Ordinal))
                {
                    if (_tasks.TryGetValue(m.TaskId, out var task) && task.DeletedAt == null && _projects.TryGetValue(task.ProjectId, out var project) && Visible(project, q.Scope) && !seen.ContainsKey(task.Id)) seen[task.Id] = (task, m.At);
                }
                return [.. seen.Values];
            default: return [];
        }
    }

    public Task<IReadOnlyList<MyWorkRow>> MyWorkAsync(string kind, MyWorkQuery query)
    {
        lock (_gate)
        {
            static string When((TaskRecord Task, string? At) r) => r.At ?? r.Task.CreatedAt;
            var rows = MyTasks(kind, query);
            rows.Sort((a, b) =>
            {
                var w = TasksKinds.PriorityWeight(b.Task.Priority).CompareTo(TasksKinds.PriorityWeight(a.Task.Priority));
                if (w != 0) return w;
                var c = string.CompareOrdinal(When(b), When(a));
                return c != 0 ? Math.Sign(c) : Math.Sign(string.CompareOrdinal(a.Task.Id, b.Task.Id));
            });
            return Done<IReadOnlyList<MyWorkRow>>([.. rows.Take(query.Limit).Select(r => new MyWorkRow(kind, Row(r.Task), r.At))]);
        }
    }

    public Task<IReadOnlyDictionary<string, int>> MyWorkCountsAsync(MyWorkQuery query)
    {
        lock (_gate) return Done<IReadOnlyDictionary<string, int>>(MyWorkKinds.All.ToDictionary(k => k, k => MyTasks(k, query).Count));
    }
}

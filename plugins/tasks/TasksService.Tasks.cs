using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Plugin.Tasks;

public sealed partial class TasksService
{
    /// <summary>The checked fields of a write (a field that is not given stays as the task has it).</summary>
    private sealed class UpdateFields
    {
        public string? Title, Description, StatusId, Priority;
        public List<string>? Assignees, Labels;
        public bool HasParent, HasDue, HasStart;
        public string? ParentId, DueAt, StartAt;
    }

    /// <summary>Parses and checks the fields of a write against the project; the lists are the final lists.</summary>
    private async Task<UpdateFields> UpdateInputAsync(JsonObject body, ProjectContext ctx, TaskRecord? task)
    {
        var output = new UpdateFields();
        if (Present(body, "title")) output.Title = Text(body["title"], "title", TasksLimits.Title, 1);
        if (Present(body, "description")) output.Description = Text(body["description"], "description", TasksLimits.Description, 0, false);
        if (Present(body, "priority")) output.Priority = OneOf(body["priority"], "priority", TasksKinds.Priorities);
        if (Present(body, "dueAt")) (output.HasDue, output.DueAt) = (true, ResolveDueAt(body["dueAt"], "dueAt"));
        if (Present(body, "startAt")) (output.HasStart, output.StartAt) = (true, ResolveStartAt(body["startAt"], "startAt"));
        var start = output.HasStart ? output.StartAt : task?.StartAt;
        var due = output.HasDue ? output.DueAt : task?.DueAt;
        if ((output.HasStart || output.HasDue) && start != null && due != null && string.CompareOrdinal(start[..10], due[..10]) > 0) throw TasksException.InvalidField("startAt", "startAt is after dueAt");
        if (Present(body, "statusId"))
        {
            var id = AsString(body["statusId"]) ?? throw TasksException.InvalidField("statusId", "statusId must be a status of the project");
            var statuses = await _store.ListStatusesAsync(ctx.Project.Id);
            if (!statuses.Any(s => s.Id == id)) throw TasksException.InvalidField("statusId", "statusId is not a status of this project");
            output.StatusId = id;
        }
        if (Present(body, "assignees")) output.Assignees = await PeopleAsync(body["assignees"], "assignees", ctx, TasksLimits.AssigneesPerTask);
        if (Present(body, "labels"))
        {
            var raw = StringList(body["labels"]) ?? throw TasksException.InvalidField("labels", "labels must be a list of label ids");
            var ids = Unique(raw);
            if (ids.Count > TasksLimits.LabelsPerTask) throw TasksException.InvalidField("labels", $"a task has at most {TasksLimits.LabelsPerTask} labels");
            var known = (await _store.ListLabelsAsync(ctx.Project.Id)).Select(l => l.Id).ToHashSet();
            var unknown = ids.FirstOrDefault(id => !known.Contains(id));
            if (unknown != null) throw TasksException.InvalidField("labels", $"{unknown} is not a label of this project");
            output.Labels = ids;
        }
        if (Present(body, "parentId")) (output.HasParent, output.ParentId) = (true, await ParentOfAsync(body["parentId"], ctx, task));
        return output;
    }

    /// <summary>A parent: a task of the same project that has no parent itself; a task that has subtasks cannot get one.</summary>
    private async Task<string?> ParentOfAsync(JsonNode? value, ProjectContext ctx, TaskRecord? task)
    {
        if (value == null) return null;
        TasksException Bad() => TasksException.InvalidField("parentId", "parentId must be a task of this project that is not a subtask itself");
        var parsed = TasksRules.ParseTaskRef(AsString(value)) ?? throw Bad();
        var parent = !parsed.IsRef ? await _store.GetTaskByIdAsync(parsed.Id!)
            : parsed.Key == ctx.Project.Key ? await _store.GetTaskByNumberAsync(ctx.Project.Id, parsed.Number) : null;
        if (parent == null || parent.ProjectId != ctx.Project.Id || parent.ParentId != null || parent.Id == task?.Id) throw Bad();
        if (task != null && await _store.CountSubtasksAsync(task.Id) > 0) throw TasksException.InvalidField("parentId", "a task that has subtasks cannot become a subtask");
        return parent.Id;
    }

    public async Task<JsonObject> CreateTaskAsync(TasksCaller caller, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var body = BodyOf(input);
        var ctx = await ProjectAsync(access, AsString(body["project"]), "member");
        if (access.Flow == null && (Present(body, "source") || Present(body, "sourceRef")) && !access.Subject.Admin) throw TasksException.Forbidden(TasksNames.Admin);
        if (!Present(body, "title")) throw TasksException.InvalidField("title", "title is required");
        var fields = await UpdateInputAsync(body, ctx, null);
        var statuses = await _store.ListStatusesAsync(ctx.Project.Id);
        var status = statuses.FirstOrDefault(s => s.Id == fields.StatusId) ?? TasksRules.DefaultStatusOf(statuses) ?? throw TasksException.InvalidField("statusId", "the project has no status");
        var now = Stamp();
        var id = Guid.NewGuid().ToString();
        var assignees = fields.Assignees ?? [];
        var mentions = (await MentionsInAsync(fields.Description ?? "", "description", ctx)).Select(u => Mention(id, null, u, access, now)).ToList();
        // A step of a flow says where the task came from: the flows plugin and the run (never what its config says)
        var source = access.Flow != null ? "flows" : body["source"] == null ? null : Text(body["source"], "source", 64, 1);
        if (access.Flow != null) await CheckFlowLimitsAsync(access.Flow);
        var sourceRef = access.Flow != null ? access.Flow.Key ?? access.Flow.RunId : body["sourceRef"] == null ? null : Text(body["sourceRef"], "sourceRef", 200, 1);
        var created = await GuardStatus(() => _store.CreateTaskOnceAsync(new NewTask
        {
            Task = new TaskRecord
            {
                Id = id, ProjectId = ctx.Project.Id, Title = fields.Title!, Description = fields.Description ?? "", StatusId = status.Id, Priority = fields.Priority ?? "none",
                ReporterId = access.UserId ?? (access.Flow != null ? access.ActorId : null), ParentId = fields.ParentId, DueAt = fields.DueAt, StartAt = fields.StartAt, CompletedAt = TasksRules.CompletedAtAfter(null, status.Category, null, now),
                Source = source, SourceRef = sourceRef, CreatedAt = now, UpdatedAt = now, Assignees = assignees, Labels = fields.Labels ?? [],
            },
            Activity = [ActivityOf(id, access, now, "created", null)],
            Watchers = Unique((access.UserId != null ? [access.UserId] : Enumerable.Empty<string>()).Concat(assignees)),
            Mentions = mentions,
            // Only the create of a step (its key is <runId>:<nodeId>:<visit>) is looked up; a command or a tool of the run carries the bare run id and makes a task every time
            DedupeBySourceRef = access.Flow?.Key != null,
        }, now));
        var task = created.Task;
        // The step ran before and made this task: it is answered again, nothing is published a second time
        if (created.Existed) return await TaskViewAsync(task);
        await EmitAsync("task:created", access, ctx, new EventData(new TaskRef2(task.Id, task.Number, task.Version)));
        Tell(access, ctx, task, () => Task.FromResult(new SituationLists(Assigned: assignees, Mentioned: [.. mentions.Select(m => m.UserId)])), new NotifyExtra(Excerpt: fields.Description), $"v{task.Version}");
        return await TaskViewAsync(task);
    }

    public async Task<JsonObject> GetTaskAsync(TasksCaller caller, string reference)
    {
        var access = await AccessAsync(caller);
        var ctx = await TaskAsync(access, reference, "viewer");
        var view = await TaskViewAsync(ctx.Task);
        var watchers = await _store.ListWatchersAsync(ctx.Task.Id);
        // A read never writes (spec section 17): the caller's mentions stay unread until `POST /my-work/mentions/read`
        view["watching"] = access.UserId != null && watchers.Contains(access.UserId);
        return view;
    }

    public Task<JsonObject> UpdateTaskAsync(TasksCaller caller, string reference, JsonNode? input) => WriteTaskAsync(caller, reference, input, true);

    /// <summary>
    /// The same write without a version from the caller: for a terminal command or a tool, where nobody holds an older view of the task (it writes on the version it
    /// reads, and reads again when someone else wrote in between). The routes keep <c>expectedVersion</c>.
    /// </summary>
    public Task<JsonObject> UpdateTaskLatestAsync(TasksCaller caller, string reference, JsonNode? input) => WriteTaskAsync(caller, reference, input, false);

    private async Task<JsonObject> WriteTaskAsync(TasksCaller caller, string reference, JsonNode? input, bool versioned)
    {
        var access = await AccessAsync(caller);
        var body = BodyOf(input);
        for (var attempt = 1; ; attempt++)
        {
            var ctx = await TaskAsync(access, reference, "member");
            var expected = versioned ? VersionOf(body["expectedVersion"]) : ctx.Task.Version;
            if (ctx.Task.Version != expected) throw TasksException.Conflict(new JsonObject { ["task"] = await TaskViewAsync(ctx.Task) });
            // The four relative fields become the final lists, unless the body gives a full list itself
            var merged = new JsonObject();
            foreach (var (k, v) in await RelativeListsAsync(body, ctx)) merged[k] = v;
            foreach (var (k, v) in body) merged[k] = v?.DeepClone();
            var fields = await UpdateInputAsync(merged, ctx.AsProject(), ctx.Task);
            try
            {
                return await TaskViewAsync(await ApplyUpdateAsync(access, ctx, fields, expected));
            }
            catch (TasksException err) when (!versioned && attempt < 3 && err.Code == "conflict" && string.IsNullOrEmpty(err.Field))
            {
                // someone else wrote in between: read again
            }
        }
    }

    /// <summary>Writes the changes of <paramref name="fields"/> over the task: activity rows, <c>completedAt</c> and the place at the end of the column for a status change, mentions, watchers. Nothing changed: nothing written.</summary>
    private async Task<TaskRecord> ApplyUpdateAsync(Access access, TaskContext ctx, UpdateFields fields, int? expectedVersion, List<BulkNote>? bulk = null)
    {
        var task = ctx.Task;
        var now = Stamp();
        var activity = new List<ActivityRecord>();
        var changed = new List<string>();
        string? title = null, description = null, priority = null, statusId = null;
        var (setParent, parentId, setDue, dueAt, setStart, startAt, setCompleted, completedAt) = (false, (string?)null, false, (string?)null, false, (string?)null, false, (string?)null);
        void Change(string field, JsonNode? from, JsonNode? to)
        {
            changed.Add(field);
            activity.Add(ActivityOf(task.Id, access, now, "changed", field, from, to));
        }
        if (fields.Title != null && fields.Title != task.Title)
        {
            title = fields.Title;
            Change("title", task.Title, fields.Title);
        }
        var newMentions = new List<string>();
        (StatusRecord? From, StatusRecord To)? statusMove = null;
        TaskPlace? place = null;
        if (fields.Description != null && fields.Description != task.Description)
        {
            description = fields.Description;
            Change("description", ClipText(task.Description), ClipText(fields.Description));
            newMentions = await MentionsInAsync(fields.Description, "description", ctx.AsProject(), task.Description);
        }
        if (fields.Priority != null && fields.Priority != task.Priority)
        {
            priority = fields.Priority;
            Change("priority", task.Priority, fields.Priority);
        }
        if (fields.HasDue && fields.DueAt != task.DueAt)
        {
            (setDue, dueAt) = (true, fields.DueAt);
            Change("dueAt", task.DueAt, fields.DueAt);
        }
        if (fields.HasStart && fields.StartAt != task.StartAt)
        {
            (setStart, startAt) = (true, fields.StartAt);
            Change("startAt", task.StartAt, fields.StartAt);
        }
        if (fields.HasParent && fields.ParentId != task.ParentId)
        {
            (setParent, parentId) = (true, fields.ParentId);
            Change("parent", task.ParentId, fields.ParentId);
        }
        List<string>? assignees = null;
        if (fields.Assignees != null && !SameList(fields.Assignees, task.Assignees))
        {
            assignees = fields.Assignees;
            var names = await NamesAsync(task.Assignees.Concat(fields.Assignees));
            Change("assignees", ArrayOf(task.Assignees.Select(id => (JsonNode?)new JsonObject { ["id"] = id, ["name"] = names.GetValueOrDefault(id) })),
                ArrayOf(fields.Assignees.Select(id => (JsonNode?)new JsonObject { ["id"] = id, ["name"] = names.GetValueOrDefault(id) })));
        }
        List<string>? labels = null;
        if (fields.Labels != null && !SameList(fields.Labels, task.Labels))
        {
            labels = fields.Labels;
            var known = (await _store.ListLabelsAsync(ctx.Project.Id)).ToDictionary(l => l.Id, l => l.Name);
            Change("labels", ArrayOf(task.Labels.Select(id => (JsonNode?)new JsonObject { ["id"] = id, ["name"] = known.GetValueOrDefault(id) })),
                ArrayOf(fields.Labels.Select(id => (JsonNode?)new JsonObject { ["id"] = id, ["name"] = known.GetValueOrDefault(id) })));
        }
        if (fields.StatusId != null && fields.StatusId != task.StatusId)
        {
            var statuses = await _store.ListStatusesAsync(ctx.Project.Id);
            var from = statuses.FirstOrDefault(s => s.Id == task.StatusId);
            var to = statuses.FirstOrDefault(s => s.Id == fields.StatusId) ?? throw TasksException.StatusGone();
            statusId = to.Id;
            place = new TaskPlace(to.Id);
            (setCompleted, completedAt) = (true, TasksRules.CompletedAtAfter(from?.Category ?? "todo", to.Category, task.CompletedAt, now));
            Change("status", from != null ? new JsonObject { ["id"] = from.Id, ["name"] = from.Name } : null, new JsonObject { ["id"] = to.Id, ["name"] = to.Name });
            statusMove = (from, to);
        }
        if (changed.Count == 0) return task;
        var result = await GuardStatus(() => _store.UpdateTaskAsync(task.Id, new TaskChange
        {
            ExpectedVersion = expectedVersion, ProjectId = ctx.Project.Id, Title = title, Description = description, StatusId = statusId, Priority = priority,
            SetParent = setParent, ParentId = parentId, SetDue = setDue, DueAt = dueAt, SetStart = setStart, StartAt = startAt, SetCompleted = setCompleted, CompletedAt = completedAt,
            Assignees = assignees, Labels = labels, Activity = activity, Watchers = assignees ?? [], Mentions = [.. newMentions.Select(u => Mention(task.Id, null, u, access, now))], Place = place, Now = now,
        }));
        if (!result.Ok)
        {
            if (result.Reason == "not_found") throw TasksException.NotFound();
            throw TasksException.Conflict(new JsonObject { ["task"] = await TaskViewAsync(result.Current!) });
        }
        var written = result.Value!;
        var reference = new TaskRef2(written.Id, written.Number, written.Version);
        // A change of status is a move, whichever way it was made; the other fields of the same write are an update
        if (statusMove != null) await EmitAsync("task:moved", access, ctx.AsProject(), new EventData(reference, ["status"], statusMove));
        var others = changed.Where(f => f != "status").ToList();
        if (others.Count > 0) await EmitAsync("task:updated", access, ctx.AsProject(), new EventData(reference, others));
        var addedAssignees = assignees?.Where(a => !task.Assignees.Contains(a)).ToList();
        var note = new BulkNote(ctx.AsProject(), written,
            // The watchers as they are after the write (a person just assigned is one)
            async () => new SituationLists(Assigned: addedAssignees, Mentioned: newMentions, StatusAudience: statusMove != null ? await _store.ListWatchersAsync(task.Id) : null),
            new NotifyExtra(description, statusMove?.To.Name), $"v{written.Version}");
        if (bulk != null) bulk.Add(note);
        else Tell(access, note.Ctx, note.Task, note.Situation, note.Content, note.Token);
        return written;
    }

    public Task DeleteTaskAsync(TasksCaller caller, string reference, JsonNode? expectedVersion) => RemoveTaskAsync(caller, reference, expectedVersion, true);

    /// <summary><see cref="DeleteTaskAsync"/> on the version it reads (a terminal command or a tool).</summary>
    public Task DeleteTaskLatestAsync(TasksCaller caller, string reference) => RemoveTaskAsync(caller, reference, null, false);

    private async Task RemoveTaskAsync(TasksCaller caller, string reference, JsonNode? expectedVersion, bool versioned)
    {
        var access = await AccessAsync(caller);
        var ctx = await TaskAsync(access, reference, "admin");
        var expected = versioned ? VersionOf(expectedVersion) : ctx.Task.Version;
        if (ctx.Task.Version != expected) throw TasksException.Conflict(new JsonObject { ["task"] = await TaskViewAsync(ctx.Task) });
        var result = await _store.SoftDeleteTaskAsync(ctx.Task.Id, expected, ActivityOf(ctx.Task.Id, access, Stamp(), "deleted", null), Stamp());
        if (!result.Ok)
        {
            if (result.Reason == "not_found") throw TasksException.NotFound();
            throw TasksException.Conflict(new JsonObject { ["task"] = await TaskViewAsync(result.Current!) });
        }
        AuditOf(access, "task.delete", TasksRules.FormatRef(ctx.Project.Key, ctx.Task.Number));
        await EmitAsync("task:deleted", access, ctx.AsProject(), new EventData(new TaskRef2(result.Value!.Id, result.Value.Number, result.Value.Version)));
    }

    // ------------------------------------------------------------------ move

    /// <summary>A neighbour named in a move: <c>KEY-n</c> of this project or an id; anything else (or nothing) is no neighbour.</summary>
    private async Task<string?> NeighbourIdAsync(JsonNode? value, ProjectContext ctx)
    {
        var parsed = TasksRules.ParseTaskRef(AsString(value));
        if (parsed == null) return null;
        if (!parsed.Value.IsRef) return parsed.Value.Id;
        if (parsed.Value.Key != ctx.Project.Key) return null;
        return (await _store.GetTaskByNumberAsync(ctx.Project.Id, parsed.Value.Number))?.Id;
    }

    public async Task<JsonObject> MoveTaskAsync(TasksCaller caller, string reference, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var ctx = await TaskAsync(access, reference, "member");
        var body = BodyOf(input);
        var statuses = await _store.ListStatusesAsync(ctx.Project.Id);
        var wanted = AsString(body["statusId"]);
        var to = wanted != null ? statuses.FirstOrDefault(s => s.Id == wanted) : null;
        if (to == null) throw TasksException.InvalidField("statusId", "statusId must be a status of this project");
        var moved = await PlaceAsync(access, ctx, statuses, to, await NeighbourIdAsync(body["before"], ctx.AsProject()), await NeighbourIdAsync(body["after"], ctx.AsProject()));
        return await TaskViewAsync(moved);
    }

    /// <summary>Puts the task in a status at a place: the store reads the neighbours and plans the rank inside the write (renumbering the column on a tie), without a version check.</summary>
    private async Task<TaskRecord> PlaceAsync(Access access, TaskContext ctx, IReadOnlyList<StatusRecord> statuses, StatusRecord to, string? before, string? after)
    {
        var task = ctx.Task;
        var now = Stamp();
        var activity = new List<ActivityRecord>();
        var fields = new List<string> { "rank" };
        var (setCompleted, completedAt) = (false, (string?)null);
        string? statusId = null;
        if (to.Id != task.StatusId)
        {
            var from = statuses.FirstOrDefault(s => s.Id == task.StatusId);
            statusId = to.Id;
            (setCompleted, completedAt) = (true, TasksRules.CompletedAtAfter(from?.Category ?? "todo", to.Category, task.CompletedAt, now));
            activity.Add(ActivityOf(task.Id, access, now, "changed", "status", from != null ? new JsonObject { ["id"] = from.Id, ["name"] = from.Name } : null, new JsonObject { ["id"] = to.Id, ["name"] = to.Name }));
            fields[0] = "status";
        }
        var result = await GuardStatus(() => _store.UpdateTaskAsync(task.Id, new TaskChange
        {
            ProjectId = ctx.Project.Id, StatusId = statusId, SetCompleted = setCompleted, CompletedAt = completedAt, Place = new TaskPlace(to.Id, before, after), Activity = activity, Now = now,
        }));
        if (!result.Ok) throw TasksException.NotFound();
        var written = result.Value!;
        await EmitAsync("task:moved", access, ctx.AsProject(), new EventData(new TaskRef2(written.Id, written.Number, written.Version), fields, (statuses.FirstOrDefault(s => s.Id == task.StatusId), to)));
        if (to.Id != task.StatusId) Tell(access, ctx.AsProject(), written, async () => new SituationLists(StatusAudience: await _store.ListWatchersAsync(task.Id)), new NotifyExtra(StatusName: to.Name), $"v{written.Version}");
        return written;
    }

    // ------------------------------------------------------------------ bulk

    /// <summary>
    /// One task of a bulk request, applied to the task as it is now: a version conflict (someone wrote between the read and the write) reads the task again and applies the change once
    /// more; a second conflict is the item's result <c>conflict</c>. Anything unexpected is <c>internal</c> (logged, nothing of it in the answer).
    /// </summary>
    private async Task<JsonObject> BulkItemAsync(Access access, string reference, JsonObject set, string? dueAt, List<BulkNote> notes)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // Each task is checked on its own: visible, writable, in a project that takes the change
                var ctx = await TaskAsync(access, reference, "member");
                var patch = new JsonObject();
                foreach (var (k, v) in await RelativeListsAsync(set, ctx)) patch[k] = v;
                if (Present(set, "statusId")) patch["statusId"] = set["statusId"]?.DeepClone();
                if (Present(set, "priority")) patch["priority"] = set["priority"]?.DeepClone();
                if (Present(set, "dueAt")) patch["dueAt"] = dueAt == null ? null : JsonValue.Create(dueAt);
                var fields = await UpdateInputAsync(patch, ctx.AsProject(), ctx.Task);
                var done = await ApplyUpdateAsync(access, ctx, fields, ctx.Task.Version, notes);
                return new JsonObject { ["ref"] = reference, ["ok"] = true, ["task"] = await TaskViewAsync(done) };
            }
            catch (TasksException err)
            {
                if (err.Code == "conflict" && attempt < 2) continue;
                var item = new JsonObject { ["ref"] = reference, ["ok"] = false, ["error"] = err.Code, ["message"] = err.Message };
                if (!string.IsNullOrEmpty(err.Field)) item["field"] = err.Field;
                return item;
            }
            catch (Exception err) when (err is not OperationCanceledException)
            {
                _options.Logger?.LogWarning("tasks: bulk change of {Ref}: {Message}: {Failure}", reference, err.Message, QdLogSafe.Failure(err));
                return new JsonObject { ["ref"] = reference, ["ok"] = false, ["error"] = "internal" };
            }
        }
    }

    public async Task<JsonObject> BulkAsync(TasksCaller caller, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var body = BodyOf(input);
        var refs = body["refs"] is JsonArray ra ? StringList(ra) : null;
        if (refs == null || refs.Count == 0) throw TasksException.InvalidField("refs", "refs must be a list of task refs");
        if (refs.Count > TasksLimits.BulkRefs) throw TasksException.InvalidField("refs", $"refs has at most {TasksLimits.BulkRefs} tasks");
        var set = BodyOf(body["set"]);
        string[] allowed = ["statusId", "priority", "addAssignees", "removeAssignees", "addLabels", "removeLabels", "dueAt"];
        // What the body says besides these changes is ignored, like every unknown field
        if (!allowed.Any(key => Present(set, key))) throw TasksException.InvalidField("set", "set must name at least one change");
        // The shape of the change is checked once, whatever the tasks
        if (Present(set, "priority")) OneOf(set["priority"], "set.priority", TasksKinds.Priorities);
        // Resolved once for the whole request, so every task gets the same day even across midnight
        var dueAt = Present(set, "dueAt") ? ResolveDueAt(set["dueAt"], "set.dueAt") : null;
        if (Present(set, "statusId") && AsString(set["statusId"]) == null) throw TasksException.InvalidField("set.statusId", "statusId must be a status id");
        foreach (var f in new[] { "addAssignees", "removeAssignees", "addLabels", "removeLabels" })
            if (Present(set, f) && StringList(set[f]) == null) throw TasksException.InvalidField($"set.{f}", $"{f} must be a list");
        var results = new JsonArray();
        // What each task would have told: one notification per person for the whole request, sent when it is done
        var notes = new List<BulkNote>();
        try
        {
            foreach (var reference in Unique(refs)) results.Add(await BulkItemAsync(access, reference, set, dueAt, notes));
        }
        finally
        {
            // Whatever happened to the last item, the people the earlier items touched are told (once each)
            TellBulk(access, notes, Guid.NewGuid().ToString());
        }
        var succeeded = results.Count(r => r!["ok"]!.GetValue<bool>());
        return new JsonObject { ["results"] = results, ["succeeded"] = succeeded, ["failed"] = results.Count - succeeded };
    }

    /// <summary>
    /// <c>addAssignees</c>, <c>removeAssignees</c>, <c>addLabels</c> and <c>removeLabels</c> of a write (a bulk <c>set</c>, a terminal command's edit) as the final
    /// lists of the task: people by id or name, labels by id or name; the people added must be able to see the project.
    /// </summary>
    private async Task<Dictionary<string, JsonNode?>> RelativeListsAsync(JsonObject set, TaskContext ctx)
    {
        var output = new Dictionary<string, JsonNode?>();
        foreach (var f in new[] { "addAssignees", "removeAssignees", "addLabels", "removeLabels" })
            if (Present(set, f) && StringList(set[f]) == null) throw TasksException.InvalidField(f, $"{f} must be a list");
        if (Present(set, "addAssignees") || Present(set, "removeAssignees"))
        {
            var removeIds = await ResolveNamesAsync(StringList(set["removeAssignees"]) ?? [], ctx.Task.Assignees);
            var add = Present(set, "addAssignees") && set["addAssignees"] != null ? await PeopleAsync(set["addAssignees"], "addAssignees", ctx.AsProject(), TasksLimits.AssigneesPerTask) : [];
            output["assignees"] = ArrayOf(Unique(ctx.Task.Assignees.Where(a => !removeIds.Contains(a)).Concat(add)).Select(x => (JsonNode?)JsonValue.Create(x)));
        }
        if (Present(set, "addLabels") || Present(set, "removeLabels"))
        {
            var known = await _store.ListLabelsAsync(ctx.Project.Id);
            List<string> Pick(JsonNode? list) => [.. (StringList(list) ?? []).Select(x => known.FirstOrDefault(l => l.Id == x || string.Equals(l.Name, x, StringComparison.OrdinalIgnoreCase))?.Id ?? x)];
            var remove = Pick(set["removeLabels"]);
            output["labels"] = ArrayOf(Unique(ctx.Task.Labels.Where(l => !remove.Contains(l)).Concat(Pick(set["addLabels"]))).Select(x => (JsonNode?)JsonValue.Create(x)));
        }
        return output;
    }

    private async Task<List<string>> ResolveNamesAsync(IReadOnlyList<string> names, IReadOnlyList<string> among)
    {
        var users = await UsersByIdAsync();
        return Unique(names.Select(n => among.Contains(n) ? n : users.Values.FirstOrDefault(u => string.Equals(u.Name, n, StringComparison.OrdinalIgnoreCase))?.Id ?? n));
    }

    // ------------------------------------------------------------------ lists

    private static TasksSortSpec ParseSort(string? value)
    {
        if (string.IsNullOrEmpty(value)) return new TasksSortSpec("updated", true);
        var desc = value.StartsWith('-');
        var field = desc ? value[1..] : value;
        if (!TasksSort.Fields.Contains(field)) throw TasksException.InvalidField("sort", $"sort must be one of {string.Join(", ", TasksSort.Fields)}, with a leading - for descending");
        return new TasksSortSpec(field, desc);
    }

    /// <summary>A person named in a filter: <c>me</c>, an id or a name; someone unknown matches nobody (the same answer as a person without tasks).</summary>
    private async Task<string> PersonFilterAsync(string value, Access access)
    {
        if (value == "me") return access.UserId ?? TasksRules.NilId;
        var users = await UsersByIdAsync();
        if (users.ContainsKey(value)) return value;
        return users.Values.FirstOrDefault(u => string.Equals(u.Name, value, StringComparison.OrdinalIgnoreCase))?.Id ?? (Directory() != null ? TasksRules.NilId : value);
    }

    private static readonly System.Text.RegularExpressions.Regex IdLike = new(@"\A[0-9a-f-]{36}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static string? Param(IReadOnlyDictionary<string, string?> query, string name) => query.TryGetValue(name, out var v) && !string.IsNullOrEmpty(v) ? v : null;

    public async Task<JsonObject> ListTasksAsync(TasksCaller caller, IReadOnlyDictionary<string, string?>? query = null)
    {
        query ??= new Dictionary<string, string?>();
        var access = await AccessAsync(caller);
        var paging = TasksPageRequest.Of(query);
        var sort = ParseSort(Param(query, "sort"));
        var bounds = TasksWhen.BoundsOf(Now, TimeZone);
        var q = new TaskQuery { Scope = access.Scope, Sort = sort, Paging = paging, StartOfToday = bounds.StartOfToday, EndOfToday = bounds.EndOfToday, EndOfWeek = bounds.EndOfWeek };
        string? projectId = null;
        if (Param(query, "project") is { } projectRef) projectId = (await ProjectAsync(access, projectRef, "viewer")).Project.Id;
        q.ProjectId = projectId;
        if (Param(query, "status") is { } status)
        {
            if (IdLike.IsMatch(status)) q.StatusId = status;
            else q.StatusName = status;
        }
        if (Param(query, "category") is { } category) q.Category = OneOf(category, "category", [.. TasksKinds.Categories, "open"]);
        if (Param(query, "priority") is { } priority) q.Priority = OneOf(priority, "priority", TasksKinds.Priorities);
        if (Param(query, "due") is { } due) q.Due = OneOf(due, "due", ["overdue", "today", "week", "none"]);
        if (Param(query, "assignee") is { } assignee) q.AssigneeId = await PersonFilterAsync(assignee, access);
        if (Param(query, "reporter") is { } reporter) q.ReporterId = await PersonFilterAsync(reporter, access);
        if (Param(query, "label") is { } label)
        {
            if (IdLike.IsMatch(label)) q.LabelId = label;
            else q.LabelName = label;
        }
        if (Param(query, "parent") is { } parent) q.ParentId = parent == "none" ? "none" : (await TaskAsync(access, parent, "viewer")).Task.Id;
        if (Param(query, "q") is { } text)
        {
            q.Q = text.Length > 200 ? text[..200] : text;
            if (TasksRules.ParseTaskRef(text.Trim()) is { IsRef: true } r) q.QRef = (r.Key!, r.Number);
        }
        async Task<JsonObject> Run()
        {
            var page = await _store.ListTasksAsync(q);
            return new JsonObject { ["total"] = page.Total, ["items"] = await TaskViewsAsync(page.Items) };
        }
        var cache = Cache;
        if (cache == null) return await Run();
        // The key says who asks and what: the answer depends on the caller's projects and on `assignee=me`; one project's writes drop its lists, any write the cross-project ones
        // The days are part of the key: after midnight in the tasks time zone the same question has another answer
        var basis = string.Join('\u0001', access.Identity, projectId, q.StatusId, q.StatusName, q.Category, q.AssigneeId, q.ReporterId, q.LabelId, q.LabelName, q.Priority, q.Due, q.ParentId, q.Q,
            q.QRef?.Key, q.QRef?.Number, sort.Field, sort.Desc, paging.Page, paging.Size, q.StartOfToday, q.EndOfToday, q.EndOfWeek);
        var key = $"list:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(basis))).ToLowerInvariant()[..40]}";
        return await cache.GetOrCreateAsync(key, Run, new QdCacheOptions { Ttl = ListCacheSeconds, Tags = [projectId != null ? $"project:{projectId}" : "lists"] });
    }

    private MyWorkQuery MyWorkQueryOf(Access access, int limit) => new()
    {
        UserId = access.UserId ?? TasksRules.NilId, Scope = access.Scope, Limit = limit, DueBefore = TasksWhen.BoundsOf(Now, TimeZone).DueBefore,
    };

    // ------------------------------------------------------------------ the board

    public async Task<JsonObject> BoardAsync(TasksCaller caller, string reference)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "viewer");
        async Task<JsonObject> Run()
        {
            var statuses = await _store.ListStatusesAsync(ctx.Project.Id);
            var columns = await _store.BoardAsync(ctx.Project.Id, TasksLimits.BoardPageSize);
            var byStatus = columns.ToDictionary(c => c.StatusId);
            var views = (await TaskViewsAsync([.. columns.SelectMany(c => c.Items)])).Select(v => (JsonObject)v!).ToDictionary(v => v["id"]!.GetValue<string>());
            return new JsonObject
            {
                ["project"] = new JsonObject { ["id"] = ctx.Project.Id, ["key"] = ctx.Project.Key, ["name"] = ctx.Project.Name, ["archived"] = ctx.Project.ArchivedAt != null, ["version"] = ctx.Project.Version },
                ["statuses"] = ArrayOf(statuses.Select(s =>
                {
                    var view = StatusView(s);
                    view["total"] = byStatus.TryGetValue(s.Id, out var c) ? c.Total : 0;
                    view["items"] = ArrayOf((byStatus.TryGetValue(s.Id, out var col) ? col.Items : []).Select(i => (JsonNode?)views[i.Task.Id].DeepClone()));
                    return (JsonNode?)view;
                })),
            };
        }
        return await CachedAsync($"board:{ctx.Project.Id}", ctx.Project.Id, Run);
    }

    public async Task<JsonObject> BoardPageAsync(TasksCaller caller, string reference, string statusId, IReadOnlyDictionary<string, string?>? query = null)
    {
        query ??= new Dictionary<string, string?>();
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "viewer");
        var paging = TasksPageRequest.Of(query, TasksLimits.BoardPageSize);
        if (!(await _store.ListStatusesAsync(ctx.Project.Id)).Any(s => s.Id == statusId)) throw TasksException.NotFound();
        async Task<JsonObject> Run()
        {
            var page = await _store.BoardPageAsync(ctx.Project.Id, statusId, paging);
            return new JsonObject { ["total"] = page.Total, ["items"] = await TaskViewsAsync(page.Items) };
        }
        return await CachedAsync($"boardpage:{ctx.Project.Id}:{statusId}:{paging.Page}:{paging.Size}", ctx.Project.Id, Run);
    }

    private async Task<JsonObject> CachedAsync(string key, string projectId, Func<Task<JsonObject>> run) =>
        Cache != null ? await Cache.GetOrCreateAsync(key, run, new QdCacheOptions { Ttl = ListCacheSeconds, Tags = [$"project:{projectId}"] }) : await run();

    // ------------------------------------------------------------------ comments, activity, watching

    private static JsonObject CommentView(CommentRecord c, Dictionary<string, string> names) => new()
    {
        ["id"] = c.Id, ["taskId"] = c.TaskId, ["author"] = Person(names, c.AuthorId), ["body"] = c.DeletedAt != null ? null : c.Body, ["editedAt"] = c.EditedAt, ["deletedAt"] = c.DeletedAt,
        ["createdAt"] = c.CreatedAt, ["updatedAt"] = c.UpdatedAt,
    };

    public async Task<JsonObject> ListCommentsAsync(TasksCaller caller, string reference, IReadOnlyDictionary<string, string?>? query = null)
    {
        var access = await AccessAsync(caller);
        var ctx = await TaskAsync(access, reference, "viewer");
        var page = await _store.ListCommentsAsync(ctx.Task.Id, TasksPageRequest.Of(query ?? new Dictionary<string, string?>()));
        var names = await NamesAsync(page.Items.Select(c => c.AuthorId));
        return new JsonObject { ["total"] = page.Total, ["items"] = ArrayOf(page.Items.Select(c => (JsonNode?)CommentView(c, names))) };
    }

    public async Task<JsonObject> AddCommentAsync(TasksCaller caller, string reference, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var ctx = await TaskAsync(access, reference, "member");
        var body = BodyOf(input);
        var text = Text(body["body"], "body", TasksLimits.Comment, 1, false);
        if (text.Trim().Length == 0) throw TasksException.InvalidField("body", "body is required");
        var now = Stamp();
        var id = Guid.NewGuid().ToString();
        var mentions = (await MentionsInAsync(text, "body", ctx.AsProject())).Select(u => Mention(ctx.Task.Id, id, u, access, now)).ToList();
        var comment = new CommentRecord(id, ctx.Task.Id, access.ActorId, text, null, null, now, now, access.Flow?.Key);
        // A retried step of a flow finds the comment it wrote (same key): the task is not told twice
        var earlier = await _store.InsertCommentAsync(comment, ActivityOf(ctx.Task.Id, access, now, "commented", null), mentions, []);
        if (earlier != null) return CommentView(earlier, await NamesAsync([earlier.AuthorId]));
        await EmitAsync("task:commented", access, ctx.AsProject(), new EventData(new TaskRef2(ctx.Task.Id, ctx.Task.Number, ctx.Task.Version), Comment: new CommentRef(id, "added")));
        Tell(access, ctx.AsProject(), ctx.Task, async () => new SituationLists(Mentioned: [.. mentions.Select(m => m.UserId)],
            CommentAudience: Unique((await _store.ListWatchersAsync(ctx.Task.Id)).Concat(ctx.Task.Assignees))), new NotifyExtra(Excerpt: text), comment.Id);
        return CommentView(comment, await NamesAsync([comment.AuthorId]));
    }

    private async Task<CommentRecord> CommentOfAsync(TaskContext ctx, string id)
    {
        var comment = await _store.GetCommentAsync(id);
        if (comment == null || comment.TaskId != ctx.Task.Id || comment.DeletedAt != null) throw TasksException.NotFound();
        return comment;
    }

    public async Task<JsonObject> EditCommentAsync(TasksCaller caller, string reference, string commentId, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var ctx = await TaskAsync(access, reference, "member");
        var comment = await CommentOfAsync(ctx, commentId);
        // Everyone edits their own comments; nobody edits another's
        if (comment.AuthorId != access.ActorId) throw TasksException.Forbidden("to edit only your own comments");
        var body = BodyOf(input);
        var text = Text(body["body"], "body", TasksLimits.Comment, 1, false);
        if (text.Trim().Length == 0) throw TasksException.InvalidField("body", "body is required");
        var now = Stamp();
        var mentions = (await MentionsInAsync(text, "body", ctx.AsProject(), comment.Body)).Select(u => Mention(ctx.Task.Id, comment.Id, u, access, now)).ToList();
        var updated = await _store.UpdateCommentAsync(comment.Id, new CommentPatch { Body = text, SetEditedAt = true, EditedAt = now }, ActivityOf(ctx.Task.Id, access, now, "comment_edited", null), mentions, now) ?? throw TasksException.NotFound();
        await EmitAsync("task:commented", access, ctx.AsProject(), new EventData(new TaskRef2(ctx.Task.Id, ctx.Task.Number, ctx.Task.Version), Comment: new CommentRef(comment.Id, "edited")));
        Tell(access, ctx.AsProject(), ctx.Task, () => Task.FromResult(new SituationLists(Mentioned: [.. mentions.Select(m => m.UserId)])), new NotifyExtra(Excerpt: text), comment.Id);
        return CommentView(updated, await NamesAsync([updated.AuthorId]));
    }

    public async Task DeleteCommentAsync(TasksCaller caller, string reference, string commentId)
    {
        var access = await AccessAsync(caller);
        var ctx = await TaskAsync(access, reference, "member");
        var comment = await CommentOfAsync(ctx, commentId);
        // The author, or an admin of the project, deletes a comment
        if (comment.AuthorId != access.ActorId && !TasksKinds.RoleAtLeast(ctx.Role, "admin")) throw TasksException.Forbidden("the project role admin to delete the comments of others");
        var now = Stamp();
        await _store.UpdateCommentAsync(comment.Id, new CommentPatch { SetDeletedAt = true, DeletedAt = now }, ActivityOf(ctx.Task.Id, access, now, "comment_deleted", null), [], now);
        await EmitAsync("task:commented", access, ctx.AsProject(), new EventData(new TaskRef2(ctx.Task.Id, ctx.Task.Number, ctx.Task.Version), Comment: new CommentRef(comment.Id, "deleted")));
    }

    /// <summary>One comment of a task (what a flow's trigger hands to its run).</summary>
    public async Task<JsonObject> GetCommentAsync(TasksCaller caller, string reference, string commentId)
    {
        var access = await AccessAsync(caller);
        var ctx = await TaskAsync(access, reference, "viewer");
        var comment = await CommentOfAsync(ctx, commentId);
        return CommentView(comment, await NamesAsync([comment.AuthorId]));
    }

    public async Task<JsonObject> ListActivityAsync(TasksCaller caller, string reference, IReadOnlyDictionary<string, string?>? query = null)
    {
        var access = await AccessAsync(caller);
        var ctx = await TaskAsync(access, reference, "viewer");
        var page = await _store.ListActivityAsync(ctx.Task.Id, TasksPageRequest.Of(query ?? new Dictionary<string, string?>()));
        var names = await NamesAsync(page.Items.Select(a => a.ActorId));
        return new JsonObject
        {
            ["total"] = page.Total,
            ["items"] = ArrayOf(page.Items.Select(a => (JsonNode?)new JsonObject
            {
                ["id"] = a.Id, ["kind"] = a.Kind, ["field"] = a.Field, ["from"] = a.From?.DeepClone(), ["to"] = a.To?.DeepClone(), ["at"] = a.At, ["actor"] = Person(names, a.ActorId),
            })),
        };
    }

    public async Task<JsonObject> WatchAsync(TasksCaller caller, string reference, bool watching)
    {
        var access = await AccessAsync(caller);
        var ctx = await TaskAsync(access, reference, "viewer");
        if (access.UserId == null) throw TasksException.InvalidRequest("only a signed-in account can watch a task");
        if (watching) await _store.AddWatchersAsync(ctx.Task.Id, [access.UserId], Stamp());
        else await _store.RemoveWatcherAsync(ctx.Task.Id, access.UserId);
        return new JsonObject { ["watching"] = watching };
    }

    // ------------------------------------------------------------------ people

    public async Task<JsonObject> PeopleListAsync(TasksCaller caller, IReadOnlyDictionary<string, string?>? query = null)
    {
        query ??= new Dictionary<string, string?>();
        var access = await AccessAsync(caller);
        if (Param(query, "project") is not { } projectRef) throw TasksException.InvalidField("project", "project is required");
        var ctx = await ProjectAsync(access, projectRef, "viewer");
        var paging = TasksPageRequest.Of(query);
        var directory = Directory();
        var needle = (query.GetValueOrDefault("q") ?? "").Trim().ToLowerInvariant();
        var all = directory == null ? [] : (await DirectoryUsersAsync(directory))
            .Where(u => !u.Disabled && TasksRules.CanSeeProject(ctx.Project.Private, ctx.Members, SubjectOf(u)) && (needle.Length == 0 || u.Name.ToLowerInvariant().Contains(needle, StringComparison.Ordinal)))
            .OrderBy(u => u.Name.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(u => u.Id, StringComparer.Ordinal).ToList();
        return new JsonObject
        {
            ["total"] = all.Count,
            ["items"] = ArrayOf(all.Skip(paging.Skip).Take(paging.Size).Select(u => (JsonNode?)new JsonObject { ["id"] = u.Id, ["name"] = u.Name })),
        };
    }

    // ------------------------------------------------------------------ housekeeping

    /// <summary>Removes for good the tasks deleted more than <c>deletedTaskDays</c> ago. Returns how many.</summary>
    public Task<int> CleanupAsync() => _store.PurgeDeletedAsync(Now.AddDays(-Settings.DeletedTaskDays).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
}

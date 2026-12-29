using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Tasks;
using Qodalis.Server.Abstractions.Notifications;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>The settings of the plugin read live (a change in the Console applies without a restart).</summary>
public sealed record TasksSettings
{
    /// <summary><c>everyone</c> (every account with <c>tasks:use</c>) or <c>admins</c>.</summary>
    public string AllowProjectCreation { get; init; } = "everyone";

    public int DeletedTaskDays { get; init; } = 30;

    public IReadOnlyList<DefaultStatus> DefaultStatuses { get; init; } = TasksRules.DefaultStatuses;

    /// <summary>The most tasks a flow creates in one run (default 100; 0: no limit).</summary>
    public int FlowTasksPerRun { get; init; } = FlowRules.DefaultFlowTasksPerRun;

    /// <summary>The most tasks a flow creates in an hour (default 1000; 0: no limit).</summary>
    public int FlowTasksPerHour { get; init; } = FlowRules.DefaultFlowTasksPerHour;

    /// <summary>Per kind of notification: sent or not (default: all sent).</summary>
    public IReadOnlyDictionary<string, bool> Notify { get; init; } = NotifyKinds.Defaults();

    public static TasksSettings Default { get; } = new();
}

/// <summary>What the service needs of its host.</summary>
public sealed class TasksServiceOptions
{
    public required ITasksStore Store { get; init; }
    public Func<ITasksDirectory?>? Directory { get; init; }
    public Func<TasksSettings>? Settings { get; init; }
    public Func<DateTimeOffset>? Clock { get; init; }

    /// <summary>The timers of the service (how long the prune of stale flow memberships waits for the flows plugin); tests give a fake one.</summary>
    public TimeProvider? Time { get; init; }

    public ILogger? Logger { get; init; }
    public Func<AuditEntry, Task>? Audit { get; init; }

    /// <summary>How long a My work provider may take before it is left out (default 2000 ms).</summary>
    public int MyWorkTimeoutMs { get; init; } = 2000;

    /// <summary>The server's notifications (the Console's bell), read live; without them nobody is notified.</summary>
    public Func<IQdNotifications?>? Notifications { get; init; }

    /// <summary>The tasks time zone (IANA): the calendar day for overdue, the due filters, My work and the daily reminders (default: the server's).</summary>
    public string? TimeZone { get; init; }

    /// <summary>The flows plugin's names of flows, read live; without it a member of kind flow cannot be added and a flow's name reads as deleted.</summary>
    public Func<IFlowsNames?>? Flows { get; init; }
}

/// <summary>
/// Projects and tasks (the spec's sections 4 to 7): every decision (who sees what, limits, versions, the place of a card) is made here; the store writes and the
/// controller maps routes. A project or task the caller may not see is <c>not found</c>, the same answer as one that does not exist, reached by the same
/// sequence of store calls.
/// </summary>
public sealed partial class TasksService
{
    private static readonly System.Text.RegularExpressions.Regex ColorPattern = new(@"\A#[0-9a-fA-F]{6}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private const int ListCacheSeconds = 10;
    private const int DirectoryCacheSeconds = 30;

    /// <summary>The tag of the cached user directory; the plugin entry drops it on the users plugin's user and group events.</summary>
    public const string DirectoryTag = "directory";

    private const int ReminderRunsDays = 30;
    private const int Clip = 1000;

    private readonly ITasksStore _store;
    private readonly TasksServiceOptions _options;
    private IQdEventBus? _bus;
    private readonly TasksNotifier _notifier;

    /// <summary>The server's cache, the namespace <c>tasks</c> (a private one: the Cache page lists the keys, never the answers; set when mounted).</summary>
    public IQdCache? Cache { get; set; }

    /// <summary>My work: the providers other plugins register.</summary>
    public MyWorkRegistry MyWork { get; }

    public TasksService(TasksServiceOptions options)
    {
        _options = options;
        _store = options.Store;
        _notifier = new TasksNotifier(() => options.Notifications?.Invoke(), async () =>
        {
            var directory = Directory();
            return directory == null ? [] : await DirectoryUsersAsync(directory);
        }, () => Settings.Notify, options.Logger);
        MyWork = new MyWorkRegistry(options.MyWorkTimeoutMs, m => options.Logger?.LogWarning("{Message}", m), () => WatchProviders());
    }

    private IDisposable? _flowDeleted;

    public void SetEventBus(IQdEventBus? bus)
    {
        _bus = bus;
        _flowDeleted?.Dispose();
        _flowDeleted = null;
        // A flow that is deleted leaves the projects it was a member of (every copy does it, which is harmless: the removal is the same)
        if (bus != null)
            _flowDeleted = bus.Subscribe("flow:deleted", async (e, _) =>
            {
                try
                {
                    await OnFlowDeletedAsync(e.Data.TryGetValue("flowId", out var id) ? id?.ToString() ?? "" : "");
                }
                catch (Exception err)
                {
                    _options.Logger?.LogWarning("tasks: removing a deleted flow from the projects: {Message}", err.Message);
                }
            }, new QdEventSubscribeOptions { Title = "Removes a deleted flow from the members of the projects", System = true });
    }

    /// <summary>Stops listening (the server's shutdown).</summary>
    public void Dispose()
    {
        _flowDeleted?.Dispose();
        _flowDeleted = null;
        DropProviderWatches();
    }

    /// <summary>A flow was deleted: it is no longer a member of any project; the projects it was in are told (their members changed).</summary>
    public async Task OnFlowDeletedAsync(string flowId)
    {
        if (flowId.Length == 0) return;
        await RemoveFlowsFromProjectsAsync([flowId]);
    }

    /// <summary>
    /// The one path of taking flows out of the projects, for a flow that is deleted now and for the prune of flows that were deleted while nobody listened: the membership rows, the
    /// parked <c>tasks.wait</c> waits of the flows, the cached answers, the event of each project that changed. Answers the memberships removed by project id; idempotent, so a copy that
    /// arrives second finds nothing to remove.
    /// </summary>
    private async Task<Dictionary<string, int>> RemoveFlowsFromProjectsAsync(IReadOnlyList<string> flowIds)
    {
        _restricted.Clear();
        var removed = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var flowId in flowIds)
            foreach (var projectId in await _store.RemoveMembersOfAsync("flow", flowId)) removed[projectId] = removed.GetValueOrDefault(projectId) + 1;
        // The waits of a flow that is gone end too (its runs are cancelled by the flows plugin on a live deletion; after a missed one they are still parked)
        if (_options.Flows?.Invoke() is { } port)
            foreach (var flowId in flowIds)
            {
                try
                {
                    await port.FailEventWaitsAsync(flowId, "tasks.wait", new FlowStepErrorInfo("forbidden", "the flow no longer exists"));
                }
                catch (Exception err)
                {
                    _options.Logger?.LogWarning("tasks: ending the waits of flow {Flow}: {Message}", flowId, err.Message);
                }
            }
        if (removed.Count == 0) return removed;
        var access = await AccessAsync(TasksCaller.System);
        foreach (var project in await _store.GetProjectsAsync([.. removed.Keys]))
        {
            var members = await _store.GetMembersAsync(project.Id);
            await EmitAsync("task:project-changed", access, new ProjectContext(project, members, "admin", false), new EventData(Fields: ["members"]));
        }
        return removed;
    }

    private DateTimeOffset Now => _options.Clock?.Invoke() ?? DateTimeOffset.UtcNow;

    private string Stamp() => Now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private TasksSettings Settings => _options.Settings?.Invoke() ?? TasksSettings.Default;

    private ITasksDirectory? Directory() => _options.Directory?.Invoke();

    /// <summary>The tasks time zone: the plugin option, else the server's.</summary>
    public string TimeZone => string.IsNullOrWhiteSpace(_options.TimeZone) ? TasksWhen.ServerTimeZone : _options.TimeZone;

    // ------------------------------------------------------------------ access

    private sealed record Access(TasksCaller Caller, string? UserId, string ActorId, string ActorName, AccessSubject Subject, AccessScope Scope, string Identity, TasksCallerFlow? Flow = null);

    private sealed record ProjectContext(ProjectRecord Project, IReadOnlyList<MemberRecord> Members, string Role, bool Member);

    private sealed record TaskContext(ProjectRecord Project, IReadOnlyList<MemberRecord> Members, string Role, bool Member, TaskRecord Task)
    {
        public ProjectContext AsProject() => new(Project, Members, Role, Member);
    }

    /// <summary>Who is calling and what they hold; without <c>tasks:use</c> (or <c>tasks:admin</c>) nothing here is open to them (403, the same for every route).</summary>
    private async Task<Access> AccessAsync(TasksCaller caller)
    {
        var admin = caller.Can(TasksNames.Admin);
        var use = admin || caller.Can(TasksNames.Use);
        if (!use) throw TasksException.Forbidden(TasksNames.Use);
        if (caller.Flow is { } flow)
        {
            // A flow has no account and no groups: it acts with what it was granted, in the projects that list it as a member
            var flowSubject = new AccessSubject(null, [], use, admin, flow.Id);
            var flowScope = admin ? AccessScope.Everyone : AccessScope.OfFlow(flow.Id);
            return new Access(caller, null, TasksKinds.FlowActorId(flow.Id), $"Flow: {flow.Name}", flowSubject, flowScope, $"f:{flow.Id}", flow);
        }
        var userId = caller.UserId;
        IReadOnlyList<string> groups = [];
        var directory = Directory();
        if (directory != null && userId != null)
        {
            try
            {
                groups = await directory.GroupsOfAsync(userId);
            }
            catch (Exception err)
            {
                _options.Logger?.LogWarning("tasks: groups of {User}: {Message}", userId, err.Message);
            }
        }
        var subject = new AccessSubject(userId, groups, use, admin);
        var scope = admin || userId == null ? AccessScope.Everyone : AccessScope.Of(userId, groups);
        // The asking account is in the identity of every cached answer, an administrator's too (an answer may depend on who asks)
        var identity = $"{(admin ? "a" : "u")}:{userId ?? "system"}|{string.Join(',', groups.Select(g => g.ToLowerInvariant()).Order(StringComparer.Ordinal))}";
        return new Access(caller, userId, userId ?? "system", caller.UserName ?? userId ?? "system", subject, scope, identity);
    }

    private static AccessSubject SubjectOf(DirectoryUser user) => new(user.Id, user.Groups, user.Holds(TasksNames.Use), user.Holds(TasksNames.Admin));

    /// <summary>The project, its members and the caller's role; a project they cannot see, a malformed key and a missing one are all <c>not found</c> after the same two reads.</summary>
    private async Task<ProjectContext> ProjectAsync(Access access, string? reference, string need)
    {
        var parsed = TasksRules.ParseProjectRef(reference);
        var project = parsed is { } p ? (p.Key != null ? await _store.GetProjectByKeyAsync(p.Key) : await _store.GetProjectByIdAsync(p.Id!)) : await _store.GetProjectByIdAsync(TasksRules.NilId);
        var members = await _store.GetMembersAsync(project?.Id ?? TasksRules.NilId);
        return Checked(access, project, members, need);
    }

    private static ProjectContext Checked(Access access, ProjectRecord? project, IReadOnlyList<MemberRecord> members, string need)
    {
        var role = project != null ? TasksRules.RoleIn(project.Private, members, access.Subject) : null;
        if (project == null || role == null) throw TasksException.NotFound();
        if (!TasksKinds.RoleAtLeast(role, need)) throw TasksException.Forbidden($"the project role {need}");
        if (need != "viewer" && project.ArchivedAt != null) throw TasksException.Archived();
        return new ProjectContext(project, members, role, TasksRules.IsMemberOf(members, access.Subject));
    }

    /// <summary>A task by <c>KEY-n</c> or id, with its project: the reads are the same whether the task is missing or hidden.</summary>
    private async Task<TaskContext> TaskAsync(Access access, string? reference, string need)
    {
        var parsed = TasksRules.ParseTaskRef(reference);
        if (parsed is { IsRef: true } r)
        {
            var project = await _store.GetProjectByKeyAsync(r.Key!);
            var members = await _store.GetMembersAsync(project?.Id ?? TasksRules.NilId);
            var ctx = Checked(access, project, members, "viewer");
            var found = await _store.GetTaskByNumberAsync(ctx.Project.Id, r.Number) ?? throw TasksException.NotFound();
            return WithNeed(new TaskContext(ctx.Project, ctx.Members, ctx.Role, ctx.Member, found), need);
        }
        var task = await _store.GetTaskByIdAsync(parsed?.Id ?? TasksRules.NilId);
        var owner = await _store.GetProjectByIdAsync(task?.ProjectId ?? TasksRules.NilId);
        var ownerMembers = await _store.GetMembersAsync(owner?.Id ?? TasksRules.NilId);
        var checkedProject = Checked(access, owner, ownerMembers, "viewer");
        if (task == null) throw TasksException.NotFound();
        return WithNeed(new TaskContext(checkedProject.Project, checkedProject.Members, checkedProject.Role, checkedProject.Member, task), need);
    }

    private static TaskContext WithNeed(TaskContext ctx, string need)
    {
        if (!TasksKinds.RoleAtLeast(ctx.Role, need)) throw TasksException.Forbidden($"the project role {need}");
        if (need != "viewer" && ctx.Project.ArchivedAt != null) throw TasksException.Archived();
        return ctx;
    }

    /// <summary>A write the store refused because its status is gone: 409 <c>conflict</c>.</summary>
    private static async Task<T> GuardStatus<T>(Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        catch (StatusGoneException)
        {
            throw TasksException.StatusGone();
        }
    }

    // ------------------------------------------------------------------ small parsers

    private static string? AsString(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool? AsBool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static JsonObject BodyOf(JsonNode? value) => value as JsonObject ?? [];

    private static bool Present(JsonObject body, string key) => body.ContainsKey(key);

    private static string Text(JsonNode? value, string field, int max, int min = 0, bool trim = true)
    {
        var raw = AsString(value) ?? throw TasksException.InvalidField(field, $"{field} must be text");
        var v = trim ? raw.Trim() : raw;
        var length = TasksLimits.TextLength(v);
        if (length < min) throw TasksException.InvalidField(field, $"{field} is required");
        if (length > max) throw TasksException.InvalidField(field, $"{field} is at most {max} characters");
        return v;
    }

    /// <summary>
    /// A due date (spec sections 17 and 18), the one place that reads it: <c>YYYY-MM-DD</c>, an ISO date-time (only its date part counts) or a word (<c>today</c>,
    /// <c>tomorrow</c>, <c>yesterday</c>, a weekday, <c>+3d</c>, <c>-2d</c>, <c>+2w</c>) counted from today in the tasks time zone at the service's clock; JSON null clears it.
    /// Answers the stored day <c>YYYY-MM-DDT00:00:00.000Z</c>. <c>none</c>, <c>clear</c> and <c>-</c> are not dates here (they are a command-line convenience).
    /// </summary>
    public string? ResolveDueAt(JsonNode? value, string field = "dueAt")
    {
        if (value == null) return null;
        var message = $"{field} must be a date (2026-12-30), a word (today, tomorrow, fri, +3d) or null";
        var text = AsString(value) ?? throw TasksException.InvalidField(field, message);
        var parsed = TasksWhen.ParseDueText(text, Now, TimeZone);
        if (!parsed.Ok) throw TasksException.InvalidField(field, parsed.Message ?? message);
        return TasksRules.ParseDueDay(parsed.Value) ?? throw TasksException.InvalidField(field, message);
    }

    /// <summary>
    /// A start (spec section 18): the words and days of <see cref="ResolveDueAt"/>, resolved the same way, answered as the stored day <c>YYYY-MM-DDT00:00:00.000Z</c>. A start keeps its
    /// time of day, unlike a due date (it is an instant): an ISO date-time is kept as the instant it names. JSON null clears it.
    /// </summary>
    public string? ResolveStartAt(JsonNode? value, string field = "startAt")
    {
        if (value != null && AsString(value) is { } text && TasksRules.ParseDateText(text.Trim()) is { } instant) return instant;
        return ResolveDueAt(value, field);
    }

    private static string OneOf(JsonNode? value, string field, IReadOnlyCollection<string> list)
    {
        var text = AsString(value);
        if (text == null || !list.Contains(text)) throw TasksException.InvalidField(field, $"{field} must be one of {string.Join(", ", list)}");
        return text;
    }

    private static string? Color(JsonNode? value, string field)
    {
        if (value == null) return null;
        var text = AsString(value);
        if (text == null || !ColorPattern.IsMatch(text)) throw TasksException.InvalidField(field, $"{field} must be a color like #1a2b3c");
        return text.ToLowerInvariant();
    }

    private static int VersionOf(JsonNode? value)
    {
        if (value == null || AsString(value) == "") throw TasksException.InvalidField("expectedVersion", "expectedVersion is required");
        double n = double.NaN;
        if (value is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) n = d;
            else if (v.TryGetValue<string>(out var s) && s.Length > 0 && s.All(c => c is >= '0' and <= '9') && double.TryParse(s, out var parsed)) n = parsed;
        }
        if (double.IsNaN(n) || n != Math.Floor(n) || n < 1) throw TasksException.InvalidField("expectedVersion", "expectedVersion must be the version you read (a whole number)");
        return (int)n;
    }

    private static List<string> Unique(IEnumerable<string> list) => [.. list.Distinct(StringComparer.Ordinal)];

    private static bool SameList(IReadOnlyCollection<string> a, IReadOnlyCollection<string> b) => a.Count == b.Count && a.Order(StringComparer.Ordinal).SequenceEqual(b.Order(StringComparer.Ordinal));

    private static string ClipText(string text) => text.Length > Clip ? text[..Clip] + "…" : text;

    private static List<string>? StringList(JsonNode? node) =>
        node is JsonArray array && array.All(x => AsString(x) != null) ? [.. array.Select(x => AsString(x)!)] : null;

    // ------------------------------------------------------------------ people

    /// <summary>
    /// Every account with its groups and permissions, read through the server cache (30 seconds, this copy's memory, dropped on the users plugin's user and group
    /// events): one read serves a whole bulk or list instead of one per task.
    /// </summary>
    private async Task<IReadOnlyList<DirectoryUser>> DirectoryUsersAsync(ITasksDirectory directory)
    {
        var cache = Cache?.Local;
        if (cache == null) return await directory.UsersAsync();
        return await cache.GetOrCreateAsync<List<DirectoryUser>>("directory:users", async () => [.. await directory.UsersAsync()], new QdCacheOptions { Ttl = DirectoryCacheSeconds, Tags = [DirectoryTag] });
    }

    private async Task<Dictionary<string, DirectoryUser>> UsersByIdAsync()
    {
        var directory = Directory();
        if (directory == null) return [];
        try
        {
            return (await DirectoryUsersAsync(directory)).GroupBy(u => u.Id).ToDictionary(g => g.Key, g => g.First());
        }
        catch (Exception err)
        {
            _options.Logger?.LogWarning("tasks: reading the users: {Message}", err.Message);
            return [];
        }
    }

    private async Task<Dictionary<string, string>> NamesAsync(IEnumerable<string> ids)
    {
        var users = await UsersByIdAsync();
        var unique = Unique(ids);
        var flows = await FlowNamesAsync(unique.Where(TasksKinds.IsFlowActorId).Select(id => id[TasksKinds.FlowActorPrefix.Length..]).ToList());
        return unique.ToDictionary(id => id, id => TasksKinds.IsFlowActorId(id)
            ? $"Flow: {(flows.TryGetValue(id[TasksKinds.FlowActorPrefix.Length..], out var flowName) ? flowName : "(deleted)")}"
            : users.TryGetValue(id, out var u) ? u.Name : id);
    }

    /// <summary>The names of flows by id from the flows plugin (none known without it, or when it fails: a flow then reads as deleted).</summary>
    private async Task<IReadOnlyDictionary<string, string>> FlowNamesAsync(IReadOnlyCollection<string> ids)
    {
        var port = _options.Flows?.Invoke();
        if (port == null || ids.Count == 0) return new Dictionary<string, string>();
        try
        {
            return await port.NamesAsync(ids);
        }
        catch (Exception err)
        {
            _options.Logger?.LogWarning("tasks: the names of flows: {Message}", err.Message);
            return new Dictionary<string, string>();
        }
    }

    /// <summary>People named as assignees: ids or names of accounts that can see the project; anyone else is <c>invalid_field</c>, whether they exist or not.</summary>
    private async Task<List<string>> PeopleAsync(JsonNode? input, string field, ProjectContext ctx, int max)
    {
        var raw = StringList(input) ?? throw TasksException.InvalidField(field, $"{field} must be a list of people");
        var list = Unique(raw.Select(x => x.Trim()).Where(x => x.Length > 0));
        if (list.Count > max) throw TasksException.InvalidField(field, $"{field} has at most {max} people");
        var directory = Directory();
        if (directory == null) return list;
        var users = await DirectoryUsersAsync(directory);
        return [.. list.Select(name =>
        {
            var user = users.FirstOrDefault(u => u.Id == name) ?? users.FirstOrDefault(u => string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase));
            if (user == null || user.Disabled || !TasksRules.CanSeeProject(ctx.Project.Private, ctx.Members, SubjectOf(user)))
                throw TasksException.InvalidField(field, $"{name} cannot be named here: they cannot see this project");
            return user.Id;
        })];
    }

    /// <summary>
    /// The ids of the accounts a text mentions that its previous text (<paramref name="before"/>, empty for a new one) did not. A name that is nobody is plain
    /// text; one that cannot see the project is <c>invalid_field</c>. A mention already in <paramref name="before"/> is not looked at again: it stays valid when
    /// that person later loses access.
    /// </summary>
    private async Task<List<string>> MentionsInAsync(string text, string field, ProjectContext ctx, string before = "")
    {
        var names = TasksRules.AddedMentionNames(before, text);
        if (names.Count == 0) return [];
        var directory = Directory();
        if (directory == null) return [];
        var users = (await DirectoryUsersAsync(directory)).Where(u => !u.Disabled).ToList();
        var output = new List<string>();
        foreach (var name in names)
        {
            var user = users.FirstOrDefault(u => string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase));
            if (user == null) continue;
            if (!TasksRules.CanSeeProject(ctx.Project.Private, ctx.Members, SubjectOf(user))) throw TasksException.InvalidField(field, $"@{name} cannot see this project");
            output.Add(user.Id);
        }
        return Unique(output);
    }

    private static MentionRecord Mention(string taskId, string? commentId, string userId, Access access, string at) =>
        new(Guid.NewGuid().ToString(), taskId, commentId, userId, access.ActorId, at, null);

    // ------------------------------------------------------------------ views

    private static JsonObject ProjectView(ProjectRecord p, string role, bool member, Action<JsonObject>? extra = null)
    {
        var view = new JsonObject
        {
            ["id"] = p.Id, ["key"] = p.Key, ["name"] = p.Name, ["description"] = p.Description, ["private"] = p.Private, ["archived"] = p.ArchivedAt != null, ["archivedAt"] = p.ArchivedAt,
            ["version"] = p.Version, ["role"] = role, ["member"] = member, ["createdAt"] = p.CreatedAt, ["updatedAt"] = p.UpdatedAt,
        };
        extra?.Invoke(view);
        return view;
    }

    private static JsonObject StatusView(StatusRecord s) => new() { ["id"] = s.Id, ["name"] = s.Name, ["category"] = s.Category, ["position"] = s.Position, ["color"] = s.Color };

    private static JsonObject LabelView(LabelRecord l) => new() { ["id"] = l.Id, ["name"] = l.Name, ["color"] = l.Color };

    private static JsonArray ArrayOf(IEnumerable<JsonNode?> items) => new([.. items]);

    private static JsonObject Person(Dictionary<string, string> names, string id) => new() { ["id"] = id, ["name"] = names.TryGetValue(id, out var n) ? n : id };

    /// <summary>Task views for rows of any projects: the projects, statuses, labels and people are read once for all of them.</summary>
    private async Task<JsonArray> TaskViewsAsync(IReadOnlyList<TaskRow> rows, bool description = false)
    {
        if (rows.Count == 0) return [];
        var projects = (await _store.GetProjectsAsync(Unique(rows.Select(r => r.Task.ProjectId)))).ToDictionary(p => p.Id);
        var statuses = (await _store.GetStatusesAsync(Unique(rows.Select(r => r.Task.StatusId)))).ToDictionary(s => s.Id);
        var labels = (await _store.GetLabelsAsync(Unique(rows.SelectMany(r => r.Task.Labels)))).ToDictionary(l => l.Id);
        var people = await NamesAsync(rows.SelectMany(r => r.Task.Assignees.Concat(r.Task.ReporterId != null ? [r.Task.ReporterId] : [])));
        var output = new JsonArray();
        foreach (var row in rows)
        {
            var r = row.Task;
            var project = projects[r.ProjectId];
            statuses.TryGetValue(r.StatusId, out var status);
            var view = new JsonObject
            {
                ["id"] = r.Id, ["ref"] = TasksRules.FormatRef(project.Key, r.Number), ["projectId"] = project.Id, ["projectKey"] = project.Key, ["number"] = r.Number, ["title"] = r.Title,
            };
            if (description) view["description"] = r.Description;
            view["status"] = status != null
                ? new JsonObject { ["id"] = status.Id, ["name"] = status.Name, ["category"] = status.Category, ["color"] = status.Color }
                : new JsonObject { ["id"] = r.StatusId, ["name"] = "", ["category"] = "todo", ["color"] = null };
            view["priority"] = r.Priority;
            view["reporter"] = r.ReporterId != null ? Person(people, r.ReporterId) : null;
            view["assignees"] = ArrayOf(r.Assignees.Select(a => (JsonNode?)Person(people, a)));
            view["labels"] = ArrayOf(r.Labels.Select(id => labels.GetValueOrDefault(id)).Where(l => l != null).Select(l => (JsonNode?)LabelView(l!)));
            view["parentId"] = r.ParentId;
            view["parentRef"] = r.ParentId != null && row.ParentNumber is { } pn && pn != 0 ? TasksRules.FormatRef(project.Key, pn) : null;
            view["subtaskCount"] = row.SubtaskCount;
            view["dueAt"] = r.DueAt;
            view["startAt"] = r.StartAt;
            view["rank"] = r.Rank;
            view["completedAt"] = r.CompletedAt;
            view["version"] = r.Version;
            view["source"] = r.Source;
            view["sourceRef"] = r.SourceRef;
            view["createdAt"] = r.CreatedAt;
            view["updatedAt"] = r.UpdatedAt;
            output.Add(view);
        }
        return output;
    }

    /// <summary>The row of a single task: its subtasks counted and its parent's number read.</summary>
    private async Task<TaskRow> RowOfAsync(TaskRecord task)
    {
        var subtasks = await _store.CountSubtasksAsync(task.Id);
        var parent = task.ParentId != null ? (await _store.GetTaskByIdAsync(task.ParentId))?.Number : null;
        return new TaskRow(task, subtasks, parent);
    }

    private async Task<JsonObject> TaskViewAsync(TaskRecord task) => (JsonObject)(await TaskViewsAsync([await RowOfAsync(task)], true))[0]!.DeepClone();

    // ------------------------------------------------------------------ events and the cache

    private async Task InvalidateAsync(string projectId)
    {
        var cache = Cache;
        if (cache == null) return;
        // The event path (set up when the plugin is mounted) does the same for every copy; this one makes the writer's own next read fresh
        try
        {
            await Task.WhenAll(cache.DeleteByTagAsync($"project:{projectId}"), cache.DeleteByTagAsync("lists"));
        }
        catch (Exception err)
        {
            _options.Logger?.LogWarning("tasks: dropping cached answers: {Message}", err.Message);
        }
    }

    /// <summary>The accounts that may see a project: the audience of its events (everyone, on a server without a users plugin).</summary>
    private async Task<QdEventAudience?> AudienceOfAsync(ProjectContext ctx)
    {
        var directory = Directory();
        if (directory == null) return null;
        try
        {
            var users = await DirectoryUsersAsync(directory);
            return QdEventAudience.Users(users.Where(u => !u.Disabled && TasksRules.CanSeeProject(ctx.Project.Private, ctx.Members, SubjectOf(u))).Select(u => u.Id));
        }
        catch (Exception err)
        {
            // Never wider than known: a failing directory sends the event to nobody
            _options.Logger?.LogWarning("tasks: the audience of an event: {Message}", err.Message);
            return QdEventAudience.Users([]);
        }
    }

    /// <summary>What an event carries besides the project: the task, the names of its changed fields, and for a move where it went.</summary>
    private sealed record EventData(TaskRef2? Task = null, IReadOnlyList<string>? Fields = null, (StatusRecord? From, StatusRecord To)? Move = null, CommentRef? Comment = null);

    /// <summary>Which comment an event is about and what happened to it (<c>added</c>, <c>edited</c>, <c>deleted</c>).</summary>
    private sealed record CommentRef(string Id, string Action);

    private sealed record TaskRef2(string Id, int Number, int Version);

    private Task EmitAsync(string type, Access access, ProjectContext ctx, EventData? data = null) => EmitManyAsync(type, access, ctx, [data ?? new EventData()]);

    /// <summary>Publishes one event per item with one audience (the accounts that can see the project) and one drop of the cached answers.</summary>
    private async Task EmitManyAsync(string type, Access access, ProjectContext ctx, IReadOnlyList<EventData> items)
    {
        await InvalidateAsync(ctx.Project.Id);
        if (_bus == null || items.Count == 0) return;
        try
        {
            var audience = await AudienceOfAsync(ctx);
            // A step of a flow publishes one event deeper than its run and keeps the run's correlation id; flows started by it tell the chain by `hops`
            var chain = access.Flow is { } flow ? new QdEventPublishOptions(CorrelationId: flow.CorrelationId, Hops: (flow.Hops ?? 0) + 1) : null;
            foreach (var data in items)
            {
                var fields = new Dictionary<string, object?> { ["projectId"] = ctx.Project.Id, ["projectKey"] = ctx.Project.Key };
                if (data.Task != null)
                {
                    fields["ref"] = TasksRules.FormatRef(ctx.Project.Key, data.Task.Number);
                    fields["taskId"] = data.Task.Id;
                    fields["version"] = data.Task.Version;
                }
                else fields["version"] = ctx.Project.Version;
                var actor = new Dictionary<string, object?> { ["id"] = access.ActorId, ["name"] = access.ActorName };
                if (access.Flow is { } by)
                {
                    actor["flowId"] = by.Id;
                    if (by.RunId != null) actor["runId"] = by.RunId;
                }
                fields["actor"] = actor;
                if (data.Fields != null) fields["fields"] = data.Fields;
                // For task:commented: which comment (an id, never its text) and what happened to it
                if (data.Comment is { } comment)
                {
                    fields["commentId"] = comment.Id;
                    fields["commentAction"] = comment.Action;
                }
                if (data.Move is { } move) foreach (var (k, v) in TasksRules.StatusMoveData(move.From, move.To)) fields[k] = v;
                if (chain != null) await _bus.PublishAsync(type, fields, audience, chain);
                else await _bus.PublishAsync(type, fields, audience);
            }
        }
        catch (Exception err)
        {
            _options.Logger?.LogWarning("tasks: publishing {Type}: {Message}", type, err.Message);
        }
    }

    private void AuditOf(Access access, string action, string target)
    {
        var audit = _options.Audit;
        if (audit == null) return;
        try
        {
            _ = audit(new AuditEntry
            {
                Timestamp = Now.ToUnixTimeMilliseconds(), Event = $"tasks.{action}", Username = access.ActorName, Actor = access.ActorName, UserId = access.UserId, ActorId = access.UserId, Target = target,
            }).ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception)
        {
            // an audit that fails never stops the work
        }
    }

    // ------------------------------------------------------------------ notifications

    private readonly List<Task> _pending = [];

    /// <summary>The people a write concerns; the watchers are read when it is called (after the write, off the request).</summary>
    private delegate Task<SituationLists> Situation();

    private sealed record SituationLists(IReadOnlyList<string>? Assigned = null, IReadOnlyList<string>? Mentioned = null, IReadOnlyList<string>? CommentAudience = null, IReadOnlyList<string>? StatusAudience = null);

    /// <summary>What one task of a bulk request would have told, kept until the whole request is done.</summary>
    private sealed record BulkNote(ProjectContext Ctx, TaskRecord Task, Situation Situation, NotifyExtra Content, string Token);

    private sealed record NotifyExtra(string? Excerpt = null, string? StatusName = null);

    /// <summary>
    /// Tells the people a write concerns (never the actor, never someone who cannot see the project now). Called after the write was committed and does not
    /// wait: reading the watchers and the user directory, and sending, happen off the request, each notification in its own guard, and a failure is logged
    /// and never reaches the caller (spec section 17).
    /// </summary>
    private void Tell(Access access, ProjectContext ctx, TaskRecord task, Situation situation, NotifyExtra content, string token) =>
        Track(async () =>
        {
            var sit = await situation();
            await _notifier.DeliverAsync(ctx.Project.Private, ctx.Members, new NotifySituation
            {
                ActorId = access.UserId, Assigned = sit.Assigned, Mentioned = sit.Mentioned, CommentAudience = sit.CommentAudience, StatusAudience = sit.StatusAudience,
            }, NotifyContentOf(access, ctx, task, content), token);
        }, "notifying");

    private static NotifyContent NotifyContentOf(Access access, ProjectContext ctx, TaskRecord task, NotifyExtra extra) =>
        new(TasksRules.FormatRef(ctx.Project.Key, task.Number), task.Id, ctx.Project.Key, task.Title, access.ActorName, extra.Excerpt, extra.StatusName);

    private void Track(Func<Task> work, string what)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending) _pending.Add(done.Task);
        _ = Task.Run(async () =>
        {
            try
            {
                await work();
            }
            catch (Exception err)
            {
                _options.Logger?.LogWarning("tasks: {What}: {Message}", what, err.Message);
            }
            finally
            {
                lock (_pending) _pending.Remove(done.Task);
                done.SetResult();
            }
        });
    }

    /// <summary>Resolves when the notifications of the writes so far were sent (they are sent after the answer): tests and the shutdown wait for it.</summary>
    public async Task WhenNotifiedAsync()
    {
        while (true)
        {
            Task[] snapshot;
            lock (_pending) snapshot = [.. _pending];
            if (snapshot.Length == 0) return;
            await Task.WhenAll(snapshot);
        }
    }

    /// <summary>
    /// The notifications of a bulk request: one per person (spec section 17), not one per task. Each person is told by the first kind of
    /// <see cref="NotifyKinds.All"/> that names them in any of the tasks; one task alone reads as the notification of a single write.
    /// </summary>
    private void TellBulk(Access access, IReadOnlyList<BulkNote> entries, string requestId)
    {
        if (entries.Count == 0) return;
        Track(async () =>
        {
            var users = await _notifier.DirectoryAsync();
            var byUser = new Dictionary<string, Dictionary<string, List<BulkNote>>>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (var entry in entries)
            {
                var sit = await entry.Situation();
                foreach (var target in await _notifier.PlanAsync(entry.Ctx.Project.Private, entry.Ctx.Members, new NotifySituation
                {
                    ActorId = access.UserId, Assigned = sit.Assigned, Mentioned = sit.Mentioned, CommentAudience = sit.CommentAudience, StatusAudience = sit.StatusAudience,
                }, users))
                {
                    if (!byUser.TryGetValue(target.UserId, out var kinds)) byUser[target.UserId] = kinds = [];
                    if (!order.Contains(target.UserId)) order.Add(target.UserId);
                    if (!kinds.TryGetValue(target.Kind, out var list)) kinds[target.Kind] = list = [];
                    list.Add(entry);
                }
            }
            foreach (var userId in order)
            {
                var kinds = byUser[userId];
                var kind = NotifyKinds.All.First(k => kinds.ContainsKey(k));
                var list = kinds[kind];
                if (list.Count == 1)
                {
                    _notifier.Send(TasksNotifications.Input(kind, userId, NotifyContentOf(access, list[0].Ctx, list[0].Task, list[0].Content), list[0].Token));
                }
                else
                {
                    var statuses = list.Select(e => e.Content.StatusName).Distinct().ToList();
                    _notifier.Send(TasksNotifications.BulkInput(kind, userId, [.. list.Select(e => new NotifyTaskRef(TasksRules.FormatRef(e.Ctx.Project.Key, e.Task.Number), e.Task.Id, e.Task.Title))],
                        access.ActorName, requestId, statuses.Count == 1 ? statuses[0] : null));
                }
            }
        }, "notifying a bulk change");
    }

    private static ActivityRecord ActivityOf(string taskId, Access access, string at, string kind, string? field, JsonNode? from = null, JsonNode? to = null) =>
        new(Guid.NewGuid().ToString(), taskId, access.ActorId, at, kind, field, from, to);

    // ================================================================== projects

    public async Task<JsonObject> ListProjectsAsync(TasksCaller caller, IReadOnlyDictionary<string, string?>? query = null)
    {
        query ??= new Dictionary<string, string?>();
        var access = await AccessAsync(caller);
        var paging = TasksPageRequest.Of(query);
        var archived = !query.TryGetValue("archived", out var a) || string.IsNullOrEmpty(a) ? "false" : a;
        if (archived is not ("true" or "false" or "all")) throw TasksException.InvalidField("archived", "archived must be true, false or all");
        var page = await _store.ListProjectsAsync(new ProjectListQuery(access.Scope, archived, query.GetValueOrDefault("q"), paging));
        var members = await _store.GetMembersOfAsync([.. page.Items.Select(p => p.Project.Id)]);
        return new JsonObject
        {
            ["total"] = page.Total,
            ["items"] = ArrayOf(page.Items.Select(p => (JsonNode?)ProjectView(p.Project, TasksRules.RoleIn(p.Project.Private, members.Where(m => m.ProjectId == p.Project.Id), access.Subject) ?? "viewer",
                TasksRules.IsMemberOf(members.Where(m => m.ProjectId == p.Project.Id), access.Subject),
                v => { v["taskCount"] = p.TaskCount; v["openCount"] = p.OpenCount; }))),
        };
    }

    public async Task<JsonObject> CreateProjectAsync(TasksCaller caller, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        if (Settings.AllowProjectCreation == "admins" && !access.Subject.Admin) throw TasksException.Forbidden(TasksNames.Admin);
        var body = BodyOf(input);
        var key = AsString(body["key"]);
        if (key == null || !TasksRules.ProjectKeyPattern.IsMatch(key)) throw TasksException.InvalidField("key", "key is 2 to 10 upper-case letters and digits, starting with a letter");
        var name = Text(body["name"], "name", TasksLimits.ProjectName, 1);
        var description = Present(body, "description") ? Text(body["description"], "description", TasksLimits.ProjectDescription, 0, false) : "";
        if (Present(body, "private") && AsBool(body["private"]) == null) throw TasksException.InvalidField("private", "private must be true or false");
        var now = Stamp();
        var project = new ProjectRecord { Id = Guid.NewGuid().ToString(), Key = key, Name = name, Description = description, Private = AsBool(body["private"]) == true, CreatedAt = now, UpdatedAt = now };
        var statuses = DefaultStatusesFor(project.Id);
        List<MemberRecord> members = access.UserId != null ? [new MemberRecord(project.Id, "user", access.UserId, "admin")] : [];
        if (Present(body, "members"))
        {
            var extra = await MemberListAsync(body["members"], project.Id, "members", access);
            members = [.. extra, .. members.Where(m => !extra.Any(e => e.Kind == m.Kind && e.SubjectId == m.SubjectId))];
            if (!members.Any(m => m.Role == "admin" && m.Kind != "flow") && access.UserId != null) throw TasksException.InvalidField("members", "a project needs at least one admin");
        }
        try
        {
            await _store.CreateProjectAsync(project, statuses, members);
        }
        catch (KeyTakenException)
        {
            throw TasksException.KeyTaken(project.Key);
        }
        var ctx = new ProjectContext(project, members, "admin", TasksRules.IsMemberOf(members, access.Subject));
        AuditOf(access, "project.create", project.Key);
        await EmitAsync("task:project-changed", access, ctx, new EventData(Fields: ["created"]));
        return ProjectView(project, "admin", ctx.Member, v =>
        {
            v["statuses"] = ArrayOf(statuses.Select(s => (JsonNode?)StatusView(s)));
            v["labels"] = new JsonArray();
            v["taskCount"] = 0;
            v["openCount"] = 0;
        });
    }

    private List<StatusRecord> DefaultStatusesFor(string projectId)
    {
        var configured = Settings.DefaultStatuses;
        var usable = configured is { Count: > 0 and <= TasksLimits.StatusesPerProject }
            && configured.All(s => !string.IsNullOrWhiteSpace(s.Name) && TasksLimits.TextLength(s.Name) <= TasksLimits.StatusName && TasksKinds.Categories.Contains(s.Category));
        var baseList = usable && TasksRules.WorkflowProblems([.. configured.Select((s, i) => (i.ToString(), s.Category))]).Count == 0 ? configured : TasksRules.DefaultStatuses;
        return [.. baseList.Select((s, position) => new StatusRecord(Guid.NewGuid().ToString(), projectId, s.Name.Trim(), s.Category, position, s.Color))];
    }

    public async Task<JsonObject> GetProjectAsync(TasksCaller caller, string reference)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "viewer");
        var statuses = await _store.ListStatusesAsync(ctx.Project.Id);
        var labels = await _store.ListLabelsAsync(ctx.Project.Id);
        return ProjectView(ctx.Project, ctx.Role, ctx.Member, v =>
        {
            v["statuses"] = ArrayOf(statuses.Select(s => (JsonNode?)StatusView(s)));
            v["labels"] = ArrayOf(labels.Select(l => (JsonNode?)LabelView(l)));
        });
    }

    public async Task<JsonObject> UpdateProjectAsync(TasksCaller caller, string reference, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "admin");
        var body = BodyOf(input);
        var expected = VersionOf(body["expectedVersion"]);
        if (Present(body, "key") && AsString(body["key"]) != ctx.Project.Key) throw TasksException.InvalidField("key", "the key of a project cannot be changed");
        string? name = null, description = null;
        bool? isPrivate = null;
        var changed = new List<string>();
        if (Present(body, "name"))
        {
            name = Text(body["name"], "name", TasksLimits.ProjectName, 1);
            changed.Add("name");
        }
        if (Present(body, "description"))
        {
            description = Text(body["description"], "description", TasksLimits.ProjectDescription, 0, false);
            changed.Add("description");
        }
        if (Present(body, "private"))
        {
            isPrivate = AsBool(body["private"]) ?? throw TasksException.InvalidField("private", "private must be true or false");
            changed.Add("private");
        }
        var result = await _store.UpdateProjectAsync(ctx.Project.Id, expected, new ProjectPatch { Name = name, Description = description, Private = isPrivate }, Stamp());
        if (!result.Ok)
        {
            if (result.Reason == "not_found") throw TasksException.NotFound();
            throw TasksException.Conflict(new JsonObject { ["project"] = ProjectView(result.Current!, ctx.Role, ctx.Member) });
        }
        var next = ctx with { Project = result.Value! };
        AuditOf(access, "project.update", ctx.Project.Key);
        await EmitAsync("task:project-changed", access, next, new EventData(Fields: changed));
        return ProjectView(result.Value!, ctx.Role, ctx.Member);
    }

    public async Task<JsonObject> ArchiveAsync(TasksCaller caller, string reference, bool archived)
    {
        var access = await AccessAsync(caller);
        // Unarchiving must work on an archived project: the archived check is for what changes inside it
        var ctx = await ProjectAsync(access, reference, "viewer");
        if (!TasksKinds.RoleAtLeast(ctx.Role, "admin")) throw TasksException.Forbidden("the project role admin");
        if ((ctx.Project.ArchivedAt != null) == archived) return ProjectView(ctx.Project, ctx.Role, ctx.Member);
        var result = await _store.UpdateProjectAsync(ctx.Project.Id, null, new ProjectPatch { SetArchivedAt = true, ArchivedAt = archived ? Stamp() : null }, Stamp());
        if (!result.Ok) throw TasksException.NotFound();
        AuditOf(access, archived ? "project.archive" : "project.unarchive", ctx.Project.Key);
        await EmitAsync("task:project-changed", access, ctx with { Project = result.Value! }, new EventData(Fields: ["archived"]));
        return ProjectView(result.Value!, ctx.Role, ctx.Member);
    }

    /// <summary>Deleting a project is for <c>tasks:admin</c>, with its key typed as confirmation.</summary>
    public async Task DeleteProjectAsync(TasksCaller caller, string reference, string? confirm)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "viewer");
        if (!access.Subject.Admin) throw TasksException.Forbidden(TasksNames.Admin);
        if (confirm != ctx.Project.Key) throw TasksException.InvalidField("confirm", $"type the key {ctx.Project.Key} to confirm");
        await EmitAsync("task:project-changed", access, ctx, new EventData(Fields: ["deleted"]));
        await _store.DeleteProjectAsync(ctx.Project.Id);
        AuditOf(access, "project.delete", ctx.Project.Key);
        await InvalidateAsync(ctx.Project.Id);
    }

    // ------------------------------------------------------------------ members

    private async Task<List<MemberRecord>> MemberListAsync(JsonNode? input, string projectId, string field, Access access, IReadOnlyList<MemberRecord>? current = null)
    {
        current ??= [];
        var list = (input is JsonObject o && o["members"] is JsonArray inner ? inner : input as JsonArray) ?? throw TasksException.InvalidField(field, $"{field} must be a list");
        if (list.Count > TasksLimits.MembersPerProject) throw TasksException.InvalidField(field, $"a project has at most {TasksLimits.MembersPerProject} members");
        var directory = Directory();
        var users = directory != null ? await DirectoryUsersAsync(directory) : [];
        var groups = directory != null ? await directory.GroupNamesAsync() : [];
        var flowIds = list.OfType<JsonObject>().Where(o => AsString(o["kind"]) == "flow" && AsString(o["subjectId"]) != null).Select(o => AsString(o["subjectId"])!.Trim()).ToList();
        var flows = flowIds.Count > 0 ? await FlowNamesAsync(flowIds) : new Dictionary<string, string>();
        var output = new List<MemberRecord>();
        for (var i = 0; i < list.Count; i++)
        {
            var at = $"{field}[{i}]";
            if (list[i] is not JsonObject item) throw TasksException.InvalidField(at, $"{at} must be an object {{ kind, subjectId, role }}");
            var kind = OneOf(item["kind"], $"{at}.kind", TasksKinds.MemberKinds);
            var role = OneOf(item["role"], $"{at}.role", TasksKinds.Roles);
            var subject = AsString(item["subjectId"]);
            if (subject == null || subject.Trim().Length == 0) throw TasksException.InvalidField($"{at}.subjectId", $"{at}.subjectId is required");
            var subjectId = subject.Trim();
            if (kind == "user" && directory != null)
            {
                var user = users.FirstOrDefault(u => u.Id == subjectId) ?? users.FirstOrDefault(u => string.Equals(u.Name, subjectId, StringComparison.OrdinalIgnoreCase));
                subjectId = (user ?? throw TasksException.InvalidField($"{at}.subjectId", $"{subjectId} is not an account")).Id;
            }
            else if (kind == "group" && directory != null)
            {
                subjectId = groups.FirstOrDefault(g => string.Equals(g, subjectId, StringComparison.OrdinalIgnoreCase)) ?? throw TasksException.InvalidField($"{at}.subjectId", $"{subjectId} is not a group");
            }
            else if (kind == "flow")
            {
                // Only a flow that exists, and only a person who may read flows adds one (a flow already in the list stays when the list is saved again)
                if (_options.Flows?.Invoke() == null) throw TasksException.InvalidField($"{at}.subjectId", "flows are not available: the flows plugin is not mounted");
                if (!flows.ContainsKey(subjectId)) throw TasksException.InvalidField($"{at}.subjectId", $"{subjectId} is not a flow");
                if (!current.Any(m => m.Kind == "flow" && m.SubjectId == subjectId) && !access.Caller.Can("flows:read")) throw TasksException.InvalidField($"{at}.subjectId", $"{subjectId} is a flow you cannot read: adding one needs flows:read");
            }
            if (output.Any(m => m.Kind == kind && string.Equals(m.SubjectId, subjectId, StringComparison.OrdinalIgnoreCase))) throw TasksException.InvalidField($"{at}.subjectId", $"{subjectId} is listed twice");
            output.Add(new MemberRecord(projectId, kind, subjectId, role));
        }
        return output;
    }

    public async Task<JsonObject> GetMembersAsync(TasksCaller caller, string reference)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "viewer");
        return await MemberViewsAsync(ctx.Members);
    }

    private async Task<JsonObject> MemberViewsAsync(IReadOnlyList<MemberRecord> members)
    {
        var names = await NamesAsync(members.Where(m => m.Kind == "user").Select(m => m.SubjectId));
        var flows = await FlowNamesAsync(members.Where(m => m.Kind == "flow").Select(m => m.SubjectId).ToList());
        string NameOf(MemberRecord m) => m.Kind == "user" ? names.GetValueOrDefault(m.SubjectId, m.SubjectId) : m.Kind == "flow" ? flows.GetValueOrDefault(m.SubjectId, m.SubjectId) : m.SubjectId;
        var items = members.Select(m => (JsonNode?)new JsonObject
        {
            ["kind"] = m.Kind, ["subjectId"] = m.SubjectId, ["name"] = NameOf(m), ["role"] = m.Role,
        }).ToList();
        return new JsonObject { ["items"] = ArrayOf(items), ["total"] = items.Count };
    }

    public async Task<JsonObject> SetMembersAsync(TasksCaller caller, string reference, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "admin");
        var members = await MemberListAsync(input, ctx.Project.Id, "members", access, ctx.Members);
        if (!members.Any(m => m.Role == "admin" && m.Kind != "flow")) throw TasksException.InvalidField("members", "a project needs at least one admin (a person or a group)");
        await _store.ReplaceMembersAsync(ctx.Project.Id, members, Stamp());
        _restricted.Clear();
        AuditOf(access, "project.members", ctx.Project.Key);
        await EmitAsync("task:project-changed", access, ctx with { Members = members }, new EventData(Fields: ["members"]));
        // A flow taken out of the members no longer reads the project: its runs that wait for a task there stop with `forbidden`
        foreach (var gone in ctx.Members.Where(m => m.Kind == "flow" && !members.Any(n => n.Kind == "flow" && n.SubjectId == m.SubjectId)))
            await EndFlowWaitsAsync(gone.SubjectId, ctx.Project.Key);
        return await MemberViewsAsync(members);
    }

    // ------------------------------------------------------------------ workflow

    public async Task<JsonObject> ListStatusesAsync(TasksCaller caller, string reference)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "viewer");
        var items = (await _store.ListStatusesAsync(ctx.Project.Id)).Select(s => (JsonNode?)StatusView(s)).ToList();
        return new JsonObject { ["items"] = ArrayOf(items), ["total"] = items.Count };
    }

    private static string StatusNameOf(JsonNode? value, IReadOnlyList<StatusRecord> existing, string? except = null)
    {
        var name = Text(value, "name", TasksLimits.StatusName, 1);
        if (existing.Any(s => s.Id != except && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))) throw TasksException.NameTaken("name", name);
        return name;
    }

    public async Task<JsonObject> AddStatusAsync(TasksCaller caller, string reference, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "admin");
        var body = BodyOf(input);
        var existing = await _store.ListStatusesAsync(ctx.Project.Id);
        if (existing.Count >= TasksLimits.StatusesPerProject) throw TasksException.InvalidField("statuses", $"a project has at most {TasksLimits.StatusesPerProject} statuses");
        var status = new StatusRecord(Guid.NewGuid().ToString(), ctx.Project.Id, StatusNameOf(body["name"], existing), OneOf(body["category"], "category", TasksKinds.Categories),
            existing.Count > 0 ? existing.Max(s => s.Position) + 1 : 0, Color(body["color"], "color"));
        await _store.InsertStatusAsync(status, Stamp());
        await EmitAsync("task:project-changed", access, ctx, new EventData(Fields: ["statuses"]));
        return StatusView(status);
    }

    private async Task<(StatusRecord Status, IReadOnlyList<StatusRecord> All)> StatusOfAsync(ProjectContext ctx, string id)
    {
        var all = await _store.ListStatusesAsync(ctx.Project.Id);
        var status = all.FirstOrDefault(s => s.Id == id) ?? throw TasksException.NotFound();
        return (status, all);
    }

    public async Task<JsonObject> UpdateStatusAsync(TasksCaller caller, string reference, string id, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "admin");
        var body = BodyOf(input);
        var (status, all) = await StatusOfAsync(ctx, id);
        var next = status;
        if (Present(body, "name")) next = next with { Name = StatusNameOf(body["name"], all, status.Id) };
        if (Present(body, "color")) next = next with { Color = Color(body["color"], "color") };
        var completed = CompletedEffect.Keep;
        if (Present(body, "category"))
        {
            next = next with { Category = OneOf(body["category"], "category", TasksKinds.Categories) };
            if (next.Category != status.Category)
            {
                if (TasksRules.ChangeCategoryProblem([.. all.Select(s => (s.Id, s.Category))], status.Id, next.Category) != null)
                    throw TasksException.LastOfCategory("last_of_category", "a project keeps at least one todo and one done status");
                // Every change of category bumps the versions of the tasks (spec section 16); entering and leaving done also set and clear completedAt
                completed = next.Category == "done" ? CompletedEffect.Set : status.Category == "done" ? CompletedEffect.Clear : CompletedEffect.Bump;
            }
        }
        await _store.UpdateStatusAsync(next, completed, Stamp());
        await EmitAsync("task:project-changed", access, ctx, new EventData(Fields: ["statuses"]));
        return StatusView(next);
    }

    public async Task DeleteStatusAsync(TasksCaller caller, string reference, string id, string? moveTo)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "admin");
        var (status, all) = await StatusOfAsync(ctx, id);
        var problem = TasksRules.DeleteStatusProblem([.. all.Select(s => (s.Id, s.Category))], id, moveTo);
        if (problem == "last_of_category") throw TasksException.LastOfCategory(problem, "a project keeps at least one todo and one done status");
        if (problem != null)
            throw TasksException.InvalidField("moveTo", problem == "move_to_required" ? "moveTo is required: the status the tasks go to" : problem == "move_to_same" ? "moveTo must be another status" : "moveTo is not a status of this project");
        var to = all.First(s => s.Id == moveTo);
        var completed = status.Category == "done" && to.Category != "done" ? CompletedEffect.Clear : status.Category != "done" && to.Category == "done" ? CompletedEffect.Set : CompletedEffect.Keep;
        var moved = await GuardStatus(() => _store.DeleteStatusAsync(ctx.Project.Id, id, to.Id, completed, Stamp()));
        // Every task the delete moved is a move like any other, then the project changed
        await EmitManyAsync("task:moved", access, ctx, [.. moved.Select(t => new EventData(new TaskRef2(t.Id, t.Number, t.Version), ["status"], (status, to)))]);
        await EmitAsync("task:project-changed", access, ctx, new EventData(Fields: ["statuses"]));
    }

    public async Task<JsonObject> OrderStatusesAsync(TasksCaller caller, string reference, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "admin");
        var list = StringList(input is JsonArray ? input : BodyOf(input)["ids"]);
        var all = await _store.ListStatusesAsync(ctx.Project.Id);
        if (list == null || list.Count != all.Count || !SameList(list, [.. all.Select(s => s.Id)])) throw TasksException.InvalidField("ids", "ids must list every status of the project once, in the new order");
        await _store.ReorderStatusesAsync(ctx.Project.Id, list, Stamp());
        await EmitAsync("task:project-changed", access, ctx, new EventData(Fields: ["statuses"]));
        return await ListStatusesAsync(caller, reference);
    }

    // ------------------------------------------------------------------ labels

    public async Task<JsonObject> ListLabelsAsync(TasksCaller caller, string reference)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "viewer");
        var items = (await _store.ListLabelsAsync(ctx.Project.Id)).Select(l => (JsonNode?)LabelView(l)).ToList();
        return new JsonObject { ["items"] = ArrayOf(items), ["total"] = items.Count };
    }

    private static string LabelNameOf(JsonNode? value, IReadOnlyList<LabelRecord> existing, string? except = null)
    {
        var name = Text(value, "name", TasksLimits.LabelName, 1);
        if (existing.Any(l => l.Id != except && string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase))) throw TasksException.NameTaken("name", name);
        return name;
    }

    public async Task<JsonObject> AddLabelAsync(TasksCaller caller, string reference, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "admin");
        var body = BodyOf(input);
        var existing = await _store.ListLabelsAsync(ctx.Project.Id);
        if (existing.Count >= TasksLimits.LabelsPerProject) throw TasksException.InvalidField("labels", $"a project has at most {TasksLimits.LabelsPerProject} labels");
        var label = new LabelRecord(Guid.NewGuid().ToString(), ctx.Project.Id, LabelNameOf(body["name"], existing), Color(body["color"], "color"));
        try
        {
            await _store.InsertLabelAsync(label, Stamp());
        }
        catch (NameTakenException)
        {
            throw TasksException.NameTaken("name", label.Name);
        }
        await EmitAsync("task:project-changed", access, ctx, new EventData(Fields: ["labels"]));
        return LabelView(label);
    }

    public async Task<JsonObject> UpdateLabelAsync(TasksCaller caller, string reference, string id, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "admin");
        var body = BodyOf(input);
        var existing = await _store.ListLabelsAsync(ctx.Project.Id);
        var label = existing.FirstOrDefault(l => l.Id == id) ?? throw TasksException.NotFound();
        var next = label;
        if (Present(body, "name")) next = next with { Name = LabelNameOf(body["name"], existing, id) };
        if (Present(body, "color")) next = next with { Color = Color(body["color"], "color") };
        try
        {
            await _store.UpdateLabelAsync(next, Stamp());
        }
        catch (NameTakenException)
        {
            throw TasksException.NameTaken("name", next.Name);
        }
        await EmitAsync("task:project-changed", access, ctx, new EventData(Fields: ["labels"]));
        return LabelView(next);
    }

    public async Task DeleteLabelAsync(TasksCaller caller, string reference, string id)
    {
        var access = await AccessAsync(caller);
        var ctx = await ProjectAsync(access, reference, "admin");
        if (!(await _store.ListLabelsAsync(ctx.Project.Id)).Any(l => l.Id == id)) throw TasksException.NotFound();
        await _store.DeleteLabelAsync(ctx.Project.Id, id);
        await EmitAsync("task:project-changed", access, ctx, new EventData(Fields: ["labels"]));
    }
}

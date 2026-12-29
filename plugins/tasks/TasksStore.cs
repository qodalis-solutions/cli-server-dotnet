namespace Qodalis.Server.Plugin.Tasks;

/// <summary>A page: 1-based <see cref="Page"/> of <see cref="Size"/> rows.</summary>
public readonly record struct TasksPageRequest(int Page, int Size)
{
    public int Skip => Math.Max(0, (Page - 1) * Size);

    /// <summary>The paging of a request that must page: <c>page</c> defaults to 1, <c>size</c> to 20 (1 to 100); anything else is a 400 with the field.</summary>
    public static TasksPageRequest Of(IReadOnlyDictionary<string, string?> query, int defaultSize = 20)
    {
        var page = Present(query, "page") ? Whole(query["page"], "page", 1, 1_000_000) : 1;
        var size = Present(query, "size") ? Whole(query["size"], "size", 1, 100) : defaultSize;
        return new TasksPageRequest(page, size);
    }

    private static bool Present(IReadOnlyDictionary<string, string?> query, string name) => query.TryGetValue(name, out var v) && !string.IsNullOrEmpty(v);

    private static int Whole(string? raw, string name, int min, int max)
    {
        if (raw == null || raw.Length == 0 || !raw.All(c => c is >= '0' and <= '9') || !long.TryParse(raw, out var n) || n < min || n > max)
            throw TasksException.InvalidField(name, $"{name} must be a whole number from {min} to {max}");
        return (int)n;
    }
}

/// <summary>
/// Whose projects a query may read: every one (<c>tasks:admin</c>, the system), or those a user can see (not private, or a member by id or group). <see cref="MembersOnly"/>: public projects
/// are not seen either, only the ones that list the subject (a flow, which sees a project only as a member).
/// </summary>
public sealed record AccessScope(bool All, string? UserId = null, IReadOnlyList<string>? Groups = null, bool MembersOnly = false)
{
    public static AccessScope Everyone { get; } = new(true);

    public static AccessScope Of(string userId, IReadOnlyList<string> groups) => new(false, userId, groups);

    /// <summary>The scope of a flow without <c>tasks:admin</c>: it sees nothing of its own in lists (a project lists a flow as a member of kind <c>flow</c>, which no list matches).</summary>
    public static AccessScope OfFlow(string flowId) => new(false, TasksKinds.FlowActorId(flowId), [], true);
}

/// <summary>A page of rows and the total.</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, int Total);

/// <summary>The result of a write guarded by a version.</summary>
public sealed record Updated<T>(bool Ok, T? Value, string? Reason, T? Current)
{
    public static Updated<T> Success(T value) => new(true, value, null, default);

    public static Updated<T> NotFound => new(false, default, "not_found", default);

    public static Updated<T> Conflict(T current) => new(false, default, "conflict", current);
}

public sealed record ProjectListQuery(AccessScope Scope, string Archived, string? Q, TasksPageRequest Paging);

/// <summary>A project with the numbers of its tasks (not deleted, and those in a status that is not <c>done</c>).</summary>
public sealed record ProjectRow(ProjectRecord Project, int TaskCount, int OpenCount);

public static class TasksSort
{
    public static readonly string[] Fields = ["created", "updated", "due", "priority", "title", "number"];
}

public sealed record TasksSortSpec(string Field, bool Desc);

/// <summary>
/// The query of the tasks list. The due boundaries are stored days (<c>YYYY-MM-DDT00:00:00.000Z</c>) of the tasks time zone (spec section 17): <c>overdue</c> is
/// a day before <see cref="StartOfToday"/> (and not done), <c>today</c> is [StartOfToday, EndOfToday), <c>week</c> is [StartOfToday, EndOfWeek).
/// </summary>
public sealed class TaskQuery
{
    public required AccessScope Scope { get; init; }
    public string? ProjectId { get; set; }
    public string? StatusId { get; set; }
    public string? StatusName { get; set; }

    /// <summary>A category, or <c>open</c>: every status that is not <c>done</c>.</summary>
    public string? Category { get; set; }

    public string? AssigneeId { get; set; }
    public string? ReporterId { get; set; }
    public string? LabelId { get; set; }
    public string? LabelName { get; set; }
    public string? Priority { get; set; }

    /// <summary><c>overdue</c>, <c>today</c>, <c>week</c> or <c>none</c>.</summary>
    public string? Due { get; set; }

    /// <summary>Due from this day (inclusive) and before that one (exclusive): the daily reminders' windows.</summary>
    public string? DueFrom { get; set; }

    public string? DueTo { get; set; }

    /// <summary>The parent task's id, or <c>none</c>: top-level tasks.</summary>
    public string? ParentId { get; set; }

    public string? Q { get; set; }

    /// <summary><c>q</c> written as a ref (<c>RB-42</c>): matches that task too.</summary>
    public (string Key, int Number)? QRef { get; set; }

    public required TasksSortSpec Sort { get; init; }
    public required TasksPageRequest Paging { get; init; }
    public required string StartOfToday { get; init; }
    public required string EndOfToday { get; init; }
    public required string EndOfWeek { get; init; }
}

/// <summary>A task as a list or the board reads it: no description, with what a card shows that is not stored on the task row.</summary>
public sealed record TaskRow(TaskRecord Task, int SubtaskCount, int? ParentNumber);

public sealed record BoardColumn(string StatusId, int Total, IReadOnlyList<TaskRow> Items);

/// <summary>What one write of a task changes, all in one transaction.</summary>
public sealed class TaskChange
{
    /// <summary>The version the write expects; null for a move (last move wins).</summary>
    public int? ExpectedVersion { get; init; }

    /// <summary>The task's project, when the caller knows it: a write into a status locks that status row first, so a store that has it reads nothing before the lock.</summary>
    public string? ProjectId { get; init; }

    public string? Title { get; init; }
    public string? Description { get; init; }
    public string? StatusId { get; init; }
    public string? Priority { get; init; }
    public bool SetParent { get; init; }
    public string? ParentId { get; init; }
    public bool SetDue { get; init; }
    public string? DueAt { get; init; }
    public bool SetStart { get; init; }
    public string? StartAt { get; init; }
    public bool SetCompleted { get; init; }
    public string? CompletedAt { get; init; }

    /// <summary>The full lists, when they change.</summary>
    public IReadOnlyList<string>? Assignees { get; init; }

    public IReadOnlyList<string>? Labels { get; init; }
    public IReadOnlyList<ActivityRecord> Activity { get; init; } = [];
    public IReadOnlyList<string> Watchers { get; init; } = [];
    public IReadOnlyList<MentionRecord> Mentions { get; init; } = [];

    /// <summary>The column of the task's status is renumbered in the same transaction (a rank grew past 64 characters).</summary>
    public bool RenumberColumn { get; init; }

    /// <summary>
    /// Where the task goes in the column of <c>StatusId</c>: between the neighbours <c>Before</c> / <c>After</c> (task ids; a neighbour that is not in that column does
    /// not count), at the end with none. The store locks the column's status, reads the neighbours and plans the rank inside the write (renumbering on a tie, once).
    /// </summary>
    public TaskPlace? Place { get; init; }

    public required string Now { get; init; }
}

public sealed record TaskPlace(string StatusId, string? Before = null, string? After = null);

/// <summary>A created task; <see cref="Existed"/> is set when a task with the same source and <c>sourceRef</c> was already there in the project and nothing was written.</summary>
public sealed record CreatedTask(TaskRecord Task, bool Existed = false);

/// <summary>The store's create as the callers that do not care whether the task existed use it.</summary>
public static class TasksStoreExtensions
{
    public static async Task<TaskRecord> CreateTaskAsync(this ITasksStore store, NewTask task, string now) => (await store.CreateTaskOnceAsync(task, now)).Task;
}

/// <summary>A task to insert: the number and the version are the store's.</summary>
public sealed class NewTask
{
    public required TaskRecord Task { get; init; }

    /// <summary>Without one the task goes to the end of its column, planned inside the write transaction.</summary>
    public string? Rank { get; init; }

    public IReadOnlyList<ActivityRecord> Activity { get; init; } = [];
    public IReadOnlyList<string> Watchers { get; init; } = [];
    public IReadOnlyList<MentionRecord> Mentions { get; init; } = [];

    /// <summary>
    /// Look the task up by <c>(source, sourceRef, project)</c> first and answer the one found (spec 19.2): only the create of a step (<c>tasks.create</c>, whose reference is
    /// <c>&lt;runId&gt;:&lt;nodeId&gt;:&lt;visit&gt;</c>) asks for it; a command or a tool of a run carries the bare run id and never looks up.
    /// </summary>
    public bool DedupeBySourceRef { get; init; }
}

public static class MyWorkKinds
{
    public static readonly string[] All = ["assigned", "due", "mentioned", "watching"];
}

public sealed record MyWorkRow(string Kind, TaskRow Task, string? At);

public sealed class MyWorkQuery
{
    public required string UserId { get; init; }
    public required AccessScope Scope { get; init; }

    /// <summary>At most this many rows of each kind asked for.</summary>
    public int Limit { get; init; }

    /// <summary><c>due</c>: tasks due on a day before this one (a stored day): today plus 3 days at most, and every overdue one.</summary>
    public required string DueBefore { get; init; }
}

/// <summary>A task a status delete moved, as its event needs it (the version is the new one).</summary>
public sealed record MovedTask(string Id, int Number, int Version);

/// <summary>The effect a status change has on the <c>completedAt</c> of the tasks it holds.</summary>
public enum CompletedEffect
{
    /// <summary>Nothing: the category stays the same.</summary>
    Keep,

    /// <summary>Entering <c>done</c>: set where missing.</summary>
    Set,

    /// <summary>Leaving <c>done</c>: cleared.</summary>
    Clear,

    /// <summary>A category change that does not touch <c>completedAt</c> (todo and active): the versions of the tasks go up all the same (spec section 16).</summary>
    Bump,
}

/// <summary>
/// Where projects, tasks and their people live. Both stores (memory, SQL) keep to one contract; the service decides, the store writes (every write that touches
/// several rows is one transaction in the SQL store). Times are ISO 8601 UTC text.
/// </summary>
public interface ITasksStore
{
    /// <summary><c>memory</c> or <c>sql</c>.</summary>
    string Kind { get; }

    Task ReadyAsync();

    // ---- projects

    /// <summary>Inserts a project with its first statuses and members; throws <see cref="KeyTakenException"/> for a key in use.</summary>
    Task CreateProjectAsync(ProjectRecord project, IReadOnlyList<StatusRecord> statuses, IReadOnlyList<MemberRecord> members);

    Task<ProjectRecord?> GetProjectByIdAsync(string id);
    Task<ProjectRecord?> GetProjectByKeyAsync(string key);
    Task<IReadOnlyList<ProjectRecord>> GetProjectsAsync(IReadOnlyCollection<string> ids);
    Task<Page<ProjectRow>> ListProjectsAsync(ProjectListQuery query);

    Task<Updated<ProjectRecord>> UpdateProjectAsync(string id, int? expectedVersion, ProjectPatch patch, string now);

    /// <summary>Deletes the project and everything in it.</summary>
    Task DeleteProjectAsync(string id);

    Task<IReadOnlyList<MemberRecord>> GetMembersAsync(string projectId);
    Task<IReadOnlyList<MemberRecord>> GetMembersOfAsync(IReadOnlyCollection<string> projectIds);
    Task ReplaceMembersAsync(string projectId, IReadOnlyList<MemberRecord> members, string now);

    /// <summary>Removes a subject (a deleted flow) from the members of every project; answers the ids of the projects that had it.</summary>
    Task<IReadOnlyList<string>> RemoveMembersOfAsync(string kind, string subjectId);

    /// <summary>The distinct subject ids of the members of this kind, in every project (the flows the plugin prunes the memberships of).</summary>
    Task<IReadOnlyList<string>> MemberSubjectsAsync(string kind);

    /// <summary>Every membership of a subject (the projects a flow is a member of, and its role there).</summary>
    Task<IReadOnlyList<MemberRecord>> MembershipsOfAsync(string kind, string subjectId);

    // ---- workflow

    Task<IReadOnlyList<StatusRecord>> ListStatusesAsync(string projectId);
    Task<IReadOnlyList<StatusRecord>> GetStatusesAsync(IReadOnlyCollection<string> ids);
    Task InsertStatusAsync(StatusRecord status, string now);

    /// <summary>Saves the name, category and color; <paramref name="completed"/> says what the change does to the tasks of the status (their versions go up by one when it is not <see cref="CompletedEffect.Keep"/>).</summary>
    Task UpdateStatusAsync(StatusRecord status, CompletedEffect completed, string now);

    Task ReorderStatusesAsync(string projectId, IReadOnlyList<string> ids, string now);

    /// <summary>
    /// Moves the tasks to <paramref name="moveTo"/> (after its last task, in their order, with <c>completedAt</c> as <paramref name="completed"/> says) and deletes the status.
    /// Every task moved gets a new version. The rows are locked first and the update is guarded by the status id, so a task that left the status meanwhile is not touched
    /// and not reported. Returns the tasks moved that are not deleted.
    /// </summary>
    Task<IReadOnlyList<MovedTask>> DeleteStatusAsync(string projectId, string id, string moveTo, CompletedEffect completed, string now);

    // ---- labels

    Task<IReadOnlyList<LabelRecord>> ListLabelsAsync(string projectId);
    Task<IReadOnlyList<LabelRecord>> GetLabelsAsync(IReadOnlyCollection<string> ids);
    Task InsertLabelAsync(LabelRecord label, string now);
    Task UpdateLabelAsync(LabelRecord label, string now);
    Task DeleteLabelAsync(string projectId, string id);

    // ---- tasks

    /// <summary>
    /// Inserts a task with the next number of its project, taken in the same transaction (a failed insert takes none), with its activity, watchers and mentions.
    /// Throws <see cref="StatusGoneException"/> when its status does not exist in the project at that moment.
    /// </summary>
    Task<CreatedTask> CreateTaskOnceAsync(NewTask task, string now);

    /// <summary>
    /// How many tasks flows made: of one run (<paramref name="sourceRefPrefix"/> is the run id: its tasks have it as their <c>sourceRef</c>, or as the text before the first <c>:</c>), or by one
    /// flow actor (<paramref name="reporterId"/>) since a time. Deleted tasks count: a limit is about what a flow did, not what is left.
    /// </summary>
    Task<int> CountFlowTasksAsync(string? sourceRefPrefix = null, string? reporterId = null, string? since = null);

    Task<TaskRecord?> GetTaskByIdAsync(string id);
    Task<TaskRecord?> GetTaskByNumberAsync(string projectId, int number);
    Task<Page<TaskRow>> ListTasksAsync(TaskQuery query);

    /// <summary>The first <paramref name="perStatus"/> tasks of every status of the project, by rank, with each status's total.</summary>
    Task<IReadOnlyList<BoardColumn>> BoardAsync(string projectId, int perStatus);

    Task<Page<TaskRow>> BoardPageAsync(string projectId, string statusId, TasksPageRequest paging);

    /// <summary>Writes the change under the task's row lock. Throws <see cref="StatusGoneException"/> when the target status is not a status of the task's project at that moment (checked inside the transaction, with the status row locked first).</summary>
    Task<Updated<TaskRecord>> UpdateTaskAsync(string id, TaskChange change);

    Task<int> CountSubtasksAsync(string taskId);

    /// <summary>Soft-deletes the task and its subtasks (<c>deletedAt</c>), with the activity row; guarded by the version when given.</summary>
    Task<Updated<TaskRecord>> SoftDeleteTaskAsync(string id, int? expectedVersion, ActivityRecord activity, string now);

    /// <summary>Removes for good the tasks deleted before <paramref name="before"/>, with their comments, activity, watchers and mentions. Returns the tasks removed.</summary>
    Task<int> PurgeDeletedAsync(string before);

    // ---- the place of a task in a column

    Task<MoveWindow> ColumnWindowAsync(string statusId, string? excludeId, string? before, string? after);

    /// <summary>Gives the tasks of the status new, evenly spread ranks in their order (one transaction).</summary>
    Task RenumberColumnAsync(string statusId, string now);

    Task<Anchor?> LastRankAsync(string statusId);

    // ---- comments, activity, watchers, mentions

    /// <summary>Inserts the comment; when it has a <c>SourceRef</c> and the task already has a live comment with it, writes nothing and answers that comment.</summary>
    Task<CommentRecord?> InsertCommentAsync(CommentRecord comment, ActivityRecord activity, IReadOnlyList<MentionRecord> mentions, IReadOnlyList<string> watchers);
    Task<CommentRecord?> GetCommentAsync(string id);
    Task<CommentRecord?> UpdateCommentAsync(string id, CommentPatch patch, ActivityRecord activity, IReadOnlyList<MentionRecord> mentions, string now);
    Task<Page<CommentRecord>> ListCommentsAsync(string taskId, TasksPageRequest paging);
    Task<Page<ActivityRecord>> ListActivityAsync(string taskId, TasksPageRequest paging);

    /// <summary>Adds watchers; one that is already there (also one added at the same moment by another request) is left as it is, never an error.</summary>
    Task AddWatchersAsync(string taskId, IReadOnlyList<string> userIds, string now);

    Task RemoveWatcherAsync(string taskId, string userId);
    Task<IReadOnlyList<string>> ListWatchersAsync(string taskId);

    /// <summary>
    /// Marks the user's unread mentions read and answers how many mention rows changed. With <paramref name="taskIds"/>: on those tasks; without: on every task
    /// <paramref name="scope"/> sees (a deleted task is never counted). Only the user's own rows are touched.
    /// </summary>
    Task<int> MarkMentionsReadAsync(string userId, AccessScope scope, string now, IReadOnlyList<string>? taskIds = null);

    // ---- the daily reminders

    /// <summary>Records that the reminders of a day (<c>YYYY-MM-DD</c>) started; false when another run (another copy of the server) already did.</summary>
    Task<bool> ClaimReminderRunAsync(string day, string now);

    /// <summary>Removes the runs that started before this time; answers how many.</summary>
    Task<int> PruneReminderRunsAsync(string before);

    // ---- my work

    Task<IReadOnlyList<MyWorkRow>> MyWorkAsync(string kind, MyWorkQuery query);
    Task<IReadOnlyDictionary<string, int>> MyWorkCountsAsync(MyWorkQuery query);
}

/// <summary>What a project update changes (a field that is not set stays).</summary>
public sealed class ProjectPatch
{
    public string? Name { get; init; }
    public string? Description { get; init; }
    public bool? Private { get; init; }
    public bool SetArchivedAt { get; init; }
    public string? ArchivedAt { get; init; }
}

/// <summary>What a comment update changes.</summary>
public sealed class CommentPatch
{
    public string? Body { get; init; }
    public bool SetEditedAt { get; init; }
    public string? EditedAt { get; init; }
    public bool SetDeletedAt { get; init; }
    public string? DeletedAt { get; init; }
}

/// <summary>The order of the tasks list: the field, then the id (ordinal).</summary>
public static class TaskOrder
{
    public static int Compare(TaskRow a, TaskRow b, TasksSortSpec sort, Func<TaskRow, string> projectKey)
    {
        var dir = sort.Desc ? -1 : 1;
        static int Cmp(string x, string y) => Math.Sign(string.CompareOrdinal(x, y));
        var r = 0;
        switch (sort.Field)
        {
            case "created": r = Cmp(a.Task.CreatedAt, b.Task.CreatedAt); break;
            case "updated": r = Cmp(a.Task.UpdatedAt, b.Task.UpdatedAt); break;
            case "due":
                // No due time sorts last in both directions
                if (a.Task.DueAt == null || b.Task.DueAt == null)
                    return a.Task.DueAt == b.Task.DueAt ? Cmp(a.Task.Id, b.Task.Id) : a.Task.DueAt == null ? 1 : -1;
                r = Cmp(a.Task.DueAt, b.Task.DueAt);
                break;
            case "priority": r = TasksKinds.PriorityWeight(a.Task.Priority).CompareTo(TasksKinds.PriorityWeight(b.Task.Priority)); break;
            case "title": r = Cmp(a.Task.Title.ToLowerInvariant(), b.Task.Title.ToLowerInvariant()); break;
            case "number": r = Cmp(projectKey(a), projectKey(b)); if (r == 0) r = a.Task.Number.CompareTo(b.Task.Number); break;
        }
        return r != 0 ? r * dir : Cmp(a.Task.Id, b.Task.Id);
    }
}

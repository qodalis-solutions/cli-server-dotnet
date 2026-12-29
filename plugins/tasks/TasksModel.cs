using System.Globalization;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>Names of the plugin.</summary>
public static class TasksNames
{
    public const string PluginId = "tasks";
    public const string Use = "tasks:use";
    public const string Admin = "tasks:admin";
    public const string Prefix = "/api/v1/qd/tasks";
}

/// <summary>The limits of section 4 and the ones this version adds where the spec was silent.</summary>
public static class TasksLimits
{
    public const int Title = 300, Description = 50_000, Comment = 50_000, LabelsPerProject = 50, StatusesPerProject = 20, AssigneesPerTask = 20, LabelsPerTask = 10;
    public const int ProjectName = 100, ProjectDescription = 5_000, StatusName = 50, LabelName = 50, MembersPerProject = 1_000, BulkRefs = 200, BoardPageSize = 50, MaxPageSize = 100;

    private static readonly Dictionary<string, int> ByName = new()
    {
        ["title"] = Title, ["description"] = Description, ["comment"] = Comment, ["labelsPerProject"] = LabelsPerProject, ["statusesPerProject"] = StatusesPerProject,
        ["assigneesPerTask"] = AssigneesPerTask, ["labelsPerTask"] = LabelsPerTask, ["projectName"] = ProjectName, ["projectDescription"] = ProjectDescription,
        ["statusName"] = StatusName, ["labelName"] = LabelName, ["membersPerProject"] = MembersPerProject, ["bulkRefs"] = BulkRefs, ["boardPageSize"] = BoardPageSize, ["maxPageSize"] = MaxPageSize,
    };

    /// <summary>Whether a length or a count is within the named limit.</summary>
    public static bool Within(string limit, int n) => n >= 0 && n <= ByName[limit];

    /// <summary>The length of a text in Unicode code points (not UTF-16 units).</summary>
    public static int TextLength(string text)
    {
        var n = 0;
        foreach (var _ in text.EnumerateRunes()) n++;
        return n;
    }
}

/// <summary>The role, category, priority and member kinds.</summary>
public static class TasksKinds
{
    public static readonly string[] Roles = ["viewer", "member", "admin"];
    public static readonly string[] Categories = ["todo", "active", "done"];
    public static readonly string[] Priorities = ["none", "low", "medium", "high", "urgent"];
    public static readonly string[] MemberKinds = ["user", "group", "flow"];

    /// <summary>The id a flow has as a reporter, a comment author and an actor of the history: <c>flow:&lt;flowId&gt;</c> (the name is read from the flows plugin).</summary>
    public const string FlowActorPrefix = "flow:";

    public static string FlowActorId(string flowId) => $"{FlowActorPrefix}{flowId}";

    public static bool IsFlowActorId(string id) => id.StartsWith(FlowActorPrefix, StringComparison.Ordinal);

    public static int PriorityWeight(string? priority) => priority switch { "low" => 1, "medium" => 2, "high" => 3, "urgent" => 4, _ => 0 };

    private static int RoleRank(string role) => role switch { "viewer" => 1, "member" => 2, "admin" => 3, _ => 0 };

    public static bool RoleAtLeast(string? role, string needed) => role != null && RoleRank(role) >= RoleRank(needed);

    public static int CompareRoles(string a, string b) => RoleRank(a).CompareTo(RoleRank(b));
}

/// <summary>A parsed task address: <c>RB-42</c> (key and number) or a UUID.</summary>
public readonly record struct TaskRef(string? Key, int Number, string? Id)
{
    public bool IsRef => Key != null;
}

/// <summary>A project address: a key or a UUID.</summary>
public readonly record struct ProjectRefParsed(string? Key, string? Id);

/// <summary>What the rules need to know about a caller.</summary>
/// <param name="UserId">The account, or null.</param>
/// <param name="Groups">The account's groups.</param>
/// <param name="Use">Holds <c>tasks:use</c>.</param>
/// <param name="Admin">Holds <c>tasks:admin</c> (every project).</param>
/// <param name="FlowId">The caller is a flow (a step of a run): it sees a project only as a member of kind <c>flow</c> with this id (or with <c>tasks:admin</c> granted).</param>
public sealed record AccessSubject(string? UserId, IReadOnlyList<string> Groups, bool Use, bool Admin, string? FlowId = null);

/// <summary>The pure rules of the tasks plugin: keys and refs, who sees what, workflow rules, the place a moved task takes, mentions and dates.</summary>
public static class TasksRules
{
    /// <summary>A project key: 2 to 10 upper-case letters and digits, starting with a letter.</summary>
    public static readonly Regex ProjectKeyPattern = new(@"\A[A-Z][A-Z0-9]{1,9}\z", RegexOptions.CultureInvariant);

    private static readonly Regex UuidPattern = new(@"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant);
    private static readonly Regex RefPattern = new(@"\A([A-Z][A-Z0-9]{1,9})-([1-9][0-9]{0,9})\z", RegexOptions.CultureInvariant);

    public const int MaxTaskNumber = int.MaxValue;

    /// <summary>Matches no row: a lookup that must cost the same as a real one uses it.</summary>
    public const string NilId = "00000000-0000-0000-0000-000000000000";

    public static bool IsProjectKey(string? value) => value != null && ProjectKeyPattern.IsMatch(value);

    public static bool IsUuid(string? value) => value != null && UuidPattern.IsMatch(value);

    /// <summary>A task address: <c>RB-42</c> (upper-case key, a number from 1 to 2147483647 without leading zeros) or a UUID; anything else is null.</summary>
    public static TaskRef? ParseTaskRef(string? value)
    {
        if (value == null) return null;
        var m = RefPattern.Match(value);
        if (m.Success)
        {
            return long.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number <= MaxTaskNumber ? new TaskRef(m.Groups[1].Value, (int)number, null) : null;
        }
        return UuidPattern.IsMatch(value) ? new TaskRef(null, 0, value) : null;
    }

    /// <summary>A project address: a key or a UUID.</summary>
    public static ProjectRefParsed? ParseProjectRef(string? value)
    {
        if (IsProjectKey(value)) return new ProjectRefParsed(value, null);
        return IsUuid(value) ? new ProjectRefParsed(null, value) : null;
    }

    public static string FormatRef(string key, int number) => $"{key}-{number}";

    // ------------------------------------------------------------------------------------------------------------ who sees what

    /// <summary>
    /// The role a caller has in a project, or null when the project is hidden from them. <c>tasks:admin</c> is <c>admin</c> everywhere; without
    /// <c>tasks:use</c> (or <c>tasks:admin</c>) there is no access at all; a member has the best role of their own and their groups'; a project that
    /// is not private is <c>viewer</c> for every <c>tasks:use</c> holder.
    /// </summary>
    public static string? RoleIn(bool isPrivate, IEnumerable<MemberRecord> members, AccessSubject subject)
    {
        if (subject.Admin) return "admin";
        if (!subject.Use) return null;
        // A flow has no account and no groups: a project is open to it only through its membership (a public project is not)
        if (subject.FlowId != null) return members.FirstOrDefault(m => m.Kind == "flow" && m.SubjectId == subject.FlowId)?.Role;
        var groups = new HashSet<string>(subject.Groups.Select(g => g.ToLowerInvariant()), StringComparer.Ordinal);
        string? best = null;
        foreach (var m in members)
        {
            var mine = m.Kind == "user" ? subject.UserId != null && m.SubjectId == subject.UserId : m.Kind == "group" && groups.Contains(m.SubjectId.ToLowerInvariant());
            if (mine && (best == null || TasksKinds.CompareRoles(m.Role, best) > 0)) best = m.Role;
        }
        if (best != null) return best;
        return isPrivate ? null : "viewer";
    }

    public static bool CanSeeProject(bool isPrivate, IEnumerable<MemberRecord> members, AccessSubject subject) => RoleIn(isPrivate, members, subject) != null;

    /// <summary>Whether the account, or one of its groups, is in the project's members list (<c>tasks:admin</c> and a public project give a role without it).</summary>
    public static bool IsMemberOf(IEnumerable<MemberRecord> members, AccessSubject subject)
    {
        if (subject.FlowId != null) return members.Any(m => m.Kind == "flow" && m.SubjectId == subject.FlowId);
        var groups = new HashSet<string>(subject.Groups.Select(g => g.ToLowerInvariant()), StringComparer.Ordinal);
        return members.Any(m => m.Kind == "user" ? subject.UserId != null && m.SubjectId == subject.UserId : m.Kind == "group" && groups.Contains(m.SubjectId.ToLowerInvariant()));
    }

    private static readonly Regex Separators = new(@"[\s_-]+", RegexOptions.CultureInvariant);

    /// <summary>
    /// A name compared loosely, the one matcher of the commands, the tools and the status filter: case ignored, spaces, <c>-</c> and <c>_</c> count alike and a run of them is one space
    /// (<c>in-progress</c> is <c>In progress</c>; <c>inprogress</c> is not).
    /// </summary>
    public static string LooseName(string? text) => Separators.Replace((text ?? "").Trim().ToLowerInvariant(), " ");

    // ------------------------------------------------------------------------------------------------------------ statuses

    /// <summary>A workflow keeps at least one <c>todo</c> and one <c>done</c> status and at most 20. Returns the problems.</summary>
    public static List<string> WorkflowProblems(IReadOnlyCollection<(string Id, string Category)> statuses)
    {
        var problems = new List<string>();
        if (!statuses.Any(s => s.Category == "todo")) problems.Add("a project keeps at least one todo status");
        if (!statuses.Any(s => s.Category == "done")) problems.Add("a project keeps at least one done status");
        if (statuses.Count > TasksLimits.StatusesPerProject) problems.Add($"a project has at most {TasksLimits.StatusesPerProject} statuses");
        return problems;
    }

    /// <summary>Whether a status may be deleted: <paramref name="moveTo"/> names another status, and the workflow keeps a todo and a done status. Returns the code of the first rule broken, or null.</summary>
    public static string? DeleteStatusProblem(IReadOnlyList<(string Id, string Category)> statuses, string id, string? moveTo)
    {
        if (string.IsNullOrEmpty(moveTo)) return "move_to_required";
        if (moveTo == id) return "move_to_same";
        if (!statuses.Any(s => s.Id == moveTo)) return "move_to_unknown";
        return WorkflowProblems([.. statuses.Where(s => s.Id != id)]).Count > 0 ? "last_of_category" : null;
    }

    /// <summary>Whether a status may change category (the workflow must still hold a todo and a done status).</summary>
    public static string? ChangeCategoryProblem(IReadOnlyList<(string Id, string Category)> statuses, string id, string category) =>
        WorkflowProblems([.. statuses.Select(s => s.Id == id ? (s.Id, category) : s)]).Count > 0 ? "last_of_category" : null;

    /// <summary>
    /// <c>completedAt</c> after a task changes status: set when it enters a <c>done</c> status (a new task in one too), cleared when it leaves, kept when it
    /// stays in <c>done</c> (set if it had none), null otherwise. <paramref name="from"/> is null for a new task.
    /// </summary>
    public static string? CompletedAtAfter(string? from, string to, string? current, string now)
    {
        if (to != "done") return null;
        return from == "done" ? current ?? now : now;
    }

    /// <summary>The statuses of a new project: Backlog, To do, In progress, Review, Done, Cancelled.</summary>
    public static readonly IReadOnlyList<DefaultStatus> DefaultStatuses =
    [
        new("Backlog", "todo", "#94a3b8"), new("To do", "todo", "#64748b"), new("In progress", "active", "#3b82f6"),
        new("Review", "active", "#a855f7"), new("Done", "done", "#22c55e"), new("Cancelled", "done", "#ef4444"),
    ];

    /// <summary>The status a new task starts in: the first <c>todo</c> status by position.</summary>
    public static StatusRecord? DefaultStatusOf(IEnumerable<StatusRecord> statuses) =>
        statuses.Where(s => s.Category == "todo").OrderBy(s => s.Position).ThenBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault();

    // ------------------------------------------------------------------------------------------------------------ moves

    private static bool BeforeAnchor(Anchor a, Anchor b)
    {
        var c = string.CompareOrdinal(a.Rank, b.Rank);
        return c < 0 || (c == 0 && string.CompareOrdinal(a.Id, b.Id) < 0);
    }

    /// <summary>
    /// The rank of a moved task (section 7): a neighbour that is not in the target status does not count (with none left the task goes to the end);
    /// <c>before: B</c> goes right above B, <c>after: A</c> right below A; both with A above B: between them, in any other order: <c>before</c> alone;
    /// neighbours with the same rank cannot take a rank between them (<see cref="MovePlan.Tie"/>); a rank longer than 64 characters is kept and asks
    /// for the renumbering of the column after the write.
    /// </summary>
    public static MovePlan PlanMove(MoveWindow window)
    {
        static MovePlan Between(Anchor? lower, Anchor? upper)
        {
            if (lower != null && upper != null && string.CompareOrdinal(lower.Rank, upper.Rank) >= 0) return MovePlan.TieResult;
            string rank;
            try
            {
                rank = TasksRanks.Between(lower?.Rank, upper?.Rank);
            }
            catch (TasksRankException)
            {
                // A malformed stored rank: the column is renumbered
                return MovePlan.TieResult;
            }
            return new MovePlan(false, rank, rank.Length > TasksRanks.MaxLength);
        }

        var before = window.Before;
        var after = window.After;
        if (before != null && after != null && BeforeAnchor(after.Anchor, before.Anchor)) return Between(after.Anchor, before.Anchor);
        if (before != null) return Between(before.Prev, before.Anchor);
        if (after != null) return Between(after.Anchor, after.Next);
        return Between(window.Last, null);
    }

    /// <summary>The where-from and where-to of a status change, as the data of <c>task:moved</c> (a status already gone reads as none).</summary>
    public static Dictionary<string, object?> StatusMoveData(StatusRecord? from, StatusRecord to) => new()
    {
        ["fromStatusId"] = from?.Id, ["toStatusId"] = to.Id, ["fromCategory"] = from?.Category, ["toCategory"] = to.Category,
    };

    private static Placement PlacedAtEnd(MoveWindow window)
    {
        var plan = PlanMove(new MoveWindow { Last = window.Last });
        return plan.Tie ? new Placement(TasksRanks.After(null), true) : new Placement(plan.Rank!, plan.Renumber);
    }

    /// <summary>
    /// The rank of a card written into a column, planned inside the write transaction (spec section 16): from the window as it is read there; on a tie the
    /// column is renumbered and the window read again; a tie after that puts the card at the end. Never throws.
    /// </summary>
    public static Placement PlanPlacement(Func<MoveWindow> read, Action renumber)
    {
        var first = PlanMove(read());
        if (!first.Tie) return new Placement(first.Rank!, first.Renumber);
        renumber();
        var window = read();
        var second = PlanMove(window);
        return second.Tie ? PlacedAtEnd(window) : new Placement(second.Rank!, second.Renumber);
    }

    /// <summary>{@link PlanPlacement} for a store that reads in a database transaction.</summary>
    public static async Task<Placement> PlanPlacementAsync(Func<Task<MoveWindow>> read, Func<Task> renumber)
    {
        var first = PlanMove(await read());
        if (!first.Tie) return new Placement(first.Rank!, first.Renumber);
        await renumber();
        var window = await read();
        var second = PlanMove(window);
        return second.Tie ? PlacedAtEnd(window) : new Placement(second.Rank!, second.Renumber);
    }

    // ------------------------------------------------------------------------------------------------------------ mentions

    private static readonly Regex FencedCode = new("```[\\s\\S]*?```", RegexOptions.CultureInvariant);
    private static readonly Regex InlineCode = new("`[^`\\n]*`", RegexOptions.CultureInvariant);
    // `@` not after a word character or `@` (an e-mail address is not a mention); a name has letters, digits, `_`, `.`, `-`
    private static readonly Regex MentionPattern = new(@"(^|[^A-Za-z0-9_@])@([A-Za-z0-9_][A-Za-z0-9_.\-]{0,63})", RegexOptions.CultureInvariant);

    /// <summary>The user names written as <c>@name</c> in a text, in order of appearance, without repeats; code (fenced or inline) is skipped.</summary>
    public static List<string> ParseMentions(string text)
    {
        var plain = InlineCode.Replace(FencedCode.Replace(text, " "), " ");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string>();
        // The pattern may overlap on the separator character, so scan from each match's end the way a global JS exec does
        var at = 0;
        while (at <= plain.Length)
        {
            var m = MentionPattern.Match(plain, at);
            if (!m.Success) break;
            var name = m.Groups[2].Value.TrimEnd('.', '-');
            var key = name.ToLowerInvariant();
            if (name.Length > 0 && seen.Add(key)) output.Add(name);
            at = m.Index + m.Length;
            if (m.Length == 0) at++;
        }
        return output;
    }

    /// <summary>The names a new text mentions that the old one did not (case-insensitive): the mentions an edit adds, the only ones checked.</summary>
    public static List<string> AddedMentionNames(string before, string after)
    {
        var had = new HashSet<string>(ParseMentions(before).Select(n => n.ToLowerInvariant()), StringComparer.Ordinal);
        return [.. ParseMentions(after).Where(n => !had.Contains(n.ToLowerInvariant()))];
    }

    // ------------------------------------------------------------------------------------------------------------ dates

    private static readonly Regex DatePattern = new(@"\A(\d{4})-(\d{2})-(\d{2})(?:[T ](\d{2}):(\d{2})(?::(\d{2})(?:\.(\d{1,3}))?)?(Z|[+-]\d{2}:?\d{2})?)?\z", RegexOptions.CultureInvariant | RegexOptions.ECMAScript);

    /// <summary>
    /// A due or start time as written (<c>2026-12-30</c>, <c>2026-12-30T08:15</c>, <c>2026-12-30T08:15:30.5Z</c>, <c>2026-12-30 08:15:30+02:00</c>; no zone: UTC) as
    /// ISO 8601 UTC text with milliseconds, or null when it is not a real date (31 February, hour 24, other formats).
    /// </summary>
    public static string? ParseDateText(string? value)
    {
        if (value == null) return null;
        var m = DatePattern.Match(value);
        if (!m.Success) return null;
        int Part(int group, int fallback = 0) => m.Groups[group].Success ? int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture) : fallback;
        var (y, mo, d, h, mi, sec) = (Part(1), Part(2), Part(3), Part(4), Part(5), Part(6));
        if (y < 1 || mo < 1 || mo > 12 || d < 1 || d > DateTime.DaysInMonth(y, mo) || h > 23 || mi > 59 || sec > 59) return null;
        var millis = 0;
        if (m.Groups[7].Success) millis = int.Parse(m.Groups[7].Value.PadRight(3, '0'), CultureInfo.InvariantCulture);
        var offset = TimeSpan.Zero;
        if (m.Groups[8].Success && m.Groups[8].Value != "Z")
        {
            var text = m.Groups[8].Value.Replace(":", "", StringComparison.Ordinal);
            var sign = text[0] == '-' ? -1 : 1;
            var oh = int.Parse(text[1..3], CultureInfo.InvariantCulture);
            var om = int.Parse(text[3..5], CultureInfo.InvariantCulture);
            if (oh > 23 || om > 59) return null;
            offset = new TimeSpan(sign * oh, sign * om, 0);
        }
        var local = new DateTime(y, mo, d, h, mi, sec, millis, DateTimeKind.Unspecified);
        var utc = new DateTimeOffset(local, offset).UtcDateTime;
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A due date (spec section 17): a calendar day. Takes <c>YYYY-MM-DD</c> or an ISO date-time and keeps only the date part exactly as written; answers
    /// <c>YYYY-MM-DDT00:00:00.000Z</c> (it names the day, it is not an instant), or null when the text is not a real date or time.
    /// </summary>
    public static string? ParseDueDay(string? value) => ParseDateText(value) == null ? null : $"{value![..10]}T00:00:00.000Z";
}

/// <summary>A status of the default workflow.</summary>
public sealed record DefaultStatus(string Name, string Category, string? Color);

/// <summary>A card's neighbour: its id and rank.</summary>
public sealed record Anchor(string Id, string Rank);

/// <summary>What the store read at the place of a move: its last task, and for each neighbour named, the task itself and the one beside it.</summary>
public sealed class MoveWindow
{
    public Anchor? Last { get; init; }
    public BeforeInfo? Before { get; init; }
    public AfterInfo? After { get; init; }
}

public sealed record BeforeInfo(Anchor Anchor, Anchor? Prev);

public sealed record AfterInfo(Anchor Anchor, Anchor? Next);

/// <summary>The plan of a move: a rank (and whether the column is renumbered after the write), or a tie.</summary>
public sealed record MovePlan(bool Tie, string? Rank, bool Renumber)
{
    public static MovePlan TieResult { get; } = new(true, null, false);
}

/// <summary>The rank a move gets and whether the column is renumbered after the write.</summary>
public sealed record Placement(string Rank, bool Renumber);

// ---------------------------------------------------------------------------------------------------------------- records

public sealed record ProjectRecord
{
    public required string Id { get; init; }
    public required string Key { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public bool Private { get; init; }
    public string? ArchivedAt { get; init; }
    public int NextNumber { get; init; } = 1;
    public int Version { get; init; } = 1;
    public required string CreatedAt { get; init; }
    public required string UpdatedAt { get; init; }
}

public sealed record MemberRecord(string ProjectId, string Kind, string SubjectId, string Role);

public sealed record StatusRecord(string Id, string ProjectId, string Name, string Category, int Position, string? Color);

public sealed record LabelRecord(string Id, string ProjectId, string Name, string? Color);

public sealed record TaskRecord
{
    public required string Id { get; init; }
    public required string ProjectId { get; init; }
    public int Number { get; init; }
    public required string Title { get; init; }
    public string Description { get; init; } = "";
    public required string StatusId { get; init; }
    public string Priority { get; init; } = "none";
    public string? ReporterId { get; init; }
    public string? ParentId { get; init; }
    public string? DueAt { get; init; }
    public string? StartAt { get; init; }
    public string Rank { get; init; } = "";
    public string? CompletedAt { get; init; }
    public int Version { get; init; } = 1;
    public string? Source { get; init; }
    public string? SourceRef { get; init; }
    public string? DeletedAt { get; init; }
    public required string CreatedAt { get; init; }
    public required string UpdatedAt { get; init; }
    public IReadOnlyList<string> Assignees { get; init; } = [];
    public IReadOnlyList<string> Labels { get; init; } = [];
}

/// <param name="SourceRef">A comment a step of a flow wrote: the step's key (<c>&lt;runId&gt;:&lt;nodeId&gt;:&lt;visit&gt;</c>), so a retried step writes it once.</param>
public sealed record CommentRecord(string Id, string TaskId, string AuthorId, string Body, string? EditedAt, string? DeletedAt, string CreatedAt, string UpdatedAt, string? SourceRef = null);

public sealed record ActivityRecord(string Id, string TaskId, string ActorId, string At, string Kind, string? Field, System.Text.Json.Nodes.JsonNode? From, System.Text.Json.Nodes.JsonNode? To);

public sealed record MentionRecord(string Id, string TaskId, string? CommentId, string UserId, string ById, string At, string? ReadAt);

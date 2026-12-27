using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Notifications;

namespace Qodalis.Cli.Plugin.Tasks;

/// <summary>
/// What the plugin tells people (spec section 10), through the server's notifications service (the Console's bell). The rules are plain functions of what
/// happened; the <see cref="TasksNotifier"/> only looks who may see the project at the moment of sending and publishes.
/// </summary>
public static class NotifyKinds
{
    /// <summary>The kinds, in the order of precedence: a person named by two of them in one write gets the first only.</summary>
    public static readonly string[] All = ["assigned", "mentioned", "comment", "status", "due", "overdue"];

    /// <summary>Per kind: whether the plugin sends it (default all).</summary>
    public static Dictionary<string, bool> Defaults() => All.ToDictionary(k => k, _ => true);
}

/// <summary>What a write did, for the people it concerns.</summary>
public sealed class NotifySituation
{
    /// <summary>Who did it: never told. Null for the daily job (everyone concerned is told).</summary>
    public string? ActorId { get; init; }

    /// <summary>Accounts newly assigned by this write.</summary>
    public IReadOnlyList<string>? Assigned { get; init; }

    /// <summary>Accounts newly mentioned by this write (a mention already in the text does not count).</summary>
    public IReadOnlyList<string>? Mentioned { get; init; }

    /// <summary>A comment was added: the task's watchers and assignees.</summary>
    public IReadOnlyList<string>? CommentAudience { get; init; }

    /// <summary>The status changed: the task's watchers.</summary>
    public IReadOnlyList<string>? StatusAudience { get; init; }

    /// <summary>The daily job: the assignees of a task due tomorrow / overdue.</summary>
    public IReadOnlyList<string>? Due { get; init; }

    public IReadOnlyList<string>? Overdue { get; init; }

    /// <summary>Whether the account may see the project now.</summary>
    public Func<string, bool> CanSee { get; init; } = _ => true;

    /// <summary>Whether the plugin sends this kind.</summary>
    public Func<string, bool> Enabled { get; init; } = _ => true;

    internal IReadOnlyList<string>? Named(string kind) => kind switch
    {
        "assigned" => Assigned, "mentioned" => Mentioned, "comment" => CommentAudience, "status" => StatusAudience, "due" => Due, _ => Overdue,
    };
}

public sealed record NotifyTarget(string UserId, string Kind);

/// <summary>The facts the texts are made of.</summary>
public sealed record NotifyContent(string Ref, string TaskId, string ProjectKey, string TaskTitle, string? ActorName = null, string? Excerpt = null, string? StatusName = null, string? DueAt = null);

/// <summary>What a task is called in a digest: its ref and title.</summary>
public sealed record NotifyTaskRef(string Ref, string TaskId, string Title);

public static class TasksNotifications
{
    /// <summary>
    /// Who is told what. Never the actor, never an account that cannot see the project, never a kind that is switched off; one notification per person (the
    /// first of <see cref="NotifyKinds.All"/> that names them), people in the order they were named.
    /// </summary>
    public static List<NotifyTarget> Plan(NotifySituation s)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<NotifyTarget>();
        foreach (var kind in NotifyKinds.All)
        {
            var named = s.Named(kind);
            if (named == null || !s.Enabled(kind)) continue;
            foreach (var userId in named)
            {
                if (string.IsNullOrEmpty(userId) || taken.Contains(userId) || userId == s.ActorId || !s.CanSee(userId)) continue;
                taken.Add(userId);
                output.Add(new NotifyTarget(userId, kind));
            }
        }
        return output;
    }

    private static string Clip(string text, int max)
    {
        var plain = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        return plain.Length > max ? plain[..(max - 1)] + "…" : plain;
    }

    /// <summary>The Console path of a task.</summary>
    public static string TaskLink(string taskRef) => $"/x/tasks?task={taskRef}";

    /// <summary>
    /// The notification of one kind for one person. The key names the situation (kind, task, person and what happened: the version of the task, the comment,
    /// the due day), so telling the same thing twice changes nothing and each new event is a new notification. Texts are English.
    /// </summary>
    public static CliNotificationInput Input(string kind, string userId, NotifyContent c, string token)
    {
        var who = string.IsNullOrEmpty(c.ActorName) ? "Someone" : c.ActorName;
        var day = c.DueAt is { Length: >= 10 } ? c.DueAt[..10] : "";
        var (title, message) = kind switch
        {
            "assigned" => ($"{who} assigned {c.Ref} to you", c.TaskTitle),
            "mentioned" => ($"{who} mentioned you in {c.Ref}", !string.IsNullOrEmpty(c.Excerpt) ? Clip(c.Excerpt, 300) : c.TaskTitle),
            "comment" => ($"{who} commented on {c.Ref}", !string.IsNullOrEmpty(c.Excerpt) ? Clip(c.Excerpt, 300) : c.TaskTitle),
            "status" => ($"{who} moved {c.Ref} to {c.StatusName ?? "another status"}", c.TaskTitle),
            "due" => ($"{c.Ref} is due tomorrow", c.TaskTitle),
            _ => ($"{c.Ref} is overdue", day.Length > 0 ? $"{c.TaskTitle} (was due {day})" : c.TaskTitle),
        };
        return new CliNotificationInput
        {
            Key = $"tasks.{kind}:{c.TaskId}:{userId}:{token}", Kind = $"tasks.{kind}", Severity = kind == "overdue" ? "warning" : "info",
            Title = Clip(title, 200), Message = Clip(message, 2000), Link = TaskLink(c.Ref), AudienceUsers = [userId],
            Data = new JsonObject { ["ref"] = c.Ref, ["taskId"] = c.TaskId, ["projectKey"] = c.ProjectKey, ["kind"] = kind },
        };
    }

    private static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    private const int FirstRefs = 5;

    /// <summary><c>RB-1 Fix the login; RB-4 Docs; and 3 more</c></summary>
    private static string RefsText(IReadOnlyList<NotifyTaskRef> tasks)
    {
        var shown = tasks.Take(FirstRefs).Select(t => $"{t.Ref} {t.Title}").ToList();
        return tasks.Count > shown.Count ? $"{string.Join("; ", shown)}; and {tasks.Count - shown.Count} more" : string.Join("; ", shown);
    }

    /// <summary>One notification for a person about several tasks of one request (a bulk change): "ann assigned you 12 tasks", with the first refs. The key names the request.</summary>
    public static CliNotificationInput BulkInput(string kind, string userId, IReadOnlyList<NotifyTaskRef> tasks, string who, string requestId, string? statusName = null)
    {
        var n = tasks.Count;
        var title = kind switch
        {
            "assigned" => $"{who} assigned you {Plural(n, "task", "tasks")}",
            "mentioned" => $"{who} mentioned you in {Plural(n, "task", "tasks")}",
            "comment" => $"{who} commented on {Plural(n, "task", "tasks")}",
            "status" => statusName != null ? $"{who} moved {Plural(n, "task", "tasks")} to {statusName}" : $"{who} changed the status of {Plural(n, "task", "tasks")}",
            "due" => $"{Plural(n, "task is", "tasks are")} due tomorrow",
            _ => $"{Plural(n, "task is", "tasks are")} overdue",
        };
        return new CliNotificationInput
        {
            Key = $"tasks.{kind}:bulk:{userId}:{requestId}", Kind = $"tasks.{kind}", Severity = "info", Title = Clip(title, 200), Message = Clip(RefsText(tasks), 2000), Link = "/x/tasks",
            AudienceUsers = [userId],
            Data = new JsonObject { ["kind"] = kind, ["count"] = n, ["refs"] = new JsonArray([.. tasks.Take(20).Select(t => (JsonNode?)JsonValue.Create(t.Ref))]) },
        };
    }

    /// <summary>The key prefix of the digests; the digest of a person and a day is <c>tasks.reminders:&lt;userId&gt;:&lt;day&gt;</c>.</summary>
    public const string RemindersKeyPrefix = "tasks.reminders:";

    public static string ReminderKey(string userId, string day) => $"{RemindersKeyPrefix}{userId}:{day}";

    /// <summary>The daily digest of one person: "2 tasks are due tomorrow, 1 is overdue", linking to My work.</summary>
    public static CliNotificationInput ReminderDigestInput(string userId, string day, IReadOnlyList<NotifyTaskRef> due, IReadOnlyList<NotifyTaskRef> overdue)
    {
        var parts = new List<string>();
        if (due.Count > 0) parts.Add($"{Plural(due.Count, "task is", "tasks are")} due tomorrow");
        if (overdue.Count > 0) parts.Add(due.Count > 0 ? $"{overdue.Count} {(overdue.Count == 1 ? "is" : "are")} overdue" : $"{Plural(overdue.Count, "task is", "tasks are")} overdue");
        var lines = new List<string>();
        if (overdue.Count > 0) lines.Add($"Overdue: {RefsText(overdue)}");
        if (due.Count > 0) lines.Add($"Due tomorrow: {RefsText(due)}");
        return new CliNotificationInput
        {
            Key = ReminderKey(userId, day), Kind = "tasks.reminders", Severity = overdue.Count > 0 ? "warning" : "info", Title = Clip(string.Join(", ", parts), 200),
            Message = Clip(string.Join(". ", lines), 2000), Link = "/x/tasks", AudienceUsers = [userId],
            Data = new JsonObject
            {
                ["day"] = day, ["due"] = due.Count, ["overdue"] = overdue.Count,
                ["refs"] = new JsonArray([.. overdue.Concat(due).Take(20).Select(t => (JsonNode?)JsonValue.Create(t.Ref))]),
            },
        };
    }
}

/// <summary>Plans what <see cref="TasksNotifications.Plan"/> says for the people who can see the project when it is sent, and sends it, each notification in its own guard.</summary>
public sealed class TasksNotifier(Func<ICliNotifications?> notifications, Func<Task<IReadOnlyList<DirectoryUser>>> users, Func<IReadOnlyDictionary<string, bool>> settings, ILogger? logger = null)
{
    public bool Available => notifications() != null;

    /// <summary>Whether the plugin sends this kind (its setting).</summary>
    public bool Enabled(string kind) => !settings().TryGetValue(kind, out var on) || on;

    /// <summary>The accounts by id (read once for many plans).</summary>
    public async Task<Dictionary<string, DirectoryUser>> DirectoryAsync() => (await users()).GroupBy(u => u.Id).ToDictionary(g => g.Key, g => g.First());

    /// <summary>Who is told what, as of now: the actor and the accounts that cannot see the project (a disabled one, one without <c>tasks:use</c>) are left out.</summary>
    public async Task<List<NotifyTarget>> PlanAsync(bool isPrivate, IReadOnlyList<MemberRecord> members, NotifySituation @base, IReadOnlyDictionary<string, DirectoryUser>? knownUsers = null)
    {
        var named = NotifyKinds.All.SelectMany(k => @base.Named(k) ?? []).ToList();
        if (named.Count == 0) return [];
        var known = knownUsers ?? await DirectoryAsync();
        var visible = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool CanSee(string id)
        {
            if (!visible.TryGetValue(id, out var v))
            {
                v = known.TryGetValue(id, out var user) && !user.Disabled
                    && TasksRules.CanSeeProject(isPrivate, members, new AccessSubject(user.Id, user.Groups, user.Holds(TasksNames.Use), user.Holds(TasksNames.Admin)));
                visible[id] = v;
            }
            return v;
        }
        return TasksNotifications.Plan(new NotifySituation
        {
            ActorId = @base.ActorId, Assigned = @base.Assigned, Mentioned = @base.Mentioned, CommentAudience = @base.CommentAudience, StatusAudience = @base.StatusAudience,
            Due = @base.Due, Overdue = @base.Overdue, CanSee = CanSee, Enabled = Enabled,
        });
    }

    /// <summary>Sends one notification; a failure is logged and never stops the others. True when it was sent.</summary>
    public bool Send(CliNotificationInput input)
    {
        try
        {
            var service = notifications();
            if (service == null) return false;
            service.Notify(input);
            return true;
        }
        catch (Exception err)
        {
            logger?.LogWarning("tasks: notifying {Key}: {Message}", input.Key, err.Message);
            return false;
        }
    }

    /// <summary>Plans and sends the notifications of one write; each in its own guard. Returns the targets told; a failure is logged, never thrown.</summary>
    public async Task<List<NotifyTarget>> DeliverAsync(bool isPrivate, IReadOnlyList<MemberRecord> members, NotifySituation @base, NotifyContent content, string token)
    {
        var told = new List<NotifyTarget>();
        try
        {
            if (!Available) return told;
            foreach (var t in await PlanAsync(isPrivate, members, @base))
                if (Send(TasksNotifications.Input(t.Kind, t.UserId, content, token))) told.Add(t);
        }
        catch (Exception err)
        {
            logger?.LogWarning("tasks: notifying: {Message}", err.Message);
        }
        return told;
    }
}

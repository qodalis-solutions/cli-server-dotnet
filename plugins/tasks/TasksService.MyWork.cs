using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Tasks;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>What the daily reminders did.</summary>
public sealed record ReminderResult(int Checked, int Due, int Overdue, int Notified, bool Skipped);

public sealed partial class TasksService
{
    private static JsonObject ItemView(MyWorkItem i) => new()
    {
        ["kind"] = i.Kind, ["id"] = i.Id, ["title"] = i.Title, ["subtitle"] = i.Subtitle, ["url"] = i.Url, ["dueAt"] = i.DueAt, ["priority"] = i.Priority, ["state"] = i.State, ["source"] = i.Source, ["createdAt"] = i.CreatedAt,
    };

    public async Task<JsonObject> MyWorkListAsync(TasksCaller caller, IReadOnlyDictionary<string, string?>? query = null)
    {
        query ??= new Dictionary<string, string?>();
        var access = await AccessAsync(caller);
        var paging = TasksPageRequest.Of(query);
        var kind = Param(query, "kind");
        if (kind != null && !MyWorkKinds.All.Contains(kind) && !MyWork.Kinds().Contains(kind))
            throw TasksException.InvalidField("kind", $"kind must be one of {string.Join(", ", MyWorkKinds.All.Concat(MyWork.Kinds()))}");
        var q = MyWorkQueryOf(access, paging.Skip + paging.Size);
        var rows = new List<MyWorkRow>();
        foreach (var k in kind == null ? MyWorkKinds.All : MyWorkKinds.All.Where(x => x == kind)) rows.AddRange(await _store.MyWorkAsync(k, q));
        var taskItems = await TaskItemsAsync(rows);
        var counts = access.UserId != null ? await _store.MyWorkCountsAsync(q) : MyWorkKinds.All.ToDictionary(k => k, _ => 0);
        var provided = await MyWork.CollectAsync(caller, kind, q.Limit);
        var items = taskItems.Concat(provided.Items).ToList();
        items.Sort(CompareItems);
        var totals = new Dictionary<string, int>();
        foreach (var (k, v) in counts) totals[k] = v;
        foreach (var (k, v) in provided.Totals) totals[k] = v;
        var wanted = kind == null ? totals.Keys.ToList() : [kind];
        var totalsJson = new JsonObject();
        foreach (var (k, v) in totals) totalsJson[k] = v;
        return new JsonObject
        {
            ["total"] = wanted.Sum(k => totals.GetValueOrDefault(k)),
            ["totals"] = totalsJson,
            ["unavailable"] = ArrayOf(provided.Unavailable.Select(s => (JsonNode?)JsonValue.Create(s))),
            ["items"] = ArrayOf(items.Skip(paging.Skip).Take(paging.Size).Select(i => (JsonNode?)ItemView(i))),
        };
    }

    /// <summary>Drops the cached My work counts of one person (their mentions were read).</summary>
    private async Task DropCountsAsync(string userId)
    {
        if (Cache == null) return;
        try
        {
            await Cache.DeleteByTagAsync($"mywork:{userId}");
        }
        catch (Exception err)
        {
            _options.Logger?.LogWarning("tasks: dropping cached counts: {Message}", err.Message);
        }
    }

    /// <summary>
    /// The number of things waiting on the caller, for a menu badge: counts only, per kind (<c>assigned</c>, <c>due</c>, <c>mentioned</c>, <c>watching</c> and the kinds of
    /// the providers), and <c>total</c>, what is waiting on them: assigned, mentioned and every provider's kinds (<c>due</c> is a part of <c>assigned</c> and
    /// <c>watching</c> is only for information). Cached for 10 seconds per person (also per administrator: the key holds the asking account); any task write and the
    /// person's own reading of mentions drop it, so it follows what they do at once.
    /// </summary>
    public async Task<JsonObject> MyWorkCountAsync(TasksCaller caller)
    {
        var access = await AccessAsync(caller);
        // The day is not cached: it must not be yesterday's after midnight
        JsonObject WithDay(JsonObject counts)
        {
            var own = (JsonObject)counts.DeepClone();
            own["timeZone"] = TimeZone;
            own["today"] = TasksWhen.BoundsOf(Now, TimeZone).Today;
            return own;
        }
        async Task<JsonObject> Run()
        {
            var q = MyWorkQueryOf(access, 0);
            var own = access.UserId != null ? await _store.MyWorkCountsAsync(q) : MyWorkKinds.All.ToDictionary(k => k, _ => 0);
            var provided = await MyWork.CountsAsync(caller);
            var totals = new JsonObject();
            foreach (var (k, v) in own) totals[k] = v;
            foreach (var (k, v) in provided.Totals) totals[k] = v;
            var waiting = own["assigned"] + own["mentioned"] + provided.Totals.Values.Sum();
            return new JsonObject { ["total"] = waiting, ["totals"] = totals, ["unavailable"] = ArrayOf(provided.Unavailable.Select(s => (JsonNode?)JsonValue.Create(s))) };
        }
        if (Cache == null) return WithDay(await Run());
        return WithDay(await Cache.GetOrCreateAsync($"mywork-count:{access.Identity}", Run, new QdCacheOptions { Ttl = ListCacheSeconds, Tags = ["lists", "mywork", .. access.UserId != null ? [$"mywork:{access.UserId}"] : Array.Empty<string>()] }));
    }

    /// <summary>
    /// Marks the caller's unread mentions read: <c>{ refs: [&lt;task ref or id&gt;, ...] }</c> (<c>ids</c> is the same list under its old name) or <c>{ all: true }</c>
    /// (<c>{ ids: 'all' }</c> too). A task the caller cannot see is skipped. Answers <c>marked</c>, the number of the caller's mentions that changed, and the unread count now.
    /// This is the only way mentions become read.
    /// </summary>
    public async Task<JsonObject> MarkMentionsReadAsync(TasksCaller caller, JsonNode? input)
    {
        var access = await AccessAsync(caller);
        var body = BodyOf(input);
        var listNode = Present(body, "refs") ? body["refs"] : body["ids"];
        var all = AsBool(body["all"]) == true || AsString(listNode) == "all";
        var list = listNode is JsonArray arr ? StringList(arr) : null;
        if (!all && (list == null || list.Count == 0)) throw TasksException.InvalidField("refs", "refs must be a list of task refs, or { all: true }");
        if (!all && list!.Count > TasksLimits.BulkRefs) throw TasksException.InvalidField("refs", $"refs has at most {TasksLimits.BulkRefs} tasks");
        if (access.UserId == null) throw TasksException.InvalidRequest("only a signed-in account has mentions");
        var now = Stamp();
        var marked = 0;
        if (all) marked = await _store.MarkMentionsReadAsync(access.UserId, access.Scope, now);
        else
        {
            var ids = new List<string>();
            foreach (var reference in Unique(list!))
            {
                try
                {
                    ids.Add((await TaskAsync(access, reference, "viewer")).Task.Id);
                }
                catch (TasksException)
                {
                    // a task the caller cannot see is skipped
                }
            }
            if (ids.Count > 0) marked = await _store.MarkMentionsReadAsync(access.UserId, access.Scope, now, ids);
        }
        await DropCountsAsync(access.UserId);
        // Nothing changed: nothing to tell the person's other windows
        if (marked > 0 && _bus != null)
        {
            try
            {
                await _bus.PublishAsync("task:mentions-read", new Dictionary<string, object?> { ["actor"] = new Dictionary<string, object?> { ["id"] = access.ActorId, ["name"] = access.ActorName }, ["marked"] = marked },
                    Qodalis.Server.Abstractions.Events.QdEventAudience.Users([access.UserId]));
            }
            catch (Exception err)
            {
                _options.Logger?.LogWarning("tasks: publishing task:mentions-read: {Message}", err.Message);
            }
        }
        var counts = await _store.MyWorkCountsAsync(MyWorkQueryOf(access, 0));
        return new JsonObject { ["marked"] = marked, ["mentioned"] = counts["mentioned"] };
    }

    // ------------------------------------------------------------------ the daily reminders

    /// <summary>
    /// The daily reminders (spec section 17): each person gets one digest, "2 tasks are due tomorrow, 1 is overdue" (key <c>tasks.reminders:&lt;user&gt;:&lt;day&gt;</c>,
    /// linking to My work), made of the open tasks they are assigned that are due tomorrow and those that became overdue in the last 7 days ("tomorrow" and "today" are
    /// days of the tasks time zone). Only people who can see the project now, are enabled and hold <c>tasks:use</c> are told, and only for the kinds that are on. The digest
    /// of an earlier day is resolved, and so is the one of a person with nothing left to say. Runs once per day per deployment: the copy of the server that inserts the
    /// day into the reminder runs does the work, the others skip it. Without the notifications service or the users plugin nobody is told.
    /// </summary>
    public async Task<ReminderResult> SendDueRemindersAsync()
    {
        var result = new ReminderResult(0, 0, 0, 0, false);
        if (!_notifier.Available) return result;
        var kinds = new[] { "due", "overdue" }.Where(k => _notifier.Enabled(k)).ToList();
        if (kinds.Count == 0) return result;
        var now = Now;
        var w = TasksWhen.ReminderWindowsOf(now, TimeZone);
        if (!await _store.ClaimReminderRunAsync(w.Today, now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture))) return result with { Skipped = true };
        try
        {
            await _store.PruneReminderRunsAsync(now.AddDays(-ReminderRunsDays).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception err)
        {
            _options.Logger?.LogWarning("tasks: removing old reminder runs: {Message}", err.Message);
        }
        var users = await _notifier.DirectoryAsync();
        var bounds = TasksWhen.BoundsOf(now, TimeZone);
        var projects = new Dictionary<string, (ProjectRecord Project, IReadOnlyList<MemberRecord> Members)?>();
        var digests = new Dictionary<string, (List<NotifyTaskRef> Due, List<NotifyTaskRef> Overdue)>(StringComparer.Ordinal);
        var order = new List<string>();
        int checkedCount = 0, dueCount = 0, overdueCount = 0;
        foreach (var (kind, from, to) in new[] { ("due", w.StartOfTomorrow, w.StartOfDayAfter), ("overdue", w.OverdueFrom, w.StartOfToday) })
        {
            if (!kinds.Contains(kind)) continue;
            for (var page = 1; ; page++)
            {
                var found = await _store.ListTasksAsync(new TaskQuery
                {
                    Scope = AccessScope.Everyone, Category = "open", DueFrom = from, DueTo = to, Sort = new TasksSortSpec("due", false), Paging = new TasksPageRequest(page, 100),
                    StartOfToday = bounds.StartOfToday, EndOfToday = bounds.EndOfToday, EndOfWeek = bounds.EndOfWeek,
                });
                foreach (var row in found.Items)
                {
                    var t = row.Task;
                    checkedCount++;
                    if (t.DueAt == null || TasksWhen.ReminderKind(t.DueAt, w) != kind || t.Assignees.Count == 0) continue;
                    if (!projects.ContainsKey(t.ProjectId))
                    {
                        var project = await _store.GetProjectByIdAsync(t.ProjectId);
                        projects[t.ProjectId] = project != null && project.ArchivedAt == null ? (project, await _store.GetMembersAsync(project.Id)) : null;
                    }
                    if (projects[t.ProjectId] is not { } known) continue;
                    if (kind == "due") dueCount++; else overdueCount++;
                    var taskRef = new NotifyTaskRef(TasksRules.FormatRef(known.Project.Key, t.Number), t.Id, t.Title);
                    var situation = new NotifySituation { Due = kind == "due" ? t.Assignees : null, Overdue = kind == "overdue" ? t.Assignees : null };
                    foreach (var target in await _notifier.PlanAsync(known.Project.Private, known.Members, situation, users))
                    {
                        if (!digests.TryGetValue(target.UserId, out var digest))
                        {
                            digests[target.UserId] = digest = ([], []);
                            order.Add(target.UserId);
                        }
                        (kind == "due" ? digest.Due : digest.Overdue).Add(taskRef);
                    }
                }
                if (page * 100 >= found.Total) break;
            }
        }
        var kept = new List<string>();
        var notified = 0;
        foreach (var userId in order)
        {
            var digest = digests[userId];
            if (_notifier.Send(TasksNotifications.ReminderDigestInput(userId, w.Today, digest.Due, digest.Overdue)))
            {
                kept.Add(TasksNotifications.ReminderKey(userId, w.Today));
                notified++;
            }
        }
        try
        {
            _options.Notifications?.Invoke()?.ResolveMissing(TasksNotifications.RemindersKeyPrefix, kept);
        }
        catch (Exception err)
        {
            _options.Logger?.LogWarning("tasks: withdrawing old reminders: {Message}", err.Message);
        }
        return new ReminderResult(checkedCount, dueCount, overdueCount, notified, false);
    }

    private async Task<List<MyWorkItem>> TaskItemsAsync(IReadOnlyList<MyWorkRow> rows)
    {
        if (rows.Count == 0) return [];
        var views = await TaskViewsAsync([.. rows.Select(r => r.Task)]);
        var projects = (await _store.GetProjectsAsync(Unique(rows.Select(r => r.Task.Task.ProjectId)))).ToDictionary(p => p.Id, p => p.Name);
        var output = new List<MyWorkItem>();
        for (var i = 0; i < rows.Count; i++)
        {
            var v = (JsonObject)views[i]!;
            var reference = v["ref"]!.GetValue<string>();
            output.Add(new MyWorkItem(rows[i].Kind, reference, v["title"]!.GetValue<string>(), $"{reference} · {projects.GetValueOrDefault(v["projectId"]!.GetValue<string>(), v["projectKey"]!.GetValue<string>())}",
                $"/x/tasks?task={reference}", v["dueAt"]?.GetValue<string>(), v["priority"]!.GetValue<string>(), v["status"]!["name"]!.GetValue<string>(), "tasks", rows[i].At ?? v["createdAt"]!.GetValue<string>()));
        }
        return output;
    }

    /// <summary>The order of My work: the most urgent first, then the newest, then by kind and id.</summary>
    public static int CompareItems(MyWorkItem a, MyWorkItem b)
    {
        var w = TasksKinds.PriorityWeight(b.Priority).CompareTo(TasksKinds.PriorityWeight(a.Priority));
        if (w != 0) return w;
        if (a.CreatedAt != b.CreatedAt) return string.CompareOrdinal(a.CreatedAt, b.CreatedAt) < 0 ? 1 : -1;
        if (a.Kind != b.Kind) return string.CompareOrdinal(a.Kind, b.Kind) < 0 ? -1 : 1;
        return Math.Sign(string.CompareOrdinal(a.Id, b.Id));
    }
}

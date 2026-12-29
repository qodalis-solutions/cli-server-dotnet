using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Expressions;
using Qodalis.Server.Parameters;
using Qodalis.Server.Security;
using ParameterList = Qodalis.Server.Parameters.Parameters;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>What <see cref="FlowTasksService"/> needs.</summary>
public sealed class FlowTasksServiceOptions
{
    public required IFlowsStore Store { get; init; }

    /// <summary>Resumes the run that waits for the task (<see cref="FlowsService.SignalAsync"/>).</summary>
    public required Func<string, string, int, FlowSignalResult, CancellationToken, Task<bool>> Signal { get; init; }

    public required IQdEventBus EventBus { get; init; }
    public Func<AuditEntry, CancellationToken, Task>? Audit { get; init; }
    public Func<IQdNotifications?>? Notifications { get; init; }

    /// <summary>The accounts' groups and people (the users plugin's <see cref="IFlowTaskDirectory"/>); null: only a permission actor matches.</summary>
    public Func<IFlowTaskDirectory?>? Directory { get; init; }

    public ILogger? Logger { get; init; }
    public TimeProvider? TimeProvider { get; init; }
}

/// <summary>
/// Tasks for people (contract section 7c): the step <c>human.task</c> creates one and the run waits for a signal; a person who matches the actors claims and
/// completes it, which signals the run with the outcome as its port.
/// </summary>
public sealed class FlowTasksService : IAsyncDisposable
{
    public const string Permission = FlowTasks.Permission;
    private const string Admin = FlowsPermissions.Admin;
    public static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(30);

    private readonly FlowTasksServiceOptions _options;
    private readonly IFlowsStore _store;
    private readonly IQdEventBus _bus;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Task, byte> _background = new();
    private ITimer? _timer;
    private int _sweeping;

    public FlowTasksService(FlowTasksServiceOptions options)
    {
        _options = options;
        _store = options.Store;
        _bus = options.EventBus.ForSource(FlowsEvents.Source)!;
        _time = options.TimeProvider ?? TimeProvider.System;
    }

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Starts the sweep: expiry and reminders (every 30 seconds by default; <see cref="TimeSpan.Zero"/> starts none).</summary>
    public void Start(TimeSpan? every = null)
    {
        var period = every ?? SweepEvery;
        if (period <= TimeSpan.Zero || _timer != null) return;
        _timer = _time.CreateTimer(_ =>
        {
            // One sweep at a time; a tick that finds one running is skipped
            if (Interlocked.CompareExchange(ref _sweeping, 1, 0) != 0) return;
            Track(Task.Run(async () =>
            {
                try
                {
                    await SweepAsync();
                }
                catch (Exception ex)
                {
                    _options.Logger?.LogWarning("flows: sweeping tasks: {Message}", ex.Message);
                }
                finally
                {
                    Volatile.Write(ref _sweeping, 0);
                }
            }));
        }, null, period, period);
    }

    public async ValueTask DisposeAsync()
    {
        if (_timer != null) await _timer.DisposeAsync();
        _timer = null;
        await Task.WhenAll(_background.Keys.ToArray());
    }

    private void Track(Task task)
    {
        _background[task] = 0;
        task.ContinueWith(t => _background.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // ------------------------------------------------------------------ helpers

    private string Now() => FlowTime.Iso(_time.GetUtcNow());

    private static void Require(QdPrincipal caller, string permission)
    {
        if (!caller.Can(permission)) throw FlowsException.Forbidden(permission);
    }

    private static FlowTaskPerson Who(QdPrincipal caller)
    {
        var id = string.IsNullOrEmpty(caller.UserId) ? "system" : caller.UserId;
        return new FlowTaskPerson(id, string.IsNullOrEmpty(caller.UserName) ? id : caller.UserName);
    }

    private IFlowTaskDirectory? Directory => _options.Directory?.Invoke();

    private async Task<IReadOnlyList<string>> GroupsOfAsync(QdPrincipal caller, CancellationToken ct)
    {
        var directory = Directory;
        if (directory == null || string.IsNullOrEmpty(caller.UserId) || caller.UserId == "system") return [];
        try
        {
            return await directory.GroupsOfAsync(caller.UserId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _options.Logger?.LogWarning("flows: groups of {User}: {Message}", caller.UserId, ex.Message);
            return [];
        }
    }

    /// <summary>What the caller is as an actor: id, name, groups and permissions (the system holds every permission).</summary>
    private async Task<FlowActorCandidate> CandidateAsync(QdPrincipal caller, CancellationToken ct)
    {
        var who = Who(caller);
        return new FlowActorCandidate(who.Id, who.Name, await GroupsOfAsync(caller, ct), caller.Permissions);
    }

    private async Task<FlowTaskMine> MineOfAsync(QdPrincipal caller, CancellationToken ct)
    {
        var c = await CandidateAsync(caller, ct);
        var keys = new List<FlowActorKey> { new("user", c.UserId!.ToLowerInvariant()) };
        if (!string.Equals(c.UserName, c.UserId, StringComparison.OrdinalIgnoreCase)) keys.Add(new("user", c.UserName!.ToLowerInvariant()));
        keys.AddRange(c.Groups!.Select(g => new FlowActorKey("group", g.ToLowerInvariant())));
        foreach (var p in await _store.OpenTaskPermissionsAsync(ct))
            if (QdPermissionMatcher.HasPermission(c.Permissions, p)) keys.Add(new("permission", p));
        return new FlowTaskMine(c.UserId!, keys);
    }

    /// <summary>Whether the caller is one of the actors (also used for who may start a flow).</summary>
    public async Task<bool> MatchesAsync(QdPrincipal caller, FlowActors actors, CancellationToken ct = default) =>
        FlowActorRules.Match(actors, await CandidateAsync(caller, ct));

    private async Task<bool> CanActAsync(QdPrincipal caller, FlowTaskRecord task, CancellationToken ct)
    {
        if (task.ClaimedBy?.Id == Who(caller).Id) return true;
        return FlowActorRules.Match(task.Actors, await CandidateAsync(caller, ct));
    }

    private async Task AuditAsync(string evt, QdPrincipal caller, FlowTaskRecord task, string details, Dictionary<string, object?>? properties, CancellationToken ct)
    {
        if (_options.Audit == null) return;
        try
        {
            var name = Who(caller).Name;
            var all = new Dictionary<string, object?> { ["taskId"] = task.Id, ["runId"] = task.RunId, ["flow"] = task.FlowName };
            if (properties != null) foreach (var (k, v) in properties) all[k] = v;
            await _options.Audit(new AuditEntry
            {
                Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(), Event = evt, Username = name, UserId = caller.UserId, Actor = name, ActorId = caller.UserId,
                Target = $"task:{task.Id}", Details = details, Properties = all,
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _options.Logger?.LogWarning("flows: audit failed: {Message}", ex.Message);
        }
    }

    private Task EmitAsync(string type, FlowTaskRecord task, Dictionary<string, object?>? extra, CancellationToken ct)
    {
        var data = new Dictionary<string, object?>
        {
            ["taskId"] = task.Id, ["runId"] = task.RunId, ["flowId"] = task.FlowId, ["flowName"] = task.FlowName, ["nodeId"] = task.NodeId, ["title"] = task.Title,
        };
        if (extra != null) foreach (var (k, v) in extra) data[k] = v;
        return _bus.PublishAsync(type, data, QdEventAudience.WithPermission(Permission), ct);
    }

    private static string NotificationKey(string id) => $"flows:task:{id}";

    private static string PermissionKey(string id) => $"flows:task:{id}:permission";

    private static string Cut(string text, int max) => text.Length > max ? text[..max] : text;

    /// <summary>
    /// One notification for the people the actors name: the users and the members of the groups (resolved now) see it, nobody else; a second one, by the
    /// permission, for a permission actor. Without a directory that can resolve people, by the permission of tasks.
    /// </summary>
    private async Task TellAsync(FlowTaskRecord task, bool reminder, CancellationToken ct)
    {
        var notifications = _options.Notifications?.Invoke();
        if (notifications == null) return;
        try
        {
            QdNotificationInput Base(string key, string permission, IReadOnlyList<string>? audience = null) => new()
            {
                Key = key, Kind = "flows.task", Severity = reminder ? QdNotificationSeverities.Warning : QdNotificationSeverities.Info,
                Title = Cut($"{(reminder ? "Reminder: " : "")}{task.Title}", 200), Message = Cut(task.Description ?? $"A task of the flow {task.FlowName} waits for you.", 2000),
                Link = $"/x/{FlowsConsolePage.Module.Id}/tasks/{task.Id}", RequiredPermission = permission, AudienceUsers = audience,
                Data = new JsonObject { ["taskId"] = task.Id, ["runId"] = task.RunId, ["flow"] = task.FlowName },
            };
            var users = task.Actors.Users ?? [];
            var groups = task.Actors.Groups ?? [];
            var directory = Directory;
            if (directory == null)
            {
                notifications.Notify(Base(NotificationKey(task.Id), task.Actors.Permission ?? Permission));
                return;
            }
            if (users.Count > 0 || groups.Count > 0)
            {
                var ids = await directory.ResolvePeopleAsync(users, groups, ct);
                // A task for people who cannot be found is seen by nobody in the notifications; the task list still has it
                if (ids.Count > 0) notifications.Notify(Base(NotificationKey(task.Id), Permission, ids));
                else notifications.Resolve(NotificationKey(task.Id));
            }
            else notifications.Resolve(NotificationKey(task.Id));
            if (!string.IsNullOrEmpty(task.Actors.Permission)) notifications.Notify(Base(PermissionKey(task.Id), task.Actors.Permission));
            else notifications.Resolve(PermissionKey(task.Id));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _options.Logger?.LogWarning("flows: notifying task {Task}: {Message}", task.Id, ex.Message);
        }
    }

    private void Untell(FlowTaskRecord task)
    {
        try
        {
            var notifications = _options.Notifications?.Invoke();
            notifications?.Resolve(NotificationKey(task.Id));
            notifications?.Resolve(PermissionKey(task.Id));
        }
        catch (Exception)
        {
            // a notification nobody sees is not a failure
        }
    }

    // ------------------------------------------------------------------ the step

    private static string? Text(JsonNode? value, int max) => FlowExpression.IsString(value, out var text) && text.Length > 0 ? Cut(text, max) : null;

    /// <summary>Creates the task of a <c>human.task</c> step, once per visit (a resumed run finds the one it made).</summary>
    public async Task<FlowTaskRecord> CreateForStepAsync(FlowStepContext ctx, CancellationToken ct = default)
    {
        var visit = ctx.Visit > 0 ? ctx.Visit : 1;
        if (await _store.GetTaskByVisitAsync(ctx.RunId, ctx.NodeId, visit, ct) is { } existing) return existing;
        var c = ctx.Config;
        List<string> Names(JsonNode? list) => list is JsonArray a ? [.. a.Select(x => FlowExpression.IsString(x, out var s) ? s : FlowExpression.ToText(x)).Where(x => x.Trim() != "")] : [];
        var actors = new FlowActors();
        if (c["actors"] is JsonObject given)
        {
            var users = Names(given["users"]);
            var groups = Names(given["groups"]);
            actors = new FlowActors
            {
                Users = users.Count > 0 ? users : null, Groups = groups.Count > 0 ? groups : null,
                Permission = FlowExpression.IsString(given["permission"], out var permission) && permission.Trim() != "" ? permission.Trim() : null,
            };
        }
        var problems = FlowActorRules.Validate(actors.ToJson(), "actors");
        if (problems.Count > 0 || actors.IsEmpty)
            throw new FlowStepException("invalid_actors", problems.FirstOrDefault()?.Message ?? "the task has nobody to act: its actors rendered to nothing");
        var now = ctx.Now();
        var due = FlowExpression.IsString(c["due"], out var dueText) && dueText.Length > 0 ? FlowModel.ParseDuration(dueText) : null;
        var remind = FlowExpression.IsString(c["remind"], out var remindText) && remindText.Length > 0 ? FlowModel.ParseDuration(remindText) : null;
        var task = new FlowTaskRecord
        {
            Id = Guid.NewGuid().ToString(), RunId = ctx.RunId, FlowId = ctx.Flow.Id, FlowName = ctx.Flow.Name, NodeId = ctx.NodeId, Visit = visit,
            Title = Text(c["title"], 200) ?? "A task", Description = Text(c["description"], 2000),
            Form = c["form"] is JsonArray form ? (JsonArray)form.DeepClone() : [], Outcomes = FlowTasks.OutcomesOf(c), Actors = actors, Status = FlowTaskStatuses.Open,
            DueAt = due != null ? FlowTime.Iso(now.AddMilliseconds(due.Value)) : null,
            RemindAt = remind != null && (due == null || remind < due) ? FlowTime.Iso(now.AddMilliseconds(remind.Value)) : null,
            CreatedAt = FlowTime.Iso(now),
        };
        if (!await _store.InsertTaskAsync(task, ct)) return await _store.GetTaskByVisitAsync(ctx.RunId, ctx.NodeId, visit, ct) ?? task;
        // The run may have ended while the step made its task (the end closed the tasks it found, this one was not there yet): close it at once, with no notification
        if (await HasEndedAsync(ctx.RunId)) return await CloseLateAsync(task, false);
        await TellAsync(task, false, ct);
        await EmitAsync("flow:task-created", task, new() { ["actors"] = task.Actors.ToJson(), ["dueAt"] = task.DueAt }, ct);
        // ... or while it was being told: the end's Untell may have come before the notification
        if (await HasEndedAsync(ctx.RunId)) return await CloseLateAsync(task, true);
        return task;
    }

    private async Task<bool> HasEndedAsync(string runId)
    {
        var run = await _store.GetRunAsync(runId, CancellationToken.None);
        return run == null || FlowRunStatuses.Finished.Contains(run.Status);
    }

    private async Task<FlowTaskRecord> CloseLateAsync(FlowTaskRecord task, bool told)
    {
        var at = Now();
        if (!await _store.CloseTaskAsync(task.Id, FlowTaskStatuses.Cancelled, at, CancellationToken.None)) return await _store.GetTaskAsync(task.Id, CancellationToken.None) ?? task;
        Untell(task);
        var closed = task with { Status = FlowTaskStatuses.Cancelled, CompletedAt = at, RemindAt = null };
        if (told) await EmitAsync("flow:task-cancelled", closed, new() { ["reason"] = "run_ended" }, CancellationToken.None);
        return closed;
    }

    // ------------------------------------------------------------------ the API

    private static List<string> Statuses(string? raw)
    {
        var statuses = (string.IsNullOrEmpty(raw) ? "open" : raw).Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        foreach (var s in statuses)
            if (!FlowTaskStatuses.All.Contains(s)) throw FlowsException.InvalidField("status", "status must be open, completed, cancelled or expired");
        return statuses;
    }

    public async Task<FlowPage<FlowTaskRecord>> ListAsync(QdPrincipal caller, FlowQuery? query = null, CancellationToken ct = default)
    {
        Require(caller, Permission);
        query ??= new FlowQuery();
        var all = query.Scope == "all";
        if (all) Require(caller, Admin);
        var statuses = Statuses(query.Status);
        var paging = FlowsService.Paging(query);
        return await _store.ListTasksAsync(new FlowTaskQuery
        {
            Status = statuses, Flow = string.IsNullOrEmpty(query.Flow) ? null : query.Flow, Run = string.IsNullOrEmpty(query.Run) ? null : query.Run,
            Now = Now(), Mine = all ? null : await MineOfAsync(caller, ct), Paging = paging,
        }, ct);
    }

    public async Task<FlowTaskCounts> CountAsync(QdPrincipal caller, CancellationToken ct = default)
    {
        Require(caller, Permission);
        return await _store.CountTasksAsync(await MineOfAsync(caller, ct), Now(), ct);
    }

    /// <summary>The open tasks the caller may act on: those nobody else claimed (what My work counts).</summary>
    public async Task<int> CountActableAsync(QdPrincipal caller, CancellationToken ct = default)
    {
        Require(caller, Permission);
        var counted = await _store.CountTasksAsync(await MineOfAsync(caller, ct), Now(), ct);
        return counted.Open - counted.ClaimedByOthers;
    }

    private async Task<FlowTaskRecord> LoadAsync(string id, CancellationToken ct) =>
        await _store.GetTaskAsync(id, ct) ?? throw FlowsException.NotFound("task");

    public async Task<FlowTaskRecord> GetAsync(QdPrincipal caller, string id, CancellationToken ct = default)
    {
        Require(caller, Permission);
        var task = await LoadAsync(id, ct);
        if (!caller.Can(Admin) && !await CanActAsync(caller, task, ct)) throw FlowsException.NotFound("task");
        // A read never writes: an open task past its due time reads as expired (the sweep or an action makes it so in the store)
        return task.Status == FlowTaskStatuses.Open && task.DueAt != null && string.CompareOrdinal(task.DueAt, Now()) <= 0 ? task with { Status = FlowTaskStatuses.Expired } : task;
    }

    /// <summary>An open task whose due time passed is expired first (the worker's transition) and then refused: 409 <c>task_closed</c>, status <c>expired</c>.</summary>
    private async Task OpenOrExpireAsync(FlowTaskRecord task, CancellationToken ct)
    {
        if (task.Status != FlowTaskStatuses.Open) throw FlowsException.TaskClosed(task.Status);
        if (task.DueAt != null && string.CompareOrdinal(task.DueAt, Now()) <= 0)
        {
            await ExpireAsync(task, ct);
            throw FlowsException.TaskClosed(FlowTaskStatuses.Expired);
        }
    }

    private async Task<FlowTaskRecord> ActableAsync(QdPrincipal caller, string id, CancellationToken ct)
    {
        Require(caller, Permission);
        var task = await LoadAsync(id, ct);
        if (!await CanActAsync(caller, task, ct)) throw FlowsException.NotAnActor();
        await OpenOrExpireAsync(task, ct);
        return task;
    }

    public async Task<FlowTaskRecord> ClaimAsync(QdPrincipal caller, string id, CancellationToken ct = default)
    {
        var task = await ActableAsync(caller, id, ct);
        var who = Who(caller);
        if (!await _store.ClaimTaskAsync(id, who, Now(), ct))
        {
            var current = await LoadAsync(id, ct);
            throw current.Status != FlowTaskStatuses.Open ? FlowsException.TaskClosed(current.Status) : FlowsException.TaskClaimed(current.ClaimedBy?.Name ?? "someone");
        }
        var claimed = await LoadAsync(id, ct);
        await AuditAsync("flows.task.claim", caller, task, $"Claimed the task {task.Title}", null, ct);
        await EmitAsync("flow:task-claimed", claimed, new() { ["claimedBy"] = new Dictionary<string, object?> { ["id"] = who.Id, ["name"] = who.Name } }, ct);
        return claimed;
    }

    public async Task<FlowTaskRecord> ReleaseAsync(QdPrincipal caller, string id, CancellationToken ct = default)
    {
        Require(caller, Permission);
        var task = await LoadAsync(id, ct);
        await OpenOrExpireAsync(task, ct);
        var admin = caller.Can(Admin);
        if (!admin && task.ClaimedBy?.Id != Who(caller).Id) throw task.ClaimedBy != null ? FlowsException.TaskClaimed(task.ClaimedBy.Name) : FlowsException.NotAnActor();
        if (!await _store.ReleaseTaskAsync(id, admin ? null : Who(caller).Id, ct)) throw FlowsException.TaskClaimed(task.ClaimedBy?.Name ?? "nobody");
        await AuditAsync("flows.task.release", caller, task, $"Released the task {task.Title}", null, ct);
        return await LoadAsync(id, ct);
    }

    /// <summary>Completes a task with one of its outcomes: <c>{ outcome, values?, comment? }</c> as the API's body (a node, so a wrong type is <c>invalid_input</c>).</summary>
    public async Task<FlowTaskRecord> CompleteAsync(QdPrincipal caller, string id, JsonObject body, CancellationToken ct = default)
    {
        var task = await ActableAsync(caller, id, ct);
        var who = Who(caller);
        if (task.ClaimedBy != null && task.ClaimedBy.Id != who.Id) throw FlowsException.TaskClaimed(task.ClaimedBy.Name);
        var now = Now();
        var outcome = FlowExpression.IsString(body["outcome"], out var o) ? o : "";
        var names = task.Outcomes.Select(x => x is JsonObject obj && FlowExpression.IsString(obj["name"], out var n) ? n : "").ToList();
        if (!names.Contains(outcome)) throw FlowsException.InvalidInput("outcome", $"outcome must be one of {string.Join(", ", names)}");
        JsonObject? values = null;
        if (task.Form.Count > 0 || body["values"] != null)
        {
            try
            {
                values = ParameterList.Check(task.Form, body["values"]);
            }
            catch (ParameterValuesException ex)
            {
                throw FlowsException.InvalidInput(ex.Field.Length > 0 ? $"values.{ex.Field}" : "values", ex.Message);
            }
        }
        if (body["comment"] != null && !FlowExpression.IsString(body["comment"], out _)) throw FlowsException.InvalidInput("comment", "comment must be text");
        var comment = Text(body["comment"], 4000);
        if (!await _store.CompleteTaskAsync(id, who, new FlowTaskAnswer(outcome, values, comment), now, ct))
        {
            var current = await LoadAsync(id, ct);
            throw current.Status != FlowTaskStatuses.Open ? FlowsException.TaskClosed(current.Status) : FlowsException.TaskClaimed(current.ClaimedBy?.Name ?? "someone");
        }
        var done = await LoadAsync(id, ct);
        Untell(done);
        await AuditAsync("flows.task.complete", caller, done, $"Completed the task {done.Title}: {outcome}", new() { ["outcome"] = outcome }, ct);
        var person = new Dictionary<string, object?> { ["id"] = who.Id, ["name"] = who.Name };
        await EmitAsync("flow:task-completed", done, new() { ["outcome"] = outcome, ["completedBy"] = person }, ct);
        var output = new JsonObject
        {
            ["outcome"] = outcome, ["values"] = values?.DeepClone(), ["comment"] = comment, ["completedBy"] = new JsonObject { ["id"] = who.Id, ["name"] = who.Name }, ["completedAt"] = now,
        };
        var delivered = await _options.Signal(task.RunId, task.NodeId, task.Visit, new FlowSignalResult(outcome, output), ct);
        if (!delivered) _options.Logger?.LogInformation("flows: the run {Run} was not waiting for the task {Task} any more", task.RunId, task.Id);
        return done;
    }

    public async Task<FlowTaskRecord> ReassignAsync(QdPrincipal caller, string id, JsonObject body, CancellationToken ct = default)
    {
        Require(caller, Permission);
        Require(caller, Admin);
        var task = await LoadAsync(id, ct);
        await OpenOrExpireAsync(task, ct);
        var given = body["actors"];
        var issues = FlowActorRules.Validate(given, "actors");
        if (issues.Count > 0) throw FlowsException.InvalidInput(issues[0].Field, issues[0].Message);
        var actors = FlowActors.FromJson(given) ?? new FlowActors();
        if (actors.IsEmpty) throw FlowsException.InvalidInput("actors", "name at least one user, group or permission");
        if (!await _store.ReassignTaskAsync(id, actors, ct)) throw FlowsException.TaskClosed("closed");
        var updated = await LoadAsync(id, ct);
        await TellAsync(updated, false, ct);
        await AuditAsync("flows.task.reassign", caller, updated, $"Reassigned the task {updated.Title}", new() { ["actors"] = actors.ToJson() }, ct);
        return updated;
    }

    public async Task<FlowTaskRecord> CancelAsync(QdPrincipal caller, string id, CancellationToken ct = default)
    {
        Require(caller, Permission);
        Require(caller, Admin);
        var task = await LoadAsync(id, ct);
        await OpenOrExpireAsync(task, ct);
        if (!await _store.CloseTaskAsync(id, FlowTaskStatuses.Cancelled, Now(), ct)) throw FlowsException.TaskClosed("closed");
        var closed = await LoadAsync(id, ct);
        Untell(closed);
        await AuditAsync("flows.task.cancel", caller, closed, $"Cancelled the task {closed.Title}", null, ct);
        await EmitAsync("flow:task-cancelled", closed, null, ct);
        // The run that waits for it fails the step: its on_error decides
        await _options.Signal(task.RunId, task.NodeId, task.Visit, new FlowSignalResult(Error: new FlowStepErrorInfo("task_cancelled", $"the task {task.Title} was cancelled")), ct);
        return closed;
    }

    // ------------------------------------------------------------------ the sweep and the end of runs

    private async Task ExpireAsync(FlowTaskRecord task, CancellationToken ct)
    {
        if (!await _store.CloseTaskAsync(task.Id, FlowTaskStatuses.Expired, Now(), ct)) return;
        Untell(task);
        await EmitAsync("flow:task-expired", task, new() { ["dueAt"] = task.DueAt }, ct);
        // The run leaves by `timeout` on its own clock; nothing to signal
    }

    /// <summary>Expires the tasks whose due time passed and sends the reminders that are due.</summary>
    public async Task<(int Expired, int Reminded)> SweepAsync(CancellationToken ct = default)
    {
        var now = Now();
        var due = await _store.DueTasksAsync(now, 100, ct);
        foreach (var task in due) await ExpireAsync(task, ct);
        var remind = await _store.RemindableTasksAsync(now, 100, ct);
        foreach (var task in remind)
        {
            await TellAsync(task, true, ct);
            await _store.ClearRemindAsync(task.Id, ct);
        }
        return (due.Count, remind.Count);
    }

    /// <summary>A run ended (completed, failed, cancelled, timed out): its open tasks are cancelled. The engine calls it without waiting; <see cref="DisposeAsync"/> waits for it.</summary>
    public void RunEnded(string runId) => Track(Task.Run(async () =>
    {
        try
        {
            await CancelForRunAsync(runId);
        }
        catch (Exception ex)
        {
            _options.Logger?.LogWarning("flows: closing the tasks of run {Run}: {Message}", runId, ex.Message);
        }
    }));

    /// <summary>The run is about to end: its open tasks are cancelled, awaited (the engine does it before the final save). Failures are logged, not thrown.</summary>
    public async Task RunEndedAsync(string runId)
    {
        try
        {
            await CancelForRunAsync(runId);
        }
        catch (Exception ex)
        {
            _options.Logger?.LogWarning("flows: closing the tasks of run {Run}: {Message}", runId, ex.Message);
        }
    }

    public async Task<int> CancelForRunAsync(string runId, CancellationToken ct = default)
    {
        // A task whose due time passed ended by expiring, not by the run's end
        await SweepAsync(ct);
        var closed = await _store.CloseTasksOfRunAsync(runId, Now(), ct);
        foreach (var task in closed)
        {
            Untell(task);
            await EmitAsync("flow:task-cancelled", task, new() { ["reason"] = "run_ended" }, ct);
        }
        return closed.Count;
    }
}

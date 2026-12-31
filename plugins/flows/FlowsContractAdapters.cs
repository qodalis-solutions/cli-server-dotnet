using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Tasks;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>What the tasks plugin asks of flows (<see cref="IFlowsNames"/>): the names of flows and the end of the waits of a flow that lost its place in a project.</summary>
internal sealed class FlowsNamesAdapter(FlowsService service) : IFlowsNames
{
    public Task<IReadOnlyDictionary<string, string>> NamesAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default) => service.FlowNamesAsync(ids, cancellationToken);

    public Task WhenReadyAsync(CancellationToken cancellationToken = default) => service.ReadyAsync(cancellationToken);

    public Task<int> FailEventWaitsAsync(string flowId, string stepType, FlowStepErrorInfo error, Func<FlowWaitInfo, bool>? filter = null, CancellationToken cancellationToken = default) =>
        service.FailEventWaitsAsync(flowId, stepType, error, filter, cancellationToken);
}

/// <summary>What a plugin asks of flows about the flows of its things (<see cref="IFlowsScopes"/>): disabling the flows of a scope.</summary>
internal sealed class FlowsScopesAdapter(FlowsService service) : IFlowsScopes
{
    public Task<int> DisableScopeAsync(string plugin, string id, string by, CancellationToken cancellationToken = default) => service.DisableScopeAsync(new FlowScope(plugin, id), by, cancellationToken);

    public async Task<(string Plugin, string Id)?> ScopeOfAsync(string flowIdOrName, int version = 0, CancellationToken cancellationToken = default)
    {
        var scope = await service.ScopeOfAsync(flowIdOrName, version, cancellationToken);
        return scope == null ? null : (scope.Plugin, scope.Id);
    }

    public async Task<System.Text.Json.Nodes.JsonObject?> ListScopeAsync(string plugin, string id, string? userId, string? userName, Func<string, bool> can, int page, int size, CancellationToken cancellationToken = default)
    {
        // the caller as a principal that holds flows:read only when the caller does (the list asks for nothing else)
        var caller = new QdPrincipal(userId ?? "system", userName ?? userId ?? "system", can(FlowsPermissions.Read) ? [FlowsPermissions.Read] : []);
        var result = await service.ListAsync(caller, new FlowQuery { Page = page.ToString(System.Globalization.CultureInfo.InvariantCulture), Size = size.ToString(System.Globalization.CultureInfo.InvariantCulture), Scope = $"{plugin}:{id}" }, cancellationToken);
        var items = new System.Text.Json.Nodes.JsonArray();
        foreach (var f in result.Items)
            items.Add(new System.Text.Json.Nodes.JsonObject { ["name"] = f.Name, ["title"] = f.Title, ["enabled"] = f.Enabled, ["publishedVersion"] = f.PublishedVersion });
        return new System.Text.Json.Nodes.JsonObject { ["items"] = items, ["total"] = result.Total };
    }
}

/// <summary>
/// What a plugin that makes flows from recipes asks of flows (<see cref="IFlowsRecipes"/>): the flows as JSON, made, saved, published, switched and removed on a person's account (the flows
/// plugin checks their permissions, and those a definition declares), the marker of the recipe set only here.
/// </summary>
internal sealed class FlowsRecipesAdapter(FlowsService service) : IFlowsRecipes
{
    private static readonly string[] Known = [FlowsPermissions.Read, FlowsPermissions.Edit, FlowsPermissions.Publish, FlowsPermissions.Run];

    /// <summary>The caller as a principal that holds what they hold among the flows permissions, those the definition declares and those its steps need (a person's own answers decide each).</summary>
    private QdPrincipal PrincipalOf(FlowsPortCaller caller, JsonObject? definition = null)
    {
        if (ReferenceEquals(caller, FlowsPortCaller.System)) return FlowsService.SystemCaller;
        var wanted = new HashSet<string>(Known, StringComparer.Ordinal);
        foreach (var p in (definition?["permissions"] as JsonArray)?.OfType<JsonValue>() ?? [])
            if (p.TryGetValue<string>(out var text)) wanted.Add(text);
        foreach (var node in (definition?["nodes"] as JsonArray)?.OfType<JsonObject>() ?? [])
            if (node["type"] is JsonValue t && t.TryGetValue<string>(out var type) && service.StepKind(type) is { } kind)
                foreach (var p in kind.RequiredPermissions) wanted.Add(p);
        return new QdPrincipal(caller.UserId ?? "system", caller.UserName ?? caller.UserId ?? "system", [.. wanted.Where(caller.Can)]);
    }

    private static async Task<T> Port<T>(Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (FlowsException ex)
        {
            throw new FlowsPortException(ex.Status, ex.Code, ex.Message, ex.Details);
        }
    }

    private static JsonObject Row(FlowListRow f, int? draftRevision = null)
    {
        var o = new JsonObject
        {
            ["id"] = f.Id, ["name"] = f.Name, ["title"] = f.Title, ["description"] = f.Description, ["enabled"] = f.Enabled, ["publishedVersion"] = f.PublishedVersion, ["hasDraftChanges"] = f.HasDraftChanges,
            ["trigger"] = new JsonObject { ["type"] = f.Trigger.Type, ["event"] = f.Trigger.Event, ["filter"] = f.Trigger.Filter, ["cron"] = f.Trigger.Cron, ["timeZone"] = f.Trigger.TimeZone },
        };
        if (draftRevision != null) o["draftRevision"] = draftRevision;
        if (f.Scope != null) o["scope"] = new JsonObject { ["plugin"] = f.Scope.Plugin, ["id"] = f.Scope.Id };
        if (f.Recipe != null) o["recipe"] = new JsonObject { ["recipe"] = f.Recipe.Recipe, ["params"] = f.Recipe.Params.DeepClone() };
        if (f.LastRun != null) o["lastRun"] = new JsonObject { ["id"] = f.LastRun.Id, ["status"] = f.LastRun.Status, ["startedAt"] = f.LastRun.StartedAt };
        return o;
    }

    public Task<JsonObject> GetAsync(FlowsPortCaller caller, string idOrName, CancellationToken cancellationToken = default) =>
        Port(async () => { var view = await service.GetAsync(PrincipalOf(caller), idOrName, cancellationToken); return Row(view, view.DraftRevision); });

    public async Task<JsonObject> ListScopeRowsAsync(string plugin, string id, int page, int size, CancellationToken cancellationToken = default)
    {
        var result = await service.ListAsync(FlowsService.SystemCaller, new FlowQuery { Page = page.ToString(System.Globalization.CultureInfo.InvariantCulture), Size = size.ToString(System.Globalization.CultureInfo.InvariantCulture), Scope = $"{plugin}:{id}" }, cancellationToken);
        var items = new JsonArray();
        foreach (var f in result.Items) items.Add(Row(f));
        return new JsonObject { ["items"] = items, ["total"] = result.Total };
    }

    public async Task<JsonObject> ListEnabledOnEventAsync(string eventType, CancellationToken cancellationToken = default)
    {
        var items = new JsonArray();
        for (var page = 1; ; page++)
        {
            var batch = await service.ListAsync(FlowsService.SystemCaller, new FlowQuery { Page = page.ToString(System.Globalization.CultureInfo.InvariantCulture), Size = "100", Enabled = "true" }, cancellationToken);
            foreach (var f in batch.Items.Where(f => f.Trigger.Event == eventType)) items.Add(Row(f));
            if (page * 100L >= batch.Total || batch.Items.Count == 0) break;
        }
        return new JsonObject { ["items"] = items, ["total"] = items.Count };
    }

    public Task<JsonObject> CreateAsync(FlowsPortCaller caller, string name, string title, string description, JsonObject definition, string recipe, JsonObject recipeParams, CancellationToken cancellationToken = default) =>
        Port(async () =>
        {
            var view = await service.CreateAsync(PrincipalOf(caller, definition), new FlowCreateRequest { Name = JsonValue.Create(name), Title = JsonValue.Create(title), Description = JsonValue.Create(description), Definition = definition, Recipe = new FlowRecipeGiven(recipe, recipeParams) }, ct: cancellationToken);
            return Row(view, view.DraftRevision);
        });

    public Task<JsonObject> SaveDraftAsync(FlowsPortCaller caller, string idOrName, string title, JsonObject definition, int expectedRevision, string recipe, JsonObject recipeParams, CancellationToken cancellationToken = default) =>
        Port(async () =>
        {
            var view = await service.SaveDraftAsync(PrincipalOf(caller, definition), idOrName, new FlowSaveRequest { Title = JsonValue.Create(title), Definition = definition, ExpectedRevision = JsonValue.Create(expectedRevision), Recipe = new FlowRecipeGiven(recipe, recipeParams) }, ct: cancellationToken);
            return Row(view, view.DraftRevision);
        });

    public Task PublishAsync(FlowsPortCaller caller, string idOrName, CancellationToken cancellationToken = default) =>
        Port(async () => { await service.PublishAsync(PrincipalOf(caller, (await service.GetAsync(FlowsService.SystemCaller, idOrName, cancellationToken)).Definition), idOrName, null, cancellationToken); return 0; });

    public Task SetEnabledAsync(FlowsPortCaller caller, string idOrName, bool enabled, CancellationToken cancellationToken = default) =>
        Port(async () => { await service.SetEnabledAsync(PrincipalOf(caller), idOrName, enabled, cancellationToken); return 0; });

    public Task RemoveAsync(FlowsPortCaller caller, string idOrName, bool force, CancellationToken cancellationToken = default) =>
        Port(async () => { await service.RemoveAsync(PrincipalOf(caller), idOrName, force, cancellationToken); return 0; });

    public Task<string> StartTestRunAsync(FlowsPortCaller caller, string idOrName, JsonObject input, CancellationToken cancellationToken = default) =>
        Port(() => service.StartRunAsync(idOrName, new FlowRunRequest { Input = input, Test = true }, PrincipalOf(caller), ct: cancellationToken));

    public async Task<int> RunCountSinceAsync(string flowId, string from, CancellationToken cancellationToken = default)
    {
        var page = await service.RunsAsync(FlowsService.SystemCaller, new FlowQuery { Flow = flowId, From = from, Size = "1" }, cancellationToken);
        return page.Total;
    }

    public async Task<JsonObject?> RunErrorAsync(string runId, CancellationToken cancellationToken = default)
    {
        try { return (await service.RunAsync(FlowsService.SystemCaller, runId, cancellationToken)).Error?.DeepClone() as JsonObject; }
        catch (FlowsException) { return null; }
    }

    public string? CheckHttpTarget(string url) => service.CheckHttpTarget(url);

    public bool StepAvailable(string type) => service.StepKind(type)?.Available == true;
}

/// <summary>
/// The flows plugin's My work provider (spec section 19): kind <c>approval</c>, one item per open task for people the person may act on, linking to its page in Approvals. A person without
/// <c>flows:tasks</c> has none. Acting on an item happens in flows' own page and routes.
/// </summary>
public sealed class FlowApprovalsMyWork(FlowTasksService tasks) : IMyWorkProvider
{
    /// <summary>The event types that open or close a flow task: the tasks plugin drops its cached My work counts when one is published.</summary>
    public static readonly IReadOnlyList<string> ApprovalEvents = ["flow:task-created", "flow:task-completed", "flow:task-cancelled", "flow:task-expired", "flow:task-claimed"];

    /// <summary>Where a task for people is shown in the Console (a link in a notification, a My work item).</summary>
    public static string ApprovalUrl(string taskId) => $"/x/flows/tasks/{taskId}";

    public string Source => "flows";

    public IReadOnlyList<string> Kinds => ["approval"];

    public IReadOnlyList<string> InvalidateOn => ApprovalEvents;

    private static QdPrincipal CallerOf(MyWorkUser user) =>
        new(user.UserId ?? "system", user.UserName ?? user.UserId ?? "system", user.Permissions ?? []);

    public async Task<IReadOnlyList<MyWorkItem>> ListAsync(MyWorkUser user, IReadOnlyList<string> kinds, int limit)
    {
        if (!kinds.Contains("approval") || !user.Can("flows:tasks")) return [];
        var page = await tasks.ListAsync(CallerOf(user), new FlowQuery { Status = "open", Page = "1", Size = Math.Max(1, Math.Min(100, limit)).ToString(System.Globalization.CultureInfo.InvariantCulture) });
        // A task someone else claimed is not one this person may act on: it is theirs to answer
        return [.. page.Items
            .Where(task => task.ClaimedBy == null || task.ClaimedBy.Id == user.UserId)
            .Select(task => new MyWorkItem("approval", task.Id, task.Title, task.FlowName, ApprovalUrl(task.Id), task.DueAt, null, task.ClaimedBy != null ? "claimed" : "open", "flows", task.CreatedAt))];
    }

    public async Task<IReadOnlyDictionary<string, int>> CountAsync(MyWorkUser user)
    {
        if (!user.Can("flows:tasks")) return new Dictionary<string, int> { ["approval"] = 0 };
        return new Dictionary<string, int> { ["approval"] = await tasks.CountActableAsync(CallerOf(user)) };
    }
}

/// <summary>Registers the approvals provider with the tasks plugin's My work (<see cref="ITasksMyWork"/>) when that plugin is in the container; nothing changes without it.</summary>
internal sealed class FlowMyWorkRegistrar(IServiceProvider services, FlowTasksService tasks, ILogger? logger = null) : IHostedService
{
    private IDisposable? _registration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (services.GetService(typeof(ITasksMyWork)) is not ITasksMyWork myWork) return Task.CompletedTask;
        try
        {
            _registration = myWork.Register(new FlowApprovalsMyWork(tasks));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            logger?.LogWarning("flows: registering My work: {Message}", ex.Message);
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _registration?.Dispose();
        _registration = null;
        return Task.CompletedTask;
    }
}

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

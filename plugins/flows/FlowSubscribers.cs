using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>
/// What the groups <c>flows.triggers</c> and <c>flows.waits</c> do (contract 26.1), for <c>GET /events/subscribers</c>: one <c>flow</c> per enabled, published flow
/// with an event trigger, one <c>flow-wait</c> per flow and awaited type that has waiting runs. Read on every request; a caller without <c>flows:read</c> sees the
/// entries without the flow's id, title and link.
/// </summary>
internal sealed class FlowSubscribersHost(IFlowsStore store, ICliEventSubscribers? subscribers, Func<IReadOnlyList<PluginTriggerRow>>? pluginTriggers = null) : IHostedService
{
    private readonly List<IDisposable> _registrations = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (subscribers == null) return Task.CompletedTask;
        var registrar = subscribers.ForSource(FlowsEvents.Source);
        Add(registrar.Register(FlowTriggers.Group, async ct =>
            [.. (await store.ListTriggerFlowsAsync(ct))
                .Where(row => row.Trigger.Type == "trigger.event" && !string.IsNullOrEmpty(row.Trigger.Event))
                .Select(row => new CliEventSubscriberDraft(CliEventSubscriberKinds.Flow, row.Trigger.Event!, row.Id, row.Name, $"/flows/{Uri.EscapeDataString(row.Id)}", ReadPermission: FlowsPermissions.Read)),
                // The flows with a trigger type another plugin adds (trigger.task) listen to the events that trigger names
                .. (pluginTriggers?.Invoke() ?? []).SelectMany(flow => flow.Patterns.Select(pattern =>
                    new CliEventSubscriberDraft(CliEventSubscriberKinds.Flow, pattern, flow.Id, flow.Name, $"/flows/{Uri.EscapeDataString(flow.Id)}", ReadPermission: FlowsPermissions.Read)))]));
        Add(registrar.Register(FlowEventWaiters.Group, async ct =>
            [.. (await store.EventWaitCountsAsync(CliEventSubscribers.MaxWaitEntries, ct))
                .Select(w => new CliEventSubscriberDraft(CliEventSubscriberKinds.FlowWait, w.Type, w.FlowId, w.FlowName, $"/flows/{Uri.EscapeDataString(w.FlowId)}", Count: w.Count, ReadPermission: FlowsPermissions.Read))]));
        return Task.CompletedTask;
    }

    private void Add(IDisposable registration)
    {
        lock (_registrations) _registrations.Add(registration);
    }

    /// <summary>Safe to call twice or while a start is adding: each registration is taken out of the list before it is disposed.</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        IDisposable[] taken;
        lock (_registrations)
        {
            taken = [.. _registrations];
            _registrations.Clear();
        }
        foreach (var r in taken) r.Dispose();
        return Task.CompletedTask;
    }
}

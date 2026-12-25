using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>
/// What the groups <c>flows.triggers</c> and <c>flows.waits</c> do (contract 26.1), for <c>GET /events/subscribers</c>: one <c>flow</c> per enabled, published flow
/// with an event trigger, one <c>flow-wait</c> per flow and awaited type that has waiting runs. Read on every request; a caller without <c>flows:read</c> sees the
/// entries without the flow's id, title and link.
/// </summary>
internal sealed class FlowSubscribersHost(IFlowsStore store, ICliEventSubscribers? subscribers) : IHostedService
{
    private readonly List<IDisposable> _registrations = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (subscribers == null) return Task.CompletedTask;
        var registrar = subscribers.ForSource(FlowsEvents.Source);
        _registrations.Add(registrar.Register(FlowTriggers.Group, async ct =>
            [.. (await store.ListTriggerFlowsAsync(ct))
                .Where(row => row.Trigger.Type == "trigger.event" && !string.IsNullOrEmpty(row.Trigger.Event))
                .Select(row => new CliEventSubscriberDraft(CliEventSubscriberKinds.Flow, row.Trigger.Event!, row.Id, row.Name, $"/flows/{row.Id}", ReadPermission: FlowsPermissions.Read))]));
        _registrations.Add(registrar.Register(FlowEventWaiters.Group, async ct =>
            [.. (await store.EventWaitCountsAsync(CliEventSubscribers.MaxWaitEntries, ct))
                .Select(w => new CliEventSubscriberDraft(CliEventSubscriberKinds.FlowWait, w.Type, w.FlowId, w.FlowName, $"/flows/{w.FlowId}", Count: w.Count, ReadPermission: FlowsPermissions.Read))]));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var r in _registrations) r.Dispose();
        _registrations.Clear();
        return Task.CompletedTask;
    }
}

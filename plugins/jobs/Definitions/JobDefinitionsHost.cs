using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Events;

namespace Qodalis.Server.Plugin.Jobs.Definitions;

/// <summary>
/// Starts the jobs defined at runtime with the server: the stored definitions are registered on the scheduler, the job files are loaded (a fault of a source with
/// <c>FailOnError</c> stops the host) and the <c>on_event</c> jobs listen to the event bus. Stops the watchers and the listening with it.
/// </summary>
internal sealed class JobDefinitionsHost(JobDefinitionsService service, JobFileSources sources, IQdEventBus bus, IQdEventSubscribers? subscribers = null) : IHostedService
{
    private IDisposable? _registration;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await service.StartAsync(cancellationToken);
        service.SetEventBus(bus);
        var registrar = subscribers?.ForSource("jobs");
        _registration = registrar?.Register(JobDefinitionsService.EventGroup, _ => Task.FromResult(service.EventSubscribers()));
        if (registrar != null) service.Count = (id, outcome) => registrar.Count(id, outcome, QdEventSubscriberKinds.Job);
        await sources.StartAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _registration?.Dispose();
        service.Dispose();
        await sources.DisposeAsync();
    }
}

/// <summary>"Needs attention": the job sources that failed their last load.</summary>
internal sealed class JobSourcesAttentionProvider(JobFileSources sources) : Qodalis.Server.Abstractions.Health.IQdAttentionProvider
{
    public string Source => "jobs-sources";

    public Task<IReadOnlyList<Qodalis.Server.Abstractions.Health.QdAttentionItem>> GetAsync(CancellationToken cancellationToken) => Task.FromResult(sources.Attention());
}

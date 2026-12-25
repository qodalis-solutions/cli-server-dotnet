using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Plugin.Jobs.Definitions;

/// <summary>
/// Starts the jobs defined at runtime with the server: the stored definitions are registered on the scheduler, the job files are loaded (a fault of a source with
/// <c>FailOnError</c> stops the host) and the <c>on_event</c> jobs listen to the event bus. Stops the watchers and the listening with it.
/// </summary>
internal sealed class JobDefinitionsHost(JobDefinitionsService service, JobFileSources sources, ICliEventBus bus) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await service.StartAsync(cancellationToken);
        service.SetEventBus(bus);
        await sources.StartAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        service.Dispose();
        await sources.DisposeAsync();
    }
}

/// <summary>"Needs attention": the job sources that failed their last load.</summary>
internal sealed class JobSourcesAttentionProvider(JobFileSources sources) : Qodalis.Cli.Abstractions.Health.ICliAttentionProvider
{
    public string Source => "jobs-sources";

    public Task<IReadOnlyList<Qodalis.Cli.Abstractions.Health.CliAttentionItem>> GetAsync(CancellationToken cancellationToken) => Task.FromResult(sources.Attention());
}

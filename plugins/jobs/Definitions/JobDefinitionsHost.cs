using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Plugin.Jobs.Definitions;

/// <summary>
/// Starts the jobs defined at runtime with the server: the stored definitions are registered on the scheduler and the <c>on_event</c> jobs listen to the event bus.
/// Stops the listening with it.
/// </summary>
internal sealed class JobDefinitionsHost(JobDefinitionsService service, ICliEventBus bus) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await service.StartAsync(cancellationToken);
        service.SetEventBus(bus);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        service.Dispose();
        return Task.CompletedTask;
    }
}

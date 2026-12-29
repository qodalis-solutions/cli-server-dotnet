using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Qodalis.Server.Upgrade;

/// <summary>The first hosted service of <c>AddQd</c>: a <c>Qcli</c> configuration section stops the start (<see cref="QdUpgrade.RefuseOldSection"/>).</summary>
internal sealed class QdOldSectionGuard(IConfiguration? configuration) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (configuration != null) QdUpgrade.RefuseOldSection(configuration);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

using Qodalis.Server.Abstractions.Jobs;

namespace Qodalis.Server.Demo.Jobs;

/// <summary>
/// Sample background job that performs a periodic health check simulation.
/// </summary>
public class SampleHealthCheckJob : IQdJob
{
    public async Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken)
    {
        context.Logger.Info("Running health check...");
        await Task.Delay(500, cancellationToken);

        var rng = Random.Shared.Next(100);
        if (rng < 90)
        {
            context.Logger.Info($"Health check passed (score: {rng})");
        }
        else
        {
            context.Logger.Warning($"Health check degraded (score: {rng})");
        }
    }
}

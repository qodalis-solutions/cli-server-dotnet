using Qodalis.Server.Abstractions.Jobs;

namespace Qodalis.Server.Demo.Jobs;

public class SampleHealthCheckJob : IQdJob
{
    public async Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken)
    {
        context.Logger.Info("Running health check...");

        await Task.Delay(500, cancellationToken);

        context.Logger.Info("Health check passed");
    }
}

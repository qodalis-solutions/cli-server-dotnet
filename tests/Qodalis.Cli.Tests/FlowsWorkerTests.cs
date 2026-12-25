using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Security;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The worker's wake-ups and claims (contract section 22.5): a later wake-up never replaces a nearer one, and claims are tracked by claim token.</summary>
public class FlowsWorkerTests
{
    private static readonly CliPrincipal Root = FlowsService.SystemCaller;

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 2000; i++)
        {
            if (condition()) return;
            await Task.Delay(5);
        }
        throw new TimeoutException("the condition did not come true");
    }

    [Fact]
    public async Task ALaterWakeUp_NeverReplacesANearerOne()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await env.Worker.StartAsync(CancellationToken.None);
        // the first tick found nothing; the loop now waits for the poll (2 s of the fake clock) or a signal
        await Until(() => env.Store.Count("ClaimRunsAsync") >= 1);
        await Task.Delay(100);
        var before = env.Store.Count("ClaimRunsAsync");
        env.Worker.Wake(TimeSpan.FromSeconds(1));
        env.Worker.Wake(TimeSpan.FromSeconds(4));
        env.Advance(TimeSpan.FromSeconds(1));
        await Until(() => env.Store.Count("ClaimRunsAsync") > before);
        await env.Worker.StopAsync(CancellationToken.None);
    }
}

using System.Net.Http.Json;
using Qodalis.Server.Extensions;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>POST /execute</c> hands the command <c>HttpContext.RequestAborted</c>: a command that waits on its token keeps running while the
/// request is open (Node cancelled it as soon as the body was read) and stops when the client goes away.
/// </summary>
public sealed class ExecuteCancellationTests
{
    [Fact]
    public async Task ASignalAwareCommand_KeepsRunningWhileTheRequestIsOpen()
    {
        var sawCancellation = new List<bool>();
        await using var host = await ConfigTestHost.StartAsync(qd => qd.AddProcessor(new PluginTestProcessor("slow", async (_, ct) =>
        {
            await Task.Delay(300, CancellationToken.None);
            sawCancellation.Add(ct.IsCancellationRequested);
            ct.ThrowIfCancellationRequested();
            return "finished";
        })));

        var response = await host.Client.PostAsJsonAsync("/api/v1/qd/execute", new { command = "slow", rawCommand = "slow" });

        Assert.Equal(200, (int)response.StatusCode);
        Assert.Contains("finished", await response.Content.ReadAsStringAsync());
        Assert.Equal([false], sawCancellation);
    }

    [Fact]
    public async Task ASignalAwareCommand_StopsWhenTheClientGoesAway()
    {
        var started = new TaskCompletionSource();
        var stopped = new TaskCompletionSource<bool>();
        await using var host = await ConfigTestHost.StartAsync(qd => qd.AddProcessor(new PluginTestProcessor("wait", async (_, ct) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                stopped.SetResult(true);
                throw;
            }
            return "never";
        })));

        using var client = new CancellationTokenSource();
        var request = host.Client.PostAsJsonAsync("/api/v1/qd/execute", new { command = "wait", rawCommand = "wait" }, client.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await client.CancelAsync();

        Assert.True(await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
    }
}

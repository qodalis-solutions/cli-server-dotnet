using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The worker's wake-ups and claims (contract section 22.5): a later wake-up never replaces a nearer one, and claims are tracked by claim token.</summary>
public class FlowsWorkerTests
{
    private static readonly QdPrincipal Root = FlowsService.SystemCaller;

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
    public async Task AClaimThatCompletesDuringShutdown_StartsNothing_AndReleasesWhatItClaimed()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        var made = await env.Service.CreateAsync(Root, new FlowCreateRequest
        {
            Name = JsonValue.Create("late"),
            Definition = JsonNode.Parse("""{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"done","type":"control.end","config":{}}],"edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]}"""),
        });
        await env.Service.PublishAsync(Root, made.Id);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Store.AfterClaim = async () =>
        {
            claimed.TrySetResult();
            await gate.Task;
        };
        var runId = await env.Service.StartRunAsync("late", new FlowRunRequest(), Root);
        var ticking = env.Worker.TickAsync();
        await claimed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // the claim took the run and has not answered: shutdown begins and waits for it
        var draining = env.Worker.DrainAsync();
        await Task.Delay(50);
        Assert.False(draining.IsCompleted);
        gate.SetResult();
        Assert.Equal(0, await ticking);
        await draining;
        Assert.Equal(0, env.Worker.Running);
        // given back: no claim is left on it, so any worker may take it, and none of its steps ran
        var run = await env.Store.GetRunAsync(runId);
        Assert.Null(run!.ClaimToken);
        Assert.Empty((await env.Service.StepsAsync(Root, runId)).Items);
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

    [Fact]
    public async Task ARunClaimedAgainByTheSameWorker_IsTrackedByItsClaim_BothAreInFlight()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        await using var env = new FlowsServiceEnv();
        env.Registry.Register(new FlowStepType
        {
            Type = "demo.gate", Title = "Gate", Group = "demo", Ports = ["out"], ConfigSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            Execute = async (_, _) =>
            {
                Interlocked.Increment(ref started);
                await gate.Task;
                return FlowStepResult.Next("out");
            },
        }, "demo");
        await env.StartAsync();
        var made = await env.Service.CreateAsync(Root, new FlowCreateRequest
        {
            Name = JsonValue.Create("gated"),
            Definition = JsonNode.Parse("""{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"g","type":"demo.gate","config":{}},{"id":"done","type":"control.end","config":{}}],"edges":[{"id":"e1","from":"trigger","to":"g","port":"out"},{"id":"e2","from":"g","to":"done","port":"out"}]}""")!.AsObject(),
        });
        await env.Service.PublishAsync(Root, made.Id);
        var runId = await env.Service.StartRunAsync("gated", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.Worker.TickAsync();
        await Until(() => Volatile.Read(ref started) == 1);
        // its lease lapses (renewals failed for a minute): the next tick of the same process claims the run again
        var first = (await env.Raw.GetRunAsync(runId))!;
        Assert.True(await env.Raw.RenewLeaseAsync(runId, first.ClaimToken!, "1970-01-01T00:00:01.000Z"));
        Assert.Equal(1, await env.Worker.TickAsync());
        Assert.Equal(2, env.Worker.Running);
        gate.SetResult();
        await env.Worker.SettleAsync();
        Assert.Equal(0, env.Worker.Running);
    }
}

using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// Cancelling a run aborts the token of the step that is executing (contract section 9): the step ends cancelled, the run cancelled, within the 2 seconds of the look-out
/// (port of Node's flows-cancel-running.test.ts, on the fake clock).
/// </summary>
public class FlowsCancelRunningTests
{
    private static readonly QdPrincipal Root = FlowsService.SystemCaller;

    private static readonly JsonObject Definition = JsonNode.Parse("""
        {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"hang","type":"demo.hang","config":{}},{"id":"after","type":"control.set","config":{"values":{"x":1}}},{"id":"done","type":"control.end","config":{}}],
         "edges":[{"id":"e1","from":"trigger","to":"hang","port":"out"},{"id":"e2","from":"hang","to":"after","port":"out"},{"id":"e3","from":"after","to":"done","port":"out"}]}
        """)!.AsObject();

    private static async Task Until(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 2000; i++)
        {
            if (await condition()) return;
            await Task.Delay(5);
        }
        throw new TimeoutException("the condition did not become true");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStepThat_WaitsOnItsTokenIsAborted_IgnoresItsTokenIsLeftToFinishButItsResultIsDiscarded_TheStepRowAndTheRunEndCancelled(bool obeys)
    {
        var started = new TaskCompletionSource();
        var aborted = false;
        var finishedAfterCancel = false;
        await using var env = new FlowsServiceEnv();
        env.Registry.Register(new FlowStepType
        {
            Type = "demo.hang", Title = "Hang", Group = "demo", Ports = ["out"], ConfigSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            Execute = async (_, ct) =>
            {
                started.TrySetResult();
                if (obeys)
                {
                    try
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        aborted = true;
                        throw;
                    }
                }
                else
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(3500), env.Time);
                    finishedAfterCancel = true;
                }
                return FlowStepResult.Next("out", JsonValue.Create("late"));
            },
        }, "demo");
        await env.StartAsync();
        var made = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create("hanger"), Definition = Definition.DeepClone() });
        await env.Service.PublishAsync(Root, made.Id);
        var runId = await env.Service.StartRunAsync("hanger", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.Worker.TickAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await env.Service.CancelAsync(Root, runId);
        // The look-out sees the cancel within 2 seconds
        await Until(async () =>
        {
            env.Advance(TimeSpan.FromSeconds(2));
            return (await env.Service.RunAsync(Root, runId)).Status == "cancelled";
        });
        var run = await env.Service.RunAsync(Root, runId);
        Assert.Equal("cancelled", run.Status);
        var steps = (await env.Service.StepsAsync(Root, runId, new FlowQuery())).Items.Select(s => (s.NodeId, s.Status)).ToList();
        Assert.Equal([("hang", "cancelled")], steps);
        if (obeys) Assert.True(aborted);
        else
        {
            env.Advance(TimeSpan.FromSeconds(5));
            await Until(() => Task.FromResult(finishedAfterCancel));
            Assert.Equal("cancelled", (await env.Service.RunAsync(Root, runId)).Status);
            Assert.Equal(["hang"], (await env.Service.StepsAsync(Root, runId, new FlowQuery())).Items.Select(s => s.NodeId));
        }
    }
}

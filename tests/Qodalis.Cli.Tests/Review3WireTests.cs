using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Tests;

/// <summary>Contract 22: a narrowing to nobody survives every hop.</summary>
public sealed class Review3WireTests
{
    [Fact]
    public void AnEmptyUserIdsList_IsWrittenAndReadBackAsNobody_NotAsNoNarrowing()
    {
        var audience = new CliEventAudience(UserIds: [], Narrow: new CliEventNarrowing([], null));
        var json = CliEventWire.AudienceToJson(audience);
        Assert.Empty(json["userIds"]!.AsArray());
        Assert.Empty(json["narrow"]!["userIds"]!.AsArray());
        var back = CliEventWire.AudienceFromJson(JsonNode.Parse(json.ToJsonString())!.AsObject());
        Assert.NotNull(back.UserIds);
        Assert.Empty(back.UserIds!);
        Assert.NotNull(back.Narrow!.UserIds);
        Assert.Empty(back.Narrow.UserIds!);
        // delivering copy: declared for every signed-in user, narrowed to nobody: nobody receives it
        var resolved = CliEventPolicy.ResolveCarried(CliEventAudienceSpec.Authenticated, back);
        Assert.False(CliEventPolicy.Allows(resolved, new CliPrincipal("u1", "u1", [])));
    }
}

/// <summary>Contract 22: the memory transport drains a backlog without recursing.</summary>
public sealed class Review3MemoryTransportTests
{
    [Fact]
    public async Task ABacklogOfParallelGroupDeliveries_IsDrainedIteratively_NotOneStackLevelPerEntry()
    {
        var bus = new Qodalis.Cli.Services.CliEventBus();
        var gate = new TaskCompletionSource();
        var seen = 0;
        bus.Subscribe("t:*", async (e, _) =>
        {
            if (Interlocked.Increment(ref seen) == 1) await gate.Task; // the first one holds the only slot
        }, new CliEventSubscribeOptions { Group = "t.backlog", Parallel = 1 });
        await bus.StartAsync();
        for (var i = 0; i < 60_000; i++) await bus.PublishAsync($"t:{i}");
        gate.SetResult(); // the rest finish synchronously, one after the other
        await bus.IdleAsync();
        Assert.Equal(60_000, Volatile.Read(ref seen));
    }
}

/// <summary>Contract 22: the data limit is measured on the serialized JSON, whatever the in-memory form.</summary>
public sealed class Review3DataLimitTests
{
    [Fact]
    public async Task AStringHeldAsAJsonElement_CountsByItsLength()
    {
        var bus = new Qodalis.Cli.Services.CliEventBus();
        var delivered = new List<string>();
        bus.Subscribe("t:*", (e, _) => { lock (delivered) delivered.Add(e.Type); return Task.CompletedTask; });
        await bus.StartAsync();
        var big = System.Text.Json.JsonSerializer.SerializeToElement(new string('x', 300_000));
        var small = System.Text.Json.JsonSerializer.SerializeToElement("short");
        await bus.PublishAsync("t:big", new Dictionary<string, object?> { ["body"] = big });
        await bus.PublishAsync("t:small", new Dictionary<string, object?> { ["body"] = small });
        await bus.IdleAsync();
        Assert.Equal(["t:small"], delivered);
    }
}

/// <summary>Contract 22: a handler that is stopping throws, so the event is delivered again.</summary>
public sealed class Review3StoppingHandlersTests
{
    private static Task Call(object target, string method) =>
        (Task)target.GetType().GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(target, [new List<Qodalis.Cli.Abstractions.Events.CliEvent> { new() { Type = "t:x" } }, CancellationToken.None])!;

    [Fact]
    public async Task TheFlowTriggersHandler_ThrowsOnceStopped()
    {
        await using var e = new TriggersEnv();
        await e.Triggers.StartAsync();
        await e.Triggers.StopAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(e.Triggers, "OnEventsAsync"));
    }

    [Fact]
    public async Task TheFlowWaitsHandler_ThrowsOnceDisposed()
    {
        await using var env = new Qodalis.Cli.Tests.Helpers.FlowsServiceEnv();
        await env.Waiters.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(env.Waiters, "OnEventsAsync"));
    }
}

using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;
using Qodalis.Server.Extensions;

namespace Qodalis.Server.Demo;

/// <summary>
/// The demo's own event types, each with its audience and schema (an undeclared type is internal: no socket receives it).
/// <list type="bullet">
/// <item><c>demo:ping</c>: for everyone signed in, and a person may publish it (<c>events publish demo:ping --data '{"note":"hi"}'</c>), so a flow can react to it.</item>
/// <item><c>demo:order-placed</c>: only for holders of <c>demo:read</c>; the demo publishes it itself (<c>demo order</c>).</item>
/// <item><c>demo:fail</c>: published by <c>demo fail-event</c>; the group <c>demo.always-fails</c> always throws on it, so after its attempts it is a dead letter
/// (<c>events dead-letters --group demo.always-fails</c>, then <c>events replay</c> or <c>events discard</c>).</item>
/// </list>
/// </summary>
public static class DemoEvents
{
    /// <summary>The bus the demo's commands publish on (set when the server starts).</summary>
    public static IQdEventBus? Bus { get; set; }

    public static QdBuilder Declare(QdBuilder qd) => qd.AddEventsOnce("demo", e => e
        .Add("demo:ping", "A ping anyone may publish", "Demo", audience: QdEventAudienceSpec.Authenticated, publishable: true,
            schema: QdEventPolicy.Fields("note"), sample: new() { ["note"] = "hi" })
        .Add("demo:order-placed", "An order was placed (demo command `demo order`)", "Demo", audience: QdEventAudienceSpec.WithPermission("demo:read"),
            schema: QdEventPolicy.Fields("orderId", "total:number"), sample: new() { ["orderId"] = "o-1", ["total"] = 42 })
        .Add("demo:fail", "An event the demo group `demo.always-fails` always fails on (dead letters and replay)", "Demo", audience: QdEventAudienceSpec.Authenticated,
            schema: QdEventPolicy.Fields("n:number"), sample: new() { ["n"] = 1 }));
}

/// <summary>Subscribes the group that always fails (three attempts, so a dead letter appears after the first retries) and hands the bus to the demo's commands.</summary>
internal sealed class DemoEventsHost(IQdEventBus bus) : IHostedService
{
    private IDisposable? _subscription;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        DemoEvents.Bus = bus;
        _subscription = bus.ForSource("demo").Subscribe("demo:fail", (_, _) => throw new InvalidOperationException("the demo group always fails"),
            new QdEventSubscribeOptions { Group = "demo.always-fails", MaxAttempts = 3 });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        return Task.CompletedTask;
    }
}

using System.Reflection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Plugin.Events.RabbitMq;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The RabbitMQ transport against a fake broker connection (no broker needed): one consumer per group however a state read, an attach and a pause overlap (contract section 34).
/// </summary>
public sealed class RabbitEventTransportFakeBrokerTests
{
    private const string Secret = "0123456789abcdef0123456789abcdef-secret";

    /// <summary>What the fake broker did: consumers started and cancelled, the paused markers it holds, and a gate a passive declare can wait on after its answer is decided.</summary>
    public sealed class Broker
    {
        public readonly object Lock = new();
        public readonly List<(string Tag, string Queue)> Consumes = [];
        public readonly List<string> Cancels = [];
        public readonly HashSet<string> Markers = [];
        public Func<string, Task>? AfterDecidedPassive;
        public int StartedFor(string queueSuffix) { lock (Lock) return Consumes.Count(c => c.Queue.EndsWith(queueSuffix, StringComparison.Ordinal)); }
        public int Live(string queueSuffix) { lock (Lock) return Consumes.Count(c => c.Queue.EndsWith(queueSuffix, StringComparison.Ordinal) && !Cancels.Contains(c.Tag)); }
    }

    public class FakeProxy : DispatchProxy
    {
        public Broker Broker = null!;
        public Func<object>? NewChannel;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var name = method!.Name;
            var rt = method.ReturnType;
            if (name == "CreateChannelAsync") return Typed(rt, NewChannel!());
            if (name == "QueueDeclarePassiveAsync") return Passive((string)args![0]!);
            if (name == "QueueDeclareAsync" && args![0] is string declared && declared.Contains(".paused.")) { lock (Broker.Lock) Broker.Markers.Add(declared); }
            if (name == "QueueDeleteAsync" && args![0] is string deleted) { lock (Broker.Lock) Broker.Markers.Remove(deleted); }
            if (name == "BasicConsumeAsync")
            {
                var queue = (string)args![0]!;
                var tag = $"ctag-{Guid.NewGuid():N}";
                lock (Broker.Lock) Broker.Consumes.Add((tag, queue));
                return Task.FromResult(tag);
            }
            if (name == "BasicCancelAsync") { lock (Broker.Lock) Broker.Cancels.Add((string)args![0]!); return Task.CompletedTask; }
            return Default(rt);
        }

        private async Task<QueueDeclareOk> Passive(string queue)
        {
            bool exists;
            lock (Broker.Lock) exists = Broker.Markers.Contains(queue);
            if (Broker.AfterDecidedPassive is { } gate) await gate(queue);
            if (!exists) throw new RabbitMQ.Client.Exceptions.OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND"));
            return null!;
        }

        private static object Typed(Type taskType, object? value) =>
            typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(taskType.GetGenericArguments()[0]).Invoke(null, [value])!;

        private static object? Default(Type rt)
        {
            if (rt == typeof(void)) return null;
            if (rt == typeof(bool)) return true;
            if (rt == typeof(Task)) return Task.CompletedTask;
            if (rt == typeof(ValueTask)) return default(ValueTask);
            if (rt.IsGenericType && rt.GetGenericTypeDefinition() == typeof(Task<>))
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(rt.GetGenericArguments()[0]).Invoke(null, [rt.GetGenericArguments()[0].IsValueType ? Activator.CreateInstance(rt.GetGenericArguments()[0]) : null]);
            return rt.IsValueType ? Activator.CreateInstance(rt) : null;
        }
    }

    public class Channel : FakeProxy;
    public class Connection : FakeProxy;

    private static IConnection Open(Broker broker)
    {
        var connection = DispatchProxy.Create<IConnection, Connection>();
        var proxy = (FakeProxy)(object)connection;
        proxy.Broker = broker;
        proxy.NewChannel = () =>
        {
            var channel = DispatchProxy.Create<IChannel, Channel>();
            ((FakeProxy)(object)channel).Broker = broker;
            return channel;
        };
        return connection;
    }

    private sealed class Host : IQdEventTransportHost
    {
        public string InstanceId => "copy-fake";
        public Task DeliverBroadcastAsync(QdEvent e, CancellationToken ct = default) => Task.CompletedTask;
        public void LogWarning(string message, Exception? error = null) { }
        public void LogError(string message, Exception? error = null) { }
        public void HealthOk() { }
        public void HealthFailing(string message) { }
    }

    private static QdEventGroup Group(string name) => new(name, "t:*", 3, "test", (_, _) => Task.CompletedTask);

    private static (RabbitEventTransport Transport, Broker Broker) Make(Action<RabbitEventTransportOptions>? tune = null)
    {
        var broker = new Broker();
        var options = new RabbitEventTransportOptions
        {
            Url = "amqp://fake", Secret = Secret, Exchange = "qd.fake",
            RetryDelays = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)],
            StateRefresh = TimeSpan.FromHours(1), StopWait = TimeSpan.FromMilliseconds(100),
            ConnectionHook = () => Task.FromResult(Open(broker)),
        };
        tune?.Invoke(options);
        return (new RabbitEventTransport(options), broker);
    }

    private static async Task<bool> UntilAsync(Func<bool> condition, int ms = 5000)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    [Fact]
    public async Task AGroupAttachedWhileAStateRefreshRuns_HasOneConsumer()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var (transport, broker) = Make(o =>
        {
            o.StateRefresh = TimeSpan.FromMilliseconds(100);
            // the attach's own read waits (it is the first one); a refresh meanwhile finds the group running
            o.StateReadHook = _ => Interlocked.Increment(ref reads) == 1 ? release.Task : Task.CompletedTask;
        });
        await transport.AddGroupAsync(Group("t.one"));
        var start = transport.StartAsync(new Host());
        try
        {
            await Task.Delay(400);
            release.SetResult();
            await start;
            // the refresh that waited behind the attach reads and applies after it
            Assert.True(await UntilAsync(() => Volatile.Read(ref reads) >= 2));
            await Task.Delay(300);
            Assert.Equal(1, broker.StartedFor(".t.one"));
            Assert.Equal(1, broker.Live(".t.one"));
        }
        finally
        {
            release.TrySetResult();
            await transport.DisposeAsync();
        }
    }

    [Fact]
    public async Task AStateReadThatBeganBeforeTheCopysOwnPause_IsThrownAway()
    {
        var (transport, broker) = Make(o => o.StateRefresh = TimeSpan.FromMilliseconds(250));
        await transport.AddGroupAsync(Group("t.one"));
        await transport.StartAsync(new Host());
        try
        {
            Assert.True(await UntilAsync(() => broker.StartedFor(".t.one") == 1));
            // the next read answers "running" (no marker yet) and is held after its answer is decided
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            broker.AfterDecidedPassive = async queue =>
            {
                if (!queue.Contains(".paused.t.one")) return;
                broker.AfterDecidedPassive = null;
                entered.TrySetResult();
                await held.Task;
            };
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pause = transport.SetGroupStateAsync("t.one", true);
            Assert.True(await UntilAsync(() => { lock (broker.Lock) return broker.Markers.Count == 1; }));
            held.SetResult();
            await pause.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(300);
            Assert.Equal(1, broker.StartedFor(".t.one"));
            Assert.Equal(0, broker.Live(".t.one"));
        }
        finally
        {
            await transport.DisposeAsync();
        }
    }

    [Fact]
    public async Task StartingAConsumerForAGroupThatHasOne_DoesNothing()
    {
        var (transport, broker) = Make();
        await transport.AddGroupAsync(Group("t.one"));
        await transport.StartAsync(new Host());
        try
        {
            Assert.True(await UntilAsync(() => broker.StartedFor(".t.one") == 1));
            // a pause and a resume of an other group, and a second start of the same transport state, leave the one consumer alone
            await transport.SetGroupStateAsync("t.other", false);
            await transport.SetGroupStateAsync("t.one", false);
            Assert.Equal(1, broker.StartedFor(".t.one"));
            await transport.SetGroupStateAsync("t.one", true);
            await transport.SetGroupStateAsync("t.one", false);
            Assert.Equal(2, broker.StartedFor(".t.one"));
            Assert.Equal(1, broker.Live(".t.one"));
        }
        finally
        {
            await transport.DisposeAsync();
        }
    }
}

using System.Text;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Plugin.Events.RabbitMq;
using Qodalis.Cli.Services;
using RabbitMQ.Client;
using Xunit;

namespace Qodalis.Cli.Tests;

/// <summary>The RabbitMQ events transport (contract section 6 and 17): runs when <c>QCLI_TEST_RABBITMQ</c> is set (<c>amqp://guest:guest@localhost:5672</c>).</summary>
public sealed class RabbitEventTransportTests : IAsyncLifetime
{
    private const string Secret = "0123456789abcdef0123456789abcdef-secret";
    private readonly List<CliEventBus> _buses = [];
    private readonly string _exchange = $"qcli.test.{Guid.NewGuid():N}";

    private static string? Url => Environment.GetEnvironmentVariable("QCLI_TEST_RABBITMQ") is { Length: > 0 } u ? u : null;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var b in _buses) await b.DisposeAsync();
        if (Url == null) return;
        // The queues of this exchange are removed
        var factory = new ConnectionFactory { Uri = new Uri(Url) };
        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        foreach (var queue in _queues) await channel.QueueDeleteAsync(queue, false, false);
        await channel.ExchangeDeleteAsync(_exchange);
    }

    private readonly List<string> _queues = [];

    private (CliEventBus Bus, RabbitEventTransport Transport) Copy(string id, Action<RabbitEventTransportOptions>? tune = null)
    {
        Skip.If(Url == null, "QCLI_TEST_RABBITMQ is not set");
        var options = new RabbitEventTransportOptions
        {
            Url = Url!, Secret = Secret, Exchange = _exchange, RetryDelays = [TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(150)],
            ReconnectMin = TimeSpan.FromMilliseconds(200), StopWait = TimeSpan.FromMilliseconds(200),
        };
        tune?.Invoke(options);
        var transport = new RabbitEventTransport(options);
        var bus = new CliEventBus(null, null, new CliEventBusOptions { InstanceId = id, Transport = transport });
        _buses.Add(bus);
        return (bus, transport);
    }

    private void Remember(params string[] groups)
    {
        foreach (var g in groups)
        {
            var q = $"{_exchange}.{g}";
            _queues.AddRange([q, .. new[] { "5s", "30s", "3m", "18m" }.Select(s => $"{q}.retry.{s}"), $"{q}.dead", $"{_exchange}.paused.{g}"]);
        }
    }

    private static async Task<bool> UntilAsync(Func<bool> condition, int ms = 10000)
    {
        for (var i = 0; i < ms / 20; i++)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    [SkippableFact]
    public async Task TwoCopies_SeeEachOthersHeartbeat_OverRabbitMq()
    {
        var (a, _) = Copy("copy-a");
        var (b, _) = Copy("copy-b");
        await Helpers.CopiesTestSource.BothSeeEachOthersHeartbeatAsync(a, b);
    }

    [SkippableFact]
    public async Task ABroadcastSubscriberOfEachCopy_SeesAnEventPublishedByTheOther()
    {
        var (a, _) = Copy("copy-a");
        var (b, _) = Copy("copy-b");
        var seenA = new List<string>();
        var seenB = new List<string>();
        a.Subscribe("t:*", (e, _) => { lock (seenA) seenA.Add(e.Id); return Task.CompletedTask; });
        b.Subscribe("t:*", (e, _) => { lock (seenB) seenB.Add(e.Id); return Task.CompletedTask; });
        await a.StartAsync();
        await b.StartAsync();

        await a.PublishAsync("t:one");
        await b.PublishAsync("t:two");

        Assert.True(await UntilAsync(() => seenA.Count == 2 && seenB.Count == 2), $"A saw {seenA.Count}, B saw {seenB.Count}");
        Assert.Equal(seenA.Order(), seenB.Order());
    }

    [SkippableFact]
    public async Task APausedGroup_CancelsItsConsumer_IsAnnouncedToTheOtherCopy_AndStaysPausedAfterARestart()
    {
        Remember("t.paused");
        var seen = 0;
        CliEventBus Make(string id, out RabbitEventTransport t)
        {
            var (bus, transport) = Copy(id, o => o.StateRefresh = TimeSpan.FromMilliseconds(300));
            bus.Subscribe("t:*", (_, _) => { Interlocked.Increment(ref seen); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.paused", PauseEffect = "Stops it" });
            t = transport;
            return bus;
        }
        var a = Make("copy-a", out _);
        var b = Make("copy-b", out _);
        await a.StartAsync();
        await b.StartAsync();
        var paused = await a.SetGroupStateAsync("t.paused", true);
        Assert.Equal(("paused", true), (paused.State, paused.Durable));
        // The other copy follows the announcement (or its refresh): events are published once it did, so none can reach its consumer before it stops
        var follows = false;
        for (var i = 0; i < 1500 && !follows; i++)
        {
            follows = (await b.ListGroupsAsync()).Single(g => g.Group == "t.paused").State == "paused";
            if (!follows) await Task.Delay(10);
        }
        Assert.True(follows, "the other copy did not learn that the group is paused");
        await a.PublishAsync("t:x");
        await a.PublishAsync("t:y");
        // A window in which nothing may be delivered; a slow machine only makes it less likely to catch a delivery, never a failure
        await Task.Delay(500);
        Assert.Equal(0, seen);
        await a.DisposeAsync();
        await b.DisposeAsync();
        var c = Make("copy-c", out _);
        await c.StartAsync();
        await Task.Delay(500);
        Assert.Equal(0, seen);
        Assert.Equal("paused", (await c.ListGroupsAsync()).Single(g => g.Group == "t.paused").State);
        await c.SetGroupStateAsync("t.paused", false);
        Assert.True(await UntilAsync(() => Volatile.Read(ref seen) == 2));
    }

    [SkippableFact]
    public async Task ARateLimitedGroup_ReleasesTwoNow_ThenWhatTheBucketAllows_WithoutDeadLetters()
    {
        var (a, _) = Copy("copy-a");
        Remember("t.rate");
        var handled = 0;
        a.Subscribe("t:*", (_, _) => { Interlocked.Increment(ref handled); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.rate", RatePerSecond = 0.5, MaxAttempts = 1 });
        await a.StartAsync();
        var started = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 6; i++) await a.PublishAsync("t:x", new { i });
        Assert.True(await UntilAsync(() => Volatile.Read(ref handled) >= 1));
        await Task.Delay(700);
        // The bucket holds one token and refills at 0.5 a second: another delivery cannot start before 2 s after the first, which started after `started`.
        // However slow the machine is, it never starts more than the elapsed time allows.
        var allowed = 1 + (int)(started.Elapsed.TotalSeconds / 2);
        Assert.InRange(Volatile.Read(ref handled), 1, allowed);
        Assert.Equal(0, (await a.DeadLettersAsync("t.rate", 1, 10)).Total);
        Assert.True(await UntilAsync(() => Volatile.Read(ref handled) == 2, 5000));
    }

    [SkippableFact]
    public async Task APurge_OfOneCopy_DropsWhatWaitedInTheSharedQueue()
    {
        var (a, _) = Copy("copy-a");
        var (b, _) = Copy("copy-b");
        Remember("t.purge");
        a.Subscribe("t:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "t.purge" });
        await a.StartAsync();
        await a.SetGroupStateAsync("t.purge", true);
        for (var i = 0; i < 5; i++) await a.PublishAsync("t:x", new { i });
        await Task.Delay(300);
        // the other copy purges the shared queue
        b.Subscribe("t:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "t.purge" });
        await b.StartAsync();
        await b.SetGroupStateAsync("t.purge", true);
        Assert.Equal(5, await b.PurgeGroupAsync("t.purge", "t.purge"));
    }

    [SkippableFact]
    public async Task Broadcasts_AreDeliveredInOrder_OneAtATime()
    {
        var (a, _) = Copy("copy-a");
        var (b, _) = Copy("copy-b");
        var order = new List<int>();
        int running = 0, peak = 0;
        b.Subscribe("t:*", async (e, _) =>
        {
            var now = Interlocked.Increment(ref running);
            lock (order) peak = Math.Max(peak, now);
            await Task.Delay(Random.Shared.Next(0, 8));
            lock (order) order.Add(int.Parse(e.Type[2..]));
            Interlocked.Decrement(ref running);
        });
        await a.StartAsync();
        await b.StartAsync();
        for (var i = 0; i < 60; i++) await a.PublishAsync($"t:{i}");
        Assert.True(await UntilAsync(() => { lock (order) return order.Count == 60; }));
        Assert.Equal(Enumerable.Range(0, 60), order);
        Assert.Equal(1, peak);
    }

    [SkippableFact]
    public async Task GroupsAddedWhileTheTransportConnects_AreAttachedOnce_SoEachEventIsHandledOnce()
    {
        for (var round = 0; round < 5; round++)
        {
            var group = $"t.race{round}";
            Remember(group);
            var (a, _) = Copy($"copy-a{round}");
            var handled = 0;
            var start = Task.Run(() => a.StartAsync());
            a.Subscribe("t:*", (_, _) => { Interlocked.Increment(ref handled); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = group });
            await start;
            await a.PublishAsync($"t:{round}");
            Assert.True(await UntilAsync(() => Volatile.Read(ref handled) >= 1));
            await Task.Delay(150);
            Assert.Equal(1, Volatile.Read(ref handled));
        }
    }

    [SkippableFact]
    public async Task AGroupOfBothCopies_DeliversEachEventOnceInTotal()
    {
        Remember("t.work");
        var (a, _) = Copy("copy-a");
        var (b, _) = Copy("copy-b");
        var seen = new List<string>();
        a.Subscribe("t:*", (e, _) => { lock (seen) seen.Add(e.Id); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.work" });
        b.Subscribe("t:*", (e, _) => { lock (seen) seen.Add(e.Id); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.work" });
        await a.StartAsync();
        await b.StartAsync();

        for (var i = 0; i < 20; i++) await (i % 2 == 0 ? a : b).PublishAsync("t:job", new { i });

        Assert.True(await UntilAsync(() => { lock (seen) return seen.Count >= 20; }));
        await Task.Delay(300);
        lock (seen) Assert.Equal(20, seen.Distinct().Count());
        lock (seen) Assert.Equal(20, seen.Count);
    }

    [SkippableFact]
    public async Task AFailingHandler_IsRetried_DeadLettered_ListedReplayedAndDiscarded()
    {
        Remember("t.flaky");
        var (a, _) = Copy("copy-a");
        var attempts = 0;
        var fail = true;
        a.Subscribe("t:*", (e, _) => { Interlocked.Increment(ref attempts); return fail ? throw new InvalidOperationException("nope") : Task.CompletedTask; },
            new CliEventSubscribeOptions { Group = "t.flaky", MaxAttempts = 3 });
        await a.StartAsync();

        await a.PublishAsync("t:bad");

        Assert.True(await UntilAsync(() => Volatile.Read(ref attempts) >= 3 && a.DeadLettersAsync("t.flaky", 1, 50).Result.Total == 1));
        var dead = await a.DeadLettersAsync("t.flaky", 1, 50);
        Assert.Equal(("t:bad", 3, "nope"), (dead.Items[0].Event.Type, dead.Items[0].Attempts, dead.Items[0].Error));
        var stats = await a.TransportStatsAsync();
        Assert.Equal(1, stats.Groups.Single(g => g.Group == "t.flaky").Dead);

        fail = false;
        Assert.Equal(1, await a.ReplayAsync("t.flaky"));
        Assert.True(await UntilAsync(() => Volatile.Read(ref attempts) >= 4 && a.DeadLettersAsync("t.flaky", 1, 50).Result.Total == 0));

        fail = true;
        await a.PublishAsync("t:bad");
        Assert.True(await UntilAsync(() => a.DeadLettersAsync("t.flaky", 1, 50).Result.Total == 1));
        Assert.Equal(1, await a.DiscardAsync("t.flaky"));
        Assert.Equal(0, (await a.DeadLettersAsync("t.flaky", 1, 50)).Total);
    }

    private async Task PublishRawAsync(string key, byte[] body, string? signature, Dictionary<string, object?>? extra = null, string? appId = "someone-else")
    {
        var factory = new ConnectionFactory { Uri = new Uri(Url!) };
        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true));
        var headers = new Dictionary<string, object?>();
        if (signature != null) headers[RabbitEventCodec.SignatureHeader] = signature;
        if (extra != null) foreach (var (k, v) in extra) headers[k] = v;
        await channel.BasicPublishAsync(_exchange, key, false, new BasicProperties { Persistent = true, AppId = appId, MessageId = Guid.NewGuid().ToString(), Headers = headers }, body);
    }

    /// <summary>Messages the broker delivered to a consumer of this test's group queue and never saw acknowledged (rabbitmqctl in the test container).</summary>
    private async Task<int> UnackedAsync(string group)
    {
        var container = Environment.GetEnvironmentVariable("QCLI_TEST_RABBITMQ_CONTAINER");
        Skip.If(string.IsNullOrEmpty(container), "QCLI_TEST_RABBITMQ_CONTAINER names the RabbitMQ container");
        var info = new System.Diagnostics.ProcessStartInfo("docker", $"exec {container} rabbitmqctl list_queues --quiet --formatter json name messages_unacknowledged") { RedirectStandardOutput = true };
        using var process = System.Diagnostics.Process.Start(info)!;
        var text = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return System.Text.Json.JsonDocument.Parse(text).RootElement.EnumerateArray()
            .Where(q => q.GetProperty("name").GetString()!.Contains(_exchange, StringComparison.Ordinal) && q.GetProperty("name").GetString()!.Contains(group, StringComparison.Ordinal))
            .Sum(q => q.GetProperty("messages_unacknowledged").GetInt32());
    }

    private static byte[] CloudEvent(DateTime time) => Encoding.UTF8.GetBytes(CliEventWire.ToCloudEvent(new CliEvent { Type = "t:raw", Source = "plug", Timestamp = time }).ToJsonString());

    [SkippableFact]
    public async Task AMessageWithABadSignature_IsNeverDelivered_ItGoesToTheDeadQueue_AndABroadcastOneIsDropped()
    {
        Remember("t.work");
        var (a, ta) = Copy("copy-a");
        var group = new List<string>();
        var broadcast = new List<string>();
        a.Subscribe("t:*", (e, _) => { lock (group) group.Add(e.Type); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.work" });
        a.Subscribe("t:*", (e, _) => { lock (broadcast) broadcast.Add(e.Type); return Task.CompletedTask; });
        await a.StartAsync();

        await PublishRawAsync("t.raw", CloudEvent(DateTime.UtcNow), new string('0', 64));

        Assert.True(await UntilAsync(() => a.DeadLettersAsync("t.work", 1, 10).Result.Total == 1));
        Assert.Equal("bad signature", (await a.DeadLettersAsync("t.work", 1, 10)).Items[0].Error);
        Assert.True(await UntilAsync(() => ta.DroppedBroadcasts == 1));
        Assert.Empty(group);
        Assert.Empty(broadcast);
    }

    [SkippableFact]
    public async Task SignedMessagesThatCannotBeParsed_AreAlwaysSettled_NeverLeftUnacknowledged()
    {
        // contract 23: a duplicate property throws in the JSON reader, a non-numeric attempts header must not matter
        Remember("t.work");
        var (a, _) = Copy("copy-a");
        a.Subscribe("t:*", (e, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "t.work" });
        await a.StartAsync();
        var duplicate = Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"specversion\":\"1.0\",\"id\":\"d1\",\"type\":\"t:x\",\"source\":\"qcli/x\",\"time\":\"2026-12-25T10:00:00.000Z\"}");
        await PublishRawAsync("t.raw", duplicate, RabbitEventCodec.Sign(Secret, duplicate));
        Assert.True(await UntilAsync(() => a.DeadLettersAsync("t.work", 1, 10).Result.Total == 1), "the unparsable message was never settled");
        await Task.Delay(300);
        Assert.Equal(0, await UnackedAsync("t.work"));
        // the broadcast loop of this copy survived the same message and still delivers
        var (b, _) = Copy("copy-b");
        var got = 0;
        a.Subscribe("t:*", (e, _) => { Interlocked.Increment(ref got); return Task.CompletedTask; });
        await b.StartAsync();
        await b.PublishAsync("t:after");
        Assert.True(await UntilAsync(() => Volatile.Read(ref got) >= 1), "the broadcast loop stopped after an unparsable message");
    }

    [SkippableFact]
    public async Task AMessageWithANonNumericAttemptsHeader_IsDelivered_AndCountedFromZero()
    {
        Remember("t.work");
        var (a, _) = Copy("copy-a");
        var seen = 0;
        a.Subscribe("t:*", (e, _) => { Interlocked.Increment(ref seen); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.work" });
        await a.StartAsync();
        var body = CloudEvent(DateTime.UtcNow);
        await PublishRawAsync("t.raw", body, RabbitEventCodec.Sign(Secret, body), new Dictionary<string, object?> { [RabbitEventCodec.AttemptsHeader] = "not-a-number" });
        Assert.True(await UntilAsync(() => Volatile.Read(ref seen) == 1));
        Assert.Equal(0, await UnackedAsync("t.work"));
    }

    [SkippableFact]
    public async Task AMessageThatIsNotACloudEvent_GoesToTheDeadQueue()
    {
        Remember("t.work");
        var (a, _) = Copy("copy-a");
        a.Subscribe("t:*", (e, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "t.work" });
        await a.StartAsync();
        var body = Encoding.UTF8.GetBytes("{\"hello\":\"world\"}");

        await PublishRawAsync("t.raw", body, RabbitEventCodec.Sign(Secret, body));

        Assert.True(await UntilAsync(() => a.DeadLettersAsync("t.work", 1, 10).Result.Total == 1));
        Assert.Equal("not a CloudEvents message", (await a.DeadLettersAsync("t.work", 1, 10)).Items[0].Error);
    }

    [SkippableFact]
    public async Task ASignedBroadcastOlderThanFiveMinutes_IsDropped()
    {
        var (a, ta) = Copy("copy-a");
        var seen = new List<string>();
        a.Subscribe("t:*", (e, _) => { lock (seen) seen.Add(e.Type); return Task.CompletedTask; });
        await a.StartAsync();
        var old = CloudEvent(DateTime.UtcNow.AddMinutes(-6));
        await PublishRawAsync("t.raw", old, RabbitEventCodec.Sign(Secret, old));
        var fresh = CloudEvent(DateTime.UtcNow);
        await PublishRawAsync("t.raw", fresh, RabbitEventCodec.Sign(Secret, fresh));

        Assert.True(await UntilAsync(() => { lock (seen) return seen.Count == 1; }));
        Assert.Equal(1, ta.DroppedBroadcasts);
    }

    private static string RunDocker(string container, params string[] args)
    {
        var info = new System.Diagnostics.ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "exec", container }.Concat(args)) info.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(info)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        return output;
    }

    [SkippableFact]
    public async Task AfterTheBrokerClosesEveryConnection_TheTransportReconnects_AndDeclaresItsTopologyAgain()
    {
        var container = Environment.GetEnvironmentVariable("QCLI_TEST_RABBITMQ_CONTAINER");
        Skip.If(string.IsNullOrEmpty(container), "QCLI_TEST_RABBITMQ_CONTAINER (the broker's docker container) is not set");
        Remember("t.work");
        var (a, _) = Copy("copy-a");
        var (b, _) = Copy("copy-b");
        var seen = new List<string>();
        a.Subscribe("t:*", (e, _) => { lock (seen) seen.Add(e.Type); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.work" });
        await a.StartAsync();
        await b.StartAsync();
        await b.PublishAsync("t:before");
        Assert.True(await UntilAsync(() => { lock (seen) return seen.Count == 1; }));

        RunDocker(container!, "rabbitmqctl", "close_all_connections", "test");
        // while the connection is down a publish is refused at once; once it is back it works
        // a publish while the connection is down is refused (the bus keeps it for the caller); once it is back, events flow again to the group
        Assert.True(await UntilAsync(() =>
        {
            try { b.PublishAsync("t:after").GetAwaiter().GetResult(); }
            catch { return false; }
            lock (seen) return seen.Contains("t:after");
        }, 30000));
    }

    [SkippableFact]
    public async Task WhenTheGroupQueueIsDeleted_TheConsumerIsCancelled_AndTheTransportStartsOverWithItsTopology()
    {
        Remember("t.work");
        var (a, _) = Copy("copy-a");
        var seen = new List<string>();
        a.Subscribe("t:*", (e, _) => { lock (seen) seen.Add(e.Type); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.work" });
        await a.StartAsync();
        await a.PublishAsync("t:before");
        Assert.True(await UntilAsync(() => { lock (seen) return seen.Count == 1; }));

        var factory = new ConnectionFactory { Uri = new Uri(Url!) };
        await using (var connection = await factory.CreateConnectionAsync())
        await using (var channel = await connection.CreateChannelAsync())
            await channel.QueueDeleteAsync($"{_exchange}.t.work", false, false);

        Assert.True(await UntilAsync(() => { try { a.PublishAsync("t:after").GetAwaiter().GetResult(); } catch { return false; } lock (seen) return seen.Contains("t:after"); }, 20000));
    }

    [SkippableFact]
    public async Task WhenThePublisherChannelIsClosedByTheBroker_TheTransportReconnectsAndPublishesAgain()
    {
        Remember("t.work");
        var (a, _) = Copy("copy-a");
        var seen = new List<string>();
        a.Subscribe("t:*", (e, _) => { lock (seen) seen.Add(e.Type); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.work" });
        await a.StartAsync();
        await a.PublishAsync("t:before");
        Assert.True(await UntilAsync(() => { lock (seen) return seen.Count == 1; }));

        // deleting the exchange closes the publisher's channel with a 404 on its next publish; the connection stays up
        var factory = new ConnectionFactory { Uri = new Uri(Url!) };
        await using (var connection = await factory.CreateConnectionAsync())
        await using (var channel = await connection.CreateChannelAsync())
            await channel.ExchangeDeleteAsync(_exchange);
        try { await a.PublishAsync("t:probe"); } catch { /* the channel closes with this publish */ }

        Assert.True(await UntilAsync(() => { try { a.PublishAsync("t:after").GetAwaiter().GetResult(); } catch { return false; } lock (seen) return seen.Contains("t:after"); }, 30000));
    }

    private sealed class NoopHost(string id) : ICliEventTransportHost
    {
        public string InstanceId => id;
        public Task DeliverBroadcastAsync(CliEvent e, CancellationToken ct = default) => Task.CompletedTask;
        public void LogWarning(string message, Exception? error = null) { }
        public void LogError(string message, Exception? error = null) { }
        public void HealthOk() { }
        public void HealthFailing(string message) { }
    }

    private async Task<bool> MarkerExistsAsync(string group)
    {
        var factory = new ConnectionFactory { Uri = new Uri(Url!) };
        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        try
        {
            await channel.QueueDeclarePassiveAsync($"{_exchange}.paused.{group}");
            return true;
        }
        catch (RabbitMQ.Client.Exceptions.OperationInterruptedException)
        {
            return false;
        }
    }

    /// <summary>Section 32: the paused state is a marker queue in the broker, read by a copy that starts later; two pauses of different groups at the same moment both hold.</summary>
    [SkippableFact]
    public async Task APause_IsAMarkerQueueInTheBroker_TwoConcurrentPausesBothHold_AndARestartedCopyReadsThem()
    {
        Remember("t.one", "t.two");
        var seen = 0;
        CliEventBus Make(string id)
        {
            var (bus, _) = Copy(id);
            foreach (var g in new[] { "t.one", "t.two" })
                bus.Subscribe("t:*", (_, _) => { Interlocked.Increment(ref seen); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = g });
            return bus;
        }
        var a = Make("copy-a");
        var b = Make("copy-b");
        await a.StartAsync();
        await b.StartAsync();
        var results = await Task.WhenAll(a.SetGroupStateAsync("t.one", true), b.SetGroupStateAsync("t.two", true));
        Assert.All(results, r => Assert.True(r.Durable));
        Assert.True(await MarkerExistsAsync("t.one"));
        Assert.True(await MarkerExistsAsync("t.two"));
        // a copy that starts later (or restarts) reads both
        await b.DisposeAsync();
        var c = Make("copy-c");
        await c.StartAsync();
        Assert.True(await UntilAsync(() => c.ListGroupsAsync().GetAwaiter().GetResult().Count(g => g.State == "paused") == 2));
        await c.PublishAsync("t:x");
        await Task.Delay(500);
        Assert.Equal(0, Volatile.Read(ref seen));
        await c.SetGroupStateAsync("t.one", false);
        Assert.False(await MarkerExistsAsync("t.one"));
        Assert.True(await MarkerExistsAsync("t.two"));
        // the second one is still paused on the copy that did not resume it
        Assert.True(await UntilAsync(() => a.ListGroupsAsync().GetAwaiter().GetResult().Single(g => g.Group == "t.two").State == "paused"));
    }

    /// <summary>Section 32: a state that cannot be read at start means no consumer: a paused group never consumes meanwhile, and the next read starts it when it is running.</summary>
    [SkippableFact]
    public async Task AGroupWhoseStateCannotBeRead_ConsumesNothing_UntilItIsRead()
    {
        Remember("t.blind");
        var seen = 0;
        var blind = true;
        var (paused, _) = Copy("copy-p");
        paused.Subscribe("t:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "t.blind" });
        await paused.StartAsync();
        await paused.SetGroupStateAsync("t.blind", true);
        var (b, _) = Copy("copy-b", o =>
        {
            o.StateRefresh = TimeSpan.FromMilliseconds(300);
            o.StateReadHook = _ => blind ? throw new InvalidOperationException("the broker refused the read") : Task.CompletedTask;
        });
        b.Subscribe("t:*", (_, _) => { Interlocked.Increment(ref seen); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "t.blind" });
        await b.StartAsync();
        for (var i = 0; i < 20; i++) await paused.PublishAsync("t:x", new { i });
        await Task.Delay(1000);
        Assert.Equal(0, Volatile.Read(ref seen));
        // readable again, still paused: still nothing
        blind = false;
        await Task.Delay(800);
        Assert.Equal(0, Volatile.Read(ref seen));
        await paused.SetGroupStateAsync("t.blind", false);
        // the other copy shares the queue and may have drained what waited: after it followed (its read, 300 ms) new events reach it too
        await Task.Delay(1500);
        for (var i = 0; i < 40; i++) await paused.PublishAsync("t:y", new { i });
        Assert.True(await UntilAsync(() => Volatile.Read(ref seen) >= 1));
    }
}

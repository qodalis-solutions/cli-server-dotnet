using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Plugin.Events.RabbitMq;

/// <summary>Options of <see cref="RabbitEventTransport"/> (settings <c>url</c>, <c>secret</c>, <c>exchange</c> and <c>prefetch</c>).</summary>
public sealed class RabbitEventTransportOptions
{
    /// <summary><c>amqp://user:password@host:5672</c> (<c>amqps://</c> for TLS).</summary>
    public string Url { get; set; } = "";

    /// <summary>At least 32 characters, the same on every copy (contract 3A.5).</summary>
    public string Secret { get; set; } = "";

    /// <summary>The topic exchange and the prefix of the queues; <c>qcli.events</c> for a transport built by hand; the plugin sets <c>qcli.events.&lt;deployment id&gt;</c>.</summary>
    public string Exchange { get; set; } = "qcli.events";

    /// <summary>Unacknowledged messages per group consumer when the group sets no <c>Parallel</c>.</summary>
    public int Prefetch { get; set; } = 10;

    /// <summary>The four retry delays (5 s, 30 s, 3 min, 18 min); tests shorten them, with an exchange of their own.</summary>
    public TimeSpan[] RetryDelays { get; set; } = [.. CliEventGroups.RetryDelays];

    public TimeSpan HandlerTimeout { get; set; } = CliEventGroups.HandlerTimeout;
    public TimeSpan PublishTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan ReconnectMin { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a delivery that could not be moved to its retry queue waits before it goes back to the broker (no hot loop).</summary>
    public TimeSpan RequeueDelay { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan ReconnectMax { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long <c>StopAsync</c> waits for running handlers.</summary>
    public TimeSpan StopWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>A broadcast message older than this (by its signed <c>time</c>) is dropped: a replayed old message does nothing.</summary>
    public TimeSpan MaxBroadcastAge { get; set; } = TimeSpan.FromMinutes(5);

    public TimeProvider Time { get; set; } = TimeProvider.System;
}

/// <summary>
/// The RabbitMQ events transport (contract section 6, signed messages 3A.5): a topic exchange, a durable queue per group with retry queues (TTL and dead-lettering
/// back to the group queue) and a dead queue, an exclusive queue per copy for the broadcast. Messages are CloudEvents 1.0 documents signed with an HMAC; an
/// unsigned or foreign message is never delivered.
/// </summary>
public sealed class RabbitEventTransport : ICliEventTransport, ICliEventIdle, IAsyncDisposable
{
    /// <summary>Names of the four retry queues, by the delay they hold a failed delivery.</summary>
    public static readonly string[] RetrySuffixes = ["5s", "30s", "3m", "18m"];

    private const int MaxListedDead = 200, MaxErrorChars = 2000;

    private sealed class Runtime(CliEventGroup group)
    {
        public CliEventGroup Group { get; } = group;
        public IChannel? Channel;
        public string? ConsumerTag;
        public int InFlight;
        public readonly List<(BasicDeliverEventArgs Message, CliEvent Event)> Buffer = [];
        public bool BatchRunning, DrainScheduled;
        public string? LastDeliveredAt;
    }

    private readonly RabbitEventTransportOptions _o;
    private readonly object _lock = new();
    private readonly Dictionary<string, Runtime> _groups = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _running = [];
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private ICliEventTransportHost? _host;
    private IConnection? _connection;
    private IChannel? _publisher, _admin, _instanceChannel;
    private CancellationTokenSource? _cts;
    private volatile bool _stopped = true;
    private TimeSpan _backoff;
    private int _reconnectScheduled;

    /// <summary>Broadcast messages dropped for a bad signature or an old time (counted, never delivered).</summary>
    public int DroppedBroadcasts;

    public RabbitEventTransport(RabbitEventTransportOptions options)
    {
        _o = options;
        if (string.IsNullOrWhiteSpace(options.Url)) throw new ArgumentException("events-rabbitmq: the broker url is required");
        if (string.IsNullOrEmpty(options.Secret) || options.Secret.Length < 32) throw new ArgumentException("events-rabbitmq: the secret must be at least 32 characters");
        if (options.RetryDelays.Length != 4) throw new ArgumentException("events-rabbitmq: four retry delays");
        _backoff = options.ReconnectMin;
    }

    /// <inheritdoc />
    public string Name => "rabbitmq";

    /// <inheritdoc />
    public bool Durable => true;

    private string Exchange => _o.Exchange;
    private string GroupQueue(string group) => $"{Exchange}.{group}";
    private string RetryQueue(string group, int index) => $"{GroupQueue(group)}.retry.{RetrySuffixes[index]}";
    private string DeadQueue(string group) => $"{GroupQueue(group)}.dead";
    private string InstanceQueue => $"{Exchange}.instance.{_host!.InstanceId}";

    private static string Cut(Exception e) => e.Message.Length > MaxErrorChars ? e.Message[..MaxErrorChars] : e.Message;

    // ------------------------------------------------------------------ connection

    /// <inheritdoc />
    public async Task StartAsync(ICliEventTransportHost host, CancellationToken ct = default)
    {
        _host = host;
        _stopped = false;
        _cts = new CancellationTokenSource();
        await ConnectOnceAsync();
    }

    private async Task ConnectOnceAsync()
    {
        if (_stopped) return;
        await _connectGate.WaitAsync();
        try
        {
            if (_connection != null || _stopped) return;
            await OpenAsync();
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private async Task OpenAsync()
    {
        IConnection? connection = null;
        try
        {
            var factory = new ConnectionFactory { Uri = new Uri(_o.Url), AutomaticRecoveryEnabled = false, TopologyRecoveryEnabled = false };
            connection = await factory.CreateConnectionAsync();
            var opened = connection;
            connection.ConnectionShutdownAsync += (_, _) =>
            {
                OnClosed(opened);
                return Task.CompletedTask;
            };
            _connection = connection;
            _publisher = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));
            _admin = await connection.CreateChannelAsync();
            // A publisher or admin channel the broker closes on its own (the exchange was deleted, a queue declared with other arguments) is not
            // restored by itself: closing the connection runs the reconnect, which opens every channel and declares the topology again
            WatchChannel(_publisher, opened);
            WatchChannel(_admin, opened);
            await _admin.ExchangeDeclareAsync(Exchange, ExchangeType.Topic, durable: true);
            await OpenInstanceQueueAsync(connection);
            Runtime[] runtimes;
            lock (_lock) runtimes = [.. _groups.Values];
            foreach (var runtime in runtimes) await AttachAsync(runtime);
            _backoff = _o.ReconnectMin;
            _host?.HealthOk();
        }
        catch (Exception ex)
        {
            var message = $"the events broker is not reachable: {Cut(ex)}";
            _host?.LogWarning(message, ex);
            _host?.HealthFailing(message);
            await TeardownAsync(connection);
            ScheduleReconnect();
        }
    }

    private void WatchChannel(IChannel channel, IConnection owner) => channel.ChannelShutdownAsync += (_, args) =>
    {
        if (!_stopped && args.Initiator != ShutdownInitiator.Application) OnClosed(owner);
        return Task.CompletedTask;
    };

    private void OnClosed(IConnection connection)
    {
        if (!ReferenceEquals(_connection, connection) || _stopped) return;
        _ = Task.Run(async () =>
        {
            await TeardownAsync(connection);
            if (_stopped) return;
            _host?.HealthFailing("the events broker connection closed");
            ScheduleReconnect();
        });
    }

    private async Task TeardownAsync(IConnection? connection)
    {
        if (connection != null && ReferenceEquals(_connection, connection)) _connection = null;
        _publisher = null;
        _admin = null;
        _instanceChannel = null;
        lock (_lock)
        {
            foreach (var r in _groups.Values)
            {
                r.Channel = null;
                r.ConsumerTag = null;
                r.Buffer.Clear();
            }
        }
        if (connection != null)
        {
            try
            {
                await connection.CloseAsync();
            }
            catch (Exception)
            {
                // already closed
            }
            connection.Dispose();
        }
    }

    private static async Task CloseConnectionAsync(IConnection connection)
    {
        try
        {
            await connection.CloseAsync();
        }
        catch (Exception)
        {
            // already closed
        }
    }

    private void ScheduleReconnect()
    {
        if (_stopped || Interlocked.Exchange(ref _reconnectScheduled, 1) == 1) return;
        var delay = _backoff;
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _o.ReconnectMax.Ticks));
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, _cts!.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                Interlocked.Exchange(ref _reconnectScheduled, 0);
            }
            await ConnectOnceAsync();
        });
    }

    /// <summary>A consumer channel that closed alone (a channel-level error of the broker): opened again with its consumer, after a moment.</summary>
    private void RestoreLater(string what, Func<Task> restore)
    {
        _host?.LogWarning($"the events broker closed the channel of {what}: opening it again");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_o.ReconnectMin, _cts!.Token);
                if (_stopped || _connection == null) return;
                await restore();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _host?.LogWarning($"opening the channel of {what} again failed: {ex.Message}", ex);
                RestoreLater(what, restore);
            }
        });
    }

    private (IChannel Publisher, IChannel Admin) Connected() =>
        _connection != null && _publisher != null && _admin != null ? (_publisher, _admin) : throw new InvalidOperationException("the events broker is not connected");

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_stopped) return;
        _stopped = true;
        _cts?.Cancel();
        Runtime[] runtimes;
        lock (_lock) runtimes = [.. _groups.Values];
        foreach (var r in runtimes)
        {
            try
            {
                if (r.Channel != null && r.ConsumerTag != null) await r.Channel.BasicCancelAsync(r.ConsumerTag, cancellationToken: CancellationToken.None);
            }
            catch (Exception)
            {
                // closing anyway
            }
        }
        Task[] running;
        lock (_lock) running = [.. _running];
        try
        {
            await Task.WhenAll(running).WaitAsync(_o.StopWait, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // unacknowledged messages go back to the broker with the connection
        }
        var connection = _connection;
        _connection = null;
        await TeardownAsync(connection);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await StopAsync();

    /// <summary>Completes when no handler of this copy is running.</summary>
    public async Task IdleAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_lock) running = [.. _running];
            if (running.Length == 0 && Volatile.Read(ref _broadcastsPending) == 0) return;
            if (running.Length == 0)
            {
                await Task.Delay(5);
                continue;
            }
            await Task.WhenAll(running.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)));
        }
    }

    private void Track(Task task)
    {
        lock (_lock) _running.Add(task);
        _ = task.ContinueWith(t =>
        {
            lock (_lock) _running.Remove(t);
        }, TaskScheduler.Default);
    }

    // ------------------------------------------------------------------ publishing

    /// <inheritdoc />
    public async Task PublishAsync(IReadOnlyList<CliEvent> events, CancellationToken ct = default)
    {
        var (publisher, _) = Connected();
        foreach (var e in events)
        {
            var body = RabbitEventCodec.Encode(e);
            var props = new BasicProperties
            {
                Persistent = true,
                MessageId = e.Id,
                AppId = _host!.InstanceId,
                ContentType = RabbitEventCodec.ContentType,
                Timestamp = new AmqpTimestamp(new DateTimeOffset(DateTime.SpecifyKind(e.Timestamp, DateTimeKind.Utc)).ToUnixTimeSeconds()),
                Headers = new Dictionary<string, object?> { [RabbitEventCodec.SignatureHeader] = RabbitEventCodec.Sign(_o.Secret, body) },
            };
            await ConfirmAsync(publisher, Exchange, CliEventWire.RoutingKey(e.Type), props, body, ct);
        }
    }

    /// <summary>Publishes on the confirm channel; completes on the broker's confirm, throws on a nack or after the publish timeout.</summary>
    private async Task ConfirmAsync(IChannel channel, string exchange, string key, BasicProperties props, byte[] body, CancellationToken ct)
    {
        await _publishGate.WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_o.PublishTimeout);
            try
            {
                await channel.BasicPublishAsync(exchange, key, mandatory: false, basicProperties: props, body: body, cancellationToken: timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"the events broker did not confirm within {(int)_o.PublishTimeout.TotalSeconds} seconds");
            }
        }
        finally
        {
            _publishGate.Release();
        }
    }

    /// <summary>A message to a queue through the default exchange (retry, dead, replay), keeping its body and signature.</summary>
    private async Task ToQueueAsync(string queue, ReadOnlyMemory<byte> content, IReadOnlyBasicProperties original, Dictionary<string, object?> extra)
    {
        var (publisher, _) = Connected();
        var headers = new Dictionary<string, object?>();
        if (original.Headers != null)
            foreach (var (k, v) in original.Headers)
                if (k != "x-death" && !k.StartsWith("x-first-death", StringComparison.Ordinal) && k != "x-last-death-reason") headers[k] = v;
        foreach (var (k, v) in extra) headers[k] = v;
        var props = new BasicProperties { Persistent = true, MessageId = original.MessageId, AppId = original.AppId, ContentType = RabbitEventCodec.ContentType, Headers = headers };
        await ConfirmAsync(publisher, "", queue, props, content.ToArray(), CancellationToken.None);
    }

    // ------------------------------------------------------------------ the broadcast queue of this copy

    private async Task OpenInstanceQueueAsync(IConnection connection)
    {
        var channel = await connection.CreateChannelAsync();
        _instanceChannel = channel;
        channel.ChannelShutdownAsync += (_, args) =>
        {
            if (!_stopped && args.Initiator != ShutdownInitiator.Application && ReferenceEquals(_instanceChannel, channel) && _connection != null)
                RestoreLater("the broadcast queue", () => OpenInstanceQueueAsync(_connection!));
            return Task.CompletedTask;
        };
        var queue = InstanceQueue;
        await channel.QueueDeclareAsync(queue, durable: false, exclusive: true, autoDelete: true);
        await channel.QueueBindAsync(queue, Exchange, "#");
        var consumer = new AsyncEventingBasicConsumer(channel);
        // Broadcasts are delivered in the order they arrive, one at a time, through a bounded queue (a burst waits at the consumer instead of
        // running thousands of handlers at once); the body is copied because the library reuses its buffer after the callback returns
        var inbox = EnsureBroadcastLoop();
        consumer.ReceivedAsync += async (_, ea) =>
        {
            var message = new Broadcast(ea.BasicProperties.AppId, RabbitEventCodec.HeaderText(ea.BasicProperties.Headers, RabbitEventCodec.SignatureHeader), ea.Body.ToArray());
            Interlocked.Increment(ref _broadcastsPending);
            try
            {
                await inbox.Writer.WriteAsync(message, _cts?.Token ?? CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Decrement(ref _broadcastsPending); // stopping
            }
        };
        await channel.BasicConsumeAsync(queue, autoAck: true, consumer);
    }

    private sealed record Broadcast(string? AppId, string? Signature, byte[] Body);

    private System.Threading.Channels.Channel<Broadcast>? _broadcastInbox;
    private int _broadcastsPending;

    private System.Threading.Channels.Channel<Broadcast> EnsureBroadcastLoop()
    {
        lock (_lock)
        {
            if (_broadcastInbox != null) return _broadcastInbox;
            var inbox = _broadcastInbox = System.Threading.Channels.Channel.CreateBounded<Broadcast>(new System.Threading.Channels.BoundedChannelOptions(1000)
            {
                SingleReader = true, FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait,
            });
            // Not tracked (it lives as long as the transport); what it still has to deliver is counted in _broadcastsPending, which IdleAsync waits for
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var message in inbox.Reader.ReadAllAsync(_cts?.Token ?? CancellationToken.None))
                    {
                        try
                        {
                            await OnBroadcastAsync(message);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // one bad message never ends the loop
                            _host?.LogWarning($"a broadcast message could not be processed: {Cut(ex)}", ex);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _broadcastsPending);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });
            return inbox;
        }
    }

    private async Task OnBroadcastAsync(Broadcast ea)
    {
        if (ea.AppId == _host!.InstanceId) return;
        var body = ea.Body.AsSpan();
        if (!RabbitEventCodec.ValidSignature(_o.Secret, body, ea.Signature))
        {
            var n = Interlocked.Increment(ref DroppedBroadcasts);
            _host.LogWarning($"a broadcast event with a bad signature was dropped ({n} so far)");
            return;
        }
        var e = RabbitEventCodec.Decode(body);
        if (e == null) return;
        // The signature covers the body, including its time, and nothing else is fresh: a signed message older than the limit is a replay
        if (_o.Time.GetUtcNow().UtcDateTime - e.Timestamp > _o.MaxBroadcastAge)
        {
            var n = Interlocked.Increment(ref DroppedBroadcasts);
            _host.LogWarning($"a broadcast event older than {(int)_o.MaxBroadcastAge.TotalSeconds} seconds was dropped ({n} dropped so far)");
            return;
        }
        try
        {
            await _host.DeliverBroadcastAsync(e);
        }
        catch (Exception ex)
        {
            _host.LogWarning($"a broadcast subscriber failed for {e.Type}: {Cut(ex)}", ex);
        }
    }

    // ------------------------------------------------------------------ groups

    /// <inheritdoc />
    public async Task AddGroupAsync(CliEventGroup group, CancellationToken ct = default)
    {
        Runtime? known;
        var runtime = new Runtime(group);
        lock (_lock)
        {
            _groups.TryGetValue(group.Name, out known);
            _groups[group.Name] = runtime;
        }
        if (known != null) await DetachAsync(known);
        // Under the gate a connect holds while it attaches the groups it found: a group added meanwhile is attached by one of the two, never both
        await _connectGate.WaitAsync(ct);
        try
        {
            if (_connection != null && runtime.Channel == null) await AttachAsync(runtime);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RemoveGroupAsync(string name, CancellationToken ct = default)
    {
        Runtime? runtime;
        lock (_lock)
        {
            if (!_groups.Remove(name, out runtime)) return;
        }
        await DetachAsync(runtime);
    }

    private static async Task DetachAsync(Runtime runtime)
    {
        var channel = runtime.Channel;
        var tag = runtime.ConsumerTag;
        runtime.Channel = null;
        runtime.ConsumerTag = null;
        lock (runtime.Buffer) runtime.Buffer.Clear();
        try
        {
            if (channel != null && tag != null) await channel.BasicCancelAsync(tag);
            if (channel != null) await channel.CloseAsync();
        }
        catch (Exception)
        {
            // the channel is gone
        }
    }

    /// <summary>Declares the queues of a group and starts consuming its queue.</summary>
    private async Task AttachAsync(Runtime runtime)
    {
        var group = runtime.Group;
        var (_, admin) = Connected();
        var queue = GroupQueue(group.Name);
        await admin.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false);
        await admin.QueueBindAsync(queue, Exchange, CliEventWire.BindingKey(group.Pattern));
        for (var i = 0; i < RetrySuffixes.Length; i++)
        {
            await admin.QueueDeclareAsync(RetryQueue(group.Name, i), durable: true, exclusive: false, autoDelete: false, arguments: new Dictionary<string, object?>
            {
                ["x-message-ttl"] = (int)_o.RetryDelays[i].TotalMilliseconds, ["x-dead-letter-exchange"] = "", ["x-dead-letter-routing-key"] = queue,
            });
        }
        await admin.QueueDeclareAsync(DeadQueue(group.Name), durable: true, exclusive: false, autoDelete: false);
        var channel = await _connection!.CreateChannelAsync();
        channel.ChannelShutdownAsync += (_, args) =>
        {
            // Still this runtime's channel (not replaced or detached): the consumer is gone with it
            if (_stopped || args.Initiator == ShutdownInitiator.Application || !ReferenceEquals(runtime.Channel, channel)) return Task.CompletedTask;
            lock (_lock)
            {
                if (!_groups.TryGetValue(group.Name, out var current) || !ReferenceEquals(current, runtime)) return Task.CompletedTask;
            }
            runtime.Channel = null;
            runtime.ConsumerTag = null;
            lock (runtime.Buffer) runtime.Buffer.Clear();
            RestoreLater($"the group {group.Name}", async () =>
            {
                bool current;
                lock (_lock) current = _groups.TryGetValue(group.Name, out var r) && ReferenceEquals(r, runtime);
                if (current && runtime.Channel == null) await AttachAsync(runtime);
            });
            return Task.CompletedTask;
        };
        runtime.Channel = channel;
        var prefetch = group.Batch != null ? group.Batch.MaxBatch : group.Parallel > 0 ? group.Parallel : _o.Prefetch;
        await channel.BasicQosAsync(0, (ushort)Math.Clamp(prefetch, 1, ushort.MaxValue), false);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, ea) =>
        {
            OnGroupMessage(runtime, channel, ea);
            return Task.CompletedTask;
        };
        // The broker cancelled the consumer (the queue was deleted): start over on a new connection
        consumer.UnregisteredAsync += async (_, _) =>
        {
            // Our own cancel (detach, stop) clears the tag first
            if (_stopped || runtime.ConsumerTag == null || !ReferenceEquals(runtime.Channel, channel)) return;
            _host?.LogWarning($"the events broker cancelled the consumer of {group.Name}");
            if (_connection is { } c) await CloseConnectionAsync(c);
        };
        runtime.ConsumerTag = await channel.BasicConsumeAsync(queue, autoAck: false, consumer);
    }

    private void OnGroupMessage(Runtime runtime, IChannel channel, BasicDeliverEventArgs ea)
    {
        // Whatever goes wrong before a message reaches its handler, it is settled: sent to the dead queue, never left unacknowledged (contract 23)
        try
        {
            OnGroupMessageCore(runtime, channel, ea);
        }
        catch (Exception ex)
        {
            _host?.LogWarning($"a message of {runtime.Group.Name} could not be processed: {Cut(ex)}", ex);
            Track(DeadRawAsync(runtime, channel, ea, "unprocessable message"));
        }
    }

    private void OnGroupMessageCore(Runtime runtime, IChannel channel, BasicDeliverEventArgs ea)
    {
        var body = ea.Body.Span;
        if (!RabbitEventCodec.ValidSignature(_o.Secret, body, RabbitEventCodec.HeaderText(ea.BasicProperties.Headers, RabbitEventCodec.SignatureHeader)))
        {
            Track(DeadRawAsync(runtime, channel, ea, "bad signature"));
            return;
        }
        var e = RabbitEventCodec.Decode(body);
        if (e == null)
        {
            Track(DeadRawAsync(runtime, channel, ea, CliEventWire.NotACloudEvent));
            return;
        }
        // A binding can match more than the pattern: what does not match is acknowledged and dropped
        if (!CliEventPattern.Matches(e.Type, runtime.Group.Pattern))
        {
            Track(AckAsync(channel, ea));
            return;
        }
        if (runtime.Group.Batch != null)
        {
            lock (runtime.Buffer) runtime.Buffer.Add((ea, e));
            ScheduleDrain(runtime, channel);
            return;
        }
        Track(DeliverAsync(runtime, channel, ea, e));
    }

    private static async Task AckAsync(IChannel channel, BasicDeliverEventArgs ea)
    {
        try
        {
            await channel.BasicAckAsync(ea.DeliveryTag, false);
        }
        catch (Exception)
        {
            // the channel is gone: the broker delivers the message again
        }
    }

    private static async Task NackAsync(IChannel channel, BasicDeliverEventArgs ea)
    {
        try
        {
            await channel.BasicNackAsync(ea.DeliveryTag, false, true);
        }
        catch (Exception)
        {
            // the channel is gone
        }
    }

    private async Task WithTimeoutAsync(Func<Task> call) => await Task.Run(call).WaitAsync(_o.HandlerTimeout, _o.Time);

    private async Task DeliverAsync(Runtime runtime, IChannel channel, BasicDeliverEventArgs ea, CliEvent e)
    {
        Interlocked.Increment(ref runtime.InFlight);
        try
        {
            try
            {
                await WithTimeoutAsync(() => runtime.Group.Handler(e, CancellationToken.None));
            }
            catch (TimeoutException)
            {
                await FailedAsync(runtime, channel, ea, e, new TimeoutException($"the handler took more than {(int)_o.HandlerTimeout.TotalSeconds} seconds"));
                return;
            }
            catch (Exception ex)
            {
                await FailedAsync(runtime, channel, ea, e, ex);
                return;
            }
            await AckAsync(channel, ea);
            runtime.LastDeliveredAt = CliEventWire.FormatTime(_o.Time.GetUtcNow().UtcDateTime);
            _host?.Observe(runtime.Group.Name, CliEventDelivery.Delivered, e);
        }
        finally
        {
            Interlocked.Decrement(ref runtime.InFlight);
        }
    }

    private void ScheduleDrain(Runtime runtime, IChannel channel)
    {
        lock (runtime.Buffer)
        {
            if (runtime.DrainScheduled) return;
            runtime.DrainScheduled = true;
        }
        // What arrived in this turn is one batch; the handler never waits for more
        Track(Task.Run(async () =>
        {
            await Task.Yield();
            lock (runtime.Buffer) runtime.DrainScheduled = false;
            await DrainAsync(runtime, channel);
        }));
    }

    /// <summary>One call of a batch group's handler with what is ready (at most <c>MaxBatch</c>); one at a time.</summary>
    private async Task DrainAsync(Runtime runtime, IChannel channel)
    {
        var batch = runtime.Group.Batch!;
        List<(BasicDeliverEventArgs Message, CliEvent Event)> taken;
        lock (runtime.Buffer)
        {
            if (runtime.BatchRunning || runtime.Buffer.Count == 0) return;
            taken = runtime.Buffer.Take(batch.MaxBatch).ToList();
            runtime.Buffer.RemoveRange(0, taken.Count);
            runtime.BatchRunning = true;
        }
        Interlocked.Add(ref runtime.InFlight, taken.Count);
        try
        {
            Exception? error = null;
            try
            {
                await WithTimeoutAsync(() => batch.Handler([.. taken.Select(t => t.Event)], CancellationToken.None));
            }
            catch (TimeoutException)
            {
                error = new TimeoutException($"the handler took more than {(int)_o.HandlerTimeout.TotalSeconds} seconds");
            }
            catch (Exception ex)
            {
                error = ex;
            }
            if (error == null)
            {
                foreach (var t in taken) await AckAsync(channel, t.Message);
                runtime.LastDeliveredAt = CliEventWire.FormatTime(_o.Time.GetUtcNow().UtcDateTime);
                foreach (var t in taken) _host?.Observe(runtime.Group.Name, CliEventDelivery.Delivered, t.Event);
            }
            else
            {
                // The call fails as a whole: every event of it goes to its retry queue, each counting an attempt
                await Task.WhenAll(taken.Select(t => FailedAsync(runtime, channel, t.Message, t.Event, error)));
            }
        }
        finally
        {
            Interlocked.Add(ref runtime.InFlight, -taken.Count);
            bool more;
            lock (runtime.Buffer)
            {
                runtime.BatchRunning = false;
                more = runtime.Buffer.Count > 0;
            }
            if (more) ScheduleDrain(runtime, channel);
        }
    }

    /// <summary>A failed delivery is republished (confirmed) to the retry queue of its attempt, or to the dead queue, then acknowledged.</summary>
    private async Task FailedAsync(Runtime runtime, IChannel channel, BasicDeliverEventArgs ea, CliEvent e, Exception error)
    {
        var attempts = RabbitEventCodec.HeaderInt(ea.BasicProperties.Headers, RabbitEventCodec.AttemptsHeader) + 1;
        var text = Cut(error);
        var headers = new Dictionary<string, object?>
        {
            [RabbitEventCodec.AttemptsHeader] = attempts, [RabbitEventCodec.ErrorHeader] = text, [RabbitEventCodec.FailedAtHeader] = CliEventWire.FormatTime(_o.Time.GetUtcNow().UtcDateTime),
        };
        var group = runtime.Group;
        _host?.Observe(group.Name, CliEventDelivery.Failed, e, text);
        _host?.Observe(group.Name, attempts >= group.MaxAttempts ? CliEventDelivery.Dead : CliEventDelivery.Retried, e);
        try
        {
            if (attempts >= group.MaxAttempts)
            {
                await ToQueueAsync(DeadQueue(group.Name), ea.Body, ea.BasicProperties, headers);
                _host?.LogError($"event {e.Type} ({e.Id}) is a dead letter of {group.Name}: {text}", error);
            }
            else
            {
                await ToQueueAsync(RetryQueue(group.Name, Math.Min(attempts, RetrySuffixes.Length) - 1), ea.Body, ea.BasicProperties, headers);
            }
            await AckAsync(channel, ea);
        }
        catch (Exception ex)
        {
            // The broker did not take it: it stays with the broker and is delivered again
            _host?.LogWarning($"could not move the failed delivery of {e.Type} to its retry queue: {ex.Message}", ex);
            // Not at once: a broker that refuses the republish would hand the message back in a hot loop
            await Task.Delay(_o.RequeueDelay, _o.Time);
            await NackAsync(channel, ea);
        }
    }

    /// <summary>A message that is not ours to deliver goes to the group's dead queue with the reason.</summary>
    private async Task DeadRawAsync(Runtime runtime, IChannel channel, BasicDeliverEventArgs ea, string error)
    {
        var headers = new Dictionary<string, object?>
        {
            [RabbitEventCodec.AttemptsHeader] = RabbitEventCodec.HeaderInt(ea.BasicProperties.Headers, RabbitEventCodec.AttemptsHeader), [RabbitEventCodec.ErrorHeader] = error,
            [RabbitEventCodec.FailedAtHeader] = CliEventWire.FormatTime(_o.Time.GetUtcNow().UtcDateTime),
        };
        try
        {
            await ToQueueAsync(DeadQueue(runtime.Group.Name), ea.Body, ea.BasicProperties, headers);
            await AckAsync(channel, ea);
            _host?.LogWarning($"a message for {runtime.Group.Name} went to its dead queue: {error}");
        }
        catch (Exception)
        {
            await NackAsync(channel, ea);
        }
    }

    // ------------------------------------------------------------------ stats and dead letters

    /// <inheritdoc />
    public async Task<CliEventTransportStats> StatsAsync(CancellationToken ct = default)
    {
        Runtime[] runtimes;
        lock (_lock) runtimes = [.. _groups.Values.OrderBy(r => r.Group.Name, StringComparer.Ordinal)];
        var groups = new List<CliEventGroupStats>();
        foreach (var r in runtimes)
        {
            var pending = 0;
            var dead = 0;
            if (_connection != null)
            {
                try
                {
                    // A channel of its own: a passive declare of a missing queue closes the channel
                    await using var probe = await _connection.CreateChannelAsync(cancellationToken: ct);
                    pending = (int)(await probe.QueueDeclarePassiveAsync(GroupQueue(r.Group.Name), ct)).MessageCount;
                    for (var i = 0; i < RetrySuffixes.Length; i++) pending += (int)(await probe.QueueDeclarePassiveAsync(RetryQueue(r.Group.Name, i), ct)).MessageCount;
                    dead = (int)(await probe.QueueDeclarePassiveAsync(DeadQueue(r.Group.Name), ct)).MessageCount;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _host?.LogWarning($"reading the queues of {r.Group.Name} failed: {ex.Message}", ex);
                }
            }
            groups.Add(new CliEventGroupStats
            {
                Group = r.Group.Name, Pattern = r.Group.Pattern, Source = r.Group.Source, Pending = pending, InFlight = Volatile.Read(ref r.InFlight), Dead = dead, LastDeliveredAt = r.LastDeliveredAt,
            });
        }
        return new CliEventTransportStats { Name = Name, Durable = true, Groups = groups };
    }

    private sealed record Held(IChannel Channel, List<BasicGetResult> Messages, int Total);

    /// <summary>The dead queue's messages, held unacknowledged on a channel of their own (closing it puts them back).</summary>
    private async Task<Held?> HoldDeadAsync(string group, int limit, CancellationToken ct)
    {
        if (_connection == null) throw new InvalidOperationException("the events broker is not connected");
        var channel = await _connection.CreateChannelAsync(cancellationToken: ct);
        try
        {
            var total = (int)(await channel.QueueDeclarePassiveAsync(DeadQueue(group), ct)).MessageCount;
            var messages = new List<BasicGetResult>();
            while (messages.Count < Math.Min(total, limit))
            {
                var next = await channel.BasicGetAsync(DeadQueue(group), false, ct);
                if (next == null) break;
                messages.Add(next);
            }
            return new Held(channel, messages, total);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // the queue does not exist (no copy ever subscribed this group)
            await channel.DisposeAsync();
            return null;
        }
    }

    private static string IdOf(BasicGetResult msg) => RabbitEventCodec.Decode(msg.Body.Span)?.Id ?? msg.BasicProperties.MessageId ?? "";

    /// <inheritdoc />
    public async Task<(IReadOnlyList<CliEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default)
    {
        var held = await HoldDeadAsync(group, MaxListedDead, ct);
        if (held == null) return ([], 0);
        try
        {
            var letters = held.Messages.Select(m =>
            {
                var headers = m.BasicProperties.Headers;
                var e = RabbitEventCodec.Decode(m.Body.Span) ?? new CliEvent { Type = "unknown", Source = "unknown", Id = m.BasicProperties.MessageId ?? Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow };
                return new CliEventDeadLetter
                {
                    Id = e.Id, Group = group, Event = e, Attempts = RabbitEventCodec.HeaderInt(headers, RabbitEventCodec.AttemptsHeader),
                    Error = RabbitEventCodec.HeaderText(headers, RabbitEventCodec.ErrorHeader) ?? "", FailedAt = RabbitEventCodec.HeaderText(headers, RabbitEventCodec.FailedAtHeader) ?? "",
                };
            }).OrderByDescending(l => l.FailedAt, StringComparer.Ordinal).ToList();
            var from = Math.Max(0, (page - 1) * size);
            return (letters.Skip(from).Take(size).ToList(), held.Total);
        }
        finally
        {
            await held.Channel.DisposeAsync();
        }
    }

    /// <inheritdoc />
    public async Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default)
    {
        // A group queue that does not exist would swallow the message: look first
        if (_connection == null) throw new InvalidOperationException("the events broker is not connected");
        await using (var probe = await _connection.CreateChannelAsync(cancellationToken: ct))
        {
            try
            {
                await probe.QueueDeclarePassiveAsync(GroupQueue(group), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return 0;
            }
        }
        return await SettleAsync(group, ids, async m =>
        {
            await ToQueueAsync(GroupQueue(group), m.Body, m.BasicProperties, new Dictionary<string, object?> { [RabbitEventCodec.AttemptsHeader] = 0 });
        }, ct);
    }

    /// <inheritdoc />
    public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => SettleAsync(group, ids, _ => Task.CompletedTask, ct);

    /// <summary>Takes the chosen dead letters (all when <paramref name="ids"/> is omitted), does <paramref name="act"/> for each and acknowledges it; the rest go back.</summary>
    private async Task<int> SettleAsync(string group, IReadOnlyList<string>? ids, Func<BasicGetResult, Task> act, CancellationToken ct)
    {
        var held = await HoldDeadAsync(group, 10_000, ct);
        if (held == null) return 0;
        var wanted = ids?.ToHashSet(StringComparer.Ordinal);
        var done = 0;
        try
        {
            foreach (var m in held.Messages)
            {
                if (wanted != null && !wanted.Contains(IdOf(m))) continue;
                try
                {
                    await act(m);
                    await held.Channel.BasicAckAsync(m.DeliveryTag, false, ct);
                    done++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _host?.LogWarning($"could not settle a dead letter of {group}: {ex.Message}", ex);
                }
            }
        }
        finally
        {
            await held.Channel.DisposeAsync();
        }
        return done;
    }
}

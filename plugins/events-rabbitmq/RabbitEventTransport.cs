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

    /// <summary>Where delayed events wait (contract 28.1): a table of a database (for example <c>EfCoreScheduledEventStore</c>). Without one a delayed publish is refused (409 <c>delay_needs_database</c>).</summary>
    public ICliScheduledEventStore? ScheduledEvents { get; set; }

    /// <summary>
    /// Gives the broker's URL each time the transport connects (instead of <see cref="Url"/>): a connection that cannot be read while the server registers its plugins (a shared settings
    /// store) is read then, and a connection that changed is followed by the next reconnect. A throw is a connection that failed.
    /// </summary>
    public Func<string>? UrlFactory { get; set; }

    /// <summary>
    /// Delayed events wait in the default SQL connection's database when <see cref="ScheduleDatabase"/> names none (the plugin's setting <c>scheduleDatabase</c> empty); without a default
    /// connection or the databases plugin a delayed publish stays refused, quietly. False: only a named database holds them.
    /// </summary>
    public bool ScheduleOnDefaultDatabase { get; set; }

    /// <summary>The name of a database of the databases plugin where delayed events wait (<c>QcliScheduledEvents</c>); used when <see cref="ScheduledEvents"/> is not set. Without either a delayed publish is refused (409 <c>delay_needs_database</c>).</summary>
    public string? ScheduleDatabase { get; set; }

    /// <summary>How often a copy reads the paused groups from the broker again, for the copy that missed <c>events:group-changed</c> (default 60 s).</summary>
    public TimeSpan StateRefresh { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>For tests: runs before a paused state is read from the broker (a throw is a read that failed).</summary>
    internal Func<string, Task>? StateReadHook { get; set; }

    /// <summary>For tests: opens the connection instead of the broker (a fake).</summary>
    internal Func<Task<IConnection>>? ConnectionHook { get; set; }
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

        /// <summary>The paused state of the group was read from the broker: nothing is consumed before it is (section 32).</summary>
        public volatile bool StateKnown;

        /// <summary><c>RatePerSecond</c>: a delivery starts only with a token; what the broker pushed meanwhile waits in <see cref="Rated"/> (at most the prefetch).</summary>
        public CliEventTokenBucket? Bucket;
        public readonly List<(BasicDeliverEventArgs Message, CliEvent Event)> Rated = [];
        public ITimer? RateTimer;
    }

    /// <summary>The internal broadcast announcing a pause or resume (contract 28.2): the other copies read the states again at once.</summary>
    public const string GroupChangedEvent = "events:group-changed";

    private readonly HashSet<string> _paused = new(StringComparer.Ordinal);

    /// <summary>Per group, raised by <see cref="SetGroupStateAsync"/>: a state read that began before a raise is thrown away (guarded by <c>_lock</c>).</summary>
    private readonly Dictionary<string, int> _stateVersions = new(StringComparer.Ordinal);

    private int StateVersion(string group)
    {
        lock (_lock) return _stateVersions.GetValueOrDefault(group);
    }

    private void RaiseStateVersion(string group)
    {
        lock (_lock) _stateVersions[group] = _stateVersions.GetValueOrDefault(group) + 1;
    }
    private ITimer? _stateTimer;

    /// <summary>The delayed events' store, when a database was configured for it.</summary>
    public ICliScheduledEventStore? ScheduledEvents => _o.ScheduledEvents;

    /// <summary>The URL the transport connects with now.</summary>
    internal string CurrentUrl => _o.UrlFactory?.Invoke() ?? _o.Url;

    private double NowMs() => _o.Time.GetTimestamp() * 1000.0 / _o.Time.TimestampFrequency;

    /// <summary>
    /// Unacknowledged messages the broker may hold for the consumer: the group's <c>Parallel</c>; under a rate limit no more than the rate needs (<c>ceil(rate)</c>), so messages do not sit
    /// unacknowledged for long at a low rate, where the broker's consumer timeout could close the channel.
    /// </summary>
    public static int PrefetchOf(CliEventGroup group, int fallback)
    {
        var baseValue = group.Batch != null ? group.Batch.MaxBatch : group.Parallel > 0 ? group.Parallel : fallback;
        return group.RatePerSecond is > 0 ? Math.Max(1, Math.Min(baseValue, (int)Math.Ceiling(group.RatePerSecond.Value))) : baseValue;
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
        if (string.IsNullOrWhiteSpace(options.Url) && options.UrlFactory == null) throw new ArgumentException("events-rabbitmq: the broker url is required");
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

    /// <summary>The durable marker of a paused group: the queue exists while the group is paused and is deleted on resume (section 32). It is bound to nothing and holds no message.</summary>
    private string MarkerQueue(string group) => $"{Exchange}.paused.{group}";
    private string InstanceQueue => $"{Exchange}.instance.{_host!.InstanceId}";

    /// <summary>What a log call may say about a failure: the message cut, without credentials (the broker URL, connection strings, keys). The exception itself is never passed to the log.</summary>
    private string Safe(Exception e) => Qodalis.Cli.Secrets.CliLogSafe.Scrub(Cut(e), [_o.Url]);

    private string Safe(string text) => Qodalis.Cli.Secrets.CliLogSafe.Scrub(text, [_o.Url]);

    private static string Cut(Exception e) => e.Message.Length > MaxErrorChars ? e.Message[..MaxErrorChars] : e.Message;

    // ------------------------------------------------------------------ connection

    /// <inheritdoc />
    public async Task StartAsync(ICliEventTransportHost host, CancellationToken ct = default)
    {
        _host = host;
        _stopped = false;
        _cts = new CancellationTokenSource();
        _stateTimer = _o.Time.CreateTimer(_ => _ = RefreshStatesAsync(), null, _o.StateRefresh, _o.StateRefresh);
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
            if (_o.ConnectionHook is { } open) connection = await open();
            else connection = await new ConnectionFactory { Uri = new Uri(CurrentUrl), AutomaticRecoveryEnabled = false, TopologyRecoveryEnabled = false }.CreateConnectionAsync();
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
            var message = $"the events broker is not reachable: {Safe(ex)}";
            _host?.LogWarning(message);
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
                r.Rated.Clear();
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
                _host?.LogWarning($"opening the channel of {what} again failed: {Safe(ex)}");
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
        _stateTimer?.Dispose();
        _stateTimer = null;
        Runtime[] runtimes;
        lock (_lock) runtimes = [.. _groups.Values];
        foreach (var r in runtimes)
        {
            r.RateTimer?.Dispose();
            r.RateTimer = null;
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
                            _host?.LogWarning($"a broadcast message could not be processed: {Safe(ex)}");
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
        // A pause or resume by another copy (signed and fresh): applied from its own data, whether or not a store exists, then reconciled with the store
        if (e.Type == GroupChangedEvent) _ = ApplyAnnouncementAsync(e);
        try
        {
            await _host.DeliverBroadcastAsync(e);
        }
        catch (Exception ex)
        {
            _host.LogWarning($"a broadcast subscriber failed for {e.Type}: {Safe(ex)}");
        }
    }

    // ------------------------------------------------------------------ groups

    /// <inheritdoc />
    public async Task AddGroupAsync(CliEventGroup group, CancellationToken ct = default)
    {
        Runtime? known;
        var runtime = new Runtime(group) { Bucket = group.RatePerSecond is > 0 ? new CliEventTokenBucket(group.RatePerSecond.Value, NowMs()) : null };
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
        lock (runtime.Buffer)
        {
            runtime.Buffer.Clear();
            runtime.Rated.Clear();
        }
        runtime.RateTimer?.Dispose();
        runtime.RateTimer = null;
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
        // Registered without consuming (contract 28.2): the queues exist and are listed, another copy takes the deliveries
        if (!group.Consume) return;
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
            lock (runtime.Buffer)
            {
                runtime.Buffer.Clear();
                runtime.Rated.Clear();
            }
            RestoreLater($"the group {group.Name}", async () =>
            {
                bool current;
                lock (_lock) current = _groups.TryGetValue(group.Name, out var r) && ReferenceEquals(r, runtime);
                if (current && runtime.Channel == null) await AttachAsync(runtime);
            });
            return Task.CompletedTask;
        };
        runtime.Channel = channel;
        var prefetch = PrefetchOf(group, _o.Prefetch);
        await channel.BasicQosAsync(0, (ushort)Math.Clamp(prefetch, 1, ushort.MaxValue), false);
        runtime.StateKnown = false;
        // The state is read from the broker first: a group whose state cannot be read consumes nothing until a refresh reads it (never for a paused group)
        // ... and every start goes through the gate with the refreshes and the pauses: one consumer per group (section 34)
        await ReadAndApplyAsync(runtime);
    }

    private bool IsPaused(string group)
    {
        lock (_lock) return _paused.Contains(group);
    }

    private async Task StartConsumerAsync(Runtime runtime, IChannel channel)
    {
        // A group has one consumer: starting another does nothing
        if (runtime.ConsumerTag != null) return;
        var group = runtime.Group;
        var queue = GroupQueue(group.Name);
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
            _host?.LogWarning($"a message of {runtime.Group.Name} could not be processed: {Safe(ex)}");
            Track(DeadRawAsync(runtime, channel, ea, "unprocessable message"));
        }
    }

    private void OnGroupMessageCore(Runtime runtime, IChannel channel, BasicDeliverEventArgs ea)
    {
        // A message the broker pushed before the cancel of a paused group took effect: back to the queue
        if (IsPaused(runtime.Group.Name))
        {
            Track(NackAsync(channel, ea));
            return;
        }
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
        if (runtime.Bucket != null)
        {
            lock (runtime.Buffer) runtime.Rated.Add((ea, e));
            StartRated(runtime, channel);
            return;
        }
        Track(DeliverAsync(runtime, channel, ea, e));
    }

    /// <summary>Starts the waiting deliveries of a rate-limited group while there are tokens; a timer comes back for the rest.</summary>
    private void StartRated(Runtime runtime, IChannel channel)
    {
        var bucket = runtime.Bucket!;
        while (true)
        {
            (BasicDeliverEventArgs Message, CliEvent Event) next;
            lock (runtime.Buffer)
            {
                if (runtime.Rated.Count == 0 || bucket.Take(1, NowMs()) == 0) break;
                next = runtime.Rated[0];
                runtime.Rated.RemoveAt(0);
            }
            Track(DeliverAsync(runtime, channel, next.Message, next.Event));
        }
        lock (runtime.Buffer)
        {
            if (runtime.Rated.Count == 0 || runtime.RateTimer != null || _stopped) return;
            runtime.RateTimer = _o.Time.CreateTimer(_ =>
            {
                lock (runtime.Buffer)
                {
                    runtime.RateTimer?.Dispose();
                    runtime.RateTimer = null;
                }
                if (ReferenceEquals(runtime.Channel, channel)) StartRated(runtime, channel);
            }, null, TimeSpan.FromMilliseconds(Math.Max(1, bucket.MsUntilToken(NowMs()))), Timeout.InfiniteTimeSpan);
        }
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
            // A rate-limited batch group takes as many events as it has tokens (a token is one event)
            var allowed = runtime.Bucket != null ? runtime.Bucket.Take(Math.Min(batch.MaxBatch, runtime.Buffer.Count), NowMs()) : batch.MaxBatch;
            if (allowed == 0)
            {
                if (runtime.RateTimer == null)
                    runtime.RateTimer = _o.Time.CreateTimer(_ =>
                    {
                        lock (runtime.Buffer)
                        {
                            runtime.RateTimer?.Dispose();
                            runtime.RateTimer = null;
                        }
                        if (ReferenceEquals(runtime.Channel, channel)) ScheduleDrain(runtime, channel);
                    }, null, TimeSpan.FromMilliseconds(Math.Max(1, runtime.Bucket!.MsUntilToken(NowMs()))), Timeout.InfiniteTimeSpan);
                return;
            }
            taken = runtime.Buffer.Take(allowed).ToList();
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
                _host?.LogError($"event {e.Type} ({e.Id}) is a dead letter of {group.Name}: {Safe(text)}");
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
            _host?.LogWarning($"could not move the failed delivery of {e.Type} to its retry queue: {Safe(ex)}");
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
            _host?.LogWarning($"a message for {runtime.Group.Name} went to its dead queue: {Safe(error)}");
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
                    _host?.LogWarning($"reading the queues of {r.Group.Name} failed: {Safe(ex)}");
                }
            }
            groups.Add(new CliEventGroupStats
            {
                Group = r.Group.Name, Pattern = r.Group.Pattern, Source = r.Group.Source, Pending = pending, InFlight = Volatile.Read(ref r.InFlight), Dead = dead, LastDeliveredAt = r.LastDeliveredAt,
                MaxAttempts = r.Group.MaxAttempts, State = IsPaused(r.Group.Name) ? "paused" : null, PauseDurable = true,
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
    public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => ReplayAsync(group, ids, null, null, ct);

    /// <inheritdoc />
    public async Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids, int? limit, string? before, CancellationToken ct = default)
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
        return await SettleAsync(group, ids, limit, before, async m =>
        {
            await ToQueueAsync(GroupQueue(group), m.Body, m.BasicProperties, new Dictionary<string, object?> { [RabbitEventCodec.AttemptsHeader] = 0 });
        }, ct);
    }

    /// <inheritdoc />
    public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => DiscardAsync(group, ids, null, null, ct);

    /// <inheritdoc />
    public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids, int? limit, string? before, CancellationToken ct = default) => SettleAsync(group, ids, limit, before, _ => Task.CompletedTask, ct);

    /// <summary>
    /// Drops the pending messages of a group: its queue and its four retry queues (the answer is the sum). Messages in flight are not purged, and if their handler then fails they are
    /// retried (a purge is not a barrier for what was already running).
    /// </summary>
    public async Task<int?> PurgeGroupAsync(string group, CancellationToken ct = default)
    {
        var (_, admin) = Connected();
        var purged = 0;
        foreach (var queue in new[] { GroupQueue(group) }.Concat(Enumerable.Range(0, RetrySuffixes.Length).Select(i => RetryQueue(group, i))))
        {
            try
            {
                purged += (int)await admin.QueuePurgeAsync(queue, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the queue does not exist: nothing to purge (a failed purge closes the channel; the watch reopens everything)
                _host?.LogWarning($"purging {queue} failed: {Safe(ex)}");
            }
        }
        return purged;
    }

    /// <summary>
    /// Pauses or resumes a group (contract 28.2 and section 32): the marker queue <c>qcli.events.&lt;deployment&gt;.paused.&lt;group&gt;</c> is declared (paused) or deleted (running) in the broker, which every copy on any host reads
    /// with a passive declare, so a restart of any copy and two pauses at the same moment lose nothing. The other copies follow the announcement, or their next read.
    /// </summary>
    public async Task<bool?> SetGroupStateAsync(string group, bool paused, CancellationToken ct = default)
    {
        var connection = _connection ?? throw new InvalidOperationException("the events broker is not connected");
        // A read that began before this change (or while it is made) must not undo it: it is thrown away when it finishes
        RaiseStateVersion(group);
        // A channel of its own: a refused declare closes the channel it was made on
        await using (var channel = await connection.CreateChannelAsync(cancellationToken: ct))
        {
            if (paused) await channel.QueueDeclareAsync(MarkerQueue(group), durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
            else await channel.QueueDeleteAsync(MarkerQueue(group), false, false, cancellationToken: ct);
        }
        Runtime? runtime;
        lock (_lock)
        {
            _stateVersions[group] = _stateVersions.GetValueOrDefault(group) + 1;
            if (paused) _paused.Add(group);
            else _paused.Remove(group);
            _groups.TryGetValue(group, out runtime);
        }
        if (runtime != null)
        {
            runtime.StateKnown = true;
            await ApplyStateAsync(runtime);
        }
        // Best effort: a copy that misses it follows within a refresh
        try
        {
            await PublishAsync([new CliEvent
            {
                Type = GroupChangedEvent, Timestamp = _o.Time.GetUtcNow().UtcDateTime, Source = CliEventPublishOptions.CoreSource,
                Data = new Dictionary<string, object?> { ["group"] = group, ["state"] = paused ? "paused" : "running" },
                Audience = new CliEventAudience(Internal: true),
            }], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _host?.LogWarning($"announcing the group change failed: {Safe(ex)}");
        }
        return true;
    }

    /// <summary>An <c>events:group-changed</c> announcement: the broker is the truth, so the states are read again at once.</summary>
    private async Task ApplyAnnouncementAsync(CliEvent e)
    {
        try
        {
            await RefreshStatesAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _host?.LogWarning($"applying a group change failed: {Safe(ex)}");
        }
    }

    /// <summary>
    /// Reads the paused state of a group: a passive declare of its marker queue on a channel of its own (a missing queue closes that channel with 404: running). False when it could not be read
    /// (no connection, a broker error): the state stays unknown and nothing is consumed for a group that never had it read.
    /// </summary>
    private async Task<bool> ReadStateAsync(Runtime runtime)
    {
        var connection = _connection;
        if (connection == null) return false;
        var name = runtime.Group.Name;
        var version = StateVersion(name);
        bool paused;
        try
        {
            if (_o.StateReadHook is { } hook) await hook(name);
            await using var probe = await connection.CreateChannelAsync();
            await probe.QueueDeclarePassiveAsync(MarkerQueue(name));
            paused = true;
        }
        catch (RabbitMQ.Client.Exceptions.OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 404)
        {
            paused = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _host?.LogWarning($"reading the paused state of {name} failed: {Safe(ex)}");
            return false;
        }
        lock (_lock)
        {
            // A pause or resume of this copy came meanwhile: it is the newer answer, this read is thrown away (the state is known through it)
            if (_stateVersions.GetValueOrDefault(name) == version)
            {
                if (paused) _paused.Add(name);
                else _paused.Remove(name);
            }
        }
        runtime.StateKnown = true;
        return true;
    }

    /// <summary>Reads the paused state of every group from the broker and applies what changed to the groups this copy consumes (start, on a group added, on the announcement and every refresh).</summary>
    private async Task RefreshStatesAsync()
    {
        Runtime[] runtimes;
        lock (_lock) runtimes = [.. _groups.Values];
        foreach (var runtime in runtimes)
        {
            try
            {
                if (_stopped) return;
                await ReadAndApplyAsync(runtime);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _host?.LogWarning($"applying the state of {runtime.Group.Name} failed: {Safe(ex)}");
            }
        }
    }

    private readonly SemaphoreSlim _stateGate = new(1, 1);

    /// <summary>Cancels the consumer of a paused group (what it holds unstarted goes back to the queue, no attempt counted) and starts it again on resume.</summary>
    private async Task ApplyStateAsync(Runtime runtime)
    {
        await _stateGate.WaitAsync();
        try
        {
            await ApplyStateLockedAsync(runtime);
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <summary>Reading the state of a group from the broker and applying it run together, one group operation at a time (a start of the consumer is never made by two at once).</summary>
    private async Task ReadAndApplyAsync(Runtime runtime)
    {
        await _stateGate.WaitAsync();
        try
        {
            await ReadStateAsync(runtime);
            await ApplyStateLockedAsync(runtime);
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private async Task ApplyStateLockedAsync(Runtime runtime)
    {
        {
            var channel = runtime.Channel;
            if (channel == null || !runtime.Group.Consume) return;
            var paused = IsPaused(runtime.Group.Name);
            if (paused && runtime.ConsumerTag != null)
            {
                var tag = runtime.ConsumerTag;
                runtime.ConsumerTag = null;
                try { await channel.BasicCancelAsync(tag); } catch (Exception) { }
                runtime.RateTimer?.Dispose();
                runtime.RateTimer = null;
                // Delivered to this copy but not started: back to the queue, the header with the attempts is untouched
                List<(BasicDeliverEventArgs Message, CliEvent Event)> held;
                lock (runtime.Buffer)
                {
                    held = [.. runtime.Buffer, .. runtime.Rated];
                    runtime.Buffer.Clear();
                    runtime.Rated.Clear();
                }
                foreach (var h in held) await NackAsync(channel, h.Message);
            }
            else if (!paused && runtime.StateKnown && runtime.ConsumerTag == null) await StartConsumerAsync(runtime, channel);
        }
    }

    /// <summary>Takes the chosen dead letters (all when <paramref name="ids"/> is omitted), does <paramref name="act"/> for each and acknowledges it; the rest go back.</summary>
    private async Task<int> SettleAsync(string group, IReadOnlyList<string>? ids, int? limit, string? before, Func<BasicGetResult, Task> act, CancellationToken ct)
    {
        var held = await HoldDeadAsync(group, limit ?? 10_000, ct);
        if (held == null) return 0;
        var wanted = ids?.ToHashSet(StringComparer.Ordinal);
        var done = 0;
        try
        {
            foreach (var m in held.Messages)
            {
                if (wanted != null && !wanted.Contains(IdOf(m))) continue;
                // Dead since before the call (a letter buried again meanwhile has a newer time and stays)
                if (before != null && string.CompareOrdinal(RabbitEventCodec.HeaderText(m.BasicProperties.Headers, RabbitEventCodec.FailedAtHeader) ?? "", before) >= 0) continue;
                try
                {
                    await act(m);
                    await held.Channel.BasicAckAsync(m.DeliveryTag, false, ct);
                    done++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _host?.LogWarning($"could not settle a dead letter of {group}: {Safe(ex)}");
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

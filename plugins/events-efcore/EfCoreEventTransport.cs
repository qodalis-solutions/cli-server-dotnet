using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;
using Qodalis.Server.Health;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Events.EfCore;

/// <summary>Options of <see cref="EfCoreEventTransport"/> (settings <c>pollMs</c>, <c>retentionHours</c> and the tables' names).</summary>
public sealed class EfCoreEventTransportOptions : Qodalis.Server.Abstractions.Helpers.QdTableNameOptions
{
    /// <summary>Creates the tables on first use when they do not exist (default true for the plugin's own context).</summary>
    public bool EnsureCreated { get; set; } = true;

    /// <summary>How often a copy looks for events to deliver; a publish in the same process wakes it at once.</summary>
    public int PollMs { get; set; } = 1000;

    /// <summary>Events older than this with no delivery left are deleted hourly.</summary>
    public int RetentionHours { get; set; } = 72;

    /// <summary>The group list read from the table is kept this long.</summary>
    public TimeSpan GroupCache { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>A claim is leased this long; a copy that dies leaves its deliveries to the others after it.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>A handler that runs longer is a failed delivery.</summary>
    public TimeSpan HandlerTimeout { get; set; } = QdEventGroups.HandlerTimeout;

    /// <summary>How often a copy shows it is alive and removes dead copies' instance groups.</summary>
    public TimeSpan Refresh { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>An instance group not seen for this long belongs to a dead copy.</summary>
    public TimeSpan InstanceTtl { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>A group nobody subscribed for this long is removed with its dead letters.</summary>
    public TimeSpan GroupTtl { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long <c>StopAsync</c> waits for running handlers.</summary>
    public TimeSpan StopWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The clock.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>Delay before the next delivery after <c>attempt</c> failed ones.</summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } = QdEventGroups.RetryDelay;

    /// <summary>The scheduled events store judges due time by this transport's <see cref="Time"/> instead of the database's own clock (tests with a fake clock; default false).</summary>
    public bool UseClockForScheduled { get; set; }
}

/// <summary>
/// The database events transport (contract section 5) over EF Core: a publish is one transaction that inserts the event and one delivery per matching group
/// (and one per other live copy's instance group, which is how a broadcast reaches every copy); each copy polls the groups it subscribed, claims deliveries with
/// a conditional update, runs the handlers and deletes what succeeded. A failure sets the attempt and the next time (5 s, 30 s, 3 min, 18 min), or the status
/// <c>dead</c> after <c>MaxAttempts</c>; replay and discard work on dead rows.
/// </summary>
public sealed class EfCoreEventTransport(IDbContextFactory<EventsDbContext> factory, EfCoreEventTransportOptions? options = null) : IQdEventTransport, IQdEventIdle, IAsyncDisposable
{
    private const string Pending = "pending", Dead = "dead", GroupKind = "group", InstanceKind = "instance";
    private volatile bool _pollFailing, _groupsUnwritten;
    private const int MaxClaim = 50, MaxPublishBatch = 100, MaxErrorChars = 2000;

    private readonly EfCoreEventTransportOptions _o = options ?? new EfCoreEventTransportOptions();
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<string, QdEventGroup> _subscribed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _slots = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private readonly Channel<PendingPublish> _queue = Channel.CreateUnbounded<PendingPublish>(new() { SingleReader = true });
    private readonly SemaphoreSlim _wake = new(0);
    private readonly HashSet<Task> _running = [];
    private IQdEventTransportHost? _host;
    private CancellationTokenSource? _cts;
    private Task? _writer, _poller;
    private volatile bool _stopped = true, _initialized, _registered;
    private string _instanceGroup = "";
    // The group rows a write reads, kept for GroupCache: a snapshot says when and under which generation it was read; adding or removing a group raises the generation, which makes every
    // snapshot older than it stale (never a null that a read in flight could overwrite with rows read before the change)
    private sealed record GroupSnapshot(List<GroupRow> Rows, DateTimeOffset At, long Generation);
    private volatile GroupSnapshot? _groupSnapshot;
    private long _groupGeneration;
    private DateTimeOffset _lastRefresh = DateTimeOffset.MinValue, _lastRetention = DateTimeOffset.MinValue;
    private int _active, _queued;
    private readonly Dictionary<string, LocalState> _local = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QdEventGroup> _registerOnly = new(StringComparer.Ordinal);
    private EfCoreScheduledEventStore? _scheduled;

    /// <summary>What this copy knows of a group it consumes: its pause as it last read it, and its rate limit.</summary>
    private sealed class LocalState
    {
        public bool Paused { get; set; }

        /// <summary>False until the <c>State</c> column was read once: a group is never delivered to before that, so a paused group stays paused after a restart (contract 30).</summary>
        public bool StateKnown { get; set; }

        public QdEventTokenBucket? Bucket { get; set; }
    }

    /// <summary>The store of delayed events in this database (contract 28.1): the bus keeps them here and releases them when due.</summary>
    public IQdScheduledEventStore? ScheduledEvents => _scheduled ??= new EfCoreScheduledEventStore(factory, _o.UseClockForScheduled ? _o.Time : null, EnsureAsync, _writeGate);

    private double NowMs() => _o.Time.GetTimestamp() * 1000.0 / _o.Time.TimestampFrequency;

    private static readonly JsonSerializerOptions DeclarationJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private async Task EnsureAsync(EventsDbContext db, CancellationToken ct)
    {
        if (_initialized || !_o.EnsureCreated) return;
        await EnsureSchemaAsync(db, ct);
    }

    private sealed record PendingPublish(IReadOnlyList<QdEvent> Events, TaskCompletionSource Done);

    private sealed record GroupRow(string Name, string Pattern, string Kind);

    /// <inheritdoc />
    public string Name => "database";

    private volatile string? _dialect;

    /// <summary>The health entry's words (contract 37): <c>database (PostgreSQL)</c>, <c>(MySQL)</c>, <c>(SQL Server)</c>, <c>(SQLite)</c>; plain <c>database</c> before the start or for another provider.</summary>
    public string? Describe() => _dialect is { } d ? $"database ({d})" : null;

    /// <inheritdoc />
    public bool Durable => true;

    private string Now() => QdEventWire.FormatTime(_o.Time.GetUtcNow().UtcDateTime);

    private string At(TimeSpan after) => QdEventWire.FormatTime(_o.Time.GetUtcNow().UtcDateTime + after);

    // ------------------------------------------------------------------ context

    private async Task<EventsDbContext> OpenAsync(CancellationToken ct)
    {
        var db = await factory.CreateDbContextAsync(ct);
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        if (!_initialized && _o.EnsureCreated)
        {
            try
            {
                await EnsureSchemaAsync(db, ct);
            }
            catch
            {
                await db.DisposeAsync();
                throw;
            }
        }
        return db;
    }

    private async Task EnsureSchemaAsync(EventsDbContext db, CancellationToken ct)
    {
        await _initLock.WaitAsync(ct);
        try
        {
            if (_initialized) return;
            await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>(), ct);
            // The sources of 3.0.0 (Qodalis.Cli.Plugin.X) under their new names, before any row is read
            await QdEfStoreSchema.RewriteOfficialNamesAsync(db, typeof(EventEntity), nameof(EventEntity.Source), ct);
            await QdEfStoreSchema.RewriteOfficialNamesAsync(db, typeof(EventGroupEntity), nameof(EventGroupEntity.Source), ct);
            // Columns the tables of an earlier version lack (group state and declaration, the time a delayed event was asked for), then the indexes
            foreach (var (entity, columns) in new (Type, string[])[]
                     {
                         (typeof(EventGroupEntity), [nameof(EventGroupEntity.State), nameof(EventGroupEntity.DeclarationJson)]),
                         (typeof(EventEntity), [nameof(EventEntity.RequestedAt)]),
                     })
                if (db.Model.FindEntityType(entity)?.GetTableName() is { } table) await QdEfStoreSchema.EnsureColumnsAsync(db, table, columns, ct);
            await QdEfStoreSchema.EnsureIndexesAsync(db, ct);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static bool IsSqlite(DbContext db) => db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>A context for writing; on SQLite (one writer at a time) the writes of this process queue instead of sleeping in the busy handler.</summary>
    private async Task<(EventsDbContext Db, SemaphoreSlim? Gate)> OpenWriteAsync(CancellationToken ct)
    {
        var db = await OpenAsync(ct);
        if (!IsSqlite(db)) return (db, null);
        try
        {
            await _writeGate.WaitAsync(ct);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
        return (db, _writeGate);
    }

    private static async ValueTask CloseAsync(EventsDbContext db, SemaphoreSlim? gate)
    {
        await db.DisposeAsync();
        gate?.Release();
    }

    // ------------------------------------------------------------------ lifecycle

    /// <inheritdoc />
    public async Task StartAsync(IQdEventTransportHost host, CancellationToken ct = default)
    {
        _host = host;
        _stopped = false;
        _cts = new CancellationTokenSource();
        _instanceGroup = $"instance.{host.InstanceId}";
        // A database that is away at start is not a failed start (contract 23): the poll registers this copy as soon as it can
        try
        {
            await using (var db = await OpenAsync(ct)) { _dialect = QdHealthDescriptions.DatabaseDialect(db.Database.ProviderName); }
            await RegisterInstanceAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _pollFailing = true;
            _host?.LogWarning($"events database transport: the database is not reachable yet, trying again: {ex.Message}", ex);
            _host?.HealthFailing($"events database transport: {ex.Message}");
        }
        _writer = Task.Run(() => WriterLoopAsync(_cts.Token));
        _poller = Task.Run(() => PollLoopAsync(_cts.Token));
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_stopped) return;
        _stopped = true;
        _queue.Writer.TryComplete();
        _cts?.Cancel();
        Task[] loops = [.. new[] { _writer, _poller }.Where(t => t != null).Select(t => t!)];
        Task[] running;
        lock (_lock) running = [.. _running];
        try
        {
            await Task.WhenAll([.. loops, .. running]).WaitAsync(_o.StopWait, _o.Time, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // handlers that do not finish are delivered again later (their lease runs out)
        }
        _host?.HealthOk();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task RegisterInstanceAsync(CancellationToken ct)
    {
        await UpsertGroupAsync(_instanceGroup, "*", "events", InstanceKind, 1, null, ct);
        _registered = true;
        _host?.HealthOk();
    }

    private async Task UpsertGroupAsync(string name, string pattern, string source, string kind, int maxAttempts, QdEventGroupDeclaration? declaration, CancellationToken ct)
    {
        var declared = declaration == null ? null : JsonSerializer.Serialize(new { title = declaration.Title, system = declaration.System ? (bool?)true : null, purge = declaration.Purge, pauseEffect = declaration.PauseEffect }, DeclarationJson);
        var (db, gate) = await OpenWriteAsync(ct);
        try
        {
            var now = Now();
            var updated = declared == null
                ? await db.Set<EventGroupEntity>().Where(g => g.Name == name)
                    .ExecuteUpdateAsync(s => s.SetProperty(g => g.Pattern, pattern).SetProperty(g => g.Source, source).SetProperty(g => g.MaxAttempts, maxAttempts).SetProperty(g => g.SeenAt, now), ct)
                : await db.Set<EventGroupEntity>().Where(g => g.Name == name)
                    .ExecuteUpdateAsync(s => s.SetProperty(g => g.Pattern, pattern).SetProperty(g => g.Source, source).SetProperty(g => g.MaxAttempts, maxAttempts).SetProperty(g => g.SeenAt, now).SetProperty(g => g.DeclarationJson, declared), ct);
            if (updated == 0)
            {
                try
                {
                    db.Set<EventGroupEntity>().Add(new EventGroupEntity { Name = name, Pattern = pattern, Source = source, Kind = kind, MaxAttempts = maxAttempts, SeenAt = now, DeclarationJson = declared });
                    await db.SaveChangesAsync(ct);
                }
                catch (Exception e) when (QdEfStoreSchema.IsUniqueViolation(e))
                {
                    // another copy registered it first
                }
            }
            GroupsChanged();
        }
        finally
        {
            await CloseAsync(db, gate);
        }
    }

    // ------------------------------------------------------------------ groups

    /// <inheritdoc />
    public async Task AddGroupAsync(QdEventGroup group, CancellationToken ct = default)
    {
        // Registered without consuming (contract 28.2): the row says the group exists, no poll of this copy takes its deliveries
        if (!group.Consume)
        {
            lock (_lock) _registerOnly[group.Name] = group;
            try
            {
                await UpsertGroupAsync(group.Name, group.Pattern, group.Source, GroupKind, group.MaxAttempts, group.Declaration, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _groupsUnwritten = true;
                _host?.LogWarning($"events database transport: the group {group.Name} could not be written yet, trying again: {ex.Message}", ex);
            }
            return;
        }
        lock (_lock)
        {
            _registerOnly.Remove(group.Name);
            _local.TryGetValue(group.Name, out var known);
            _local[group.Name] = new LocalState
            {
                Paused = known?.Paused ?? false, StateKnown = known?.StateKnown ?? false,
                Bucket = group.RatePerSecond is > 0 ? (known?.Bucket is { } b && b.RatePerSecond == group.RatePerSecond ? b : new QdEventTokenBucket(group.RatePerSecond.Value, NowMs())) : null,
            };
            _subscribed[group.Name] = group;
            // A batch group runs one batch at a time per copy, whatever its parallel (contract 22)
            _slots[group.Name] = new SemaphoreSlim(group.Batch != null ? 1 : Math.Max(1, group.Parallel));
        }
        try
        {
            await UpsertGroupAsync(group.Name, group.Pattern, group.Source, GroupKind, group.MaxAttempts, group.Declaration, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The group is consumed from now on; its row is written by the poll when the database answers (never remembered as done)
            _groupsUnwritten = true;
            _host?.LogWarning($"events database transport: the group {group.Name} could not be written yet, trying again: {ex.Message}", ex);
        }
        Wake();
    }

    /// <inheritdoc />
    public Task RemoveGroupAsync(string name, CancellationToken ct = default)
    {
        // The group and its pending events stay (another copy, or this one after a restart, continues)
        lock (_lock)
        {
            _subscribed.Remove(name);
            _slots.Remove(name);
            _registerOnly.Remove(name);
            // _local keeps the pause and the bucket: a group subscribed again continues where it was
        }
        return Task.CompletedTask;
    }

    private long _groupRowHits, _groupRowMisses;

    /// <summary>The numbers of the group rows this copy keeps for a few seconds (the plugin shows them on the Cache tab; the transport itself never uses the cache service).</summary>
    public (int Entries, long Hits, long Misses) GroupRowStats() => (_groupSnapshot?.Rows.Count ?? 0, Interlocked.Read(ref _groupRowHits), Interlocked.Read(ref _groupRowMisses));

    /// <summary>The group rows changed (a group was added or removed): the next write reads them again.</summary>
    private void GroupsChanged() => Interlocked.Increment(ref _groupGeneration);

    private async Task<List<GroupRow>> GroupsAsync(CancellationToken ct)
    {
        var held = _groupSnapshot;
        if (held != null && held.Generation == Interlocked.Read(ref _groupGeneration) && _o.Time.GetUtcNow() - held.At < _o.GroupCache)
        {
            Interlocked.Increment(ref _groupRowHits);
            return held.Rows;
        }
        Interlocked.Increment(ref _groupRowMisses);
        // The generation is read before the rows: a change that lands while they are read leaves the snapshot stale, so the next write reads again
        var generation = Interlocked.Read(ref _groupGeneration);
        await using var db = await OpenAsync(ct);
        var rows = await db.Set<EventGroupEntity>().Select(g => new GroupRow(g.Name, g.Pattern, g.Kind)).ToListAsync(ct);
        _groupSnapshot = new GroupSnapshot(rows, _o.Time.GetUtcNow(), generation);
        return rows;
    }

    // ------------------------------------------------------------------ publish

    /// <inheritdoc />
    public Task PublishAsync(IReadOnlyList<QdEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return Task.CompletedTask;
        // A publish that was not stored fails (contract 22): the outbox keeps its row, the caller sees the refusal
        if (_stopped) return Task.FromException(new InvalidOperationException("the events database transport is stopped"));
        var pending = new PendingPublish(events, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        Interlocked.Increment(ref _queued);
        if (!_queue.Writer.TryWrite(pending))
        {
            Interlocked.Decrement(ref _queued);
            return Task.FromException(new InvalidOperationException("the events database transport is stopped"));
        }
        return pending.Done.Task;
    }

    /// <summary>
    /// Writes what is queued, at most 100 events per transaction, without a timer: a batch is written after one turn of the loop, and what arrives while it commits
    /// is the next one. When a batch fails its events are written one by one and only those that fail are refused (contract 21.3).
    /// </summary>
    private async Task WriterLoopAsync(CancellationToken ct)
    {
        List<PendingPublish>? batch = null;
        try
        {
            while (await _queue.Reader.WaitToReadAsync(ct))
            {
                batch = [];
                var count = 0;
                while (count < MaxPublishBatch && _queue.Reader.TryRead(out var next))
                {
                    batch.Add(next);
                    count += next.Events.Count;
                }
                if (batch.Count == 0) continue;
                var batchSize = batch.Count;
                try
                {
                    await WriteAsync([.. batch.SelectMany(b => b.Events)], ct);
                    foreach (var b in batch) b.Done.TrySetResult();
                    _host?.HealthOk();
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // One bad event must not cost the others their delivery
                    var anyOk = false;
                    foreach (var b in batch)
                    {
                        try
                        {
                            foreach (var e in b.Events) await WriteAsync([e], ct);
                            b.Done.TrySetResult();
                            anyOk = true;
                        }
                        catch (Exception ex)
                        {
                            b.Done.TrySetException(ex);
                        }
                    }
                    if (anyOk) _host?.HealthOk();
                    else _host?.HealthFailing("the events tables could not be written");
                }
                Interlocked.Add(ref _queued, -batchSize);
                Wake();
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            // The batch being written when the writer was cancelled: its publishers must not wait for ever
            if (batch != null) foreach (var b in batch) b.Done.TrySetCanceled();
            while (_queue.Reader.TryRead(out var left))
            {
                Interlocked.Decrement(ref _queued);
                left.Done.TrySetCanceled();
            }
        }
    }

    private async Task WriteAsync(IReadOnlyList<QdEvent> events, CancellationToken ct)
    {
        var groups = await GroupsAsync(ct);
        var (db, gate) = await OpenWriteAsync(ct);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var now = Now();
            var ids = events.Select(e => e.Id).Distinct().ToList();
            // Publishing is idempotent by id: an event that is stored already is skipped
            var existing = (await db.Set<EventEntity>().Where(e => ids.Contains(e.Id)).Select(e => e.Id).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            var seen = new HashSet<string>(existing, StringComparer.Ordinal);
            var ownGroup = _instanceGroup;
            foreach (var e in events)
            {
                if (!seen.Add(e.Id)) continue;
                var targets = groups.Where(g => g.Name != ownGroup && (g.Kind == InstanceKind || QdEventPattern.Matches(e.Type, g.Pattern))).Select(g => g.Name).ToList();
                // An event no group takes is not stored
                if (targets.Count == 0) continue;
                db.Set<EventEntity>().Add(new EventEntity
                {
                    Id = e.Id, Type = e.Type, Source = e.Source, Timestamp = QdEventWire.FormatTime(e.Timestamp), DataJson = QdEventWire.DataToJson(e.Data).ToJsonString(),
                    AudienceJson = QdEventWire.AudienceToJson(e.Audience).ToJsonString(), CorrelationId = e.CorrelationId, CausationId = e.CausationId, Hops = e.Hops, CreatedAt = now, RequestedAt = e.RequestedAt,
                });
                foreach (var target in targets)
                    db.Set<EventDeliveryEntity>().Add(new EventDeliveryEntity { Id = Guid.NewGuid().ToString(), EventId = e.Id, GroupName = target, Status = Pending, AvailableAt = now });
            }
            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch (Exception ex) when (QdEfStoreSchema.IsUniqueViolation(ex))
            {
                // Another copy stored one of these ids between the read and the write: the whole publish repeats and skips it
                await tx.RollbackAsync(ct);
                throw new IOException("an event id was stored concurrently", ex);
            }
        }
        finally
        {
            await CloseAsync(db, gate);
        }
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    // ------------------------------------------------------------------ consume

    private async Task PollLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await PassAsync(ct);
                    // A good pass ends a failure the last one reported
                    if (_pollFailing)
                    {
                        _pollFailing = false;
                        _host?.HealthOk();
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _pollFailing = true;
                    _host?.LogWarning($"events database transport: a poll failed: {ex.Message}", ex);
                    _host?.HealthFailing($"events database transport: {ex.Message}");
                }
                await _wake.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(5, _o.PollMs)), ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task PassAsync(CancellationToken ct)
    {
        if (_o.Time.GetUtcNow() - _lastRefresh >= _o.Refresh) await MaintainAsync(ct);
        if (!_registered) await RegisterInstanceAsync(ct);
        if (_groupsUnwritten)
        {
            QdEventGroup[] unwritten;
            lock (_lock) unwritten = [.. _subscribed.Values, .. _registerOnly.Values];
            foreach (var group in unwritten) await UpsertGroupAsync(group.Name, group.Pattern, group.Source, GroupKind, group.MaxAttempts, group.Declaration, ct);
            _groupsUnwritten = false;
            GroupsChanged();
        }
        List<QdEventGroup> groups;
        lock (_lock) groups = [.. _subscribed.Values];
        // A pause or resume by any copy takes effect within a poll; a group whose state was never read is read before anything is claimed for it (contract 30)
        await RefreshStatesAsync(groups.Select(g => g.Name).ToList(), ct);
        // Broadcast: this copy's instance group
        await ConsumeInstanceAsync(ct);
        foreach (var group in groups)
        {
            try
            {
                await ConsumeGroupAsync(group, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not DbUpdateException)
            {
                // One group's failure (a claim that could not be given back) does not stop the others
                _host?.LogWarning($"events database transport: serving the group {group.Name} failed: {ex.Message}", ex);
            }
        }
    }

    private sealed record Claimed(string DeliveryId, int Attempts, EventEntity Event, string Token);

    private async Task<List<Claimed>> ClaimAsync(string groupName, int limit, CancellationToken ct)
    {
        var (db, gate) = await OpenWriteAsync(ct);
        try
        {
            var now = Now();
            var token = Guid.NewGuid().ToString();
            var lease = At(_o.Lease);
            // Candidates: due, pending, and no live lease
            // The pause is part of the claim itself, not a flag this copy read earlier: once the pause row is committed no claim can succeed, whichever copy makes it (contract 28.2)
            var ids = await db.Set<EventDeliveryEntity>().Where(d => d.GroupName == groupName && d.Status == Pending && string.Compare(d.AvailableAt, now) <= 0 && (d.LeaseUntil == null || string.Compare(d.LeaseUntil, now) < 0)
                    && !db.Set<EventGroupEntity>().Any(g => g.Name == groupName && g.State == "paused"))
                .OrderBy(d => d.AvailableAt).Take(limit).Select(d => d.Id).ToListAsync(ct);
            if (ids.Count == 0) return [];
            // A claim counts as an attempt, so an event whose copy dies in the handler every time ends as a dead letter
            await db.Set<EventDeliveryEntity>().Where(d => ids.Contains(d.Id) && d.Status == Pending && string.Compare(d.AvailableAt, now) <= 0 && (d.LeaseUntil == null || string.Compare(d.LeaseUntil, now) < 0)
                    && !db.Set<EventGroupEntity>().Any(g => g.Name == groupName && g.State == "paused"))
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.ClaimToken, token).SetProperty(d => d.LeaseUntil, lease).SetProperty(d => d.Attempts, d => d.Attempts + 1), ct);
            var mine = await db.Set<EventDeliveryEntity>().Where(d => d.ClaimToken == token).ToListAsync(ct);
            if (mine.Count == 0) return [];
            var eventIds = mine.Select(d => d.EventId).Distinct().ToList();
            var events = (await db.Set<EventEntity>().Where(e => eventIds.Contains(e.Id)).ToListAsync(ct)).ToDictionary(e => e.Id, StringComparer.Ordinal);
            var claimed = new List<Claimed>();
            foreach (var d in mine.OrderBy(d => d.AvailableAt, StringComparer.Ordinal))
            {
                // The event row is gone (retention ran meanwhile): nothing to deliver
                if (!events.TryGetValue(d.EventId, out var e)) continue;
                claimed.Add(new Claimed(d.Id, d.Attempts, e, token));
            }
            return claimed;
        }
        finally
        {
            await CloseAsync(db, gate);
        }
    }

    private static QdEvent ToEvent(EventEntity e) => new()
    {
        Id = e.Id, Type = e.Type, Source = e.Source,
        Timestamp = DateTime.Parse(e.Timestamp, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal),
        Data = (JsonNode.Parse(e.DataJson) as JsonObject ?? []).ToDictionary(p => p.Key, p => (object?)p.Value?.DeepClone()),
        Audience = QdEventWire.AudienceFromJson(JsonNode.Parse(e.AudienceJson) as JsonObject ?? []),
        CorrelationId = e.CorrelationId, CausationId = e.CausationId, Hops = e.Hops, RequestedAt = e.RequestedAt,
    };

    private async Task ConsumeInstanceAsync(CancellationToken ct)
    {
        // Broadcasts are not rationed: every pending one is taken at this poll, in pages (a kick or a cache drop is never late behind a backlog)
        while (true)
        {
            var claimed = await ClaimAsync(_instanceGroup, MaxClaim, ct);
            if (claimed.Count == 0) return;
            foreach (var c in claimed)
            {
                try
                {
                    if (_host != null) await _host.DeliverBroadcastAsync(ToEvent(c.Event), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Broadcast is best effort: one attempt, no dead letters
                    _host?.LogWarning($"a broadcast of {c.Event.Type} failed here: {ex.Message}", ex);
                }
            }
            await DeleteDeliveriesAsync(claimed.Select(c => c.DeliveryId).ToList(), ct);
            if (claimed.Count < MaxClaim) return;
        }
    }

    private async Task ConsumeGroupAsync(QdEventGroup group, CancellationToken ct)
    {
        SemaphoreSlim? slots;
        lock (_lock) _slots.TryGetValue(group.Name, out slots);
        if (slots == null) return;
        LocalState? local;
        lock (_lock) _local.TryGetValue(group.Name, out local);
        // A paused group starts nothing new; one whose state was never read waits for the read
        if (local is { Paused: true } or { StateKnown: false }) return;
        var limit = group.Batch != null ? group.Batch.MaxBatch : Math.Min(MaxClaim, Math.Max(1, slots.CurrentCount));
        if (group.Batch == null && slots.CurrentCount == 0) return;
        // A claim counts an attempt and leases the delivery: take only what can start now, or a low rate would let leases run out and dead-letter deliveries that never ran (contract 28.2)
        if (local?.Bucket is { } bucket) limit = Math.Min(limit, bucket.Available(NowMs()));
        if (limit <= 0) return;
        if (group.Batch != null && !await slots.WaitAsync(0, ct)) return;
        var claimed = await ClaimAsync(group.Name, limit, ct);
        local?.Bucket?.Take(claimed.Count, NowMs());
        if (claimed.Count == 0)
        {
            if (group.Batch != null) slots.Release();
            return;
        }
        // Paused between the claim and the start: the claim is given back, and it was not an attempt
        if (local is { Paused: true })
        {
            try
            {
                await ReleaseClaimsAsync(claimed, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // If the release fails the lease runs out and the claim counts as an attempt; the other groups of this pass are still served
                _host?.LogWarning($"giving back the claimed deliveries of {group.Name} failed; they are delivered when their lease runs out: {ex.Message}", ex);
            }
            if (group.Batch != null) slots.Release();
            return;
        }
        if (group.Batch != null)
        {
            Track(RunBatchAsync(group, claimed, slots, ct));
            return;
        }
        foreach (var c in claimed)
        {
            await slots.WaitAsync(ct);
            Track(RunOneAsync(group, c, slots, ct));
        }
    }

    /// <summary>The group states of the table, for the groups this copy consumes.</summary>
    private async Task RefreshStatesAsync(List<string> names, CancellationToken ct)
    {
        if (names.Count == 0) return;
        try
        {
            await using var db = await OpenAsync(ct);
            var rows = await db.Set<EventGroupEntity>().Where(g => names.Contains(g.Name)).Select(g => new { g.Name, g.State }).ToListAsync(ct);
            lock (_lock)
                foreach (var r in rows)
                    if (_local.TryGetValue(r.Name, out var l))
                    {
                        l.Paused = r.State == "paused";
                        l.StateKnown = true;
                    }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _host?.HealthFailing($"events database transport: {ex.Message}");
        }
    }

    /// <summary>Gives claimed deliveries back (token and lease cleared, <c>Attempts</c> as before the claim): none of them started.</summary>
    private async Task ReleaseClaimsAsync(List<Claimed> claimed, CancellationToken ct)
    {
        var (db, gate) = await OpenWriteAsync(ct);
        try
        {
            var token = claimed[0].Token;
            var ids = claimed.Select(c => c.DeliveryId).ToList();
            await db.Set<EventDeliveryEntity>().Where(d => d.ClaimToken == token && ids.Contains(d.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.ClaimToken, (string?)null).SetProperty(d => d.LeaseUntil, (string?)null).SetProperty(d => d.Attempts, d => d.Attempts - 1), ct);
        }
        finally
        {
            await CloseAsync(db, gate);
        }
    }

    private void Track(Task task)
    {
        lock (_lock) _running.Add(task);
        Interlocked.Increment(ref _active);
        _ = task.ContinueWith(t =>
        {
            lock (_lock) _running.Remove(t);
            Interlocked.Decrement(ref _active);
            Wake();
        }, TaskScheduler.Default);
    }

    private async Task RunOneAsync(QdEventGroup group, Claimed c, SemaphoreSlim slots, CancellationToken ct)
    {
        try
        {
            Exception? error = null;
            try
            {
                await group.Handler(ToEvent(c.Event), CancellationToken.None).WaitAsync(_o.HandlerTimeout, _o.Time);
            }
            catch (TimeoutException)
            {
                error = new TimeoutException($"the handler took more than {(int)_o.HandlerTimeout.TotalSeconds} seconds");
            }
            catch (Exception ex)
            {
                error = ex;
            }
            await CompleteAsync(group, [c], error, CancellationToken.None);
        }
        finally
        {
            slots.Release();
        }
    }

    private async Task RunBatchAsync(QdEventGroup group, List<Claimed> claimed, SemaphoreSlim slots, CancellationToken ct)
    {
        try
        {
            Exception? error = null;
            try
            {
                await group.Batch!.Handler([.. claimed.Select(c => ToEvent(c.Event))], CancellationToken.None).WaitAsync(_o.HandlerTimeout, _o.Time);
            }
            catch (TimeoutException)
            {
                error = new TimeoutException($"the handler took more than {(int)_o.HandlerTimeout.TotalSeconds} seconds");
            }
            catch (Exception ex)
            {
                error = ex;
            }
            await CompleteAsync(group, claimed, error, CancellationToken.None);
        }
        finally
        {
            slots.Release();
        }
    }

    /// <summary>Success deletes the deliveries and sets the group's last delivery time; failure sets the next attempt, or <c>dead</c> after the last one.</summary>
    private async Task CompleteAsync(QdEventGroup group, List<Claimed> claimed, Exception? error, CancellationToken ct)
    {
        // The bus counts what the handler did, whatever happens to the rows afterwards
        if (_host != null)
        {
            var reported = error == null ? null : error.Message.Length > MaxErrorChars ? error.Message[..MaxErrorChars] : error.Message;
            foreach (var c in claimed)
            {
                if (error == null) _host.Observe(group.Name, QdEventDelivery.Delivered, ToEvent(c.Event));
                else
                {
                    _host.Observe(group.Name, QdEventDelivery.Failed, ToEvent(c.Event), reported);
                    _host.Observe(group.Name, c.Attempts >= group.MaxAttempts ? QdEventDelivery.Dead : QdEventDelivery.Retried, ToEvent(c.Event));
                }
            }
        }
        try
        {
            if (error == null)
            {
                await DeleteDeliveriesAsync([.. claimed.Select(c => c.DeliveryId)], ct);
                var (db, gate) = await OpenWriteAsync(ct);
                try
                {
                    var now = Now();
                    await db.Set<EventGroupEntity>().Where(g => g.Name == group.Name).ExecuteUpdateAsync(s => s.SetProperty(g => g.DeliveredAt, now), ct);
                }
                finally
                {
                    await CloseAsync(db, gate);
                }
                return;
            }
            var message = error.Message.Length > MaxErrorChars ? error.Message[..MaxErrorChars] : error.Message;
            var (wdb, wgate) = await OpenWriteAsync(ct);
            try
            {
                var failedAt = Now();
                foreach (var c in claimed)
                {
                    var id = c.DeliveryId;
                    if (c.Attempts >= group.MaxAttempts)
                    {
                        await wdb.Set<EventDeliveryEntity>().Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Dead).SetProperty(d => d.Error, message)
                            .SetProperty(d => d.FailedAt, failedAt).SetProperty(d => d.ClaimToken, (string?)null).SetProperty(d => d.LeaseUntil, (string?)null), ct);
                        _host?.LogError($"event {c.Event.Type} ({c.Event.Id}) is a dead letter of {group.Name}: {message}", error);
                    }
                    else
                    {
                        var next = At(_o.RetryDelay(c.Attempts));
                        await wdb.Set<EventDeliveryEntity>().Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.AvailableAt, next).SetProperty(d => d.Error, message)
                            .SetProperty(d => d.ClaimToken, (string?)null).SetProperty(d => d.LeaseUntil, (string?)null), ct);
                    }
                }
            }
            finally
            {
                await CloseAsync(wdb, wgate);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The lease runs out and the delivery is claimed again
            _host?.LogWarning($"completing deliveries of {group.Name} failed: {ex.Message}", ex);
        }
    }

    private async Task DeleteDeliveriesAsync(List<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        var (db, gate) = await OpenWriteAsync(ct);
        try
        {
            await db.Set<EventDeliveryEntity>().Where(d => ids.Contains(d.Id)).ExecuteDeleteAsync(ct);
        }
        finally
        {
            await CloseAsync(db, gate);
        }
    }

    // ------------------------------------------------------------------ upkeep

    /// <summary>Every 20 s: shows this copy is alive (and registers it again when another copy removed it), removes dead copies' instance groups, abandoned groups, and old events hourly.</summary>
    private async Task MaintainAsync(CancellationToken ct)
    {
        _lastRefresh = _o.Time.GetUtcNow();
        List<QdEventGroup> lost = [];
        var (db, gate) = await OpenWriteAsync(ct);
        try
        {
            var now = Now();
            string[] own;
            lock (_lock) own = [_instanceGroup, .. _subscribed.Keys, .. _registerOnly.Keys];
            var updated = await db.Set<EventGroupEntity>().Where(g => own.Contains(g.Name)).ExecuteUpdateAsync(s => s.SetProperty(g => g.SeenAt, now), ct);
            // A group whose row the retention (or another copy) removed while this copy still consumes it: written again below, so the publishers see it
            var present = await db.Set<EventGroupEntity>().Where(g => own.Contains(g.Name)).Select(g => g.Name).ToListAsync(ct);
            lock (_lock) lost = [.. _subscribed.Values.Concat(_registerOnly.Values).Where(g => !present.Contains(g.Name))];
            // Another copy that found this one silent for too long removed its instance group: it registers again at once
            var instanceStillThere = await db.Set<EventGroupEntity>().AnyAsync(g => g.Name == _instanceGroup, ct);
            if (!instanceStillThere)
            {
                _registered = false;
                _host?.HealthFailing("this copy's events instance group was removed by another copy; registering again");
            }
            var deadInstances = At(-_o.InstanceTtl);
            var dead = await db.Set<EventGroupEntity>().Where(g => g.Kind == InstanceKind && g.Name != _instanceGroup && string.Compare(g.SeenAt, deadInstances) < 0).Select(g => g.Name).ToListAsync(ct);
            if (dead.Count > 0)
            {
                await db.Set<EventDeliveryEntity>().Where(d => dead.Contains(d.GroupName)).ExecuteDeleteAsync(ct);
                await db.Set<EventGroupEntity>().Where(g => dead.Contains(g.Name)).ExecuteDeleteAsync(ct);
                GroupsChanged();
            }
            var abandoned = At(-_o.GroupTtl);
            var old = await db.Set<EventGroupEntity>().Where(g => g.Kind == GroupKind && string.Compare(g.SeenAt, abandoned) < 0).Select(g => g.Name).ToListAsync(ct);
            if (old.Count > 0)
            {
                await db.Set<EventDeliveryEntity>().Where(d => old.Contains(d.GroupName)).ExecuteDeleteAsync(ct);
                await db.Set<EventGroupEntity>().Where(g => old.Contains(g.Name)).ExecuteDeleteAsync(ct);
                GroupsChanged();
            }
            if (_o.Time.GetUtcNow() - _lastRetention >= TimeSpan.FromHours(1))
            {
                _lastRetention = _o.Time.GetUtcNow();
                var cutoff = At(-TimeSpan.FromHours(_o.RetentionHours));
                while (true)
                {
                    // Events with no delivery left, 1,000 per statement; a dead letter keeps its event
                    var expired = await db.Set<EventEntity>().Where(e => string.Compare(e.CreatedAt, cutoff) < 0 && !db.Set<EventDeliveryEntity>().Any(d => d.EventId == e.Id))
                        .OrderBy(e => e.CreatedAt).Take(1000).Select(e => e.Id).ToListAsync(ct);
                    if (expired.Count == 0) break;
                    await db.Set<EventEntity>().Where(e => expired.Contains(e.Id)).ExecuteDeleteAsync(ct);
                    if (expired.Count < 1000) break;
                }
            }
            _ = updated;
        }
        finally
        {
            await CloseAsync(db, gate);
        }
        foreach (var group in lost)
        {
            await UpsertGroupAsync(group.Name, group.Pattern, group.Source, GroupKind, group.MaxAttempts, group.Declaration, ct);
            GroupsChanged();
        }
    }

    // ------------------------------------------------------------------ stats and dead letters

    /// <inheritdoc />
    public async Task<QdEventTransportStats> StatsAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var now = Now();
        var live = At(-_o.InstanceTtl);
        var groups = await db.Set<EventGroupEntity>().Where(g => g.Kind == GroupKind).OrderBy(g => g.Name).ToListAsync(ct);
        var counts = await db.Set<EventDeliveryEntity>().Where(d => !d.GroupName.StartsWith("instance."))
            .GroupBy(d => new { d.GroupName, d.Status, Leased = d.LeaseUntil != null && string.Compare(d.LeaseUntil, now) >= 0 }).Select(g => new { g.Key.GroupName, g.Key.Status, g.Key.Leased, N = g.Count() }).ToListAsync(ct);
        var instances = await db.Set<EventGroupEntity>().CountAsync(g => g.Kind == InstanceKind && string.Compare(g.SeenAt, live) >= 0, ct);
        return new QdEventTransportStats
        {
            Name = Name, Durable = true, Instances = instances,
            Groups = [.. groups.Select(g => new QdEventGroupStats
            {
                Group = g.Name, Pattern = g.Pattern, Source = g.Source,
                Pending = counts.Where(c => c.GroupName == g.Name && c.Status == Pending && !c.Leased).Sum(c => c.N),
                InFlight = counts.Where(c => c.GroupName == g.Name && c.Status == Pending && c.Leased).Sum(c => c.N),
                Dead = counts.Where(c => c.GroupName == g.Name && c.Status == Dead).Sum(c => c.N),
                LastDeliveredAt = g.DeliveredAt,
                MaxAttempts = g.MaxAttempts > 0 ? g.MaxAttempts : QdEventGroups.DefaultAttempts, State = g.State == "paused" ? "paused" : null, PauseDurable = true,
                Declaration = DeclarationOf(g.DeclarationJson),
            })],
        };
    }

    private static QdEventGroupDeclaration? DeclarationOf(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return null;
            return new QdEventGroupDeclaration(o["title"] is JsonValue t && t.TryGetValue<string>(out var title) ? title : null, o["system"] is JsonValue s && s.TryGetValue<bool>(out var system) && system,
                !(o["purge"] is JsonValue p && p.TryGetValue<bool>(out var purge) && !purge), o["pauseEffect"] is JsonValue e && e.TryGetValue<string>(out var effect) ? effect : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<(IReadOnlyList<QdEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var query = db.Set<EventDeliveryEntity>().Where(d => d.GroupName == group && d.Status == Dead);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(d => d.FailedAt).Skip((Math.Max(page, 1) - 1) * size).Take(size).ToListAsync(ct);
        var ids = rows.Select(r => r.EventId).ToList();
        var events = (await db.Set<EventEntity>().Where(e => ids.Contains(e.Id)).ToListAsync(ct)).ToDictionary(e => e.Id, StringComparer.Ordinal);
        return ([.. rows.Where(r => events.ContainsKey(r.EventId)).Select(r => new QdEventDeadLetter
        {
            Id = r.EventId, Group = group, Event = ToEvent(events[r.EventId]), Attempts = r.Attempts, Error = r.Error ?? "", FailedAt = r.FailedAt ?? "",
        })], total);
    }

    /// <inheritdoc />
    public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => ReplayAsync(group, ids, null, null, ct);

    /// <summary>The event ids of a group's dead deliveries (oldest first): the chosen ones when <paramref name="ids"/> is given, at most <paramref name="limit"/>, only those that failed before <paramref name="before"/>.</summary>
    private async Task<List<string>> DeadIdsAsync(EventsDbContext db, string group, IReadOnlyList<string>? ids, int? limit, string? before, CancellationToken ct)
    {
        var query = db.Set<EventDeliveryEntity>().Where(d => d.GroupName == group && d.Status == Dead);
        if (ids != null)
        {
            var wanted = ids.ToList();
            query = query.Where(d => wanted.Contains(d.EventId));
        }
        if (before != null) query = query.Where(d => d.FailedAt != null && string.Compare(d.FailedAt, before) < 0);
        var ordered = query.OrderBy(d => d.FailedAt).ThenBy(d => d.Id).Select(d => d.EventId);
        return await (limit is { } n ? ordered.Take(n) : ordered).ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids, int? limit, string? before, CancellationToken ct = default)
    {
        var (db, gate) = await OpenWriteAsync(ct);
        try
        {
            var now = Now();
            var chosen = await DeadIdsAsync(db, group, ids, limit, before, ct);
            var count = 0;
            foreach (var part in chosen.Chunk(400))
            {
                var batch = part.ToList();
                count += await db.Set<EventDeliveryEntity>().Where(d => d.GroupName == group && d.Status == Dead && batch.Contains(d.EventId))
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, Pending).SetProperty(d => d.Attempts, 0).SetProperty(d => d.AvailableAt, now).SetProperty(d => d.Error, (string?)null)
                        .SetProperty(d => d.FailedAt, (string?)null).SetProperty(d => d.ClaimToken, (string?)null).SetProperty(d => d.LeaseUntil, (string?)null), ct);
            }
            if (count > 0) Wake();
            return count;
        }
        finally
        {
            await CloseAsync(db, gate);
        }
    }

    /// <inheritdoc />
    public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => DiscardAsync(group, ids, null, null, ct);

    /// <inheritdoc />
    public async Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids, int? limit, string? before, CancellationToken ct = default)
    {
        var (db, gate) = await OpenWriteAsync(ct);
        try
        {
            var chosen = await DeadIdsAsync(db, group, ids, limit, before, ct);
            var count = 0;
            foreach (var part in chosen.Chunk(400))
            {
                var batch = part.ToList();
                count += await db.Set<EventDeliveryEntity>().Where(d => d.GroupName == group && d.Status == Dead && batch.Contains(d.EventId)).ExecuteDeleteAsync(ct);
            }
            return count;
        }
        finally
        {
            await CloseAsync(db, gate);
        }
    }

    /// <summary>Pauses or resumes a group (contract 28.2): the column is read by every copy with its poll, this copy applies it at once. Survives a restart.</summary>
    public async Task<bool?> SetGroupStateAsync(string group, bool paused, CancellationToken ct = default)
    {
        var state = paused ? "paused" : "running";
        var (db, gate) = await OpenWriteAsync(ct);
        try
        {
            await db.Set<EventGroupEntity>().Where(g => g.Name == group && g.Kind == GroupKind).ExecuteUpdateAsync(s => s.SetProperty(g => g.State, state), ct);
        }
        finally
        {
            await CloseAsync(db, gate);
        }
        lock (_lock)
            if (_local.TryGetValue(group, out var local))
            {
                local.Paused = paused;
                local.StateKnown = true;
            }
        if (!paused) Wake();
        return true;
    }

    /// <summary>
    /// Drops the group's pending deliveries that nobody holds (pending and not under a live lease, which includes the ones waiting for a retry), in pages of 1,000 so a large backlog does not
    /// lock the table. The events stay for the other groups (and for retention); in flight and dead letters are not touched.
    /// </summary>
    public async Task<int?> PurgeGroupAsync(string group, CancellationToken ct = default)
    {
        var total = 0;
        while (true)
        {
            var (db, gate) = await OpenWriteAsync(ct);
            try
            {
                var now = Now();
                var ids = await db.Set<EventDeliveryEntity>().Where(d => d.GroupName == group && d.Status == Pending && (d.LeaseUntil == null || string.Compare(d.LeaseUntil, now) < 0))
                    .OrderBy(d => d.AvailableAt).ThenBy(d => d.Id).Take(1000).Select(d => d.Id).ToListAsync(ct);
                // The lease condition again: a delivery another copy claimed since the select is in flight now and stays
                foreach (var part in ids.Chunk(400))
                {
                    var batch = part.ToList();
                    // What was deleted, not what was selected: another copy may have claimed a row in between
                    total += await db.Set<EventDeliveryEntity>().Where(d => d.Status == Pending && (d.LeaseUntil == null || string.Compare(d.LeaseUntil, now) < 0) && batch.Contains(d.Id)).ExecuteDeleteAsync(ct);
                }
                if (ids.Count < 1000) return total;
            }
            finally
            {
                await CloseAsync(db, gate);
            }
        }
    }

    /// <summary>Completes when no handler of this copy is running (tests); deliveries that are only waiting for their time do not count.</summary>
    public async Task IdleAsync()
    {
        for (var i = 0; i < 2000 && (Volatile.Read(ref _active) > 0 || Volatile.Read(ref _queued) > 0); i++) await Task.Delay(5);
    }

    /// <summary>Runs one pass of the poller now and waits for the handlers it started (tests).</summary>
    public async Task PollNowAsync(CancellationToken ct = default)
    {
        await PassAsync(ct);
        await IdleAsync();
    }
}

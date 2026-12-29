using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Plugin.Flows;

public sealed class FlowWorkerOptions
{
    public required IFlowsStore Store { get; init; }
    public required FlowEngine Engine { get; init; }
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public FlowsServiceSettings Settings { get; init; } = new();

    /// <summary><c>maxConcurrentRuns</c> of a flow (from the compiled cache).</summary>
    public required Func<string, int> Limits { get; init; }

    public ILogger? Logger { get; init; }
}

/// <summary>
/// Claims runs that are due and advances them (contract section 9, "The worker"): at most <c>MaxParallelRuns</c> at a time, only as many claims as there
/// are free slots, one claim query per tick. A waiting run holds no slot and no timer. A hosted service; it also works without a host: call
/// <see cref="TickAsync"/> and <see cref="SettleAsync"/> (tests), or <see cref="StartAsync"/> and <see cref="StopAsync"/> by hand.
/// </summary>
public sealed class FlowWorker : BackgroundService
{
    public const int MaxClaimPerTick = 10;

    /// <summary>A claim is the run and the token it was claimed with: the token is shared by the runs of one tick, and a run can be claimed again (its lease lapsed) under a new one.</summary>
    private static string ClaimKey(string runId, string token) => $"{token}:{runId}";

    private sealed class InFlight(string runId, string token, CancellationTokenSource cts)
    {
        public string RunId { get; } = runId;
        public string Token { get; } = token;
        public CancellationTokenSource Cts { get; } = cts;
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly FlowWorkerOptions _options;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, InFlight> _inFlight = new(StringComparer.Ordinal);
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly object _lock = new();
    private ITimer? _wakeTimer;
    private DateTimeOffset _wakeDue;
    private volatile bool _draining;
    private int _ticking;

    // Wake-ups asked for, and how many the last finished pass had been asked for when it began: with nothing in the channel, equal numbers mean no pass is pending (IsIdle, for tests)
    private long _wakeRequests;
    private long _wakeHandled;

    /// <summary>The last claim filled its batch: more runs are probably due, so the next claim does not wait for the poll.</summary>
    private volatile bool _backlog;

    public FlowWorker(FlowWorkerOptions options)
    {
        _options = options;
        _time = options.TimeProvider;
    }

    /// <summary>Whether this copy runs the worker now (started as a hosted service and not finished): what its heartbeat says (contract 29.1).</summary>
    public bool IsRunning => ExecuteTask is { IsCompleted: false };

    /// <summary>How many runs are being advanced.</summary>
    public int Running
    {
        get
        {
            lock (_lock) return _inFlight.Count;
        }
    }

    private int Interval => _options.Settings.WorkerIntervalMs ?? FlowsServiceSettings.DefaultWorkerIntervalMs;

    private int MaxParallel => _options.Settings.MaxParallelRuns ?? FlowsServiceSettings.DefaultMaxParallelRuns;

    /// <summary>Looks for work now (after <paramref name="after"/>): a run was queued, or a wait is due soon. Coalesced.</summary>
    public void Wake(TimeSpan after = default)
    {
        if (_draining) return;
        if (after <= TimeSpan.Zero)
        {
            Interlocked.Increment(ref _wakeRequests);
            _signal.Writer.TryWrite(true);
            return;
        }
        lock (_lock)
        {
            // A nearer wake-up that is still pending stays: a later one never replaces it (the poll covers the later one)
            var due = _time.GetUtcNow() + after;
            if (_wakeTimer != null && _wakeDue > _time.GetUtcNow() && _wakeDue <= due) return;
            _wakeTimer?.Dispose();
            _wakeDue = due;
            _wakeTimer = _time.CreateTimer(_ =>
            {
                Interlocked.Increment(ref _wakeRequests);
                _signal.Writer.TryWrite(true);
            }, null, after, Timeout.InfiniteTimeSpan);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var requested = Volatile.Read(ref _wakeRequests);
            try
            {
                await TickAsync();
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                LogError(error);
            }
            finally
            {
                Volatile.Write(ref _wakeHandled, requested);
            }
            try
            {
                using var poll = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var delay = Task.Delay(TimeSpan.FromMilliseconds(Interval), _time, poll.Token);
                var signalled = _signal.Reader.WaitToReadAsync(poll.Token).AsTask();
                await Task.WhenAny(delay, signalled);
                await poll.CancelAsync();
                // Both are observed: a cancelled delay or wait is the normal end of the other one
                await Task.WhenAll(delay, signalled).ContinueWith(static _ => { }, CancellationToken.None);
                while (_signal.Reader.TryRead(out _))
                {
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>Claims what is due and starts advancing it; answers how many runs it claimed. Does not wait for them (see <see cref="SettleAsync"/>).</summary>
    public async Task<int> TickAsync()
    {
        if (_draining) return 0;
        var free = MaxParallel - Running;
        if (free <= 0) return 0;
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return 0;
        try
        {
            var now = _time.GetUtcNow();
            var token = Guid.NewGuid().ToString();
            var wanted = Math.Min(free, MaxClaimPerTick);
            var claimed = await _options.Store.ClaimRunsAsync(FlowTime.Iso(now), wanted, new FlowClaim(token, FlowTime.Iso(now + FlowEngine.Lease)), _options.Limits);
            // A claim that completes after shutdown began starts nothing and gives back what it took
            if (_draining)
            {
                foreach (var run in claimed)
                {
                    try
                    {
                        await _options.Store.ReleaseClaimAsync(run.Id, token);
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        LogError(error, run.Id);
                    }
                }
                return 0;
            }
            foreach (var run in claimed) Launch(run, token);
            _backlog = claimed.Count >= wanted;
            // A full batch with slots still free: claim again at once instead of waiting for the poll
            if (_backlog && free - claimed.Count > 0) Wake();
            return claimed.Count;
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    private void Launch(FlowRunRecord run, string token)
    {
        var flight = new InFlight(run.Id, token, new CancellationTokenSource());
        lock (_lock) _inFlight[ClaimKey(run.Id, token)] = flight;
        _ = RunAsync(run, flight);
    }

    /// <summary>One run's task: tracked in the in-flight set (its <see cref="InFlight.Done"/> completes after it), exceptions logged.</summary>
    private async Task RunAsync(FlowRunRecord run, InFlight flight)
    {
        try
        {
            await _options.Engine.AdvanceAsync(run, flight.Token, flight.Cts.Token);
        }
        catch (Exception error) when (error is not OperationCanceledException || !flight.Cts.IsCancellationRequested)
        {
            LogError(error, run.Id);
        }
        finally
        {
            lock (_lock) _inFlight.Remove(ClaimKey(run.Id, flight.Token));
            flight.Done.TrySetResult();
            // A slot is free and the last claim found more work than it could take: refill it without waiting for the poll
            if (_backlog) Wake();
        }
    }

    /// <summary>
    /// Nothing is running, no claim is in progress, no wake-up waits in the channel and every wake-up asked for was known to a pass that has finished: the worker does nothing until the
    /// next poll or wake-up. For tests that move the clock and must know no pass is still about to read it.
    /// </summary>
    internal bool IsIdle
    {
        get
        {
            lock (_lock)
            {
                if (_inFlight.Count != 0) return false;
            }
            return Volatile.Read(ref _ticking) == 0 && _signal.Reader.Count == 0 && Volatile.Read(ref _wakeHandled) == Volatile.Read(ref _wakeRequests);
        }
    }

    /// <summary>Completes when the runs in flight have stopped (tests and shutdown).</summary>
    public async Task SettleAsync()
    {
        while (true)
        {
            Task[] flights;
            lock (_lock) flights = [.. _inFlight.Values.Select(f => f.Done.Task)];
            if (flights.Length == 0) return;
            await Task.WhenAll(flights);
        }
    }

    /// <summary>Shutdown: running steps get the cancellation, the claims are released, no timer is left. The worker does not claim any more.</summary>
    public async Task DrainAsync(CancellationToken ct = default)
    {
        _draining = true;
        lock (_lock)
        {
            _wakeTimer?.Dispose();
            _wakeTimer = null;
        }
        // A claim still in progress finishes (and releases its runs) before the drain goes on
        while (Volatile.Read(ref _ticking) == 1) await Task.Delay(1, ct);
        InFlight[] flights;
        lock (_lock) flights = [.. _inFlight.Values];
        foreach (var flight in flights) await flight.Cts.CancelAsync();
        await Task.WhenAll(flights.Select(f => f.Done.Task)).WaitAsync(ct);
        foreach (var flight in flights)
        {
            try
            {
                await _options.Store.ReleaseClaimAsync(flight.RunId, flight.Token, ct);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                LogError(error, flight.RunId);
            }
            flight.Cts.Dispose();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await DrainAsync(cancellationToken);
    }

    public override void Dispose()
    {
        lock (_lock)
        {
            _wakeTimer?.Dispose();
            _wakeTimer = null;
        }
        base.Dispose();
    }

    private void LogError(Exception error, string? runId = null) =>
        _options.Logger?.LogError("flows: {Subject} failed: {Failure}", runId != null ? $"run {runId}" : "the worker", QdLogSafe.Failure(error));
}

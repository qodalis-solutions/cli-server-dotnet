namespace Qodalis.Server.Services;

/// <summary>
/// The token and timer of one provider call: it is cancelled when the timer fires or when the parent token is (the
/// caller's own, <c>/cancel</c>). Most drivers ignore the token, so a call is given up on when it fires
/// (<see cref="RaceAsync{T}"/>); the provider also gets the token to stop its work.
/// </summary>
internal sealed class DataExplorerOperationGuard : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly Timer _timer;
    private int _timedOut;

    public DataExplorerOperationGuard(CancellationToken parent, int timeoutMs)
    {
        TimeoutMs = timeoutMs;
        _source = CancellationTokenSource.CreateLinkedTokenSource(parent);
        _timer = new Timer(_ =>
        {
            // A cancel that came first stays a cancel
            if (_source.IsCancellationRequested) return;
            Interlocked.Exchange(ref _timedOut, 1);
            try { _source.Cancel(); } catch (ObjectDisposedException) { }
        }, null, Timeout.Infinite, Timeout.Infinite);
        Arm();
    }

    public int TimeoutMs { get; }

    /// <summary>Fires when the timer or the parent does.</summary>
    public CancellationToken Token => _source.Token;

    private void Arm()
    {
        try { _timer.Change(Math.Max(1, TimeoutMs), Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    /// <summary>Restarts the timer (a long export that keeps delivering rows is not stalled).</summary>
    public void Touch()
    {
        if (!_source.IsCancellationRequested) Arm();
    }

    /// <summary><c>timeout</c> when the timer cancelled, <c>cancelled</c> when the caller or <c>/cancel</c> did, else <c>null</c>.</summary>
    public string? Reason => !_source.IsCancellationRequested ? null
        : Volatile.Read(ref _timedOut) == 1 ? Qodalis.Server.Abstractions.DataExplorer.DataExplorerErrorCodes.Timeout
        : Qodalis.Server.Abstractions.DataExplorer.DataExplorerErrorCodes.Cancelled;

    /// <summary>The message for <see cref="Reason"/>.</summary>
    public string ReasonMessage => Volatile.Read(ref _timedOut) == 1 ? $"Query timed out after {TimeoutMs}ms" : "Query cancelled";

    /// <summary>Waits for <paramref name="task"/> or for the guard's token, whichever comes first (an abandoned task's outcome is observed and dropped).</summary>
    public async Task<T> RaceAsync<T>(Task<T> task)
    {
        if (task.IsCompleted) return await task;
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (_source.Token.Register(() => cancelled.TrySetResult()))
        {
            if (await Task.WhenAny(task, cancelled.Task) == task) return await task;
        }
        _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        _source.Token.ThrowIfCancellationRequested();
        return await task;
    }

    /// <summary>Waits for <paramref name="task"/> or for the guard's token.</summary>
    public async Task RaceAsync(Task task)
    {
        await RaceAsync(Wrap(task));
    }

    private static async Task<bool> Wrap(Task task)
    {
        await task;
        return true;
    }

    public void Dispose()
    {
        _timer.Dispose();
        _source.Dispose();
    }
}

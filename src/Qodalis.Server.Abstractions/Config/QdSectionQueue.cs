namespace Qodalis.Server.Abstractions.Config;

/// <summary>
/// Runs the tasks of one key one at a time, in the order they were queued (a failed task does not stop the next).
/// A config provider uses it per section so that a reload and a save never overlap (contract 36).
/// </summary>
public sealed class QdSectionQueue
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Task> _tails = new(StringComparer.Ordinal);

    public Task<T> RunAsync<T>(string key, Func<Task<T>> task)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_lock)
        {
            var previous = _tails.GetValueOrDefault(key) ?? Task.CompletedTask;
            var result = Chain(previous, task);
            var tail = result.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _tails[key] = tail;
            _ = tail.ContinueWith(_ =>
            {
                lock (_lock)
                {
                    if (_tails.TryGetValue(key, out var current) && ReferenceEquals(current, tail)) _tails.Remove(key);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return result;
        }
    }

    private static async Task<T> Chain<T>(Task previous, Func<Task<T>> task)
    {
        try { await previous.ConfigureAwait(false); }
        catch { /* a failed task of the same key does not stop this one */ }
        return await task().ConfigureAwait(false);
    }
}

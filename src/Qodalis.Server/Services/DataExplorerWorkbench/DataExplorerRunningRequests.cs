using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services;

/// <summary>A request the executor started: its cancellation token and the call that ends it.</summary>
public sealed class DataExplorerRunningTicket : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly Action? _done;

    internal DataExplorerRunningTicket(CancellationTokenSource source, Action? done, string? error)
    {
        _source = source;
        _done = done;
        Error = error;
    }

    /// <summary>Fires when <see cref="DataExplorerRunningRequests.Cancel"/> stops the request or the caller's own token fires.</summary>
    public CancellationToken Token => _source.Token;

    /// <summary>Set when the request was refused (its id is already running for this owner); disposing then does nothing.</summary>
    public string? Error { get; }

    /// <summary>Removes the request from the registry. Call it when the request ends, success or not.</summary>
    public void Dispose()
    {
        _done?.Invoke();
        _source.Dispose();
    }
}

/// <summary>
/// The requests that are running, by the id the client gave them, so <c>POST /cancel</c> can stop one. Kept in the
/// process (a request on another copy of the server is not seen here). Only the owner of a request can cancel it.
/// </summary>
public sealed class DataExplorerRunningRequests
{
    private readonly Dictionary<string, CancellationTokenSource> _entries = new(StringComparer.Ordinal);

    /// <summary>Every running request by the source it reads, with or without an id (a removed source stops them).</summary>
    private readonly Dictionary<string, HashSet<CancellationTokenSource>> _bySource = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Who owns a request: the user, else the client address, else everyone anonymous.</summary>
    public static string OwnerOf(DataExplorerCaller? caller) => caller?.UserId ?? caller?.RemoteAddress ?? "anonymous";

    private static string Key(string requestId, DataExplorerCaller? caller) => $"{OwnerOf(caller)}\u0000{requestId}";

    /// <summary>
    /// Registers a request. Without an id nothing is registered, but the ticket still has a token that follows the
    /// caller's. An id that the same owner already has running is refused (<see cref="DataExplorerRunningTicket.Error"/>)
    /// and replaces nothing.
    /// </summary>
    /// <param name="requestId">The id the client made up, or <c>null</c>.</param>
    /// <param name="caller">Who runs it.</param>
    /// <param name="cancellationToken">The caller's own token; cancelling it cancels the ticket's.</param>
    public DataExplorerRunningTicket Start(string? requestId, DataExplorerCaller? caller, CancellationToken cancellationToken = default, string? dataSource = null)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var key = string.IsNullOrEmpty(requestId) ? null : Key(requestId, caller);
        if (key != null)
        {
            lock (_entries)
            {
                if (_entries.ContainsKey(key)) return new DataExplorerRunningTicket(source, null, $"Request '{requestId}' is already running");
                _entries[key] = source;
            }
        }
        if (!string.IsNullOrEmpty(dataSource))
        {
            lock (_entries)
            {
                if (!_bySource.TryGetValue(dataSource, out var set)) _bySource[dataSource] = set = [];
                set.Add(source);
            }
        }
        return new DataExplorerRunningTicket(source, () =>
        {
            lock (_entries)
            {
                if (key != null && _entries.TryGetValue(key, out var current) && ReferenceEquals(current, source)) _entries.Remove(key);
                if (!string.IsNullOrEmpty(dataSource) && _bySource.TryGetValue(dataSource, out var set))
                {
                    set.Remove(source);
                    if (set.Count == 0) _bySource.Remove(dataSource);
                }
            }
        }, null);
    }

    /// <summary>Stops every running request that reads the source (it was changed or removed); returns how many.</summary>
    public int CancelSource(string dataSource)
    {
        List<CancellationTokenSource> running;
        lock (_entries) running = _bySource.TryGetValue(dataSource, out var set) ? [.. set] : [];
        foreach (var source in running)
        {
            try { source.Cancel(); }
            catch (ObjectDisposedException) { /* it ended meanwhile */ }
        }
        return running.Count;
    }

    /// <summary>Cancels a running request.</summary>
    /// <returns><c>false</c> when no request of this caller has that id (another owner's request is not seen).</returns>
    public bool Cancel(string requestId, DataExplorerCaller? caller)
    {
        CancellationTokenSource? source;
        lock (_entries) _entries.TryGetValue(Key(requestId, caller), out source);
        if (source == null) return false;
        try { source.Cancel(); } catch (ObjectDisposedException) { return false; }
        return true;
    }
}

using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>Wakes the streams of a conversation when an event of this copy was written.</summary>
public sealed class AiEventHub
{
    private readonly Dictionary<string, HashSet<TaskCompletionSource>> _waiters = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public void Wake(string conversationId)
    {
        TaskCompletionSource[] waiting;
        lock (_lock) waiting = _waiters.TryGetValue(conversationId, out var set) ? [.. set] : [];
        foreach (var w in waiting) w.TrySetResult();
    }

    /// <summary>Completes after <paramref name="ms"/>, at a wake-up of the conversation or when the token is cancelled, whichever is first.</summary>
    public async Task WaitAsync(string conversationId, int ms, CancellationToken cancellationToken)
    {
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (!_waiters.TryGetValue(conversationId, out var set)) _waiters[conversationId] = set = [];
            set.Add(wake);
        }
        try
        {
            using var left = cancellationToken.Register(() => wake.TrySetResult());
            using var timer = new CancellationTokenSource();
            var delay = Task.Delay(Math.Max(1, ms), timer.Token);
            await Task.WhenAny(wake.Task, delay);
            timer.Cancel();
        }
        finally
        {
            lock (_lock)
            {
                if (_waiters.TryGetValue(conversationId, out var set))
                {
                    set.Remove(wake);
                    if (set.Count == 0) _waiters.Remove(conversationId);
                }
            }
        }
    }
}

/// <summary>
/// The streams of conversations as server-sent events (spec section 4.6): the stored events from the number the client names, so that a client that left and came back (<c>after=&lt;seq&gt;</c>) gets what it
/// missed, once. A stream wakes at once for an event this copy wrote and reads the store again for the ones another copy wrote. <see cref="CloseAll"/> ends every stream after one last read: the
/// <c>restarting</c> event a shutdown writes reaches the clients first.
/// </summary>
public sealed class AiStreams(Func<IAiStore> store, AiEventHub hub, AiStreamOptions options, ILogger? logger = null)
{
    private const int Batch = 200;
    private readonly HashSet<CancellationTokenSource> _open = [];
    private readonly object _lock = new();
    private volatile bool _closing;

    /// <summary>The number of streams that are open.</summary>
    public int OpenCount
    {
        get
        {
            lock (_lock) return _open.Count;
        }
    }

    /// <summary>Serves the events of a conversation from <paramref name="after"/> (exclusive) until the client leaves or the plugin shuts down.</summary>
    public async Task ServeAsync(HttpContext http, string conversationId, int after)
    {
        var closing = new CancellationTokenSource();
        lock (_lock)
        {
            _open.Add(closing);
            if (_closing) closing.Cancel();
        }
        var left = http.RequestAborted;
        http.Response.StatusCode = 200;
        http.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        http.Response.Headers.CacheControl = "no-cache, no-transform";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        try
        {
            await http.Response.StartAsync(left);
            await http.Response.Body.FlushAsync(left);
            var cursor = after;
            var lastWrite = Environment.TickCount64;
            var finalRead = false;
            using var wake = CancellationTokenSource.CreateLinkedTokenSource(left, closing.Token);
            while (!left.IsCancellationRequested)
            {
                var events = await store().Events.AfterAsync(conversationId, cursor, Batch);
                foreach (var e in events)
                {
                    if (left.IsCancellationRequested) return;
                    await http.Response.WriteAsync($"event: {e.Type.Replace("\r", "").Replace("\n", "")}\nid: {e.Seq}\ndata: {AiJson.Text(e.Data)}\n\n", Encoding.UTF8, left);
                    cursor = e.Seq;
                    lastWrite = Environment.TickCount64;
                }
                if (events.Count > 0) await http.Response.Body.FlushAsync(left);
                if (events.Count == Batch) continue;
                if (closing.IsCancellationRequested)
                {
                    // The close was asked: one more read after it, so that what was written just before reaches the client
                    if (finalRead) return;
                    finalRead = true;
                    continue;
                }
                var quiet = Environment.TickCount64 - lastWrite;
                if (quiet >= options.CommentMs)
                {
                    await http.Response.WriteAsync(": keep-alive\n\n", Encoding.UTF8, left);
                    await http.Response.Body.FlushAsync(left);
                    lastWrite = Environment.TickCount64;
                }
                var next = (int)Math.Max(1, Math.Min(options.PollMs, options.CommentMs - (Environment.TickCount64 - lastWrite)));
                await hub.WaitAsync(conversationId, next, wake.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // the client went away
        }
        catch (Exception e)
        {
            // the store failed or the connection broke: the stream ends, the client reconnects with the last id it saw (the type only: a driver's message can name the host)
            logger?.LogError("ai: the event stream of conversation {Id} ended: {Type}", conversationId, e.GetType().Name);
        }
        finally
        {
            lock (_lock) _open.Remove(closing);
            closing.Dispose();
        }
    }

    /// <summary>Ends every open stream, and every one opened from now on, after one last read of the store (the clients reconnect to another copy or to this one when it is back).</summary>
    public void CloseAll()
    {
        CancellationTokenSource[] open;
        lock (_lock)
        {
            _closing = true;
            open = [.. _open];
        }
        foreach (var c in open)
        {
            try { c.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
}

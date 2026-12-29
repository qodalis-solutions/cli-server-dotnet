using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Qodalis.Server.Abstractions.Output;

namespace Qodalis.Server.Services;

/// <summary>
/// The prompts waiting for an answer (server output v2, <c>POST /execute/stream/answer</c>). In-process state only:
/// with several instances behind a load balancer the answer must reach the instance that holds the stream (sticky
/// sessions).
/// </summary>
public sealed class CliPromptBroker
{
    private readonly ConcurrentDictionary<string, CliPromptStream> _streams = new(StringComparer.Ordinal);

    /// <summary>Opens a stream for one request of <paramref name="ownerId"/> (null: not signed in).</summary>
    public CliPromptStream Open(string? ownerId)
    {
        while (true)
        {
            var stream = new CliPromptStream(NewStreamId(), ownerId, this);
            if (_streams.TryAdd(stream.StreamId, stream)) return stream;
        }
    }

    /// <summary>Answers prompt <paramref name="promptId"/> of a stream; false for an unknown or finished stream or
    /// prompt, or a stream of another signed-in user.</summary>
    public bool TryAnswer(string? streamId, string? promptId, string? callerId, CliPromptAnswer answer)
    {
        if (string.IsNullOrEmpty(streamId) || string.IsNullOrEmpty(promptId)) return false;
        if (!_streams.TryGetValue(streamId, out var stream)) return false;
        if (!string.Equals(stream.OwnerId, callerId, StringComparison.Ordinal)) return false;
        return stream.TryAnswer(promptId, answer);
    }

    /// <summary>The number of open streams (tests).</summary>
    public int OpenStreams => _streams.Count;

    internal void Close(CliPromptStream stream) => _streams.TryRemove(new KeyValuePair<string, CliPromptStream>(stream.StreamId, stream));

    /// <summary>128 random bits, base64url without padding.</summary>
    private static string NewStreamId() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>The prompts of one <c>/execute/stream</c> request: one waits at a time.</summary>
public sealed class CliPromptStream : IDisposable
{
    private readonly CliPromptBroker _broker;
    private readonly object _gate = new();
    private string? _pendingId;
    private TaskCompletionSource<CliPromptAnswer>? _pending;

    internal CliPromptStream(string streamId, string? ownerId, CliPromptBroker broker)
    {
        StreamId = streamId;
        OwnerId = ownerId;
        _broker = broker;
    }

    /// <summary>The id sent with every prompt of the request.</summary>
    public string StreamId { get; }

    /// <summary>The signed-in caller who may answer (null: not signed in).</summary>
    public string? OwnerId { get; }

    /// <summary>
    /// Makes <paramref name="promptId"/> answerable. Call it before the prompt is sent to the client: a fast client may answer
    /// before <see cref="WaitAsync"/> starts, and that answer must not be refused as an unknown prompt.
    /// </summary>
    public void Prepare(string promptId)
    {
        lock (_gate)
        {
            _pendingId = promptId;
            _pending = new TaskCompletionSource<CliPromptAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>Waits for the answer to <paramref name="promptId"/> (see <see cref="Prepare"/>); cancelled on timeout or abort.</summary>
    public async Task<CliPromptAnswer> WaitAsync(string promptId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        TaskCompletionSource<CliPromptAnswer> pending;
        lock (_gate)
        {
            if (_pending == null || !string.Equals(_pendingId, promptId, StringComparison.Ordinal))
            {
                _pendingId = promptId;
                _pending = new TaskCompletionSource<CliPromptAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            pending = _pending;
        }
        try
        {
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout > TimeSpan.Zero) timer.CancelAfter(timeout);
            using (timer.Token.Register(() => pending.TrySetResult(CliPromptAnswer.Cancel)))
            {
                return await pending.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pending, pending))
                {
                    _pending = null;
                    _pendingId = null;
                }
            }
        }
    }

    internal bool TryAnswer(string promptId, CliPromptAnswer answer)
    {
        TaskCompletionSource<CliPromptAnswer>? pending;
        lock (_gate)
        {
            if (_pending == null || !string.Equals(_pendingId, promptId, StringComparison.Ordinal)) return false;
            // Left in place (WaitAsync clears it): an answer that comes before the wait started must still be found by it, and a second answer finds the prompt answered
            pending = _pending;
        }
        // Detach the value from the request's JSON document
        return pending.TrySetResult(answer.Cancelled ? answer : new CliPromptAnswer(false, answer.Value.Clone()));
    }

    /// <summary>Ends the stream: a waiting prompt is cancelled and later answers get 404.</summary>
    public void Dispose()
    {
        _broker.Close(this);
        TaskCompletionSource<CliPromptAnswer>? pending;
        lock (_gate)
        {
            pending = _pending;
            _pending = null;
            _pendingId = null;
        }
        pending?.TrySetResult(CliPromptAnswer.Cancel);
    }
}

/// <summary>Body of <c>POST /api/v1/qd/execute/stream/answer</c>.</summary>
public sealed class CliPromptAnswerRequest
{
    /// <summary>The stream id of the prompt event.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("streamId")]
    public string? StreamId { get; set; }

    /// <summary>The prompt id (<c>p1</c>, ...).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string? Id { get; set; }

    /// <summary>The answer: boolean, option value, option values, or string by kind.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("value")]
    public JsonElement? Value { get; set; }

    /// <summary>True when the user cancelled (Esc, Ctrl+C).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("cancelled")]
    public bool? Cancelled { get; set; }
}

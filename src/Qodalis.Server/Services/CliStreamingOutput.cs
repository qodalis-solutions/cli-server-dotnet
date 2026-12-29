using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Models;

namespace Qodalis.Server.Services;

/// <summary>
/// The <see cref="ICliOutput"/> of <c>/execute/stream</c>: each block is sent as <c>event: output</c> when it is
/// written (in order), prompts as <c>event: prompt</c> when the request is interactive.
/// </summary>
public sealed class CliStreamingOutput : CliOutputBase, IDisposable
{
    private readonly Func<string, object, Task> _send;
    private readonly CliPromptBroker? _broker;
    private readonly string? _ownerId;
    private readonly TimeSpan _promptTimeout;
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private CliPromptStream? _stream;

    /// <param name="send">Writes one SSE event (name, data).</param>
    /// <param name="version">The output version the client renders.</param>
    /// <param name="interactive">Whether the client answers prompts (needs <paramref name="broker"/>).</param>
    /// <param name="command">The command line (prompt flags).</param>
    /// <param name="maxTableRows">Rows an unpaged table is cut to.</param>
    /// <param name="broker">Holds the prompts waiting for an answer.</param>
    /// <param name="ownerId">The signed-in caller who may answer.</param>
    /// <param name="promptTimeout">How long a prompt waits.</param>
    /// <param name="cancellationToken">The request's token.</param>
    /// <param name="sessions">Whether the client can open interactive sessions.</param>
    public CliStreamingOutput(Func<string, object, Task> send, int version, bool interactive, CliProcessCommand? command,
        int maxTableRows, CliPromptBroker? broker, string? ownerId, TimeSpan promptTimeout, CancellationToken cancellationToken, bool sessions = false)
        : base(version, interactive && broker != null, command, maxTableRows, cancellationToken, sessions)
    {
        _send = send;
        _broker = broker;
        _ownerId = ownerId;
        _promptTimeout = promptTimeout;
    }

    /// <summary>Waits until every block written so far is sent.</summary>
    public Task FlushAsync()
    {
        lock (_gate) return _tail;
    }

    /// <summary>Sends a value that is not a block as is (stream processors may emit any object).</summary>
    public void EmitRaw(object value) => Enqueue(() => _send("output", value));

    /// <inheritdoc />
    protected override void Write(CliServerOutput block) => Enqueue(() => _send("output", block));

    /// <inheritdoc />
    protected override async Task<CliPromptAnswer> AskAsync(CliPromptRequest prompt)
    {
        _stream ??= _broker!.Open(_ownerId);
        var data = new Dictionary<string, object?>
        {
            ["streamId"] = _stream.StreamId,
            ["id"] = prompt.Id,
            ["kind"] = prompt.Kind,
            ["message"] = prompt.Message,
        };
        if (prompt.Default != null) data["default"] = prompt.Default;
        if (prompt.Options != null) data["options"] = prompt.Options;
        if (prompt.Placeholder != null) data["placeholder"] = prompt.Placeholder;
        _stream.Prepare(prompt.Id); // before the client can see the prompt, so a fast answer is never refused
        Enqueue(() => _send("prompt", data));
        await FlushAsync().ConfigureAwait(false);
        return await _stream.WaitAsync(prompt.Id, _promptTimeout, CancellationToken).ConfigureAwait(false);
    }

    private void Enqueue(Func<Task> work)
    {
        lock (_gate) _tail = After(_tail, work);
    }

    private static async Task After(Task previous, Func<Task> work)
    {
        await previous.ConfigureAwait(false);
        await work().ConfigureAwait(false);
    }

    /// <summary>Closes the prompt stream: later answers get 404.</summary>
    public void Dispose() => _stream?.Dispose();
}

using System.Runtime.CompilerServices;
using Qodalis.Server.Abstractions.Connections;

namespace Qodalis.Server.Plugin.Ai.Testing;

/// <summary>One step of a script: the events of one model call, a function of the request that gives them, or an exception the call throws.</summary>
public sealed class AiScriptStep
{
    public IReadOnlyList<AiChatEvent>? Events { get; init; }
    public Func<AiChatRequest, IReadOnlyList<AiChatEvent>>? Respond { get; init; }
    public Exception? Throw { get; init; }

    public static implicit operator AiScriptStep(List<AiChatEvent> events) => new() { Events = events };
    public static implicit operator AiScriptStep(AiChatEvent[] events) => new() { Events = events };
    public static AiScriptStep Failing(Exception e) => new() { Throw = e };
    public static AiScriptStep From(Func<AiChatRequest, IReadOnlyList<AiChatEvent>> respond) => new() { Respond = respond };
}

/// <summary>
/// A provider that plays a script (type <c>test</c>, connection type <c>ai-test</c>): the tests of the core and of the HTTP API drive the turn with it. Every request it gets is kept
/// in <see cref="Requests"/>. A model call after the script ran out throws. The iteration stops when the call is cancelled.
/// </summary>
public sealed class AiScriptedProvider : IQdAiProvider
{
    public const string ModelId = "test-model";

    private readonly Queue<AiScriptStep> _steps;
    private readonly object _lock = new();
    private readonly List<AiChatRequest> _requests = [];

    public AiScriptedProvider(IEnumerable<AiScriptStep>? script = null) => _steps = new(script ?? []);

    public string Type => "test";
    public string Title => "Test provider";
    public string ConnectionType => "ai-test";

    public IReadOnlyList<AiChatRequest> Requests
    {
        get
        {
            lock (_lock) return [.. _requests];
        }
    }

    /// <summary>Adds steps at the end of the script.</summary>
    public void Push(params AiScriptStep[] steps)
    {
        lock (_lock) foreach (var s in steps) _steps.Enqueue(s);
    }

    public static AiModelInfo Model() => new()
    {
        Id = ModelId,
        Title = "Test model",
        Listed = "table",
        Capabilities = new AiCapabilities
        {
            Tools = true, ParallelTools = true, Streaming = true, Images = true, Files = true, Reasoning = true, StructuredOutput = true, PromptCaching = true, ContextWindow = 100_000, MaxOutput = 8192,
        },
    };

    public Task<IReadOnlyList<AiModelInfo>> ModelsAsync(QdResolvedConnection connection, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AiModelInfo>>([Model()]);

    public async IAsyncEnumerable<AiChatEvent> ChatAsync(AiChatRequest request, QdResolvedConnection connection, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        AiScriptStep step;
        lock (_lock)
        {
            _requests.Add(request);
            if (!_steps.TryDequeue(out step!)) throw new InvalidOperationException("the script of the test provider ran out");
        }
        if (step.Throw is not null) throw step.Throw;
        var events = step.Respond is not null ? step.Respond(request) : step.Events ?? [];
        foreach (var e in events)
        {
            if (cancellationToken.IsCancellationRequested) yield break;
            yield return e;
            await Task.Yield();
        }
    }
}

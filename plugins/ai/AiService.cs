namespace Qodalis.Server.Plugin.Ai;

/// <summary>The plugin service <c>ai</c> (<see cref="AiConstants.Service"/>): what the provider plugins join and what the rest of the plugin reads.</summary>
public sealed class AiService
{
    private readonly Func<AiSettings> _settings;
    private IAiStore? _store;

    public AiService(AiProviders providers, Func<AiSettings> settings, Func<long>? now = null)
    {
        Providers = providers;
        _settings = settings;
        Now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public AiProviders Providers { get; }

    /// <summary>The milliseconds since 1970 (the tests set a clock).</summary>
    public Func<long> Now { get; }

    /// <summary>The live settings.</summary>
    public AiSettings Settings => _settings();

    /// <summary>The store (<c>memory</c> or <c>sql</c>) once the plugin started; before that an <see cref="InvalidOperationException"/>.</summary>
    public IAiStore Store => _store ?? throw new InvalidOperationException("the ai plugin has not started");

    public bool Started => _store is not null;

    /// <summary>Why the plugin could not start (an unknown or unavailable database); null when it did, or has not tried yet.</summary>
    public string? StartProblem { get; internal set; }

    /// <summary>The turn runner (null until the plugin has started).</summary>
    public AiTurnRunner? Runner { get; private set; }

    /// <summary>The model calls of the plugin (null while the plugin is not configured).</summary>
    public AiCompletion? Completion { get; private set; }

    /// <summary>Who a turn runs as (set when the plugin starts); the API stores its callers' identity through it.</summary>
    internal AiIdentity? Identity { get; set; }

    /// <summary>Tells the Console's socket (the owner's only) that a conversation of the person changed.</summary>
    internal Action<string, string> Announce { get; set; } = (_, _) => { };

    /// <summary>Writes an entry of the audit log (a failure never reaches the caller).</summary>
    internal Action<Qodalis.Server.Abstractions.Audit.AuditEntry> WriteAudit { get; set; } = _ => { };

    /// <summary>The connection of the setting <c>connection</c>, resolved now; null when none is chosen.</summary>
    internal Func<Qodalis.Server.Abstractions.Connections.QdResolvedConnection?> Connection { get; set; } = () => null;

    /// <summary>The clock of the plugin.</summary>
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    internal void SetStore(IAiStore store) => _store = store;

    /// <summary>Gives the service the model calls of the plugin (called once the plugin is configured).</summary>
    internal void Bind(AiCompletion completion) => Completion = completion;

    /// <summary>
    /// One model call without tools. It counts against the budget of <paramref name="caller"/> and writes a usage row with <see cref="AiCompleteRequest.Purpose"/>. With a schema the answer is parsed and
    /// checked (<see cref="AiCompleteResult.Structured"/>), with one repair call for a model that cannot answer in a schema by itself. Throws <see cref="AiCapabilityError"/> when the request needs a capability the model
    /// lacks (naming it), and <see cref="AiError"/> (<c>not_configured</c>, <c>budget_user</c>, ...) otherwise.
    /// </summary>
    public Task<AiCompleteResult> CompleteAsync(AiCompleteRequest request, Qodalis.Server.Security.QdPrincipal caller, CancellationToken cancellationToken = default) =>
        Completion is null ? Task.FromException<AiCompleteResult>(new AiError("not_configured", AiSentences.NotConfigured, 503)) : Completion.CompleteAsync(request, caller.UserId, cancellationToken);

    /// <summary>What the model can do (<see cref="AiCompletion.Assistant"/> or <see cref="AiCompletion.Small"/>); null when the assistant is not configured.</summary>
    public AiCapabilities? Capabilities(string model = AiCompletion.Assistant) => Completion?.Capabilities(model);

    /// <summary>Asks the provider for its models now (kept 10 minutes), so that <see cref="Capabilities"/> is exact.</summary>
    public Task RefreshAsync() => Completion?.RefreshAsync() ?? Task.CompletedTask;

    internal void SetRunner(AiTurnRunner runner) => Runner = runner;

    /// <summary>Joins a model provider (the provider plugins call it while they start).</summary>
    public void RegisterProvider(IQdAiProvider provider)
    {
        Providers.Register(provider);
        // The first list of models is asked now, so that `Capabilities` knows the model by the time it is needed
        _ = Completion?.RefreshAsync();
    }
}

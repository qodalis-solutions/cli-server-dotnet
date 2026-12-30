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

    internal void SetStore(IAiStore store) => _store = store;

    /// <summary>Joins a model provider (the provider plugins call it while they start).</summary>
    public void RegisterProvider(IQdAiProvider provider) => Providers.Register(provider);
}

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Health;

namespace Qodalis.Cli.Config;

/// <summary>
/// Settings reach every copy (contract 35.2): on <c>config:changed</c> from another copy, the provider the event names reads the section again from its
/// store and applies it as a local save does. A section that fails keeps its old value, is warned about and raises the health entry
/// <c>config:reload</c> until a later reload of it works.
/// </summary>
public sealed class CliConfigReloader(CliConfigRegistry registry, string instanceId, ICliServiceHealth? health, ILogger? logger = null)
{
    /// <summary>The title of the system subscription on <c>config:changed</c> (core and admin).</summary>
    public const string Title = "Reloads changed settings";

    /// <summary>The health entry that fails while a section could not be reloaded.</summary>
    public const string HealthId = "config:reload";

    private readonly Dictionary<string, string> _failing = new(StringComparer.Ordinal);
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    /// <summary>The handler of the subscription: <paramref name="source"/> is the plugin that subscribes (<c>core</c>, or a plugin for the providers that name it).</summary>
    public Func<CliEvent, CancellationToken, Task> Handler(string source = "core") => (e, ct) => HandleAsync(e, source, ct);

    public async Task HandleAsync(CliEvent e, string source, CancellationToken ct = default)
    {
        var data = e.Data;
        if (data == null) return;
        if (data.TryGetValue("origin", out var origin) && origin?.ToString() == instanceId) return;
        var providerId = data.TryGetValue("provider", out var p) ? p?.ToString() : null;
        var sectionId = data.TryGetValue("section", out var s) ? s?.ToString() : null;
        if (string.IsNullOrEmpty(providerId) || string.IsNullOrEmpty(sectionId)) return;
        if (registry.Find(providerId) is not ICliReloadableConfigProvider provider || (provider.ReloadSource ?? "core") != source) return;
        var key = $"{provider.Id}.{sectionId}";
        try
        {
            await provider.ReloadSectionAsync(sectionId, ct);
            bool recovered;
            lock (_failing) recovered = _failing.Remove(key) && _failing.Count == 0;
            if (recovered) health?.ReportOk(HealthId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = $"could not reload the setting section {key}: {ex.Message}";
            _logger.LogWarning("[config] {Message}", message);
            lock (_failing) _failing[key] = message;
            health?.ReportFailure(HealthId, message);
        }
    }
}

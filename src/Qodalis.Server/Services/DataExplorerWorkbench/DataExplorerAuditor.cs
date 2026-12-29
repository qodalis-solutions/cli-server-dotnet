using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Services;

/// <summary>
/// Writes the data explorer's audit entries when the source audits and the server keeps an audit log
/// (<see cref="IAuditStore"/>, for example the users plugin). A failing audit log does not fail the operation.
/// </summary>
internal sealed class DataExplorerAuditor(IServiceProvider? services, TimeProvider time, ILogger logger)
{
    /// <summary>Longest query or object text kept in an audit entry.</summary>
    public const int TextMaxLength = 2000;

    /// <summary>Cuts a text to <see cref="TextMaxLength"/>.</summary>
    public static string Truncate(string text) => text.Length > TextMaxLength ? text[..TextMaxLength] + "…" : text;

    /// <summary>Writes one entry (<paramref name="properties"/> plus the duration and origin).</summary>
    public async Task LogAsync(
        string eventName,
        DataExplorerProviderOptions options,
        DataExplorerCaller? caller,
        Dictionary<string, object?> properties,
        long durationMs,
        string? origin)
    {
        if (!options.Audit) return;
        try
        {
            var store = services?.GetService<IAuditStore>();
            if (store == null) return;
            properties["durationMs"] = durationMs;
            if (origin != null) properties["origin"] = origin;
            await store.LogAsync(new AuditEntry
            {
                Id = Guid.NewGuid().ToString(),
                Timestamp = time.GetUtcNow().ToUnixTimeMilliseconds(),
                Event = eventName,
                Username = caller?.UserName ?? "anonymous",
                UserId = caller?.UserId,
                Details = options.Name,
                Target = options.Name,
                Properties = properties,
                Metadata = new AuditMetadata
                {
                    RemoteAddress = caller?.RemoteAddress,
                    SessionId = caller?.SessionId,
                    DurationMs = durationMs,
                },
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not write the data explorer audit entry for source '{Source}': {Failure}", options.Name, QdLogSafe.Failure(ex));
        }
    }
}

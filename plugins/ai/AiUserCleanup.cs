using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Events;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>A deleted user loses their conversations (and with them the messages, approvals and events); the usage rows stay, as the totals of the server.</summary>
public static class AiUserCleanup
{
    /// <summary>The event the users plugin publishes when an account is deleted.</summary>
    public const string UserDeleted = "user:deleted";

    public static IDisposable Subscribe(IQdEventBus bus, IAiStore store, ILogger? logger) =>
        bus.Subscribe(UserDeleted, async (e, _) =>
        {
            var userId = e.Data.TryGetValue("userId", out var v) ? v switch { string s => s, System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } j => j.GetString(), _ => null } : null;
            if (string.IsNullOrEmpty(userId)) return;
            try
            {
                await store.Conversations.DeleteForUserAsync(userId);
            }
            catch (Exception ex)
            {
                logger?.LogError("ai: the conversations of a deleted user could not be deleted: {Message}", Qodalis.Server.Abstractions.Secrets.QdSecretRedaction.Redact(ex.Message));
            }
        });
}

/// <summary>The shell runner of the server, as the assistant stops the commands of a conversation.</summary>
internal sealed class AiShellAdapter(Qodalis.Server.Services.QdShellRunner runner) : IAiShell
{
    public async Task StopStartedByAsync(Qodalis.Server.Security.QdToolOrigin origin) => await runner.StopStartedByAsync(origin);
}

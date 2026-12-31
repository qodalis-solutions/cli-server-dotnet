using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>A page of a list: the items of the page and the total.</summary>
public sealed record AiPage<T>(IReadOnlyList<T> Items, int Total);

/// <summary>A field of a patch: not set (left alone), or set to a value (null clears an optional field).</summary>
public readonly struct Opt<T>
{
    public Opt(T value)
    {
        IsSet = true;
        Value = value;
    }

    public bool IsSet { get; }
    public T Value { get; }

    public static implicit operator Opt<T>(T value) => new(value);
}

/// <summary>A change to a conversation: the fields to write; a null clears an optional one. The last number of its events is the event store's alone.</summary>
public sealed class AiConversationPatch
{
    public Opt<string> UserName { get; set; }
    public Opt<string> Title { get; set; }
    public Opt<string> Status { get; set; }
    public Opt<System.Text.Json.Nodes.JsonObject> Auth { get; set; }
    public Opt<string?> OwnerId { get; set; }
    public Opt<string?> LeaseUntil { get; set; }
    public Opt<string> ProviderType { get; set; }
    public Opt<string> Model { get; set; }
    public Opt<List<string>> Grants { get; set; }
    public Opt<List<string>> LoadedTools { get; set; }
    public Opt<string?> Summary { get; set; }
    public Opt<int?> SummaryUpTo { get; set; }
    public Opt<AiUsage> Tokens { get; set; }
    public Opt<string> UpdatedAt { get; set; }
}

/// <summary>What a write to a conversation requires of it first: a status, an owner (a null owner: nobody owns it), or both; a field left out is not checked.</summary>
public sealed class AiExpect
{
    public string? Status { get; init; }
    public Opt<string?> OwnerId { get; init; }
}

/// <summary>A decision on an approval.</summary>
public sealed class AiDecision
{
    /// <summary><c>approved</c> or <c>denied</c>.</summary>
    public required string Status { get; init; }

    public string? Scope { get; init; }
    public string? Reason { get; init; }
    public required string DecidedBy { get; init; }
    public required string DecidedAt { get; init; }

    /// <summary>The arguments the person edited (the hash and class come with them).</summary>
    public System.Text.Json.Nodes.JsonObject? Args { get; init; }

    public string? ArgsHash { get; init; }
    public string? Class { get; init; }
}

/// <summary>Tokens summed over rows (<see cref="Billable"/> as <see cref="AiUsage.Billable()"/> adds it per call).</summary>
public class AiUsageTotals
{
    public long Input { get; set; }
    public long Output { get; set; }
    public long CacheRead { get; set; }
    public long CacheWrite { get; set; }
    public long Billable { get; set; }

    /// <summary>The sum of the stored cost of the rows; null when no row has a cost.</summary>
    public double? Cost { get; set; }
}

public sealed class AiUsageDay : AiUsageTotals
{
    public required string Day { get; set; }
}

public sealed class AiUsageDayModel : AiUsageTotals
{
    public required string Day { get; set; }
    public required string Model { get; set; }
}

public sealed class AiUsageUser : AiUsageTotals
{
    public required string UserId { get; set; }
}

public interface IAiConversationStore
{
    Task CreateAsync(AiConversation conversation);

    Task<AiConversation?> GetAsync(string id);

    /// <summary>
    /// Writes the patch; with <paramref name="expect"/>, only while the conversation has that status and that owner, compared under the same lock as the write, so a
    /// copy that lost its lease cannot renew over the copy that took the conversation over. False: not found, or an expectation did not match (nothing written).
    /// </summary>
    Task<bool> UpdateAsync(string id, AiConversationPatch patch, AiExpect? expect = null);

    /// <summary>One person's conversations, the most recently updated first; <paramref name="q"/> matches the title (case-insensitive).</summary>
    Task<AiPage<AiConversation>> ListAsync(string userId, QdPageRequest paging, string? q = null);

    /// <summary>With its messages, approvals and events.</summary>
    Task<bool> DeleteAsync(string id);

    /// <summary><c>running</c> or <c>restarting</c> conversations whose lease ended before <paramref name="now"/>.</summary>
    Task<IReadOnlyList<AiConversation>> TakeOverCandidatesAsync(string now);

    /// <summary>Removes the idle and interrupted conversations not updated since <paramref name="before"/> (with their messages, approvals and events); the count.</summary>
    Task<int> DeleteOlderThanAsync(string before);

    /// <summary>Removes every conversation of the person (usage rows stay); the count.</summary>
    Task<int> DeleteForUserAsync(string userId);

    /// <summary>The name stored on each person's latest conversation (people without a named conversation are left out).</summary>
    Task<IReadOnlyDictionary<string, string>> LatestUserNamesAsync(IReadOnlyList<string> userIds);
}

public interface IAiMessageStore
{
    /// <summary>Gives the message the next index of its conversation.</summary>
    Task<AiStoredMessage> AppendAsync(AiStoredMessage message);

    Task<AiPage<AiStoredMessage>> ListAsync(string conversationId, QdPageRequest paging);

    Task<IReadOnlyList<AiStoredMessage>> AllAsync(string conversationId);
}

public interface IAiApprovalStore
{
    Task CreateAsync(AiApproval approval);

    Task<AiApproval?> GetAsync(string id);

    /// <summary>Decides a pending approval: true once, false when it is not pending (or does not exist).</summary>
    Task<bool> DecideAsync(string id, AiDecision decision);

    Task<IReadOnlyList<AiApproval>> PendingAsync(string conversationId);

    /// <summary>Every approval of the conversation, whatever its status, in the order they were created.</summary>
    Task<IReadOnlyList<AiApproval>> ListAsync(string conversationId);

    /// <summary>Marks the pending approvals of the conversation <c>expired</c>; the count.</summary>
    Task<int> ExpireAsync(string conversationId);

    /// <summary>Marks the approved approvals of these calls <c>expired</c> (the call never ran: the decision no longer stands); the count.</summary>
    Task<int> ExpireApprovedAsync(string conversationId, IReadOnlyList<string> callIds);
}

public interface IAiEventStore
{
    /// <summary>Stores an event with the next number of the conversation (1, 2, 3...), never reused.</summary>
    Task<int> AppendAsync(string conversationId, string type, System.Text.Json.Nodes.JsonNode? data);

    Task<IReadOnlyList<AiEvent>> AfterAsync(string conversationId, int seq, int limit);

    /// <summary>Removes the events recorded before <paramref name="before"/> of conversations that are not running; the count.</summary>
    Task<int> PruneAsync(string before);
}

public interface IAiUsageStore
{
    Task AddAsync(AiUsageRow row);

    /// <summary>Billable tokens of one person (or of everyone: null) from <paramref name="from"/> (inclusive) to <paramref name="to"/> (exclusive).</summary>
    Task<long> SumBillableAsync(string? userId, string from, string to);

    /// <summary>One row per UTC day, oldest first.</summary>
    Task<IReadOnlyList<AiUsageDay>> ByDayAsync(string userId, string from, string to);

    /// <summary>One row per UTC day and model, oldest day first; no user: everyone.</summary>
    Task<IReadOnlyList<AiUsageDayModel>> ByDayModelAsync(string? userId, string from, string to);

    /// <summary>One row per person, the most tokens first.</summary>
    Task<AiPage<AiUsageUser>> ByUserAsync(string from, string to, QdPageRequest paging);
}

/// <summary>What the plugin keeps: conversations with their messages, approvals and events, and the usage rows.</summary>
public interface IAiStore
{
    /// <summary><c>memory</c> or <c>sql</c>.</summary>
    string Kind { get; }

    IAiConversationStore Conversations { get; }
    IAiMessageStore Messages { get; }
    IAiApprovalStore Approvals { get; }
    IAiEventStore Events { get; }
    IAiUsageStore Usage { get; }

    Task ReadyAsync();
}

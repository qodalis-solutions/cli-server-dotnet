namespace Qodalis.Server.Plugin.Messaging;

/// <summary>
/// Where the messaging plugin keeps its data: in memory (<see cref="InMemoryMessagingStore"/>) or a database
/// (<c>Qodalis.Server.Plugin.Messaging.EfCore</c>). Implementations are singletons and thread-safe. The rules (rendering, suppression,
/// the rate limit, retries, failover) live in <see cref="MessagingService"/>; a store only keeps and finds.
/// </summary>
public interface IMessagingStore
{
    /// <summary>Saves a new message with its first event, its recipients (for the rate limit and the <c>to</c> filter) and the content of its attachments, together.</summary>
    Task InsertMessageAsync(MessageRecord message, MessageEventRecord firstEvent, IReadOnlyList<MessageAttachment>? attachments = null, CancellationToken ct = default);

    /// <summary>Saves several new messages with their first events and attachments in one transaction (a split push or chat): all of them or none. Throws <see cref="DuplicateIdempotencyKeyException"/> when a key is taken.</summary>
    Task InsertMessagesAsync(IReadOnlyList<(MessageRecord Message, MessageEventRecord First, IReadOnlyList<MessageAttachment>? Attachments)> messages, CancellationToken ct = default);

    /// <summary>The content of a message's (or a capture item's) attachments, in order; empty when it has none or they are gone.</summary>
    Task<IReadOnlyList<MessageAttachment>> GetAttachmentsAsync(string ownerId, CancellationToken ct = default);

    Task<MessageRecord?> GetMessageAsync(string id, CancellationToken ct = default);

    /// <summary>The message with this idempotency key created at or after <paramref name="since"/>.</summary>
    Task<MessageRecord?> FindByIdempotencyKeyAsync(string key, DateTimeOffset since, CancellationToken ct = default);

    /// <summary>Queued messages due at <paramref name="now"/> (<c>SendAt</c> and <c>NextAttemptAt</c> passed), oldest first.</summary>
    Task<IReadOnlyList<MessageRecord>> ListDueAsync(DateTimeOffset now, int limit, CancellationToken ct = default);

    /// <summary>Moves a queued message to <c>sending</c> (<c>UPDATE … WHERE Status = 'queued'</c>); false when another worker (or a cancel) got there first.</summary>
    Task<bool> ClaimAsync(string id, DateTimeOffset now, bool onlyDue = true, string? claimToken = null, DateTimeOffset? leaseUntil = null, CancellationToken ct = default);

    /// <summary>
    /// Replaces the mutable fields and appends the event (when given), together; with a <paramref name="guard"/> only while the row still matches it
    /// (<c>UPDATE … WHERE</c>). False when nothing was written (the row is gone or no longer as expected). The claim is released when the new status is not <c>sending</c>.
    /// </summary>
    Task<bool> UpdateMessageAsync(MessageRecord message, MessageEventRecord? evt, WriteGuard? guard = null, CancellationToken ct = default);

    /// <summary>Puts messages in <c>sending</c> whose lease ended before <paramref name="now"/> (or, without a lease, that were last changed before <paramref name="before"/>) back in the queue; the count.</summary>
    Task<int> RequeueStuckAsync(DateTimeOffset before, DateTimeOffset now, CancellationToken ct = default);

    /// <summary>Newest first.</summary>
    Task<(IReadOnlyList<MessageRecord> Items, int Total)> ListMessagesAsync(MessageQuery query, CancellationToken ct = default);

    Task<IReadOnlyList<MessageEventRecord>> ListEventsAsync(string messageId, CancellationToken ct = default);

    /// <summary>
    /// Messages to this address on this channel created at or after <paramref name="since"/> that count for the rate limit (not
    /// suppressed, rate limited or cancelled).
    /// </summary>
    Task<int> CountRecentAsync(string channel, string address, DateTimeOffset since, CancellationToken ct = default);

    Task<MessageRecord?> FindByProviderMessageIdAsync(string provider, string providerMessageId, CancellationToken ct = default);

    Task<MessageStats> StatsAsync(DateTimeOffset since, CancellationToken ct = default);

    /// <summary>Deletes the messages last changed before <paramref name="before"/> that are not queued or being sent; the count.</summary>
    Task<int> DeleteOlderThanAsync(DateTimeOffset before, CancellationToken ct = default);

    Task<TemplateRecord?> GetTemplateAsync(string key, string channel, string language, CancellationToken ct = default);

    Task<IReadOnlyList<TemplateRecord>> ListTemplatesAsync(CancellationToken ct = default);

    Task SaveTemplateAsync(TemplateRecord template, CancellationToken ct = default);

    Task<bool> DeleteTemplateAsync(string key, string channel, string language, CancellationToken ct = default);

    Task<SuppressionRecord?> GetSuppressionAsync(string channel, string address, CancellationToken ct = default);

    Task<(IReadOnlyList<SuppressionRecord> Items, int Total)> ListSuppressionsAsync(string? channel, string? q, int skip, int take, CancellationToken ct = default);

    /// <summary>Adds the suppression (a second one for the same address keeps the first); true when it was added.</summary>
    Task<bool> AddSuppressionAsync(SuppressionRecord record, CancellationToken ct = default);

    Task<bool> RemoveSuppressionAsync(string channel, string address, CancellationToken ct = default);

    Task<IReadOnlyList<ProviderRecord>> ListProvidersAsync(CancellationToken ct = default);

    Task SaveProviderAsync(ProviderRecord provider, CancellationToken ct = default);

    Task<bool> DeleteProviderAsync(string id, CancellationToken ct = default);

    /// <summary>Keeps a captured message with the content of its attachments (kept apart, deleted with the item).</summary>
    Task AddCaptureAsync(CaptureRecord record, IReadOnlyList<MessageAttachment>? attachments = null, CancellationToken ct = default);

    Task<CaptureRecord?> GetCaptureAsync(string id, CancellationToken ct = default);

    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<CaptureRecord>> ListCaptureAsync(int limit, CancellationToken ct = default);

    /// <summary>A page of the capture inbox, newest first, and how many there are.</summary>
    Task<(IReadOnlyList<CaptureRecord> Items, int Total)> ListCapturePageAsync(int skip, int take, CancellationToken ct = default);

    Task ClearCaptureAsync(CancellationToken ct = default);

    /// <summary>Deletes the captured messages older than <paramref name="before"/> (the cleanup job).</summary>
    Task DeleteCaptureOlderThanAsync(DateTimeOffset before, CancellationToken ct = default);
}

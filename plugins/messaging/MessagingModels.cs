using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Qodalis.Cli.Plugin.Messaging;

/// <summary>The permissions of the messaging plugin.</summary>
public static class MessagingPermissions
{
    public const string Send = "messaging:send";
    public const string Read = "messaging:read";
    public const string Manage = "messaging:manage";
    public const string Admin = "messaging:admin";
}

public static class MessageChannels
{
    public const string Email = "email", Sms = "sms", Push = "push", Chat = "chat";
    public static readonly string[] All = [Email, Sms, Push, Chat];
}

public static class MessageCategories
{
    public const string Transactional = "transactional", Marketing = "marketing";
    public static readonly string[] All = [Transactional, Marketing];
}

public static class MessagePriorities
{
    public const string Normal = "normal", High = "high";
    public static readonly string[] All = [Normal, High];
}

public static class MessageStatuses
{
    public const string Queued = "queued", Sending = "sending", Sent = "sent", Delivered = "delivered", Bounced = "bounced", Complained = "complained",
        Failed = "failed", Suppressed = "suppressed", RateLimited = "rate_limited", Cancelled = "cancelled";

    public static readonly string[] All = [Queued, Sending, Sent, Delivered, Bounced, Complained, Failed, Suppressed, RateLimited, Cancelled];

    /// <summary>Whether a message with this status counts for the per-recipient rate limit.</summary>
    public static bool CountsForRateLimit(string status) => status is not (Suppressed or RateLimited or Cancelled);
}

public static class SuppressionReasons
{
    public const string Bounce = "bounce", Complaint = "complaint", Invalid = "invalid", Manual = "manual", Unsubscribe = "unsubscribe";
    public static readonly string[] All = [Bounce, Complaint, Invalid, Manual, Unsubscribe];
}

/// <summary>An error the API answers with <see cref="Status"/> and <c>{ error, code?, field?, position?, line?, column? }</c>.</summary>
public sealed class MessagingException(string message, int status = 400, string? field = null, int? position = null, int? line = null, int? column = null, string? code = null) : Exception(message)
{
    /// <summary>A machine-readable code the API adds to its answer (<c>attachments_too_large</c>, <c>attachments_unsupported</c>, …).</summary>
    public string? Code { get; } = code;

    public int Status { get; } = status;
    public string? Field { get; } = field;
    public int? Position { get; } = position;
    public int? Line { get; } = line;
    public int? Column { get; } = column;

    public static MessagingException NotFound(string message) => new(message, 404);
    public static MessagingException Conflict(string message) => new(message, 409);
    public static MessagingException Forbidden(string message) => new(message, 403);
}

/// <summary>
/// Thrown by a provider: <see cref="Permanent"/> errors are not retried; <see cref="RetryAfterSeconds"/> replaces the backoff
/// (HTTP 429); <see cref="InvalidAddresses"/> are the addresses (device tokens, chat ids) the provider says are not valid.
/// </summary>
public sealed class ProviderException(string message, bool permanent, string? code = null, int? retryAfterSeconds = null, IReadOnlyList<string>? invalidAddresses = null) : Exception(message)
{
    public bool Permanent { get; } = permanent;
    public string Code { get; } = code ?? (permanent ? "permanent" : "temporary");
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
    public IReadOnlyList<string>? InvalidAddresses { get; } = invalidAddresses;
}

/// <summary>The most attachments one message takes.</summary>
public static class MessageAttachmentLimits
{
    /// <summary>The most attachments one message takes (10).</summary>
    public const int MaxAttachments = 10;

    /// <summary>The default of <see cref="MessagingOptions.MaxAttachmentBytes"/>: 10 MB of decoded content in all.</summary>
    public const int DefaultMaxAttachmentBytes = 10_485_760;
}

/// <summary>A file sent with a message: <see cref="Size"/> is the decoded byte count (computed by the service, never trusted from the caller).</summary>
public sealed record MessageAttachment(string Name, string ContentType, byte[] Content)
{
    /// <summary>The decoded byte count.</summary>
    public int Size => Content.Length;
}

/// <summary>What a caller passes in <see cref="SendInput.Attachments"/>: the content as base64 text (<see cref="ContentBase64"/>, what a JSON body carries) or bytes (<see cref="Content"/>).</summary>
public sealed class AttachmentInput
{
    /// <summary>The file name: 1 to 200 characters, no path separators or control characters.</summary>
    public string? Name { get; set; }

    /// <summary>A media type (<c>application/pdf</c>); default <c>application/octet-stream</c>.</summary>
    public string? ContentType { get; set; }

    /// <summary>The content as base64 text.</summary>
    public string? ContentBase64 { get; set; }

    /// <summary>The content as bytes (used when <see cref="ContentBase64"/> is not set).</summary>
    public byte[]? Content { get; set; }
}

/// <summary>What a message record keeps of an attachment (the content lives in the store's attachment content, not in the record).</summary>
public sealed record AttachmentInfo(string Name, string ContentType, int Size);

public sealed class MessageRecord
{
    public string Id { get; set; } = "";
    public string Channel { get; set; } = MessageChannels.Email;
    public List<string> To { get; set; } = [];
    public string? UserId { get; set; }

    /// <summary>The rendered content (the template's output when a template was used).</summary>
    public string? Subject { get; set; }
    public string? Text { get; set; }
    public string? Html { get; set; }
    public string? Template { get; set; }
    public JsonObject? Data { get; set; }
    public string? Language { get; set; }
    public string Category { get; set; } = MessageCategories.Transactional;
    public List<string> Tags { get; set; } = [];
    public string Priority { get; set; } = MessagePriorities.Normal;
    public DateTimeOffset? SendAt { get; set; }
    public string? IdempotencyKey { get; set; }

    /// <summary>The provider the sender forced.</summary>
    public string? ProviderForced { get; set; }

    /// <summary>The provider that took or last tried the message.</summary>
    public string? Provider { get; set; }
    public string? ProviderMessageId { get; set; }
    public string Status { get; set; } = MessageStatuses.Queued;

    /// <summary>Name, type and size of the attachments (their content is kept apart, for the retries).</summary>
    public List<AttachmentInfo> Attachments { get; set; } = [];
    public int Attempts { get; set; }

    /// <summary>Where in the failover chain the delivery is, and the attempts on that provider.</summary>
    public int ProviderAttempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? CreatedBy { get; set; }

    /// <summary>Who holds the message while it is <c>sending</c> (a ULID set by the claim) and until when: only the holder's writes count, an expired lease is requeued.</summary>
    public string? ClaimToken { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }

    public MessageRecord Clone() => new()
    {
        Id = Id, Channel = Channel, To = [.. To], UserId = UserId, Subject = Subject, Text = Text, Html = Html, Template = Template,
        Data = Data?.DeepClone() as JsonObject, Language = Language, Category = Category, Tags = [.. Tags], Priority = Priority, SendAt = SendAt,
        IdempotencyKey = IdempotencyKey, ProviderForced = ProviderForced, Provider = Provider, ProviderMessageId = ProviderMessageId, Status = Status,
        Attempts = Attempts, ProviderAttempts = ProviderAttempts, NextAttemptAt = NextAttemptAt, Error = Error, Attachments = [.. Attachments],
        CreatedAt = CreatedAt, UpdatedAt = UpdatedAt, CreatedBy = CreatedBy, ClaimToken = ClaimToken, LeaseUntil = LeaseUntil,
    };
}

/// <summary>A write that only applies while the row is still as expected: held by <see cref="ClaimToken"/> (status <c>sending</c>), or in one of <see cref="Statuses"/>.</summary>
public sealed record WriteGuard(string? ClaimToken = null, IReadOnlyList<string>? Statuses = null);

/// <summary>An insert hit the unique idempotency key: another request made the message first.</summary>
public sealed class DuplicateIdempotencyKeyException(string key) : Exception($"the idempotency key {key} is taken");

public sealed record MessageEventRecord(string MessageId, string Status, DateTimeOffset At, string? Detail);

public sealed class TemplateRecord
{
    public string Key { get; set; } = "";
    public string Language { get; set; } = "en";
    public string Channel { get; set; } = MessageChannels.Email;
    public string? Subject { get; set; }
    public string Text { get; set; } = "";
    public string? Html { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDefault { get; set; }
}

public sealed class SuppressionRecord
{
    public string Channel { get; set; } = MessageChannels.Email;
    public string Address { get; set; } = "";
    public string Reason { get; set; } = SuppressionReasons.Manual;
    public DateTimeOffset CreatedAt { get; set; }
    public string? Detail { get; set; }
}

public sealed class ProviderRecord
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public List<string> Channels { get; set; } = [];

    /// <summary>The settings as stored: secrets are encrypted when the server has a secret.</summary>
    public JsonObject Settings { get; set; } = [];
    public int Priority { get; set; } = 100;
    public bool Enabled { get; set; } = true;
}

public sealed class CaptureRecord
{
    public string Id { get; set; } = "";
    public string MessageId { get; set; } = "";
    public string Channel { get; set; } = "";
    public List<string> To { get; set; } = [];
    public string? Subject { get; set; }
    public string? Text { get; set; }
    public string? Html { get; set; }
    public JsonObject? Data { get; set; }

    /// <summary>Name, type and size of the attachments; the content is fetched with <see cref="IMessagingStore.GetAttachmentsAsync"/> (by this record's id).</summary>
    public List<AttachmentInfo> Attachments { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class MessageQuery
{
    public string? Status { get; set; }
    public string? Channel { get; set; }
    public string? To { get; set; }
    public string? Template { get; set; }
    public string? Tag { get; set; }
    public DateTimeOffset? Since { get; set; }
    public DateTimeOffset? Until { get; set; }
    public int Skip { get; set; }
    public int Take { get; set; } = 20;
}

public sealed record ProviderStats(string Provider, int Sent, int Delivered, int Failed, int Bounced);

public sealed record MessageStats(IReadOnlyDictionary<string, int> ByStatus, IReadOnlyList<ProviderStats> ByProvider);

/// <summary>What a provider gets to send.</summary>
public sealed class OutboundMessage
{
    public string Id { get; set; } = "";
    public string Channel { get; set; } = "";
    public List<string> To { get; set; } = [];
    public string? Subject { get; set; }
    public string? Text { get; set; }
    public string? Html { get; set; }
    public JsonObject? Data { get; set; }
    public string Category { get; set; } = MessageCategories.Transactional;
    public List<string> Tags { get; set; } = [];
    public string Priority { get; set; } = MessagePriorities.Normal;

    /// <summary>Headers a provider that sends mail should add (<c>List-Unsubscribe</c>, …).</summary>
    public Dictionary<string, string>? Headers { get; set; }

    /// <summary>Files to send along: only given to a provider with <see cref="ICliMessageProvider.SupportsAttachments"/>.</summary>
    public IReadOnlyList<MessageAttachment>? Attachments { get; set; }
}

public sealed record ProviderSendResult(string ProviderMessageId, string Status = "sent", IReadOnlyList<string>? InvalidAddresses = null, IReadOnlyList<string>? Unaccepted = null);

/// <summary>An event a provider's webhook reports (<see cref="Status"/>: delivered, bounced, complained, failed or event).</summary>
public sealed record ProviderWebhookEvent(string ProviderMessageId, string Status, string? Detail = null, string? Address = null, bool Hard = false);

/// <summary>A webhook request as the plugin hands it to a provider: lowercase header names, the raw body text (for the signature).</summary>
public sealed record ProviderWebhookRequest(IReadOnlyDictionary<string, string> Headers, string Body);

public interface ICliMessageProvider
{
    /// <summary>The instance name (<c>resend</c>, <c>resend-eu</c>).</summary>
    string Id { get; }

    /// <summary>The kind (<c>resend</c>, <c>smtp</c>, <c>console</c>).</summary>
    string Type { get; }

    IReadOnlyList<string> Channels { get; }

    /// <summary>True when the provider sends <see cref="OutboundMessage.Attachments"/>; a message with attachments only goes to such providers.</summary>
    bool SupportsAttachments => false;

    Task<ProviderSendResult> SendAsync(OutboundMessage message, CancellationToken ct = default);

    /// <summary>Whether <see cref="ParseWebhook"/> is supported.</summary>
    bool HasWebhook => false;

    /// <summary>Verifies the signature and returns the events; throws a 401 <see cref="MessagingException"/> for a bad signature.</summary>
    IReadOnlyList<ProviderWebhookEvent> ParseWebhook(ProviderWebhookRequest request) => throw new NotSupportedException();

    /// <summary>Whether <see cref="TestAsync"/> is supported.</summary>
    bool HasTest => false;

    /// <summary>Checks the credentials; throws with the reason.</summary>
    Task TestAsync(CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>A setting of a provider type (the Console renders the form from these).</summary>
public sealed class ProviderSettingDefinition
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";

    /// <summary><c>string</c>, <c>number</c>, <c>boolean</c> or <c>text</c>.</summary>
    public string Type { get; set; } = "string";
    public bool Required { get; set; }
    public bool Secret { get; set; }

    /// <summary>Where the provider connects (host, port, url): changing it needs the secrets sent again, so a stored secret is never sent to a new address.</summary>
    public bool Endpoint { get; set; }
    public object? Default { get; set; }
    public string? Description { get; set; }
}

/// <summary>What a provider is given to talk to its service and the plugin.</summary>
public sealed class ProviderDeps
{
    /// <summary>The provider timeout (<see cref="MessagingOptions.ProviderTimeoutSeconds"/>): an HTTP call or a whole SMTP send may take this long.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);


    /// <summary>The HTTP client of providers (tests replace its handler with recorded responses).</summary>
    public required HttpClient Http { get; init; }
    public required TimeProvider Time { get; init; }
    public Microsoft.Extensions.Logging.ILogger? Logger { get; init; }

    /// <summary>Keeps a message in the capture inbox.</summary>
    public required Func<OutboundMessage, Task> Capture { get; init; }
}

/// <summary>A kind of provider the server can create from stored settings (<c>smtp</c>, <c>resend</c>, …); provider packages register theirs.</summary>
public abstract class MessageProviderType
{
    public abstract string Type { get; }
    public abstract string Title { get; }
    public abstract IReadOnlyList<string> Channels { get; }
    public abstract IReadOnlyList<ProviderSettingDefinition> Settings { get; }

    /// <summary>Builds the provider; throws <see cref="ArgumentException"/> naming the missing or bad setting.</summary>
    public abstract ICliMessageProvider Create(string id, JsonObject settings, ProviderDeps deps);
}

internal static class MessagingIds
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private static readonly object Gate = new();
    private static long _lastTime;
    private static readonly byte[] LastRandom = new byte[10];

    /// <summary>An uppercase ULID, monotonic within a millisecond.</summary>
    public static string NewUlid(DateTimeOffset now)
    {
        Span<byte> bytes = stackalloc byte[16];
        lock (Gate)
        {
            var time = now.ToUnixTimeMilliseconds();
            if (time <= _lastTime)
            {
                time = _lastTime;
                for (var i = LastRandom.Length - 1; i >= 0; i--)
                    if (++LastRandom[i] != 0) break;
            }
            else
            {
                RandomNumberGenerator.Fill(LastRandom);
                LastRandom[0] &= 0x7F;
            }
            _lastTime = time;
            for (var i = 0; i < 6; i++) bytes[i] = (byte)(time >> (8 * (5 - i)));
            LastRandom.CopyTo(bytes[6..]);
        }
        var chars = new char[26];
        var value = new System.Numerics.BigInteger(bytes, isUnsigned: true, isBigEndian: true);
        for (var i = 25; i >= 0; i--)
        {
            chars[i] = Alphabet[(int)(value & 31)];
            value >>= 5;
        }
        return new string(chars);
    }

    /// <summary>Masks an address for callers without <c>messaging:manage</c>: <c>j***@example.com</c>, <c>+4***89</c>.</summary>
    public static string MaskAddress(string address)
    {
        var at = address.IndexOf('@');
        if (at > 0) return $"{address[0]}***{address[at..]}";
        return address.Length <= 4 ? "***" : $"{address[..2]}***{address[^2..]}";
    }

    public const string SecretMask = "••••";

    /// <summary><c>••••</c> + the last 4 characters of a secret of 12 or more characters; shorter ones show only <c>••••</c>.</summary>
    public static string MaskSecret(string? value) => string.IsNullOrEmpty(value) ? "" : value.Length >= 12 ? SecretMask + value[^4..] : SecretMask;
}

using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Messaging;

public class MessageDto
{
    public string Id { get; set; } = "";
    public string Channel { get; set; } = "";
    public List<string> To { get; set; } = [];
    public string? UserId { get; set; }
    public string? Subject { get; set; }
    public string? Text { get; set; }
    public string? Html { get; set; }
    public string? Template { get; set; }
    public JsonObject? Data { get; set; }
    public string? Language { get; set; }
    public string Category { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public string Priority { get; set; } = "";
    public DateTimeOffset? SendAt { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Provider { get; set; }
    public string? ProviderMessageId { get; set; }
    public string Status { get; set; } = "";
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? CreatedBy { get; set; }

    /// <summary>Name, type and size of the attachments (never the content).</summary>
    public List<AttachmentInfo> Attachments { get; set; } = [];
}

public sealed record MessageEventDto(string Status, DateTimeOffset At, string? Detail);

public sealed record RenderedDto(string? Subject, string? Text, string? Html);

public sealed class MessageDetailDto : MessageDto
{
    public List<MessageEventDto> Events { get; set; } = [];
    public RenderedDto? Rendered { get; set; }
}

public sealed record MessagePage(IReadOnlyList<MessageDto> Items, int Total);

public class TemplateDto
{
    public string Key { get; set; } = "";
    public string Language { get; set; } = "";
    public string Channel { get; set; } = "";
    public string? Subject { get; set; }
    public string Text { get; set; } = "";
    public string? Html { get; set; }
    public int Version { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDefault { get; set; }
}

public sealed class ProviderDto
{
    public string Id { get; set; } = "";
    public string? Type { get; set; }
    public IReadOnlyList<string>? Channels { get; set; }
    public JsonObject Settings { get; set; } = [];
    public int Priority { get; set; }
    public bool Enabled { get; set; }
    public bool ReadOnly { get; set; }

    /// <summary>Whether the provider sends attachments.</summary>
    public bool Attachments { get; set; }

    /// <summary>Only present when a stored secret cannot be decrypted (the provider is not used until it is entered again).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }

    /// <summary>Only present, as <c>false</c>, for a provider that does not verify the server certificate.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? CertificateVerified { get; set; }
}

public sealed record ProviderTypeDto(string Type, string Title, IReadOnlyList<string> Channels, IReadOnlyList<ProviderSettingDefinition> Settings);

public sealed record ProviderList(IReadOnlyList<ProviderDto> Items, int Total);

public sealed record TemplatePage(IReadOnlyList<TemplateDto> Items, int Total);

public sealed record CapturePage(IReadOnlyList<CaptureDto> Items, int Total);

public sealed record SuppressionPage(IReadOnlyList<SuppressionRecord> Items, int Total);

public sealed record CaptureDto(string Id, string Channel, IReadOnlyList<string> To, string? Subject, string? Text, string? Html, JsonObject? Data, IReadOnlyList<AttachmentInfo> Attachments, DateTimeOffset CreatedAt);

public sealed record StatsDto(DateTimeOffset Since, IReadOnlyDictionary<string, int> ByStatus, IReadOnlyList<ProviderStats> ByProvider);

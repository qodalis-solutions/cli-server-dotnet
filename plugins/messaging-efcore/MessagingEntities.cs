namespace Qodalis.Cli.Plugin.Messaging.EfCore;

/// <summary>A row of <c>QcliMessages</c>.</summary>
public class MessageEntity
{
    public string Id { get; set; } = "";
    public string Channel { get; set; } = "";
    public string To { get; set; } = "[]";
    public string? UserId { get; set; }
    public string? Subject { get; set; }
    public string? Text { get; set; }
    public string? Html { get; set; }
    public string? Template { get; set; }
    public string? Data { get; set; }
    public string? Language { get; set; }
    public string Category { get; set; } = "";
    public string Tags { get; set; } = "[]";
    public string Priority { get; set; } = "";
    public DateTime? SendAt { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? ProviderForced { get; set; }
    public string? Provider { get; set; }
    public string? ProviderMessageId { get; set; }
    public string Status { get; set; } = "";
    public int Attempts { get; set; }
    public int ProviderAttempts { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public string? Error { get; set; }

    /// <summary>JSON: name, type and size of the attachments (the content is in <c>QcliMessageAttachments</c>).</summary>
    public string? Attachments { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? ClaimToken { get; set; }
    public DateTime? LeaseUntil { get; set; }
}

/// <summary>A row of <c>QcliMessageEvents</c>: one status change of a message.</summary>
public class MessageEventEntity
{
    public long Id { get; set; }
    public string MessageId { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime At { get; set; }
    public string? Detail { get; set; }
}

/// <summary>A row of <c>QcliMessageRecipients</c>: one address of a message (the <c>to</c> filter and the rate limit).</summary>
public class MessageRecipientEntity
{
    public string MessageId { get; set; } = "";
    public string Address { get; set; } = "";
    public string Channel { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>A row of <c>QcliMessageTemplates</c>: an admin override.</summary>
public class MessageTemplateEntity
{
    public string Key { get; set; } = "";
    public string Channel { get; set; } = "";
    public string Language { get; set; } = "";
    public string? Subject { get; set; }
    public string Text { get; set; } = "";
    public string? Html { get; set; }
    public int Version { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>A row of <c>QcliMessageSuppressions</c>.</summary>
public class MessageSuppressionEntity
{
    public string Channel { get; set; } = "";
    public string Address { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string? Detail { get; set; }
}

/// <summary>A row of <c>QcliMessageProviders</c>: a provider made in the Console (secrets encrypted when the server has a secret).</summary>
public class MessageProviderEntity
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string Channels { get; set; } = "[]";
    public string Settings { get; set; } = "{}";
    public int Priority { get; set; }
    public bool Enabled { get; set; }
}

/// <summary>A row of <c>QcliMessageCapture</c>: a message the <c>capture</c> provider kept.</summary>
public class MessageCaptureEntity
{
    public string Id { get; set; } = "";
    public string MessageId { get; set; } = "";
    public string Channel { get; set; } = "";
    public string To { get; set; } = "[]";
    public string? Subject { get; set; }
    public string? Text { get; set; }
    public string? Html { get; set; }
    public string? Data { get; set; }

    /// <summary>JSON: name, type and size of the attachments (the content is in <c>QcliMessageAttachments</c>).</summary>
    public string? Attachments { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>A row of <c>QcliMessageAttachments</c>: the content of one attachment of a message or a capture item, deleted with its owner.</summary>
public class MessageAttachmentEntity
{
    /// <summary>The id of the message or the capture item.</summary>
    public string OwnerId { get; set; } = "";
    public int Position { get; set; }
    public string Name { get; set; } = "";
    public string ContentType { get; set; } = "";
    public int Size { get; set; }
    public byte[] Content { get; set; } = [];
}

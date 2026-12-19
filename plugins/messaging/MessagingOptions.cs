using System.Text.Json.Nodes;

namespace Qodalis.Cli.Plugin.Messaging;

/// <summary>Who is calling: the signed-in user with their permissions, or (code, jobs, a server without sign-in) the system, which may do everything.</summary>
public sealed record MessagingCaller(string? UserId, string? Name, bool SignedIn, Func<string, bool> Can)
{
    public static MessagingCaller System { get; } = new(null, null, false, _ => true);

    public static MessagingCaller Of(Qodalis.Cli.Security.CliPrincipal? principal) =>
        principal == null ? System : new MessagingCaller(principal.UserId, principal.UserName, true, principal.Can);
}

/// <summary>A default template a plugin registers in code (an admin override wins).</summary>
public sealed record TemplateDefault(string Key, string Channel, string Text, string Language = "en", string? Subject = null, string? Html = null);

/// <summary>What <see cref="ICliMessaging.SendAsync"/> takes (the <c>Message</c> of the spec).</summary>
public sealed class SendInput
{
    public string? Channel { get; set; }
    public List<string>? To { get; set; }
    public string? UserId { get; set; }
    public string? Subject { get; set; }
    public string? Text { get; set; }
    public string? Html { get; set; }
    public string? Template { get; set; }
    public JsonObject? Data { get; set; }
    public string? Language { get; set; }

    /// <summary>IANA zone the templates' <c>date</c> filter shows (default UTC).</summary>
    public string? TimeZone { get; set; }
    public string? Category { get; set; }
    public List<string>? Tags { get; set; }
    public string? Priority { get; set; }
    public DateTimeOffset? SendAt { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Provider { get; set; }

    /// <summary>Files to send along: up to 10, together up to <see cref="MessagingOptions.MaxAttachmentBytes"/>; the channel's provider must support them (<see cref="ICliMessaging.SupportsAttachments"/>).</summary>
    public List<AttachmentInput>? Attachments { get; set; }
}

public sealed record SendResult(string Id, string Status, IReadOnlyList<string>? Ids = null)
{
    /// <summary>Every message made: push and chat messages with several recipients are one per recipient.</summary>
    public IReadOnlyList<string> Ids { get; init; } = Ids ?? [Id];
}

/// <summary>The public face of the plugin for other plugins and the host (<c>services.GetRequiredService&lt;ICliMessaging&gt;()</c>).</summary>
public interface ICliMessaging
{
    Task<SendResult> SendAsync(SendInput message, MessagingCaller? caller = null, CancellationToken ct = default);

    /// <summary>True when a provider that would send on this channel (the named one, when given) supports attachments.</summary>
    bool SupportsAttachments(string channel, string? provider = null);

    /// <summary>Adds a default template (an admin override wins).</summary>
    void RegisterTemplate(TemplateDefault template);
}

/// <summary>The options of the messaging plugin (<c>cli.AddMessaging(m =&gt; m.PerRecipientPerHour = 50)</c>).</summary>
public sealed class MessagingOptions
{
    /// <summary>Messages per channel and address per hour (default 20; transactional <c>high</c> priority is exempt; 0 turns it off).</summary>
    public int PerRecipientPerHour { get; set; } = 20;

    /// <summary>Days to keep delivered, sent and failed messages (default 90).</summary>
    public int RetentionDays { get; set; } = 90;

    /// <summary>Seconds a provider's HTTP call may take before it counts as a temporary failure.</summary>
    public int ProviderTimeoutSeconds { get; set; } = 30;

    /// <summary>The overall time of one send, every protocol step included (a temporary error past it); kept below the lease.</summary>
    public int SendDeadlineSeconds { get; set; } = 120;

    /// <summary>How long a claim holds a message while it is sent; an expired lease is requeued.</summary>
    public int LeaseSeconds { get; set; } = 300;

    /// <summary>Sends run in parallel per process.</summary>
    public int Concurrency { get; set; } = 4;

    /// <summary>Lets the webhook provider call private, loopback and link-local addresses (off: such targets are refused).</summary>
    public bool AllowPrivateWebhookHosts { get; set; }

    /// <summary>Resolves a host name for the webhook guard (tests replace it; default: DNS).</summary>
    public Func<string, CancellationToken, Task<System.Net.IPAddress[]>>? HostResolver { get; set; }

    /// <summary>Encrypts the secrets of stored providers and signs the unsubscribe links (a random one per process when empty).</summary>
    public string? Secret { get; set; }

    /// <summary>The server's public base URL (<c>https://api.example.com</c>): the unsubscribe links of marketing email start with it.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>The most decoded bytes of attachments one message takes (default 10485760, 10 MB); a send over it is refused with <c>attachments_too_large</c>.</summary>
    public int MaxAttachmentBytes { get; set; } = MessageAttachmentLimits.DefaultMaxAttachmentBytes;

    /// <summary>Pause between ticks of the delivery worker (default 2 s; zero or less disables the timer: tests call <c>TickAsync</c>).</summary>
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary><c>console</c> or <c>capture</c>: a built-in development provider for every channel (lowest priority); empty: none.</summary>
    public string? DevProvider { get; set; }

    /// <summary>The handler of the providers' HTTP client (default: a plain one; tests answer with recorded responses).</summary>
    public Func<HttpMessageHandler>? HttpHandler { get; set; }

    /// <summary>Maps a user id to addresses when a message has no <c>to</c> (the host's contact data).</summary>
    public Func<string, string, CancellationToken, Task<IReadOnlyList<string>>>? RecipientResolver { get; set; }

    internal List<(ICliMessageProvider Provider, int Priority)> CodeProviders { get; } = [];
    internal List<TemplateDefault> Templates { get; } = [];

    /// <summary>Adds a provider made in code (read-only in the Console); <paramref name="priority"/> orders the failover (lower first).</summary>
    public MessagingOptions AddProvider(ICliMessageProvider provider, int priority = 100)
    {
        CodeProviders.Add((provider, priority));
        return this;
    }

    /// <summary>Adds a default template.</summary>
    public MessagingOptions AddTemplate(TemplateDefault template)
    {
        Templates.Add(template);
        return this;
    }

    /// <summary>Sets <see cref="RecipientResolver"/> from a function returning the addresses of a user for a channel.</summary>
    public MessagingOptions ResolveRecipients(Func<string, string, Task<IReadOnlyList<string>>> resolver)
    {
        RecipientResolver = (user, channel, _) => resolver(user, channel);
        return this;
    }
}

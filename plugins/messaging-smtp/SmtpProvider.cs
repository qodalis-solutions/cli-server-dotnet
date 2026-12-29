using System.Text.Json.Nodes;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Messaging.Smtp.SmtpPluginEntry), Id = "messaging-smtp", Order = 56)]

namespace Qodalis.Server.Plugin.Messaging.Smtp;

/// <summary>Registers the <c>smtp</c> provider type on the messaging plugin.</summary>
public sealed class SmtpPluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context) => context.Builder.AddMessagingSmtp();
}

public static class QdBuilderSmtpExtensions
{
    /// <summary>Adds the <c>smtp</c> provider type (email) to the messaging plugin.</summary>
    public static QdBuilder AddMessagingSmtp(this QdBuilder builder)
    {
        builder.AddInstalledPlugin(typeof(SmtpProvider).Assembly);
        return builder.AddMessagingProviderType<SmtpProviderType>();
    }
}

/// <summary>Settings of the SMTP provider; <see cref="Security"/> is <c>none</c>, <c>starttls</c> or <c>tls</c> (implicit TLS, port 465).</summary>
public sealed record SmtpSettings(string Host, int Port, string Security, string? User, string? Password, string From)
{
    /// <summary>The whole send (connect, login, every command, the data) may take this long.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Accept any server certificate (for a test server); not a setting of the Console.</summary>
    public bool AcceptAnyCertificate { get; init; }
}

/// <summary>MailKit's client that keeps the recipients the server refused, by kind, instead of failing on the first one.</summary>
internal sealed class RecordingSmtpClient : SmtpClient
{
    /// <summary>550, 551 and 553 at RCPT: the address is not valid, it is suppressed.</summary>
    public List<string> Rejected { get; } = [];

    /// <summary>4xx at RCPT (mailbox busy, greylisting): temporary for that address.</summary>
    public List<string> TemporaryRejected { get; } = [];

    /// <summary>Any other 5xx at RCPT (policy, relay denied): permanent, but it does not say the address is invalid.</summary>
    public List<string> OtherRejected { get; } = [];

    /// <summary>How many recipients the server accepted (none accepted means the refusal was of every recipient, not of the message).</summary>
    public int Accepted { get; private set; }

    protected override void OnRecipientAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response) => Accepted++;

    protected override void OnRecipientNotAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response)
    {
        var code = (int)response.StatusCode;
        if (code is 550 or 551 or 553) Rejected.Add(mailbox.Address);
        else if (code < 500) TemporaryRejected.Add(mailbox.Address);
        else OtherRejected.Add(mailbox.Address);
    }
}

/// <summary>Sends email through an SMTP server with MailKit.</summary>
public sealed class SmtpProvider(string id, SmtpSettings settings) : IQdMessageProvider
{
    public string Id => id;
    public string Type => "smtp";
    public IReadOnlyList<string> Channels { get; } = [MessageChannels.Email];
    public bool SupportsAttachments => true;
    public bool HasTest => true;

    private async Task<RecordingSmtpClient> ConnectAsync(CancellationToken ct)
    {
        var client = new RecordingSmtpClient { Timeout = 30_000 };
        if (settings.AcceptAnyCertificate) client.ServerCertificateValidationCallback = (_, _, _, _) => true;
        var options = settings.Security switch
        {
            "tls" => SecureSocketOptions.SslOnConnect,
            "starttls" => SecureSocketOptions.StartTls,
            _ => SecureSocketOptions.None,
        };
        await client.ConnectAsync(settings.Host, settings.Port, options, ct);
        if (!string.IsNullOrEmpty(settings.User))
        {
            // the server's SASL mechanisms over a connection without TLS are allowed here: the host chose "none"
            client.AuthenticationMechanisms.Remove("XOAUTH2");
            await client.AuthenticateAsync(settings.User, settings.Password ?? "", ct);
        }
        return client;
    }

    public async Task<ProviderSendResult> SendAsync(OutboundMessage m, CancellationToken ct = default)
    {
        var mime = new MimeMessage();
        mime.From.Add(MailboxAddress.Parse(settings.From));
        foreach (var to in m.To) mime.To.Add(MailboxAddress.Parse(to));
        mime.Subject = m.Subject ?? "";
        // the Message-Id carries the sender's domain, not the machine's name
        mime.MessageId = $"{Guid.NewGuid():N}@{(mime.From.Mailboxes.First().Domain is { Length: > 0 } domain ? domain : "localhost")}";
        if (m.Headers != null) foreach (var (name, value) in m.Headers) mime.Headers.Add(name, value);
        var body = new BodyBuilder { TextBody = m.Text, HtmlBody = m.Html };
        foreach (var a in m.Attachments ?? [])
            body.Attachments.Add(a.Name, a.Content, ContentType.Parse(a.ContentType));
        mime.Body = body.ToMessageBody();
        RecordingSmtpClient? opened = null;
        // the provider timeout bounds the whole send, not each command
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overall.CancelAfter(settings.Timeout);
        try
        {
            using var client = opened = await ConnectAsync(overall.Token);
            await client.SendAsync(mime, overall.Token);
            await client.DisconnectAsync(true, overall.Token);
            // some recipients accepted: the 4xx and other refusals are not retried; only 550/551/553 mark an address invalid
            var unaccepted = client.TemporaryRejected.Concat(client.OtherRejected).ToList();
            return new ProviderSendResult(mime.MessageId, MessageStatuses.Sent, client.Rejected.Count > 0 ? client.Rejected : null, unaccepted.Count > 0 ? unaccepted : null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && overall.IsCancellationRequested)
        {
            throw new ProviderException("the SMTP send timed out", false, "timeout");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Map(ex, opened);
        }
    }

    /// <summary>
    /// The refusals by stage: a refused sender (MAIL FROM) is a configuration error, temporary and never a suppression; at RCPT only 550/551/553
    /// name an invalid address, and refusing every recipient with a 4xx anywhere is temporary; a refusal of the message itself (DATA) fails it
    /// without suppressing anyone.
    /// </summary>
    private static ProviderException Map(Exception ex, RecordingSmtpClient? opened)
    {
        if (ex is SmtpCommandException command)
        {
            var code = (int)command.StatusCode;
            if (command.ErrorCode == SmtpErrorCode.SenderNotAccepted)
                return new ProviderException($"the server refused the sender (check the from setting): {command.Message}", false, "smtp_sender");
            // every recipient was refused ("No recipients were accepted"): any 4xx makes it temporary, otherwise it is permanent and only 550/551/553 addresses are invalid
            if (opened is { Accepted: 0 } o && (o.Rejected.Count > 0 || o.TemporaryRejected.Count > 0 || o.OtherRejected.Count > 0))
            {
                if (o.TemporaryRejected.Count > 0) return new ProviderException(command.Message, false, "smtp_4xx");
                return new ProviderException(command.Message, true, $"smtp_{code}", null, o.Rejected.Count > 0 ? [.. o.Rejected] : null);
            }
            if (command.ErrorCode == SmtpErrorCode.MessageNotAccepted) return new ProviderException(command.Message, code >= 500, $"smtp_{code}");
            return new ProviderException(command.Message, code is >= 500 and < 600, $"smtp_{code}");
        }
        if (ex is ProviderException pe) return pe;
        // the server does not offer STARTTLS: a configuration problem on its side (or a downgrade attack), temporary, never a plain-text send
        if (ex is NotSupportedException) return new ProviderException($"the SMTP server does not offer STARTTLS: {ex.Message}", false, "smtp_starttls");
        if (ex is AuthenticationException) return new ProviderException($"the SMTP login was refused: {ex.Message}", false, "smtp_auth");
        if (ex is FormatException or ParseException) return new ProviderException(ex.Message, true, "invalid_message");
        return new ProviderException(ex.Message, false, "network");
    }

    public async Task TestAsync(CancellationToken ct = default)
    {
        using var client = await ConnectAsync(ct);
        await client.DisconnectAsync(true, ct);
    }
}

public sealed class SmtpProviderType : MessageProviderType
{
    public override string Type => "smtp";
    public override string Title => "SMTP (email)";
    public override IReadOnlyList<string> Channels { get; } = [MessageChannels.Email];

    public override IReadOnlyList<ProviderSettingDefinition> Settings { get; } =
    [
        new() { Key = "host", Label = "Host", Required = true, Endpoint = true },
        new() { Key = "port", Label = "Port", Type = "number", Default = 587, Endpoint = true },
        new() { Key = "security", Label = "Security", Default = "starttls", Description = "none, starttls or tls (implicit TLS, port 465)", Endpoint = true },
        new() { Key = "user", Label = "User" },
        new() { Key = "password", Label = "Password", Secret = true },
        new() { Key = "from", Label = "From", Required = true, Description = "Ana <ana@example.com>" },
        new() { Key = "rejectUnauthorized", Label = "Verify the server certificate", Type = "boolean", Default = true, Description = "Turn off only for a server with a self-signed certificate", Endpoint = true },
    ];

    public override IQdMessageProvider Create(string id, JsonObject settings, ProviderDeps deps)
    {
        string Get(string key) => settings[key] is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToString()).Trim() : "";
        if (Get("host").Length == 0) throw new ArgumentException("host is required", "host");
        if (Get("from").Length == 0) throw new ArgumentException("from is required", "from");
        if (!int.TryParse(Get("port").Length == 0 ? "587" : Get("port"), out var port) || port is < 1 or > 65535) throw new ArgumentException("port must be 1-65535", "port");
        var security = Get("security").Length == 0 ? "starttls" : Get("security").ToLowerInvariant();
        if (security is not ("none" or "starttls" or "tls")) throw new ArgumentException("security must be none, starttls or tls", "security");
        try
        {
            MailboxAddress.Parse(Get("from"));
        }
        catch (ParseException)
        {
            throw new ArgumentException("from is not a valid address", "from");
        }
        return new SmtpProvider(id, new SmtpSettings(Get("host"), port, security, Get("user").Length > 0 ? Get("user") : null, Get("password").Length > 0 ? Get("password") : null, Get("from")) { Timeout = deps.Timeout, AcceptAnyCertificate = settings["rejectUnauthorized"] is JsonValue ru && ((ru.TryGetValue<bool>(out var b) && !b) || (ru.TryGetValue<string>(out var rs) && rs == "false")) });
    }
}

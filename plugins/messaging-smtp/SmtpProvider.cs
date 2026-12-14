using System.Text.Json.Nodes;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.Messaging.Smtp.SmtpPluginEntry), Id = "messaging-smtp", Order = 56)]

namespace Qodalis.Cli.Plugin.Messaging.Smtp;

/// <summary>Registers the <c>smtp</c> provider type on the messaging plugin.</summary>
public sealed class SmtpPluginEntry : ICliPluginEntry
{
    public void Register(CliPluginContext context) => context.Builder.AddMessagingSmtp();
}

public static class CliBuilderSmtpExtensions
{
    /// <summary>Adds the <c>smtp</c> provider type (email) to the messaging plugin.</summary>
    public static CliBuilder AddMessagingSmtp(this CliBuilder builder)
    {
        builder.AddInstalledPlugin(typeof(SmtpProvider).Assembly);
        return builder.AddMessagingProviderType<SmtpProviderType>();
    }
}

/// <summary>Settings of the SMTP provider; <see cref="Security"/> is <c>none</c>, <c>starttls</c> or <c>tls</c> (implicit TLS, port 465).</summary>
public sealed record SmtpSettings(string Host, int Port, string Security, string? User, string? Password, string From)
{
    /// <summary>Accept any server certificate (for a test server); not a setting of the Console.</summary>
    public bool AcceptAnyCertificate { get; init; }
}

/// <summary>MailKit's client that keeps the recipients the server refused instead of failing on the first one.</summary>
internal sealed class RecordingSmtpClient : SmtpClient
{
    public List<string> Rejected { get; } = [];

    /// <summary>The 5xx refusals (the address does not exist): suppressed. A 4xx one (mailbox busy, greylisting) is temporary for that address and not recorded as invalid.</summary>
    public List<string> TemporaryRejected { get; } = [];

    protected override void OnRecipientNotAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response)
    {
        if ((int)response.StatusCode is 550 or 551 or 553) Rejected.Add(mailbox.Address);
        else if ((int)response.StatusCode < 500) TemporaryRejected.Add(mailbox.Address); // any other 5xx is permanent and names no address
    }
}

/// <summary>Sends email through an SMTP server with MailKit.</summary>
public sealed class SmtpProvider(string id, SmtpSettings settings) : ICliMessageProvider
{
    public string Id => id;
    public string Type => "smtp";
    public IReadOnlyList<string> Channels { get; } = [MessageChannels.Email];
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
        if (m.Headers != null) foreach (var (name, value) in m.Headers) mime.Headers.Add(name, value);
        mime.Body = new BodyBuilder { TextBody = m.Text, HtmlBody = m.Html }.ToMessageBody();
        RecordingSmtpClient? opened = null;
        try
        {
            using var client = opened = await ConnectAsync(ct);
            await client.SendAsync(mime, ct);
            var rejected = client.Rejected;
            await client.DisconnectAsync(true, ct);
            return new ProviderSendResult(mime.MessageId is { Length: > 0 } mid ? mid : $"smtp-{m.Id}", MessageStatuses.Sent, rejected.Count > 0 ? rejected : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // every recipient refused with a 4xx: nothing is invalid, the message is retried
            if (ex is SmtpCommandException && opened?.TemporaryRejected is { Count: > 0 } && (opened.Rejected.Count == 0))
                throw new ProviderException(ex.Message, false, "smtp_4xx");
            var error = ToProviderError(ex, m.To);
            // every recipient refused: the addresses the server named are the invalid ones
            if (error.Permanent && error.InvalidAddresses == null && opened?.Rejected is { Count: > 0 } named && ex is SmtpCommandException)
                throw new ProviderException(error.Message, true, error.Code, null, [.. named]);
            throw error;
        }
    }

    public async Task TestAsync(CancellationToken ct = default)
    {
        using var client = await ConnectAsync(ct);
        await client.DisconnectAsync(true, ct);
    }

    /// <summary>5xx replies are permanent (invalid recipients are suppressed), 4xx and network errors temporary.</summary>
    public static ProviderException ToProviderError(Exception error, IReadOnlyList<string> to)
    {
        if (error is ProviderException pe) return pe;
        if (error is SmtpCommandException command)
        {
            var code = (int)command.StatusCode;
            if (code is >= 500 and < 600)
            {
                // a message too big or refused for policy reasons does not name an address
                IReadOnlyList<string>? invalid = code is 550 or 551 or 553 ? (command.Mailbox != null ? [command.Mailbox.Address] : to.Count == 1 ? to : null) : null;
                return new ProviderException(command.Message, true, $"smtp_{code}", null, invalid);
            }
            return new ProviderException(command.Message, false, $"smtp_{code}");
        }
        if (error is AuthenticationException) return new ProviderException($"the SMTP login was refused: {error.Message}", false, "smtp_auth");
        if (error is FormatException or ParseException) return new ProviderException(error.Message, true, "invalid_message");
        return new ProviderException(error.Message, false, "network");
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
        new() { Key = "rejectUnauthorized", Label = "Verify the server certificate", Type = "boolean", Default = true, Description = "Turn off only for a server with a self-signed certificate" },
    ];

    public override ICliMessageProvider Create(string id, JsonObject settings, ProviderDeps deps)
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
        return new SmtpProvider(id, new SmtpSettings(Get("host"), port, security, Get("user").Length > 0 ? Get("user") : null, Get("password").Length > 0 ? Get("password") : null, Get("from")) { AcceptAnyCertificate = settings["rejectUnauthorized"] is JsonValue ru && ((ru.TryGetValue<bool>(out var b) && !b) || (ru.TryGetValue<string>(out var rs) && rs == "false")) });
    }
}

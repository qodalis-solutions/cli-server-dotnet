using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Qodalis.Cli.Plugin.Messaging;

/// <summary>Logs the message and counts it delivered (development).</summary>
internal sealed class ConsoleProvider(string id, ProviderDeps deps) : ICliMessageProvider
{
    public string Id => id;
    public string Type => "console";
    public IReadOnlyList<string> Channels => MessageChannels.All;
    public bool SupportsAttachments => true;

    public Task<ProviderSendResult> SendAsync(OutboundMessage m, CancellationToken ct = default)
    {
        var text = m.Text ?? "";
        var files = m.Attachments is { Count: > 0 } ? $" [attachments: {string.Join(", ", m.Attachments.Select(a => $"{a.Name} ({a.Size} bytes)"))}]" : "";
        deps.Logger?.LogInformation("messaging[{Id}]: {Channel} to {To}: {Subject} {Text}{Attachments}", id, m.Channel, string.Join(", ", m.To.Select(MessagingIds.MaskAddress)), m.Subject, text.Length > 200 ? text[..200] : text, files);
        return Task.FromResult(new ProviderSendResult($"console-{m.Id}", MessageStatuses.Delivered));
    }
}

/// <summary>Keeps the message in the capture inbox (a Console tab, <c>GET /capture</c>): a fake inbox for development and tests.</summary>
internal sealed class CaptureProvider(string id, ProviderDeps deps) : ICliMessageProvider
{
    public string Id => id;
    public string Type => "capture";
    public IReadOnlyList<string> Channels => MessageChannels.All;
    public bool SupportsAttachments => true;

    public async Task<ProviderSendResult> SendAsync(OutboundMessage m, CancellationToken ct = default)
    {
        await deps.Capture(m);
        return new ProviderSendResult($"capture-{m.Id}", MessageStatuses.Delivered);
    }
}

/// <summary>POSTs the message as JSON to a URL, signed: <c>X-Qcli-Signature: sha256=&lt;hex HMAC of the body with the secret&gt;</c>.</summary>
internal sealed class WebhookProvider(string id, string url, string secret, ProviderDeps deps, HttpClient http, MessagingOptions options) : ICliMessageProvider
{
    public string Id => id;
    public string Type => "webhook";
    public IReadOnlyList<string> Channels { get; } = [MessageChannels.Chat];
    public bool SupportsAttachments => true;
    public bool HasTest => true;

    internal const string Refused = "the webhook host is not allowed (a private, loopback or link-local address)";

    internal static async Task<System.Net.IPAddress[]> ResolveAsync(MessagingOptions options, string host, CancellationToken ct)
    {
        if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var literal)) return [literal];
        return options.HostResolver != null ? await options.HostResolver(host, ct) : await System.Net.Dns.GetHostAddressesAsync(host, ct);
    }

    private static async Task CheckTargetAsync(MessagingOptions options, Uri uri, CancellationToken ct)
    {
        System.Net.IPAddress[] addresses;
        try
        {
            addresses = await ResolveAsync(options, uri.Host, ct);
        }
        catch (System.Net.Sockets.SocketException)
        {
            throw new ProviderException("the webhook host could not be resolved", false, "network");
        }
        if (addresses.Length == 0 || addresses.Any(a => !Qodalis.Cli.Security.CliAddressGuard.IsPublicAddress(a)))
            throw new ProviderException(Refused, false, "host_not_allowed");
    }

    public async Task<ProviderSendResult> SendAsync(OutboundMessage m, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["id"] = m.Id, ["channel"] = m.Channel, ["to"] = new JsonArray([.. m.To.Select(t => (JsonNode?)t)]), ["subject"] = m.Subject, ["text"] = m.Text, ["html"] = m.Html,
            ["data"] = m.Data?.DeepClone(),
        };
        // The files go as base64 in the JSON
        if (m.Attachments is { Count: > 0 })
            body["attachments"] = new JsonArray([.. m.Attachments.Select(a => (JsonNode?)new JsonObject { ["name"] = a.Name, ["contentType"] = a.ContentType, ["size"] = a.Size, ["content"] = Convert.ToBase64String(a.Content) })]);
        var payload = body.ToJsonString();
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        if (secret.Length > 0)
            request.Headers.TryAddWithoutValidation("X-Qcli-Signature", "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant());
        HttpResponseMessage response;
        try
        {
            // the target is checked before the call (DNS too); the shared client does not follow redirects, so a 3xx is just a failure
            if (!options.AllowPrivateWebhookHosts) await CheckTargetAsync(options, request.RequestUri!, ct);
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderException($"the webhook is unreachable: {ex.Message}", false, "network");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderException("the webhook did not answer in time", false, "network");
        }
        using (response)
        {
            if (response.IsSuccessStatusCode)
                return new ProviderSendResult(response.Headers.TryGetValues("x-message-id", out var ids) ? ids.First() : $"webhook-{m.Id}", MessageStatuses.Sent);
            var status = (int)response.StatusCode;
            var retryable = status >= 500 || status is 429 or 408;
            int? retryAfter = response.Headers.RetryAfter?.Delta is { } d && d > TimeSpan.Zero ? (int)d.TotalSeconds : null;
            throw new ProviderException($"the webhook answered HTTP {status}", !retryable, $"http_{status}", retryAfter);
        }
    }

    public Task TestAsync(CancellationToken ct = default) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? Task.CompletedTask : throw new InvalidOperationException("the URL must be http or https");
}

internal sealed class ConsoleProviderType : MessageProviderType
{
    public override string Type => "console";
    public override string Title => "Console (log)";
    public override IReadOnlyList<string> Channels => MessageChannels.All;
    public override IReadOnlyList<ProviderSettingDefinition> Settings => [];
    public override ICliMessageProvider Create(string id, JsonObject settings, ProviderDeps deps) => new ConsoleProvider(id, deps);
}

internal sealed class CaptureProviderType : MessageProviderType
{
    public override string Type => "capture";
    public override string Title => "Capture inbox (fake, for development)";
    public override IReadOnlyList<string> Channels => MessageChannels.All;
    public override IReadOnlyList<ProviderSettingDefinition> Settings => [];
    public override ICliMessageProvider Create(string id, JsonObject settings, ProviderDeps deps) => new CaptureProvider(id, deps);
}

internal sealed class WebhookProviderType : MessageProviderType
{
    public override string Type => "webhook";
    public override string Title => "Webhook (chat)";
    public override IReadOnlyList<string> Channels { get; } = [MessageChannels.Chat];

    public override IReadOnlyList<ProviderSettingDefinition> Settings { get; } =
    [
        new() { Key = "url", Label = "URL", Required = true, Description = "Receives a JSON POST per message", Endpoint = true },
        new() { Key = "secret", Label = "Secret", Secret = true, Description = "Signs the body: X-Qcli-Signature: sha256=<hex HMAC>" },
    ];

    private readonly MessagingOptions _options;

    /// <summary>The client of a guarded webhook: no redirects, and the connection goes only to an address that passed the check (DNS rebinding included).</summary>
    private static HttpClient GuardedClient(MessagingOptions options)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        handler.ConnectCallback = async (context, ct) =>
        {
            var addresses = await WebhookProvider.ResolveAsync(options, context.DnsEndPoint.Host, ct);
            var address = addresses.FirstOrDefault(Qodalis.Cli.Security.CliAddressGuard.IsPublicAddress) ?? throw new HttpRequestException(WebhookProvider.Refused);
            var socket = new System.Net.Sockets.Socket(address.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new System.Net.IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(Math.Max(1, options.ProviderTimeoutSeconds)) };
    }

    public WebhookProviderType(MessagingOptions? options = null) => _options = options ?? new MessagingOptions();

    public override ICliMessageProvider Create(string id, JsonObject settings, ProviderDeps deps)
    {
        var url = (settings["url"]?.GetValue<string>() ?? "").Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new ArgumentException("the url setting must be an http or https URL", "url");
        // with an injected handler (tests) the shared client is used; otherwise a guarded one unless private hosts are allowed
        var http = _options.AllowPrivateWebhookHosts || _options.HttpHandler != null ? deps.Http : GuardedClient(_options);
        return new WebhookProvider(id, url, settings["secret"]?.GetValue<string>() ?? "", deps, http, _options);
    }
}

internal static class MessagingBuiltinProviders
{
    public static readonly MessageProviderType[] Types = [new ConsoleProviderType(), new CaptureProviderType(), new WebhookProviderType()];
}

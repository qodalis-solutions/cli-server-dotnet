using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Messaging.Resend.ResendPluginEntry), Id = "messaging-resend", Order = 56)]

namespace Qodalis.Server.Plugin.Messaging.Resend;

/// <summary>Registers the <c>resend</c> provider type on the messaging plugin (a provider of that type is then made in the Console or with <c>options.AddProvider</c>).</summary>
public sealed class ResendPluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context) => context.Builder.AddMessagingResend();
}

public static class QdBuilderResendExtensions
{
    /// <summary>Adds the <c>resend</c> provider type (email) to the messaging plugin.</summary>
    public static QdBuilder AddMessagingResend(this QdBuilder builder)
    {
        builder.AddInstalledPlugin(typeof(ResendProvider).Assembly);
        return builder.AddMessagingProviderType<ResendProviderType>();
    }
}

public sealed record ResendSettings(string ApiKey, string From, string? WebhookSecret, string BaseUrl);

/// <summary>Sends email through the Resend API and reads its delivery webhooks (signed with Svix headers).</summary>
public sealed class ResendProvider(string id, ResendSettings settings, ProviderDeps deps) : IQdMessageProvider
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);

    private const int ToleranceSeconds = 300;

    public string Id => id;
    public string Type => "resend";
    public IReadOnlyList<string> Channels { get; } = [MessageChannels.Email];
    public bool SupportsAttachments => true;
    public bool HasWebhook => true;
    public bool HasTest => true;

    private async Task<HttpResponseMessage> CallAsync(HttpMethod method, string path, string? body, string? idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, settings.BaseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        if (idempotencyKey != null) request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        try
        {
            return await deps.Http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderException($"Resend is unreachable: {ex.Message}", false, "network");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderException("Resend did not answer in time", false, "network");
        }
    }

    public async Task<ProviderSendResult> SendAsync(OutboundMessage m, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["from"] = settings.From, ["to"] = new JsonArray([.. m.To.Select(t => (JsonNode?)t)]), ["subject"] = m.Subject, ["text"] = m.Text, ["html"] = m.Html,
        };
        if (m.Attachments is { Count: > 0 })
            body["attachments"] = new JsonArray([.. m.Attachments.Select(a => (JsonNode?)new JsonObject { ["filename"] = a.Name, ["content"] = Convert.ToBase64String(a.Content), ["content_type"] = a.ContentType })]);
        if (m.Headers is { Count: > 0 }) body["headers"] = new JsonObject(m.Headers.Select(h => KeyValuePair.Create(h.Key, (JsonNode?)h.Value)));
        if (m.Tags.Count > 0)
            body["tags"] = new JsonArray([.. m.Tags.Take(5).Select(t => (JsonNode?)new JsonObject
            {
                ["name"] = "tag", ["value"] = new string([.. t.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_')]) is { Length: > 256 } v ? v[..256] : new string([.. t.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_')]),
            })]);
        using var response = await CallAsync(HttpMethod.Post, "/emails", body.ToJsonString(), m.Id, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonObject payload = [];
        try
        {
            payload = JsonNode.Parse(text) as JsonObject ?? [];
        }
        catch (JsonException)
        {
        }
        var status = (int)response.StatusCode;
        if (response.IsSuccessStatusCode && payload["id"]?.GetValue<string>() is { Length: > 0 } sent) return new ProviderSendResult(sent);
        var detail = payload["message"]?.GetValue<string>();
        var message = $"Resend answered HTTP {status}{(detail != null ? $": {detail}" : "")}";
        int? retryAfter = response.Headers.RetryAfter?.Delta is { } d && d > TimeSpan.Zero ? (int)d.TotalSeconds : null;
        if (status is 429 or 408 || status >= 500) throw new ProviderException(message, false, $"http_{status}", retryAfter);
        // 401/403 are the key or the sender domain: the next provider may work, so it is not an invalid address
        if (status is 401 or 403) throw new ProviderException(message, false, $"http_{status}");
        var name = payload["name"]?.GetValue<string>();
        var invalid = name == "invalid_to_address" || System.Text.RegularExpressions.Regex.IsMatch(detail ?? "", "invalid.*(to|recipient)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        throw new ProviderException(message, true, name ?? $"http_{status}", null, invalid ? m.To : null);
    }

    public async Task TestAsync(CancellationToken ct = default)
    {
        using var response = await CallAsync(HttpMethod.Get, "/domains", null, null, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Resend answered HTTP {(int)response.StatusCode}{(response.StatusCode == HttpStatusCode.Unauthorized ? " (the API key is not valid)" : "")}");
    }

    public IReadOnlyList<ProviderWebhookEvent> ParseWebhook(ProviderWebhookRequest request)
    {
        var secret = settings.WebhookSecret;
        if (string.IsNullOrEmpty(secret)) throw new MessagingException("the webhook signing secret is not set", 401);
        request.Headers.TryGetValue("svix-id", out var id1);
        request.Headers.TryGetValue("svix-timestamp", out var timestamp);
        request.Headers.TryGetValue("svix-signature", out var signatures);
        if (string.IsNullOrEmpty(id1) || string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(signatures)) throw new MessagingException("missing signature headers", 401);
        if (!double.TryParse(timestamp, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            || Math.Abs(deps.Time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0 - seconds) > ToleranceSeconds)
            throw new MessagingException("the webhook timestamp is too old or too new", 401);
        byte[] key;
        try
        {
            key = Convert.FromBase64String(secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret[6..] : secret);
        }
        catch (FormatException)
        {
            throw new MessagingException("the webhook signing secret is not valid", 401);
        }
        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id1}.{timestamp}.{request.Body}"));
        var ok = signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(entry =>
        {
            var parts = entry.Split(',', 2);
            if (parts.Length != 2 || parts[0] != "v1") return false;
            try
            {
                var given = Convert.FromBase64String(parts[1]);
                return given.Length == expected.Length && CryptographicOperations.FixedTimeEquals(given, expected);
            }
            catch (FormatException)
            {
                return false;
            }
        });
        if (!ok) throw new MessagingException("the webhook signature is not valid", 401);
        // a delivery Svix repeats (a retry after a slow answer) is acknowledged and ignored: its svix-id is remembered for 10 minutes
        var now = deps.Time.GetUtcNow();
        foreach (var (seenId, at) in _seen) if (now - at > TimeSpan.FromMinutes(10)) _seen.TryRemove(seenId, out _);
        if (!_seen.TryAdd(id1!, now)) return [];
        JsonObject evt;
        try
        {
            evt = JsonNode.Parse(request.Body) as JsonObject ?? throw new MessagingException("the webhook body is not JSON");
        }
        catch (JsonException)
        {
            throw new MessagingException("the webhook body is not JSON");
        }
        var data = evt["data"] as JsonObject ?? [];
        if (data["email_id"]?.GetValue<string>() is not { Length: > 0 } emailId) return [];
        var address = (data["to"] as JsonArray)?.FirstOrDefault()?.GetValue<string>();
        var bounce = data["bounce"] as JsonObject;
        return evt["type"]?.GetValue<string>() switch
        {
            "email.delivered" => [new ProviderWebhookEvent(emailId, MessageStatuses.Delivered, null, address)],
            "email.bounced" => [new ProviderWebhookEvent(emailId, MessageStatuses.Bounced, bounce?["message"]?.GetValue<string>() ?? "bounced", address,
                string.Equals(bounce?["type"]?.GetValue<string>() ?? "Permanent", "permanent", StringComparison.OrdinalIgnoreCase))],
            "email.complained" => [new ProviderWebhookEvent(emailId, MessageStatuses.Complained, "the recipient marked it as spam", address)],
            "email.delivery_delayed" => [new ProviderWebhookEvent(emailId, "event", "delivery delayed", address)],
            "email.failed" => [new ProviderWebhookEvent(emailId, MessageStatuses.Failed, data["reason"]?.GetValue<string>() ?? "failed", address)],
            _ => [],
        };
    }
}

public sealed class ResendProviderType : MessageProviderType
{
    public override string Type => "resend";
    public override string Title => "Resend (email)";
    public override IReadOnlyList<string> Channels { get; } = [MessageChannels.Email];

    public override IReadOnlyList<ProviderSettingDefinition> Settings { get; } =
    [
        new() { Key = "apiKey", Label = "API key", Required = true, Secret = true },
        new() { Key = "from", Label = "From", Required = true, Description = "Ana <ana@example.com>, a verified domain" },
        new() { Key = "webhookSecret", Label = "Webhook signing secret", Secret = true, Description = "whsec_...; the webhook URL is /api/qd/messaging/webhooks/<provider id>" },
        new() { Key = "baseUrl", Label = "API URL", Default = "https://api.resend.com", Endpoint = true },
    ];

    public override IQdMessageProvider Create(string id, JsonObject settings, ProviderDeps deps)
    {
        string Get(string key) => settings[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
        if (Get("apiKey").Length == 0) throw new ArgumentException("apiKey is required", "apiKey");
        if (Get("from").Length == 0) throw new ArgumentException("from is required", "from");
        var baseUrl = Get("baseUrl").Length > 0 ? Get("baseUrl") : "https://api.resend.com";
        return new ResendProvider(id, new ResendSettings(Get("apiKey"), Get("from"), Get("webhookSecret") is { Length: > 0 } w ? w : null, baseUrl.TrimEnd('/')), deps);
    }
}

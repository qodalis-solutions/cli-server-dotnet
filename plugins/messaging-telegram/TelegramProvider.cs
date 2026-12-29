using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Messaging.Telegram.TelegramPluginEntry), Id = "messaging-telegram", Order = 56)]

namespace Qodalis.Server.Plugin.Messaging.Telegram;

/// <summary>Registers the <c>telegram</c> provider type on the messaging plugin.</summary>
public sealed class TelegramPluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context) => context.Builder.AddMessagingTelegram();
}

public static class QdBuilderTelegramExtensions
{
    /// <summary>Adds the <c>telegram</c> provider type (chat) to the messaging plugin.</summary>
    public static QdBuilder AddMessagingTelegram(this QdBuilder builder)
    {
        builder.AddInstalledPlugin(typeof(TelegramProvider).Assembly);
        return builder.AddMessagingProviderType<TelegramProviderType>();
    }
}

/// <summary>Sends chat messages through a Telegram bot (<c>sendMessage</c>; the recipients are chat ids).</summary>
public sealed class TelegramProvider(string id, string botToken, ProviderDeps deps, string baseUrl = "https://api.telegram.org") : IQdMessageProvider
{
    private static readonly string[] ParseModes = ["Markdown", "MarkdownV2", "HTML"];

    public string Id => id;
    public string Type => "telegram";
    public IReadOnlyList<string> Channels { get; } = [MessageChannels.Chat];
    public bool SupportsAttachments => true;
    public bool HasTest => true;

    private Task<(int Status, JsonObject Json)> CallAsync(string method, JsonObject body, CancellationToken ct) =>
        CallAsync(method, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);

    private async Task<(int Status, JsonObject Json)> CallAsync(string method, HttpContent content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/bot{botToken}/{method}") { Content = content };
        try
        {
            using var response = await deps.Http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            JsonObject json = [];
            try
            {
                json = JsonNode.Parse(text) as JsonObject ?? [];
            }
            catch (JsonException)
            {
            }
            return ((int)response.StatusCode, json);
        }
        catch (HttpRequestException ex)
        {
            // The token is part of the URL: never put the URL in an error
            throw new ProviderException($"Telegram is unreachable: {ex.Message.Replace(botToken, "***")}", false, "network");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderException("Telegram did not answer in time", false, "network");
        }
    }

    /// <summary>Reads a Telegram answer into the id of the message it made, or throws the <see cref="ProviderException"/> the answer means.</summary>
    private static string Result(int status, JsonObject json, string chatId)
    {
        if (json["ok"]?.GetValue<bool>() == true && json["result"]?["message_id"] is { } messageId) return $"{chatId}:{messageId}";
        var description = json["description"]?.GetValue<string>() ?? "";
        var message = $"Telegram answered HTTP {status}{(description.Length > 0 ? $": {description}" : "")}";
        if (status == 429) throw new ProviderException(message, false, "rate_limited", json["parameters"]?["retry_after"]?.GetValue<int>() ?? 1);
        if (status == 403 || System.Text.RegularExpressions.Regex.IsMatch(description, "chat not found|user is deactivated|bot was blocked|bot was kicked|have no rights to send", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new ProviderException(message, true, status == 403 ? "blocked" : "chat_not_found", null, [chatId]);
        if (status >= 500 || status == 0) throw new ProviderException(message, false, $"http_{status}");
        // 401 is the bot token: the next provider may work
        if (status == 401) throw new ProviderException(message, false, "unauthorized");
        throw new ProviderException(message, true, $"http_{status}");
    }

    private async Task<string> SendOneAsync(OutboundMessage m, string chatId, CancellationToken ct)
    {
        var parseMode = m.Data?["parseMode"] is JsonValue pm && pm.TryGetValue<string>(out var mode) && ParseModes.Contains(mode) ? mode : null;
        var text = string.Join("\n", new[] { m.Subject, m.Text ?? "" }.Where(s => !string.IsNullOrEmpty(s)));
        var body = new JsonObject { ["chat_id"] = chatId, ["text"] = text };
        if (parseMode != null) body["parse_mode"] = parseMode;
        var (status, json) = await CallAsync("sendMessage", body, ct);
        var id = Result(status, json, chatId);
        // The files follow the text, one `sendDocument` each (multipart); a failure is handled like the text's
        foreach (var a in m.Attachments ?? [])
        {
            using var form = new MultipartFormDataContent { { new StringContent(chatId), "chat_id" } };
            var file = new ByteArrayContent(a.Content);
            file.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(a.ContentType);
            form.Add(file, "document", a.Name);
            var (sentStatus, sent) = await CallAsync("sendDocument", form, ct);
            Result(sentStatus, sent, chatId);
        }
        return id;
    }

    public async Task<ProviderSendResult> SendAsync(OutboundMessage m, CancellationToken ct = default)
    {
        var ids = new List<string>();
        var invalid = new List<string>();
        ProviderException? last = null;
        foreach (var chat in m.To)
        {
            try
            {
                ids.Add(await SendOneAsync(m, chat, ct));
            }
            catch (ProviderException ex) when (ex.Permanent)
            {
                invalid.AddRange(ex.InvalidAddresses ?? []);
                last = ex;
            }
        }
        if (ids.Count == 0 && last != null) throw new ProviderException(last.Message, true, last.Code, null, invalid);
        return new ProviderSendResult(ids[0], MessageStatuses.Sent, invalid.Count > 0 ? invalid : null);
    }

    public async Task TestAsync(CancellationToken ct = default)
    {
        var (status, json) = await CallAsync("getMe", [], ct);
        if (json["ok"]?.GetValue<bool>() != true) throw new InvalidOperationException($"Telegram answered HTTP {status}{(json["description"] is { } d ? $": {d}" : "")}");
    }
}

public sealed class TelegramProviderType : MessageProviderType
{
    public override string Type => "telegram";
    public override string Title => "Telegram bot (chat)";
    public override IReadOnlyList<string> Channels { get; } = [MessageChannels.Chat];

    public override IReadOnlyList<ProviderSettingDefinition> Settings { get; } =
    [
        new() { Key = "botToken", Label = "Bot token", Required = true, Secret = true, Description = "From @BotFather" },
    ];

    public override IQdMessageProvider Create(string id, JsonObject settings, ProviderDeps deps)
    {
        var token = (settings["botToken"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Trim();
        if (token.Length == 0) throw new ArgumentException("botToken is required", "botToken");
        return new TelegramProvider(id, token, deps);
    }
}

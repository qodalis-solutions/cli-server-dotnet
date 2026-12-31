using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Plugin.Messaging;

/// <summary>
/// The messaging MCP tools: <c>messaging_send</c> (<c>messaging:send</c>; it changes data, so no read-only hint) and the read-only
/// <c>messaging_log</c>, <c>messaging_message</c> (<c>messaging:read</c>) and <c>messaging_providers</c> (<c>messaging:admin</c>).
/// Every call goes through <see cref="MessagingService"/>: its permissions, masking and audit apply.
/// </summary>
public sealed class MessagingMcpToolProvider(MessagingService messaging) : IMcpToolProvider
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public string? Feature => "messaging";

    /// <summary>
    /// The preview of <c>messaging_send</c>: the checks of the send (<see cref="MessagingService.CheckSendAsync"/>, the one the call runs) and the message as it would go out. Nothing is
    /// queued and no provider is called; a secret value in the text is masked.
    /// </summary>
    private async Task<QdToolPreview> PreviewSendAsync(JsonObject args, McpToolContext context, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(args.ToJsonString());
            var m = await messaging.CheckSendAsync(MessagingInputs.ParseSend(doc.RootElement), MessagingCaller.Of(context.Principal), ct);
            if (m.DuplicateOf != null)
                return new QdToolPreview([new CalloutOutput { Tone = "warning", Title = "Already sent", Value = $"The idempotency key was used within the last 24 hours: the message already sent as {m.DuplicateOf} is the answer, and nothing new would be sent." }]);
            static string Shown(string text) => QdSecretRedaction.Redact(text);
            var entries = new List<KeyValueEntry> { new() { Key = "Channel", Value = m.Channel }, new() { Key = "To", Value = string.Join(", ", m.To) } };
            if (m.Subject != null) entries.Add(new() { Key = "Subject", Value = Shown(m.Subject) });
            if (m.Template != null) entries.Add(new() { Key = "Template", Value = m.Template });
            entries.Add(new() { Key = "Priority", Value = m.Priority });
            if (m.SendAt != null) entries.Add(new() { Key = "Send at", Value = m.SendAt.Value.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") });
            var blocks = new List<CliServerOutput> { new KeyValueOutput { Entries = [.. entries] } };
            if (!string.IsNullOrEmpty(m.Text)) blocks.Add(new CodeOutput { Value = Shown(m.Text), Language = "text", Title = "Text" });
            if (!string.IsNullOrEmpty(m.Html)) blocks.Add(new CodeOutput { Value = Shown(m.Html), Language = "html", Title = "HTML" });
            if (m.Dropped.Count > 0) blocks.Add(new CalloutOutput { Tone = "warning", Title = "Would not be sent to", Value = string.Join('\n', m.Dropped) });
            blocks.Add(new CalloutOutput { Tone = "info", Value = "Nothing is sent until the message is approved: a sent message cannot be taken back." });
            return new QdToolPreview(blocks);
        }
        catch (Exception ex) when (ex is MessagingException or ArgumentException or InvalidOperationException or JsonException)
        {
            // A preview never throws: whatever refused is shown as the reason (a secret value in it is masked)
            return new QdToolPreview([new CalloutOutput { Tone = "danger", Value = QdSecretRedaction.Redact(ex.Message) }]);
        }
    }

    private static McpToolResult Result(object value, string? text = null)
    {
        var structured = JsonSerializer.SerializeToNode(value, value.GetType(), Web) as JsonObject ?? [];
        return McpToolResult.Ok(text ?? JsonSerializer.Serialize(value, value.GetType(), new JsonSerializerOptions(Web) { WriteIndented = true }), structured);
    }

    private static Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Guarded(Func<JsonObject, MessagingCaller, CancellationToken, Task<McpToolResult>> fn) =>
        async (args, context, ct) =>
        {
            try
            {
                return await fn(args, MessagingCaller.Of(context.Principal), ct);
            }
            catch (Exception ex) when (ex is MessagingException or ArgumentException or InvalidOperationException or JsonException)
            {
                return McpToolResult.Error(ex.Message);
            }
        };

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "messaging_send",
                Description = "Sends a message (queued): channel email, sms, push or chat; recipients in to; either subject, text and html, or a template key with data. Returns the id and the status",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["channel"] = McpSchema.Property("string", "email, sms, push or chat"),
                    ["to"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Addresses, device tokens or chat ids" },
                    ["subject"] = McpSchema.Property("string", "The subject"), ["text"] = McpSchema.Property("string", "The text body"), ["html"] = McpSchema.Property("string", "The HTML body"),
                    ["template"] = McpSchema.Property("string", "A template key (with data)"), ["data"] = McpSchema.Property("object", "Template data"),
                    ["language"] = McpSchema.Property("string", "Template language (default en)"), ["priority"] = McpSchema.Property("string", "normal or high"),
                    ["idempotencyKey"] = McpSchema.Property("string", "The same key within 24 hours returns the first message"),
                }, "channel", "to"),
                RequiredPermissions = [MessagingPermissions.Send],
                Annotations = McpToolAnnotations.Destructive,
                PreviewAsync = PreviewSendAsync,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    using var doc = JsonDocument.Parse(args.ToJsonString());
                    var result = await messaging.SendAsync(doc.RootElement, caller, ct);
                    return Result(result, $"Message {result.Id}: {result.Status}");
                }),
            },
            new()
            {
                Name = "messaging_log",
                Description = "The delivery log, newest first (addresses masked without messaging:manage): filter by status, channel, recipient, template",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["status"] = McpSchema.Property("string", $"One of: {string.Join(", ", MessageStatuses.All)}"), ["channel"] = McpSchema.Property("string", "email, sms, push or chat"),
                    ["to"] = McpSchema.Property("string", "A recipient"), ["template"] = McpSchema.Property("string", "A template key"),
                    ["page"] = McpSchema.Property("integer", "Page (default 1)"), ["size"] = McpSchema.Property("integer", "Per page (1-100, default 20)"),
                }),
                RequiredPermissions = [MessagingPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    string? Get(string name) => args[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                    string? Arg(string name) => args[name] is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToString()) : null;
                    var query = messaging.ParseQuery(Arg);
                    var page = await messaging.ListMessagesAsync(caller, query, ct);
                    var text = string.Join("\n", page.Items.Select(m => $"{m.Id} {m.Status,-10} {m.Channel} {string.Join(",", m.To)}"));
                    return Result(page, text.Length == 0 ? "No messages" : text);
                }),
            },
            new()
            {
                Name = "messaging_message",
                Description = "One message with its timeline of statuses and the error",
                InputSchema = McpSchema.Object(new JsonObject { ["id"] = McpSchema.Property("string", "The message id") }, "id"),
                RequiredPermissions = [MessagingPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) => Result(await messaging.GetMessageAsync(caller, McpSchema.GetString(args, "id") ?? "", ct))),
            },
            new()
            {
                Name = "messaging_providers",
                Description = "The providers: type, channels, failover order, state (secrets masked)",
                InputSchema = McpSchema.Object(new JsonObject { ["page"] = McpSchema.Property("integer", "Page (default 1)"), ["size"] = McpSchema.Property("integer", "Per page (1-100, default 20)") }),
                RequiredPermissions = [MessagingPermissions.Admin],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var (page, size) = MessagingInputs.Paging(name => args[name] is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToString()) : null);
                    return Result(await messaging.ListProvidersAsync(caller, (page - 1) * size, size, ct));
                }),
            },
        ];
        return Task.FromResult(tools);
    }
}

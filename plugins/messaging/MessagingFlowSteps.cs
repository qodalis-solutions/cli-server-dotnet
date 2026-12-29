using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.Messaging;

/// <summary>
/// The flow step <c>messaging.send</c>, shared with the flows plugin as an <see cref="IFlowStepProvider"/> (the messaging plugin does not reference flows):
/// sends a message as the flow (its caller holds the permissions the flow lists, so the flow must grant <c>messaging:send</c>). The step's idempotency key is the
/// message's, so a retried step sends once.
/// </summary>
public sealed class MessagingFlowSteps(IQdMessaging messaging) : IFlowStepProvider
{
    public string PluginId => "messaging";

    public IEnumerable<FlowStepType> Steps => [Send];

    private FlowStepType Send => new()
    {
        Type = "messaging.send",
        Title = "Send a message",
        Group = "Messaging",
        Icon = "✉️",
        Description = "Sends an email, SMS, push or chat message through the messaging plugin (queued; the delivery log shows what happened)",
        Ports = ["out"],
        Secrets = true,
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["channel"] = new JsonObject
                {
                    ["type"] = "string", ["title"] = "Channel", ["description"] = "email, sms, push or chat",
                    ["enum"] = new JsonArray([.. MessageChannels.All.Select(c => (JsonNode?)JsonValue.Create(c))]),
                },
                ["to"] = new JsonObject { ["type"] = "string", ["title"] = "To", ["description"] = "The address, device token or chat id (a comma separated list for several)" },
                ["subject"] = new JsonObject { ["type"] = "string", ["title"] = "Subject" },
                ["body"] = new JsonObject { ["type"] = "string", ["title"] = "Body", ["description"] = "The text of the message", ["format"] = "multiline" },
                ["template"] = new JsonObject { ["type"] = "string", ["title"] = "Template", ["description"] = "A template key of the messaging plugin (with data)", ["choices"] = Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("messaging.templates", allowCustom: true) },
                ["data"] = new JsonObject { ["type"] = "object", ["title"] = "Data", ["description"] = "The values of the template" },
            },
            ["required"] = new JsonArray("channel", "to"),
        },
        OutputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["messageId"] = new JsonObject { ["type"] = "string" } } },
        RequiredPermissions = [MessagingPermissions.Send],
        Execute = ExecuteAsync,
    };

    private static string Text(JsonObject config, string key) => config[key] switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        var other => other.ToJsonString(),
    };

    private async Task<FlowStepResult> ExecuteAsync(FlowStepContext ctx, CancellationToken ct)
    {
        var c = ctx.Config;
        var input = new SendInput
        {
            Channel = Text(c, "channel"),
            To = [.. Text(c, "to").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0)],
            IdempotencyKey = ctx.IdempotencyKey,
        };
        if (Text(c, "subject") is { Length: > 0 } subject) input.Subject = subject;
        if (Text(c, "body") is { Length: > 0 } body) input.Text = body;
        if (Text(c, "template") is { Length: > 0 } template) input.Template = template;
        if (c["data"] is JsonObject data) input.Data = (JsonObject)data.DeepClone();
        try
        {
            var result = await messaging.SendAsync(input, MessagingCaller.Of(ctx.Caller), ct);
            return FlowStepResult.Next("out", new JsonObject { ["messageId"] = result.Id });
        }
        catch (MessagingException ex)
        {
            throw new FlowStepException(ex.Status is >= 400 and < 500 && ex.Status != 403 ? "config_error" : "step_error", ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not FlowStepException)
        {
            throw new FlowStepException("step_error", ex.Message);
        }
    }
}

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Cli.Plugin.Messaging;

/// <summary>Reads request bodies with the strict type checks of the API (a wrong type is a 400 naming the field).</summary>
internal static class MessagingInputs
{
    public static string? Text(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var p) || p.ValueKind == JsonValueKind.Null) return null;
        return p.ValueKind == JsonValueKind.String ? p.GetString() : throw new MessagingException($"{name} must be a text", 400, name);
    }

    public static List<string>? List(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var p) || p.ValueKind == JsonValueKind.Null) return null;
        if (p.ValueKind != JsonValueKind.Array) throw new MessagingException($"{name} must be a list", 400, name);
        var list = new List<string>();
        foreach (var item in p.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw new MessagingException($"{name} must be a list of texts", 400, name);
            list.Add(item.GetString()!);
        }
        return list;
    }

    public static JsonObject? Object(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var p) || p.ValueKind == JsonValueKind.Null) return null;
        return p.ValueKind == JsonValueKind.Object ? JsonNode.Parse(p.GetRawText())!.AsObject() : throw new MessagingException($"{name} must be an object", 400, name);
    }

    public static DateTimeOffset? Date(string? text, string field)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
            ? date : throw new MessagingException($"{field} must be a date and time (ISO 8601)", 400, field);
    }

    public static SendInput ParseSend(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) throw new MessagingException("the message must be an object");
        return new SendInput
        {
            Channel = Text(body, "channel"), To = List(body, "to"), UserId = Text(body, "userId"), Subject = Text(body, "subject"), Text = Text(body, "text"), Html = Text(body, "html"),
            Template = Text(body, "template"), Data = Object(body, "data"), Language = Text(body, "language"), Category = Text(body, "category"), Tags = List(body, "tags"),
            Priority = Text(body, "priority"), SendAt = Date(Text(body, "sendAt"), "sendAt"), IdempotencyKey = Text(body, "idempotencyKey"), Provider = Text(body, "provider"),
        };
    }
}

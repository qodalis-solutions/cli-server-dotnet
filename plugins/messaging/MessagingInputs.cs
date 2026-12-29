using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Messaging;

/// <summary>Reads request bodies with the strict type checks of the API (a wrong type is a 400 naming the field).</summary>
internal static class MessagingInputs
{
    /// <summary><c>page</c> (at least 1, default 1) and <c>size</c> (1..100, default 20) of a list request; anything else is a 400.</summary>
    public static (int Page, int Size) Paging(Func<string, string?> get)
    {
        int Read(string name, int fallback, int min, int max)
        {
            var raw = get(name);
            if (string.IsNullOrEmpty(raw)) return fallback;
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? n : throw new MessagingException($"{name} must be {(max == int.MaxValue ? $"at least {min}" : $"{min} to {max}")}", 400, name);
        }
        return (Read("page", 1, 1, int.MaxValue), Read("size", 20, 1, 100));
    }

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
            Attachments = Attachments(body),
        };
    }

    private static MessagingException BadAttachment(string message, int n) => new($"attachments[{n}]: {message}", 400, "attachments", code: "invalid_attachment");

    /// <summary><c>attachments</c> of a send body: a list of <c>{ name, contentType?, content }</c> with base64 <c>content</c> (<c>size</c> is ignored); the service checks names, types, content and limits.</summary>
    public static List<AttachmentInput>? Attachments(JsonElement body)
    {
        if (!body.TryGetProperty("attachments", out var p) || p.ValueKind == JsonValueKind.Null) return null;
        if (p.ValueKind != JsonValueKind.Array) throw new MessagingException("attachments must be a list", 400, "attachments", code: "invalid_attachment");
        var list = new List<AttachmentInput>();
        var n = 0;
        foreach (var item in p.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw BadAttachment("must be an object", n);
            var input = new AttachmentInput();
            if (item.TryGetProperty("name", out var name) && name.ValueKind != JsonValueKind.Null)
                input.Name = name.ValueKind == JsonValueKind.String ? name.GetString() : throw BadAttachment("name: 1 to 200 characters, no path separators or control characters", n);
            if (item.TryGetProperty("contentType", out var type) && type.ValueKind != JsonValueKind.Null)
                input.ContentType = type.ValueKind == JsonValueKind.String ? type.GetString() : throw BadAttachment("contentType must be a media type such as application/pdf", n);
            if (item.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null)
                input.ContentBase64 = content.ValueKind == JsonValueKind.String ? content.GetString() : throw BadAttachment("content must be base64 text or bytes", n);
            list.Add(input);
            n++;
        }
        return list;
    }
}

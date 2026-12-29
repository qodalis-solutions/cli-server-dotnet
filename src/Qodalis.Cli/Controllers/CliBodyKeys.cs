using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Qodalis.Cli.Controllers;

/// <summary>
/// The keys of a request body. A key the route does not take is refused, naming it: an ignored key would let a request look like it worked
/// (<c>{ name, type, settings, secrets: { password } }</c> used to create a connection without the password and answer 201).
/// </summary>
internal static class CliBodyKeys
{
    public const string FieldMessage = "is not a field of this request";

    /// <summary>The first key of <paramref name="body"/> that is not in <paramref name="allowed"/>, with the message that names it; null when there is none.</summary>
    public static (string Key, string Message)? Unknown(JsonObject body, params string[] allowed)
    {
        var key = body.Select(p => p.Key).FirstOrDefault(k => !allowed.Contains(k, StringComparer.Ordinal));
        return key == null ? null : (key, $"{JsonSerializer.Serialize(key)} is not a field of this request: it takes {string.Join(", ", allowed)}");
    }

    /// <summary>
    /// The first key that an object of <paramref name="text"/> holds twice, named by its path (<c>value</c>, <c>settings.host</c>); null when there is none or the
    /// text is not JSON. Node checks the top level and one level inside <c>settings</c> and <c>fields</c>; objects deeper are checked here too, named the same way.
    /// </summary>
    public static string? DuplicateKey(string text) => DuplicateKey(System.Text.Encoding.UTF8.GetBytes(text));

    /// <summary>The same for the bytes of a body, which are not copied.</summary>
    public static string? DuplicateKey(ReadOnlySpan<byte> bytes)
    {
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
            // One entry per open object (its keys and its path prefix) or array (null)
            var open = new Stack<(HashSet<string> Seen, string Prefix)?>();
            string name = "";
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        var parent = open.Count > 0 ? open.Peek() : null;
                        open.Push((new HashSet<string>(StringComparer.Ordinal), open.Count == 0 ? "" : parent is { } p ? $"{p.Prefix}{name}." : ""));
                        break;
                    case JsonTokenType.StartArray: open.Push(null); break;
                    case JsonTokenType.EndObject:
                    case JsonTokenType.EndArray: open.Pop(); break;
                    case JsonTokenType.PropertyName:
                        name = reader.GetString()!;
                        if (open.Peek() is { } current && !current.Seen.Add(name)) return current.Prefix + name;
                        break;
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: the parser that follows says so
        }
        return null;
    }

    /// <summary>The cap of a secrets import (and its preview): 2 MB, so its own limit of 1,000,000 characters of content can be reached (Node's <c>importParser</c>).</summary>
    public const int ImportBodyBytes = 2 * 1024 * 1024;

    /// <summary>The cap of a secrets restore (and its preview): 3 MB, so its own limit of 2,000,000 characters of file can be reached (Node's <c>restoreParser</c>).</summary>
    public const int RestoreBodyBytes = 3 * 1024 * 1024;

    /// <summary>Whether the request says its body is JSON (<c>application/json</c> or <c>+json</c>), the only kind Node's parser reads.</summary>
    public static bool IsJson(HttpRequest request) =>
        Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
        && (type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) || type.MediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The JSON object of a request: read once up to <see cref="DataExplorerRequestReader.MaxBodyBytes"/> (1 MB, as Node's parser; a longer body is
    /// <see cref="DataExplorerBodyTooLarge"/>, 413), only when the content type is JSON (otherwise nothing is read and the body is empty, as in Node).
    /// </summary>
    public static async Task<JsonObject?> ReadObjectAsync(HttpRequest request, CancellationToken cancellationToken, int max = DataExplorerRequestReader.MaxBodyBytes)
    {
        if (!IsJson(request)) return [];
        return ParseObject(await DataExplorerRequestReader.ReadBoundedAsync(request, cancellationToken, max));
    }

    /// <summary>
    /// The JSON object of a request body: empty text is an empty object, anything that is not an object is null; a key held twice is
    /// refused with <see cref="CliDuplicateKeyException"/> (parsing would otherwise throw on the first access, or keep one of the two values).
    /// </summary>
    public static JsonObject? ParseObject(string text) => ParseObject(System.Text.Encoding.UTF8.GetBytes(text));

    /// <summary>The same for the bytes of a body: read once, checked and parsed from the same buffer.</summary>
    public static JsonObject? ParseObject(byte[] bytes)
    {
        if (bytes.All(b => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')) return [];
        if (DuplicateKey(bytes) is { } key) throw new CliDuplicateKeyException(key);
        try { return JsonNode.Parse(bytes) as JsonObject; }
        catch (JsonException) { return null; }
    }
}

/// <summary>A request body holds a key twice.</summary>
public sealed class CliDuplicateKeyException(string key) : Exception($"the key {key} is given twice")
{
    public string Key { get; } = key;
}

/// <summary>Answers a <see cref="CliDuplicateKeyException"/> with 400 <c>invalid</c> that names the key, and a body over the cap with 413 <c>{ error }</c>.</summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class CliDuplicateKeyFilterAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is DataExplorerBodyTooLarge)
        {
            context.Result = new ContentResult { StatusCode = 413, ContentType = "application/json", Content = new JsonObject { ["error"] = "request body too large" }.ToJsonString() };
            context.ExceptionHandled = true;
            return;
        }
        if (context.Exception is not CliDuplicateKeyException e) return;
        var body = new JsonObject { ["error"] = e.Message, ["code"] = "invalid", ["fields"] = new JsonObject { [e.Key] = "given twice" } };
        context.Result = new ContentResult { StatusCode = 400, ContentType = "application/json", Content = body.ToJsonString() };
        context.ExceptionHandled = true;
    }
}

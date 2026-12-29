using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace Qodalis.Server.Controllers;

/// <summary>A request the routes refuse before the executor sees it: answered 400 <c>{ error }</c>.</summary>
internal sealed class DataExplorerBadRequest(string message) : Exception(message);

/// <summary>A request body over <see cref="DataExplorerRequestReader.MaxBodyBytes"/>: answered 413 <c>{ error }</c>.</summary>
internal sealed class DataExplorerBodyTooLarge() : Exception("request body too large");

/// <summary>Reads the bodies and query strings of the data explorer routes, with the messages of the other servers.</summary>
internal static class DataExplorerRequestReader
{
    /// <summary>Longest <c>requestId</c> a client may send.</summary>
    public const int MaxRequestIdLength = 128;

    /// <summary>Longest paging <c>cursor</c> (an opaque string the provider made).</summary>
    public const int MaxCursorLength = 512;

    /// <summary>Most objects a page of <c>GET /objects</c> holds.</summary>
    public const int MaxObjectsPageSize = 100;

    /// <summary>Most rows a page of browse holds.</summary>
    public const int MaxBrowsePageSize = 200;

    /// <summary>Longest name or text field.</summary>
    public const int MaxNameLength = 1024;

    /// <summary>The most bytes a request body may hold (as the Node server's <c>1mb</c>).</summary>
    public const int MaxBodyBytes = 1024 * 1024;

    /// <summary>
    /// The bytes of a request body, read up to <see cref="MaxBodyBytes"/>: a declared length over it is refused before anything is
    /// read, and a body without a length (chunked) stops at the cap.
    /// </summary>
    /// <exception cref="DataExplorerBodyTooLarge">The body is longer than the cap.</exception>
    public static async Task<byte[]> ReadBoundedAsync(HttpRequest request, CancellationToken cancellationToken, int max = MaxBodyBytes)
    {
        if (request.ContentLength is { } declared && declared > max) throw new DataExplorerBodyTooLarge();
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > max) throw new DataExplorerBodyTooLarge();
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// The JSON value of a body (at most <see cref="MaxBodyBytes"/>): <c>null</c> for an empty body; a body that is not JSON, or
    /// that holds the same key twice in one object (parsers disagree on which value counts), is a <see cref="JsonException"/>.
    /// </summary>
    /// <exception cref="DataExplorerBodyTooLarge">The body is longer than the cap.</exception>
    public static async Task<JsonNode?> ParseBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var bytes = await ReadBoundedAsync(request, cancellationToken);
        try
        {
            // A repeated key is refused at parse time (the default reads it lazily and fails later, on the first property access)
            return JsonNode.Parse(bytes, null, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (ArgumentException ex)
        {
            throw new JsonException("The body repeats a key.", ex);
        }
    }

    /// <summary>The JSON body of a POST, or 400 when it is not an object (a repeated key is not an object either).</summary>
    public static async Task<JsonObject> BodyOfAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        JsonNode? node;
        try
        {
            node = await ParseBodyAsync(request, cancellationToken);
        }
        catch (JsonException)
        {
            throw new DataExplorerBadRequest("The request body must be a JSON object.");
        }
        return node as JsonObject ?? throw new DataExplorerBadRequest("The request body must be a JSON object.");
    }

    /// <summary>
    /// The <c>statement</c> of a request as the executor reads it: <c>"all"</c>, or a whole number from 0 (a JSON <c>1.0</c> is whole,
    /// <c>1.5</c>, <c>-1</c> and a number a double cannot hold are not). <c>null</c> when the value is not acceptable.
    /// </summary>
    public static JsonElement? TryStatement(JsonNode node)
    {
        var element = JsonSerializer.SerializeToElement(node);
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return element.GetString() == "all" ? element : null;
            case JsonValueKind.Number:
                return element.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0 && number == Math.Floor(number) ? element : null;
            default:
                return null;
        }
    }

    /// <summary>The optional <c>parameterTypes</c>: an object of parameter names and type names (400 for an unknown type name).</summary>
    public static Dictionary<string, string>? OptionalParameterTypes(JsonNode? value)
    {
        if (value == null) return null;
        if (value is not JsonObject obj) throw new DataExplorerBadRequest("\"parameterTypes\" must be an object.");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, node) in obj)
        {
            if (!(node is JsonValue v && v.TryGetValue<string>(out var type) && Qodalis.Server.Abstractions.DataExplorer.DataExplorerParameterTypes.IsParameterType(type)))
                throw new DataExplorerBadRequest($"\"parameterTypes.{name}\" must be one of {string.Join(", ", Qodalis.Server.Abstractions.DataExplorer.DataExplorerParameterTypes.Names)}.");
            result[name] = type;
        }
        return result;
    }

    private static bool IsString(JsonNode? node, out string value)
    {
        value = string.Empty;
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) { value = s; return true; }
        return false;
    }

    /// <summary>A required, non-empty string field.</summary>
    public static string RequireString(JsonNode? value, string name, int max = MaxNameLength)
    {
        if (!IsString(value, out var text) || text.Length == 0) throw new DataExplorerBadRequest($"\"{name}\" is required and must be a non-empty string.");
        if (text.Length > max) throw new DataExplorerBadRequest($"\"{name}\" is too long.");
        return text;
    }

    /// <summary>
    /// One value of a query string key; a key sent more than once is not a string (Node reads it as an array), so
    /// <see cref="RequireString(string?, string, int)"/> refuses it as not a string and the optional readers say so.
    /// </summary>
    public static string? QueryValue(Microsoft.AspNetCore.Http.IQueryCollection query, string key)
    {
        var values = query[key];
        if (values.Count > 1)
            throw new DataExplorerBadRequest(key is "source" or "object" ? $"\"{key}\" is required and must be a non-empty string." : $"\"{key}\" must be a string.");
        return values.Count == 0 ? null : values[0];
    }

    /// <summary>A required, non-empty string from a query string.</summary>
    public static string RequireString(string? value, string name, int max = MaxNameLength)
    {
        if (string.IsNullOrEmpty(value)) throw new DataExplorerBadRequest($"\"{name}\" is required and must be a non-empty string.");
        if (value.Length > max) throw new DataExplorerBadRequest($"\"{name}\" is too long.");
        return value;
    }

    /// <summary>An optional string field (absent, <c>null</c> or empty counts as absent).</summary>
    public static string? OptionalString(JsonNode? value, string name, int max = MaxNameLength)
    {
        if (value == null) return null;
        if (!IsString(value, out var text)) throw new DataExplorerBadRequest($"\"{name}\" must be a string.");
        if (text.Length == 0) return null;
        if (text.Length > max) throw new DataExplorerBadRequest($"\"{name}\" is too long.");
        return text;
    }

    /// <summary>An optional string from a query string.</summary>
    public static string? OptionalString(string? value, string name, int max = MaxNameLength)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length > max) throw new DataExplorerBadRequest($"\"{name}\" is too long.");
        return value;
    }

    /// <summary>An optional whole number from <paramref name="min"/> to <paramref name="max"/>, from a JSON number.</summary>
    public static int? OptionalInteger(JsonNode? value, string name, int min, int max)
    {
        if (value == null) return null;
        if (IsString(value, out var text) && text.Length == 0) return null;
        double number = double.NaN;
        if (value is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) number = d;
            else if (v.TryGetValue<string>(out var s) && s.Length > 0 && s.All(char.IsAsciiDigit) && double.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) number = parsed;
        }
        if (double.IsNaN(number) || number != Math.Floor(number) || number < min || number > max) throw new DataExplorerBadRequest($"\"{name}\" must be a whole number from {min} to {max}.");
        return (int)number;
    }

    /// <summary>An optional whole number from the digits of a query string.</summary>
    public static int? OptionalInteger(string? value, string name, int min, int max)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (!(value.All(char.IsAsciiDigit) && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max))
            throw new DataExplorerBadRequest($"\"{name}\" must be a whole number from {min} to {max}.");
        return (int)n;
    }

    /// <summary>The optional <c>requestId</c>.</summary>
    public static string? OptionalRequestId(JsonNode? value) => OptionalString(value, "requestId", MaxRequestIdLength);

    /// <summary>The optional <c>parameters</c> object, with its values as <see cref="JsonElement"/>s.</summary>
    public static Dictionary<string, object>? OptionalParameters(JsonNode? value)
    {
        if (value == null) return null;
        if (value is not JsonObject obj) throw new DataExplorerBadRequest("\"parameters\" must be an object.");
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (key, node) in obj)
        {
            // As model binding gives them: a JsonElement per value, null for a JSON null
            result[key] = node == null ? null! : JsonSerializer.SerializeToElement(node);
        }
        return result;
    }
}

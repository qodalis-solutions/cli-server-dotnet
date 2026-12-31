using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>A request of the API that does not hold (a field named in <c>field</c> for paging errors): <c>400 { error: invalid_field, message, field }</c>.</summary>
public sealed class AiFieldError(string message, string field) : Exception(message)
{
    public string Field { get; } = field;
}

/// <summary>Answers an <see cref="AiError"/> (and the other failures of the API) as <c>{ error, message, ...extra }</c> with its status, as the Node server does.</summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class AiApiErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        var (status, body) = context.Exception switch
        {
            AiError e => (e.Status, BodyOf(e)),
            AiCapabilityError e => (400, new JsonObject { ["error"] = "capability_missing", ["capability"] = e.Capability, ["message"] = e.Message }),
            AiFieldError e => (400, new JsonObject { ["error"] = "invalid_field", ["message"] = e.Message, ["field"] = e.Field }),
            _ => (0, null),
        };
        if (body is null) return;
        context.Result = AiApi.Json(body, status);
        context.ExceptionHandled = true;
    }

    /// <summary>The body of an error answer: <c>{ error, message, ...extra }</c>.</summary>
    internal static JsonObject BodyOf(AiError e) => Merge(new JsonObject { ["error"] = e.Code, ["message"] = e.Message }, e.Extra);

    private static JsonObject Merge(JsonObject body, object? extra)
    {
        if (extra is null) return body;
        if (JsonSerializer.SerializeToNode(extra, AiJson.Options) is JsonObject more)
            foreach (var (key, value) in more) body[key] = value?.DeepClone();
        return body;
    }
}

/// <summary>What the routes of the assistant share: JSON answers, the body of a request, paging, the caller and its permissions.</summary>
internal static class AiApi
{
    public const int DefaultSize = 20;
    public const int MaxSize = 100;
    public const int SmallBodyLimit = 100 * 1024;
    public const int BigBodyLimit = 30 * 1024 * 1024;

    public static ContentResult Json(JsonNode? body, int status = 200) => new() { Content = body is null ? "null" : AiJson.Text(body), ContentType = "application/json; charset=utf-8", StatusCode = status };

    public static ContentResult Json(object body, int status = 200) => Json(JsonSerializer.SerializeToNode(body, AiJson.Options), status);

    public static AiError Bad(string message, string? field = null) => new("bad_request", message, 400, field is null ? null : new { field });

    /// <summary>The body as an object: nothing (or a body that is not JSON by its type) is <c>{}</c>; broken JSON is 400 <c>invalid_json</c>; one over the limit 413 <c>too_large</c>.</summary>
    public static async Task<JsonObject> BodyAsync(HttpRequest request, int limit)
    {
        if (request.ContentLength is { } declared && declared > limit) throw new AiError("too_large", "the body is too large", 413);
        if (!request.HasJsonContentType()) return [];
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + read > limit) throw new AiError("too_large", "the body is too large", 413);
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length == 0) return [];
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        }
        catch (JsonException)
        {
            throw new AiError("invalid_json", "the body is not valid JSON", 400);
        }
        return node switch
        {
            JsonObject o => o,
            JsonArray => [],
            _ => throw new AiError("invalid_json", "the body is not valid JSON", 400),
        };
    }

    /// <summary>A whole number of a query value (digits only) from <paramref name="min"/> to <paramref name="max"/>.</summary>
    private static int Whole(string? raw, string name, int min, int max) =>
        raw is { Length: > 0 } && raw.All(char.IsAsciiDigit) && raw.Length <= 9 && int.Parse(raw) is var n && n >= min && n <= max
            ? n
            : throw new AiFieldError($"{name} must be a whole number from {min} to {max}", name);

    /// <summary>The paging of a list: <c>page</c> (1 or more, default 1) and <c>size</c> (1 to 100, default 20).</summary>
    public static (int Page, int Size, AiPaging Paging) Paging(IQueryCollection query)
    {
        string? One(string name) => query.TryGetValue(name, out var v) && v.Count > 0 ? v[0] : null;
        var rawPage = One("page");
        var rawSize = One("size");
        var page = string.IsNullOrEmpty(rawPage) ? 1 : Whole(rawPage, "page", 1, 1_000_000);
        var size = string.IsNullOrEmpty(rawSize) ? DefaultSize : Whole(rawSize, "size", 1, MaxSize);
        return (page, size, new AiPaging((page - 1) * size, size));
    }

    public sealed record AiPaging(int Skip, int Take);

    /// <summary>The page of a list that is already in memory.</summary>
    public static JsonObject PageOf<T>(IReadOnlyList<T> all, AiPaging paging) =>
        new() { ["items"] = JsonSerializer.SerializeToNode(all.Skip(paging.Skip).Take(paging.Take).ToList(), AiJson.Options), ["total"] = all.Count };

    /// <summary>The caller of a request: the signed-in person, else the anonymous administrator of a server that protects nothing (a protected one never gets here without a person: 401).</summary>
    public static AiCaller CallerOf(HttpContext http, QdServerOptions options)
    {
        if (http.GetQdPrincipal() is { } principal) return AiCaller.From(principal);
        if (options.RequireAuthentication) throw new AiError("unauthorized", "sign in required", 401);
        return AiCaller.AnonymousAdministrator();
    }

    /// <summary>Whether the caller holds a permission: a person by their permissions, the anonymous administrator by the server's rule for callers who are not signed in.</summary>
    public static bool Can(HttpContext http, QdServerOptions options, string permission) =>
        http.GetQdPrincipal() is { } principal ? principal.Can(permission) : !options.RequireAuthentication && CliCommandPermissions.AnonymousCan(options, permission);

    public static string Utf8Text(string base64) => Encoding.UTF8.GetString(Convert.FromBase64String(base64));
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using Qodalis.Server.Security;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Mcp;

/// <summary>MCP tool annotations (hints for clients; never relied upon for security).</summary>
public sealed class McpToolAnnotations
{
    /// <summary>The tool does not modify its environment.</summary>
    public bool? ReadOnlyHint { get; init; }

    /// <summary>The tool may perform destructive updates.</summary>
    public bool? DestructiveHint { get; init; }

    /// <summary>Calling the tool repeatedly with the same arguments has no additional effect.</summary>
    public bool? IdempotentHint { get; init; }

    public static readonly McpToolAnnotations ReadOnly = new() { ReadOnlyHint = true };
    public static readonly McpToolAnnotations Destructive = new() { DestructiveHint = true };

    internal JsonObject ToJson()
    {
        var json = new JsonObject();
        if (ReadOnlyHint.HasValue) json["readOnlyHint"] = ReadOnlyHint.Value;
        if (DestructiveHint.HasValue) json["destructiveHint"] = DestructiveHint.Value;
        if (IdempotentHint.HasValue) json["idempotentHint"] = IdempotentHint.Value;
        return json;
    }
}

/// <summary>The caller of an MCP request, passed to tool providers and tool calls.</summary>
public sealed class McpToolContext
{
    public McpToolContext(QdPrincipal? principal, IServiceProvider services, HttpContext? httpContext = null)
    {
        Principal = principal;
        Services = services;
        HttpContext = httpContext;
    }

    /// <summary>The authenticated caller; null when the server has no authentication provider.</summary>
    public QdPrincipal? Principal { get; }

    /// <summary>Request services.</summary>
    public IServiceProvider Services { get; }

    /// <summary>The HTTP request carrying the MCP message, when available.</summary>
    public HttpContext? HttpContext { get; }
}

/// <summary>Result of an MCP tool call: plain text, optional structured content, and the error flag.</summary>
public sealed class McpToolResult
{
    public required string Text { get; init; }

    /// <summary>Returned as <c>structuredContent</c> (must be a JSON object).</summary>
    public JsonObject? Structured { get; init; }

    public bool IsError { get; init; }

    /// <summary>The result as output blocks (a command's outputs), for the assistant; the MCP endpoint sends only <see cref="Text"/> and <see cref="Structured"/>.</summary>
    public IReadOnlyList<CliServerOutput>? Blocks { get; init; }

    public static McpToolResult Ok(string text, JsonObject? structured = null) =>
        new() { Text = text, Structured = structured };

    public static McpToolResult Error(string text) => new() { Text = text, IsError = true };

    /// <summary>A tool error whose structured content is <c>{ error, errorCode? }</c> (plus <paramref name="extra"/>).</summary>
    /// <param name="text">The message.</param>
    /// <param name="errorCode">A stable code, when the failure has one.</param>
    /// <param name="extra">More fields of the structured content.</param>
    public static McpToolResult Error(string text, string? errorCode, JsonObject? extra = null)
    {
        var structured = new JsonObject { ["error"] = text };
        if (errorCode != null) structured["errorCode"] = errorCode;
        if (extra != null)
        {
            foreach (var (key, value) in extra) structured[key] = value?.DeepClone();
        }
        return new McpToolResult { Text = text, IsError = true, Structured = structured };
    }

    internal JsonObject ToJson()
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Text }),
            ["isError"] = IsError,
        };
        if (Structured != null) result["structuredContent"] = Structured.DeepClone();
        return result;
    }
}

/// <summary>An MCP tool contributed by an <see cref="IMcpToolProvider"/>.</summary>
public sealed class McpToolDefinition
{
    /// <summary><c>[a-z0-9_-]</c>, at most 64 characters.</summary>
    public required string Name { get; init; }

    public required string Description { get; init; }

    /// <summary>JSON Schema of the arguments: <c>type: object</c>, <c>additionalProperties: false</c>.</summary>
    public required JsonObject InputSchema { get; init; }

    /// <summary>Permissions checked for <c>tools/list</c> and <c>tools/call</c> (only when the server is protected).</summary>
    public IReadOnlyList<string> RequiredPermissions { get; init; } = [];

    public McpToolAnnotations? Annotations { get; init; }

    /// <summary>
    /// The class of a call, when it depends on more than the annotations (on the arguments, or on the state of the server). Wins over
    /// <see cref="Annotations"/>.
    /// </summary>
    public Func<JsonObject, McpToolContext, CancellationToken, Task<QdToolClass>>? ClassifyAsync { get; init; }

    /// <summary>A dry run of a call as output blocks; it must change nothing. Absent when the tool has none.</summary>
    public Func<JsonObject, McpToolContext, CancellationToken, Task<QdToolPreview>>? PreviewAsync { get; init; }

    /// <summary>
    /// Runs the tool. Arguments were validated against <see cref="InputSchema"/> first. Exceptions become
    /// <c>isError: true</c> results with the message.
    /// </summary>
    public required Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> CallAsync { get; init; }
}

/// <summary>
/// Contributes MCP tools. Providers are asked for their tools on every MCP request, so registrations,
/// enabled features and the caller's permissions are always current. Register with
/// <see cref="McpServiceCollectionExtensions.AddMcpToolProvider{T}"/>.
/// </summary>
public interface IMcpToolProvider
{
    /// <summary>Feature name reported by the <c>server_info</c> tool (e.g. <c>jobs</c>); null for none.</summary>
    string? Feature => null;

    /// <summary>The name reported for the provider by the tool service (its feature, else its type's name).</summary>
    string Name => Feature ?? GetType().Name;

    /// <summary>The provider's tools (empty when its feature is disabled).</summary>
    Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken);
}

/// <summary>Registration of MCP tool providers.</summary>
public static class McpServiceCollectionExtensions
{
    /// <summary>
    /// Registers an MCP tool provider (singleton, constructed through DI). Feature/plugin providers win name
    /// collisions over command tools; between providers the first registered wins.
    /// </summary>
    public static IServiceCollection AddMcpToolProvider<T>(this IServiceCollection services) where T : class, IMcpToolProvider
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpToolProvider, T>());
        return services;
    }

    /// <summary>Registers an MCP tool provider instance.</summary>
    public static IServiceCollection AddMcpToolProvider(this IServiceCollection services, IMcpToolProvider provider)
    {
        services.AddSingleton(provider);
        return services;
    }
}

/// <summary>Helpers to build and validate tool input schemas.</summary>
public static class McpSchema
{
    /// <summary><c>{ type: object, properties, required, additionalProperties: false }</c>.</summary>
    public static JsonObject Object(JsonObject? properties = null, params string[] required) => new()
    {
        ["type"] = "object",
        ["properties"] = properties ?? new JsonObject(),
        ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
        ["additionalProperties"] = false,
    };

    public static JsonObject Property(string type, string? description = null, JsonNode? defaultValue = null)
    {
        var prop = new JsonObject { ["type"] = type };
        if (type == "array") prop["items"] = new JsonObject { ["type"] = "string" };
        if (description != null) prop["description"] = description;
        if (defaultValue != null) prop["default"] = defaultValue;
        return prop;
    }

    /// <summary>The property with the limits of a string (<c>maxLength</c>) or a number (<c>minimum</c>, <c>maximum</c>); <see cref="Validate"/> does not enforce them (a tool such as <c>shell_run</c> clamps); a tool that refuses checks them itself, e.g. with <see cref="CheckLimits"/>.</summary>
    public static JsonObject Limited(JsonObject property, int? maxLength = null, long? minimum = null, long? maximum = null)
    {
        if (maxLength != null) property["maxLength"] = (long)maxLength;
        if (minimum != null) property["minimum"] = minimum;
        if (maximum != null) property["maximum"] = maximum;
        return property;
    }

    /// <summary>The reason (worded as <see cref="Validate"/> words its reasons, with the tool's prefix) when a string is longer than <c>maxLength</c> or a number is outside <c>minimum</c>/<c>maximum</c> in <paramref name="schema"/>; null when all are inside.</summary>
    public static string? CheckLimits(string tool, JsonObject schema, JsonObject args)
    {
        foreach (var (key, value) in args)
        {
            if (value is not JsonValue v || schema["properties"]?[key] is not JsonObject prop) continue;
            string? reason = null;
            if (v.GetValueKind() == JsonValueKind.String && Num(prop["maxLength"]) is { } max && v.GetValue<string>().Length > max)
                reason = $"argument '{key}' must be at most {max} characters";
            else if (v.GetValueKind() == JsonValueKind.Number)
            {
                var d = JsonSerializer.SerializeToElement(v).GetDouble();
                if (Num(prop["minimum"]) is { } lo && d < lo) reason = $"argument '{key}' must be at least {lo}";
                else if (Num(prop["maximum"]) is { } hi && d > hi) reason = $"argument '{key}' must be at most {hi}";
            }
            if (reason != null) return $"Invalid arguments for tool {tool}: {reason}";
        }
        return null;
    }

    private static double? Num(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? JsonSerializer.SerializeToElement(v).GetDouble() : null;

    /// <summary>
    /// Validates <paramref name="args"/> against <paramref name="schema"/> (types <c>string</c>, <c>number</c>,
    /// <c>integer</c>, <c>boolean</c>, <c>array</c> (with <c>items.type</c>), <c>object</c>; unknown properties when
    /// <c>additionalProperties</c> is false; required). Returns the reason when invalid. Null values count as absent.
    /// </summary>
    public static string? Validate(JsonObject schema, JsonObject args)
    {
        var properties = schema["properties"] as JsonObject ?? [];
        var closed = schema["additionalProperties"] is JsonValue ap && ap.GetValueKind() == JsonValueKind.False;
        foreach (var (key, value) in args)
        {
            if (!properties.TryGetPropertyValue(key, out var prop) || prop is not JsonObject propSchema)
            {
                if (closed) return $"unknown argument '{key}'";
                continue;
            }
            if (value == null) continue;
            var reason = CheckType(key, propSchema, value);
            if (reason != null) return reason;
            if (propSchema["enum"] is JsonArray allowed && value is JsonValue v && v.GetValueKind() == JsonValueKind.String
                && !allowed.Any(a => a?.GetValue<string>() == v.GetValue<string>()))
                return $"argument '{key}' must be one of: {string.Join(", ", allowed.Select(a => a?.GetValue<string>()))}";
        }

        foreach (var required in schema["required"] as JsonArray ?? [])
        {
            var key = required?.GetValue<string>();
            if (key == null) continue;
            if (!args.TryGetPropertyValue(key, out var value) || value == null)
                return $"missing required argument '{key}'";
        }
        return null;
    }

    private static string? CheckType(string key, JsonObject propSchema, JsonNode value)
    {
        // A list of types ("type": ["integer", "string"]) accepts a value of any of them
        if (propSchema["type"] is JsonArray types)
        {
            var names = types.Select(t => (t as JsonValue)?.GetValue<string>()).Where(t => t != null && t != "null").ToList();
            if (names.Count == 0) return null;
            string? first = null;
            foreach (var name in names)
            {
                var reason = CheckType(key, new JsonObject { ["type"] = name }, value);
                if (reason == null) return null;
                first ??= reason;
            }
            return $"argument '{key}' must be {string.Join(" or ", names)}";
        }
        var type = (propSchema["type"] as JsonValue)?.GetValue<string>();
        var kind = value.GetValueKind();
        switch (type)
        {
            case "string":
                return kind == JsonValueKind.String ? null : $"argument '{key}' must be a string";
            case "number":
                return kind == JsonValueKind.Number ? null : $"argument '{key}' must be a number";
            case "integer":
                return kind == JsonValueKind.Number && IsInteger(value) ? null : $"argument '{key}' must be an integer";
            case "boolean":
                return kind is JsonValueKind.True or JsonValueKind.False ? null : $"argument '{key}' must be a boolean";
            case "object":
                return value is JsonObject ? null : $"argument '{key}' must be an object";
            case "array":
                if (value is not JsonArray array) return $"argument '{key}' must be an array";
                var itemType = ((propSchema["items"] as JsonObject)?["type"] as JsonValue)?.GetValue<string>();
                if (itemType == "string" && array.Any(i => i?.GetValueKind() != JsonValueKind.String))
                    return $"argument '{key}' must be an array of strings";
                return null;
            default:
                return null;
        }
    }

    private static bool IsInteger(JsonNode value)
    {
        var element = JsonSerializer.SerializeToElement(value);
        return element.TryGetInt64(out _) || (element.TryGetDouble(out var d) && Math.Abs(d % 1) == 0 && !double.IsInfinity(d));
    }

    /// <summary>Reads an optional argument as a string.</summary>
    public static string? GetString(JsonObject args, string key) =>
        args[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>Reads an optional argument as a long.</summary>
    public static long? GetInt64(JsonObject args, string key)
    {
        if (args[key] is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return null;
        var element = JsonSerializer.SerializeToElement(v);
        return element.TryGetInt64(out var l) ? l : (long)element.GetDouble();
    }

    /// <summary>Reads an optional argument as a boolean.</summary>
    public static bool? GetBoolean(JsonObject args, string key) =>
        args[key] is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? v.GetValue<bool>() : null;
}

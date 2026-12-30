using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using Qodalis.Server.Mcp;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tools;

/// <summary>What a tool call does to the server: it reads, changes something, or may destroy something.</summary>
public enum QdToolClass
{
    /// <summary>Changes nothing on the server.</summary>
    Read,

    /// <summary>Changes something (the default of a tool that says nothing).</summary>
    Change,

    /// <summary>Deletes, removes or restarts something, or cannot be undone.</summary>
    Destructive,
}

/// <summary>A tool as a caller may see it.</summary>
/// <param name="Name">The tool name.</param>
/// <param name="Description">What it does.</param>
/// <param name="InputSchema">JSON Schema of the arguments.</param>
/// <param name="RequiredPermissions">The permissions a caller needs on a protected server.</param>
/// <param name="Annotations">The MCP hints, when the tool has any.</param>
/// <param name="Provider">The name of the provider that supplies the tool.</param>
/// <param name="HasPreview">Whether <see cref="IQdTools.PreviewAsync"/> has a dry run for it.</param>
public sealed record QdToolInfo(
    string Name,
    string Description,
    JsonObject InputSchema,
    IReadOnlyList<string> RequiredPermissions,
    McpToolAnnotations? Annotations,
    string Provider,
    bool HasPreview);

/// <summary>A dry run of a tool call: what it would do, as output blocks.</summary>
/// <param name="Blocks">The blocks.</param>
public sealed record QdToolPreview(IReadOnlyList<CliServerOutput> Blocks);

/// <summary>What a tool call may carry besides its arguments.</summary>
public sealed class QdToolCallOptions
{
    /// <summary>Where the call comes from when it is not the caller's own request (the assistant).</summary>
    public QdToolOrigin? Origin { get; init; }

    /// <summary>The HTTP request carrying the call (the MCP endpoint's); null for an in-process call.</summary>
    public HttpContext? HttpContext { get; init; }
}

/// <summary>A tool the caller may not use (or that does not exist).</summary>
public sealed class QdToolNotFoundException(string toolName) : Exception($"Unknown tool: {toolName}")
{
    /// <summary>The name that was asked for.</summary>
    public string ToolName { get; } = toolName;
}

/// <summary>
/// The tools a caller may use, in process: what the MCP endpoint and the assistant list, classify, preview and call. It works with the MCP
/// endpoint switched off. A caller is a <see cref="QdPrincipal"/>, or null: on a server without an authentication provider (and for a
/// caller who is not signed in on an open one) tools are called with no caller, never a made-up one.
/// </summary>
public interface IQdTools
{
    /// <summary>The tools the caller may use (permission-filtered), in provider order.</summary>
    Task<IReadOnlyList<QdToolInfo>> ListAsync(QdPrincipal? caller, bool readOnly = false, CancellationToken cancellationToken = default);

    /// <summary>One tool the caller may use; null when there is none (or it may not be used).</summary>
    Task<QdToolInfo?> GetAsync(QdPrincipal? caller, string name, CancellationToken cancellationToken = default);

    /// <summary>The class of a call: the tool's own classify (it may depend on the arguments), else its annotations.</summary>
    /// <exception cref="QdToolNotFoundException">There is no such tool for this caller.</exception>
    Task<QdToolClass> ClassifyAsync(QdPrincipal? caller, string name, JsonObject args, CancellationToken cancellationToken = default);

    /// <summary>Why the arguments do not fit the tool's schema (the check <see cref="CallAsync"/> makes); null when they do.</summary>
    /// <exception cref="QdToolNotFoundException">There is no such tool for this caller.</exception>
    Task<string?> ValidateAsync(QdPrincipal? caller, string name, JsonObject args, CancellationToken cancellationToken = default);

    /// <summary>A dry run as output blocks; null when the tool has no preview. It never calls the tool.</summary>
    /// <exception cref="QdToolNotFoundException">There is no such tool for this caller.</exception>
    Task<QdToolPreview?> PreviewAsync(QdPrincipal? caller, string name, JsonObject args, CancellationToken cancellationToken = default);

    /// <summary>Runs the tool as the caller; a bad argument or an exception is an error result.</summary>
    /// <exception cref="QdToolNotFoundException">There is no such tool for this caller.</exception>
    Task<McpToolResult> CallAsync(QdPrincipal? caller, string name, JsonObject args, QdToolCallOptions? options = null,
        CancellationToken cancellationToken = default);
}

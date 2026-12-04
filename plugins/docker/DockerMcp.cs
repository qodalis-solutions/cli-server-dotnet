using Qodalis.Cli.Mcp;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>The <c>docker_*</c> MCP tools (contract section 7), added next to this skeleton.</summary>
public sealed class DockerMcpToolProvider(DockerService docker) : IMcpToolProvider
{
    public string? Feature => "docker";

    internal DockerService Docker => docker;

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<McpToolDefinition>>([]);
}

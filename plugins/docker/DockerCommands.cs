using Qodalis.Cli.Abstractions;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>The <c>docker</c> terminal commands (contract section 5): the root, with its sub-commands added next to this skeleton.</summary>
public sealed class DockerCommands : CliCommandProcessor
{
    public override string Command { get; set; } = "docker";
    public override string Description { get; set; } = "Docker: containers, images, stacks, volumes and networks";
    public override string? Module { get; set; } = "docker";
    public override string? Icon { get; set; } = "🐳";
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [DockerPermissions.Read];
}

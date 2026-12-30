using Qodalis.Server.Abstractions;

namespace Qodalis.Server;

/// <summary>
/// Abstract base class for CLI command processors, providing default property implementations.
/// Inherit from this class to create a concrete command processor.
/// </summary>
public abstract class CliCommandProcessor : ICliCommandProcessor
{
    /// <inheritdoc />
    public abstract string Command { get; set; }

    /// <inheritdoc />
    public abstract string Description { get; set; }

    /// <inheritdoc />
    public virtual ICliCommandAuthor Author { get; set; } = DefaultLibraryAuthor.Instance;

    /// <inheritdoc />
    public virtual bool? AllowUnlistedCommands { get; set; }

    /// <inheritdoc />
    public virtual bool? ValueRequired { get; set; }

    /// <inheritdoc />
    public virtual bool? AcceptsRawInput { get; set; }

    /// <inheritdoc />
    public virtual bool? ExposeToMcp { get; set; }

    /// <inheritdoc />
    public virtual bool? ReadOnly { get; set; }

    /// <inheritdoc />
    public virtual bool? Destructive { get; set; }

    /// <inheritdoc />
    public virtual string Version { get; set; } = "1.0.0";

    /// <inheritdoc />
    public virtual IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <inheritdoc />
    public virtual IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; }

    /// <summary>
    /// Permissions required to execute this command when the server is protected
    /// (in addition to <c>commands:execute</c>).
    /// </summary>
    public virtual IEnumerable<string>? RequiredPermissions { get; set; }

    /// <inheritdoc />
    public virtual IEnumerable<string>? Aliases { get; set; }

    /// <inheritdoc />
    public virtual IEnumerable<CliCommandExample>? Examples { get; set; }

    /// <inheritdoc />
    public virtual string? Documentation { get; set; }

    /// <inheritdoc />
    public virtual string? Module { get; set; }

    /// <inheritdoc />
    public virtual string? Icon { get; set; }

    /// <summary>
    /// Handles the command and returns plain text. A processor that implements
    /// <see cref="ICliOutputCommandProcessor"/> need not override it: the text is then the plain text of the
    /// output method's blocks, downgraded to v1 (not interactive: prompts take their default or fail).
    /// </summary>
    public virtual async Task<string> HandleAsync
        (
        CliProcessCommand command,
        CancellationToken cancellationToken = default
        )
    {
        if (this is not ICliOutputCommandProcessor outputProcessor)
            throw new NotImplementedException($"{GetType().Name} implements neither HandleAsync nor HandleOutputAsync.");
        var output = new Abstractions.Output.CliCollectingOutput(1, command);
        await outputProcessor.HandleOutputAsync(command, output, cancellationToken);
        return Abstractions.Output.CliOutputDowngrade.RenderText(output.Blocks);
    }
}

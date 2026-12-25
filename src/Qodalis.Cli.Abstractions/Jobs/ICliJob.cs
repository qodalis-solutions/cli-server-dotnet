using System.Text.Json.Nodes;

namespace Qodalis.Cli.Abstractions.Jobs;

/// <summary>
/// Defines a scheduled background job that can be executed by the CLI job scheduler.
/// </summary>
public interface ICliJob
{
    /// <summary>
    /// Executes the job logic.
    /// </summary>
    /// <param name="context">The execution context providing access to the job logger.</param>
    /// <param name="cancellationToken">A token to cancel the job execution.</param>
    Task ExecuteAsync(ICliJobExecutionContext context, CancellationToken cancellationToken);

    /// <summary>
    /// The parameters a trigger may give the job (the shared parameter list: <c>name</c>, <c>type</c>, <c>default</c>, <c>required</c>, ...), or <c>null</c> when it
    /// takes none. A run starts with the checked values (<see cref="ICliJobExecutionContext.Params"/>); a scheduled or event run gets the defaults.
    /// </summary>
    JsonArray? Params => null;
}

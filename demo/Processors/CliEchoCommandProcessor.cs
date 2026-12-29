using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Demo.Processors;

public class CliEchoCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "echo";
    public override string Description { get; set; } = "Echoes back the input text";

    public override IEnumerable<CliCommandExample>? Examples { get; set; } =
    [
        new("echo hello world", "Prints hello world"),
    ];

    public override string? Documentation { get; set; } =
        "Prints its input back as the server received it. Quoted words keep their spaces: echo \"a  b\" prints a  b.";
    public override bool? ValueRequired { get; set; } = true;

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
    {
        // `echo "a" "b"` prints a b, as the browser's echo does
        return Task.FromResult(QdValueHelpers.GetPositionalText(command));
    }

    /// <summary>Output v2: one text, the positional text (empty when none).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        output.Text(QdValueHelpers.GetPositionalText(command));
        return Task.FromResult(0);
    }
}

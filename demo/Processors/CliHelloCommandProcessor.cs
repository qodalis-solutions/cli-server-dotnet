using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Demo.Processors;

public class CliHelloCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "hello";
    public override bool? AcceptsRawInput { get; set; } = true;
    public override string Description { get; set; } = "Greets the user";

    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor
        {
            Name = "name",
            Aliases = ["-n"],
            Description = "Name to greet",
            Required = false,
            Type = CommandParameterType.String,
            DefaultValue = "World",
        }
    ];

    /// <summary><c>Hello, &lt;name&gt;!</c>: <c>--name</c>, else the positional text, else <c>World</c>.</summary>
    private static string Greeting(CliProcessCommand command)
    {
        var name = command.Args.TryGetValue("name", out var n) ? n.ToString() : QdValueHelpers.GetPositionalText(command) is { Length: > 0 } v ? v : "World";
        return $"Hello, {name}!";
    }

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult(Greeting(command));

    /// <summary>Output v2: one text <c>Hello, &lt;name&gt;!</c>.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        output.Text(Greeting(command));
        return Task.FromResult(0);
    }
}

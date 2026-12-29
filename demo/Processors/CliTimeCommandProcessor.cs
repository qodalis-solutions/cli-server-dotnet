using System.Globalization;
using Qodalis.Server.Abstractions;

namespace Qodalis.Server.Demo.Processors;

public class CliTimeCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "time";
    public override string Description { get; set; } = "Shows the current server date and time";

    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor
        {
            Name = "utc",
            Description = "Show time in UTC",
            Required = false,
            Type = CommandParameterType.Boolean,
        },
        new CliCommandParameterDescriptor
        {
            Name = "format",
            Aliases = ["-f"],
            Description = "Date/time format string",
            Required = false,
            Type = CommandParameterType.String,
            DefaultValue = "yyyy-MM-dd HH:mm:ss",
        }
    ];

    /// <summary><c>UTC: ...</c> with <c>--utc</c>, else <c>Local: ...</c>, in the <c>--format</c> (invariant culture).</summary>
    private static string Now(CliProcessCommand command)
    {
        var useUtc = command.Args.ContainsKey("utc");
        var format = command.Args.TryGetValue("format", out var fmt) ? fmt.ToString() : "yyyy-MM-dd HH:mm:ss";

        var now = useUtc ? DateTime.UtcNow : DateTime.Now;
        var label = useUtc ? "UTC" : "Local";

        return $"{label}: {now.ToString(format, CultureInfo.InvariantCulture)}";
    }

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult(Now(command));

    /// <summary>Output v2: one text, the same as before.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        output.Text(Now(command));
        return Task.FromResult(0);
    }
}

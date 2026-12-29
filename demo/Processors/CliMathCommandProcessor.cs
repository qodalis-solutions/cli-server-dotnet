using System.Globalization;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Output;

namespace Qodalis.Server.Demo.Processors;

public class CliMathCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "math";
    public override string Description { get; set; } = "Performs basic math operations";
    public override bool? AllowUnlistedCommands { get; set; } = false;

    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; } = new ICliCommandProcessor[]
    {
        new CliMathAddProcessor(),
        new CliMathMultiplyProcessor(),
    };

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
    {
        return Task.FromResult("Usage: math add|multiply --a <number> --b <number>");
    }

    /// <summary><c>math</c> alone: the usage as an error (exit 1).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        output.Error("Error: usage: math add|multiply --a <number> --b <number>");
        return Task.FromResult(1);
    }

    /// <summary>
    /// Output v2 of <c>math add</c> and <c>math multiply</c>: one text <c>&lt;a&gt; &lt;op&gt; &lt;b&gt; = &lt;result&gt;</c>,
    /// numbers as JavaScript prints them (<c>2 * 3.5 = 7</c>); a missing or non-numeric <c>--a</c> / <c>--b</c> is an
    /// error (exit 1).
    /// </summary>
    internal static Task<int> WriteResult(CliProcessCommand command, ICliOutput output, string op, Func<double, double, double> fn)
    {
        if (!command.Args.TryGetValue("a", out var aObj) || !command.Args.TryGetValue("b", out var bObj))
        {
            output.Error("Error: --a and --b are required");
            return Task.FromResult(1);
        }
        if (!TryNumber(aObj, out var a) || !TryNumber(bObj, out var b))
        {
            output.Error("Error: --a and --b must be numbers");
            return Task.FromResult(1);
        }
        output.Text($"{CliOutputFormat.JsNumber(a)} {op} {CliOutputFormat.JsNumber(b)} = {CliOutputFormat.JsNumber(fn(a, b))}");
        return Task.FromResult(0);
    }

    private static bool TryNumber(object? value, out double number) =>
        double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out number)
        && !double.IsNaN(number);
}

public class CliMathAddProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "add";
    public override string Description { get; set; } = "Adds two numbers";

    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor { Name = "a", Description = "First number", Required = true, Type = CommandParameterType.Number },
        new CliCommandParameterDescriptor { Name = "b", Description = "Second number", Required = true, Type = CommandParameterType.Number },
    ];

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
    {
        if (!command.Args.TryGetValue("a", out var aObj) || !command.Args.TryGetValue("b", out var bObj))
            return Task.FromResult("Error: --a and --b are required");

        if (!double.TryParse(aObj.ToString(), out var a) || !double.TryParse(bObj.ToString(), out var b))
            return Task.FromResult("Error: --a and --b must be numbers");

        return Task.FromResult($"{a} + {b} = {a + b}");
    }

    /// <summary>Output v2: one text <c>&lt;a&gt; + &lt;b&gt; = &lt;sum&gt;</c>.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        CliMathCommandProcessor.WriteResult(command, output, "+", (a, b) => a + b);
}

public class CliMathMultiplyProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "multiply";
    public override string Description { get; set; } = "Multiplies two numbers";

    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor { Name = "a", Description = "First number", Required = true, Type = CommandParameterType.Number },
        new CliCommandParameterDescriptor { Name = "b", Description = "Second number", Required = true, Type = CommandParameterType.Number },
    ];

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
    {
        if (!command.Args.TryGetValue("a", out var aObj) || !command.Args.TryGetValue("b", out var bObj))
            return Task.FromResult("Error: --a and --b are required");

        if (!double.TryParse(aObj.ToString(), out var a) || !double.TryParse(bObj.ToString(), out var b))
            return Task.FromResult("Error: --a and --b must be numbers");

        return Task.FromResult($"{a} * {b} = {a * b}");
    }

    /// <summary>Output v2: one text <c>&lt;a&gt; * &lt;b&gt; = &lt;product&gt;</c>.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        CliMathCommandProcessor.WriteResult(command, output, "*", (a, b) => a * b);
}

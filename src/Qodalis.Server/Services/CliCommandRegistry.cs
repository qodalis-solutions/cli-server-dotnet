using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions;

namespace Qodalis.Server.Services;

/// <summary>
/// Default implementation of <see cref="ICliCommandRegistry"/> that stores processors in memory
/// and supports lookup with sub-command traversal.
/// </summary>
public class CliCommandRegistry : ICliCommandRegistry
{
    private readonly List<ICliCommandProcessor> _processors = [];
    private readonly ILogger<CliCommandRegistry> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="CliCommandRegistry"/>.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    public CliCommandRegistry(ILogger<CliCommandRegistry> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public IReadOnlyList<ICliCommandProcessor> Processors => _processors;

    /// <inheritdoc />
    public void Register(ICliCommandProcessor processor)
    {
        AssertMarks(processor, [processor.Command]);
        var existingIndex = _processors.FindIndex(
            p => string.Equals(p.Command, processor.Command, StringComparison.OrdinalIgnoreCase));

        if (existingIndex >= 0)
            _processors[existingIndex] = processor;
        else
            _processors.Add(processor);

        _logger.LogDebug("Registered command processor: {Command}", processor.Command);
    }

    /// <summary>A command cannot be both read-only and destructive: refuses the processor (or a sub-command) that is.</summary>
    private static void AssertMarks(ICliCommandProcessor processor, List<string> path)
    {
        if (processor.ReadOnly == true && processor.Destructive == true)
            throw new InvalidOperationException($"a command cannot be both ReadOnly and Destructive: {string.Join(' ', path)}");
        foreach (var child in processor.Processors ?? [])
        {
            if (!string.IsNullOrWhiteSpace(child.Command)) AssertMarks(child, [.. path, child.Command]);
        }
    }

    /// <inheritdoc />
    public ICliCommandProcessor? FindProcessor(string command, IEnumerable<string>? chainCommands = null)
    {
        // A command name wins over another command's alias
        var processor = CliCommandNames.Find(_processors, command);

        if (processor == null || chainCommands == null)
            return processor;

        foreach (var sub in chainCommands)
        {
            var child = CliCommandNames.Find(processor.Processors, sub);

            if (child == null) break;
            processor = child;
        }

        return processor;
    }
}

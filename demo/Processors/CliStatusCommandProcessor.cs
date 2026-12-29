using System.Diagnostics;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;

namespace Qodalis.Server.Demo.Processors;

public class CliStatusCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "status";
    public override string Description { get; set; } = "Shows server status information";

    public override IEnumerable<CliCommandExample>? Examples { get; set; } =
    [
        new("status", "Uptime, version and state of the server"),
    ];

    public override string? Documentation { get; set; } =
        "Shows how long the server has been running, its version and its current state.";

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
    {
        var status = $"Server: Running\nUptime: {Environment.TickCount64 / 1000}s\nOS: {Environment.OSVersion}\n.NET: {Environment.Version}";
        return Task.FromResult(status);
    }

    /// <summary>The process uptime in whole milliseconds.</summary>
    private static double ProcessUptimeMs()
    {
        using var process = Process.GetCurrentProcess();
        return Math.Max(0, Math.Floor((DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds));
    }

    /// <summary>Output v2: a key-value Server (status Running), Uptime (duration, ms of the process), OS, .NET.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Server", CliTyped.Status("Running", new() { ["Running"] = CliTones.Success })),
            new("Uptime", CliTyped.Duration(ProcessUptimeMs())),
            new("OS", Environment.OSVersion.ToString()),
            new(".NET", Environment.Version.ToString()),
        });
        return Task.FromResult(0);
    }
}

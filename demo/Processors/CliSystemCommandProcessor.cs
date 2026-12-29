using System.Globalization;
using System.Runtime.InteropServices;
using Qodalis.Server.Abstractions;

namespace Qodalis.Server.Demo.Processors;

public class CliSystemCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    private static readonly DateTime StartTime = DateTime.UtcNow;

    public override string Command { get; set; } = "system";
    public override string Description { get; set; } = "Shows server system information";

    public override IEnumerable<CliCommandExample>? Examples { get; set; } =
    [
        new("system", "Operating system, CPU and memory of the server"),
    ];

    public override string? Documentation { get; set; } =
        "Shows the operating system, CPU, memory and runtime of the machine the server runs on.";

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
    {
        var uptime = DateTime.UtcNow - StartTime;
        var totalMem = (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024.0 / 1024.0 / 1024.0).ToString("F1", CultureInfo.InvariantCulture);

        var lines = new[]
        {
            $"Hostname:      {Environment.MachineName}",
            $"OS:            {RuntimeInformation.OSDescription}",
            $"Architecture:  {RuntimeInformation.OSArchitecture}",
            $"CPU Cores:     {Environment.ProcessorCount}",
            $".NET:          {RuntimeInformation.FrameworkDescription}",
            $"Memory:        {totalMem} GB total",
            $"Server Uptime: {(int)uptime.TotalHours}h {uptime.Minutes}m {uptime.Seconds}s",
        };

        return Task.FromResult(string.Join("\n", lines));
    }

    /// <summary>
    /// Output v2: a key-value Hostname, OS, Architecture (lowercase, as Node's <c>os.arch()</c>: <c>arm64</c>,
    /// <c>x64</c>), CPU cores (number), Memory free and Memory total (bytes), .NET, Server uptime (duration, ms since
    /// the processor loaded). The memory is what the garbage collector saw at its last collection: the total
    /// available to the process and that total less the machine's memory load (no free value before a first
    /// collection).
    /// </summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var memory = GC.GetGCMemoryInfo();
        var total = memory.TotalAvailableMemoryBytes;
        long? free = memory.Index > 0 ? Math.Max(0, total - memory.MemoryLoadBytes) : null;
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Hostname", Environment.MachineName),
            new("OS", RuntimeInformation.OSDescription),
            new("Architecture", RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()),
            new("CPU cores", CliTyped.Number(Environment.ProcessorCount)),
            new("Memory free", CliTyped.Bytes(free)),
            new("Memory total", CliTyped.Bytes(total)),
            new(".NET", RuntimeInformation.FrameworkDescription),
            new("Server uptime", CliTyped.Duration(Math.Floor((DateTime.UtcNow - StartTime).TotalMilliseconds))),
        });
        return Task.FromResult(0);
    }
}

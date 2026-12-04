using Microsoft.Extensions.Logging;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>
/// All the logic of the Docker plugin (cli-server-node's service.ts): hosts, the hide / protect / read-only rules,
/// container references and the shapes of the contract. The REST routes, the terminal commands, the exec socket and
/// the MCP tools all call it, so the rules hold for each of them. The operations of the service are added next to
/// this skeleton (the hosts and the clock are here).
/// </summary>
public sealed class DockerService
{
    private readonly Func<DateTimeOffset> _now;

    public DockerService(DockerPluginOptions options, IServiceProvider services, ILogger? logger = null)
    {
        Options = options;
        Services = services;
        Logger = logger;
        _now = options.Now ?? (() => DateTimeOffset.UtcNow);
        Hosts = new DockerHosts(() => options.Settings(), logger, options.EngineFactory);
    }

    public DockerPluginOptions Options { get; }
    public IServiceProvider Services { get; }
    public ILogger? Logger { get; }

    /// <summary>The configured hosts and their connections.</summary>
    public DockerHosts Hosts { get; }

    /// <summary>The service's clock (tests fix it).</summary>
    public DateTimeOffset Clock => _now();

    public DockerSettings Settings => Options.Settings();

    public bool ReadOnly => Settings.ReadOnly;

    public TimeSpan StatsGap => Options.StatsGap ?? TimeSpan.FromSeconds(1);
}

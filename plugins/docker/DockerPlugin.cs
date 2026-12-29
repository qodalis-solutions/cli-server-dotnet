using Qodalis.Server.Abstractions.Config;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Docker.DockerPluginEntry), Id = "docker")]

namespace Qodalis.Server.Plugin.Docker;

/// <summary>
/// The entry point of the Docker plugin (<c>qd.AddPlugin&lt;DockerPluginEntry&gt;(new { endpoint = "unix:///var/run/docker.sock" })</c>,
/// or installed from the Plugin store): containers, images, compose stacks, volumes and networks of Docker hosts (the
/// Engine API), in the Console's Docker page, the terminal (<c>docker</c>), over MCP and at <c>/api/v1/qd/docker</c>,
/// with an interactive exec WebSocket. The settings (config provider <c>docker</c>) are read on every call; without an
/// <c>endpoint</c> the plugin is <c>needs-configuration</c> and serves no host: the socket is root-equivalent, so the
/// host says which one to use.
/// </summary>
public sealed class DockerPluginEntry : IQdPluginEntry
{
    /// <summary>Its settings (code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<Qodalis.Server.Abstractions.Config.QdConfigSettingDefinition> Settings => DockerSettingsReader.Definitions;

    public void Register(QdPluginContext context)
    {
        var settings = context.Settings(new QdPluginSettingsOptions
        {
            Title = "Docker", Description = "The Docker hosts the plugin manages", Settings = [.. Settings],
        });
        context.Builder.AddDocker(o =>
        {
            o.Settings = () => DockerSettingsReader.Read(key => settings.GetValue("settings", key));
            o.DataDir = context.DataDir;
            o.ServerDataDir = context.ServerDataDir;
        });
    }
}

/// <summary>The Docker plugin's options (<c>qd.AddDocker(o =&gt; …)</c>).</summary>
public sealed class DockerPluginOptions
{
    /// <summary>The settings, read on every call (default: none, so no host).</summary>
    public Func<DockerSettings> Settings { get; set; } = () => new DockerSettings();

    /// <summary>The clock (default: the system clock; tests fix it).</summary>
    public Func<DateTimeOffset>? Now { get; set; }

    /// <summary>The ids of operations (default: GUIDs; tests count).</summary>
    public Func<string>? NewId { get; set; }

    /// <summary>The six hex digits of the temporary names of a recreate (<c>&lt;name&gt;-next-&lt;hex&gt;</c>, <c>&lt;name&gt;-old-&lt;hex&gt;</c>; default: three random bytes; tests fix them).</summary>
    public Func<string>? Suffix { get; set; }

    /// <summary>How often a command following an operation re-reads its progress (default 150 ms; 0 = never, so transcripts do not depend on timing).</summary>
    public int ProgressTickMs { get; set; } = 150;

    /// <summary>The pause between the two stats samples (default 1 s; tests use zero).</summary>
    public TimeSpan? StatsGap { get; set; }

    /// <summary>Start the stats sampler with the server (default true; tests turn it off and call <see cref="DockerService.SampleTickAsync"/>).</summary>
    public bool Sampler { get; set; } = true;

    /// <summary>A pull that receives nothing for this long fails (default 120 s).</summary>
    public TimeSpan? PullSilence { get; set; }

    /// <summary>Tests: the time limit of compose <c>up</c> (default: the <c>composeTimeoutSeconds</c> setting) and <c>down</c> (default 120 s).</summary>
    public TimeSpan? ComposeTimeout { get; set; }

    public TimeSpan? ComposeDownTimeout { get; set; }

    /// <summary>The server's environment variables as the compose CLI may be given them (default: the process's; tests give each server its own).</summary>
    public Func<string, string?>? Environment { get; set; }

    /// <summary>The plugin's own data folder (<c>context.DataDir</c>, <c>&lt;dataDir&gt;/plugin-data/docker</c>): the private compose files live under <c>tmp/</c> there (default <c>&lt;temp&gt;/qd-docker</c>).</summary>
    public string? DataDir { get; set; }

    /// <summary>The server's data folder (<c>context.ServerDataDir</c>): a <c>bindMounts</c> entry that covers it is ignored and logged.</summary>
    public string? ServerDataDir { get; set; }

    /// <summary>Opens the connection to a host (default: <see cref="DockerEngine"/>; tests may fake it).</summary>
    public Func<string, DockerHostConfig, TimeSpan, IDockerEngine>? EngineFactory { get; set; }
}

/// <summary>When the server starts: the events socket personalises <c>docker:operation</c> per socket and the stats sampler starts; when it stops, the sampler stops and the compose processes are killed.</summary>
internal sealed class DockerStartup(DockerService docker, Qodalis.Server.Services.IQdEventSocketManager? sockets) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        sockets?.SetPersonalizer(DockerService.OperationEvent, docker.PersonalizeOperationEvent);
        docker.Hosts.ListInHealth();
        if (docker.Options.Sampler) docker.StartSampler();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        docker.Hosts.ClearHealth();
        docker.Dispose();
        return Task.CompletedTask;
    }
}

/// <summary>The Qodalis Console's Docker page (<c>@qodalis/console-module-docker</c>) with its card on the Overview.</summary>
public static class DockerConsolePage
{
    public static readonly QdConsoleModule Module = new()
    {
        Id = "docker",
        Title = "Docker",
        Icon = "🐳",
        Group = "operations",
        Order = 20,
        Permission = DockerPermissions.Read,
        Widgets = ["overview"],
    };
}

/// <summary>Registers the Docker plugin.</summary>
public static class QdBuilderDockerExtensions
{
    /// <summary>
    /// Adds the Docker plugin: the <c>docker</c> commands, the API at <c>/api/v1/qd/docker</c>, the MCP tools, the exec
    /// socket and the Console's Docker page when the package carries its build. Once per builder.
    /// </summary>
    public static QdBuilder AddDocker(this QdBuilder builder, Action<DockerPluginOptions>? configure = null)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(DockerService))) return builder;
        var options = new DockerPluginOptions();
        configure?.Invoke(options);

        var assembly = typeof(DockerService).Assembly;
        builder.AddInstalledPlugin(assembly);
        builder.AddEventsOnce(DockerEvents.Source, DockerEvents.Declare);
        builder.AddPermissionsOnce("docker", p => p.Group("Docker")
            .Add(DockerPermissions.Read, "See Docker containers, images, stacks, volumes, networks, logs and stats")
            .Add(DockerPermissions.Manage, "Start, stop and restart containers and stacks, pull images")
            .Add(DockerPermissions.Exec, "Run commands inside containers")
            .Add(DockerPermissions.Admin, "Remove containers and images, prune, create and remove volumes and networks"));
        builder.AddRoutePermission(DockerController.Prefix, DockerPermissions.Read, DockerPermissions.Manage);
        builder.AddRoutePermission($"{DockerController.Prefix}/exec", DockerPermissions.Exec, DockerPermissions.Exec);
        builder.AddRoutePermission($"{DockerController.Prefix}/admin", DockerPermissions.Admin, DockerPermissions.Admin);

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(sp => new DockerService(options, sp, sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Docker")));
        // The flow step docker.container, collected by the flows plugin when it is mounted (this plugin does not reference it)
        builder.Services.AddSingleton<Qodalis.Server.Abstractions.Flows.IFlowStepProvider>(sp => new DockerFlowSteps(() => sp.GetRequiredService<DockerService>()));
        builder.AddProcessor<DockerCommands>();
        // The lists the settings forms pick from. docker.hosts: the hosts that are set up (the endpoint is shown, never a certificate path); docker.containers: the
        // containers of a host (param host), stopped ones too, without the hidden ones; a host that is unknown or unreachable is an empty list, not an error
        builder.AddChoiceProvider("docker.hosts", request =>
        {
            if (builder.RuntimeServices?.GetService<DockerService>() is not { } docker) return Task.FromResult<IReadOnlyList<QdConfigChoice>>([]);
            IReadOnlyList<QdConfigChoice> list = [.. docker.Hosts.Configs()
                .OrderBy(h => h.Key == DockerService.LocalHost ? 0 : 1).ThenBy(h => h.Key, StringComparer.Ordinal)
                .Select(h => new QdConfigChoice { Value = h.Key, Description = h.Value.Endpoint, Badge = h.Key == DockerService.LocalHost ? "default" : null })];
            return Task.FromResult(list);
        }, new QdChoiceProviderOptions { Permission = [DockerPermissions.Read, "config:read"], Replace = true });
        builder.AddChoiceProvider("docker.containers", async request =>
        {
            if (builder.RuntimeServices?.GetService<DockerService>() is not { } docker) return [];
            try
            {
                var host = request.Params.TryGetValue("host", out var h) && !string.IsNullOrWhiteSpace(h) ? h : null;
                var containers = await docker.ListContainersAsync(host);
                return containers.Containers.Select(c => new QdConfigChoice
                {
                    Value = c.Name.TrimStart('/'),
                    Description = string.IsNullOrEmpty(c.Image) ? c.State : $"{c.Image} · {c.State}",
                }).ToList();
            }
            catch (Exception)
            {
                return [];
            }
        }, new QdChoiceProviderOptions { Permission = [DockerPermissions.Read], Replace = true });
        builder.AddSocket(DockerExecSocket.Endpoint);
        builder.Services.AddMcpToolProvider<DockerMcpToolProvider>();
        // only docker:admin sees the log and message of a compose operation in the docker:operation event; stopping the server kills the compose processes
        builder.Services.AddHostedService(sp => new Qodalis.Server.Cache.QdLocalCacheRegistrar(sp.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>(), [sp.GetRequiredService<DockerService>().FolderChecksRegistration()]));
        builder.Services.AddHostedService(sp => new DockerStartup(sp.GetRequiredService<DockerService>(), sp.GetService<Qodalis.Server.Services.IQdEventSocketManager>()));
        builder.AddApplicationPart(assembly);
        // The Console's Docker page, when the package carries its build
        builder.AddConsoleModule(DockerConsolePage.Module, assembly);
        return builder;
    }
}

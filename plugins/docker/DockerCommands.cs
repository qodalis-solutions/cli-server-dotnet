using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Docker.DockerCommandSupport;

namespace Qodalis.Server.Plugin.Docker;

/// <summary>
/// The <c>docker</c> terminal commands, output v2 (typed tables with status tones, key-value panels, progress; errors
/// are one <c>Error: &lt;text&gt;</c> line, exit 1), as server-node's <c>commands.ts</c>. They call the same service as
/// the routes, so hide, protect, read-only and the sign-in rule hold for them too. This is the root: the hosts, the
/// default host's engine and the sub-commands.
/// </summary>
public sealed class DockerCommands : DockerProcessor
{
    /// <summary>The WebSocket of interactive exec sessions (the <c>session</c> block of <c>docker exec</c>).</summary>
    public const string ExecSocketPath = "/ws/v1/qd/docker/exec";

    public DockerCommands(DockerService service) : base(service, "docker", "Docker containers, images, stacks, volumes and networks")
    {
        Module = "docker";
        Icon = "🐳";
        RequiredPermissions = [DockerPermissions.Read];
        Documentation =
            "Manages the Docker hosts of the server through the Docker Engine API. Every command takes --host <name> (default local) and, where it prints data, --json. " +
            "Containers can be hidden or protected and the plugin can be read-only (settings of the docker plugin).";
        Processors =
        [
            new HostsProcessor(service),
            new PsProcessor(service),
            new InspectProcessor(service),
            new LogsProcessor(service),
            new StatsProcessor(service),
            .. DockerService.ContainerActions.Select(a => new ActionProcessor(service, a)),
            new RmProcessor(service),
            new ExecProcessor(service),
            new RunProcessor(service),
            new CreateContainerProcessor(service),
            new UpdateProcessor(service),
            new ImagesProcessor(service),
            new PullProcessor(service),
            new RmiProcessor(service),
            new StacksProcessor(service),
            new VolumesProcessor(service),
            new NetworksProcessor(service),
            new RegistriesProcessor(service),
            new LoginProcessor(service),
            new LogoutProcessor(service),
            new SystemProcessor(service),
        ];
    }

    /// <summary>
    /// Output v2: a heading <c>Docker</c>; the hosts as <c>docker hosts</c>; for the default host a key-value Engine,
    /// Containers (<c>&lt;running&gt; running of &lt;total&gt;</c>), Images, Mode when it answers; then a table of the
    /// sub-commands (Command (code), Description; a row opens the sub-command that needs no value).
    /// </summary>
    protected override bool NeedsHost => false;

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        output.Heading("Docker", icon: "server");
        var hosts = await Service.ListHostsAsync(ct);
        if (hosts.Hosts.Count == 0)
        {
            output.Warning("No Docker host is configured: set endpoint in the docker settings.");
        }
        else
        {
            HostsProcessor.WriteHosts(output, hosts.Hosts);
            var local = hosts.Hosts.FirstOrDefault(h => h.Default);
            if (local is { Reachable: true })
            {
                var info = await Service.InfoAsync(local.Name, ct);
                output.KeyValue(new List<KeyValuePair<string, object?>>
                {
                    new("Engine", info.Version),
                    new("Containers", $"{info.Containers.Running} running of {info.Containers.Total}"),
                    new("Images", CliTyped.Number(info.Images)),
                    new("Mode", hosts.ReadOnly ? "read only" : "read-write"),
                });
            }
        }
        WriteSubCommands(output, "docker", "Commands", Processors!);
        return 0;
    }

    /// <summary><c>docker &lt;group&gt;</c> run alone: a heading and the sub-commands.</summary>
    internal static void WriteSubCommands(ICliOutput output, string path, string description, IEnumerable<ICliCommandProcessor> processors)
    {
        var list = processors.ToList();
        output.Heading(description, icon: "server");
        output.Table(list.Select(p => new object?[] { p.Command, p.Description }).ToList(),
            [Col.Code("Command"), Col.Text("Description")],
            new CliTableOptions { RowCommand = row => list.First(p => p.Command == (string)((object?[])row)[0]!).ValueRequired == true ? null : $"{path} {((object?[])row)[0]}" });
    }
}

/// <summary>The base of the docker processors: the sign-in rule, then the body, and any error is the <c>Error:</c> line.</summary>
public abstract class DockerProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    protected DockerProcessor(DockerService service, string command, string description, IEnumerable<ICliCommandParameterDescriptor>? parameters = null)
    {
        Service = service;
        Command = command;
        Description = description;
        Parameters = parameters ?? [HostParam()];
    }

    protected DockerService Service { get; }

    public override string Command { get; set; }
    public override string Description { get; set; }

    protected DockerCaller Caller => CallerOf(Service);

    /// <summary>The command's body; it runs after the sign-in rule.</summary>
    protected abstract Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct);

    /// <summary>Whether the command needs a configured host (the root page does not: it says that none is).</summary>
    protected virtual bool NeedsHost => true;

    public virtual Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        GuardedAsync(output, () =>
        {
            Service.AssertCaller(Caller);
            if (NeedsHost) Service.AssertConfigured();
            return RunAsync(command, output, cancellationToken);
        });

    /// <summary>Runs a body, turning any error into the <c>Error:</c> line (the framework writes the one error of a prompt or a session nobody can answer).</summary>
    protected static async Task<int> GuardedAsync(ICliOutput output, Func<Task<int>> body)
    {
        try
        {
            return await body();
        }
        catch (Exception ex) when (ex is CliPromptUnavailableException or QdSessionUnavailableException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(output, ex.Message);
        }
    }

    /// <summary>Asks <paramref name="question"/> (flag <c>--yes</c>, <c>-y</c>); false when declined.</summary>
    protected static async Task<bool> ConfirmedAsync(CliProcessCommand command, ICliOutput output, string question)
    {
        if (Flag(command, "y")) return true;
        return await output.ConfirmAsync(question, flag: "yes");
    }

    protected static string? First(CliProcessCommand command) => QdValueHelpers.GetPositionals(command).FirstOrDefault();

    protected static IReadOnlyList<string> Positionals(CliProcessCommand command) => QdValueHelpers.GetPositionals(command);

    /// <summary>Takes a positional value (required: the command cannot run without one).</summary>
    protected void TakesValue()
    {
        AcceptsRawInput = true;
        ValueRequired = true;
    }
}

internal sealed class HostsProcessor(DockerService service) : DockerProcessor(service, "hosts", "Lists the Docker hosts and whether they answer", [JsonParam()])
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    internal static void WriteHosts(ICliOutput output, List<DockerHostInfo> hosts)
    {
        output.Table(hosts.Select(h => new object?[] { h.Name, h.Endpoint, h.Reachable ? "reachable" : "unreachable", h.Version ?? "", h.Containers }).ToList(),
            [Col.Text("Name"), Col.Text("Endpoint"), Col.Status("State", HostStateTones), Col.Text("Version"), Col.Number("Containers")]);
        foreach (var h in hosts.Where(x => !x.Reachable && !string.IsNullOrEmpty(x.Error))) output.Warning($"{h.Name}: {h.Error}");
    }

    /// <summary>Output v2: a table Name, Endpoint, State (status), Version, Containers (number); a warning line per unreachable host. <c>--json</c>: the route's answer.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var result = await Service.ListHostsAsync(ct);
        if (Flag(command, "json")) return PrintJson(output, result);
        WriteHosts(output, result.Hosts);
        return 0;
    }
}

internal sealed class SystemProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public SystemProcessor(DockerService service) : base(service, "system", "The Docker engine: info, disk usage, events")
    {
        Processors = [new SystemInfoProcessor(service), new SystemDfProcessor(service), new SystemEventsProcessor(service)];
    }

    /// <summary>Output v2: a heading and a table of the sub-commands (Command (code), Description).</summary>
    public override Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        DockerCommands.WriteSubCommands(output, "docker system", Description, Processors!);
        return Task.FromResult(0);
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct) => Task.FromResult(0);
}

internal sealed class SystemInfoProcessor(DockerService service) : DockerProcessor(service, "info", "Shows the Docker engine", [HostParam(), JsonParam()])
{
    /// <summary>Output v2: a key-value Host, Engine, API version, OS, Kernel, Architecture, CPUs (number), Memory (bytes), Name, Storage driver, Root directory, Containers, Images (number).</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var i = await Service.InfoAsync(HostOf(command), ct);
        if (Flag(command, "json")) return PrintJson(output, i);
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Host", i.Host), new("Engine", i.Version), new("API version", i.ApiVersion), new("OS", i.Os), new("Kernel", i.Kernel),
            new("Architecture", i.Arch), new("CPUs", CliTyped.Number(i.Cpus)), new("Memory", new CliTyped(i.MemoryBytes, CliColumnTypes.Bytes)),
            new("Name", i.Name), new("Storage driver", i.StorageDriver), new("Root directory", i.RootDir),
            new("Containers", $"{i.Containers.Running} running, {i.Containers.Paused} paused, {i.Containers.Stopped} stopped"),
            new("Images", CliTyped.Number(i.Images)),
        });
        return 0;
    }
}

internal sealed class SystemDfProcessor(DockerService service) : DockerProcessor(service, "df", "Shows the disk usage of Docker and what can be reclaimed", [HostParam(), JsonParam()])
{
    /// <summary>Output v2: a table Type (Images, Containers, Volumes, Build cache), Count (number), Size (bytes), Reclaimable (bytes).</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var d = await Service.DfAsync(HostOf(command), ct);
        if (Flag(command, "json")) return PrintJson(output, d);
        (string, DfUsage)[] usage = [("Images", d.Images), ("Containers", d.Containers), ("Volumes", d.Volumes), ("Build cache", d.BuildCache)];
        output.Table(usage.Select(u => new object?[] { u.Item1, u.Item2.Count, u.Item2.SizeBytes, u.Item2.ReclaimableBytes }).ToList(),
            [Col.Text("Type"), Col.Number("Count"), Col.Bytes("Size"), Col.Bytes("Reclaimable")]);
        return 0;
    }
}

internal sealed class SystemEventsProcessor : DockerProcessor
{
    public SystemEventsProcessor(DockerService service) : base(service, "events", "Shows the recent Docker events (--follow keeps streaming)")
    {
        Parameters =
        [
            HostParam(),
            Param("since", "How far back: 30s, 10m, 1h, 1d (default 1h, at most 1d)", CommandParameterType.String, null, "1h"),
            Param("follow", "Keep streaming new events until stopped", CommandParameterType.Boolean, ["f"]),
            JsonParam(),
        ];
    }

    private static readonly CliColumn[] Columns = [Col.DateTime("Time"), Col.Text("Type"), Col.Text("Action"), Col.Text("Name")];

    private static List<object?[]> Rows(IEnumerable<DockerEvent> events) =>
        events.Select(e => new object?[] { e.Time, e.Type, e.Action, e.Name.Length > 0 ? e.Name : e.Id[..Math.Min(12, e.Id.Length)] }).ToList();

    /// <summary>Output v2: a table Time (datetime), Type, Action, Name (the name, else the short id), newest first; <c>--follow</c> then streams a table per batch (oldest first) until aborted.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        double seconds = 3600;
        if (Arg(command, "since") is not null)
        {
            var parsed = Since(command, Service.Clock);
            if (parsed.Error != null) return Fail(output, parsed.Error);
            seconds = parsed.Seconds ?? 3600;
        }
        var result = await Service.EventsAsync(HostOf(command), (int)Math.Clamp(seconds, int.MinValue, int.MaxValue), 200, ct);
        if (Flag(command, "json")) return PrintJson(output, result);
        if (result.Events.Count == 0) output.Info("No events.");
        else output.Table(Rows(result.Events), Columns);
        if (!Flag(command, "follow", "f")) return 0;
        if (command.Interactive != true) return Fail(output, "--follow needs a streaming terminal");
        try
        {
            await Service.FollowEventsAsync(HostOf(command), 1, events => output.Table(Rows(events), Columns), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        return 0;
    }
}

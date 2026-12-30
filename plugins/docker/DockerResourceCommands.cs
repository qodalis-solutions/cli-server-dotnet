using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Docker.DockerCommandSupport;

namespace Qodalis.Server.Plugin.Docker;

// images, pull, rmi, stacks, volumes and networks (server-node's commands.ts).

internal static class DockerOperations
{
    /// <summary>Follows an operation (pull): one progress block whose label shows the bytes; the final label says the result.</summary>
    public static async Task<int> FollowAsync(DockerService service, DockerOperation start, ICliOutput output, string running, string done, string failed, CancellationToken ct)
    {
        var progress = output.Progress(running);
        var last = "";
        var waiting = service.WaitOperationAsync(start.Id);
        var tickMs = service.ProgressTickMs;
        while (tickMs > 0 && await Task.WhenAny(waiting, Task.Delay(tickMs, ct)) != waiting)
        {
            try
            {
                var op = service.Operation(start.Id, DockerCommandSupport.CallerOf(service)).Operation;
                var label = op.Progress != null && (op.Kind == "pull" || op.Kind.StartsWith("container-", StringComparison.Ordinal))
                    ? $"{running}: {FormatBytes(op.Progress.Current)} / {FormatBytes(op.Progress.Total)}"
                    : !string.IsNullOrEmpty(op.Message) ? $"{running}: {op.Message}" : running;
                if (label != last)
                {
                    last = label;
                    progress.Update(0, label);
                }
            }
            catch (DockerEngineException)
            {
                // the operation is gone
            }
        }
        var final = await waiting;
        if (final.State == "failed")
        {
            progress.Fail(failed);
            output.Error($"Error: {final.Error}");
            return 1;
        }
        progress.Done(done);
        return 0;
    }
}

internal sealed class ImagesPruneProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public ImagesPruneProcessor(DockerService service) : base(service, "prune", "Removes dangling images (--all: every unused image)",
        [HostParam(), Param("all", "Every unused image, not only dangling ones", CommandParameterType.Boolean, ["a"]), YesParam()])
    {
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a confirm <c>Remove dangling images?</c> / <c>Remove every unused image?</c>; declined: info <c>Nothing removed.</c>; a success <c>Removed &lt;n&gt; item(s), reclaimed &lt;size&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var all = Flag(command, "all", "a");
        Service.AssertWritable();
        if (!await ConfirmedAsync(command, output, all ? "Remove every unused image?" : "Remove dangling images?"))
        {
            output.Info("Nothing removed.");
            return 0;
        }
        var r = await Service.PruneImagesAsync(HostOf(command), all, Caller, ct);
        output.Success($"Removed {r.Removed.Count} item(s), reclaimed {FormatBytes(r.ReclaimedBytes)}");
        return 0;
    }
}

internal sealed class ImagesProcessor : DockerProcessor
{
    public ImagesProcessor(DockerService service) : base(service, "images", "Lists images (images prune removes unused ones)", [HostParam(), JsonParam()])
    {
        Processors = [new ImagesPruneProcessor(service)];
    }

    /// <summary>Output v2: a table Image (tags, <c>&lt;none&gt;</c> for a dangling image), ID (code), Size (bytes), Created (datetime), Used by (number).</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var result = await Service.ImagesAsync(HostOf(command), ct);
        if (Flag(command, "json")) return PrintJson(output, result);
        if (result.Images.Count == 0)
        {
            output.Info("No images.");
            return 0;
        }
        output.Table(result.Images.Select(i => new object?[] { i.Tags.Count > 0 ? Names(i.Tags) : "<none>", i.ShortId, i.SizeBytes, i.CreatedAt, i.Containers }).ToList(),
            [Col.Text("Image"), Col.Code("ID"), Col.Bytes("Size"), Col.DateTime("Created"), Col.Number("Used by")]);
        return 0;
    }
}

internal sealed class PullProcessor : DockerProcessor
{
    public PullProcessor(DockerService service) : base(service, "pull", "Pulls an image")
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Manage];
        Examples = [new("docker pull busybox:musl")];
    }

    /// <summary>Output v2: a progress <c>Pulling &lt;image&gt;</c> (label with the bytes while running), final label <c>Pulled &lt;image&gt;</c>; a failed pull: the progress fails and an error <c>Error: &lt;message&gt;</c>, exit 1.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } image) return Fail(output, "name an image: docker pull <image>");
        var op = await Service.PullAsync(HostOf(command), JsonValue.Create(image), Caller);
        var reference = op.Title.StartsWith("Pull ", StringComparison.Ordinal) ? op.Title["Pull ".Length..] : op.Title;
        return await DockerOperations.FollowAsync(Service, op, output, $"Pulling {reference}", $"Pulled {reference}", $"Could not pull {reference}", ct);
    }
}

internal sealed class RmiProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public RmiProcessor(DockerService service) : base(service, "rmi", "Removes one or more images", [HostParam(), ForceParam("Remove an image that containers use"), YesParam()])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a confirm <c>Remove image(s) &lt;refs&gt;?</c>; declined: info <c>Not removed.</c>; a line per image: success <c>&lt;ref&gt;: removed</c>, or error <c>Error: &lt;ref&gt;: &lt;message&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var refs = Positionals(command);
        if (refs.Count == 0) return Fail(output, "name an image: docker rmi <image...>");
        Service.AssertWritable();
        if (!await ConfirmedAsync(command, output, $"Remove {(refs.Count == 1 ? "image" : "images")} {Names(refs)}?"))
        {
            output.Info("Not removed.");
            return 0;
        }
        var caller = Caller;
        return await DockerTables.EachAsync(refs, output, async reference =>
        {
            await Service.RemoveImageAsync(HostOf(command), reference, Flag(command, "force"), caller, ct);
            return $"{reference}: removed";
        });
    }
}

// ---- stacks ------------------------------------------------------------------------------------------------------

internal sealed class StacksShowProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public StacksShowProcessor(DockerService service) : base(service, "show", "Shows the containers of a stack and its compose file", [HostParam(), JsonParam()]) => TakesValue();

    /// <summary>Output v2: a heading <c>Stack &lt;name&gt; (&lt;state&gt;)</c>, the container table (as <c>docker ps</c>, without Stack), then the compose file as a code block (yaml, title its path) when it can be read.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } name) return Fail(output, "name a stack: docker stacks show <name>");
        var result = await Service.StackAsync(HostOf(command), name, ct);
        if (Flag(command, "json")) return PrintJson(output, result);
        output.Heading($"Stack {result.Stack.Name} ({result.Stack.State})", icon: "server");
        DockerTables.WriteContainers(output, result.Containers, false);
        if (result.ComposeFile != null) output.Code(result.ComposeFile.Content, "yaml", result.ComposeFile.Path);
        return 0;
    }
}

internal sealed class StackActionProcessor : DockerProcessor
{
    private static readonly Dictionary<string, string> Past = new() { ["start"] = "started", ["stop"] = "stopped", ["restart"] = "restarted" };

    private readonly string _action;

    public StackActionProcessor(DockerService service, string action, string[]? aliases = null)
        : base(service, action, $"{char.ToUpperInvariant(action[0])}{action[1..]}s the containers of a stack")
    {
        _action = action;
        Destructive = action is "stop" or "restart" ? true : null;
        TakesValue();
        RequiredPermissions = [DockerPermissions.Manage];
        Aliases = aliases is { Length: > 0 } ? aliases : null;
    }

    /// <summary>Output v2: a line per container (success <c>&lt;name&gt;: &lt;started|stopped|restarted&gt;</c>, error <c>Error: &lt;name&gt;: &lt;message&gt;</c>); exit 1 when any failed.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } name) return Fail(output, $"name a stack: docker stacks {_action} <name>");
        var result = await Service.StackActionAsync(HostOf(command), name, _action, Caller, ct);
        foreach (var r in result.Results)
        {
            if (r.Ok) output.Success($"{r.Container}: {Past[_action]}");
            else output.Error($"Error: {r.Container}: {r.Error}");
        }
        return result.Ok ? 0 : 1;
    }
}

internal sealed class StackPullProcessor : DockerProcessor
{
    public StackPullProcessor(DockerService service) : base(service, "pull", "Pulls the images of a stack")
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Manage];
    }

    /// <summary>Output v2: a progress <c>Pulling the images of &lt;stack&gt;</c> (label: the image and i/n), final label <c>Pulled the images of &lt;stack&gt;</c>; a failure as <c>docker pull</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } name) return Fail(output, "name a stack: docker stacks pull <name>");
        var op = await Service.StackPullAsync(HostOf(command), name, Caller, ct);
        return await DockerOperations.FollowAsync(Service, op, output, $"Pulling the images of {name}", $"Pulled the images of {name}", $"Could not pull the images of {name}", ct);
    }
}

internal sealed class StackDownProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public StackDownProcessor(DockerService service) : base(service, "down", "Stops and removes the containers and networks of a stack (volumes stay unless --volumes)",
        [HostParam(), Param("volumes", "Remove the stack's volumes too (a stack with a compose file)", CommandParameterType.Boolean, ["v"]), YesParam()])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a confirm <c>Remove the containers and networks of stack &lt;name&gt;?</c> (with <c>--volumes</c>: <c>Remove the containers, networks and volumes of stack &lt;name&gt;?</c>); declined: info <c>Not removed.</c>; success lines <c>Removed containers: &lt;a, b&gt;</c> and <c>Removed networks: &lt;a&gt;</c>; an error line per failure, exit 1.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } name) return Fail(output, "name a stack: docker stacks down <name>");
        Service.AssertWritable();
        var shown = await Service.StackAsync(HostOf(command), name, ct);
        var volumes = Flag(command, "volumes", "v");
        if (volumes && shown.Stack.ComposeFile == null) return Fail(output, "volumes needs a compose file");
        if (!await ConfirmedAsync(command, output, volumes ? $"Remove the containers, networks and volumes of stack {name}?" : $"Remove the containers and networks of stack {name}?"))
        {
            output.Info("Not removed.");
            return 0;
        }
        var r = await Service.StackDownAsync(HostOf(command), name, Caller, ct, volumes ? JsonValue.Create(true) : null);
        if (r.RemovedContainers.Count > 0) output.Success($"Removed containers: {Names(r.RemovedContainers)}");
        if (r.RemovedNetworks.Count > 0) output.Success($"Removed networks: {Names(r.RemovedNetworks)}");
        foreach (var e in r.Errors) output.Error($"Error: {e}");
        return r.Ok ? 0 : 1;
    }
}

internal sealed class StackUpProcessor : DockerProcessor
{
    public StackUpProcessor(DockerService service) : base(service, "up", "Deploys a stack from its compose file (docker compose up -d)",
        [HostParam(), Param("file", "A compose file under composeRoots, for a stack that has none by the rule", CommandParameterType.String), Param("pull", "Pull the images first (--pull always)", CommandParameterType.Boolean)])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
        Examples = [new("docker stacks up shop --pull")];
    }

    /// <summary>Output v2: a progress <c>Deploying stack &lt;name&gt;</c> whose label is the last line of compose's output; final <c>Deployed stack &lt;name&gt;</c>, or on failure <c>Could not deploy stack &lt;name&gt;</c>, <c>Error: &lt;error&gt;</c> and the log as a code block (title <c>Compose output</c>).</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } name) return Fail(output, "name a stack: docker stacks up <name>");
        var body = new JsonObject();
        if (Text(command, "file") is { Length: > 0 } file) body["file"] = file;
        if (Flag(command, "pull")) body["pull"] = true;
        var op = await Service.UpStackAsync(HostOf(command), name, body, Caller, ct);
        var code = await DockerOperations.FollowAsync(Service, op, output, $"Deploying stack {name}", $"Deployed stack {name}", $"Could not deploy stack {name}", ct);
        var log = Service.Operation(op.Id, Caller).Operation.Log;
        if (code != 0 && log.Count > 0) output.Code(string.Join('\n', log), title: "Compose output");
        return code;
    }
}

internal sealed class StackRmProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public StackRmProcessor(DockerService service) : base(service, "rm", "Deletes the compose file of a stack that is down", [HostParam(), YesParam()])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a confirm <c>Delete the compose file of stack &lt;name&gt;?</c>; declined: info <c>Not removed.</c>; success <c>Deleted the compose file of stack &lt;name&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } name) return Fail(output, "name a stack: docker stacks rm <name>");
        Service.AssertWritable();
        if (!await ConfirmedAsync(command, output, $"Delete the compose file of stack {name}?"))
        {
            output.Info("Not removed.");
            return 0;
        }
        await Service.DeleteStackComposeAsync(HostOf(command), name, Caller, ct);
        output.Success($"Deleted the compose file of stack {name}");
        return 0;
    }
}

internal sealed class StacksProcessor : DockerProcessor
{
    public StacksProcessor(DockerService service) : base(service, "stacks", "Lists the compose stacks (the containers with a compose project label)", [HostParam(), JsonParam()])
    {
        Aliases = ["stack", "compose"];
        Processors =
        [
            new StacksShowProcessor(service),
            new StackUpProcessor(service),
            new StackActionProcessor(service, "start"),
            new StackActionProcessor(service, "stop"),
            new StackActionProcessor(service, "restart"),
            new StackPullProcessor(service),
            new StackDownProcessor(service),
            new StackRmProcessor(service),
        ];
    }

    /// <summary>Output v2: a table Name, State (status), Containers (number), Services; a row opens <c>docker stacks show &lt;name&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var result = await Service.StacksAsync(HostOf(command), ct);
        if (Flag(command, "json")) return PrintJson(output, result);
        if (result.Stacks.Count == 0)
        {
            output.Info("No stacks.");
            return 0;
        }
        output.Table(result.Stacks.Select(s => new object?[] { s.Name, s.State, s.Containers, Names(s.Services) }).ToList(),
            [Col.Text("Name"), Col.Status("State", StackStateTones), Col.Number("Containers"), Col.Text("Services")],
            new CliTableOptions { RowCommand = row => $"docker stacks show {((object?[])row)[0]}" });
        return 0;
    }
}

// ---- volumes -----------------------------------------------------------------------------------------------------

internal sealed class VolumesInspectProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public VolumesInspectProcessor(DockerService service) : base(service, "inspect", "Shows a volume", [HostParam(), JsonParam()]) => TakesValue();

    /// <summary>Output v2: a key-value Name, Driver, Mountpoint, Created (datetime), Stack, In use (bool), Labels (tags); then a table Container, ID (12) when containers use it.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } name) return Fail(output, "name a volume: docker volumes inspect <name>");
        var result = await Service.VolumeAsync(HostOf(command), name, ct);
        if (Flag(command, "json")) return PrintJson(output, result);
        var v = result.Volume;
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Name", v.Name), new("Driver", v.Driver), new("Mountpoint", v.Mountpoint),
            new("Created", new CliTyped(v.CreatedAt, CliColumnTypes.DateTime)),
            new("Stack", v.Stack ?? ""),
            new("In use", CliTyped.Bool(v.InUse)),
            new("Labels", CliTyped.Tags(v.Labels.Select(l => $"{l.Key}={l.Value}"))),
        });
        if (result.Containers.Count > 0)
            output.Table(result.Containers.Select(c => new object?[] { c.Name, c.Id[..Math.Min(12, c.Id.Length)] }).ToList(), [Col.Text("Container"), Col.Text("ID")]);
        return 0;
    }
}

internal sealed class VolumesCreateProcessor : DockerProcessor
{
    public VolumesCreateProcessor(DockerService service) : base(service, "create", "Creates a volume",
        [HostParam(), Param("driver", "The volume driver (default local)", CommandParameterType.String, ["d"])])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a success <c>Created volume &lt;name&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } name) return Fail(output, "name a volume: docker volumes create <name>");
        var body = new JsonObject { ["name"] = name };
        if ((Text(command, "driver") ?? Text(command, "d")) is { } driver) body["driver"] = driver;
        var r = await Service.CreateVolumeAsync(HostOf(command), body, Caller, ct);
        output.Success($"Created volume {r.Volume.Name}");
        return 0;
    }
}

internal sealed class VolumesRmProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public VolumesRmProcessor(DockerService service) : base(service, "rm", "Removes one or more volumes", [HostParam(), ForceParam("Force the removal"), YesParam()])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a confirm <c>Remove volume(s) &lt;names&gt;?</c>; declined: info <c>Not removed.</c>; a line per volume (<c>&lt;name&gt;: removed</c> / <c>Error: &lt;name&gt;: &lt;message&gt;</c>).</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var refs = Positionals(command);
        if (refs.Count == 0) return Fail(output, "name a volume: docker volumes rm <name...>");
        Service.AssertWritable();
        if (!await ConfirmedAsync(command, output, $"Remove {(refs.Count == 1 ? "volume" : "volumes")} {Names(refs)}?"))
        {
            output.Info("Not removed.");
            return 0;
        }
        var caller = Caller;
        return await DockerTables.EachAsync(refs, output, async reference =>
        {
            await Service.RemoveVolumeAsync(HostOf(command), reference, Flag(command, "force"), caller, ct);
            return $"{reference}: removed";
        });
    }
}

internal sealed class VolumesPruneProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public VolumesPruneProcessor(DockerService service) : base(service, "prune", "Removes the unused volumes", [HostParam(), YesParam()]) => RequiredPermissions = [DockerPermissions.Admin];

    /// <summary>Output v2: a confirm <c>Remove every unused volume?</c>; declined: info <c>Nothing removed.</c>; a success <c>Removed &lt;n&gt; volume(s), reclaimed &lt;size&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        Service.AssertWritable();
        if (!await ConfirmedAsync(command, output, "Remove every unused volume?"))
        {
            output.Info("Nothing removed.");
            return 0;
        }
        var r = await Service.PruneVolumesAsync(HostOf(command), Caller, ct);
        output.Success($"Removed {r.Removed.Count} volume(s), reclaimed {FormatBytes(r.ReclaimedBytes)}");
        return 0;
    }
}

internal sealed class VolumesProcessor : DockerProcessor
{
    public VolumesProcessor(DockerService service) : base(service, "volumes", "Lists volumes", [HostParam(), JsonParam()])
    {
        Aliases = ["volume"];
        Processors = [new VolumesInspectProcessor(service), new VolumesCreateProcessor(service), new VolumesRmProcessor(service), new VolumesPruneProcessor(service)];
    }

    /// <summary>Output v2: a table Name, Driver, Stack, In use (bool), Created (datetime); a row opens <c>docker volumes inspect &lt;name&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var result = await Service.VolumesAsync(HostOf(command), ct);
        if (Flag(command, "json")) return PrintJson(output, result);
        if (result.Volumes.Count == 0)
        {
            output.Info("No volumes.");
            return 0;
        }
        output.Table(result.Volumes.Select(v => new object?[] { v.Name, v.Driver, v.Stack ?? "", v.InUse, v.CreatedAt }).ToList(),
            [Col.Text("Name"), Col.Text("Driver"), Col.Text("Stack"), Col.Bool("In use"), Col.DateTime("Created")],
            new CliTableOptions { RowCommand = row => $"docker volumes inspect {((object?[])row)[0]}" });
        return 0;
    }
}

// ---- networks ----------------------------------------------------------------------------------------------------

internal sealed class NetworksInspectProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public NetworksInspectProcessor(DockerService service) : base(service, "inspect", "Shows a network and the containers attached to it", [HostParam(), JsonParam()]) => TakesValue();

    /// <summary>Output v2: a key-value Name, ID, Driver, Scope, Internal (bool), Created (datetime), Subnets (tags), Stack, Built-in (bool); then a table Container, IP when containers are attached.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } name) return Fail(output, "name a network: docker networks inspect <name>");
        var result = await Service.NetworkAsync(HostOf(command), name, ct);
        if (Flag(command, "json")) return PrintJson(output, result);
        var n = result.Network;
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Name", n.Name), new("ID", n.ShortId), new("Driver", n.Driver), new("Scope", n.Scope),
            new("Internal", CliTyped.Bool(n.Internal)),
            new("Created", new CliTyped(n.CreatedAt, CliColumnTypes.DateTime)),
            new("Subnets", CliTyped.Tags(n.Subnets)),
            new("Stack", n.Stack ?? ""),
            new("Built-in", CliTyped.Bool(n.Builtin)),
        });
        if (result.Containers.Count > 0)
            output.Table(result.Containers.Select(c => new object?[] { c.Name, c.Ip }).ToList(), [Col.Text("Container"), Col.Text("IP")]);
        return 0;
    }
}

internal sealed class NetworksCreateProcessor : DockerProcessor
{
    public NetworksCreateProcessor(DockerService service) : base(service, "create", "Creates a network",
    [
        HostParam(),
        Param("driver", "The network driver (default bridge)", CommandParameterType.String, ["d"]),
        Param("internal", "No access to the outside", CommandParameterType.Boolean),
        Param("subnet", "The subnet as a CIDR, e.g. 10.20.0.0/24", CommandParameterType.String),
    ])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a success <c>Created network &lt;name&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } name) return Fail(output, "name a network: docker networks create <name>");
        var body = new JsonObject { ["name"] = name };
        if ((Text(command, "driver") ?? Text(command, "d")) is { } driver) body["driver"] = driver;
        if (Flag(command, "internal")) body["internal"] = true;
        if (Text(command, "subnet") is { } subnet) body["subnet"] = subnet;
        var r = await Service.CreateNetworkAsync(HostOf(command), body, Caller, ct);
        output.Success($"Created network {r.Network.Name}");
        return 0;
    }
}

internal sealed class NetworksConnectProcessor : DockerProcessor
{
    public NetworksConnectProcessor(DockerService service) : base(service, "connect", "Connects a container to a network",
    [
        HostParam(),
        Param("alias", "A name the container answers to on the network (repeat the flag for more)", CommandParameterType.String),
    ])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a success <c>Connected &lt;container&gt; to &lt;network&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var words = Positionals(command);
        if (words.Count < 2) return Fail(output, "name a network and a container: docker networks connect <network> <container>");
        var body = new JsonObject { ["container"] = words[1] };
        var aliases = ListArg(command, "alias");
        if (aliases.Count > 0) body["aliases"] = new JsonArray(aliases.Select(a => (JsonNode)a).ToArray());
        await Service.ChangeNetworkAsync(HostOf(command), words[0], "connect", body, Caller, ct);
        output.Success($"Connected {words[1]} to {words[0]}");
        return 0;
    }
}

internal sealed class NetworksDisconnectProcessor : DockerProcessor
{
    public NetworksDisconnectProcessor(DockerService service) : base(service, "disconnect", "Disconnects a container from a network", [HostParam(), ForceParam("Force the disconnect")])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a success <c>Disconnected &lt;container&gt; from &lt;network&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var words = Positionals(command);
        if (words.Count < 2) return Fail(output, "name a network and a container: docker networks disconnect <network> <container>");
        var body = new JsonObject { ["container"] = words[1] };
        if (Flag(command, "force")) body["force"] = true;
        await Service.ChangeNetworkAsync(HostOf(command), words[0], "disconnect", body, Caller, ct);
        output.Success($"Disconnected {words[1]} from {words[0]}");
        return 0;
    }
}

internal sealed class NetworksRmProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public NetworksRmProcessor(DockerService service) : base(service, "rm", "Removes one or more networks", [HostParam(), YesParam()])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a confirm <c>Remove network(s) &lt;names&gt;?</c>; declined: info <c>Not removed.</c>; a line per network (<c>&lt;name&gt;: removed</c> / <c>Error: &lt;name&gt;: &lt;message&gt;</c>).</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var refs = Positionals(command);
        if (refs.Count == 0) return Fail(output, "name a network: docker networks rm <name...>");
        Service.AssertWritable();
        if (!await ConfirmedAsync(command, output, $"Remove {(refs.Count == 1 ? "network" : "networks")} {Names(refs)}?"))
        {
            output.Info("Not removed.");
            return 0;
        }
        var caller = Caller;
        return await DockerTables.EachAsync(refs, output, async reference =>
        {
            await Service.RemoveNetworkAsync(HostOf(command), reference, caller, ct);
            return $"{reference}: removed";
        });
    }
}

internal sealed class NetworksPruneProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public NetworksPruneProcessor(DockerService service) : base(service, "prune", "Removes the unused networks", [HostParam(), YesParam()]) => RequiredPermissions = [DockerPermissions.Admin];

    /// <summary>Output v2: a confirm <c>Remove every unused network?</c>; declined: info <c>Nothing removed.</c>; a success <c>Removed &lt;n&gt; network(s)</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        Service.AssertWritable();
        if (!await ConfirmedAsync(command, output, "Remove every unused network?"))
        {
            output.Info("Nothing removed.");
            return 0;
        }
        var r = await Service.PruneNetworksAsync(HostOf(command), Caller, ct);
        output.Success($"Removed {r.Removed.Count} network(s)");
        return 0;
    }
}

internal sealed class NetworksProcessor : DockerProcessor
{
    public NetworksProcessor(DockerService service) : base(service, "networks", "Lists networks", [HostParam(), JsonParam()])
    {
        Aliases = ["network"];
        Processors = [new NetworksInspectProcessor(service), new NetworksCreateProcessor(service), new NetworksConnectProcessor(service), new NetworksDisconnectProcessor(service), new NetworksRmProcessor(service), new NetworksPruneProcessor(service)];
    }

    /// <summary>Output v2: a table Name, Driver, Scope, Subnets (tags), Containers (number), Stack; a row opens <c>docker networks inspect &lt;name&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var result = await Service.NetworksAsync(HostOf(command), ct);
        if (Flag(command, "json")) return PrintJson(output, result);
        output.Table(result.Networks.Select(n => new object?[] { n.Name, n.Driver, n.Scope, n.Subnets, n.Containers, n.Stack ?? "" }).ToList(),
            [Col.Text("Name"), Col.Text("Driver"), Col.Text("Scope"), Col.Tags("Subnets"), Col.Number("Containers"), Col.Text("Stack")],
            new CliTableOptions { RowCommand = row => $"docker networks inspect {((object?[])row)[0]}" });
        return 0;
    }
}

using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Docker.DockerCommandSupport;

namespace Qodalis.Server.Plugin.Docker;

// docker run, create and update (contract section 13, server-node's commands.ts).

internal static class DockerCreateSupport
{
    /// <summary>The parameters of <c>docker run</c> and <c>docker create</c>: one per option, as the docker CLI spells them.</summary>
    public static List<ICliCommandParameterDescriptor> RunParameters() =>
    [
        HostParam(),
        .. DockerRunOptions.RunOptionNames.Where(o => o.Name != "host")
            .Select(o => Param(o.Name, $"Option --{o.Name} of docker run", o.IsBool ? CommandParameterType.Boolean : CommandParameterType.String, o.Short != null ? [o.Short] : null)),
    ];

    /// <summary><c>Created &lt;name&gt; (&lt;shortId&gt;), &lt;state&gt;</c> after a create, run or update.</summary>
    public static void WriteResult(DockerService service, DockerOperation op, ICliOutput output, string verb, bool ok)
    {
        var container = service.Operation(op.Id, CallerOf(service)).Operation.Result?.Container;
        if (container == null) return;
        if (ok) output.Success($"{verb} {container.Name} ({container.ShortId}), {container.State}");
        else output.Info($"The container {container.Name} ({container.ShortId}) exists, {container.State}.");
    }
}

internal abstract class CreateProcessor : DockerProcessor
{
    protected CreateProcessor(DockerService service, string command, string description, bool startAfter)
        : base(service, command, description, DockerCreateSupport.RunParameters())
    {
        StartAfter = startAfter;
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    protected bool StartAfter { get; }

    /// <summary>
    /// Output v2: a progress block <c>Creating &lt;name or image&gt;</c> whose label shows the step (and the pull's bytes), then a
    /// success line <c>Created &lt;name&gt; (&lt;shortId&gt;), &lt;state&gt;</c>; a failure ends with <c>Error: &lt;message&gt;</c> (exit 1), and when
    /// the container exists (a failed start leaves it, as <c>docker run</c> does) an info line says so. Options go before the
    /// image; everything after the image is the command, taken from the raw line.
    /// </summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        Service.AssertWritable();
        var (host, words) = DockerRunOptions.WordsAfterVerb(QdValueHelpers.SplitShellWords(command.RawCommand ?? ""), Command);
        var parsed = DockerRunOptions.Parse(words, false);
        if (parsed.Positionals.Count == 0) return Fail(output, $"name an image: docker {Command} [options] <image> [command...]");
        var image = parsed.Positionals[0];
        var rest = parsed.Positionals.Skip(1).ToList();
        var spec = parsed.Spec;
        spec["image"] = image;
        if (rest.Count > 0) spec["command"] = DockerContainers.Arr(rest);
        var label = spec["name"] is JsonValue n && n.TryGetValue<string>(out var name) ? name : image;
        var body = new JsonObject { ["spec"] = spec, ["start"] = StartAfter };
        if (parsed.Pull != null) body["pull"] = parsed.Pull;
        var op = await Service.CreateContainerAsync(parsed.Host ?? host ?? HostOf(command), body, Caller);
        var code = await DockerOperations.FollowAsync(Service, op, output, $"Creating {label}", $"Created {label}", $"Could not create {label}", ct);
        DockerCreateSupport.WriteResult(Service, op, output, "Created", code == 0);
        return code;
    }
}

internal sealed class RunProcessor : CreateProcessor
{
    public RunProcessor(DockerService service) : base(service, "run", "Creates and starts a container from an image", true)
    {
        Documentation =
            "docker run [options] <image> [command...]. Options (as the docker CLI spells them: --name, -p, -e, -v, --network, --restart, -m, --cpus, ...) go BEFORE the image; everything after it is the command. " +
            "The container always runs detached: use docker exec -it to get a terminal in it. Needs docker:admin; bind mounts and privileged settings are checked against the bindMounts and allowPrivileged settings.";
        Examples =
        [
            new("docker run --name web -p 8080:80 nginx:1.27", "Start nginx on port 8080"),
            new("docker run --name db -e POSTGRES_PASSWORD=secret -v pgdata:/var/lib/postgresql/data --restart unless-stopped postgres:17"),
            new("docker run --rm alpine:3.20 echo hello", "Everything after the image is the command"),
        ];
    }
}

internal sealed class CreateContainerProcessor : CreateProcessor
{
    public CreateContainerProcessor(DockerService service) : base(service, "create", "Creates a container from an image without starting it", false)
    {
        Documentation = "docker create [options] <image> [command...]: the same options as docker run; the container is created and left stopped.";
        Examples = [new("docker create --name web -p 8080:80 nginx:1.27")];
    }
}

internal sealed class UpdateProcessor : DockerProcessor
{
    private static readonly string[] OptionNames = ["restart", "memory", "memory-reservation", "memory-swap", "cpus", "cpu-shares", "cpuset-cpus", "pids-limit"];

    public UpdateProcessor(DockerService service) : base(service, "update", "Changes the restart policy and resource limits of a container in place",
        [HostParam(), .. OptionNames.Select(n => Param(n, $"Option --{n} of docker update", CommandParameterType.String, n == "memory" ? ["m"] : null))])
    {
        Documentation = "docker update [--restart <policy>[:<n>]] [--memory <size>] [--memory-reservation <size>] [--memory-swap <size>] [--cpus <n>] [--cpu-shares <n>] [--cpuset-cpus <list>] [--pids-limit <n>] <container>. An in-place change only; nothing is recreated.";
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
        Examples = [new("docker update --memory 512m --cpus 1.5 web"), new("docker update --restart on-failure:3 worker")];
    }

    /// <summary>Output v2: a progress block <c>Updating &lt;name&gt;</c>, then a success line <c>Updated &lt;name&gt; (&lt;shortId&gt;), &lt;state&gt;</c>; errors as the other commands.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        Service.AssertWritable();
        var (host, words) = DockerRunOptions.WordsAfterVerb(QdValueHelpers.SplitShellWords(command.RawCommand ?? ""), "update");
        var parsed = DockerRunOptions.Parse(words, true);
        if (parsed.Positionals.Count == 0) return Fail(output, "name a container: docker update [options] <container>");
        if (parsed.Positionals.Count > 1) return Fail(output, "docker update takes one container");
        if (parsed.Options == 0) return Fail(output, "nothing to update: give at least one option (--restart, --memory, --cpus, ...)");
        var reference = parsed.Positionals[0];
        var hostName = parsed.Host ?? host ?? HostOf(command);
        var current = (await Service.ContainerSpecAsync(hostName, reference, ct)).Spec;
        var patched = (JsonObject)current.DeepClone();
        foreach (var (key, value) in parsed.Spec) patched[key] = value?.DeepClone();
        if (parsed.Spec["restartPolicy"] != null && parsed.Spec["maxRetries"] == null) patched.Remove("maxRetries");
        var op = await Service.UpdateContainerAsync(hostName, reference, new JsonObject { ["spec"] = patched }, Caller, true);
        var code = await DockerOperations.FollowAsync(Service, op, output, $"Updating {reference}", $"Updated {reference}", $"Could not update {reference}", ct);
        DockerCreateSupport.WriteResult(Service, op, output, "Updated", code == 0);
        return code;
    }
}

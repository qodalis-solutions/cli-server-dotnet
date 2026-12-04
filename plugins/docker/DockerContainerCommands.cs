using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Models;
using static Qodalis.Cli.Plugin.Docker.DockerCommandSupport;

namespace Qodalis.Cli.Plugin.Docker;

// ps, inspect, logs, stats, the container actions, rm and exec (cli-server-node's commands.ts).

internal static class DockerTables
{
    /// <summary>The container table of <c>docker ps</c> and <c>docker stacks show</c>.</summary>
    public static void WriteContainers(ICliOutput output, List<DockerContainer> containers, bool withStack)
    {
        var columns = new List<CliColumn>
        {
            Col.Text("Name"), Col.Text("Image"), Col.Status("State", ContainerStateTones), Col.Text("Status"), Col.Status("Health", HealthTones), Col.Text("Ports"),
        };
        if (withStack) columns.Add(Col.Text("Stack"));
        output.Table(
            containers.Select(c => withStack
                ? new object?[] { c.Name, c.Image, c.State, c.Status, c.Health ?? "", PortsText(c.Ports), c.Stack ?? "" }
                : new object?[] { c.Name, c.Image, c.State, c.Status, c.Health ?? "", PortsText(c.Ports) }).ToList(),
            columns,
            new CliTableOptions { RowCommand = row => $"docker inspect {((object?[])row)[0]}" });
    }

    /// <summary>One line per item: a success <c>&lt;name&gt;: &lt;verb&gt;</c> or an error <c>Error: &lt;name&gt;: &lt;message&gt;</c>; the exit code.</summary>
    public static async Task<int> EachAsync(IEnumerable<string> refs, ICliOutput output, Func<string, Task<string>> run)
    {
        var code = 0;
        foreach (var reference in refs)
        {
            try
            {
                output.Success(await run(reference));
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or CliPromptUnavailableException or CliSessionUnavailableException))
            {
                code = 1;
                output.Error($"Error: {reference}: {ex.Message}");
            }
        }
        return code;
    }
}

internal sealed class PsProcessor : DockerProcessor
{
    public PsProcessor(DockerService service) : base(service, "ps", "Lists containers (the running ones; --all for every one)",
        [HostParam(), Param("all", "Include stopped containers", CommandParameterType.Boolean, ["a"]), Param("stack", "Only this compose stack", CommandParameterType.String), JsonParam()])
    {
        Aliases = ["ls"];
        Examples = [new("docker ps --all --stack shop", "Every container of the stack shop")];
    }

    /// <summary>Output v2: a table Name, Image, State (status), Status, Health (status), Ports, Stack; a row opens <c>docker inspect &lt;name&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var result = await Service.ListContainersAsync(HostOf(command), Flag(command, "all", "a"), Text(command, "stack"), ct);
        if (Flag(command, "json")) return PrintJson(output, result);
        if (result.Containers.Count == 0)
        {
            output.Info("No containers.");
            return 0;
        }
        DockerTables.WriteContainers(output, result.Containers, true);
        return 0;
    }
}

internal sealed class InspectProcessor : DockerProcessor
{
    public InspectProcessor(DockerService service) : base(service, "inspect", "Shows a container in detail", [HostParam(), JsonParam()]) => TakesValue();

    /// <summary>Output v2: panels Container (key-value), Ports (table), Mounts (table), Networks (table), Environment (key-value).</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } reference) return Fail(output, "name a container: docker inspect <container>");
        var result = await Service.GetContainerAsync(HostOf(command), reference, ct);
        if (Flag(command, "json")) return PrintJson(output, result);
        var c = result.Container;
        output.Panel("Container", p => p.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Name", c.Name),
            new("ID", c.ShortId),
            new("Image", c.Image),
            new("State", CliTyped.Status(c.State, ContainerStateTones)),
            new("Status", c.Status),
            new("Health", CliTyped.Status(c.Health ?? "", HealthTones)),
            new("Created", new CliTyped(c.CreatedAt, CliColumnTypes.DateTime)),
            new("Started", new CliTyped(c.StartedAt, CliColumnTypes.DateTime)),
            new("Finished", new CliTyped(c.FinishedAt, CliColumnTypes.DateTime)),
            new("Exit code", CliTyped.Number(c.ExitCode)),
            new("Restart policy", c.RestartPolicy),
            new("Restarts", CliTyped.Number(c.RestartCount)),
            new("Command", string.Join(' ', c.Command)),
            new("Stack", c.Stack ?? ""),
            new("Service", c.Service ?? ""),
            new("Platform", c.Platform),
            new("Protected", CliTyped.Bool(c.Protected)),
        }));
        output.Panel("Ports", p =>
        {
            if (c.Ports.Count == 0) p.Info("No ports.");
            else p.Table(c.Ports.Select(x => new object?[] { x.Ip ?? "", x.Public, x.Private, x.Type }).ToList(), [Col.Text("IP"), Col.Number("Public"), Col.Number("Private"), Col.Text("Type")]);
        });
        output.Panel("Mounts", p =>
        {
            if (c.Mounts.Count == 0) p.Info("No mounts.");
            else p.Table(c.Mounts.Select(m => new object?[] { m.Type, m.Source, m.Destination, m.Rw }).ToList(), [Col.Text("Type"), Col.Text("Source"), Col.Text("Destination"), Col.Bool("Writable")]);
        });
        output.Panel("Networks", p =>
        {
            if (c.Networks.Count == 0) p.Info("No networks.");
            else p.Table(c.Networks.Select(n => new object?[] { n.Name, n.Ip, n.Gateway, n.Mac }).ToList(), [Col.Text("Name"), Col.Text("IP"), Col.Text("Gateway"), Col.Text("MAC")]);
        });
        output.Panel("Environment", p =>
        {
            if (c.Env.Count == 0) p.Info("No environment.");
            else p.KeyValue(c.Env.Select(e =>
            {
                var at = e.IndexOf('=');
                return new KeyValuePair<string, object?>(at >= 0 ? e[..at] : e, at >= 0 ? e[(at + 1)..] : "");
            }).ToList());
        });
        return 0;
    }
}

internal sealed class LogsProcessor : DockerProcessor
{
    public LogsProcessor(DockerService service) : base(service, "logs", "Shows the log of a container",
    [
        HostParam(),
        Param("tail", "How many lines (1-2000, default 100)", CommandParameterType.Number, ["n"], 100),
        Param("since", "Only lines after this: 10m, 2h, 1d or an ISO 8601 time", CommandParameterType.String),
        Param("timestamps", "Show the time of each line", CommandParameterType.Boolean, ["t"]),
        Param("follow", "Keep streaming new lines until stopped", CommandParameterType.Boolean, ["f"]),
        JsonParam(),
    ])
    {
        TakesValue();
        Examples = [new("docker logs web --tail 50 --since 10m", "The last 50 lines of the last ten minutes")];
    }

    /// <summary>
    /// Output v2: the lines grouped by stream (consecutive lines of one stream are one text block; stderr blocks are
    /// warning-toned); with <c>--timestamps</c> each line starts with its time. <c>--follow</c> streams new lines until
    /// aborted (streaming terminals only).
    /// </summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } reference) return Fail(output, "name a container: docker logs <container>");
        var tail = Whole(command, "tail", 1, 2000);
        if (tail.Error == null && tail.Value == null) tail = Whole(command, "n", 1, 2000);
        if (tail.Error != null) return Fail(output, tail.Error);
        var since = Since(command, Service.Clock);
        if (since.Error != null) return Fail(output, since.Error);
        var timestamps = Flag(command, "timestamps", "t");

        void Write(List<DockerLogLine> lines)
        {
            var group = new List<string>();
            var stream = "";
            void Flush()
            {
                if (group.Count > 0) output.Text(string.Join('\n', group), stream == "stderr" ? "warning" : null);
                group = [];
            }
            foreach (var l in lines)
            {
                if (l.Stream != stream) Flush();
                stream = l.Stream;
                group.Add(timestamps && !string.IsNullOrEmpty(l.Time) ? $"{l.Time} {l.Text}" : l.Text);
            }
            Flush();
        }

        if (Flag(command, "follow", "f"))
        {
            if (command.Interactive != true) return Fail(output, "--follow needs a streaming terminal");
            try
            {
                await Service.FollowLogsAsync(HostOf(command), reference, tail.Value, since.Iso, true, Write, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            return 0;
        }
        var result = await Service.LogsAsync(HostOf(command), reference, tail.Value, since.Iso, true, ct);
        if (Flag(command, "json")) return PrintJson(output, result);
        if (result.Lines.Count == 0)
        {
            output.Info("No log lines.");
            return 0;
        }
        Write(result.Lines);
        return 0;
    }
}

internal sealed class StatsProcessor : DockerProcessor
{
    public StatsProcessor(DockerService service) : base(service, "stats", "Shows CPU, memory, network and block I/O of the running containers",
        [HostParam(), Param("watch", "Refresh every 2 seconds until stopped", CommandParameterType.Boolean, ["w"]), JsonParam()])
    {
        AcceptsRawInput = true;
    }

    private static readonly CliColumn[] Columns =
    [
        Col.Text("Name"), Col.Number("CPU (%)", "cpu"), Col.Bytes("Memory"), Col.Bytes("Limit"), Col.Number("Memory (%)", "memoryPercent"),
        Col.Bytes("Net in"), Col.Bytes("Net out"), Col.Bytes("Block read"), Col.Bytes("Block write"), Col.Number("PIDs", "pids"),
    ];

    private static List<object?[]> Rows(IEnumerable<DockerStats> stats) =>
        stats.Select(s => new object?[] { s.Name, s.CpuPercent, s.MemoryBytes, s.MemoryLimitBytes, s.MemoryPercent, s.NetRxBytes, s.NetTxBytes, s.BlockReadBytes, s.BlockWriteBytes, s.Pids }).ToList();

    /// <summary>Output v2: a table Name, CPU (%) (number), Memory (bytes), Limit (bytes), Memory (%) (number), Net in, Net out, Block read, Block write (bytes), PIDs (number); <c>--watch</c> replaces the table (id <c>docker-stats</c>) every 2 s.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var refs = Positionals(command);
        Task<StatsResponse> Once() => Service.StatsAsync(HostOf(command), refs.Count > 0 ? refs : null, ct);
        var first = await Once();
        if (Flag(command, "json")) return PrintJson(output, first);
        if (first.Stats.Count == 0)
        {
            output.Info("No running containers.");
            return 0;
        }
        var watch = Flag(command, "watch", "w");
        output.Table(Rows(first.Stats), Columns, watch ? new CliTableOptions { Id = "docker-stats" } : null);
        if (!watch) return 0;
        if (command.Interactive != true) return Fail(output, "--watch needs a streaming terminal");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct);
                output.Table(Rows((await Once()).Stats), Columns, new CliTableOptions { Id = "docker-stats" });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        return 0;
    }
}

internal sealed class ActionProcessor : DockerProcessor
{
    private static readonly Dictionary<string, string> Past = new()
    {
        ["start"] = "started", ["stop"] = "stopped", ["restart"] = "restarted", ["kill"] = "killed", ["pause"] = "paused", ["unpause"] = "unpaused",
    };

    private readonly string _action;

    public ActionProcessor(DockerService service, string action) : base(service, action, $"{char.ToUpperInvariant(action[0])}{action[1..]}s one or more containers")
    {
        _action = action;
        TakesValue();
        RequiredPermissions = [DockerPermissions.Manage];
        Examples = [new($"docker {action} web db")];
    }

    /// <summary>Output v2: one line per container: a success <c>&lt;name&gt;: &lt;started|stopped|...&gt;</c> or an error <c>Error: &lt;name&gt;: &lt;message&gt;</c>; exit 1 when any failed.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var refs = Positionals(command);
        if (refs.Count == 0) return Fail(output, $"name a container: docker {_action} <container...>");
        var caller = Caller;
        return await DockerTables.EachAsync(refs, output, async reference =>
        {
            var result = await Service.ContainerActionAsync(HostOf(command), reference, _action, caller, ct);
            return $"{result.Container.Name}: {Past[_action]}";
        });
    }
}

internal sealed class RmProcessor : DockerProcessor
{
    public RmProcessor(DockerService service) : base(service, "rm", "Removes one or more containers",
        [HostParam(), ForceParam("Remove a running container (kill it first)"), Param("volumes", "Remove the anonymous volumes of the containers too", CommandParameterType.Boolean, ["v"]), YesParam()])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a confirm <c>Remove container(s) &lt;names&gt;?</c>; declined: info <c>Not removed.</c>; then a line per container as for the actions (<c>removed</c>).</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var refs = Positionals(command);
        if (refs.Count == 0) return Fail(output, "name a container: docker rm <container...>");
        Service.AssertWritable();
        if (!await ConfirmedAsync(command, output, $"Remove {(refs.Count == 1 ? "container" : "containers")} {Names(refs)}?"))
        {
            output.Info("Not removed.");
            return 0;
        }
        var caller = Caller;
        return await DockerTables.EachAsync(refs, output, async reference =>
        {
            await Service.RemoveContainerAsync(HostOf(command), reference, Flag(command, "force"), Flag(command, "volumes", "v"), caller, ct);
            return $"{reference}: removed";
        });
    }
}

internal sealed class ExecProcessor : DockerProcessor
{
    private static readonly string[] InteractiveFlags = ["it", "ti", "interactive", "i", "tty", "t"];

    /// <summary>Flags of <c>docker exec</c> that take a value.</summary>
    private static readonly HashSet<string> ValueFlags = ["user", "u", "workdir", "w", "timeout", "host"];

    public ExecProcessor(DockerService service) : base(service, "exec", "Runs a command in a running container and prints its output",
    [
        HostParam(),
        Param("user", "Run as this user", CommandParameterType.String, ["u"]),
        Param("workdir", "Working directory", CommandParameterType.String, ["w"]),
        Param("timeout", "Give up after this many seconds (1-300, default 30)", CommandParameterType.Number, null, 30),
        Param("interactive", "Open an interactive session in the terminal", CommandParameterType.Boolean, ["i"]),
        Param("tty", "Allocate a TTY (an interactive session always has one)", CommandParameterType.Boolean, ["t"]),
        Param("it", "Short for --interactive --tty", CommandParameterType.Boolean),
    ])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Exec];
        Examples =
        [
            new("docker exec web nginx -t", "Run a command"),
            new("docker exec db \"ls -la /var/lib\"", "A command with flags goes in quotes"),
            new("docker exec -it web", "An interactive shell in the container"),
        ];
    }

    /// <summary>
    /// <c>-it</c>, <c>-i</c>, <c>-t</c>, <c>--interactive</c>, <c>--tty</c>: whether one is given, and the words after the
    /// container. A parser that takes the next word as the flag's value (<c>-it web</c>) leaves the words out of order:
    /// then the command line is read again.
    /// </summary>
    private static (bool Interactive, List<string> Words) Arguments(CliProcessCommand command)
    {
        var interactive = false;
        var swallowed = false;
        foreach (var key in InteractiveFlags)
        {
            var v = Arg(command, key);
            if (v is null or false or "false") continue;
            interactive = true;
            if (v is string s && s != "true") swallowed = true;
        }
        if (!swallowed) return (interactive, [.. Positionals(command)]);
        var tokens = CliValueHelpers.SplitShellWords(command.RawCommand);
        var start = tokens.FindIndex(t => t == "exec");
        var words = new List<string>();
        for (var i = start + 1; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var flag = System.Text.RegularExpressions.Regex.Match(t, @"^--?([A-Za-z][\w-]*)(=.*)?$");
            if (!flag.Success)
            {
                words.Add(t);
                continue;
            }
            if (InteractiveFlags.Contains(flag.Groups[1].Value)) continue;
            if (ValueFlags.Contains(flag.Groups[1].Value) && !flag.Groups[2].Success) i++;
        }
        return (interactive, words);
    }

    /// <summary>
    /// Output v2: the standard output as a text block, then the standard error as a warning-toned text block, a warning
    /// when the output was cut at 1 MB. The exit code of the command is the exit code of this one. The command is the
    /// words after the container; one quoted word with spaces is split like a shell line. Without a command, or with
    /// <c>-it</c> / <c>-i</c> / <c>-t</c> / <c>--interactive</c> / <c>--tty</c>, it ends with a <c>session</c> block (path
    /// <c>/ws/v1/qcli/docker/exec</c>, params <c>host</c>, <c>container</c> (the name), <c>cmd</c> (the command words as a
    /// shell line, when given), <c>user</c> (when given), title the container's name) after the rules passed; a request
    /// that cannot open sessions gets the executor's error.
    /// </summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var (interactive, all) = Arguments(command);
        var reference = all.FirstOrDefault();
        var rest = all.Skip(1).ToList();
        // one quoted word is a command line, as in the non-interactive form
        var words = rest.Count == 1 && rest[0].Any(char.IsWhiteSpace) ? CliValueHelpers.SplitShellWords(rest[0]) : rest;
        if (string.IsNullOrEmpty(reference)) return Fail(output, "usage: docker exec <container> [command...]");
        var user = Text(command, "user") ?? Text(command, "u");
        if (interactive || words.Count == 0)
        {
            var checkedExec = await Service.CheckExecAsync(HostOf(command), reference, Caller, ct);
            var parameters = new Dictionary<string, string> { ["host"] = checkedExec.Host, ["container"] = checkedExec.Container.Name };
            if (words.Count > 0) parameters["cmd"] = string.Join(' ', words.Select(QuoteWord));
            if (!string.IsNullOrEmpty(user)) parameters["user"] = user;
            output.Session(DockerCommands.ExecSocketPath, parameters, checkedExec.Container.Name);
            return 0;
        }
        var argv = words.Count == 1 && words[0].Any(char.IsWhiteSpace) ? CliValueHelpers.SplitShellWords(words[0]) : words;
        var timeout = Whole(command, "timeout", 1, 300);
        if (timeout.Error != null) return Fail(output, timeout.Error);
        var options = new DockerExecOptions
        {
            Command = new JsonArray(argv.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray()),
            User = string.IsNullOrEmpty(user) ? null : JsonValue.Create(user),
            Workdir = Text(command, "workdir") is { } workdir ? JsonValue.Create(workdir) : null,
            TimeoutSeconds = timeout.Value is { } t ? JsonValue.Create(t) : null,
        };
        var result = await Service.ExecAsync(HostOf(command), reference, options, Caller, ct);
        if (result.Stdout.Length > 0) output.Text(TrimNewline(result.Stdout));
        if (result.Stderr.Length > 0) output.Text(TrimNewline(result.Stderr), "warning");
        if (result.Truncated) output.Warning("The output was cut at 1 MB.");
        return (int)result.ExitCode;
    }

    private static string TrimNewline(string text) => text.EndsWith('\n') ? text[..^1] : text;
}

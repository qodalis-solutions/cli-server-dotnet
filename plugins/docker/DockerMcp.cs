using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Mcp;

namespace Qodalis.Server.Plugin.Docker;

/// <summary>
/// The structured Docker tools (contract section 7), results are the REST shapes as JSON: <c>docker_list_containers</c>,
/// <c>docker_inspect_container</c>, <c>docker_logs</c>, <c>docker_stats</c>, <c>docker_list_images</c>,
/// <c>docker_list_stacks</c>, <c>docker_system_info</c> (<c>docker:read</c>), <c>docker_start</c>, <c>docker_stop</c>,
/// <c>docker_restart</c> (<c>docker:manage</c>) and <c>docker_exec</c> (<c>docker:exec</c>). No remove or prune tools.
/// Every call goes through the service, so the sign-in rule, hide, protect, read-only and the audit apply.
/// </summary>
public sealed class DockerMcpToolProvider(DockerService docker) : IMcpToolProvider
{
    public string? Feature => "docker";

    internal DockerService Docker => docker;

    private static McpToolResult Json(object value, string? text = null)
    {
        var structured = JsonSerializer.SerializeToNode(value, value.GetType(), DockerJson.Options) as JsonObject ?? [];
        return McpToolResult.Ok(text ?? JsonSerializer.Serialize(value, value.GetType(), DockerJson.Indented), structured);
    }

    private static string? Optional(JsonObject args, string key) => McpSchema.GetString(args, key) is { Length: > 0 } s ? s : null;

    private static JsonObject HostProp() => McpSchema.Property("string", "The Docker host (default: local)");

    private static JsonObject ContainerProp() => McpSchema.Property("string", "A container name, id or id prefix");

    /// <summary>The sign-in rule, then the call; errors of the plugin are error results with their text.</summary>
    private Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Guarded(Func<JsonObject, DockerCaller, CancellationToken, Task<McpToolResult>> fn) =>
        async (args, context, ct) =>
        {
            try
            {
                var caller = DockerCaller.Of(context.Principal);
                docker.AssertCaller(caller);
                docker.AssertConfigured();
                return await fn(args, caller, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return McpToolResult.Error(ex.Message);
            }
        };

    private McpToolDefinition Lifecycle(string name, string description, McpToolAnnotations? annotations = null) => new()
    {
        Name = $"docker_{name}",
        Description = description,
        InputSchema = McpSchema.Object(new JsonObject { ["container"] = ContainerProp(), ["host"] = HostProp() }, "container"),
        RequiredPermissions = [DockerPermissions.Manage],
        Annotations = annotations,
        CallAsync = Guarded(async (args, caller, ct) =>
        {
            var result = await docker.ContainerActionAsync(Optional(args, "host"), McpSchema.GetString(args, "container"), name, caller, ct).ConfigureAwait(false);
            return Json(result, $"{name}: {result.Container.Name} is {result.Container.State}");
        }),
    };

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        var read = new[] { DockerPermissions.Read };
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "docker_list_containers",
                Description = "The containers of a Docker host (all by default, or only the running ones), optionally of one compose stack",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["all"] = McpSchema.Property("boolean", "Include stopped containers (default true)", true),
                    ["stack"] = McpSchema.Property("string", "Only this compose stack"),
                    ["host"] = HostProp(),
                }),
                RequiredPermissions = read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, _, ct) =>
                    Json(await docker.ListContainersAsync(Optional(args, "host"), McpSchema.GetBoolean(args, "all") != false, Optional(args, "stack"), ct).ConfigureAwait(false))),
            },
            new()
            {
                Name = "docker_inspect_container",
                Description = "A container in detail: command, environment (secret-looking values masked), mounts, networks, restart policy, exit code",
                InputSchema = McpSchema.Object(new JsonObject { ["container"] = ContainerProp(), ["host"] = HostProp() }, "container"),
                RequiredPermissions = read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, _, ct) =>
                    Json(await docker.GetContainerAsync(Optional(args, "host"), McpSchema.GetString(args, "container"), ct).ConfigureAwait(false))),
            },
            new()
            {
                Name = "docker_logs",
                Description = "The last lines of a container's log, oldest first",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["container"] = ContainerProp(),
                    ["tail"] = McpSchema.Property("integer", "How many lines (1-2000, default 100)", 100),
                    ["since"] = McpSchema.Property("string", "Only lines after this ISO 8601 time"),
                    ["host"] = HostProp(),
                }, "container"),
                RequiredPermissions = read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, _, ct) =>
                {
                    var tail = McpSchema.GetInt64(args, "tail");
                    var result = await docker.LogsAsync(Optional(args, "host"), McpSchema.GetString(args, "container"), tail == null ? null : (int)Math.Clamp(tail.Value, int.MinValue, int.MaxValue), Optional(args, "since"), true, ct).ConfigureAwait(false);
                    var text = string.Join('\n', result.Lines.Select(l => $"{l.Time ?? ""} {(l.Stream == "stderr" ? "[stderr] " : "")}{l.Text}".Trim()));
                    return Json(result, text.Length > 0 ? text : "No log lines");
                }),
            },
            new()
            {
                Name = "docker_stats",
                Description = "CPU, memory, network and block I/O of the running containers (or of the given ones)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["containers"] = McpSchema.Property("array", "Container names or ids (default: every running container)"),
                    ["host"] = HostProp(),
                }),
                RequiredPermissions = read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, _, ct) =>
                {
                    List<string>? ids = args["containers"] is JsonArray a ? a.Select(i => i?.ToString() ?? "").ToList() : null;
                    return Json(await docker.StatsAsync(Optional(args, "host"), ids, ct).ConfigureAwait(false));
                }),
            },
            new()
            {
                Name = "docker_list_images",
                Description = "The images of a Docker host: tags, size, containers using them, dangling or not",
                InputSchema = McpSchema.Object(new JsonObject { ["host"] = HostProp() }),
                RequiredPermissions = read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, _, ct) => Json(await docker.ImagesAsync(Optional(args, "host"), ct).ConfigureAwait(false))),
            },
            new()
            {
                Name = "docker_list_stacks",
                Description = "The compose stacks of a Docker host (grouped by the compose project label) with their state",
                InputSchema = McpSchema.Object(new JsonObject { ["host"] = HostProp() }),
                RequiredPermissions = read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, _, ct) => Json(await docker.StacksAsync(Optional(args, "host"), ct).ConfigureAwait(false))),
            },
            new()
            {
                Name = "docker_system_info",
                Description = "The Docker engine: version, OS, CPUs, memory, storage driver and the container and image counts",
                InputSchema = McpSchema.Object(new JsonObject { ["host"] = HostProp() }),
                RequiredPermissions = read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, _, ct) => Json(await docker.InfoAsync(Optional(args, "host"), ct).ConfigureAwait(false))),
            },
            Lifecycle("start", "Start a container (nothing happens when it is running)"),
            Lifecycle("stop", "Stop a container (nothing happens when it is stopped)", McpToolAnnotations.Destructive),
            Lifecycle("restart", "Restart a container", McpToolAnnotations.Destructive),
            new()
            {
                Name = "docker_exec",
                Description = "Run a command inside a running container and return its output and exit code (not interactive; each stream is capped at 1 MB)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["container"] = ContainerProp(),
                    ["command"] = McpSchema.Property("array", "The command and its arguments, e.g. [\"ls\", \"-la\", \"/app\"]"),
                    ["user"] = McpSchema.Property("string", "Run as this user"),
                    ["workdir"] = McpSchema.Property("string", "Working directory"),
                    ["timeoutSeconds"] = McpSchema.Property("integer", "Give up after this many seconds (1-300, default 30)", 30),
                    ["host"] = HostProp(),
                }, "container", "command"),
                RequiredPermissions = [DockerPermissions.Exec],
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var options = new DockerExecOptions
                    {
                        Command = args["command"]?.DeepClone(),
                        User = args["user"]?.DeepClone(),
                        Workdir = Optional(args, "workdir") is { } workdir ? JsonValue.Create(workdir) : null,
                        TimeoutSeconds = McpSchema.GetInt64(args, "timeoutSeconds") is { } t ? JsonValue.Create(t) : null,
                    };
                    var result = await docker.ExecAsync(Optional(args, "host"), McpSchema.GetString(args, "container"), options, caller, ct).ConfigureAwait(false);
                    var text = $"exit code {result.ExitCode}\n{result.Stdout}{(result.Stderr.Length > 0 ? $"\n[stderr]\n{result.Stderr}" : "")}";
                    var structured = JsonSerializer.SerializeToNode(result, DockerJson.Options) as JsonObject;
                    return new McpToolResult { Text = text, Structured = structured, IsError = result.ExitCode != 0 };
                }),
            },
        ];
        return Task.FromResult(tools);
    }
}

using System.Text.Json.Nodes;
using Qodalis.Server.Security;
using Qodalis.Server.Services;

namespace Qodalis.Server.Mcp;

/// <summary>
/// The shell as tools, over <see cref="QdShellRunner"/> (one command without a terminal): <c>shell_run</c>, <c>shell_start</c>, <c>shell_read</c>
/// and <c>shell_stop</c>, all needing <c>shell:execute</c>. It has tools only where the runner is available (the shell on, in users or
/// anonymous mode). The MCP endpoint lists them only with <see cref="McpOptions.Shell"/>; the tool service has them either way.
/// </summary>
public sealed class ShellMcpToolProvider(QdShellRunner runner) : IMcpToolProvider
{
    /// <summary>The provider's name: what <see cref="McpOptions.Shell"/> filters on.</summary>
    public const string ProviderName = "shell";

    /// <inheritdoc />
    public string Name => ProviderName;

    /// <inheritdoc />
    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        if (!runner.Available()) return Task.FromResult<IReadOnlyList<McpToolDefinition>>([]);
        string[] required = [QdRoutePolicy.ShellExecute];
        JsonObject Command() => McpSchema.Property("string", "The command line, run by the server's shell (`sh -c`)");
        JsonObject Cwd() => McpSchema.Property("string", "Working directory (an existing directory; relative paths start at the shell's directory)");
        JsonObject Id() => McpSchema.Property("string", "The id `shell_start` returned");

        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "shell_run",
                Description = "Run one command in the server's shell, without a terminal, and wait for it: returns the exit code and the output (stdout and stderr together, at most 256 KiB: the first and the last part). It cannot read input. Ends after the timeout (default 60 s).",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["command"] = Command(),
                    ["cwd"] = Cwd(),
                    ["timeoutSeconds"] = new JsonObject { ["type"] = "integer", ["description"] = "Kill the command after this many seconds (default 60, at most 86400)", ["minimum"] = 1, ["maximum"] = 86400 },
                }, "command"),
                RequiredPermissions = required,
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = (args, ctx, ct) => GuardedAsync(async () =>
                {
                    var timeout = McpSchema.GetInt64(args, "timeoutSeconds") is { } s ? TimeSpan.FromSeconds(s) : (TimeSpan?)null;
                    var result = await runner.RunAsync(new ShellRunRequest(McpSchema.GetString(args, "command") ?? "", McpSchema.GetString(args, "cwd"), timeout), ctx.Principal, ct);
                    return McpToolResult.Ok(RunText(result), new JsonObject
                    {
                        ["exitCode"] = result.ExitCode, ["output"] = result.Output, ["truncated"] = result.Truncated, ["timedOut"] = result.TimedOut,
                    });
                }),
            },
            new()
            {
                Name = "shell_start",
                Description = "Start a command in the background (a server, a long build) and return its id; read its output with `shell_read`, end it with `shell_stop`.",
                InputSchema = McpSchema.Object(new JsonObject { ["command"] = Command(), ["cwd"] = Cwd() }, "command"),
                RequiredPermissions = required,
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = (args, ctx, _) => GuardedAsync(async () =>
                {
                    var id = await runner.StartAsync(new ShellRunRequest(McpSchema.GetString(args, "command") ?? "", McpSchema.GetString(args, "cwd")), ctx.Principal);
                    return McpToolResult.Ok($"Started: {id}", new JsonObject { ["id"] = id });
                }),
            },
            new()
            {
                Name = "shell_read",
                Description = "Read the output of a background command since the offset `after` (default 0), with the offset to continue from and whether it still runs.",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["id"] = Id(),
                    ["after"] = new JsonObject { ["type"] = "integer", ["description"] = "The `next` of the previous read (default 0: everything kept)", ["minimum"] = 0 },
                }, "id"),
                RequiredPermissions = required,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (args, ctx, _) => GuardedAsync(() =>
                {
                    var state = runner.Read(McpSchema.GetString(args, "id") ?? "", ctx.Principal, McpSchema.GetInt64(args, "after") ?? 0);
                    var head = state.Running ? "Running." : $"Ended, exit code: {(state.ExitCode?.ToString() ?? "killed")}.";
                    return Task.FromResult(McpToolResult.Ok($"{head} Next offset: {state.Next}\n\n{state.Output}", new JsonObject
                    {
                        ["output"] = state.Output, ["next"] = state.Next, ["running"] = state.Running, ["exitCode"] = state.ExitCode,
                    }));
                }),
            },
            new()
            {
                Name = "shell_stop",
                Description = "Kill a background command and everything it started.",
                InputSchema = McpSchema.Object(new JsonObject { ["id"] = Id() }, "id"),
                RequiredPermissions = required,
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = (args, ctx, _) => GuardedAsync(async () =>
                {
                    var id = McpSchema.GetString(args, "id") ?? "";
                    await runner.StopAsync(id, ctx.Principal);
                    return McpToolResult.Ok($"Stopped: {id}", new JsonObject { ["id"] = id, ["stopped"] = true });
                }),
            },
        ];
        return Task.FromResult(tools);
    }

    private static async Task<McpToolResult> GuardedAsync(Func<Task<McpToolResult>> call)
    {
        try
        {
            return await call();
        }
        catch (QdShellRunException ex)
        {
            return McpToolResult.Error($"{ex.Code}: {ex.Message}", ex.Code);
        }
    }

    private static string RunText(ShellRunResult r) => string.Join('\n',
        r.TimedOut ? "The command timed out and was killed." : r.ExitCode == null ? "The command was killed." : $"Exit code: {r.ExitCode}",
        r.Truncated ? "The output is cut: the first and the last part are shown." : null,
        "",
        r.Output).Replace("\n\n\n", "\n\n");
}

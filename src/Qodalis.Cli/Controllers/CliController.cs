using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Models;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Controllers;

/// <summary>
/// API v1 controller for CLI operations including command listing, execution, and server capabilities.
/// </summary>
[ApiController]
[Route("api/v1/qcli")]
public class CliController : ControllerBase
{
    private static readonly JsonSerializerOptions _jsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // Output blocks as the Node and Python servers write them ("·", not "\u00B7")
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly ICliCommandRegistry _registry;
    private readonly ICliCommandExecutorService _executor;
    private readonly ICliServerInfoService _serverInfo;
    private readonly ILogger<CliController> _logger;
    private readonly CliServerOptions _serverOptions;
    private readonly CliCommandUsage? _usage;
    private readonly ICliEventBus? _events;
    private readonly CliPromptBroker? _prompts;

    /// <summary>
    /// Initializes a new instance of <see cref="CliController"/>.
    /// </summary>
    /// <param name="registry">The command processor registry.</param>
    /// <param name="executor">The command executor service.</param>
    /// <param name="serverInfo">The server info service.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="serverOptions">Server options.</param>
    /// <param name="usage">The command execution counters (<c>GET commands/stats</c>).</param>
    /// <param name="eventBus">Publishes <c>command:executed</c> for the executions the executor does not run.</param>
    /// <param name="prompts">Holds the prompts of interactive streams; null: no prompts.</param>
    public CliController(
        ICliCommandRegistry registry,
        ICliCommandExecutorService executor,
        ICliServerInfoService serverInfo,
        ILogger<CliController> logger,
        CliServerOptions? serverOptions = null,
        CliCommandUsage? usage = null,
        ICliEventBus? eventBus = null,
        CliPromptBroker? prompts = null)
    {
        _prompts = prompts;
        _usage = usage;
        _events = eventBus;
        _serverOptions = serverOptions ?? new CliServerOptions();
        _registry = registry;
        _executor = executor;
        _serverInfo = serverInfo;
        _logger = logger;
    }

    /// <summary>
    /// Enforces the processor's declared <see cref="ICliCommandProcessor.RequiredPermissions"/> (every processor from
    /// the root to the resolved sub-command) for a signed-in caller. On a server without authentication a caller who is
    /// not signed in may run everything but the commands that install plugins or change settings
    /// (<see cref="CliCommandPermissions.SignInRequired"/>), unless the host set <see cref="CliServerOptions.AllowAnonymousAdmin"/>.
    /// </summary>
    private ObjectResult? CheckCommandPermissions(CliProcessCommand command)
    {
        var principal = HttpContext?.GetCliPrincipal();
        if (principal == null && _serverOptions.RequireAuthentication)
            return StatusCode(401, new { error = "unauthorized" });

        // Every processor on the path counts, not only the root and the resolved one
        var required = CliCommandPermissions.RequiredFor(_registry, command.Command, command.ChainCommands);
        if (principal == null)
        {
            var refused = CliCommandPermissions.RefusedAnonymously(_serverOptions, required);
            return refused.Count == 0 ? null : StatusCode(403, new { error = CliCommandPermissions.SignInRequiredMessage(refused) });
        }
        var missing = CliCommandPermissions.Missing(principal, required);
        return missing.Count == 0
            ? null
            : StatusCode(403, new { error = $"permission denied: {string.Join(", ", missing)}" });
    }

    /// <summary>
    /// Returns the current API version.
    /// </summary>
    [HttpGet("version")]
    public IActionResult GetVersion()
    {
        return Ok(new { Version = _serverInfo.ServerVersion });
    }

    /// <summary>
    /// Returns the server capabilities including OS, shell, and version information.
    /// </summary>
    [HttpGet("capabilities")]
    public IActionResult GetCapabilities()
    {
        return Ok(_serverInfo.GetCapabilities());
    }

    /// <summary>
    /// Returns all registered command processor descriptors.
    /// </summary>
    [HttpGet("commands")]
    public IActionResult GetCommands()
    {
        var descriptors = _registry.Processors.Select(_serverInfo.MapToDescriptor).ToList();
        var paged = CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        if (CliListPage.QueryOf(this).TryGetValue("q", out var q) && q.ToString().Length > 0)
            descriptors = [.. descriptors.Where(d => CliListPage.Matches(q, [d.Command, d.Description, d.Module, .. d.Aliases ?? [], .. d.RequiredPermissions ?? []]))];
        // without a page the answer is the array as before (the web CLI's plugins read it)
        if (!paged) return Ok(descriptors);
        return Ok(CliListPage.Of([.. descriptors.OrderBy(d => d.Command, StringComparer.Ordinal)], page, size));
    }

    /// <summary>
    /// How often each root command ran since the server started (through <c>execute</c>, <c>execute/stream</c> and
    /// MCP): executions, failures, mean duration in milliseconds and the last times; most executed first.
    /// </summary>
    [HttpGet("commands/stats")]
    public IActionResult GetCommandStats()
    {
        var usage = _usage;
        return Ok(new
        {
            since = FormatTime(usage?.Since ?? System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()),
            commands = (usage?.GetEntries() ?? []).Select(e => new
            {
                command = e.Command,
                known = e.Known,
                executions = e.Executions,
                failures = e.Failures,
                avgDuration = e.AvgDuration,
                lastExecutedAt = e.LastExecutedAt is { } executed ? FormatTime(executed) : null,
                lastFailedAt = e.LastFailedAt is { } failed ? FormatTime(failed) : null,
            }),
        });
    }

    private static string FormatTime(DateTime time) => Qodalis.Cli.Abstractions.Insights.TimeBuckets.Format(time);

    /// <summary>
    /// Executes a CLI command and returns the response.
    /// </summary>
    /// <param name="command">The command to execute.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    [HttpPost("execute")]
    public async Task<IActionResult> ExecuteAsync(
        [FromBody] CliProcessCommand command,
        CancellationToken cancellationToken)
    {
        _logger.LogDebug("Executing command: {Command}", command.Command);
        var denied = CheckCommandPermissions(command);
        if (denied != null) return denied;
        var response = await _executor.ExecuteAsync(command, cancellationToken);
        return Ok(response);
    }

    /// <summary>
    /// Executes a CLI command and streams the output as Server-Sent Events.
    /// </summary>
    /// <param name="command">The command to execute.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    [HttpPost("execute/stream")]
    public async Task ExecuteStream(
        [FromBody] CliProcessCommand command,
        CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stream executing command: {Command}", command.Command);

        var denied = CheckCommandPermissions(command);
        if (denied != null)
        {
            Response.StatusCode = denied.StatusCode ?? 403;
            await Response.WriteAsJsonAsync(denied.Value);
            return;
        }

        Response.ContentType = "text/event-stream";
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["Connection"] = "keep-alive";
        Response.Headers["X-Accel-Buffering"] = "no";

        async Task WriteEvent(string eventType, object data)
        {
            // For CliServerOutput, serialize as the base type so the [JsonPolymorphic]
            // type discriminator ("type": "text", etc.) is included in the JSON.
            var type = data is CliServerOutput ? typeof(CliServerOutput) : data.GetType();
            var json = System.Text.Json.JsonSerializer.Serialize(data, type, _jsonOptions);
            await Response.WriteAsync($"event: {eventType}\ndata: {json}\n\n");
            await Response.Body.FlushAsync();
        }

        // Executions the executor does not run (unknown, disabled, streaming processors) are counted here.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        bool? countedHere = null;
        CliStreamingOutput? output = null;
        var known = false;
        var failed = true;
        try
        {
            var processor = _registry.FindProcessor(command.Command, command.ChainCommands);
            known = processor != null;

            if (processor == null)
            {
                countedHere = true;
                await WriteEvent("error", new { message = $"Unknown command: {command.Command}" });
                return;
            }

            if (_executor.IsBlocked(processor))
            {
                countedHere = true;
                await WriteEvent("error", new { message = $"Command '{command.Command}' is currently disabled." });
                return;
            }

            int exitCode;

            if (processor is ICliOutputCommandProcessor outputProcessor)
            {
                countedHere = true;
                output = NewStreamingOutput(command, WriteEvent, cancellationToken);
                try
                {
                    exitCode = await outputProcessor.HandleOutputAsync(command, output, cancellationToken);
                }
                catch (Exception ex) when (ex is CliPromptUnavailableException or CliSessionUnavailableException)
                {
                    output.Error(ex.Message);
                    exitCode = 1;
                }
                await output.FlushAsync();
                failed = exitCode != 0;
            }
            else if (processor is ICliStreamCommandProcessor streamProcessor)
            {
                countedHere = true;
                // Blocks go through the output (row limit; downgrade for a v1 client), other values as they are
                output = NewStreamingOutput(command, WriteEvent, cancellationToken);
                exitCode = await streamProcessor.HandleStreamAsync(command, async value =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (value is CliServerOutput block) output.Emit(block);
                    else output.EmitRaw(value);
                    await output.FlushAsync();
                }, cancellationToken);
                await output.FlushAsync();
                failed = exitCode != 0;
            }
            else
            {
                countedHere = false;
                var response = await _executor.ExecuteAsync(command, cancellationToken);
                foreach (var block in response.Outputs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await WriteEvent("output", block);
                }
                exitCode = response.ExitCode;
            }

            await WriteEvent("done", new { exitCode });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await SettleAsync(output);
            // Client disconnected — silently end the stream
            _logger.LogDebug("Stream cancelled for command: {Command}", command.Command);
        }
        catch (Exception ex)
        {
            _logger.LogError("Stream execution failed: {Command}: {Failure}", command.Command, CliLogSafe.Failure(ex));
            await SettleAsync(output);
            await WriteEvent("error", new { message = $"Error executing command: {ex.Message}" });
        }
        finally
        {
            // Ends the prompt stream: a waiting prompt is cancelled and later answers get 404
            output?.Dispose();
            if (countedHere == true)
            {
                var duration = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                _usage?.Record(command.Command, known, duration, failed);
                await CliCommandEvents.PublishAsync(_events, command.Command, known, !failed, duration, HttpContext?.GetCliPrincipal());
            }
        }
    }

    private CliStreamingOutput NewStreamingOutput(CliProcessCommand command, Func<string, object, Task> send,
        CancellationToken cancellationToken) =>
        new(send, command.OutputVersion ?? 1, command.Interactive == true, command, _serverOptions.MaxTableRows,
            _prompts, HttpContext?.GetCliPrincipal()?.UserId,
            TimeSpan.FromSeconds(Math.Max(0, _serverOptions.PromptTimeoutSeconds)), cancellationToken, command.Sessions == true);

    /// <summary>Waits for the blocks already queued, so an <c>error</c> event never interleaves with them.</summary>
    private static async Task SettleAsync(CliStreamingOutput? output)
    {
        if (output == null) return;
        try
        {
            await output.FlushAsync();
        }
        catch
        {
            // The stream failed or was aborted: nothing more to send
        }
    }

    /// <summary>
    /// Answers a prompt of an interactive <c>/execute/stream</c> request (server output v2): <c>204</c>, or
    /// <c>404</c> for an unknown or finished stream or prompt, or a stream of another signed-in user.
    /// </summary>
    /// <param name="request"><c>{ streamId, id, value }</c> or <c>{ streamId, id, cancelled: true }</c>.</param>
    [HttpPost("execute/stream/answer")]
    public IActionResult AnswerPrompt([FromBody] CliPromptAnswerRequest request)
    {
        var answer = request.Cancelled == true || request.Value is not { } value
            ? Abstractions.Output.CliPromptAnswer.Cancel
            : new Abstractions.Output.CliPromptAnswer(false, value);
        var answered = _prompts?.TryAnswer(request.StreamId, request.Id, HttpContext?.GetCliPrincipal()?.UserId, answer) == true;
        return answered ? NoContent() : NotFound(new { error = "Unknown or finished prompt" });
    }
}

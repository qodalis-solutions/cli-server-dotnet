using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Restart;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Admin.Commands;

public sealed partial class CliAdminCommandProcessor
{
    /// <summary>
    /// The pending changes: a table Change, Source, Since (datetime) under a heading with their count, or a text when
    /// there are none.
    /// </summary>
    private static void WritePending(QdServerRestartStatus status, ICliOutput output)
    {
        if (status.Pending.Count == 0)
        {
            output.Text("No changes are waiting for a restart.");
            return;
        }
        output.Heading($"{status.Pending.Count} change(s) take effect after a restart", level: 2, icon: CliIcons.Refresh);
        output.Table(status.Pending.Select(p => new object?[] { p.Description, p.Source, p.Since }),
            [Col.Text("Change"), Col.Text("Source"), Col.DateTime("Since")]);
    }

    /// <summary>How the server restarts.</summary>
    private static string ModeText(QdServerRestartStatus status)
    {
        if (!status.Supported) return $"not supported ({status.Reason ?? "no mode"})";
        var how = status.Mode switch
        {
            QdServerRestartModes.Exit => $"exits for {status.Supervisor ?? "the supervisor"} to start it again",
            QdServerRestartModes.Self => "starts itself again",
            _ => "the host's handler",
        };
        return $"{status.Mode} ({how})";
    }

    private sealed class RestartStatusProcessor(IQdServerRestart restart) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "status";
        public override string Description { get; set; } =
            "Whether the server can restart itself, how, since when it runs, and the changes waiting for a restart";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];

        /// <summary>
        /// Output v2: a key-value Running since (datetime), Mode, Supported (bool); the pending changes; action Restart
        /// when some wait.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var status = restart.Status();
            if (Flag(command, "json"))
            {
                output.Text(JsonSerializer.Serialize(status, Json));
                return Task.FromResult(0);
            }
            output.KeyValue(
            [
                Entry("Running since", new CliTyped(status.StartedAt, CliColumnTypes.DateTime)),
                Entry("Mode", ModeText(status)),
                Entry("Supported", CliTyped.Bool(status.Supported)),
            ]);
            WritePending(status, output);
            if (status.Supported && status.Pending.Count > 0)
                output.Actions([new CliAction { Label = "Restart", Command = "admin restart" }]);
            return Task.FromResult(0);
        }
    }

    /// <summary>
    /// <c>admin restart [--yes] [--reason &lt;text&gt;]</c>: restarts the server (<c>server:restart</c>) after a confirm
    /// (<c>--yes</c> / <c>-y</c> answers it; a request that cannot answer prompts needs it). <c>admin restart status</c>
    /// needs only <c>admin:access</c>.
    /// </summary>
    private sealed class RestartProcessor : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        private readonly IQdServerRestart _restart;
        private readonly IServiceProvider _services;

        public RestartProcessor(IQdServerRestart restart, IServiceProvider services)
        {
            _restart = restart;
            _services = services;
            Processors = [new RestartStatusProcessor(restart)];
        }

        public override string Command { get; set; } = "restart";
        public override string Description { get; set; } =
            "Restarts the server after a confirm (--yes skips it; needs server:restart); restart status shows the changes waiting for it";
        public override string? Module { get; set; } = ModuleName;

        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor
            {
                Name = "yes",
                Aliases = ["y"],
                Description = "Restart without asking",
                Type = CommandParameterType.Boolean,
            },
            new CliCommandParameterDescriptor { Name = "reason", Description = "Why, kept in the audit log", Type = CommandParameterType.String },
        ];

        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("admin restart", "What is pending, then asks to restart"),
            new("admin restart --yes --reason \"apply CORS\"", "Restart now"),
            new("admin restart status", "Mode, supervisor, start time, pending changes"),
        ];

        /// <summary>
        /// Output v2: the pending changes (see <c>restart status</c>), a key-value Mode, then the confirm <c>Restart the
        /// server now?</c> (flag <c>yes</c>); a callout warning when restarting.
        /// </summary>
        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var status = _restart.Status();
            var caller = _services.GetService<IHttpContextAccessor>().GetQdPrincipal();
            // Checked here, not as RequiredPermissions: admin restart status needs only admin:access
            if (caller != null && !caller.Can(QdRoutePolicy.ServerRestart))
            {
                output.Error($"Error: forbidden: missing permission {QdRoutePolicy.ServerRestart}");
                return 1;
            }
            if (!status.Supported)
            {
                output.Error($"Error: restart not supported: {status.Reason}");
                WritePending(status, output);
                return 1;
            }
            WritePending(status, output);
            output.KeyValue([Entry("Mode", ModeText(status))]);
            var yes = Flag(command, "y") || await output.ConfirmAsync("Restart the server now?", flag: "yes");
            if (!yes)
            {
                output.Info("Not restarted.");
                return 0;
            }
            var reason = command.Args.TryGetValue("reason", out var raw) ? raw?.ToString()?.Trim() : null;
            try
            {
                var result = await _restart.RestartAsync(new QdServerRestartRequest
                {
                    Reason = string.IsNullOrEmpty(reason) ? null : reason,
                    Actor = caller != null ? new QdServerRestartActor(caller.UserId, caller.UserName) : null,
                    Via = "command",
                }, cancellationToken);
                var applied = result.Pending.Count > 0 ? $" to apply {result.Pending.Count} pending change(s)" : "";
                output.Callout("warning", "The connection drops and comes back once it runs again.",
                    title: $"Restarting the server{applied} ({status.Mode} mode)");
                return 0;
            }
            catch (QdServerRestartException ex)
            {
                output.Error($"Error: {ex.Message}");
                return 1;
            }
        }
    }
}

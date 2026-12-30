using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Controllers;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Admin.Commands;

// admin updates [check]: the available updates, as the Console's Updates tab (GET /updates, POST /updates/check)
public sealed partial class CliAdminCommandProcessor
{
    /// <summary><c>dashboard</c> -> <c>Console plugin</c>, <c>server</c> -> <c>server plugin</c>, <c>core</c> -> <c>server</c>.</summary>
    private static string KindText(QdUpdateItem item) =>
        item.Kind == "core" ? "server" : item.Kind == "server" ? "server plugin" : "Console plugin";

    /// <summary>The command that updates it here, or null (updated in code).</summary>
    private static string? UpdateCommand(QdUpdateItem item)
    {
        if (!item.CanUpdate || item.Source != QdUpdateSources.Marketplace) return null;
        return item.Kind == "server" ? $"admin plugins update {item.Name}" : $"admin console update {item.Name}";
    }

    /// <summary>How to update it: the command, else this platform's install command, else why it cannot be updated here.</summary>
    private static string HowText(QdUpdateItem item) =>
        UpdateCommand(item) ?? item.Install?.GetValueOrDefault(ServerPluginMarketplace.Platform) ?? item.Reason ?? "update in code";

    /// <summary>The <c>updates:read</c> (or <c>plugins:install</c>) check of <c>GET /updates</c>; an error text when refused.</summary>
    private static string? UpdatesRefused(IServiceProvider services) =>
        UpdatesController.CanRead(services.GetService<IHttpContextAccessor>().GetQdPrincipal())
            ? null
            : $"Error: forbidden: missing permission {QdRoutePolicy.UpdatesRead}";

    /// <summary>
    /// The result: a key-value Last checked (datetime), Updates (number); the last check's error as a callout; a table
    /// Kind, Name, Package, Current, Latest, Update with (each row that can be updated here opens its update command), or
    /// a success line; action Check now.
    /// </summary>
    private static void WriteUpdates(QdUpdatesResult result, ICliOutput output)
    {
        var items = result.ServerPlugins.Concat(result.ConsolePlugins).Concat(result.CodePlugins)
            .Concat(result.Server?.UpdateAvailable == true ? [result.Server] : []).ToList();
        var entries = new List<KeyValuePair<string, object?>>
        {
            Entry("Last checked", result.CheckedAt != null ? new CliTyped(IsoTime(result.CheckedAt), CliColumnTypes.DateTime) : "never"),
            Entry("Updates", CliTyped.Number(result.Count)),
        };
        if (result.Checking) entries.Add(Entry("Checking", CliTyped.Bool(true)));
        output.KeyValue(entries);
        if (!string.IsNullOrEmpty(result.Error)) output.Callout("warning", result.Error, title: "The last check failed");
        if (items.Count > 0)
        {
            var rows = items.Select(i => new object?[] { KindText(i), i.Name, i.Package, i.Current, i.Latest, HowText(i) }).ToList();
            output.Table(rows,
                [Col.Text("Kind"), Col.Text("Name"), Col.Text("Package"), Col.Text("Current"), Col.Text("Latest"), Col.Code("Update with")],
                new CliTableOptions { RowCommand = row => UpdateCommand(items[rows.IndexOf((object?[])row)]) });
        }
        else if (result.CheckedAt != null) output.Success("Everything is up to date.");
        else output.Info("Not checked yet: admin updates check asks the plugin store now.");
        output.Actions([new CliAction { Label = "Check now", Command = "admin updates check" }]);
    }

    /// <summary>
    /// <c>admin updates [check]</c>: the available updates of server and Console plugins (plugin store installs, plugins
    /// added in code) and the server package; <c>updates:read</c> or <c>plugins:install</c> on a protected server, like
    /// <c>GET /api/v1/qd/updates</c>.
    /// </summary>
    private sealed class UpdatesProcessor : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        private readonly UpdateChecker _checker;
        private readonly IServiceProvider _services;

        public UpdatesProcessor(UpdateChecker checker, IServiceProvider services)
        {
            _checker = checker;
            _services = services;
            Processors = [new UpdatesCheckProcessor(checker, services)];
        }

        public override string Command { get; set; } = "updates";
        public override string Description { get; set; } =
            "The available updates: server and Console plugins, plugins added in code, the server package; updates check checks now";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("admin updates", "The last check"),
            new("admin updates check", "Check now"),
        ];

        /// <summary>Output v2: the last check's result. <c>--json</c>: the result as <c>GET /updates</c>.</summary>
        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            if (UpdatesRefused(_services) is { } denied)
            {
                output.Error(denied);
                return 1;
            }
            var result = await _checker.CurrentAsync();
            if (Flag(command, "json")) output.Text(JsonSerializer.Serialize(result, RouteJson));
            else WriteUpdates(result, output);
            return 0;
        }
    }

    private sealed class UpdatesCheckProcessor(UpdateChecker checker, IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "check";
        public override string Description { get; set; } = "Checks the plugin store (and NuGet for the server package) for updates now, then lists them";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];

        /// <summary>Output v2: a progress <c>Checking for updates ...</c> done with <c>Checked.</c>, then the result as <c>admin updates</c>.</summary>
        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            if (UpdatesRefused(services) is { } denied)
            {
                output.Error(denied);
                return 1;
            }
            var quiet = Flag(command, "json");
            var progress = quiet ? null : output.Progress("Checking for updates ...");
            QdUpdatesResult result;
            try
            {
                result = await checker.CheckAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var text = $"Error: {(ex.Message.Length > 0 ? ex.Message : "update check failed")}";
                if (progress != null) progress.Fail(text);
                else output.Error(text);
                return 1;
            }
            progress?.Done("Checked.");
            if (quiet) output.Text(JsonSerializer.Serialize(result, RouteJson));
            else WriteUpdates(result, output);
            return 0;
        }
    }
}

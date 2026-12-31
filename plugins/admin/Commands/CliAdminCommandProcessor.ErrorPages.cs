using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.ErrorPages;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Admin.Commands;

// admin maintenance status|on|off and admin error-pages show|set|reset: the settings console / errorPages, written through the config service (validated, audited, config:write)
public sealed partial class CliAdminCommandProcessor
{
    private static readonly Dictionary<string, QdErrorPageStatus> PageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["notfound"] = QdErrorPageStatus.NotFound,
        ["noaccess"] = QdErrorPageStatus.Forbidden,
        ["servererror"] = QdErrorPageStatus.ServerError,
        ["maintenance"] = QdErrorPageStatus.Maintenance,
        ["maintenancepage"] = QdErrorPageStatus.Maintenance,
    };

    private static QdErrorPageStatus ParsePage(string? word)
    {
        QdErrorPageStatus? status = word != null && int.TryParse(word, out var number) && QdErrorPageText.Statuses.Contains((QdErrorPageStatus)number) ? (QdErrorPageStatus)number
            : word != null && PageNames.TryGetValue(word, out var named) ? named : null;
        return status ?? throw new InvalidOperationException("name the page: 404, 403, 500 or 503 (or notFound, noAccess, serverError, maintenancePage)");
    }

    /// <summary>Runs the body of an error-pages command; a failure is one error text and exit code 1.</summary>
    private static async Task<int> ErrorPageGuard(ICliOutput output, Func<Task> body)
    {
        try
        {
            await body();
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            output.Error(ex is QdConfigException config
                ? $"Error: {config.Message}{(config.Errors is { Count: > 0 } ? ": " + System.Text.Json.JsonSerializer.Serialize(config.Errors) : "")}"
                : $"Error: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Changes settings of the section <c>errorPages</c> as the caller of the terminal (a null value resets one).</summary>
    private static async Task ChangeErrorPages(IServiceProvider services, Dictionary<string, JsonNode?> changes, CancellationToken cancellationToken)
    {
        var config = services.GetService<IQdConfigService>() ?? throw new InvalidOperationException("the server has no configuration service");
        var context = QdConfigContexts.Of(services.GetService<IHttpContextAccessor>()?.HttpContext, services.GetRequiredService<QdServerOptions>(), "terminal");
        await config.UpdateAsync("console", "errorPages", new QdConfigUpdateRequest { Changes = changes }, context, cancellationToken);
    }

    private sealed class MaintenanceStatusProcessor(IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "status";
        public override bool? ReadOnly { get; set; } = true;
        public override string Description { get; set; } = "Whether maintenance is on (every site and unmatched address answers 503 while it is)";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } = [new("admin maintenance status", "On or off")];

        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var on = services.GetService<QdErrorPages>()?.IsMaintenance == true;
            if (Flag(command, "json")) output.Text(ToJson(new { maintenance = on }));
            else output.Text(on ? "Maintenance is ON: sites and unmatched addresses answer 503; /qd, /api and /ws keep working." : "Maintenance is off.");
            return Task.FromResult(0);
        }
    }

    private sealed class MaintenanceSwitchProcessor(IServiceProvider services, bool on) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = on ? "on" : "off";
        public override string Description { get; set; } = on ? "Turns maintenance on: sites and unmatched addresses answer 503 (needs config:write)" : "Turns maintenance off (needs config:write)";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [QdConfigPermissions.Write];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } = [new($"admin maintenance {(on ? "on" : "off")}", on ? "Every site answers the 503 page" : "Back to normal")];

        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
            ErrorPageGuard(output, async () =>
            {
                await ChangeErrorPages(services, new() { ["maintenance"] = JsonValue.Create(on) }, cancellationToken);
                output.Success(on ? "Maintenance is on: every site and unmatched address answers 503." : "Maintenance is off.");
            });
    }

    private sealed class MaintenanceProcessor : CliCommandProcessor, ICliOutputCommandProcessor
    {
        private readonly MaintenanceStatusProcessor _status;

        public MaintenanceProcessor(IServiceProvider services)
        {
            _status = new MaintenanceStatusProcessor(services);
            Processors = [_status, new MaintenanceSwitchProcessor(services, true), new MaintenanceSwitchProcessor(services, false)];
        }

        public override string Command { get; set; } = "maintenance";
        public override string Description { get; set; } = "Maintenance: status, on, off";
        public override string? Module { get; set; } = ModuleName;

        /// <summary><c>admin maintenance</c> alone: the status.</summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => _status.HandleOutputAsync(command, output, cancellationToken);
    }

    private sealed class ErrorPagesShowProcessor(IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "show";
        public override bool? ReadOnly { get; set; } = true;
        public override string Description { get; set; } = "Shows the pages the server answers itself: which are custom; with a page (404, 403, 500, 503) its HTML (admin error-pages show 404 [--default])";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = false;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
            [new CliCommandParameterDescriptor { Name = "default", Description = "The built-in page, not the custom one", Type = CommandParameterType.Boolean }, JsonParam];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } = [new("admin error-pages show 404", "The 404 page")];

        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
            ErrorPageGuard(output, () =>
            {
                var pages = services.GetService<QdErrorPages>() ?? throw new InvalidOperationException("the server has no error pages service");
                var word = QdValueHelpers.GetPositionals(command).FirstOrDefault();
                if (word == null)
                {
                    var rows = QdErrorPageText.Statuses.Select(s => (Status: (int)s, Setting: QdErrorPageText.SettingOf(s), Kind: pages.Custom?.Invoke(s) != null ? "custom" : "built-in")).ToList();
                    if (Flag(command, "json")) output.Text(ToJson(rows.Select(r => new { status = r.Status, setting = r.Setting, kind = r.Kind })));
                    else output.Table(rows.Select(r => new object?[] { r.Status, r.Setting, r.Kind }), [Col.Number("Status"), Col.Text("Setting"), Col.Text("Page")]);
                    return Task.CompletedTask;
                }
                var status = ParsePage(word);
                output.Text(Flag(command, "default") ? pages.DefaultPage(status) : pages.Custom?.Invoke(status) ?? pages.DefaultPage(status));
                return Task.CompletedTask;
            });
    }

    private sealed class ErrorPagesSetProcessor(IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "set";
        public override string Description { get; set; } =
            "Sets a page (needs config:write): admin error-pages set 404 --html <text> | --file <path in Files>; one HTML document, the tokens {{path}}, {{status}}, {{serverName}} and {{homeUrl}} are filled in";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [QdConfigPermissions.Write];
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor { Name = "html", Description = "The page as text", Type = CommandParameterType.String },
            new CliCommandParameterDescriptor { Name = "file", Description = "A file of Files with the page (needs files:read)", Type = CommandParameterType.String },
        ];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } = [new("admin error-pages set 404 --file /data/404.html", "The 404 page from a file of Files")];

        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
            ErrorPageGuard(output, async () =>
            {
                var status = ParsePage(QdValueHelpers.GetPositionals(command).FirstOrDefault());
                var text = command.Args.TryGetValue("html", out var h) ? h?.ToString() : null;
                var file = command.Args.TryGetValue("file", out var f) ? f?.ToString() : null;
                if (text != null && file != null) throw new InvalidOperationException("give --html or --file, not both");
                string html;
                if (file != null)
                {
                    var files = services.GetService<Qodalis.Server.Plugins.QdPluginServices>()?.Get<Qodalis.Server.FileSystem.FileService>(Qodalis.Server.FileSystem.FileService.ServiceName)
                        ?? throw new InvalidOperationException("the filesystem plugin is not loaded: --file reads a file of Files; use --html");
                    if (services.GetService<IHttpContextAccessor>().GetQdPrincipal() is { } caller && !caller.Can("files:read"))
                        throw new InvalidOperationException("forbidden: missing permission files:read");
                    var stat = await files.StatAsync(file, cancellationToken);
                    if (stat.Type != "file") throw new InvalidOperationException($"{file} is a folder");
                    html = Encoding.UTF8.GetString(await files.ReadBytesAsync(file, Math.Min(stat.Size, 512 * 1024), cancellationToken));
                }
                else html = text ?? throw new InvalidOperationException("usage: admin error-pages set <404|403|500|503> --html <text> | --file <path>");
                await ChangeErrorPages(services, new() { [QdErrorPageText.SettingOf(status)] = JsonValue.Create(html) }, cancellationToken);
                output.Success($"The {(int)status} page is set.");
            });
    }

    private sealed class ErrorPagesResetProcessor(IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "reset";
        public override string Description { get; set; } = "Puts the built-in page back (needs config:write): admin error-pages reset 404";
        public override string? Module { get; set; } = ModuleName;
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [QdConfigPermissions.Write];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } = [new("admin error-pages reset 404", "The built-in 404 page again")];

        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
            ErrorPageGuard(output, async () =>
            {
                var status = ParsePage(QdValueHelpers.GetPositionals(command).FirstOrDefault());
                await ChangeErrorPages(services, new() { [QdErrorPageText.SettingOf(status)] = null }, cancellationToken);
                output.Success($"The {(int)status} page is the built-in one again.");
            });
    }

    private sealed class ErrorPagesProcessor : CliCommandProcessor, ICliOutputCommandProcessor
    {
        private readonly ErrorPagesShowProcessor _show;

        public ErrorPagesProcessor(IServiceProvider services)
        {
            _show = new ErrorPagesShowProcessor(services);
            Processors = [_show, new ErrorPagesSetProcessor(services), new ErrorPagesResetProcessor(services)];
        }

        public override string Command { get; set; } = "error-pages";
        public override string Description { get; set; } = "The pages the server answers itself (404, 403, 500, 503): show, set, reset";
        public override string? Module { get; set; } = ModuleName;

        /// <summary><c>admin error-pages</c> alone: the list.</summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => _show.HandleOutputAsync(command, output, cancellationToken);
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Reports.ReportsPluginEntry), Id = "reports", Order = 70)]

namespace Qodalis.Server.Plugin.Reports;

/// <summary>
/// The reports plugin from the Console (or <c>qd.AddPlugin&lt;ReportsPluginEntry&gt;()</c>): reports on data providers, runs, exports, signed
/// links, schedules and delivery. Kept in memory unless <c>Qodalis.Server.Plugin.Reports.EfCore</c> sets a store. Uses the jobs plugin
/// (schedules), the messaging plugin (delivery), the data explorer (the <c>data-explorer</c> provider) and the audit plugin when they are there.
/// </summary>
public sealed class ReportsPluginEntry : IQdPluginEntry
{
    public IReadOnlyList<string>? Provides => ["reports"];

    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["jobs"] = "*", ["messaging"] = "*", ["audit"] = "*" };

    /// <summary>Its settings (code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "maxRows", Group = "Storage", Unit = "rows", Label = "Rows per dataset", Description = "A dataset is cut at this many rows", Type = QdConfigEntryTypes.Number, Default = 50000,
            Validation = new QdConfigValidation { Min = 1, Max = 1000000 },
        },
        new()
        {
            Key = "timeoutSeconds", Group = "Storage", Unit = "seconds", Label = "Run timeout (seconds)", Description = "A run's datasets stop after this long", Type = QdConfigEntryTypes.Number, Default = 60,
            Validation = new QdConfigValidation { Min = 1, Max = 3600 },
        },
        new()
        {
            Key = "runRetentionDays", Group = "Storage", Unit = "days", Label = "Run retention (days)", Description = "Stored runs and their files are deleted after this many days", Type = QdConfigEntryTypes.Number, Default = 30,
            Validation = new QdConfigValidation { Min = 1, Max = 3650 },
        },
        new()
        {
            Key = "filesDir", Group = "Storage", Placeholder = "/var/data/reports", Label = "Files folder", Description = "Where export files are kept; empty: <data dir>/reports/files", Type = QdConfigEntryTypes.String, Default = "",
            RequiresRestart = true, Validation = new QdConfigValidation { Max = 500 },
        },
        new()
        {
            Key = "linkSecret", Group = "Links", Label = "Link secret", Description = "Signs download links; empty: generated once and kept in the plugin's state folder",
            Type = QdConfigEntryTypes.Secret, RequiresRestart = true,
        },
        new()
        {
            Key = "publicBaseUrl", Label = "Public base URL", Description = "https://example.com: download links start with it; empty: the address of the request that makes the link",
            Type = QdConfigEntryTypes.String, Default = "", RequiresRestart = true, Validation = new QdConfigValidation { Max = 500 },
        },
        new()
        {
            Key = "definitionFiles", Group = "Definitions", Placeholder = "reports/*.json", Label = "Definition files", Description = "Report definition files (JSON) by path or glob (*, **); relative paths are under the server's data folder. Changes load without a restart",
            Type = QdConfigEntryTypes.StringList, Default = new System.Text.Json.Nodes.JsonArray(),
        },
        new()
        {
            Key = "definitionDirectory", Group = "Definitions", Placeholder = "reports", Label = "Definition folder", Description = "A folder whose *.json files are report definitions (a drop-in folder); relative paths are under the server's data folder",
            Type = QdConfigEntryTypes.String, Default = "", Validation = new QdConfigValidation { Max = 500 },
        },
        new()
        {
            Key = "definitionUrls", Group = "Definitions", Placeholder = "https://example.com/reports/sales.json", Label = "Definition URLs", Description = "https URLs of report definitions (public hosts only), refreshed every 15 minutes",
            Type = QdConfigEntryTypes.StringList, Default = new System.Text.Json.Nodes.JsonArray(),
        },
        new()
        {
            Key = "definitionUrlToken", Group = "Definitions", VisibleWhen = new QdConfigVisibleWhen { Key = "definitionUrls", NotEmpty = true }, Label = "Definition URL token", Description = "Sent as Authorization: Bearer to the definition URLs", Type = QdConfigEntryTypes.Secret,
        },
        new()
        {
            Key = "definitionMode", Group = "Definitions", VisibleWhen = new QdConfigVisibleWhen { Key = "definitionFiles", AnyOf = [new() { Key = "definitionFiles", NotEmpty = true }, new() { Key = "definitionDirectory", NotEmpty = true }, new() { Key = "definitionUrls", NotEmpty = true }] }, Label = "Definition mode", Description = "code: the reports of these sources are read-only and follow the source; seed: each is imported once as an editable report",
            Type = QdConfigEntryTypes.Enum, Default = "code", Validation = new QdConfigValidation { Options = ["code", "seed"] },
        },
    ];

    public void Register(QdPluginContext context)
    {
        var settings = context.BootSettings(new QdPluginSettingsOptions
        {
            Title = "Reports", Description = "Reports on data providers: runs, exports, signed links, schedules and delivery", Settings = [.. Settings],
        });
        context.Builder.AddReports(o =>
        {
            o.DataDir = context.ServerDataDir;
            o.StateDir = context.DataDir;
            if (settings.Text("filesDir") is { Length: > 0 } files) o.FilesDir = files;
            if (settings.Text("linkSecret") is { Length: > 0 } secret) o.LinkSecret = secret;
            if (settings.Text("publicBaseUrl") is { Length: > 0 } url) o.PublicBaseUrl = url;
            var (maxRows, timeout, days) = (o.MaxRows, o.TimeoutSeconds, o.RunRetentionDays);
            o.LiveSettings = () => new ReportsSettings
            {
                MaxRows = (int)settings.Number("maxRows", maxRows), TimeoutSeconds = (int)settings.Number("timeoutSeconds", timeout), RunRetentionDays = (int)settings.Number("runRetentionDays", days),
                DefinitionFiles = [.. settings.List("definitionFiles")], DefinitionDirectory = settings.Text("definitionDirectory"), DefinitionUrls = [.. settings.List("definitionUrls")],
                DefinitionUrlToken = settings.Text("definitionUrlToken"), DefinitionMode = settings.Text("definitionMode") is { Length: > 0 } mode ? mode : "code",
            };
        });
    }
}

/// <summary>The Console's Reports page (<c>@qodalis/console-module-reports</c>), in the Insights group.</summary>
public static class ReportsConsolePage
{
    public static readonly QdConsoleModule Module = new()
    {
        Id = "reports",
        Title = "Reports",
        Icon = "📊",
        Group = "insights",
        Order = 10,
        Permission = ReportsPermissions.Read,
        Widgets = [],
    };
}

internal sealed class ReportsCapabilities(ReportsService service) : IQdCapabilitiesContributor
{
    public IReadOnlyDictionary<string, object?> GetCapabilities() => service.Capabilities();
}

/// <summary>Registers the reports plugin.</summary>
public static class QdBuilderReportsExtensions
{
    /// <summary>
    /// Adds the reports plugin: the admin API (<c>/api/v1/qd/reports</c>), the signed file route (<c>/api/qd/reports/files</c>, anonymous),
    /// the <c>reports</c> commands, the MCP tools, the permissions, the schedule jobs and the Console's Reports page when the package carries its
    /// build. Reports are kept in memory unless a store package (<c>AddReportsEfCore</c>) sets one, in either order. Once per builder.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.AddReports(r =&gt; r.AddDataSource("app.stats", (p, ctx) =&gt; Task.FromResult(ExecutedDataset.Of(["day", "n"], rows))).UseDelivery&lt;MyDelivery&gt;());
    /// </code>
    /// </example>
    public static QdBuilder AddReports(this QdBuilder builder, Action<ReportsOptions>? configure = null)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(ReportsService))) return builder;
        var options = new ReportsOptions();
        configure?.Invoke(options);

        var assembly = typeof(ReportsService).Assembly;
        builder.AddInstalledPlugin(assembly);
        builder.AddEventsOnce(ReportsEvents.Source, ReportsEvents.Declare);
        builder.AddPermissionsOnce("reports", p => p.Group("Reports")
            .Add(ReportsPermissions.Read, "See reports, their runs and definitions, and favorite them")
            .Add(ReportsPermissions.Run, "Run reports and download their exports (reads the data sources with the plugin's access)")
            .Add(ReportsPermissions.Write, "Create, edit, import and delete reports, preview and compile queries")
            .Add(ReportsPermissions.Schedule, "Schedule reports and send them to people")
            .Add(ReportsPermissions.Admin, "Handler data sources in reports, report settings"));
        // any signed-in caller with reports:read reaches the API; the service checks run, write, schedule and admin per action
        builder.AddRoutePermission(ReportsController.Prefix, ReportsPermissions.Read, ReportsPermissions.Read);
        builder.AddPublicRoute(ReportsService.FilesPrefix);
        // reports: the reports the caller may see, by id with the title; reports.formats: the formats the server makes (csv, xlsx, pdf...), those only a worker makes marked
        builder.AddChoiceProvider("reports", async request =>
        {
            if (builder.RuntimeServices?.GetService<ReportsService>() is not { } reports) return [];
            var who = request.Caller?.Caller;
            var caller = request.Caller == null ? ReportsCaller.System() : new ReportsCaller { Name = who?.UserName, UserId = who?.UserId, SignedIn = who != null, Can = request.Caller.HasPermission };
            var (items, _) = await reports.ListReportsAsync(string.IsNullOrWhiteSpace(request.Q) ? null : request.Q.Trim(), null, null, false, 1, 50, caller);
            return items.Select(r => new Qodalis.Server.Abstractions.Config.QdConfigChoice
            {
                Value = r.Id, Label = string.IsNullOrEmpty(r.Title) ? r.Id : r.Title, Description = r.Id, Group = string.IsNullOrEmpty(r.Category) ? null : r.Category,
            }).ToList();
        }, new Qodalis.Server.Abstractions.Config.QdChoiceProviderOptions { Permission = [ReportsPermissions.Read], Replace = true });
        builder.AddChoiceProvider("reports.formats", request =>
        {
            if (builder.RuntimeServices?.GetService<ReportsService>() is not { } reports) return Task.FromResult<IReadOnlyList<Qodalis.Server.Abstractions.Config.QdConfigChoice>>([]);
            var (formats, queued) = reports.FormatChoices();
            IReadOnlyList<Qodalis.Server.Abstractions.Config.QdConfigChoice> list =
            [
                .. formats.Select(f => new Qodalis.Server.Abstractions.Config.QdConfigChoice { Value = f.Format, Label = string.IsNullOrEmpty(f.Title) ? f.Format : f.Title }),
                .. queued.Select(f => new Qodalis.Server.Abstractions.Config.QdConfigChoice { Value = f, Label = f, Badge = "worker" }),
            ];
            return Task.FromResult(list);
        }, new Qodalis.Server.Abstractions.Config.QdChoiceProviderOptions { Permission = [ReportsPermissions.Read], Replace = true });

        builder.Services.AddSingleton(options);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IReportsStore, InMemoryReportsStore>();
        builder.Services.AddSingleton<ReportsService>();
        builder.Services.AddSingleton<IQdReports>(sp => sp.GetRequiredService<ReportsService>());
        // The flow step reports.generate, collected by the flows plugin when it is mounted (this plugin does not reference it)
        builder.Services.AddSingleton<Qodalis.Server.Abstractions.Flows.IFlowStepProvider>(sp => new ReportsFlowSteps(() => sp.GetRequiredService<ReportsService>()));
        builder.Services.AddSingleton<IQdCapabilitiesContributor, ReportsCapabilities>();
        builder.Services.AddSingleton<Qodalis.Server.Abstractions.Health.IQdAttentionProvider, ReportsAttentionProvider>();
        builder.Services.AddHostedService<ReportsBackground>();
        builder.AddProcessor<ReportsCommands>();
        builder.Services.AddMcpToolProvider<ReportsMcpToolProvider>();
        builder.AddApplicationPart(assembly);
        // The Console's Reports page, when the package carries its build (the module may not be built yet)
        builder.AddConsoleModule(ReportsConsolePage.Module, assembly);
        return builder;
    }

    /// <summary>Uses <typeparamref name="T"/> (constructed through DI, singleton) as the reports store, before or after <see cref="AddReports"/>.</summary>
    public static QdBuilder SetReportsStore<T>(this QdBuilder builder) where T : class, IReportsStore
    {
        builder.Services.RemoveAll<IReportsStore>();
        builder.Services.AddSingleton<IReportsStore, T>();
        return builder;
    }
}

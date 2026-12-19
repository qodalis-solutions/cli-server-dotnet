using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Reports;
using Qodalis.Cli.Plugin.Reports.Pdf;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(ReportsPdfPluginEntry), Id = "reports-pdf", Order = 71)]

namespace Qodalis.Cli.Plugin.Reports.Pdf;

/// <summary>
/// The <c>pdf</c> and <c>png</c> exporters as a plugin (<c>cli.AddPlugin&lt;ReportsPdfPluginEntry&gt;()</c>): needs the reports plugin,
/// loads after it (order 71). The settings are read while the server starts.
/// </summary>
public sealed class ReportsPdfPluginEntry : ICliPluginEntry
{
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["reports"] = "*" };

    /// <summary>Its settings (code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<CliConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "chromiumPath", Label = "Chromium path", Description = "The Chromium or Chrome executable; empty: Playwright's managed Chromium", Type = CliConfigEntryTypes.String,
            Default = "", RequiresRestart = true, Validation = new CliConfigValidation { Max = 500 },
        },
        new()
        {
            Key = "pageSize", Label = "Page size", Description = "Paper size of the PDF", Type = CliConfigEntryTypes.Enum, Default = "A4", RequiresRestart = true,
            Validation = new CliConfigValidation { Options = [.. ReportsPdfOptions.PageSizes] },
        },
        new() { Key = "landscape", Label = "Landscape", Description = "Print landscape instead of portrait", Type = CliConfigEntryTypes.Boolean, Default = false, RequiresRestart = true },
        new()
        {
            Key = "maxConcurrent", Label = "Max concurrent", Description = "Pages rendered at once (PDF and PNG exports wait for a free slot)", Type = CliConfigEntryTypes.Number, Default = 2,
            RequiresRestart = true, Validation = new CliConfigValidation { Min = 1, Max = 8 },
        },
    ];

    public void Register(CliPluginContext context)
    {
        var settings = context.BootSettings(new CliPluginSettingsOptions
        {
            Title = "Reports: PDF", Description = "PDF and PNG export through headless Chromium", Settings = [.. Settings],
        });
        context.Builder.AddReportsPdf(o =>
        {
            if (settings.Text("chromiumPath") is { Length: > 0 } path) o.ChromiumPath = path;
            if (ReportsPdfOptions.NormalizePageSize(settings.Text("pageSize")) is { } size) o.PageSize = size;
            o.Landscape = settings.Flag("landscape", o.Landscape);
            o.MaxConcurrent = (int)settings.Number("maxConcurrent", o.MaxConcurrent);
        });
    }
}

public static class ReportsPdfExtensions
{
    /// <summary>
    /// Adds the <c>pdf</c> and <c>png</c> exporters to the reports plugin (it picks up every <see cref="IReportExporter"/> of the
    /// services). The browser starts with the first export and closes when the host stops. Once per builder.
    /// </summary>
    public static CliBuilder AddReportsPdf(this CliBuilder builder, Action<ReportsPdfOptions>? configure = null)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(PdfBrowser))) return builder;
        var options = new ReportsPdfOptions();
        configure?.Invoke(options);
        builder.AddInstalledPlugin(typeof(PdfBrowser).Assembly);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<PdfBrowser>();
        builder.Services.AddSingleton<IReportExporter, PdfReportExporter>();
        builder.Services.AddSingleton<IReportExporter, PngReportExporter>();
        return builder;
    }
}

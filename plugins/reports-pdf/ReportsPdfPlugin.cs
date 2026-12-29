using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Plugin.Reports.Pdf;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(ReportsPdfPluginEntry), Id = "reports-pdf", Order = 71)]

namespace Qodalis.Server.Plugin.Reports.Pdf;

/// <summary>
/// The <c>pdf</c> and <c>png</c> exporters as a plugin (<c>qd.AddPlugin&lt;ReportsPdfPluginEntry&gt;()</c>): needs the reports plugin,
/// loads after it (order 71). The settings are read while the server starts.
/// </summary>
public sealed class ReportsPdfPluginEntry : IQdPluginEntry
{
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["reports"] = "*" };

    /// <summary>Its settings (code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "chromiumPath", Label = "Chromium path", Description = "The Chromium or Chrome executable; empty: Playwright's managed Chromium", Type = QdConfigEntryTypes.String,
            Default = "", RequiresRestart = true, Validation = new QdConfigValidation { Max = 500 },
        },
        new()
        {
            Key = "pageSize", Label = "Page size", Description = "Paper size of the PDF", Type = QdConfigEntryTypes.Enum, Default = "A4", RequiresRestart = true,
            Validation = new QdConfigValidation { Options = [.. ReportsPdfOptions.PageSizes] },
        },
        new() { Key = "landscape", Label = "Landscape", Description = "Print landscape instead of portrait", Type = QdConfigEntryTypes.Boolean, Default = false, RequiresRestart = true },
        new()
        {
            Key = "maxConcurrent", Label = "Max concurrent", Description = "Pages rendered at once (PDF and PNG exports wait for a free slot)", Type = QdConfigEntryTypes.Number, Default = 2,
            RequiresRestart = true, Validation = new QdConfigValidation { Min = 1, Max = 8 },
        },
    ];

    public void Register(QdPluginContext context)
    {
        var settings = context.BootSettings(new QdPluginSettingsOptions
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
    public static QdBuilder AddReportsPdf(this QdBuilder builder, Action<ReportsPdfOptions>? configure = null)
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

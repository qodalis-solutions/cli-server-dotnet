using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Plugin.Reports.Xlsx;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(ReportsXlsxPluginEntry), Id = "reports-xlsx", Order = 71)]

namespace Qodalis.Server.Plugin.Reports.Xlsx;

/// <summary>
/// The <c>xlsx</c> exporter as a plugin (<c>qd.AddPlugin&lt;ReportsXlsxPluginEntry&gt;()</c>): needs the reports plugin, loads after it (order 71).
/// </summary>
public sealed class ReportsXlsxPluginEntry : IQdPluginEntry
{
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["reports"] = "*" };

    public void Register(QdPluginContext context) => context.Builder.AddReportsXlsx();
}

public static class ReportsXlsxExtensions
{
    /// <summary>
    /// Adds the <c>xlsx</c> exporter to the reports plugin (it picks up every <see cref="IReportExporter"/> of the services).
    /// Once per builder.
    /// </summary>
    public static QdBuilder AddReportsXlsx(this QdBuilder builder)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(IReportExporter) && d.ImplementationType == typeof(XlsxReportExporter))) return builder;
        builder.AddInstalledPlugin(typeof(XlsxReportExporter).Assembly);
        builder.Services.AddSingleton<IReportExporter, XlsxReportExporter>();
        return builder;
    }
}

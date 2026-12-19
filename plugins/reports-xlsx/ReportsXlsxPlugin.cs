using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Reports;
using Qodalis.Cli.Plugin.Reports.Xlsx;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(ReportsXlsxPluginEntry), Id = "reports-xlsx", Order = 71)]

namespace Qodalis.Cli.Plugin.Reports.Xlsx;

/// <summary>
/// The <c>xlsx</c> exporter as a plugin (<c>cli.AddPlugin&lt;ReportsXlsxPluginEntry&gt;()</c>): needs the reports plugin, loads after it (order 71).
/// </summary>
public sealed class ReportsXlsxPluginEntry : ICliPluginEntry
{
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["reports"] = "*" };

    public void Register(CliPluginContext context) => context.Builder.AddReportsXlsx();
}

public static class ReportsXlsxExtensions
{
    /// <summary>
    /// Adds the <c>xlsx</c> exporter to the reports plugin (it picks up every <see cref="IReportExporter"/> of the services).
    /// Once per builder.
    /// </summary>
    public static CliBuilder AddReportsXlsx(this CliBuilder builder)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(IReportExporter) && d.ImplementationType == typeof(XlsxReportExporter))) return builder;
        builder.AddInstalledPlugin(typeof(XlsxReportExporter).Assembly);
        builder.Services.AddSingleton<IReportExporter, XlsxReportExporter>();
        return builder;
    }
}

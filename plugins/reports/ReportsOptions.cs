using Qodalis.Cli.Abstractions.Reports;

namespace Qodalis.Cli.Plugin.Reports;

/// <summary>What other code uses of the reports plugin (DI: <c>ICliReports</c>): add reports, data sources, providers and exporters, run a report.</summary>
public interface ICliReports
{
    /// <summary>Adds (or replaces) a code report.</summary>
    void Add(ReportDefinition definition);

    /// <summary>Adds a data source of the built-in <c>code</c> provider (<c>source: { provider: "code", source: id }</c>).</summary>
    void AddDataSource(string id, ReportDataSourceHandler handler, ReportSourceInfo? info = null);

    /// <summary>Adds a data provider; one with the same id replaces the earlier (logged).</summary>
    void AddDataProvider(IReportDataProvider provider);

    void AddExporter(IReportExporter exporter);

    Task<ReportRun> RunAsync(string id, IReadOnlyDictionary<string, object?> parameters, string? user = null, CancellationToken cancellationToken = default);
}

/// <summary>The code options of the reports plugin: settings (defaults of the Console's), reports, data sources, providers, exporters and the delivery hook.</summary>
public sealed class ReportsOptions
{
    public int MaxRows { get; set; } = 50_000;
    public int TimeoutSeconds { get; set; } = 60;
    public int RunRetentionDays { get; set; } = 30;

    /// <summary>Export files; empty: <c>&lt;dataDir&gt;/reports/files</c>.</summary>
    public string? FilesDir { get; set; }

    /// <summary>HMAC key of download links; empty: generated once and kept in the plugin's state.</summary>
    public string? LinkSecret { get; set; }

    /// <summary><c>https://example.com</c>: signed links are this plus the files path; empty: the request's origin.</summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>Whether this process runs the background work (schedule jobs, the retention cleanup). False in an API process whose worker runs the schedules.</summary>
    public bool Background { get; set; } = true;

    internal List<ReportDefinition> Reports { get; } = [];
    internal List<(string Id, ReportDataSourceHandler Handler, ReportSourceInfo? Info)> DataSources { get; } = [];
    internal List<IReportDataProvider> Providers { get; } = [];
    internal List<IReportExporter> Exporters { get; } = [];
    internal Type? DeliveryType { get; set; }
    internal ICliReportDelivery? DeliveryInstance { get; set; }
    /// <summary>The server's data directory (files default under it).</summary>
    internal string? DataDir { get; set; }

    /// <summary>The plugin's own state directory (the generated link secret lives there).</summary>
    internal string? StateDir { get; set; }

    /// <summary>The settings as the Console has them now (read on every run); null: the values above.</summary>
    internal Func<ReportsSettings>? LiveSettings { get; set; }

    public ReportsOptions AddReport(ReportDefinition definition)
    {
        Reports.Add(definition);
        return this;
    }

    public ReportsOptions AddDataSource(string id, ReportDataSourceHandler handler, ReportSourceInfo? info = null)
    {
        DataSources.Add((id, handler, info));
        return this;
    }

    public ReportsOptions AddDataProvider(IReportDataProvider provider)
    {
        Providers.Add(provider);
        return this;
    }

    public ReportsOptions AddExporter(IReportExporter exporter)
    {
        Exporters.Add(exporter);
        return this;
    }

    /// <summary>The host's own delivery of scheduled runs (<c>delivery: { kind: "hook" }</c>), constructed through DI.</summary>
    public ReportsOptions UseDelivery<T>() where T : class, ICliReportDelivery
    {
        DeliveryType = typeof(T);
        return this;
    }

    public ReportsOptions UseDelivery(ICliReportDelivery delivery)
    {
        DeliveryInstance = delivery;
        return this;
    }
}

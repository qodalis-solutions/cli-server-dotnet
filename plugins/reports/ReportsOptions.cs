using System.Reflection;
using Microsoft.Extensions.Configuration;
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

    /// <summary>
    /// Adds a definition source. Before the plugin started it joins the others; after, it is loaded at once with reload semantics (a fault is
    /// recorded on the source, the previous set stays) and watched. The task completes when that first load did.
    /// </summary>
    Task AddDefinitionSourceAsync(IReportDefinitionSource source, bool failOnError = false);

    /// <summary>The same without waiting: a fault is logged and shown on the source.</summary>
    void AddDefinitionSource(IReportDefinitionSource source, bool failOnError = false);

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

    /// <summary>Milliseconds between looks at the work handed to this process (default 5000; 0: no timer, <c>ProcessWorkAsync()</c> by hand).</summary>
    public int WorkPollMilliseconds { get; set; } = 5000;

    /// <summary>Milliseconds between looks at a run handed to a worker, for a caller that waits for it (default 1000).</summary>
    public int WaitPollMilliseconds { get; set; } = 1000;

    /// <summary>This process's id in the workers' heartbeat (default: random).</summary>
    public string? WorkerId { get; set; }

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

    /// <summary>The definition sources of the host (section 3 of the definition sources contract), built when the plugin starts.</summary>
    internal List<DefinitionSourceRegistration> DefinitionSources { get; } = [];

    /// <summary>How long a source's change signals are collected before it reloads.</summary>
    internal int DefinitionDebounceMilliseconds { get; set; } = 500;

    /// <summary>Adds a source of report definitions; its reports are validated like <see cref="AddReport"/>'s.</summary>
    /// <param name="failOnError">Whether a fault at start stops the server (false: it is logged and the source's reports are left out).</param>
    public ReportsOptions AddDefinitionSource(IReportDefinitionSource source, bool failOnError = true)
    {
        DefinitionSources.Add(new(_ => source, failOnError));
        return this;
    }

    /// <summary>Adds a source made through DI (a singleton of its own).</summary>
    public ReportsOptions AddDefinitionSource<T>(bool failOnError = true) where T : class, IReportDefinitionSource
    {
        DefinitionSources.Add(new(sp => Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance<T>(sp), failOnError));
        return this;
    }

    /// <summary>
    /// Definitions from a configuration section: each child is one definition (appsettings, environment variables with <c>__</c>, a secret store; a
    /// child may also hold the definition as a JSON text). Reloads when the configuration does.
    /// </summary>
    public ReportsOptions AddDefinitionsFromConfiguration(IConfiguration section, string? id = null, ReportDefinitionMode mode = ReportDefinitionMode.Code, bool failOnError = true)
    {
        DefinitionSources.Add(new(_ => new ConfigurationDefinitionSource(CheckId(id, "configuration"), _s => section, mode), failOnError));
        return this;
    }

    /// <summary>The same from the host's own configuration (<c>Qcli:Reports:Definitions</c> by default).</summary>
    public ReportsOptions AddDefinitionsFromConfiguration(string sectionPath = "Qcli:Reports:Definitions", string? id = null, ReportDefinitionMode mode = ReportDefinitionMode.Code, bool failOnError = true)
    {
        DefinitionSources.Add(new(_ => new ConfigurationDefinitionSource(CheckId(id, "configuration"), sp => sp.GetService(typeof(IConfiguration)) is IConfiguration c ? c.GetSection(sectionPath) : throw new InvalidOperationException("there is no IConfiguration in the host"), mode), failOnError));
        return this;
    }

    /// <summary>Definition files by path or glob (<c>*</c>, <c>**</c>), relative to <paramref name="baseDir"/> (default: the content root). A change reloads them.</summary>
    public ReportsOptions AddDefinitionFiles(IEnumerable<string> patterns, string? baseDir = null, string? id = null, ReportDefinitionMode mode = ReportDefinitionMode.Code, bool failOnError = true)
    {
        var list = patterns.ToList();
        DefinitionSources.Add(new(_ => new FilesDefinitionSource(CheckId(id, "files"), list, baseDir, mode), failOnError));
        return this;
    }

    /// <summary>Every <c>*.json</c> of a folder (a drop-in folder), relative to the content root unless absolute.</summary>
    public ReportsOptions AddDefinitionDirectory(string directory, bool recursive = false, string? id = null, ReportDefinitionMode mode = ReportDefinitionMode.Code, bool failOnError = true)
    {
        DefinitionSources.Add(new(_ => new DirectoryDefinitionSource(CheckId(id, "directory"), directory, recursive, null, mode), failOnError));
        return this;
    }

    /// <summary>Definitions shipped inside an assembly: its manifest resources ending <c>.report.json</c> (and starting with <paramref name="prefix"/> when given).</summary>
    public ReportsOptions AddEmbeddedDefinitions(Assembly assembly, string? prefix = null, string? id = null, ReportDefinitionMode mode = ReportDefinitionMode.Code, bool failOnError = true)
    {
        DefinitionSources.Add(new(_ => new EmbeddedDefinitionSource(id == null ? $"embedded.{ReportsSourceNames.Sanitize(assembly.GetName().Name ?? "assembly")}" : CheckId(id, ""), assembly, prefix, mode), failOnError));
        return this;
    }

    /// <summary>
    /// Definitions from an https URL (public hosts only, no redirects, 15 seconds, 1 MB, as <c>reports import --url</c>), refreshed every
    /// <paramref name="refreshMinutes"/> (default 15, at least 1). The last good copy serves while the URL is down at start.
    /// </summary>
    public ReportsOptions AddDefinitionUrl(string url, double refreshMinutes = 15, IReadOnlyDictionary<string, string>? headers = null, string? id = null, ReportDefinitionMode mode = ReportDefinitionMode.Code, bool failOnError = false)
    {
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
        DefinitionSources.Add(new(_ => new UrlDefinitionSource(id == null ? $"url.{ReportsSourceNames.Sanitize(host)}" : CheckId(id, ""), url, TimeSpan.FromMinutes(refreshMinutes), headers, mode), failOnError));
        return this;
    }

    private static string CheckId(string? id, string fallback)
    {
        if (id == null) return fallback;
        if (!ReportsModel.IdPattern().IsMatch(id)) throw new ArgumentException($"\"{id}\" is not a valid source id (^[a-z0-9][a-z0-9._-]{{0,63}}$)");
        return id;
    }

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

/// <summary>A definition source added in code: made when the plugin starts (it may need DI).</summary>
internal sealed record DefinitionSourceRegistration(Func<IServiceProvider, IReportDefinitionSource> Create, bool FailOnError);

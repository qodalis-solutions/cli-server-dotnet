using System.Text.Json.Nodes;

namespace Qodalis.Cli.Abstractions.Reports;

/// <summary>Rows a shipped report's data source answers: the column keys and the rows (arrays of cells).</summary>
public sealed record CliReportRows(IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows);

/// <summary>A data source of a shipped report: <c>parameters</c> holds every report parameter (a dateRange <c>range</c> as <c>{ from, to }</c> ISO text).</summary>
public delegate Task<CliReportRows> CliReportHandler(IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken);

/// <summary>What the reports plugin gives a contributor: it adds reports and the data sources they read.</summary>
public interface ICliReportsRegistrar
{
    /// <summary>Adds a code report (a report definition as JSON: parameters, datasets, blocks; its datasets read provider <c>code</c>).</summary>
    void AddReport(JsonObject definition);

    /// <summary>Adds a data source of the <c>code</c> provider.</summary>
    void AddDataSource(string id, CliReportHandler handler);
}

/// <summary>
/// How a plugin ships reports without referencing the reports plugin: it registers an implementation in DI
/// (<c>services.AddSingleton&lt;ICliReportContributor, MyReports&gt;()</c>) and the reports plugin, when it is mounted, calls
/// <see cref="AddReports"/> once at start.
/// </summary>
public interface ICliReportContributor
{
    void AddReports(ICliReportsRegistrar reports);
}

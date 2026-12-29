using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.DataExplorer.Mssql.MssqlPluginEntry), Id = "data-explorer-mssql", Order = CliPluginOrder.Source)]

namespace Qodalis.Cli.Plugin.DataExplorer.Mssql;

/// <summary>
/// The SQL Server source type of the data explorer, installed from the Console (or <c>cli.AddPlugin&lt;MssqlPluginEntry&gt;()</c>). It registers a source type and a connection tester and has no settings: the
/// sources themselves are made in the Console or with <c>data sources add</c>, each on a connection by name. The settings it had (one source) are converted once into a connection and a stored source of the
/// same name, and code options (<c>new { ... }</c> under the old keys) become a code connection and a code source. Loads after the data explorer's own entry.
/// </summary>
public sealed class MssqlPluginEntry : ICliPluginEntry
{
    /// <summary>
    /// The data explorer's own plugin is optional (a source works without it; with it, its rules apply): loaded first
    /// when present.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["data-explorer"] = "*" };

    /// <summary>Its settings: none. A source is made in the Console or with <c>data sources add</c> and names a connection.</summary>
    public static IReadOnlyList<CliConfigSettingDefinition> Settings => [];

    /// <summary>What opens a source on a SQL Server connection.</summary>
    public static DataExplorerSourceType SourceType { get; } = new()
    {
        Type = "mssql",
        Title = "SQL Server",
        ConnectionTypes = ["mssql"],
        Language = DataExplorerLanguage.Sql,
        Dialect = DataExplorerDialect.Mssql,
        Kind = DataExplorerKind.Relational,
        DefaultOutputFormat = DataExplorerOutputFormat.Table,
        Create = (connection, _) => new MssqlDataExplorerProvider(CliDataExplorerSourceTypes.ConnectionStringOf(connection)),
        Check = provider => CliDataExplorerSourceTypes.ProbeProviderAsync(provider, SourceType!, "SELECT @@VERSION"),
    };

    /// <summary>What the per-plugin upgrade converts: the old keys of the one source this plugin used to be.</summary>
    public static CliLegacySourceDeclaration LegacySource { get; } = new()
    {
        NameFrom = "name",
        NameDefault = "mssql",
        DescriptionFrom = "description",
        Options = new Dictionary<string, string> { ["readOnly"] = "readOnly", ["timeoutMs"] = "timeoutMs", ["maxRows"] = "maxRows" },
        Connection = new CliConnectionLegacy { From = "connectionString", Type = "mssql", NameFrom = "name" },
    };

    public void Register(CliPluginContext context) =>
        context.AddDataExplorerSourceType("Data explorer: SQL Server", "A SQL Server source type of the data explorer", SourceType, LegacySource, "mssql", "SQL Server database");
}

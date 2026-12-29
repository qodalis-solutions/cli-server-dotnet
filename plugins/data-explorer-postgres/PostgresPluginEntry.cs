using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.DataExplorer.Postgres.PostgresPluginEntry), Id = "data-explorer-postgres", Order = QdPluginOrder.Source)]

namespace Qodalis.Server.Plugin.DataExplorer.Postgres;

/// <summary>
/// The PostgreSQL source type of the data explorer, installed from the Console (or <c>qd.AddPlugin&lt;PostgresPluginEntry&gt;()</c>). It registers a source type and a connection tester and has no settings: the
/// sources themselves are made in the Console or with <c>data sources add</c>, each on a connection by name. The settings it had (one source) are converted once into a connection and a stored source of the
/// same name, and code options (<c>new { ... }</c> under the old keys) become a code connection and a code source. Loads after the data explorer's own entry.
/// </summary>
public sealed class PostgresPluginEntry : IQdPluginEntry
{
    /// <summary>
    /// The data explorer's own plugin is optional (a source works without it; with it, its rules apply): loaded first
    /// when present.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["data-explorer"] = "*" };

    /// <summary>Its settings: none. A source is made in the Console or with <c>data sources add</c> and names a connection.</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings => [];

    /// <summary>What opens a source on a PostgreSQL connection.</summary>
    public static DataExplorerSourceType SourceType { get; } = new()
    {
        Type = "postgres",
        Title = "PostgreSQL",
        ConnectionTypes = ["postgres"],
        Language = DataExplorerLanguage.Sql,
        Dialect = DataExplorerDialect.Postgres,
        Kind = DataExplorerKind.Relational,
        DefaultOutputFormat = DataExplorerOutputFormat.Table,
        Create = (connection, _) => new PostgresDataExplorerProvider(QdDataExplorerSourceTypes.ConnectionStringOf(connection)),
        Check = provider => QdDataExplorerSourceTypes.ProbeProviderAsync(provider, SourceType!, "SELECT version()"),
    };

    /// <summary>What the per-plugin upgrade converts: the old keys of the one source this plugin used to be.</summary>
    public static QdLegacySourceDeclaration LegacySource { get; } = new()
    {
        NameFrom = "name",
        NameDefault = "postgres",
        DescriptionFrom = "description",
        Options = new Dictionary<string, string> { ["readOnly"] = "readOnly", ["timeoutMs"] = "timeoutMs", ["maxRows"] = "maxRows" },
        Connection = new QdConnectionLegacy { From = "connectionString", Type = "postgres", NameFrom = "name" },
    };

    public void Register(QdPluginContext context) =>
        context.AddDataExplorerSourceType("Data explorer: PostgreSQL", "A PostgreSQL source type of the data explorer", SourceType, LegacySource, "postgres", "PostgreSQL database");
}

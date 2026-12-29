using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.DataExplorer.Sql.SqlPluginEntry), Id = "data-explorer-sql", Order = QdPluginOrder.Source)]

namespace Qodalis.Server.Plugin.DataExplorer.Sql;

/// <summary>
/// The SQLite source type of the data explorer, installed from the Console (or <c>qd.AddPlugin&lt;SqlPluginEntry&gt;()</c>). It registers a source type and a connection tester and has no settings: the
/// sources themselves are made in the Console or with <c>data sources add</c>, each on a connection by name. The settings it had (one source) are converted once into a connection and a stored source of the
/// same name, and code options (<c>new { ... }</c> under the old keys) become a code connection and a code source. Loads after the data explorer's own entry.
/// A SQLite install whose old settings named another engine (<c>postgres</c> or <c>mysql</c>, a settings file of an older version) is not converted: those engines have their own plugins.
/// </summary>
public sealed class SqlPluginEntry : IQdPluginEntry
{
    /// <summary>
    /// The data explorer's own plugin is optional (a source works without it; with it, its rules apply): loaded first
    /// when present.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["data-explorer"] = "*" };

    /// <summary>Its settings: none. A source is made in the Console or with <c>data sources add</c> and names a connection.</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings => [];

    /// <summary>What opens a source on a SQLite connection.</summary>
    public static DataExplorerSourceType SourceType { get; } = new()
    {
        Type = "sqlite",
        Title = "SQLite",
        ConnectionTypes = ["sqlite"],
        Language = DataExplorerLanguage.Sql,
        Dialect = DataExplorerDialect.Sqlite,
        Kind = DataExplorerKind.Relational,
        DefaultOutputFormat = DataExplorerOutputFormat.Table,
        Create = (connection, _) => new SqlDataExplorerProvider(connection.ConnectionString ?? $"Data Source={connection.Text("file")}"),
        Check = provider => QdDataExplorerSourceTypes.ProbeProviderAsync(provider, SourceType!, "SELECT sqlite_version()"),
    };

    /// <summary>What the per-plugin upgrade converts: the old keys of the one source this plugin used to be.</summary>
    public static QdLegacySourceDeclaration LegacySource { get; } = new()
    {
        NameFrom = "name",
        NameDefault = "sql",
        DescriptionFrom = "description",
        Options = new Dictionary<string, string> { ["readOnly"] = "readOnly", ["timeoutMs"] = "timeoutMs", ["maxRows"] = "maxRows" },
        OtherEngines = new Dictionary<string, string>
        {
            ["postgres"] = "Qodalis.Server.Plugin.DataExplorer.Postgres",
            ["mysql"] = "Qodalis.Server.Plugin.DataExplorer.Mysql",
        },
        Connection = new QdConnectionLegacy { TypeFrom = "type", TypeDefault = "sqlite", NameFrom = "name", Extra = new Dictionary<string, string> { ["filename"] = "file" }, FieldDefaults = new Dictionary<string, string> { ["file"] = "data.db" } },
    };

    public void Register(QdPluginContext context) =>
        context.AddDataExplorerSourceType("Data explorer: SQLite", "A SQLite source type of the data explorer", SourceType, LegacySource, "sql", "SQLite database");
}

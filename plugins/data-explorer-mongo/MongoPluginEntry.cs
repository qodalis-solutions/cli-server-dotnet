using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.DataExplorer.Mongo.MongoPluginEntry), Id = "data-explorer-mongo", Order = QdPluginOrder.Source)]

namespace Qodalis.Server.Plugin.DataExplorer.Mongo;

/// <summary>
/// The MongoDB source type of the data explorer, installed from the Console (or <c>qd.AddPlugin&lt;MongoPluginEntry&gt;()</c>). It registers a source type and a connection tester and has no settings: the
/// sources themselves are made in the Console or with <c>data sources add</c>, each on a connection by name. The settings it had (one source) are converted once into a connection and a stored source of the
/// same name, and code options (<c>new { ... }</c> under the old keys) become a code connection and a code source. Loads after the data explorer's own entry.
/// </summary>
public sealed class MongoPluginEntry : IQdPluginEntry
{
    /// <summary>
    /// The data explorer's own plugin is optional (a source works without it; with it, its rules apply): loaded first
    /// when present.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["data-explorer"] = "*" };

    /// <summary>Its settings: none. A source is made in the Console or with <c>data sources add</c> and names a connection.</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings => [];

    /// <summary>What opens a source on a MongoDB connection.</summary>
    public static DataExplorerSourceType SourceType { get; } = new()
    {
        Type = "mongodb",
        Title = "MongoDB",
        ConnectionTypes = ["mongodb"],
        Language = DataExplorerLanguage.Json,
        Kind = DataExplorerKind.Document,
        DefaultOutputFormat = DataExplorerOutputFormat.Json,
        Create = (connection, _) => new MongoDataExplorerProvider(QdDataExplorerSourceTypes.ConnectionStringOf(connection), connection.Text("database")),
        Check = provider => QdDataExplorerSourceTypes.ProbeObjectsAsync(provider, SourceType!),
    };

    /// <summary>What the per-plugin upgrade converts: the old keys of the one source this plugin used to be.</summary>
    public static QdLegacySourceDeclaration LegacySource { get; } = new()
    {
        NameFrom = "name",
        NameDefault = "mongo",
        DescriptionFrom = "description",
        Options = new Dictionary<string, string> { ["readOnly"] = "readOnly", ["timeoutMs"] = "timeoutMs", ["maxRows"] = "maxRows" },
        Connection = new QdConnectionLegacy { From = "connectionString", Type = "mongodb", NameFrom = "name", Extra = new Dictionary<string, string> { ["database"] = "database" } },
    };

    public void Register(QdPluginContext context) =>
        context.AddDataExplorerSourceType("Data explorer: MongoDB", "A MongoDB source type of the data explorer", SourceType, LegacySource, "mongo", "MongoDB database");
}

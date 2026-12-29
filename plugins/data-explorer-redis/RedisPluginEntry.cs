using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.DataExplorer.Redis.RedisPluginEntry), Id = "data-explorer-redis", Order = QdPluginOrder.Source)]

namespace Qodalis.Server.Plugin.DataExplorer.Redis;

/// <summary>
/// The Redis source type of the data explorer, installed from the Console (or <c>qd.AddPlugin&lt;RedisPluginEntry&gt;()</c>). It registers a source type and a connection tester and has no settings: the
/// sources themselves are made in the Console or with <c>data sources add</c>, each on a connection by name. The settings it had (one source) are converted once into a connection and a stored source of the
/// same name, and code options (<c>new { ... }</c> under the old keys) become a code connection and a code source. Loads after the data explorer's own entry.
/// </summary>
public sealed class RedisPluginEntry : IQdPluginEntry
{
    /// <summary>
    /// The data explorer's own plugin is optional (a source works without it; with it, its rules apply): loaded first
    /// when present.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["data-explorer"] = "*" };

    /// <summary>Its settings: none. A source is made in the Console or with <c>data sources add</c> and names a connection.</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings => [];

    /// <summary>What opens a source on a Redis connection.</summary>
    public static DataExplorerSourceType SourceType { get; } = new()
    {
        Type = "redis",
        Title = "Redis",
        ConnectionTypes = ["redis"],
        Language = DataExplorerLanguage.Redis,
        Kind = DataExplorerKind.Keyvalue,
        DefaultOutputFormat = DataExplorerOutputFormat.Json,
        Create = (connection, _) => new RedisDataExplorerProvider(QdDataExplorerSourceTypes.ConnectionStringOf(connection)),
        Check = provider => QdDataExplorerSourceTypes.ProbeObjectsAsync(provider, SourceType!),
    };

    /// <summary>What the per-plugin upgrade converts: the old keys of the one source this plugin used to be.</summary>
    public static QdLegacySourceDeclaration LegacySource { get; } = new()
    {
        NameFrom = "name",
        NameDefault = "redis",
        DescriptionFrom = "description",
        Options = new Dictionary<string, string> { ["readOnly"] = "readOnly", ["timeoutMs"] = "timeoutMs", ["maxRows"] = "maxRows" },
        Connection = new QdConnectionLegacy { From = "connectionString", Type = "redis", NameFrom = "name" },
    };

    public void Register(QdPluginContext context) =>
        context.AddDataExplorerSourceType("Data explorer: Redis", "A Redis source type of the data explorer", SourceType, LegacySource, "redis", "Redis database");
}

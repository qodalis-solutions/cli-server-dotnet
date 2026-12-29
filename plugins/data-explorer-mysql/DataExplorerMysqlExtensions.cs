using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;

namespace Qodalis.Server.Plugin.DataExplorer.Mysql;

/// <summary>
/// Extension methods for registering the MySQL data explorer provider with the CLI builder.
/// </summary>
public static class DataExplorerMysqlExtensions
{
    /// <summary>
    /// Registers a MySQL data explorer provider with the specified connection string.
    /// </summary>
    /// <param name="builder">The CLI builder instance.</param>
    /// <param name="connectionString">The MySQL connection string.</param>
    /// <param name="configure">An action to configure the provider options.</param>
    /// <returns>The CLI builder for chaining.</returns>
    public static QdBuilder AddDataExplorerMysql(this QdBuilder builder, string connectionString, Action<DataExplorerProviderOptions> configure)
    {
        return builder.AddDataExplorerProvider(new MysqlDataExplorerProvider(connectionString), o =>
        {
            o.Dialect = DataExplorerDialect.Mysql;
            configure(o);
        });
    }
}

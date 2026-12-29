using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;

namespace Qodalis.Server.Plugin.DataExplorer.Postgres;

/// <summary>
/// Extension methods for registering the PostgreSQL data explorer provider with the CLI builder.
/// </summary>
public static class DataExplorerPostgresExtensions
{
    /// <summary>
    /// Registers a PostgreSQL data explorer provider with the specified connection string.
    /// </summary>
    /// <param name="builder">The CLI builder instance.</param>
    /// <param name="connectionString">The PostgreSQL connection string.</param>
    /// <param name="configure">An action to configure the provider options.</param>
    /// <returns>The CLI builder for chaining.</returns>
    public static QdBuilder AddDataExplorerPostgres(this QdBuilder builder, string connectionString, Action<DataExplorerProviderOptions> configure)
    {
        return builder.AddDataExplorerProvider(new PostgresDataExplorerProvider(connectionString), o =>
        {
            o.Dialect = DataExplorerDialect.Postgres;
            configure(o);
        });
    }
}

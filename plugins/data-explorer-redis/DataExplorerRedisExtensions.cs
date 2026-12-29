using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;

namespace Qodalis.Server.Plugin.DataExplorer.Redis;

/// <summary>
/// Extension methods for registering the Redis data explorer provider with the CLI builder.
/// </summary>
public static class DataExplorerRedisExtensions
{
    /// <summary>
    /// Registers a Redis data explorer provider with the specified connection string.
    /// </summary>
    /// <param name="builder">The CLI builder instance.</param>
    /// <param name="connectionString">The Redis connection string.</param>
    /// <param name="configure">An action to configure the provider options.</param>
    /// <returns>The CLI builder for chaining.</returns>
    public static QdBuilder AddDataExplorerRedis(this QdBuilder builder, string connectionString, Action<DataExplorerProviderOptions> configure)
    {
        return builder.AddDataExplorerProvider(new RedisDataExplorerProvider(connectionString), configure);
    }
}

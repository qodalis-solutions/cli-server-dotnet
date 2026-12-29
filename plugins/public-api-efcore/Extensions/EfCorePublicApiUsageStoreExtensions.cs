using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.PublicApi.EfCore;

/// <summary>
/// Extension methods for keeping the public API's usage counters in a database.
/// </summary>
public static class EfCorePublicApiUsageStoreExtensions
{
    /// <summary>
    /// Keeps the public API's usage counters in a database through EF Core instead of in memory, so the quotas hold
    /// across every process that serves the API and usage survives restarts. Call it before or after
    /// <c>AddPublicApi</c>; a store set with <c>PublicApiOptions.SetUsageStore</c> wins. The table
    /// (<c>QdApiUsage</c>) is created on first use (renaming the <c>qcli_api_usage</c> of 1.0.0-beta.29), by the
    /// databases plugin (<see cref="AddPublicApiUsageSchema"/>), or by the host's migrations with
    /// <c>modelBuilder.ApplyPublicApiUsageModel()</c> and <c>o =&gt; o.EnsureCreated = false</c>.
    /// </summary>
    /// <param name="builder">The CLI builder instance.</param>
    /// <param name="configure">Callback to configure the <see cref="DbContextOptionsBuilder"/> (e.g., connection string).</param>
    /// <param name="options">Optional store options: the table's name (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>,
    /// <c>LegacyTableNames</c>), <c>EnsureCreated</c>.</param>
    /// <returns>The builder for chaining.</returns>
    public static QdBuilder AddEfCorePublicApiUsageStore(this QdBuilder builder, Action<DbContextOptionsBuilder> configure,
        Action<EfCorePublicApiUsageStoreOptions>? options = null)
    {
        var storeOptions = new EfCorePublicApiUsageStoreOptions();
        options?.Invoke(storeOptions);
        var legacy = new Dictionary<string, string> { [PublicApiUsageModelBuilderExtensions.TableBaseName] = PublicApiUsageModelBuilderExtensions.LegacyTableName };
        var tables = QdEfTables.Resolve(storeOptions, legacy);
        builder.Services.AddDbContextFactory<PublicApiUsageDbContext>(o =>
        {
            configure(o);
            o.UseQdTables(tables);
        });
        builder.Services.TryAddSingleton(storeOptions);
        builder.Services.TryAddSingleton(QdEfStoreRenames<PublicApiUsageDbContext>.For(tables, storeOptions, legacy));
        builder.SetPublicApiUsageStore<EfCorePublicApiUsageStore>();
        return builder.AddInstalledPlugin(typeof(EfCorePublicApiUsageStore).Assembly);
    }

    /// <summary>
    /// The usage table as source <c>qd-api-usage</c> of <paramref name="database"/> in the databases plugin
    /// (registered on the store's connection when the database is not added yet). Call
    /// <see cref="AddEfCorePublicApiUsageStore"/> too.
    /// </summary>
    public static QdDatabasesBuilder AddPublicApiUsageSchema(this QdDatabasesBuilder builder, string database,
        Action<QdMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<PublicApiUsageDbContext>(database, "qd-api-usage", "public API usage table", configure);
}

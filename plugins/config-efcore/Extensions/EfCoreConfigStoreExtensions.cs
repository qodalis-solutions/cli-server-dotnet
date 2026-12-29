using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Config.EfCore;

/// <summary>Extension methods for keeping the config providers' writable settings in a database.</summary>
public static class EfCoreConfigStoreExtensions
{
    /// <summary>
    /// Keeps the writable settings of the config providers (<c>PATCH /api/v1/qd/config</c>, <c>config set</c>,
    /// <c>config_set</c>) in a database through EF Core instead of in memory, so they survive restarts and are shared by
    /// every instance of the server. The table (<c>QdConfig</c>; <paramref name="tables"/>: <c>TablePrefix</c>,
    /// <c>Tables["Config"]</c>, <c>Schema</c>) is created on first use, by the databases plugin
    /// (<see cref="AddConfigStoreSchema"/>), or by the host's migrations with <c>modelBuilder.ApplyConfigStorageModel()</c>.
    /// The default store of every provider without its own, or, with <paramref name="providerId"/>, the store of that
    /// provider only (more with <c>qd.SetConfigStore&lt;EfCoreConfigStore&gt;("users")</c>, sharing the same instance).
    /// </summary>
    /// <example>
    /// <code>
    /// qd.AddEfCoreConfigStore(o =&gt; o.UseSqlite("Data Source=qd.db"));                       // every provider
    /// qd.AddEfCoreConfigStore(o =&gt; o.UseSqlite("Data Source=qd.db"), providerId: "jobs");  // jobs only
    /// </code>
    /// </example>
    public static QdBuilder AddEfCoreConfigStore(this QdBuilder builder, Action<DbContextOptionsBuilder> configure,
        Action<QdTableNameOptions>? tables = null, string? providerId = null)
    {
        var names = new QdTableNameOptions();
        tables?.Invoke(names);
        var none = new Dictionary<string, string>();
        var resolved = QdEfTables.Resolve(names, new Dictionary<string, string> { [ConfigStorageModelBuilderExtensions.TableBaseName] = "Qd" + ConfigStorageModelBuilderExtensions.TableBaseName });
        var renames = new QdEfStoreRenames<ConfigStorageDbContext>(none);
        builder.Services.AddDbContextFactory<ConfigStorageDbContext>(o =>
        {
            configure(o);
            o.UseQdTables(resolved);
        });
        builder.Services.TryAddSingleton(sp => new EfCoreConfigStore(sp.GetRequiredService<IDbContextFactory<ConfigStorageDbContext>>(),
            renames, sp.GetService<TimeProvider>()));
        if (providerId == null) builder.SetConfigStore<EfCoreConfigStore>();
        else builder.SetConfigStore<EfCoreConfigStore>(providerId);
        return builder.AddInstalledPlugin(typeof(EfCoreConfigStore).Assembly);
    }

    /// <summary>
    /// The config table as source <c>qd-config</c> of <paramref name="database"/> in the databases plugin (registered
    /// on the store's connection when the database is not added yet). Call <see cref="AddEfCoreConfigStore"/> too.
    /// </summary>
    public static QdDatabasesBuilder AddConfigStoreSchema(this QdDatabasesBuilder builder, string database,
        Action<QdMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<ConfigStorageDbContext>(database, "qd-config", "Config table", configure);
}

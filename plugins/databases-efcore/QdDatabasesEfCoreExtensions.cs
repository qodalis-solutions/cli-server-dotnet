using Microsoft.EntityFrameworkCore;

namespace Qodalis.Server.Plugin.Databases.EfCore;

/// <summary>EF Core sources on <see cref="QdDatabasesBuilder"/>.</summary>
public static class QdDatabasesEfCoreExtensions
{
    /// <summary>
    /// Adds <typeparamref name="TContext"/>'s EF Core migrations to <paramref name="database"/> (registered on the
    /// context's connection when not added yet). Applying on startup replaces the host's <c>MigrateAsync()</c>:
    /// <c>d.AddEfCore&lt;AppDbContext&gt;("main", db =&gt; db.ApplyMigrationsOnStartup())</c>.
    /// </summary>
    /// <param name="builder">The migrations builder.</param>
    /// <param name="database">The database name.</param>
    /// <param name="configure">Configures the database (e.g. apply on startup).</param>
    /// <param name="sourceName">The source's name (default <c>ef</c>).</param>
    public static QdDatabasesBuilder AddEfCore<TContext>(this QdDatabasesBuilder builder, string database,
        Action<QdMigrationDatabaseOptions>? configure = null, string sourceName = "ef") where TContext : DbContext
    {
        builder.AddDatabase(database, db =>
        {
            db.Connection ??= QdEfCoreContexts.NewConnection<TContext>;
            configure?.Invoke(db);
        });
        return builder.AddSource(database, new QdEfCoreMigrationSource<TContext>(sourceName));
    }

    /// <summary>
    /// Adds a CLI EF Core store's schema (<see cref="QdEfStoreSchema.Source{TContext}"/>, source <paramref name="sourceName"/>) to
    /// <paramref name="database"/>, registered on the store's connection when not added yet. Used by the stores'
    /// <c>Add…Schema</c> methods; <paramref name="upgrades"/> are the store's later migrations.
    /// </summary>
    public static QdDatabasesBuilder AddEfCoreStore<TContext>(this QdDatabasesBuilder builder, string database, string sourceName, string description,
        Action<QdMigrationDatabaseOptions>? configure = null, params QdMigration[] upgrades) where TContext : DbContext
    {
        builder.AddDatabase(database, db =>
        {
            db.Connection ??= QdEfCoreContexts.NewConnection<TContext>;
            configure?.Invoke(db);
        });
        return builder.AddSource(database, QdEfStoreSchema.Source<TContext>(sourceName, description, upgrades));
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Site.EfCore;

/// <summary>Keeps the site plugin's data in a database through EF Core.</summary>
public static class EfCoreSiteExtensions
{
    /// <summary>
    /// Keeps the sites, pages, forms, versions and the rest in a database with the plugin's own <see cref="SiteDbContext"/> instead of in memory. The tables
    /// (<c>QdSiteSites</c>, …) are created on first use, by the databases plugin (<see cref="AddSiteSchema"/>) or by the host's migrations
    /// (<c>modelBuilder.ApplyQdSite()</c> with <c>o =&gt; o.EnsureCreated = false</c>).
    /// </summary>
    /// <param name="builder">The CLI builder.</param>
    /// <param name="configure">Configures the context's options (the provider and its connection).</param>
    /// <param name="options">The tables' names (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>) and <c>EnsureCreated</c>.</param>
    public static QdBuilder AddSiteEfCore(this QdBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreSiteStoreOptions>? options = null)
    {
        var storeOptions = new EfCoreSiteStoreOptions();
        options?.Invoke(storeOptions);
        var tables = QdEfTables.Resolve(storeOptions, SiteModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => QdPreviousNames.FirstGenerationTable(n)));
        builder.Services.AddDbContextFactory<SiteDbContext>(o =>
        {
            configure(o);
            o.UseQdTables(tables);
        });
        return UseStore<SiteDbContext>(builder, storeOptions);
    }

    /// <summary>
    /// Keeps the site data in the host's own <typeparamref name="TContext"/>, whose model has the site entities (<c>modelBuilder.ApplyQdSite()</c> in its
    /// <c>OnModelCreating</c>): the host's EF migrations create the tables. The context is read from the container (a factory when the host registered one,
    /// else a scoped context). Give <c>ApplyQdSite</c> the same names as <paramref name="options"/> when the defaults are changed.
    /// </summary>
    public static QdBuilder AddSiteEfCore<TContext>(this QdBuilder builder, Action<EfCoreSiteStoreOptions>? options = null) where TContext : DbContext
    {
        var storeOptions = new EfCoreSiteStoreOptions();
        options?.Invoke(storeOptions);
        return UseStore<TContext>(builder, storeOptions);
    }

    private static QdBuilder UseStore<TContext>(QdBuilder builder, EfCoreSiteStoreOptions options) where TContext : DbContext
    {
        builder.Services.RemoveAll<ISiteStore>();
        builder.Services.AddSingleton<ISiteStore>(sp => new EfCoreSiteStore<TContext>(sp, options));
        return builder.AddInstalledPlugin(typeof(EfCoreSiteStore<>).Assembly);
    }

    /// <summary>
    /// The site tables as source <c>qd-site</c> of <paramref name="database"/> in the databases plugin (registered on the store's connection when the
    /// database is not added yet): migration <c>1</c> creates the tables with the provider's SQL. Call
    /// <see cref="AddSiteEfCore(QdBuilder, Action{DbContextOptionsBuilder}, Action{EfCoreSiteStoreOptions}?)"/> too.
    /// </summary>
    public static QdDatabasesBuilder AddSiteSchema(this QdDatabasesBuilder builder, string database, Action<QdMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<SiteDbContext>(database, SiteModelBuilderExtensions.MigrationSource, "site sites, pages, revisions, menus, forms, submissions, media, versions, redirects and data sets tables", configure, DynamicDataUpgrade());

    /// <summary>
    /// Migration <c>2</c>, dynamic data: the columns <c>DataCollections</c> (sites), <c>Kind</c> and <c>ItemCollection</c> (pages) and <c>PublicFields</c> (forms), each added only when the
    /// table lacks it, and the data sets table, created only when missing. Safe on a database of step 1 and when run again (a new database has all of it from migration 1).
    /// </summary>
    private static QdMigration DynamicDataUpgrade() => new()
    {
        Id = "2",
        Name = "Site dynamic data: page kinds, collections, public fields, data sets",
        Transaction = false,
        Up = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<SiteDbContext>(session);
            var db = lease.Context;
            foreach (var (entity, columns) in new (Type, string[])[]
            {
                (typeof(SiteEntity), [nameof(SiteEntity.DataCollections)]),
                (typeof(SitePageEntity), [nameof(SitePageEntity.Kind), nameof(SitePageEntity.ItemCollection)]),
                (typeof(SiteFormEntity), [nameof(SiteFormEntity.PublicFields)]),
            })
                if (db.Model.FindEntityType(entity)?.GetTableName() is { } table)
                    await QdEfStoreSchema.EnsureColumnsAsync(db, table, columns, session.CancellationToken);
            await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>(), session.CancellationToken);
        }),
    };
}

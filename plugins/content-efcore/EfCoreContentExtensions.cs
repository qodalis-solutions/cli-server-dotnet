using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Content.EfCore;

/// <summary>Keeps the content plugin's data in a database through EF Core.</summary>
public static class EfCoreContentExtensions
{
    /// <summary>
    /// Keeps the content in a database with the plugin's own <see cref="ContentDbContext"/> instead of in memory. The tables
    /// (<c>QdContentArticles</c>, …) are created on first use, by the databases plugin (<see cref="AddContentSchema"/>) or by
    /// the host's migrations (<c>modelBuilder.ApplyQdContent()</c> with <c>o =&gt; o.EnsureCreated = false</c>). Call it before or
    /// after <c>AddContent</c>.
    /// </summary>
    /// <param name="builder">The CLI builder.</param>
    /// <param name="configure">Configures the context's options (the provider and its connection).</param>
    /// <param name="options">The tables' names (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>) and <c>EnsureCreated</c>.</param>
    public static QdBuilder AddContentEfCore(this QdBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreContentStoreOptions>? options = null)
    {
        var storeOptions = new EfCoreContentStoreOptions();
        options?.Invoke(storeOptions);
        var tables = QdEfTables.Resolve(storeOptions, ContentModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => QdPreviousNames.FirstGenerationTable(n)));
        builder.Services.AddDbContextFactory<ContentDbContext>(o =>
        {
            configure(o);
            o.UseQdTables(tables);
        });
        return UseStore<ContentDbContext>(builder, storeOptions);
    }

    /// <summary>
    /// Keeps the content in the host's own <typeparamref name="TContext"/>, whose model has the content entities
    /// (<c>modelBuilder.ApplyQdContent()</c> in its <c>OnModelCreating</c>): the host's EF migrations create the tables, as RateBell does.
    /// The context is read from the container (a factory when the host registered one, else a scoped context). Give
    /// <c>ApplyQdContent</c> the same names as <paramref name="options"/> when the defaults are changed.
    /// </summary>
    public static QdBuilder AddContentEfCore<TContext>(this QdBuilder builder, Action<EfCoreContentStoreOptions>? options = null) where TContext : DbContext
    {
        var storeOptions = new EfCoreContentStoreOptions();
        options?.Invoke(storeOptions);
        return UseStore<TContext>(builder, storeOptions);
    }

    private static QdBuilder UseStore<TContext>(QdBuilder builder, EfCoreContentStoreOptions options) where TContext : DbContext
    {
        builder.Services.RemoveAll<IContentStore>();
        builder.Services.AddSingleton<IContentStore>(sp => new EfCoreContentStore<TContext>(sp, options));
        return builder.AddInstalledPlugin(typeof(EfCoreContentStore<>).Assembly);
    }

    /// <summary>
    /// The content tables as source <c>qd-content</c> of <paramref name="database"/> in the databases plugin (registered on the
    /// store's connection when the database is not added yet): migration <c>1</c> creates the tables with the provider's SQL. Call
    /// <see cref="AddContentEfCore(QdBuilder, Action{DbContextOptionsBuilder}, Action{EfCoreContentStoreOptions}?)"/> too.
    /// </summary>
    public static QdDatabasesBuilder AddContentSchema(this QdDatabasesBuilder builder, string database, Action<QdMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<ContentDbContext>(database, "qd-content", "content articles, comments, sources and settings tables", configure,
            QdEfStoreSchema.ColumnUpgrade<ContentDbContext>("2", "content sources: import options and display fields", typeof(ContentSourceEntity), EfCoreContentStore<ContentDbContext>.SourceColumns));
}

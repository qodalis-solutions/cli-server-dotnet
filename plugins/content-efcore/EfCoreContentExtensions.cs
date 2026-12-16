using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Content.EfCore;

/// <summary>Keeps the content plugin's data in a database through EF Core.</summary>
public static class EfCoreContentExtensions
{
    /// <summary>
    /// Keeps the content in a database with the plugin's own <see cref="ContentDbContext"/> instead of in memory. The tables
    /// (<c>QcliContentArticles</c>, …) are created on first use, by the databases plugin (<see cref="AddContentSchema"/>) or by
    /// the host's migrations (<c>modelBuilder.ApplyQcliContent()</c> with <c>o =&gt; o.EnsureCreated = false</c>). Call it before or
    /// after <c>AddContent</c>.
    /// </summary>
    /// <param name="builder">The CLI builder.</param>
    /// <param name="configure">Configures the context's options (the provider and its connection).</param>
    /// <param name="options">The tables' names (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>) and <c>EnsureCreated</c>.</param>
    public static CliBuilder AddContentEfCore(this CliBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreContentStoreOptions>? options = null)
    {
        var storeOptions = new EfCoreContentStoreOptions();
        options?.Invoke(storeOptions);
        var tables = QcliEfTables.Resolve(storeOptions, ContentModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => "qcli_" + n));
        builder.Services.AddDbContextFactory<ContentDbContext>(o =>
        {
            configure(o);
            o.UseQcliTables(tables);
        });
        return UseStore<ContentDbContext>(builder, storeOptions);
    }

    /// <summary>
    /// Keeps the content in the host's own <typeparamref name="TContext"/>, whose model has the content entities
    /// (<c>modelBuilder.ApplyQcliContent()</c> in its <c>OnModelCreating</c>): the host's EF migrations create the tables, as RateBell does.
    /// The context is read from the container (a factory when the host registered one, else a scoped context). Give
    /// <c>ApplyQcliContent</c> the same names as <paramref name="options"/> when the defaults are changed.
    /// </summary>
    public static CliBuilder AddContentEfCore<TContext>(this CliBuilder builder, Action<EfCoreContentStoreOptions>? options = null) where TContext : DbContext
    {
        var storeOptions = new EfCoreContentStoreOptions();
        options?.Invoke(storeOptions);
        return UseStore<TContext>(builder, storeOptions);
    }

    private static CliBuilder UseStore<TContext>(CliBuilder builder, EfCoreContentStoreOptions options) where TContext : DbContext
    {
        builder.Services.RemoveAll<IContentStore>();
        builder.Services.AddSingleton<IContentStore>(sp => new EfCoreContentStore<TContext>(sp, options));
        return builder.AddInstalledPlugin(typeof(EfCoreContentStore<>).Assembly);
    }

    /// <summary>
    /// The content tables as source <c>qcli-content</c> of <paramref name="database"/> in the databases plugin (registered on the
    /// store's connection when the database is not added yet): migration <c>1</c> creates the tables with the provider's SQL. Call
    /// <see cref="AddContentEfCore(CliBuilder, Action{DbContextOptionsBuilder}, Action{EfCoreContentStoreOptions}?)"/> too.
    /// </summary>
    public static CliDatabasesBuilder AddContentSchema(this CliDatabasesBuilder builder, string database, Action<CliMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<ContentDbContext>(database, "qcli-content", "content articles, comments, sources and settings tables", configure,
            QcliEfStoreSchema.ColumnUpgrade<ContentDbContext>("2", "content sources: import options and display fields", typeof(ContentSourceEntity), EfCoreContentStore<ContentDbContext>.SourceColumns));
}

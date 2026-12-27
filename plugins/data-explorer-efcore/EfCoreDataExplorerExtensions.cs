using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Plugin.DataExplorer.EfCore;

/// <summary>Keeps the data explorer's saved queries in a database through EF Core.</summary>
public static class EfCoreDataExplorerExtensions
{
    /// <summary>
    /// Keeps the saved queries in a database with the plugin's own <see cref="DataExplorerDbContext"/> instead of a JSON file.
    /// The table (<c>QcliDataExplorerSavedQueries</c>) is created on first use, by the databases plugin
    /// (<see cref="AddDataExplorerSchema"/>) or by the host's migrations (<c>modelBuilder.ApplyQcliDataExplorer()</c> with
    /// <c>o =&gt; o.EnsureCreated = false</c>). Needs the data explorer's routes (they are part of the server), not its plugin entry.
    /// </summary>
    /// <param name="builder">The CLI builder.</param>
    /// <param name="configure">Configures the context's options (the provider and its connection).</param>
    /// <param name="options">The table's name (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>) and <c>EnsureCreated</c>.</param>
    public static CliBuilder AddDataExplorerEfCore(this CliBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreDataExplorerStoreOptions>? options = null)
    {
        var storeOptions = new EfCoreDataExplorerStoreOptions();
        options?.Invoke(storeOptions);
        var tables = QcliEfTables.Resolve(storeOptions, DataExplorerModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => "qcli_" + n));
        builder.Services.AddDbContextFactory<DataExplorerDbContext>(o =>
        {
            configure(o);
            o.UseQcliTables(tables);
        });
        return UseStore<DataExplorerDbContext>(builder, storeOptions);
    }

    /// <summary>
    /// Keeps the saved queries in the host's own <typeparamref name="TContext"/>, whose model has the table
    /// (<c>modelBuilder.ApplyQcliDataExplorer()</c> in its <c>OnModelCreating</c>): the host's EF migrations create it.
    /// The context is read from the container (a factory when the host registered one, else a scoped context).
    /// </summary>
    public static CliBuilder AddDataExplorerEfCore<TContext>(this CliBuilder builder, Action<EfCoreDataExplorerStoreOptions>? options = null) where TContext : DbContext
    {
        var storeOptions = new EfCoreDataExplorerStoreOptions();
        options?.Invoke(storeOptions);
        return UseStore<TContext>(builder, storeOptions);
    }

    private static CliBuilder UseStore<TContext>(CliBuilder builder, EfCoreDataExplorerStoreOptions options) where TContext : DbContext
    {
        builder.Services.RemoveAll<IDataExplorerSavedQueryStore>();
        builder.Services.AddSingleton<IDataExplorerSavedQueryStore>(sp => new EfCoreDataExplorerSavedQueryStore<TContext>(sp, options));
        return builder.AddInstalledPlugin(typeof(EfCoreDataExplorerSavedQueryStore<>).Assembly);
    }

    /// <summary>
    /// The saved queries table as source <c>qcli-data-explorer</c> of <paramref name="database"/> in the databases plugin
    /// (registered on the store's connection when the database is not added yet): migration <c>1</c> creates the table with
    /// the provider's SQL. Call <see cref="AddDataExplorerEfCore(CliBuilder, Action{DbContextOptionsBuilder}, Action{EfCoreDataExplorerStoreOptions}?)"/> too.
    /// </summary>
    public static CliDatabasesBuilder AddDataExplorerSchema(this CliDatabasesBuilder builder, string database, Action<CliMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<DataExplorerDbContext>(database, "qcli-data-explorer", "data explorer saved queries table", configure);
}

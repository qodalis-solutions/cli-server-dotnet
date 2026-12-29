using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Reports.EfCore;

/// <summary>Keeps the reports plugin's data in a database through EF Core.</summary>
public static class EfCoreReportsExtensions
{
    /// <summary>
    /// Keeps the reports in a database with the plugin's own <see cref="ReportsDbContext"/> instead of in memory. The tables
    /// (<c>QdReports</c>, …) are created on first use, by the databases plugin (<see cref="AddReportsSchema"/>) or by
    /// the host's migrations (<c>modelBuilder.ApplyQdReports()</c> with <c>o =&gt; o.EnsureCreated = false</c>). Call it before or
    /// after <c>AddReports</c>.
    /// </summary>
    /// <param name="builder">The CLI builder.</param>
    /// <param name="configure">Configures the context's options (the provider and its connection).</param>
    /// <param name="options">The tables' names (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>) and <c>EnsureCreated</c>.</param>
    public static QdBuilder AddReportsEfCore(this QdBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreReportsStoreOptions>? options = null)
    {
        var storeOptions = new EfCoreReportsStoreOptions();
        options?.Invoke(storeOptions);
        var tables = QdEfTables.Resolve(storeOptions, ReportsModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => QdPreviousNames.FirstGenerationTable(n)));
        builder.Services.AddDbContextFactory<ReportsDbContext>(o =>
        {
            configure(o);
            o.UseQdTables(tables);
        });
        return UseStore<ReportsDbContext>(builder, storeOptions);
    }

    /// <summary>
    /// Keeps the reports in the host's own <typeparamref name="TContext"/>, whose model has the reports entities
    /// (<c>modelBuilder.ApplyQdReports()</c> in its <c>OnModelCreating</c>): the host's EF migrations create the tables, as RateBell does.
    /// The context is read from the container (a factory when the host registered one, else a scoped context). Give
    /// <c>ApplyQdReports</c> the same names as <paramref name="options"/> when the defaults are changed.
    /// </summary>
    public static QdBuilder AddReportsEfCore<TContext>(this QdBuilder builder, Action<EfCoreReportsStoreOptions>? options = null) where TContext : DbContext
    {
        var storeOptions = new EfCoreReportsStoreOptions();
        options?.Invoke(storeOptions);
        return UseStore<TContext>(builder, storeOptions);
    }

    private static QdBuilder UseStore<TContext>(QdBuilder builder, EfCoreReportsStoreOptions options) where TContext : DbContext
    {
        builder.Services.RemoveAll<IReportsStore>();
        builder.Services.AddSingleton<IReportsStore>(sp => new EfCoreReportsStore<TContext>(sp, options));
        return builder.AddInstalledPlugin(typeof(EfCoreReportsStore<>).Assembly);
    }

    /// <summary>
    /// The reports tables as source <c>qd-reports</c> of <paramref name="database"/> in the databases plugin (registered on the
    /// store's connection when the database is not added yet): migration <c>1</c> creates the tables with the provider's SQL. Call
    /// <see cref="AddReportsEfCore(QdBuilder, Action{DbContextOptionsBuilder}, Action{EfCoreReportsStoreOptions}?)"/> too.
    /// </summary>
    public static QdDatabasesBuilder AddReportsSchema(this QdDatabasesBuilder builder, string database, Action<QdMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<ReportsDbContext>(database, "qd-reports", "report definitions, runs, schedules and favorites tables", configure,
            // 2: the work handed to workers (contract section 18): the Worker column of the runs and the ReportWorkers table
            new QdMigration
            {
                Id = "2",
                Name = "work handed to workers: runs.Worker and the ReportWorkers table",
                Transaction = false,
                Up = QdMigrationStep.FromCode(async session =>
                {
                    await using var lease = await QdEfCoreContexts.CreateAsync<ReportsDbContext>(session);
                    // creates the tables the database lacks (ReportWorkers), then adds the new column of the runs table
                    await QdEfStoreSchema.EnsureAsync(lease.Context, new Dictionary<string, string>(), session.CancellationToken);
                    await QdEfStoreSchema.EnsureColumnsAsync(lease.Context, lease.Context.Model.FindEntityType(typeof(ReportRunEntity))!.GetTableName()!, EfCoreReportsStore<ReportsDbContext>.RunColumns, session.CancellationToken);
                }),
            });
}

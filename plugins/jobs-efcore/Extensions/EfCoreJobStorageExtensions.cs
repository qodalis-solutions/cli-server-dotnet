using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugin.Jobs.Definitions;

namespace Qodalis.Server.Plugin.Jobs.EfCore;

/// <summary>
/// Extension methods for configuring EF Core-based job storage on <see cref="QdBuilder"/>.
/// </summary>
public static class EfCoreJobStorageExtensions
{
    /// <summary>
    /// Registers the EF Core job storage provider, replacing the default in-memory provider. The tables
    /// (<c>QdJobExecutions</c>, <c>QdJobLogEntries</c>, <c>QdJobStates</c>, and <c>QdJobDefinitions</c> and
    /// <c>QdJobDefinitionVersions</c> for the jobs defined at runtime) are created on first use (renaming the
    /// <c>job_*</c> tables of 1.0.0-beta.29 and older), by the databases plugin (<see cref="AddJobStorageSchema"/>),
    /// or by the host's migrations with <c>modelBuilder.ApplyJobStorageModel()</c>.
    /// </summary>
    /// <param name="builder">The CLI builder instance.</param>
    /// <param name="configure">Callback to configure the <see cref="DbContextOptionsBuilder"/> (e.g., connection string).</param>
    /// <param name="options">The tables' names (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>, <c>LegacyTableNames</c>).</param>
    /// <returns>The builder for chaining.</returns>
    public static QdBuilder AddEfCoreJobStorage(this QdBuilder builder, Action<DbContextOptionsBuilder> configure,
        Action<EfCoreJobStorageOptions>? options = null)
    {
        var storeOptions = new EfCoreJobStorageOptions();
        options?.Invoke(storeOptions);
        // The tables of the definitions of runtime jobs are new: they have no legacy name to rename from
        var names = new Dictionary<string, string>(JobStorageModelBuilderExtensions.LegacyTables)
        {
            [JobStorageModelBuilderExtensions.DefinitionsTable] = "job_definitions",
            [JobStorageModelBuilderExtensions.DefinitionVersionsTable] = "job_definition_versions",
        };
        var tables = QdEfTables.Resolve(storeOptions, names);
        builder.AddInstalledPlugin(typeof(JobStorageDbContext).Assembly);
        builder.Services.AddDbContextFactory<JobStorageDbContext>(o =>
        {
            configure(o);
            o.UseQdTables(tables);
        });
        builder.Services.AddSingleton(QdEfStoreRenames<JobStorageDbContext>.For(tables, storeOptions, JobStorageModelBuilderExtensions.LegacyTables));

        RemoveService(builder.Services, typeof(IQdJobStorageProvider));
        builder.Services.AddSingleton<IQdJobStorageProvider, EfCoreJobStorageProvider>();

        // The definitions of runtime jobs go to the same database
        RemoveService(builder.Services, typeof(IQdJobDefinitionStore));
        builder.Services.AddSingleton<IQdJobDefinitionStore, EfCoreJobDefinitionStore>();

        return builder;
    }

    /// <summary>
    /// The job storage tables as source <c>qd-jobs</c> of <paramref name="database"/> in the databases plugin
    /// (registered on the store's connection when the database is not added yet): migration <c>1</c> creates the
    /// tables, <c>2</c> adds the <c>StartedAt</c> indexes to tables of 1.0.0-beta.29 and older. Call
    /// <see cref="AddEfCoreJobStorage"/> too.
    /// </summary>
    public static QdDatabasesBuilder AddJobStorageSchema(this QdDatabasesBuilder builder, string database,
        Action<QdMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<JobStorageDbContext>(database, "qd-jobs", "job runs, logs and states tables", configure,
            QdEfStoreSchema.IndexUpgrade<JobStorageDbContext>("2", "StartedAt indexes on the job runs"),
            QdEfStoreSchema.TableUpgrade<JobStorageDbContext>("3", "job definitions and their versions tables"));

    private static void RemoveService(IServiceCollection services, Type serviceType)
    {
        var descriptors = services.Where(d => d.ServiceType == serviceType).ToList();
        foreach (var d in descriptors)
            services.Remove(d);
    }
}

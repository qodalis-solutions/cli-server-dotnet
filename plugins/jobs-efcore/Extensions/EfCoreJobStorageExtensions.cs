using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugin.Jobs.Definitions;

namespace Qodalis.Cli.Plugin.Jobs.EfCore;

/// <summary>
/// Extension methods for configuring EF Core-based job storage on <see cref="CliBuilder"/>.
/// </summary>
public static class EfCoreJobStorageExtensions
{
    /// <summary>
    /// Registers the EF Core job storage provider, replacing the default in-memory provider. The tables
    /// (<c>QcliJobExecutions</c>, <c>QcliJobLogEntries</c>, <c>QcliJobStates</c>, and <c>QcliJobDefinitions</c> and
    /// <c>QcliJobDefinitionVersions</c> for the jobs defined at runtime) are created on first use (renaming the
    /// <c>job_*</c> tables of 1.0.0-beta.29 and older), by the databases plugin (<see cref="AddJobStorageSchema"/>),
    /// or by the host's migrations with <c>modelBuilder.ApplyJobStorageModel()</c>.
    /// </summary>
    /// <param name="builder">The CLI builder instance.</param>
    /// <param name="configure">Callback to configure the <see cref="DbContextOptionsBuilder"/> (e.g., connection string).</param>
    /// <param name="options">The tables' names (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>, <c>LegacyTableNames</c>).</param>
    /// <returns>The builder for chaining.</returns>
    public static CliBuilder AddEfCoreJobStorage(this CliBuilder builder, Action<DbContextOptionsBuilder> configure,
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
        var tables = QcliEfTables.Resolve(storeOptions, names);
        builder.AddInstalledPlugin(typeof(JobStorageDbContext).Assembly);
        builder.Services.AddDbContextFactory<JobStorageDbContext>(o =>
        {
            configure(o);
            o.UseQcliTables(tables);
        });
        builder.Services.AddSingleton(QcliEfStoreRenames<JobStorageDbContext>.For(tables, storeOptions, JobStorageModelBuilderExtensions.LegacyTables));

        RemoveService(builder.Services, typeof(ICliJobStorageProvider));
        builder.Services.AddSingleton<ICliJobStorageProvider, EfCoreJobStorageProvider>();

        // The definitions of runtime jobs go to the same database
        RemoveService(builder.Services, typeof(ICliJobDefinitionStore));
        builder.Services.AddSingleton<ICliJobDefinitionStore, EfCoreJobDefinitionStore>();

        return builder;
    }

    /// <summary>
    /// The job storage tables as source <c>qcli-jobs</c> of <paramref name="database"/> in the databases plugin
    /// (registered on the store's connection when the database is not added yet): migration <c>1</c> creates the
    /// tables, <c>2</c> adds the <c>StartedAt</c> indexes to tables of 1.0.0-beta.29 and older. Call
    /// <see cref="AddEfCoreJobStorage"/> too.
    /// </summary>
    public static CliDatabasesBuilder AddJobStorageSchema(this CliDatabasesBuilder builder, string database,
        Action<CliMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<JobStorageDbContext>(database, "qcli-jobs", "job runs, logs and states tables", configure,
            QcliEfStoreSchema.IndexUpgrade<JobStorageDbContext>("2", "StartedAt indexes on the job runs"),
            QcliEfStoreSchema.TableUpgrade<JobStorageDbContext>("3", "job definitions and their versions tables"));

    private static void RemoveService(IServiceCollection services, Type serviceType)
    {
        var descriptors = services.Where(d => d.ServiceType == serviceType).ToList();
        foreach (var d in descriptors)
            services.Remove(d);
    }
}

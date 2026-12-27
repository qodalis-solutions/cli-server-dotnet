using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Flows.EfCore;

/// <summary>Keeps the flows plugin's data in a database through EF Core.</summary>
public static class EfCoreFlowsExtensions
{
    /// <summary>
    /// Keeps flows, their versions, runs and step rows in a database with the plugin's own <see cref="FlowsDbContext"/> instead of in memory. The tables
    /// (<c>QcliFlows</c>, …) are created on first use, by the databases plugin (<see cref="AddFlowsSchema"/>) or by the host's migrations
    /// (<c>modelBuilder.ApplyQcliFlows()</c> with <c>o =&gt; o.EnsureCreated = false</c>).
    /// </summary>
    /// <param name="builder">The CLI builder.</param>
    /// <param name="configure">Configures the context's options (the provider and its connection).</param>
    /// <param name="options">The tables' names (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>) and <c>EnsureCreated</c>.</param>
    public static CliBuilder AddFlowsEfCore(this CliBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreFlowsStoreOptions>? options = null)
    {
        var storeOptions = new EfCoreFlowsStoreOptions();
        options?.Invoke(storeOptions);
        var tables = QcliEfTables.Resolve(storeOptions, FlowsModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => "qcli_" + n));
        builder.Services.AddDbContextFactory<FlowsDbContext>(o =>
        {
            configure(o);
            o.UseQcliTables(tables);
        });
        return UseStore<FlowsDbContext>(builder, storeOptions);
    }

    /// <summary>
    /// Keeps the flows in the host's own <typeparamref name="TContext"/>, whose model has the flows entities (<c>modelBuilder.ApplyQcliFlows()</c> in its
    /// <c>OnModelCreating</c>): the host's EF migrations create the tables. The context is read from the container (a factory when the host registered one,
    /// else a scoped context). Give <c>ApplyQcliFlows</c> the same names as <paramref name="options"/> when the defaults are changed.
    /// </summary>
    public static CliBuilder AddFlowsEfCore<TContext>(this CliBuilder builder, Action<EfCoreFlowsStoreOptions>? options = null) where TContext : DbContext
    {
        var storeOptions = new EfCoreFlowsStoreOptions();
        options?.Invoke(storeOptions);
        return UseStore<TContext>(builder, storeOptions);
    }

    private static CliBuilder UseStore<TContext>(CliBuilder builder, EfCoreFlowsStoreOptions options) where TContext : DbContext
    {
        builder.Services.RemoveAll<IFlowsStore>();
        builder.Services.AddSingleton<IFlowsStore>(sp => new EfCoreFlowsStore<TContext>(sp, options));
        return builder.AddInstalledPlugin(typeof(EfCoreFlowsStore<>).Assembly);
    }

    /// <summary>
    /// The flows tables as source <c>qcli-flows</c> of <paramref name="database"/> in the databases plugin (registered on the store's connection when the
    /// database is not added yet): migration <c>1</c> creates the tables with the provider's SQL, <c>2</c> adds the <c>(Status, CreatedAt)</c> and <c>(Status, FlowId)</c> indexes of the
    /// runs table to tables of the first release, <c>3</c> the custom actions table (<c>QcliFlowActions</c>) to tables of an earlier version, <c>4</c> the tables of
    /// the tasks for people (<c>QcliFlowTasks</c>, <c>QcliFlowTaskActors</c>) and <c>5</c> the column <c>RunnersJson</c> of the flows table (who may start a flow) <c>6</c> the webhook tokens table (<c>QcliFlowHooks</c>) <c>7</c> the column <c>PendingJson</c> of the runs table (signals that came before their step parked) and <c>8</c> the columns that say why a run waits and whether it is a debug run (<c>WaitKind</c>, <c>WaitNodeId</c>, <c>WaitSince</c>, <c>WaitRef</c>, <c>WaitDetail</c>, <c>Debug</c>) and the <c>TraceJson</c> column of the step rows and <c>9</c> the column <c>WaitDataJson</c> (the facts of a wait as fields) and <c>10</c> the event waits table (<c>QcliFlowEventWaits</c>: the runs parked on <c>wait_for_event</c>) and <c>11</c> the column <c>LastTriggerErrorJson</c> of the flows table (the last trigger error of a flow). Call
    /// <see cref="AddFlowsEfCore(CliBuilder, Action{DbContextOptionsBuilder}, Action{EfCoreFlowsStoreOptions}?)"/> too.
    /// </summary>
    public static CliDatabasesBuilder AddFlowsSchema(this CliDatabasesBuilder builder, string database, Action<CliMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<FlowsDbContext>(database, FlowsModelBuilderExtensions.MigrationSource, "flows, versions, runs and step rows tables", configure,
            QcliEfStoreSchema.IndexUpgrade<FlowsDbContext>("2", "Status indexes on the flow runs"),
            QcliEfStoreSchema.TableUpgrade<FlowsDbContext>("3", "Custom actions table"),
            QcliEfStoreSchema.TableUpgrade<FlowsDbContext>("4", "Tasks for people tables"),
            QcliEfStoreSchema.ColumnUpgrade<FlowsDbContext>("5", "Who may start a flow", typeof(FlowEntity), nameof(FlowEntity.RunnersJson)),
            QcliEfStoreSchema.TableUpgrade<FlowsDbContext>("6", "Webhook tokens table"),
            QcliEfStoreSchema.ColumnUpgrade<FlowsDbContext>("7", "Signals that came before their step parked", typeof(FlowRunEntity), nameof(FlowRunEntity.PendingJson)),
            QcliEfStoreSchema.ColumnsUpgrade<FlowsDbContext>("8", "Why a run waits, debug runs and the trace of a step",
                (typeof(FlowRunEntity), [nameof(FlowRunEntity.Debug), nameof(FlowRunEntity.WaitKind), nameof(FlowRunEntity.WaitNodeId), nameof(FlowRunEntity.WaitSince), nameof(FlowRunEntity.WaitRef), nameof(FlowRunEntity.WaitDetail)]),
                (typeof(FlowRunStepEntity), [nameof(FlowRunStepEntity.TraceJson)])),
            QcliEfStoreSchema.ColumnUpgrade<FlowsDbContext>("9", "The facts of a wait as fields", typeof(FlowRunEntity), nameof(FlowRunEntity.WaitDataJson)),
            QcliEfStoreSchema.TableUpgrade<FlowsDbContext>("10", "Event waits table"),
            QcliEfStoreSchema.ColumnUpgrade<FlowsDbContext>("11", "The last trigger error of a flow", typeof(FlowEntity), nameof(FlowEntity.LastTriggerErrorJson)));
}

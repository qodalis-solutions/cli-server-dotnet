using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Flows.EfCore;

/// <summary>Keeps the flows plugin's data in a database through EF Core.</summary>
public static class EfCoreFlowsExtensions
{
    /// <summary>
    /// Keeps flows, their versions, runs and step rows in a database with the plugin's own <see cref="FlowsDbContext"/> instead of in memory. The tables
    /// (<c>QdFlows</c>, …) are created on first use, by the databases plugin (<see cref="AddFlowsSchema"/>) or by the host's migrations
    /// (<c>modelBuilder.ApplyQdFlows()</c> with <c>o =&gt; o.EnsureCreated = false</c>).
    /// </summary>
    /// <param name="builder">The CLI builder.</param>
    /// <param name="configure">Configures the context's options (the provider and its connection).</param>
    /// <param name="options">The tables' names (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>) and <c>EnsureCreated</c>.</param>
    public static QdBuilder AddFlowsEfCore(this QdBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreFlowsStoreOptions>? options = null)
    {
        var storeOptions = new EfCoreFlowsStoreOptions();
        options?.Invoke(storeOptions);
        var tables = QdEfTables.Resolve(storeOptions, FlowsModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => QdPreviousNames.FirstGenerationTable(n)));
        builder.Services.AddDbContextFactory<FlowsDbContext>(o =>
        {
            configure(o);
            o.UseQdTables(tables);
        });
        return UseStore<FlowsDbContext>(builder, storeOptions);
    }

    /// <summary>
    /// Keeps the flows in the host's own <typeparamref name="TContext"/>, whose model has the flows entities (<c>modelBuilder.ApplyQdFlows()</c> in its
    /// <c>OnModelCreating</c>): the host's EF migrations create the tables. The context is read from the container (a factory when the host registered one,
    /// else a scoped context). Give <c>ApplyQdFlows</c> the same names as <paramref name="options"/> when the defaults are changed.
    /// </summary>
    public static QdBuilder AddFlowsEfCore<TContext>(this QdBuilder builder, Action<EfCoreFlowsStoreOptions>? options = null) where TContext : DbContext
    {
        var storeOptions = new EfCoreFlowsStoreOptions();
        options?.Invoke(storeOptions);
        return UseStore<TContext>(builder, storeOptions);
    }

    private static QdBuilder UseStore<TContext>(QdBuilder builder, EfCoreFlowsStoreOptions options) where TContext : DbContext
    {
        builder.Services.RemoveAll<IFlowsStore>();
        builder.Services.AddSingleton<IFlowsStore>(sp => new EfCoreFlowsStore<TContext>(sp, options));
        return builder.AddInstalledPlugin(typeof(EfCoreFlowsStore<>).Assembly);
    }

    /// <summary>
    /// The flows tables as source <c>qd-flows</c> of <paramref name="database"/> in the databases plugin (registered on the store's connection when the
    /// database is not added yet): migration <c>1</c> creates the tables with the provider's SQL, <c>2</c> adds the <c>(Status, CreatedAt)</c> and <c>(Status, FlowId)</c> indexes of the
    /// runs table to tables of the first release, <c>3</c> the custom actions table (<c>QdFlowActions</c>) to tables of an earlier version, <c>4</c> the tables of
    /// the tasks for people (<c>QdFlowTasks</c>, <c>QdFlowTaskActors</c>) and <c>5</c> the column <c>RunnersJson</c> of the flows table (who may start a flow) <c>6</c> the webhook tokens table (<c>QdFlowHooks</c>) <c>7</c> the column <c>PendingJson</c> of the runs table (signals that came before their step parked) and <c>8</c> the columns that say why a run waits and whether it is a debug run (<c>WaitKind</c>, <c>WaitNodeId</c>, <c>WaitSince</c>, <c>WaitRef</c>, <c>WaitDetail</c>, <c>Debug</c>) and the <c>TraceJson</c> column of the step rows and <c>9</c> the column <c>WaitDataJson</c> (the facts of a wait as fields) and <c>10</c> the event waits table (<c>QdFlowEventWaits</c>: the runs parked on <c>wait_for_event</c>) and <c>11</c> the column <c>LastTriggerErrorJson</c> of the flows table (the last trigger error of a flow) and <c>12</c> the columns <c>ScopePlugin</c> and <c>ScopeId</c> of the flows table with their index (what a flow belongs to; <c>Down</c> drops the index and the columns) and <c>13</c> the column <c>RecipeJson</c> of the flows table (what a plugin made a flow from). Call
    /// <see cref="AddFlowsEfCore(QdBuilder, Action{DbContextOptionsBuilder}, Action{EfCoreFlowsStoreOptions}?)"/> too.
    /// </summary>
    public static QdDatabasesBuilder AddFlowsSchema(this QdDatabasesBuilder builder, string database, Action<QdMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<FlowsDbContext>(database, FlowsModelBuilderExtensions.MigrationSource, "flows, versions, runs and step rows tables", configure,
            QdEfStoreSchema.IndexUpgrade<FlowsDbContext>("2", "Status indexes on the flow runs"),
            QdEfStoreSchema.TableUpgrade<FlowsDbContext>("3", "Custom actions table"),
            QdEfStoreSchema.TableUpgrade<FlowsDbContext>("4", "Tasks for people tables"),
            QdEfStoreSchema.ColumnUpgrade<FlowsDbContext>("5", "Who may start a flow", typeof(FlowEntity), nameof(FlowEntity.RunnersJson)),
            QdEfStoreSchema.TableUpgrade<FlowsDbContext>("6", "Webhook tokens table"),
            QdEfStoreSchema.ColumnUpgrade<FlowsDbContext>("7", "Signals that came before their step parked", typeof(FlowRunEntity), nameof(FlowRunEntity.PendingJson)),
            QdEfStoreSchema.ColumnsUpgrade<FlowsDbContext>("8", "Why a run waits, debug runs and the trace of a step",
                (typeof(FlowRunEntity), [nameof(FlowRunEntity.Debug), nameof(FlowRunEntity.WaitKind), nameof(FlowRunEntity.WaitNodeId), nameof(FlowRunEntity.WaitSince), nameof(FlowRunEntity.WaitRef), nameof(FlowRunEntity.WaitDetail)]),
                (typeof(FlowRunStepEntity), [nameof(FlowRunStepEntity.TraceJson)])),
            QdEfStoreSchema.ColumnUpgrade<FlowsDbContext>("9", "The facts of a wait as fields", typeof(FlowRunEntity), nameof(FlowRunEntity.WaitDataJson)),
            QdEfStoreSchema.TableUpgrade<FlowsDbContext>("10", "Event waits table"),
            QdEfStoreSchema.ColumnUpgrade<FlowsDbContext>("11", "The last trigger error of a flow", typeof(FlowEntity), nameof(FlowEntity.LastTriggerErrorJson)),
            ScopeUpgrade(),
            RecipeUpgrade());

    /// <summary>
    /// Migration <c>12</c>, the scope of a flow: <c>ScopePlugin</c> and <c>ScopeId</c> (nullable, no default), each added only when the table lacks it, then the index on both, created when missing.
    /// Re-runnable after a failure part way; a new database has all of it from migration 1 (the model). <c>Down</c> drops the index, then both columns; the flows stay without a scope.
    /// </summary>
    private static QdMigration ScopeUpgrade() => new()
    {
        Id = "12",
        Name = "The scope of a flow (what it belongs to)",
        Transaction = false,
        Up = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<FlowsDbContext>(session);
            var db = lease.Context;
            if (db.Model.FindEntityType(typeof(FlowEntity))?.GetTableName() is { } table)
                await QdEfStoreSchema.EnsureColumnsAsync(db, table, [nameof(FlowEntity.ScopePlugin), nameof(FlowEntity.ScopeId)], session.CancellationToken);
            await QdEfStoreSchema.EnsureIndexesAsync(db, session.CancellationToken);
        }),
        Down = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<FlowsDbContext>(session);
            if (lease.Context.Model.FindEntityType(typeof(FlowEntity)) is not { } type || type.GetTableName() is not { } table) return;
            var schema = type.GetSchema();
            var index = $"IX_{table}_{nameof(FlowEntity.ScopePlugin)}_{nameof(FlowEntity.ScopeId)}";
            if (await QdSqlSchema.IndexExistsAsync(session, table, index, schema))
                await session.ExecuteAsync(session.Dialect is QdSqlDialects.SqlServer or QdSqlDialects.MySql
                    ? $"DROP INDEX {QdSqlSchema.QuoteIdent(session.Dialect, index)} ON {QdSqlSchema.QuoteTable(session.Dialect, table, schema)}"
                    : $"DROP INDEX {QdSqlSchema.QuoteTable(session.Dialect, index, schema)}");
            foreach (var column in new[] { nameof(FlowEntity.ScopeId), nameof(FlowEntity.ScopePlugin) })
                if (await QdSqlSchema.ColumnExistsAsync(session, table, column, schema))
                    await session.ExecuteAsync($"ALTER TABLE {QdSqlSchema.QuoteTable(session.Dialect, table, schema)} DROP COLUMN {QdSqlSchema.QuoteIdent(session.Dialect, column)}");
        }),
    };

    /// <summary>
    /// Migration <c>13</c>, what a plugin made a flow from: the nullable column <c>RecipeJson</c>, added only when the table lacks it. Re-runnable; a new database has it from migration 1 (the model).
    /// <c>Down</c> drops the column; the flows stay without a marker.
    /// </summary>
    private static QdMigration RecipeUpgrade() => new()
    {
        Id = "13",
        Name = "What a plugin made a flow from (recipe)",
        Transaction = false,
        Up = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<FlowsDbContext>(session);
            if (lease.Context.Model.FindEntityType(typeof(FlowEntity))?.GetTableName() is { } table)
                await QdEfStoreSchema.EnsureColumnsAsync(lease.Context, table, [nameof(FlowEntity.RecipeJson)], session.CancellationToken);
        }),
        Down = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<FlowsDbContext>(session);
            if (lease.Context.Model.FindEntityType(typeof(FlowEntity)) is not { } type || type.GetTableName() is not { } table) return;
            var schema = type.GetSchema();
            if (await QdSqlSchema.ColumnExistsAsync(session, table, nameof(FlowEntity.RecipeJson), schema))
                await session.ExecuteAsync($"ALTER TABLE {QdSqlSchema.QuoteTable(session.Dialect, table, schema)} DROP COLUMN {QdSqlSchema.QuoteIdent(session.Dialect, nameof(FlowEntity.RecipeJson))}");
        }),
    };
}

using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Tasks.EfCore;

/// <summary>Keeps the tasks plugin's data in a database through EF Core.</summary>
public static class EfCoreTasksExtensions
{
    /// <summary>
    /// Keeps projects, tasks, comments and the rest in a database with the plugin's own <see cref="TasksDbContext"/> instead of in memory. The tables
    /// (<c>QdTasksProjects</c>, …) are created on first use, by the databases plugin (<see cref="AddTasksSchema"/>) or by the host's migrations
    /// (<c>modelBuilder.ApplyQdTasks()</c> with <c>o =&gt; o.EnsureCreated = false</c>).
    /// </summary>
    /// <param name="builder">The CLI builder.</param>
    /// <param name="configure">Configures the context's options (the provider and its connection).</param>
    /// <param name="options">The tables' names (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>) and <c>EnsureCreated</c>.</param>
    public static QdBuilder AddTasksEfCore(this QdBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreTasksStoreOptions>? options = null)
    {
        var storeOptions = new EfCoreTasksStoreOptions();
        options?.Invoke(storeOptions);
        var tables = QdEfTables.Resolve(storeOptions, TasksModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => QdPreviousNames.FirstGenerationTable(n)));
        builder.Services.AddDbContextFactory<TasksDbContext>(o =>
        {
            configure(o);
            o.UseQdTables(tables);
        });
        return UseStore<TasksDbContext>(builder, storeOptions);
    }

    /// <summary>
    /// Keeps the tasks in the host's own <typeparamref name="TContext"/>, whose model has the tasks entities (<c>modelBuilder.ApplyQdTasks()</c> in its
    /// <c>OnModelCreating</c>): the host's EF migrations create the tables. The context is read from the container (a factory when the host registered one,
    /// else a scoped context). Give <c>ApplyQdTasks</c> the same names as <paramref name="options"/> when the defaults are changed.
    /// </summary>
    public static QdBuilder AddTasksEfCore<TContext>(this QdBuilder builder, Action<EfCoreTasksStoreOptions>? options = null) where TContext : DbContext
    {
        var storeOptions = new EfCoreTasksStoreOptions();
        options?.Invoke(storeOptions);
        return UseStore<TContext>(builder, storeOptions);
    }

    private static QdBuilder UseStore<TContext>(QdBuilder builder, EfCoreTasksStoreOptions options) where TContext : DbContext
    {
        builder.Services.RemoveAll<ITasksStore>();
        builder.Services.AddSingleton<ITasksStore>(sp => new EfCoreTasksStore<TContext>(sp, options));
        return builder.AddInstalledPlugin(typeof(EfCoreTasksStore<>).Assembly);
    }

    /// <summary>
    /// The tasks tables as source <c>qd-tasks</c> of <paramref name="database"/> in the databases plugin (registered on the store's connection when the
    /// database is not added yet): migration <c>1</c> creates the tables with the provider's SQL and <c>2</c> adds the reminder runs table
    /// (<c>QdTasksReminderRuns</c>: one row per day the daily reminders ran) to tables of an earlier version. Call
    /// <see cref="AddTasksEfCore(QdBuilder, Action{DbContextOptionsBuilder}, Action{EfCoreTasksStoreOptions}?)"/> too.
    /// </summary>
    public static QdDatabasesBuilder AddTasksSchema(this QdDatabasesBuilder builder, string database, Action<QdMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<TasksDbContext>(database, TasksModelBuilderExtensions.MigrationSource, "tasks, members, statuses, labels, comments, activity, watchers and mentions tables", configure,
            QdEfStoreSchema.TableUpgrade<TasksDbContext>("2", "Reminder runs table"),
            // 3: flows and tasks together (spec 19.1): a task a step of a flow made is found again by (Source, SourceRef) so a retried step makes it once; the comment of a step
            // carries the same key; the memberships of a flow are read by subject
            new QdMigration
            {
                Id = "3",
                Name = "flow steps: source references and memberships by subject",
                Transaction = false,
                Up = QdMigrationStep.FromCode(async session =>
                {
                    await using var lease = await QdEfCoreContexts.CreateAsync<TasksDbContext>(session);
                    if (lease.Context.Model.FindEntityType(typeof(TasksCommentEntity))?.GetTableName() is { } comments)
                        await QdEfStoreSchema.EnsureColumnsAsync(lease.Context, comments, [nameof(TasksCommentEntity.SourceRef)], session.CancellationToken);
                    await QdEfStoreSchema.EnsureIndexesAsync(lease.Context, session.CancellationToken);
                }),
            });
}

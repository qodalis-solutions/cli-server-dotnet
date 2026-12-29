using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Messaging.EfCore;

/// <summary>Keeps the messaging plugin's data in a database through EF Core.</summary>
public static class EfCoreMessagingExtensions
{
    /// <summary>
    /// Keeps the messaging in a database with the plugin's own <see cref="MessagingDbContext"/> instead of in memory. The tables
    /// (<c>QdMessages</c>, …) are created on first use, by the databases plugin (<see cref="AddMessagingSchema"/>) or by
    /// the host's migrations (<c>modelBuilder.ApplyQdMessaging()</c> with <c>o =&gt; o.EnsureCreated = false</c>). Call it before or
    /// after <c>AddMessaging</c>.
    /// </summary>
    /// <param name="builder">The CLI builder.</param>
    /// <param name="configure">Configures the context's options (the provider and its connection).</param>
    /// <param name="options">The tables' names (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>) and <c>EnsureCreated</c>.</param>
    public static QdBuilder AddMessagingEfCore(this QdBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreMessagingStoreOptions>? options = null)
    {
        var storeOptions = new EfCoreMessagingStoreOptions();
        options?.Invoke(storeOptions);
        var tables = QdEfTables.Resolve(storeOptions, MessagingModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => QdPreviousNames.FirstGenerationTable(n)));
        builder.Services.AddDbContextFactory<MessagingDbContext>(o =>
        {
            configure(o);
            o.UseQdTables(tables);
        });
        return UseStore<MessagingDbContext>(builder, storeOptions);
    }

    /// <summary>
    /// Keeps the messaging in the host's own <typeparamref name="TContext"/>, whose model has the messaging entities
    /// (<c>modelBuilder.ApplyQdMessaging()</c> in its <c>OnModelCreating</c>): the host's EF migrations create the tables, as RateBell does.
    /// The context is read from the container (a factory when the host registered one, else a scoped context). Give
    /// <c>ApplyQdMessaging</c> the same names as <paramref name="options"/> when the defaults are changed.
    /// </summary>
    public static QdBuilder AddMessagingEfCore<TContext>(this QdBuilder builder, Action<EfCoreMessagingStoreOptions>? options = null) where TContext : DbContext
    {
        var storeOptions = new EfCoreMessagingStoreOptions();
        options?.Invoke(storeOptions);
        return UseStore<TContext>(builder, storeOptions);
    }

    private static QdBuilder UseStore<TContext>(QdBuilder builder, EfCoreMessagingStoreOptions options) where TContext : DbContext
    {
        builder.Services.RemoveAll<IMessagingStore>();
        builder.Services.AddSingleton<IMessagingStore>(sp => new EfCoreMessagingStore<TContext>(sp, options));
        return builder.AddInstalledPlugin(typeof(EfCoreMessagingStore<>).Assembly);
    }

    /// <summary>
    /// The messaging tables as source <c>qd-messaging</c> of <paramref name="database"/> in the databases plugin (registered on the
    /// store's connection when the database is not added yet): migration <c>1</c> creates the tables with the provider's SQL. Call
    /// <see cref="AddMessagingEfCore(QdBuilder, Action{DbContextOptionsBuilder}, Action{EfCoreMessagingStoreOptions}?)"/> too.
    /// </summary>
    public static QdDatabasesBuilder AddMessagingSchema(this QdDatabasesBuilder builder, string database, Action<QdMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<MessagingDbContext>(database, "qd-messaging", "messaging messages, templates, providers and suppressions tables", configure,
            new QdMigration
            {
                Id = "2",
                Name = "messaging attachments: their table and the Attachments columns",
                Transaction = false,
                Up = QdMigrationStep.FromCode(async session =>
                {
                    await using var lease = await QdEfCoreContexts.CreateAsync<MessagingDbContext>(session);
                    await QdEfStoreSchema.EnsureAsync(lease.Context, new Dictionary<string, string>(), session.CancellationToken);
                    await EfCoreMessagingStore<MessagingDbContext>.EnsureAttachmentColumnsAsync(lease.Context, session.CancellationToken);
                }),
            });
}

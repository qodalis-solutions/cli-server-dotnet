using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugin.Audit.Extensions;

namespace Qodalis.Server.Plugin.Audit.EfCore;

/// <summary>
/// Extension methods for keeping the audit log in a database.
/// </summary>
public static class EfCoreAuditStoreExtensions
{
    /// <summary>
    /// Keeps the audit log in a database through EF Core instead of in memory, and adds the audit plugin. Call it
    /// before or after <c>AddUsers</c> (which keeps it). The table (<c>QdAuditEntries</c>) is created on first use
    /// (renaming the <c>audit_entries</c> of 1.0.0-beta.29 and older), by the databases plugin
    /// (<see cref="AddAuditStoreSchema"/>), or by the host's migrations with <c>modelBuilder.ApplyAuditStorageModel()</c>.
    /// </summary>
    /// <param name="builder">The CLI builder instance.</param>
    /// <param name="configure">Callback to configure the <see cref="DbContextOptionsBuilder"/> (e.g., connection string).</param>
    /// <param name="options">The table's name (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>, <c>LegacyTableNames</c>).</param>
    /// <returns>The builder for chaining.</returns>
    public static QdBuilder AddEfCoreAuditStore(this QdBuilder builder, Action<DbContextOptionsBuilder> configure,
        Action<EfCoreAuditStoreOptions>? options = null) =>
        AddEfCoreAuditStorage(builder, configure, options).AddAudit();

    /// <summary>
    /// The store alone (the plugin entry, <c>audit-efcore</c>): no routes and no Console page, which the audit plugin
    /// adds, in code or from the marketplace, before or after it. Installed from the marketplace, this package carries its
    /// own copy of the audit plugin's assembly; adding the plugin from that copy too routed <c>/api/v1/qd/audit</c>
    /// twice (500).
    /// </summary>
    internal static QdBuilder AddEfCoreAuditStorage(QdBuilder builder, Action<DbContextOptionsBuilder> configure,
        Action<EfCoreAuditStoreOptions>? options = null)
    {
        var storeOptions = new EfCoreAuditStoreOptions();
        options?.Invoke(storeOptions);
        var legacy = new Dictionary<string, string> { [AuditStorageModelBuilderExtensions.TableBaseName] = AuditStorageModelBuilderExtensions.LegacyTableName };
        var tables = QdEfTables.Resolve(storeOptions, legacy);
        builder.Services.AddDbContextFactory<AuditStorageDbContext>(o =>
        {
            configure(o);
            o.UseQdTables(tables);
        });
        builder.Services.AddSingleton(QdEfStoreRenames<AuditStorageDbContext>.For(tables, storeOptions, legacy));
        builder.Services.UseAuditStore<EfCoreAuditStore>();
        return builder.AddInstalledPlugin(typeof(EfCoreAuditStore).Assembly);
    }

    /// <summary>
    /// The audit log's table as source <c>qd-audit</c> of <paramref name="database"/> in the databases plugin
    /// (registered on the store's connection when the database is not added yet), so the Console shows it and
    /// startup applies it: <c>qd.AddDatabases(d =&gt; d.AddAuditStoreSchema("cli", db =&gt; db.ApplyMigrationsOnStartup()))</c>.
    /// Call <see cref="AddEfCoreAuditStore"/> too.
    /// </summary>
    public static QdDatabasesBuilder AddAuditStoreSchema(this QdDatabasesBuilder builder, string database,
        Action<QdMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<AuditStorageDbContext>(database, "qd-audit", "audit log table", configure);
}

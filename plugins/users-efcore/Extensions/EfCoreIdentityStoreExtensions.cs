using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugin.Identity;

namespace Qodalis.Cli.Plugin.Users.EfCore;

/// <summary>Extension methods for keeping the identity plugin's linked sign-in accounts in a database.</summary>
public static class EfCoreIdentityStoreExtensions
{
    /// <summary>
    /// Keeps the identity plugin's links (a user's account at GitHub and the like) in a database through EF Core instead of in memory, so they survive
    /// restarts and are shared by every instance. Call it before or after <c>AddIdentity</c>. The table (<c>QcliIdentities</c>) is created on first use, by the
    /// databases plugin (<see cref="AddIdentityStoreSchema"/>), or by the host's migrations with <c>modelBuilder.ApplyIdentityStorageModel()</c>.
    /// </summary>
    /// <param name="builder">The CLI builder instance.</param>
    /// <param name="configure">Callback to configure the <see cref="DbContextOptionsBuilder"/> (e.g., connection string).</param>
    /// <param name="options">Optional table names (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>).</param>
    public static CliBuilder AddEfCoreIdentityStore(this CliBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreIdentityStoreOptions>? options = null)
    {
        var storeOptions = new EfCoreIdentityStoreOptions();
        options?.Invoke(storeOptions);
        var tables = QcliEfTables.Resolve(storeOptions, new Dictionary<string, string>());
        builder.Services.AddDbContextFactory<IdentityStorageDbContext>(o =>
        {
            configure(o);
            o.UseQcliTables(tables);
        });
        builder.Services.RemoveAll<ICliIdentityStore>();
        builder.Services.AddSingleton<ICliIdentityStore>(sp => new EfCoreIdentityStore(sp.GetRequiredService<IDbContextFactory<IdentityStorageDbContext>>()));
        return builder;
    }

    /// <summary>
    /// The identity link table as source <c>qcli-identities</c> of <paramref name="database"/> in the databases plugin. Call
    /// <see cref="AddEfCoreIdentityStore"/> too.
    /// </summary>
    public static CliDatabasesBuilder AddIdentityStoreSchema(this CliDatabasesBuilder builder, string database, Action<CliMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<IdentityStorageDbContext>(database, "qcli-identities", "Identity link table", configure);
}

using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Users.EfCore.UsersEfCorePluginEntry), Id = "users-efcore", Order = 5)]

namespace Qodalis.Server.Plugin.Users.EfCore;

/// <summary>
/// The users plugin's API tokens in a database from the Console (or <c>qd.AddPlugin&lt;UsersEfCorePluginEntry&gt;(...)</c>):
/// loads at order 5, before the users plugin (<see cref="QdPluginOrder.Auth"/>). The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and
/// table prefix are settings kept in <c>plugin-settings.json</c> and read while the server starts; a
/// connection that does not exist makes it <c>needs-configuration</c> and the tokens stay in memory.
/// </summary>
public sealed class UsersEfCorePluginEntry : IQdPluginEntry
{
    /// <summary>It requires the users plugin, which takes its token store, and loads before it (<c>before:</c>).</summary>
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["users"] = "before:*" };

    public void Register(QdPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Users storage", "The database the API tokens are kept in", "users.db");
        if (configure != null)
        {
            context.Builder.AddEfCoreApiTokenStore(configure, o => tables(o));
            // The identity plugin's links, when it is there, share the database (its table is created on first use)
            context.Builder.AddEfCoreIdentityStore(configure, o => tables(o));
        }
    }
}

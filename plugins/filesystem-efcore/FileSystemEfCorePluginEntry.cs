using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.FileSystem.EfCore.FileSystemEfCorePluginEntry), Id = "filesystem-efcore")]

namespace Qodalis.Server.Plugin.FileSystem.EfCore;

/// <summary>
/// The file storage in a database from the Console (or <c>qd.AddPlugin&lt;FileSystemEfCorePluginEntry&gt;(new { connection = "a connection, or none for its SQLite file" })</c>):
/// the filesystem API over files kept through EF Core, read-only unless <c>readOnly</c> is turned off. The dialect,
/// connection (a secret) and table prefix are kept in <c>plugin-settings.json</c> and read while the server starts;
/// a connection that does not exist, or has no EF Core dialect, makes it <c>needs-configuration</c>. Refused when the storage is already set.
/// </summary>
public sealed class FileSystemEfCorePluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context)
    {
        if (context.Builder.HasFileStorage) throw new InvalidOperationException("the filesystem storage is already set by the host or another plugin");
        var (settings, configure, tables) = context.EfStore("Filesystem (database)", "Files kept in a database", "files.db",
            [FileSystemPluginEntry.ReadOnlySetting("Uploads, new folders and deletes are refused")]);
        if (configure == null) return;
        var db = new DbContextOptionsBuilder<FileStorageDbContext>();
        configure(db);
        var files = new FileSystemOptions();
        files.UseEfCore(db.Options, tables);
        var storage = files.Provider!;
        context.Builder.AddFileSystem(o => o.Provider = settings.Flag("readOnly", true) ? new ReadOnlyFileStorageProvider(storage) : storage);
    }
}

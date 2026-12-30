using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.FileSystem.EfCore;

/// <summary>
/// Extension methods for configuring the EF Core file storage provider on <see cref="FileSystemOptions"/>.
/// </summary>
public static class EfCoreFileSystemExtensions
{
    /// <summary>
    /// Configures the file system to use Entity Framework Core as the storage backend. The table is
    /// <c>QdFiles</c> (<paramref name="tables"/>: <c>TablePrefix</c>, <c>Tables["Files"]</c>, <c>Schema</c>); the
    /// <c>files</c> table of 1.0.0-beta.29 and older is renamed, keeping the files, unless <c>LegacyTableNames</c>.
    /// </summary>
    /// <param name="options">The file system options to configure.</param>
    /// <param name="dbOptions">The EF Core database context options for <see cref="FileStorageDbContext"/>.</param>
    /// <param name="tables">The table's name.</param>
    public static void UseEfCore(this FileSystemOptions options, DbContextOptions<FileStorageDbContext> dbOptions,
        Action<QdTableNameOptions>? tables = null)
    {
        var names = new QdTableNameOptions();
        tables?.Invoke(names);
        var legacy = new Dictionary<string, string> { [FileStorageDbContext.TableBaseName] = FileStorageDbContext.LegacyTableName };
        var resolved = QdEfTables.Resolve(names, legacy);
        var builder = new DbContextOptionsBuilder<FileStorageDbContext>(dbOptions);
        builder.UseQdTables(resolved);
        var db = new FileStorageDbContext(builder.Options);
        options.Provider = new EfCoreFileStorageProvider(db, QdEfStoreRenames<FileStorageDbContext>.For(resolved, names, legacy).Renames);
    }

    /// <summary>
    /// The files tables as source <c>qd-filesystem-efcore</c> of <paramref name="database"/> in the databases plugin (registered on the store's connection when the database is not added
    /// yet): migration <c>1</c> creates the tables, <c>2</c> gives the path columns a binary collation on SQL Server and MySQL (their default collations ignore case) and the database its
    /// generation (part of every etag). <c>Down</c> of <c>2</c> gives the columns the database's collation back and drops the generation. The provider runs the same step on first use.
    /// </summary>
    public static QdDatabasesBuilder AddFilesystemSchema(this QdDatabasesBuilder builder, string database, Action<QdMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<FileStorageDbContext>(database, FileStorageSchema.MigrationSource, "files and their generation tables", configure, FileStorageSchema.Upgrades());
}

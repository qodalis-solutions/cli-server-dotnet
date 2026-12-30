using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.FileSystem.EfCore;

/// <summary>
/// The upgrade of the files table of an earlier release (step 2 of the source <see cref="MigrationSource"/>, and run by the provider on first use, as everything it adds): the
/// <c>Path</c> and <c>ParentPath</c> columns get a binary collation on SQL Server and MySQL (their default collations compare <c>=</c> without case, so a path that differs in case
/// found another row), and the database gets its generation (a value made once with the database, part of every etag, so a database made again never repeats an etag).
/// Safe to run again: what is done is left alone.
/// </summary>
public static class FileStorageSchema
{
    /// <summary>The name of the migration source the databases plugin runs (<c>AddFilesystemSchema</c>).</summary>
    public const string MigrationSource = "qd-filesystem-efcore";

    /// <summary>A binary (case-sensitive) collation for paths on SQL Server and MySQL/MariaDB (as the site store's); <c>null</c> for providers that compare case-sensitively already.</summary>
    public static string? CaseSensitiveCollationFor(string? providerName) => providerName switch
    {
        not null when providerName.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) => "Latin1_General_100_BIN2_UTF8",
        not null when providerName.Contains("MySql", StringComparison.OrdinalIgnoreCase) => "utf8mb4_bin",
        _ => null,
    };

    internal static void CaseSensitive(PropertyBuilder property, string? collation)
    {
        if (collation == null) return;
        property.UseCollation(collation);
        if (!collation.StartsWith("utf8", StringComparison.OrdinalIgnoreCase)) return;
        // MySQL's Oracle provider ignores UseCollation: its own character set and collation methods are called by name
        var oracle = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x => x.GetName().Name == "MySql.EntityFrameworkCore")
            ?.GetType("MySql.EntityFrameworkCore.Extensions.MySQLPropertyBuilderExtensions");
        foreach (var (name, value) in new[] { ("ForMySQLHasCharset", "utf8mb4"), ("ForMySQLHasCollation", collation) })
            oracle?.GetMethod(name, [typeof(PropertyBuilder), typeof(string)])?.Invoke(null, [property, value]);
    }

    /// <summary>A new generation: the time in ticks and a random number (hex).</summary>
    public static string NewGeneration() =>
        DateTime.UtcNow.Ticks.ToString("x", CultureInfo.InvariantCulture) + Random.Shared.Next(0x1000, 0xffff).ToString("x", CultureInfo.InvariantCulture);

    /// <summary>The generation of the database: read, or made once when the table has none.</summary>
    public static async Task<string> EnsureGenerationAsync(FileStorageDbContext db, CancellationToken ct = default)
    {
        var row = await db.Meta.AsNoTracking().FirstOrDefaultAsync(m => m.Key == FileMetaEntity.GenerationKey, ct);
        if (row != null) return row.Value;
        try
        {
            db.Meta.Add(new FileMetaEntity { Key = FileMetaEntity.GenerationKey, Value = NewGeneration() });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception e) when (e is DbUpdateException || QdEfStoreSchema.IsUniqueViolation(e))
        {
            // another copy of the server made it first: its value wins
            db.ChangeTracker.Clear();
        }
        return (await db.Meta.AsNoTracking().FirstAsync(m => m.Key == FileMetaEntity.GenerationKey, ct)).Value;
    }

    /// <summary>Step 2, up: the generation, and the binary collation of the path columns.</summary>
    public static async Task UpAsync(FileStorageDbContext db, CancellationToken ct = default)
    {
        await EnsureGenerationAsync(db, ct);
        await ApplyCollationAsync(db, CaseSensitiveCollationFor(db.Database.ProviderName), ct);
    }

    /// <summary>
    /// Step 2, down: the path columns compare as the database does again (SQL Server <c>DATABASE_DEFAULT</c>, MySQL the schema's collation) and the generation row goes.
    /// The next start of a server of this release makes both again.
    /// </summary>
    public static async Task DownAsync(FileStorageDbContext db, CancellationToken ct = default)
    {
        if (!db.Database.IsRelational()) return;
        var provider = db.Database.ProviderName;
        var target = provider switch
        {
            not null when provider.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) => "DATABASE_DEFAULT",
            not null when provider.Contains("MySql", StringComparison.OrdinalIgnoreCase) =>
                (await db.Database.SqlQueryRaw<string>("SELECT DEFAULT_COLLATION_NAME AS `Value` FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = DATABASE()").ToListAsync(ct)).FirstOrDefault(),
            _ => null,
        };
        if (target != null && !target.EndsWith("_bin", StringComparison.OrdinalIgnoreCase)) await ApplyCollationAsync(db, target, ct, restore: true);
        var meta = db.Model.FindEntityType(typeof(FileMetaEntity))!;
        var helper = db.GetService<Microsoft.EntityFrameworkCore.Storage.ISqlGenerationHelper>();
        await db.Database.ExecuteSqlRawAsync($"DROP TABLE IF EXISTS {helper.DelimitIdentifier(meta.GetTableName()!, meta.GetSchema())}", ct);
    }

    private sealed class ColumnInfo
    {
        public string? ColumnType { get; set; }
        public string? Collation { get; set; }
        public string? Nullable { get; set; }
    }

    private static string Quote(DbContext db, string table, string? schema = null) =>
        db.GetService<Microsoft.EntityFrameworkCore.Storage.ISqlGenerationHelper>().DelimitIdentifier(table, schema);

    private static async Task<bool> TableExistsAsync(DbContext db, string table, string? schema)
    {
        var sql = db.Database.ProviderName!.Contains("MySql", StringComparison.OrdinalIgnoreCase)
            ? "SELECT COUNT(*) AS `Value` FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = {0}"
            : "SELECT COUNT(*) AS [Value] FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = {0} AND TABLE_SCHEMA = COALESCE({1}, SCHEMA_NAME())";
        object[] args = db.Database.ProviderName.Contains("MySql", StringComparison.OrdinalIgnoreCase) ? [table] : [table, (object?)schema ?? DBNull.Value];
        return (await db.Database.SqlQueryRaw<int>(sql, args).ToListAsync()).FirstOrDefault() > 0;
    }

    /// <summary>
    /// Alters the <c>Path</c> and <c>ParentPath</c> columns to <paramref name="collation"/> unless they have it already (SQL Server and MySQL only; nothing elsewhere). SQL Server
    /// cannot alter an indexed column, so the indexes on them are dropped first and made again from the model afterwards; they are made again on every run, so a run that stopped part way
    /// is finished by the next.
    /// </summary>
    private static async Task ApplyCollationAsync(FileStorageDbContext db, string? collation, CancellationToken ct, bool restore = false)
    {
        if (collation == null || !db.Database.IsRelational()) return;
        var provider = db.Database.ProviderName!;
        var sqlServer = provider.Contains("SqlServer", StringComparison.OrdinalIgnoreCase);
        var entity = db.Model.FindEntityType(typeof(FileEntity))!;
        var table = entity.GetTableName()!;
        var schema = entity.GetSchema();
        var store = StoreObjectIdentifier.Table(table, schema);
        var quotedTable = Quote(db, table, schema);
        var columns = new[] { nameof(FileEntity.Path), nameof(FileEntity.ParentPath) }.Select(p => entity.FindProperty(p)!.GetColumnName(store)).ToList();
        if (!await TableExistsAsync(db, table, schema)) return;

        var todo = new List<(string Column, ColumnInfo Info)>();
        foreach (var column in columns)
        {
            var info = sqlServer
                ? (await db.Database.SqlQueryRaw<ColumnInfo>(
                    "SELECT CASE WHEN CHARACTER_MAXIMUM_LENGTH = -1 THEN DATA_TYPE + '(max)' ELSE DATA_TYPE + '(' + CAST(CHARACTER_MAXIMUM_LENGTH AS varchar(10)) + ')' END AS ColumnType, " +
                    "COLLATION_NAME AS Collation, IS_NULLABLE AS Nullable FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = {0} AND COLUMN_NAME = {1} AND TABLE_SCHEMA = COALESCE({2}, SCHEMA_NAME())",
                    table, column, (object?)schema ?? DBNull.Value).ToListAsync(ct)).FirstOrDefault()
                : (await db.Database.SqlQueryRaw<ColumnInfo>(
                    "SELECT COLUMN_TYPE AS ColumnType, COLLATION_NAME AS `Collation`, IS_NULLABLE AS `Nullable` FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = {0} AND COLUMN_NAME = {1}",
                    table, column).ToListAsync(ct)).FirstOrDefault();
            if (info == null || info.Collation == null) continue;
            if (restore ? info.Collation.EndsWith("_bin", StringComparison.OrdinalIgnoreCase) || info.Collation.Contains("BIN", StringComparison.OrdinalIgnoreCase) : !string.Equals(info.Collation, collation, StringComparison.OrdinalIgnoreCase))
                todo.Add((column, info));
        }

        if (todo.Count > 0 && sqlServer)
            foreach (var index in entity.GetIndexes().Where(i => i.Properties.Any(p => columns.Contains(p.GetColumnName(store)))))
            {
                var name = index.GetDatabaseName(store)!;
                var exists = (await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.indexes WHERE name = {0} AND object_id = OBJECT_ID({1})", name, quotedTable).ToListAsync(ct)).First() > 0;
                if (exists) await db.Database.ExecuteSqlRawAsync($"DROP INDEX [{name.Replace("]", "]]")}] ON {quotedTable}", ct);
            }

        foreach (var (column, info) in todo)
        {
            var nullability = string.Equals(info.Nullable, "YES", StringComparison.OrdinalIgnoreCase) ? "NULL" : "NOT NULL";
            var quotedColumn = Quote(db, column);
            var sql = sqlServer
                ? $"ALTER TABLE {quotedTable} ALTER COLUMN {quotedColumn} {info.ColumnType} COLLATE {collation} {nullability}"
                : $"ALTER TABLE {quotedTable} MODIFY {quotedColumn} {info.ColumnType} CHARACTER SET utf8mb4 COLLATE {collation} {nullability}";
            await db.Database.ExecuteSqlRawAsync(sql, ct);
        }

        // the indexes the alter needed dropped (SQL Server) come back from the model; MySQL kept them
        if (sqlServer) await QdEfStoreSchema.EnsureIndexesAsync(db, ct);
    }

    /// <summary>
    /// The files schema as a migration source for the databases plugin: <c>1</c> creates the tables (<see cref="QdEfStoreSchema.Source{TContext}"/>), <c>2</c> is <see cref="UpAsync"/>
    /// (<see cref="DownAsync"/> reverts it).
    /// </summary>
    public static QdMigration[] Upgrades() =>
    [
        new QdMigration
        {
            Id = "2",
            Name = "Files: binary collation of the paths, the generation of the database",
            Transaction = false,
            Up = QdMigrationStep.FromCode(async session =>
            {
                await using var lease = await QdEfCoreContexts.CreateAsync<FileStorageDbContext>(session);
                await QdEfStoreSchema.EnsureAsync(lease.Context, new Dictionary<string, string>(), session.CancellationToken);
                await UpAsync(lease.Context, session.CancellationToken);
            }),
            Down = QdMigrationStep.FromCode(async session =>
            {
                await using var lease = await QdEfCoreContexts.CreateAsync<FileStorageDbContext>(session);
                await DownAsync(lease.Context, session.CancellationToken);
            }),
        },
    ];
}

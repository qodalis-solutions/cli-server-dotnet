namespace Qodalis.Server.Plugin.FileSystem.EfCore;

using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Plugin.Databases.EfCore;

/// <summary>
/// Entity Framework Core database context for the file storage provider.
/// </summary>
public class FileStorageDbContext : DbContext
{
    /// <summary>The table's base name: <c>QdFiles</c> with the default prefix.</summary>
    public const string TableBaseName = "Files";

    /// <summary>The base name of the table of values next to the files: <c>QdFilesMeta</c> with the default prefix.</summary>
    public const string MetaTableBaseName = "FilesMeta";

    /// <summary>The table of 1.0.0-beta.29 and older, renamed on upgrade.</summary>
    public const string LegacyTableName = "files";

    private readonly QdEfTables _tables;

    /// <summary>
    /// Gets or sets the files table.
    /// </summary>
    public DbSet<FileEntity> Files { get; set; } = null!;

    /// <summary>
    /// Gets or sets the values kept next to the files (the generation of the database).
    /// </summary>
    public DbSet<FileMetaEntity> Meta { get; set; } = null!;

    /// <summary>
    /// Initializes a new instance with the specified EF Core options.
    /// </summary>
    /// <param name="options">The database context options.</param>
    public FileStorageDbContext(DbContextOptions<FileStorageDbContext> options) : base(options)
    {
        _tables = QdEfTables.Of(options);
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FileEntity>(entity =>
        {
            entity.ToTable(_tables.Table(TableBaseName), _tables.Schema);
            entity.HasKey(e => e.Id);
            // Paths are compared exactly (case and accents count) whatever the database's collation: SQL Server and MySQL compare "=" without case by default
            var collation = FileStorageSchema.CaseSensitiveCollationFor(Database.ProviderName);
            FileStorageSchema.CaseSensitive(entity.Property(e => e.Path), collation);
            FileStorageSchema.CaseSensitive(entity.Property(e => e.ParentPath), collation);
            entity.HasIndex(e => e.Path).IsUnique();
            entity.HasIndex(e => e.ParentPath);
            entity.Property(e => e.Type).HasMaxLength(16);
        });
        modelBuilder.Entity<FileMetaEntity>(entity =>
        {
            entity.ToTable(_tables.Table(MetaTableBaseName), _tables.Schema);
            entity.HasKey(e => e.Key);
            entity.Property(e => e.Key).HasMaxLength(64);
            entity.Property(e => e.Value).HasMaxLength(64);
        });
    }
}

using Microsoft.EntityFrameworkCore;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Users.EfCore;

/// <summary>EF Core database context for the identity link table.</summary>
public class IdentityStorageDbContext : DbContext
{
    private readonly QcliEfTables _tables;

    internal DbSet<IdentityEntity> Identities { get; set; } = null!;

    public IdentityStorageDbContext(DbContextOptions<IdentityStorageDbContext> options) : base(options)
    {
        _tables = QcliEfTables.Of(options);
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyIdentityStorageModel(_tables.Table(IdentityStorageModelBuilderExtensions.TableBaseName), _tables.Schema);
    }
}

/// <summary>
/// The identity link table as part of another model, so a host that manages its database with migrations creates it in its own
/// migrations. It does not map a foreign key to the users table (the users plugin's own table, when the host has one, is the host's):
/// the store removes a user's links with <c>RemoveAllForUserAsync</c>, and the host may add <c>FK_QcliIdentities_&lt;users table&gt;_UserId</c> <c>ON DELETE CASCADE</c> itself.
/// </summary>
public static class IdentityStorageModelBuilderExtensions
{
    /// <summary>The table's base name: <c>QcliIdentities</c> with the default prefix.</summary>
    public const string TableBaseName = "Identities";

    /// <summary>
    /// Adds the identity link table (<c>QcliIdentities</c> unless named) to <paramref name="modelBuilder"/>: <c>Id</c> primary key
    /// (<c>PK_QcliIdentities</c>), unique indexes <c>IX_QcliIdentities_Provider_Subject</c> and <c>IX_QcliIdentities_UserId_Provider</c>
    /// (a user has at most one link per provider).
    /// </summary>
    public static ModelBuilder ApplyIdentityStorageModel(this ModelBuilder modelBuilder, string table = "Qcli" + TableBaseName, string? schema = null)
    {
        modelBuilder.Entity<IdentityEntity>(entity =>
        {
            entity.ToTable(table, schema);
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.Provider, e.Subject }).IsUnique();
            entity.HasIndex(e => new { e.UserId, e.Provider }).IsUnique();
            entity.Property(e => e.Id).HasMaxLength(64);
            entity.Property(e => e.UserId).HasMaxLength(128);
            entity.Property(e => e.Provider).HasMaxLength(32);
            entity.Property(e => e.Subject).HasMaxLength(255);
            entity.Property(e => e.Login).HasMaxLength(255);
            entity.Property(e => e.Email).HasMaxLength(320);
        });
        return modelBuilder;
    }
}

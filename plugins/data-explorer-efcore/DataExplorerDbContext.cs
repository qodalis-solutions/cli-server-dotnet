using Microsoft.EntityFrameworkCore;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.DataExplorer.EfCore;

/// <summary>A row of <c>QcliDataExplorerSavedQueries</c>: a saved query of the data explorer.</summary>
public class DataExplorerSavedQueryEntity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>The source it is for; null: any source of the <see cref="Language"/>.</summary>
    public string? Source { get; set; }

    public string Language { get; set; } = "";
    public string Query { get; set; } = "";

    /// <summary>The parameters as JSON text; null when the query has none.</summary>
    public string? Parameters { get; set; }

    public bool Shared { get; set; }
    public string OwnerId { get; set; } = "";
    public string OwnerName { get; set; } = "";

    /// <summary>ISO 8601 UTC text (<c>2026-12-26T10:30:00.000Z</c>), so text order is time order on every provider.</summary>
    public string CreatedAt { get; set; } = "";

    public string UpdatedAt { get; set; } = "";

    /// <summary>Starts at 1 and grows by 1 with every update: the compare-and-set of an update.</summary>
    public int Version { get; set; }
}

/// <summary>The data explorer plugin's own EF Core context (<c>AddDataExplorerEfCore(o =&gt; o.UseSqlite("Data Source=explorer.db"))</c>).</summary>
public class DataExplorerDbContext : DbContext
{
    private readonly QcliEfTables _tables;

    public DataExplorerDbContext(DbContextOptions<DataExplorerDbContext> options) : base(options)
    {
        _tables = QcliEfTables.Of(options);
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyQcliDataExplorer(_tables.Table, _tables.Schema);
}

/// <summary>The saved queries table as part of another model: a host maps it into its own <c>DbContext</c> and creates it in its own EF migrations.</summary>
public static class DataExplorerModelBuilderExtensions
{
    /// <summary>Base name of the table (<c>QcliDataExplorerSavedQueries</c> with the default prefix).</summary>
    public const string SavedQueries = "DataExplorerSavedQueries";

    /// <summary>The base names of every table.</summary>
    public static readonly IReadOnlyList<string> TableBaseNames = [SavedQueries];

    /// <summary>
    /// Adds the saved queries table (<c>QcliDataExplorerSavedQueries</c> unless <paramref name="table"/> names it) to
    /// <paramref name="modelBuilder"/>; call it from the host's <c>OnModelCreating</c>, and give the store the same names
    /// (<c>AddDataExplorerEfCore&lt;THostContext&gt;(o =&gt; o.TablePrefix = …)</c>).
    /// </summary>
    /// <param name="modelBuilder">The host's model builder.</param>
    /// <param name="table">Base name → table name (default <c>Qcli</c> + base name).</param>
    /// <param name="schema">The table's schema.</param>
    public static ModelBuilder ApplyQcliDataExplorer(this ModelBuilder modelBuilder, Func<string, string>? table = null, string? schema = null)
    {
        string Name(string baseName) => table?.Invoke(baseName) ?? "Qcli" + baseName;

        modelBuilder.Entity<DataExplorerSavedQueryEntity>(e =>
        {
            e.ToTable(Name(SavedQueries), schema);
            e.HasKey(q => q.Id);
            e.HasIndex(q => q.OwnerId);
            e.HasIndex(q => q.Source);
            e.Property(q => q.Id).HasMaxLength(64);
            e.Property(q => q.Name).HasMaxLength(200);
            e.Property(q => q.Description).HasMaxLength(1000);
            e.Property(q => q.Source).HasMaxLength(200);
            e.Property(q => q.Language).HasMaxLength(64);
            e.Property(q => q.OwnerId).HasMaxLength(200);
            e.Property(q => q.OwnerName).HasMaxLength(200);
            e.Property(q => q.CreatedAt).HasMaxLength(30);
            e.Property(q => q.UpdatedAt).HasMaxLength(30);
        });
        return modelBuilder;
    }
}

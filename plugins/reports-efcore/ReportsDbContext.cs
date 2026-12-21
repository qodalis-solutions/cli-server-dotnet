using Microsoft.EntityFrameworkCore;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Reports.EfCore;

/// <summary>The reports plugin's own EF Core context (<c>AddReportsEfCore(o =&gt; o.UseNpgsql(...))</c>).</summary>
public class ReportsDbContext : DbContext
{
    private readonly QcliEfTables _tables;

    public ReportsDbContext(DbContextOptions<ReportsDbContext> options) : base(options)
    {
        _tables = QcliEfTables.Of(options);
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyQcliReports(_tables.Table, _tables.Schema);
}

/// <summary>The reports tables as part of another model: a host such as RateBell maps them into its own <c>DbContext</c> and creates them in its own EF migrations.</summary>
public static class ReportsModelBuilderExtensions
{
    /// <summary>Base names of the tables (<c>QcliReports</c>, <c>QcliReportRuns</c>, … with the default prefix).</summary>
    public const string Reports = "Reports", Runs = "ReportRuns", Schedules = "ReportSchedules", Favorites = "ReportFavorites", Workers = "ReportWorkers", Settings = "ReportSettings";

    /// <summary>The base names of every table.</summary>
    public static readonly IReadOnlyList<string> TableBaseNames = [Reports, Runs, Schedules, Favorites, Workers, Settings];

    /// <summary>
    /// Adds the reports tables (<c>QcliReports</c>, <c>QcliReportRuns</c>, <c>QcliReportSchedules</c>, <c>QcliReportFavorites</c>, <c>QcliReportWorkers</c> unless
    /// <paramref name="table"/> names them) to <paramref name="modelBuilder"/>; call it from the host's <c>OnModelCreating</c>, and give the
    /// store the same names (<c>AddReportsEfCore&lt;THostContext&gt;(o =&gt; o.TablePrefix = …)</c>).
    /// </summary>
    /// <param name="modelBuilder">The host's model builder.</param>
    /// <param name="table">Base name → table name (default <c>Qcli</c> + base name).</param>
    /// <param name="schema">The tables' schema.</param>
    public static ModelBuilder ApplyQcliReports(this ModelBuilder modelBuilder, Func<string, string>? table = null, string? schema = null)
    {
        string Name(string baseName) => table?.Invoke(baseName) ?? "Qcli" + baseName;

        modelBuilder.Entity<ReportEntity>(e =>
        {
            e.ToTable(Name(Reports), schema);
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).HasMaxLength(64);
            e.Property(r => r.Title).HasMaxLength(200);
            e.Property(r => r.Category).HasMaxLength(200);
            e.Property(r => r.CreatedAt).HasMaxLength(30);
            e.Property(r => r.UpdatedAt).HasMaxLength(30);
            e.Property(r => r.UpdatedBy).HasMaxLength(200);
        });
        modelBuilder.Entity<ReportRunEntity>(e =>
        {
            e.ToTable(Name(Runs), schema);
            e.HasKey(r => r.Id);
            e.HasIndex(r => r.ReportId);
            e.HasIndex(r => r.StartedAt);
            e.Property(r => r.Id).HasMaxLength(64);
            e.Property(r => r.ReportId).HasMaxLength(64);
            e.Property(r => r.Status).HasMaxLength(64);
            e.Property(r => r.Trigger).HasMaxLength(64);
            e.Property(r => r.User).HasMaxLength(200);
            e.Property(r => r.TimeZone).HasMaxLength(200);
            e.Property(r => r.StartedAt).HasMaxLength(30);
            e.Property(r => r.Worker).HasMaxLength(64);
        });
        modelBuilder.Entity<ReportScheduleEntity>(e =>
        {
            e.ToTable(Name(Schedules), schema);
            e.HasKey(s => s.Id);
            e.HasIndex(s => s.ReportId);
            e.Property(s => s.Id).HasMaxLength(64);
            e.Property(s => s.ReportId).HasMaxLength(64);
            e.Property(s => s.Name).HasMaxLength(200);
            e.Property(s => s.Cron).HasMaxLength(200);
            e.Property(s => s.TimeZone).HasMaxLength(200);
            e.Property(s => s.LastRunAt).HasMaxLength(30);
            e.Property(s => s.LastRunId).HasMaxLength(64);
            e.Property(s => s.LastStatus).HasMaxLength(64);
            e.Property(s => s.CreatedAt).HasMaxLength(30);
            e.Property(s => s.UpdatedAt).HasMaxLength(30);
        });
        modelBuilder.Entity<ReportFavoriteEntity>(e =>
        {
            e.ToTable(Name(Favorites), schema);
            e.HasKey(f => new { f.UserId, f.ReportId });
            e.Property(f => f.UserId).HasMaxLength(200);
            e.Property(f => f.ReportId).HasMaxLength(64);
        });
        modelBuilder.Entity<ReportWorkerEntity>(e =>
        {
            e.ToTable(Name(Workers), schema);
            e.HasKey(w => w.Id);
            e.Property(w => w.Id).HasMaxLength(64);
            e.Property(w => w.At).HasMaxLength(30);
        });
        modelBuilder.Entity<ReportSettingEntity>(e =>
        {
            e.ToTable(Name(Settings), schema);
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(200);
            e.Property(x => x.Value).HasMaxLength(2000);
        });
        return modelBuilder;
    }
}

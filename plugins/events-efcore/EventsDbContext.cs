using Microsoft.EntityFrameworkCore;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Events.EfCore;

/// <summary>The events plugin's own EF Core context (<c>AddEventsEfCore(o =&gt; o.UseNpgsql(...))</c>).</summary>
public class EventsDbContext : DbContext
{
    private readonly QcliEfTables _tables;

    public EventsDbContext(DbContextOptions<EventsDbContext> options) : base(options)
    {
        _tables = QcliEfTables.Of(options);
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyQcliEvents(_tables.Table, _tables.Schema);
}

/// <summary>The events tables as part of another model.</summary>
public static class EventsModelBuilderExtensions
{
    /// <summary>Base names of the tables (<c>QcliEvents</c>, <c>QcliEventGroups</c>, <c>QcliEventDeliveries</c> with the default prefix).</summary>
    public const string Events = "Events", Groups = "EventGroups", Deliveries = "EventDeliveries";

    /// <summary>The base names of every table.</summary>
    public static readonly IReadOnlyList<string> TableBaseNames = [Events, Groups, Deliveries];

    /// <summary>The name of the migration source of the events tables. The transport creates the tables and any index they lack (<c>EnsureIndexesAsync</c>) when it starts, so the index on <c>ClaimToken</c> reaches tables of an earlier version without a separate migration step.</summary>
    public const string MigrationSource = "qcli-events";

    /// <summary>Adds the events tables to <paramref name="modelBuilder"/>.</summary>
    public static ModelBuilder ApplyQcliEvents(this ModelBuilder modelBuilder, Func<string, string>? table = null, string? schema = null)
    {
        string Name(string baseName) => table?.Invoke(baseName) ?? "Qcli" + baseName;
        modelBuilder.Entity<EventEntity>(e =>
        {
            e.ToTable(Name(Events), schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.Id).HasMaxLength(200);
            e.Property(x => x.Type).HasMaxLength(200);
            e.Property(x => x.Source).HasMaxLength(200);
            e.Property(x => x.Timestamp).HasMaxLength(30);
            e.Property(x => x.CorrelationId).HasMaxLength(200);
            e.Property(x => x.CausationId).HasMaxLength(200);
            e.Property(x => x.CreatedAt).HasMaxLength(30);
        });
        modelBuilder.Entity<EventGroupEntity>(e =>
        {
            e.ToTable(Name(Groups), schema);
            e.HasKey(x => x.Name);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Pattern).HasMaxLength(200);
            e.Property(x => x.Source).HasMaxLength(200);
            e.Property(x => x.Kind).HasMaxLength(64);
            e.Property(x => x.SeenAt).HasMaxLength(30);
            e.Property(x => x.DeliveredAt).HasMaxLength(30);
        });
        modelBuilder.Entity<EventDeliveryEntity>(e =>
        {
            e.ToTable(Name(Deliveries), schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.EventId, x.GroupName }).IsUnique();
            e.HasIndex(x => new { x.GroupName, x.Status, x.AvailableAt });
            // The claim reads back its rows by token; without it that read scans the table
            e.HasIndex(x => x.ClaimToken);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.EventId).HasMaxLength(200);
            e.Property(x => x.GroupName).HasMaxLength(200);
            e.Property(x => x.Status).HasMaxLength(64);
            e.Property(x => x.AvailableAt).HasMaxLength(30);
            e.Property(x => x.ClaimToken).HasMaxLength(64);
            e.Property(x => x.LeaseUntil).HasMaxLength(30);
            e.Property(x => x.FailedAt).HasMaxLength(30);
        });
        return modelBuilder;
    }
}

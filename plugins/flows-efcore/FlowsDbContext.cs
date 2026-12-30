using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Flows.EfCore;

/// <summary>The flows plugin's own EF Core context (<c>AddFlowsEfCore(o =&gt; o.UseNpgsql(...))</c>).</summary>
public class FlowsDbContext : DbContext
{
    private readonly QdEfTables _tables;

    public FlowsDbContext(DbContextOptions<FlowsDbContext> options) : base(options)
    {
        _tables = QdEfTables.Of(options);
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyQdFlows(_tables.Table, _tables.Schema);
}

/// <summary>The flows tables as part of another model: a host maps them into its own <c>DbContext</c> and creates them in its own EF migrations.</summary>
public static class FlowsModelBuilderExtensions
{
    /// <summary>Base names of the tables (<c>QdFlows</c>, <c>QdFlowVersions</c>, … with the default prefix).</summary>
    public const string Flows = "Flows", Versions = "FlowVersions", Runs = "FlowRuns", Steps = "FlowRunSteps", Actions = "FlowActions", Tasks = "FlowTasks", TaskActors = "FlowTaskActors", Hooks = "FlowHooks", EventWaits = "FlowEventWaits";

    /// <summary>The base names of every table.</summary>
    public static readonly IReadOnlyList<string> TableBaseNames = [Flows, Versions, Runs, Steps, Actions, Tasks, TaskActors, Hooks, EventWaits];

    /// <summary>The name of the migration source the databases plugin runs (<c>AddFlowsSchema</c>).</summary>
    public const string MigrationSource = "qd-flows";

    /// <summary>
    /// Adds the flows tables (<c>QdFlows</c>, <c>QdFlowVersions</c>, <c>QdFlowRuns</c>, <c>QdFlowRunSteps</c>, <c>QdFlowActions</c>, <c>QdFlowTasks</c>, <c>QdFlowTaskActors</c>, <c>QdFlowHooks</c>) to <paramref name="modelBuilder"/>; call it from the
    /// host's <c>OnModelCreating</c>, and give the store the same names (<c>AddFlowsEfCore&lt;THostContext&gt;(o =&gt; o.TablePrefix = …)</c>).
    /// </summary>
    /// <param name="modelBuilder">The host's model builder.</param>
    /// <param name="table">Base name → table name (default <c>Qd</c> + base name).</param>
    /// <param name="schema">The tables' schema.</param>
    public static ModelBuilder ApplyQdFlows(this ModelBuilder modelBuilder, Func<string, string>? table = null, string? schema = null)
    {
        string Name(string baseName) => table?.Invoke(baseName) ?? "Qd" + baseName;

        modelBuilder.Entity<FlowEntity>(e =>
        {
            e.ToTable(Name(Flows), schema);
            e.HasKey(f => f.Id);
            e.HasIndex(f => f.Name).IsUnique();
            e.HasIndex(f => new { f.ScopePlugin, f.ScopeId });
            e.Property(f => f.Id).HasMaxLength(64);
            e.Property(f => f.ScopePlugin).HasMaxLength(40);
            e.Property(f => f.ScopeId).HasMaxLength(100);
            e.Property(f => f.Name).HasMaxLength(200);
            e.Property(f => f.Title).HasMaxLength(500);
            e.Property(f => f.TriggerType).HasMaxLength(64);
            e.Property(f => f.TriggerEvent).HasMaxLength(200);
            e.Property(f => f.TriggerCron).HasMaxLength(200);
            e.Property(f => f.TriggerTimeZone).HasMaxLength(200);
            e.Property(f => f.Overlap).HasMaxLength(64);
            e.Property(f => f.Origin).HasMaxLength(64);
            e.Property(f => f.OriginSource).HasMaxLength(200);
            e.Property(f => f.OriginDetail).HasMaxLength(500);
            e.Property(f => f.ContentHash).HasMaxLength(64);
            e.Property(f => f.LastRunId).HasMaxLength(64);
            e.Property(f => f.LastRunStatus).HasMaxLength(64);
            e.Property(f => f.LastRunAt).HasMaxLength(30);
            e.Property(f => f.CreatedAt).HasMaxLength(30);
            e.Property(f => f.CreatedBy).HasMaxLength(200);
            e.Property(f => f.UpdatedAt).HasMaxLength(30);
            e.Property(f => f.UpdatedBy).HasMaxLength(200);
        });
        modelBuilder.Entity<FlowVersionEntity>(e =>
        {
            e.ToTable(Name(Versions), schema);
            e.HasKey(v => new { v.FlowId, v.Version });
            e.Property(v => v.FlowId).HasMaxLength(64);
            e.Property(v => v.Note).HasMaxLength(500);
            e.Property(v => v.PublishedAt).HasMaxLength(30);
            e.Property(v => v.PublishedBy).HasMaxLength(200);
        });
        modelBuilder.Entity<FlowRunEntity>(e =>
        {
            e.ToTable(Name(Runs), schema);
            e.HasKey(r => r.Id);
            // Unique and nullable: SQL Server's provider filters it to the rows that have a key, the other providers allow many nulls
            e.HasIndex(r => r.DedupKey).IsUnique();
            e.HasIndex(r => new { r.Status, r.WakeAt });
            // The claim's queued branch and the runs list by status read (Status, CreatedAt); the per-flow active count is grouped over (Status, FlowId)
            e.HasIndex(r => new { r.Status, r.CreatedAt });
            e.HasIndex(r => new { r.Status, r.FlowId });
            e.HasIndex(r => new { r.FlowId, r.CreatedAt });
            e.HasIndex(r => r.CompletedAt);
            e.HasIndex(r => r.CreatedAt);
            e.Property(r => r.Id).HasMaxLength(64);
            e.Property(r => r.FlowId).HasMaxLength(64);
            e.Property(r => r.FlowName).HasMaxLength(200);
            e.Property(r => r.Status).HasMaxLength(64);
            e.Property(r => r.CorrelationId).HasMaxLength(200);
            e.Property(r => r.DedupKey).HasMaxLength(200);
            e.Property(r => r.StartedBy).HasMaxLength(500);
            e.Property(r => r.CreatedAt).HasMaxLength(30);
            e.Property(r => r.StartedAt).HasMaxLength(30);
            e.Property(r => r.CompletedAt).HasMaxLength(30);
            e.Property(r => r.WakeAt).HasMaxLength(30);
            e.Property(r => r.ClaimToken).HasMaxLength(64);
            e.Property(r => r.LeaseUntil).HasMaxLength(30);
            e.Property(r => r.WaitKind).HasMaxLength(32);
            e.Property(r => r.WaitNodeId).HasMaxLength(64);
            e.Property(r => r.WaitSince).HasMaxLength(30);
            e.Property(r => r.WaitRef).HasMaxLength(200);
            e.Property(r => r.WaitDetail).HasMaxLength(400);
            e.Property(r => r.WaitDataJson).HasMaxLength(2048);
        });
        modelBuilder.Entity<FlowRunStepEntity>(e =>
        {
            e.ToTable(Name(Steps), schema);
            e.HasKey(s => new { s.RunId, s.Seq });
            e.Property(s => s.RunId).HasMaxLength(64);
            e.Property(s => s.NodeId).HasMaxLength(64);
            e.Property(s => s.Type).HasMaxLength(200);
            e.Property(s => s.Status).HasMaxLength(64);
            e.Property(s => s.Port).HasMaxLength(200);
            e.Property(s => s.StartedAt).HasMaxLength(30);
            e.Property(s => s.CompletedAt).HasMaxLength(30);
        });
        modelBuilder.Entity<FlowActionEntity>(e =>
        {
            e.ToTable(Name(Actions), schema);
            e.HasKey(a => a.Id);
            e.HasIndex(a => a.Name).IsUnique();
            e.Property(a => a.Id).HasMaxLength(64);
            e.Property(a => a.Name).HasMaxLength(64);
            e.Property(a => a.Title).HasMaxLength(500);
            e.Property(a => a.GroupName).HasMaxLength(200);
            e.Property(a => a.CreatedAt).HasMaxLength(30);
            e.Property(a => a.CreatedBy).HasMaxLength(200);
            e.Property(a => a.UpdatedAt).HasMaxLength(30);
            e.Property(a => a.UpdatedBy).HasMaxLength(200);
        });
        modelBuilder.Entity<FlowTaskEntity>(e =>
        {
            e.ToTable(Name(Tasks), schema);
            e.HasKey(t => t.Id);
            // A step creates its task once per visit
            e.HasIndex(t => new { t.RunId, t.NodeId, t.Visit }).IsUnique();
            e.HasIndex(t => new { t.Status, t.DueAt });
            e.HasIndex(t => new { t.Status, t.CreatedAt });
            e.HasIndex(t => t.RunId);
            e.HasIndex(t => t.ClaimedBy);
            e.Property(t => t.Id).HasMaxLength(64);
            e.Property(t => t.RunId).HasMaxLength(64);
            e.Property(t => t.FlowId).HasMaxLength(64);
            e.Property(t => t.FlowName).HasMaxLength(200);
            e.Property(t => t.NodeId).HasMaxLength(64);
            e.Property(t => t.Title).HasMaxLength(500);
            e.Property(t => t.Status).HasMaxLength(64);
            e.Property(t => t.ClaimedBy).HasMaxLength(200);
            e.Property(t => t.ClaimedByName).HasMaxLength(200);
            e.Property(t => t.ClaimedAt).HasMaxLength(30);
            e.Property(t => t.CompletedBy).HasMaxLength(200);
            e.Property(t => t.CompletedByName).HasMaxLength(200);
            e.Property(t => t.CompletedAt).HasMaxLength(30);
            e.Property(t => t.Outcome).HasMaxLength(200);
            e.Property(t => t.DueAt).HasMaxLength(30);
            e.Property(t => t.RemindAt).HasMaxLength(30);
            e.Property(t => t.CreatedAt).HasMaxLength(30);
        });
        modelBuilder.Entity<FlowTaskActorEntity>(e =>
        {
            e.ToTable(Name(TaskActors), schema);
            e.HasKey(a => new { a.TaskId, a.Kind, a.Value });
            e.HasIndex(a => new { a.Kind, a.Value });
            e.Property(a => a.TaskId).HasMaxLength(64);
            e.Property(a => a.Kind).HasMaxLength(64);
            e.Property(a => a.Value).HasMaxLength(200);
        });
        modelBuilder.Entity<FlowHookEntity>(e =>
        {
            e.ToTable(Name(Hooks), schema);
            e.HasKey(h => h.Token);
            // One token per flow
            e.HasIndex(h => h.FlowId).IsUnique();
            e.Property(h => h.Token).HasMaxLength(64);
            e.Property(h => h.FlowId).HasMaxLength(64);
            e.Property(h => h.CreatedAt).HasMaxLength(30);
        });
        modelBuilder.Entity<FlowEventWaitEntity>(e =>
        {
            e.ToTable(Name(EventWaits), schema);
            e.HasKey(w => w.Id);
            e.HasIndex(w => w.Type);
            e.HasIndex(w => w.RunId);
            e.Property(w => w.Id).HasMaxLength(64);
            e.Property(w => w.RunId).HasMaxLength(64);
            e.Property(w => w.StepId).HasMaxLength(64);
            e.Property(w => w.TokenId).HasMaxLength(64);
            e.Property(w => w.Type).HasMaxLength(200);
            e.Property(w => w.CreatedAt).HasMaxLength(30);
        });
        return modelBuilder;
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Tasks.EfCore;

/// <summary>The tasks plugin's own EF Core context (<c>AddTasksEfCore(o =&gt; o.UseNpgsql(...))</c>).</summary>
public class TasksDbContext : DbContext
{
    private readonly QcliEfTables _tables;

    public TasksDbContext(DbContextOptions<TasksDbContext> options) : base(options)
    {
        _tables = QcliEfTables.Of(options);
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplyQcliTasks(_tables.Table, _tables.Schema, TasksModelBuilderExtensions.RankCollationOf(Database.ProviderName));
}

/// <summary>The tasks tables as part of another model: a host maps them into its own <c>DbContext</c> and creates them in its own EF migrations.</summary>
public static class TasksModelBuilderExtensions
{
    /// <summary>Base names of the tables (<c>QcliTasksProjects</c>, <c>QcliTasksMembers</c>, … with the default prefix).</summary>
    public const string Projects = "TasksProjects", Members = "TasksMembers", Statuses = "TasksStatuses", Labels = "TasksLabels", Tasks = "TasksTasks", Assignees = "TasksAssignees",
        TaskLabels = "TasksTaskLabels", Comments = "TasksComments", Activity = "TasksActivity", Watchers = "TasksWatchers", Mentions = "TasksMentions", ReminderRuns = "TasksReminderRuns";

    /// <summary>The base names of every table.</summary>
    public static readonly IReadOnlyList<string> TableBaseNames = [Projects, Members, Statuses, Labels, Tasks, Assignees, TaskLabels, Comments, Activity, Watchers, Mentions, ReminderRuns];

    /// <summary>The name of the migration source the databases plugin runs (<c>AddTasksSchema</c>).</summary>
    public const string MigrationSource = "qcli-tasks";

    /// <summary>
    /// The binary collation of the rank column on a provider (a rank's order is ASCII order, so the database must compare by code unit): <c>C</c> on PostgreSQL,
    /// <c>Latin1_General_BIN2</c> on SQL Server, <c>utf8mb4_bin</c> on MySQL; SQLite compares by code unit already.
    /// </summary>
    public static string? RankCollationOf(string? provider) => provider switch
    {
        null => null,
        _ when provider.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) => "C",
        _ when provider.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) => "Latin1_General_BIN2",
        _ when provider.Contains("MySql", StringComparison.OrdinalIgnoreCase) => "utf8mb4_bin",
        _ => null,
    };

    /// <summary>
    /// <see cref="ApplyQcliTasks(ModelBuilder, Func{string, string}?, string?, string?)"/> with the rank column's binary collation of the host context's provider
    /// (<c>modelBuilder.ApplyQcliTasks(Database)</c> in <c>OnModelCreating</c>): the board's order comes from the database, so it must compare ranks by code unit. The store also
    /// sorts with the binary collation at query time, so a model without it is correct, only slower (no index for the order).
    /// </summary>
    public static ModelBuilder ApplyQcliTasks(this ModelBuilder modelBuilder, DatabaseFacade database, Func<string, string>? table = null, string? schema = null) =>
        modelBuilder.ApplyQcliTasks(table, schema, RankCollationOf(database.ProviderName));

    /// <summary>
    /// Adds the tasks tables (<c>QcliTasksProjects</c>, …) to <paramref name="modelBuilder"/>; call it from the host's <c>OnModelCreating</c>, and give the store the same
    /// names (<c>AddTasksEfCore&lt;THostContext&gt;(o =&gt; o.TablePrefix = …)</c>).
    /// </summary>
    /// <param name="modelBuilder">The host's model builder.</param>
    /// <param name="table">Base name → table name (default <c>Qcli</c> + base name).</param>
    /// <param name="schema">The tables' schema.</param>
    /// <param name="rankCollation">The binary collation of the rank column (see <see cref="RankCollationOf"/>); none: the database's default (the store then sorts with the collation at query time).</param>
    public static ModelBuilder ApplyQcliTasks(this ModelBuilder modelBuilder, Func<string, string>? table = null, string? schema = null, string? rankCollation = null)
    {
        string Name(string baseName) => table?.Invoke(baseName) ?? "Qcli" + baseName;

        modelBuilder.Entity<TasksProjectEntity>(e =>
        {
            e.ToTable(Name(Projects), schema);
            e.HasKey(p => p.Id);
            e.HasIndex(p => p.Key).IsUnique();
            e.Property(p => p.Id).HasMaxLength(64);
            e.Property(p => p.Key).HasMaxLength(64);
            e.Property(p => p.Name).HasMaxLength(200);
            e.Property(p => p.ArchivedAt).HasMaxLength(30);
            e.Property(p => p.CreatedAt).HasMaxLength(30);
            e.Property(p => p.UpdatedAt).HasMaxLength(30);
        });
        modelBuilder.Entity<TasksMemberEntity>(e =>
        {
            e.ToTable(Name(Members), schema);
            e.HasKey(m => new { m.ProjectId, m.Kind, m.SubjectId });
            // The projects a flow is a member of are read by subject
            e.HasIndex(m => new { m.Kind, m.SubjectId });
            e.Property(m => m.ProjectId).HasMaxLength(64);
            e.Property(m => m.Kind).HasMaxLength(64);
            e.Property(m => m.SubjectId).HasMaxLength(200);
            e.Property(m => m.Role).HasMaxLength(64);
        });
        modelBuilder.Entity<TasksStatusEntity>(e =>
        {
            e.ToTable(Name(Statuses), schema);
            e.HasKey(s => s.Id);
            e.HasIndex(s => new { s.ProjectId, s.Position });
            e.Property(s => s.Id).HasMaxLength(64);
            e.Property(s => s.ProjectId).HasMaxLength(64);
            e.Property(s => s.Name).HasMaxLength(200);
            e.Property(s => s.Category).HasMaxLength(64);
            e.Property(s => s.Color).HasMaxLength(64);
        });
        modelBuilder.Entity<TasksLabelEntity>(e =>
        {
            e.ToTable(Name(Labels), schema);
            e.HasKey(l => l.Id);
            e.HasIndex(l => new { l.ProjectId, l.Name }).IsUnique();
            e.Property(l => l.Id).HasMaxLength(64);
            e.Property(l => l.ProjectId).HasMaxLength(64);
            e.Property(l => l.Name).HasMaxLength(200);
            e.Property(l => l.Color).HasMaxLength(64);
        });
        modelBuilder.Entity<TasksTaskEntity>(e =>
        {
            e.ToTable(Name(Tasks), schema);
            e.HasKey(t => t.Id);
            e.HasIndex(t => new { t.ProjectId, t.Number }).IsUnique();
            e.HasIndex(t => new { t.StatusId, t.Rank });
            e.HasIndex(t => new { t.ProjectId, t.StatusId });
            e.HasIndex(t => t.ParentId);
            e.HasIndex(t => t.DeletedAt);
            e.HasIndex(t => t.ReporterId);
            e.HasIndex(t => t.DueAt);
            // A step of a flow that runs again finds the task it made
            e.HasIndex(t => new { t.Source, t.SourceRef });
            e.Property(t => t.Id).HasMaxLength(64);
            e.Property(t => t.ProjectId).HasMaxLength(64);
            e.Property(t => t.Title).HasMaxLength(1200);
            e.Property(t => t.StatusId).HasMaxLength(64);
            e.Property(t => t.Priority).HasMaxLength(64);
            e.Property(t => t.ReporterId).HasMaxLength(64);
            e.Property(t => t.ParentId).HasMaxLength(64);
            e.Property(t => t.DueAt).HasMaxLength(30);
            e.Property(t => t.StartAt).HasMaxLength(30);
            var rank = e.Property(t => t.Rank).HasMaxLength(100);
            if (rankCollation != null) rank.UseCollation(rankCollation);
            e.Property(t => t.CompletedAt).HasMaxLength(30);
            e.Property(t => t.Source).HasMaxLength(64);
            e.Property(t => t.SourceRef).HasMaxLength(200);
            e.Property(t => t.DeletedAt).HasMaxLength(30);
            e.Property(t => t.CreatedAt).HasMaxLength(30);
            e.Property(t => t.UpdatedAt).HasMaxLength(30);
        });
        modelBuilder.Entity<TasksAssigneeEntity>(e =>
        {
            e.ToTable(Name(Assignees), schema);
            e.HasKey(a => new { a.TaskId, a.UserId });
            e.HasIndex(a => a.UserId);
            e.Property(a => a.TaskId).HasMaxLength(64);
            e.Property(a => a.UserId).HasMaxLength(64);
        });
        modelBuilder.Entity<TasksTaskLabelEntity>(e =>
        {
            e.ToTable(Name(TaskLabels), schema);
            e.HasKey(a => new { a.TaskId, a.LabelId });
            e.HasIndex(a => a.LabelId);
            e.Property(a => a.TaskId).HasMaxLength(64);
            e.Property(a => a.LabelId).HasMaxLength(64);
        });
        modelBuilder.Entity<TasksCommentEntity>(e =>
        {
            e.ToTable(Name(Comments), schema);
            e.HasKey(c => c.Id);
            e.HasIndex(c => new { c.TaskId, c.CreatedAt });
            e.HasIndex(c => new { c.TaskId, c.SourceRef });
            e.Property(c => c.Id).HasMaxLength(64);
            e.Property(c => c.TaskId).HasMaxLength(64);
            e.Property(c => c.AuthorId).HasMaxLength(64);
            e.Property(c => c.EditedAt).HasMaxLength(30);
            e.Property(c => c.DeletedAt).HasMaxLength(30);
            e.Property(c => c.CreatedAt).HasMaxLength(30);
            e.Property(c => c.UpdatedAt).HasMaxLength(30);
            e.Property(c => c.SourceRef).HasMaxLength(200);
        });
        modelBuilder.Entity<TasksActivityEntity>(e =>
        {
            e.ToTable(Name(Activity), schema);
            e.HasKey(a => a.Id);
            e.HasIndex(a => new { a.TaskId, a.At });
            e.Property(a => a.Id).HasMaxLength(64);
            e.Property(a => a.TaskId).HasMaxLength(64);
            e.Property(a => a.ActorId).HasMaxLength(64);
            e.Property(a => a.At).HasMaxLength(30);
            e.Property(a => a.Kind).HasMaxLength(64);
            e.Property(a => a.Field).HasMaxLength(64);
            e.Property(a => a.FromJson).HasColumnName("From");
            e.Property(a => a.ToJson).HasColumnName("To");
        });
        modelBuilder.Entity<TasksWatcherEntity>(e =>
        {
            e.ToTable(Name(Watchers), schema);
            e.HasKey(w => new { w.TaskId, w.UserId });
            e.HasIndex(w => w.UserId);
            e.Property(w => w.TaskId).HasMaxLength(64);
            e.Property(w => w.UserId).HasMaxLength(64);
        });
        modelBuilder.Entity<TasksMentionEntity>(e =>
        {
            e.ToTable(Name(Mentions), schema);
            e.HasKey(m => m.Id);
            e.HasIndex(m => new { m.UserId, m.ReadAt });
            e.HasIndex(m => m.TaskId);
            e.Property(m => m.Id).HasMaxLength(64);
            e.Property(m => m.TaskId).HasMaxLength(64);
            e.Property(m => m.CommentId).HasMaxLength(64);
            e.Property(m => m.UserId).HasMaxLength(64);
            e.Property(m => m.ById).HasMaxLength(64);
            e.Property(m => m.At).HasMaxLength(30);
            e.Property(m => m.ReadAt).HasMaxLength(30);
        });
        modelBuilder.Entity<TasksReminderRunEntity>(e =>
        {
            e.ToTable(Name(ReminderRuns), schema);
            e.HasKey(r => r.Day);
            e.Property(r => r.Day).HasMaxLength(64);
            e.Property(r => r.StartedAt).HasMaxLength(30);
        });
        return modelBuilder;
    }
}

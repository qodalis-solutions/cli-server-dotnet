using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Tasks.EfCore;

/// <summary>Options of the EF Core tasks store (<c>AddTasksEfCore(..., o =&gt; ...)</c>).</summary>
public sealed class EfCoreTasksStoreOptions : QcliTableNameOptions
{
    /// <summary>
    /// Creates the tasks tables on first use when they do not exist. On for the plugin's own context; off for the host's
    /// (<c>AddTasksEfCore&lt;THostContext&gt;()</c>), whose migrations create them (<c>modelBuilder.ApplyQcliTasks()</c>). Set it explicitly to change that.
    /// </summary>
    public bool? EnsureCreated { get; set; }
}

/// <summary>
/// <see cref="ITasksStore"/> in a database through EF Core, over <typeparamref name="TContext"/>: the plugin's <see cref="TasksDbContext"/>, or a host's
/// <c>DbContext</c> whose model has the tasks entities (<see cref="TasksModelBuilderExtensions.ApplyQcliTasks"/>). Dates are ISO 8601 UTC text. Every write that touches
/// several rows is one transaction that takes its row locks first, in an order that cannot deadlock (<c>FOR UPDATE</c>, <c>UPDLOCK</c> on SQL Server): a status row,
/// then the task rows, then the project row; a deadlock with another writer is retried. SQLite has one writer, so the store queues its writes in process.
/// </summary>
public sealed class EfCoreTasksStore<TContext> : ITasksStore where TContext : DbContext
{
    private const int Chunk = 400;

    private readonly IServiceProvider _services;
    private readonly bool _ensureCreated;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private volatile bool _initialized;

    public EfCoreTasksStore(IServiceProvider services, EfCoreTasksStoreOptions? options = null)
    {
        _services = services;
        _ensureCreated = options?.EnsureCreated ?? typeof(TContext) == typeof(TasksDbContext);
    }

    public string Kind => "sql";

    // ---------------------------------------------------------------- context

    private sealed class Lease(TContext context, AsyncServiceScope? scope) : IAsyncDisposable
    {
        public TContext Db { get; } = context;
        public SemaphoreSlim? Gate { get; set; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            Gate?.Release();
            if (scope != null) await scope.Value.DisposeAsync();
        }
    }

    private static bool IsSqlite(string? provider) => provider?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true;

    private async Task<Lease> OpenAsync()
    {
        Lease lease;
        if (_services.GetService<IDbContextFactory<TContext>>() is { } factory) lease = new Lease(await factory.CreateDbContextAsync(), null);
        else
        {
            var scope = _services.CreateAsyncScope();
            lease = new Lease(scope.ServiceProvider.GetRequiredService<TContext>(), scope);
        }
        lease.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        if (!_initialized && _ensureCreated)
        {
            await _initLock.WaitAsync();
            try
            {
                if (!_initialized)
                {
                    await QcliEfStoreSchema.EnsureAsync(lease.Db, new Dictionary<string, string>());
                    // The column a later version added (Comments.SourceRef) before the indexes that use it
                    if (lease.Db.Model.FindEntityType(typeof(TasksCommentEntity))?.GetTableName() is { } commentsTable)
                        await QcliEfStoreSchema.EnsureColumnsAsync(lease.Db, commentsTable, [nameof(TasksCommentEntity.SourceRef)]);
                    await QcliEfStoreSchema.EnsureIndexesAsync(lease.Db);
                    _initialized = true;
                }
            }
            catch
            {
                await lease.DisposeAsync();
                throw;
            }
            finally
            {
                _initLock.Release();
            }
        }
        return lease;
    }

    /// <summary>A lease for writing: SQLite takes one writer at a time, so the store queues its writes in process; the other providers lock rows.</summary>
    private async Task<Lease> OpenWriteAsync()
    {
        var lease = await OpenAsync();
        if (!IsSqlite(lease.Db.Database.ProviderName)) return lease;
        try
        {
            await _writeGate.WaitAsync();
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
        lease.Gate = _writeGate;
        return lease;
    }

    public async Task ReadyAsync()
    {
        await using var l = await OpenAsync();
    }

    /// <summary>Runs a write again after a deadlock or serialization failure with another writer (the transaction was rolled back), at most three times.</summary>
    internal static async Task<T> RetryAsync<T>(Func<Task<T>> write)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await write();
            }
            catch (Exception e) when (attempt < 3 && IsDeadlock(e))
            {
                await Task.Delay(10 * attempt);
            }
        }
    }

    /// <summary>A deadlock or serialization failure with a concurrent writer (MySQL 1213, SQL Server 1205, PostgreSQL 40P01/40001).</summary>
    internal static bool IsDeadlock(Exception error)
    {
        for (var e = error; e != null; e = e.InnerException)
        {
            if (e.GetType().GetProperty("Number")?.GetValue(e) as int? is 1213 or 1205) return true;
            if (e.GetType().GetProperty("SqlState")?.GetValue(e) as string is "40001" or "40P01") return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- row locks

    /// <summary>The names of an entity's table and columns as the provider delimits them.</summary>
    private sealed class RawTable
    {
        private readonly IEntityType _entity;
        private readonly ISqlGenerationHelper _sql;
        private readonly StoreObjectIdentifier _store;

        public RawTable(DbContext db, Type entity)
        {
            _entity = db.Model.FindEntityType(entity) ?? throw new InvalidOperationException($"{entity.Name} is not in the model");
            _sql = db.GetService<ISqlGenerationHelper>();
            _store = StoreObjectIdentifier.Table(_entity.GetTableName()!, _entity.GetSchema());
        }

        public string Name => _sql.DelimitIdentifier(_store.Name, _store.Schema);

        public string Col(string property) => _sql.DelimitIdentifier(_entity.FindProperty(property)?.GetColumnName(_store) ?? throw new InvalidOperationException($"no column for {property}"));
    }

    /// <summary>
    /// The statement that locks rows until the transaction ends (the rows whose <paramref name="filter"/> column is one of <paramref name="count"/> values, in key order so
    /// two writers cannot lock the same rows in opposite orders): <c>UPDLOCK, ROWLOCK</c> on SQL Server, <c>FOR UPDATE</c> on MySQL and PostgreSQL. SQLite has no row locks
    /// (one writer at a time): the same read without the lock, so a write's first statements are the same on every provider.
    /// </summary>
    internal static string LockSql(string? provider, string table, string key, string filter, int count)
    {
        var marks = string.Join(", ", Enumerable.Range(0, count).Select(i => $"{{{i}}}"));
        if (provider?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) == true)
            return $"SELECT {key} AS Value FROM {table} WITH (UPDLOCK, ROWLOCK) WHERE {filter} IN ({marks}) ORDER BY {key}";
        if (IsSqlite(provider)) return $"SELECT {key} AS Value FROM {table} WHERE {filter} IN ({marks}) ORDER BY {key}";
        return $"SELECT {key} AS Value FROM {table} WHERE {filter} IN ({marks}) ORDER BY {key} FOR UPDATE";
    }

    private static async Task LockAsync(DbContext db, Type entity, string keyProperty, string filterProperty, IReadOnlyCollection<string> values)
    {
        var sorted = values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (sorted.Length == 0) return;
        var t = new RawTable(db, entity);
        var sql = LockSql(db.Database.ProviderName, t.Name, t.Col(keyProperty), t.Col(filterProperty), sorted.Length);
        await db.Database.SqlQueryRaw<string>(sql, [.. sorted.Cast<object>()]).ToListAsync();
    }

    private static Task LockStatusesAsync(DbContext db, params string[] ids) => LockAsync(db, typeof(TasksStatusEntity), nameof(TasksStatusEntity.Id), nameof(TasksStatusEntity.Id), ids);

    private static Task LockTaskRowsAsync(DbContext db, params string[] ids) => LockAsync(db, typeof(TasksTaskEntity), nameof(TasksTaskEntity.Id), nameof(TasksTaskEntity.Id), ids);

    private static Task LockTasksOfStatusAsync(DbContext db, string statusId) => LockAsync(db, typeof(TasksTaskEntity), nameof(TasksTaskEntity.Id), nameof(TasksTaskEntity.StatusId), [statusId]);

    // ---------------------------------------------------------------- conversions

    private static ProjectRecord ToProject(TasksProjectEntity e) => new()
    {
        Id = e.Id, Key = e.Key, Name = e.Name, Description = e.Description, Private = e.Private, ArchivedAt = e.ArchivedAt, NextNumber = e.NextNumber, Version = e.Version,
        CreatedAt = e.CreatedAt, UpdatedAt = e.UpdatedAt,
    };

    private static StatusRecord ToStatus(TasksStatusEntity e) => new(e.Id, e.ProjectId, e.Name, e.Category, e.Position, e.Color);

    private static LabelRecord ToLabel(TasksLabelEntity e) => new(e.Id, e.ProjectId, e.Name, e.Color);

    private static TaskRecord ToTask(TasksTaskEntity e, IEnumerable<string> assignees, IEnumerable<string> labels) => new()
    {
        Id = e.Id, ProjectId = e.ProjectId, Number = e.Number, Title = e.Title, Description = e.Description, StatusId = e.StatusId, Priority = e.Priority, ReporterId = e.ReporterId,
        ParentId = e.ParentId, DueAt = e.DueAt, StartAt = e.StartAt, Rank = e.Rank, CompletedAt = e.CompletedAt, Version = e.Version, Source = e.Source, SourceRef = e.SourceRef,
        DeletedAt = e.DeletedAt, CreatedAt = e.CreatedAt, UpdatedAt = e.UpdatedAt, Assignees = [.. assignees.Order(StringComparer.Ordinal)], Labels = [.. labels.Order(StringComparer.Ordinal)],
    };

    private static CommentRecord ToComment(TasksCommentEntity e) => new(e.Id, e.TaskId, e.AuthorId, e.Body, e.EditedAt, e.DeletedAt, e.CreatedAt, e.UpdatedAt, e.SourceRef);

    private static string? Json(JsonNode? node) => node?.ToJsonString();

    private static JsonNode? Parse(string? text) => text == null ? null : JsonNode.Parse(text);

    private static ActivityRecord ToActivity(TasksActivityEntity e) => new(e.Id, e.TaskId, e.ActorId, e.At, e.Kind, e.Field, Parse(e.FromJson), Parse(e.ToJson));

    private static TasksActivityEntity Row(ActivityRecord a) => new() { Id = a.Id, TaskId = a.TaskId, ActorId = a.ActorId, At = a.At, Kind = a.Kind, Field = a.Field, FromJson = Json(a.From), ToJson = Json(a.To) };

    private static TasksMentionEntity Row(MentionRecord m) => new() { Id = m.Id, TaskId = m.TaskId, CommentId = m.CommentId, UserId = m.UserId, ById = m.ById, At = m.At, ReadAt = m.ReadAt };

    private static TasksTaskEntity Row(TaskRecord t) => new()
    {
        Id = t.Id, ProjectId = t.ProjectId, Number = t.Number, Title = t.Title, Description = t.Description, StatusId = t.StatusId, Priority = t.Priority, ReporterId = t.ReporterId,
        ParentId = t.ParentId, DueAt = t.DueAt, StartAt = t.StartAt, Rank = t.Rank, CompletedAt = t.CompletedAt, Version = t.Version, Source = t.Source, SourceRef = t.SourceRef,
        DeletedAt = t.DeletedAt, CreatedAt = t.CreatedAt, UpdatedAt = t.UpdatedAt,
    };

    private static List<List<T>> Chunks<T>(IEnumerable<T> items) => [.. items.Chunk(Chunk).Select(c => c.ToList())];

    /// <summary>Tasks with their assignees and labels (two reads for any number of tasks).</summary>
    private static async Task<List<TaskRecord>> HydrateAsync(DbContext db, IReadOnlyList<TasksTaskEntity> rows)
    {
        if (rows.Count == 0) return [];
        var assignees = new Dictionary<string, List<string>>();
        var labels = new Dictionary<string, List<string>>();
        foreach (var ids in Chunks(rows.Select(r => r.Id)))
        {
            foreach (var a in await db.Set<TasksAssigneeEntity>().Where(a => ids.Contains(a.TaskId)).ToListAsync())
                (assignees.TryGetValue(a.TaskId, out var list) ? list : assignees[a.TaskId] = []).Add(a.UserId);
            foreach (var l in await db.Set<TasksTaskLabelEntity>().Where(l => ids.Contains(l.TaskId)).ToListAsync())
                (labels.TryGetValue(l.TaskId, out var list) ? list : labels[l.TaskId] = []).Add(l.LabelId);
        }
        return [.. rows.Select(r => ToTask(r, assignees.GetValueOrDefault(r.Id) ?? [], labels.GetValueOrDefault(r.Id) ?? []))];
    }

    private static async Task<List<TaskRow>> RowsAsync(DbContext db, IReadOnlyList<TasksTaskEntity> entities)
    {
        var tasks = await HydrateAsync(db, entities);
        var counts = new Dictionary<string, int>();
        var parents = new Dictionary<string, int>();
        foreach (var ids in Chunks(tasks.Select(t => t.Id)))
            foreach (var c in await db.Set<TasksTaskEntity>().Where(t => t.ParentId != null && ids.Contains(t.ParentId) && t.DeletedAt == null).GroupBy(t => t.ParentId!).Select(g => new { Id = g.Key, N = g.Count() }).ToListAsync())
                counts[c.Id] = c.N;
        foreach (var ids in Chunks(tasks.Where(t => t.ParentId != null).Select(t => t.ParentId!).Distinct()))
            foreach (var p in await db.Set<TasksTaskEntity>().Where(t => ids.Contains(t.Id)).Select(t => new { t.Id, t.Number }).ToListAsync())
                parents[p.Id] = p.Number;
        return [.. tasks.Select(t => new TaskRow(t, counts.GetValueOrDefault(t.Id), t.ParentId != null && parents.TryGetValue(t.ParentId, out var n) ? n : null))];
    }

    private static async Task<TaskRow> RowOfAsync(DbContext db, TasksTaskEntity entity) => (await RowsAsync(db, [entity]))[0];

    private static IQueryable<string> VisibleProjectIds(DbContext db, AccessScope scope)
    {
        var projects = db.Set<TasksProjectEntity>().AsQueryable();
        if (scope.All) return projects.Select(p => p.Id);
        var userId = scope.UserId ?? "";
        var groups = (scope.Groups ?? []).Select(g => g.ToLowerInvariant()).ToList();
        var members = db.Set<TasksMemberEntity>();
        // MembersOnly: public projects are not seen either, only the ones that list the subject (a flow)
        var open = !scope.MembersOnly;
        return projects.Where(p => (open && !p.Private) || members.Any(m => m.ProjectId == p.Id && ((m.Kind == "user" && m.SubjectId == userId) || (m.Kind == "group" && groups.Contains(m.SubjectId.ToLower())))))
            .Select(p => p.Id);
    }

    private static async Task<TasksTaskEntity?> LiveTaskAsync(DbContext db, string id) => await db.Set<TasksTaskEntity>().FirstOrDefaultAsync(t => t.Id == id && t.DeletedAt == null);

    private static async Task<TaskRecord?> TaskOfAsync(DbContext db, string id)
    {
        var entity = await LiveTaskAsync(db, id);
        return entity == null ? null : (await HydrateAsync(db, [entity]))[0];
    }

    // ---------------------------------------------------------------- projects

    public async Task CreateProjectAsync(ProjectRecord project, IReadOnlyList<StatusRecord> statuses, IReadOnlyList<MemberRecord> members)
    {
        await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            l.Db.Add(new TasksProjectEntity
            {
                Id = project.Id, Key = project.Key, Name = project.Name, Description = project.Description, Private = project.Private, ArchivedAt = project.ArchivedAt,
                NextNumber = project.NextNumber, Version = project.Version, CreatedAt = project.CreatedAt, UpdatedAt = project.UpdatedAt,
            });
            foreach (var s in statuses) l.Db.Add(new TasksStatusEntity { Id = s.Id, ProjectId = s.ProjectId, Name = s.Name, Category = s.Category, Position = s.Position, Color = s.Color });
            foreach (var m in members) l.Db.Add(new TasksMemberEntity { ProjectId = m.ProjectId, Kind = m.Kind, SubjectId = m.SubjectId, Role = m.Role });
            try
            {
                await l.Db.SaveChangesAsync();
            }
            catch (Exception e) when (QcliEfStoreSchema.IsUniqueViolation(e))
            {
                throw new KeyTakenException(project.Key);
            }
            await tx.CommitAsync();
            return 0;
        });
    }

    public async Task<ProjectRecord?> GetProjectByIdAsync(string id)
    {
        await using var l = await OpenAsync();
        var e = await l.Db.Set<TasksProjectEntity>().FirstOrDefaultAsync(p => p.Id == id);
        return e == null ? null : ToProject(e);
    }

    public async Task<ProjectRecord?> GetProjectByKeyAsync(string key)
    {
        await using var l = await OpenAsync();
        // A key is compared exactly: the database's default collation may be case-insensitive (SQL Server, MySQL), so a match is checked again here
        var e = (await l.Db.Set<TasksProjectEntity>().Where(p => p.Key == key).ToListAsync()).FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.Ordinal));
        return e == null ? null : ToProject(e);
    }

    public async Task<IReadOnlyList<ProjectRecord>> GetProjectsAsync(IReadOnlyCollection<string> ids)
    {
        await using var l = await OpenAsync();
        var found = new List<ProjectRecord>();
        foreach (var chunk in Chunks(ids.Distinct())) found.AddRange((await l.Db.Set<TasksProjectEntity>().Where(p => chunk.Contains(p.Id)).ToListAsync()).Select(ToProject));
        return found;
    }

    public async Task<Page<ProjectRow>> ListProjectsAsync(ProjectListQuery query)
    {
        await using var l = await OpenAsync();
        var visible = VisibleProjectIds(l.Db, query.Scope);
        var q = l.Db.Set<TasksProjectEntity>().Where(p => visible.Contains(p.Id));
        if (query.Archived != "all") q = query.Archived == "true" ? q.Where(p => p.ArchivedAt != null) : q.Where(p => p.ArchivedAt == null);
        var needle = query.Q?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(needle)) q = q.Where(p => p.Name.ToLower().Contains(needle) || p.Key.ToLower().Contains(needle) || p.Description.ToLower().Contains(needle));
        var total = await q.CountAsync();
        // The counts are two correlated COUNT(*) per project of the page: no task row is read
        var tasks = l.Db.Set<TasksTaskEntity>();
        var statuses = l.Db.Set<TasksStatusEntity>();
        var page = await q.OrderBy(p => p.Name.ToLower()).ThenBy(p => p.Id).Skip(query.Paging.Skip).Take(query.Paging.Size)
            .Select(p => new
            {
                Project = p,
                Total = tasks.Count(t => t.ProjectId == p.Id && t.DeletedAt == null),
                Open = tasks.Count(t => t.ProjectId == p.Id && t.DeletedAt == null && !statuses.Any(s => s.Id == t.StatusId && s.Category == "done")),
            }).ToListAsync();
        return new Page<ProjectRow>([.. page.Select(p => new ProjectRow(ToProject(p.Project), p.Total, p.Open))], total);
    }

    public async Task<Updated<ProjectRecord>> UpdateProjectAsync(string id, int? expectedVersion, ProjectPatch patch, string now)
    {
        return await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            await LockAsync(l.Db, typeof(TasksProjectEntity), nameof(TasksProjectEntity.Id), nameof(TasksProjectEntity.Id), [id]);
            var current = await l.Db.Set<TasksProjectEntity>().FirstOrDefaultAsync(p => p.Id == id);
            if (current == null) return Updated<ProjectRecord>.NotFound;
            if (expectedVersion != null && current.Version != expectedVersion) return Updated<ProjectRecord>.Conflict(ToProject(current));
            var name = patch.Name ?? current.Name;
            var description = patch.Description ?? current.Description;
            var isPrivate = patch.Private ?? current.Private;
            var archived = patch.SetArchivedAt ? patch.ArchivedAt : current.ArchivedAt;
            var version = current.Version;
            await l.Db.Set<TasksProjectEntity>().Where(p => p.Id == id && p.Version == version)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Name, name).SetProperty(p => p.Description, description).SetProperty(p => p.Private, isPrivate)
                    .SetProperty(p => p.ArchivedAt, archived).SetProperty(p => p.Version, version + 1).SetProperty(p => p.UpdatedAt, now));
            var next = await l.Db.Set<TasksProjectEntity>().FirstAsync(p => p.Id == id);
            await tx.CommitAsync();
            return Updated<ProjectRecord>.Success(ToProject(next));
        });
    }

    public async Task DeleteProjectAsync(string id)
    {
        await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            var db = l.Db;
            var tasks = db.Set<TasksTaskEntity>().Where(t => t.ProjectId == id).Select(t => t.Id);
            await db.Set<TasksAssigneeEntity>().Where(a => tasks.Contains(a.TaskId)).ExecuteDeleteAsync();
            await db.Set<TasksTaskLabelEntity>().Where(a => tasks.Contains(a.TaskId)).ExecuteDeleteAsync();
            await db.Set<TasksCommentEntity>().Where(a => tasks.Contains(a.TaskId)).ExecuteDeleteAsync();
            await db.Set<TasksActivityEntity>().Where(a => tasks.Contains(a.TaskId)).ExecuteDeleteAsync();
            await db.Set<TasksWatcherEntity>().Where(a => tasks.Contains(a.TaskId)).ExecuteDeleteAsync();
            await db.Set<TasksMentionEntity>().Where(a => tasks.Contains(a.TaskId)).ExecuteDeleteAsync();
            await db.Set<TasksTaskEntity>().Where(t => t.ProjectId == id).ExecuteDeleteAsync();
            await db.Set<TasksStatusEntity>().Where(s => s.ProjectId == id).ExecuteDeleteAsync();
            await db.Set<TasksLabelEntity>().Where(s => s.ProjectId == id).ExecuteDeleteAsync();
            await db.Set<TasksMemberEntity>().Where(s => s.ProjectId == id).ExecuteDeleteAsync();
            await db.Set<TasksProjectEntity>().Where(p => p.Id == id).ExecuteDeleteAsync();
            await tx.CommitAsync();
            return 0;
        });
    }

    public async Task<IReadOnlyList<MemberRecord>> GetMembersAsync(string projectId)
    {
        await using var l = await OpenAsync();
        return [.. (await l.Db.Set<TasksMemberEntity>().Where(m => m.ProjectId == projectId).ToListAsync()).OrderBy(m => m.Kind, StringComparer.Ordinal).ThenBy(m => m.SubjectId, StringComparer.Ordinal)
            .Select(m => new MemberRecord(m.ProjectId, m.Kind, m.SubjectId, m.Role))];
    }

    public async Task<IReadOnlyList<MemberRecord>> GetMembersOfAsync(IReadOnlyCollection<string> projectIds)
    {
        await using var l = await OpenAsync();
        var found = new List<MemberRecord>();
        foreach (var chunk in Chunks(projectIds.Distinct()))
            found.AddRange((await l.Db.Set<TasksMemberEntity>().Where(m => chunk.Contains(m.ProjectId)).ToListAsync()).Select(m => new MemberRecord(m.ProjectId, m.Kind, m.SubjectId, m.Role)));
        return found;
    }

    public async Task ReplaceMembersAsync(string projectId, IReadOnlyList<MemberRecord> members, string now)
    {
        await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            await LockAsync(l.Db, typeof(TasksProjectEntity), nameof(TasksProjectEntity.Id), nameof(TasksProjectEntity.Id), [projectId]);
            await l.Db.Set<TasksMemberEntity>().Where(m => m.ProjectId == projectId).ExecuteDeleteAsync();
            foreach (var m in members) l.Db.Add(new TasksMemberEntity { ProjectId = m.ProjectId, Kind = m.Kind, SubjectId = m.SubjectId, Role = m.Role });
            await l.Db.SaveChangesAsync();
            await tx.CommitAsync();
            return 0;
        });
    }

    public async Task<IReadOnlyList<MemberRecord>> MembershipsOfAsync(string kind, string subjectId)
    {
        await using var l = await OpenAsync();
        return (await l.Db.Set<TasksMemberEntity>().Where(m => m.Kind == kind && m.SubjectId == subjectId).ToListAsync()).Select(m => new MemberRecord(m.ProjectId, m.Kind, m.SubjectId, m.Role)).ToList();
    }

    public async Task<IReadOnlyList<string>> MemberSubjectsAsync(string kind)
    {
        await using var l = await OpenAsync();
        return await l.Db.Set<TasksMemberEntity>().Where(m => m.Kind == kind).Select(m => m.SubjectId).Distinct().OrderBy(s => s).ToListAsync();
    }

    public async Task<IReadOnlyList<string>> RemoveMembersOfAsync(string kind, string subjectId)
    {
        return await RetryAsync<IReadOnlyList<string>>(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            var ids = await l.Db.Set<TasksMemberEntity>().Where(m => m.Kind == kind && m.SubjectId == subjectId).Select(m => m.ProjectId).Distinct().ToListAsync();
            if (ids.Count > 0) await l.Db.Set<TasksMemberEntity>().Where(m => m.Kind == kind && m.SubjectId == subjectId).ExecuteDeleteAsync();
            await tx.CommitAsync();
            return ids;
        });
    }

    // ---------------------------------------------------------------- workflow

    public async Task<IReadOnlyList<StatusRecord>> ListStatusesAsync(string projectId)
    {
        await using var l = await OpenAsync();
        return [.. (await l.Db.Set<TasksStatusEntity>().Where(s => s.ProjectId == projectId).OrderBy(s => s.Position).ThenBy(s => s.Id).ToListAsync()).Select(ToStatus)];
    }

    public async Task<IReadOnlyList<StatusRecord>> GetStatusesAsync(IReadOnlyCollection<string> ids)
    {
        await using var l = await OpenAsync();
        var found = new List<StatusRecord>();
        foreach (var chunk in Chunks(ids.Distinct())) found.AddRange((await l.Db.Set<TasksStatusEntity>().Where(s => chunk.Contains(s.Id)).ToListAsync()).Select(ToStatus));
        return found;
    }

    public async Task InsertStatusAsync(StatusRecord status, string now)
    {
        await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            l.Db.Add(new TasksStatusEntity { Id = status.Id, ProjectId = status.ProjectId, Name = status.Name, Category = status.Category, Position = status.Position, Color = status.Color });
            await l.Db.SaveChangesAsync();
            return 0;
        });
    }

    public async Task UpdateStatusAsync(StatusRecord status, CompletedEffect completed, string now)
    {
        await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            // The status row first, then its tasks (the same order every other write takes them in)
            await LockStatusesAsync(l.Db, status.Id);
            await l.Db.Set<TasksStatusEntity>().Where(s => s.Id == status.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Name, status.Name).SetProperty(x => x.Category, status.Category).SetProperty(x => x.Color, status.Color));
            if (completed != CompletedEffect.Keep)
            {
                await LockTasksOfStatusAsync(l.Db, status.Id);
                var tasks = l.Db.Set<TasksTaskEntity>().Where(t => t.StatusId == status.Id && t.DeletedAt == null);
                // The versions go up for every category change (spec section 16); entering and leaving done also set and clear completedAt
                if (completed == CompletedEffect.Set) await tasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.CompletedAt, t => t.CompletedAt ?? now).SetProperty(t => t.Version, t => t.Version + 1).SetProperty(t => t.UpdatedAt, now));
                else if (completed == CompletedEffect.Clear) await tasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.CompletedAt, (string?)null).SetProperty(t => t.Version, t => t.Version + 1).SetProperty(t => t.UpdatedAt, now));
                else await tasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Version, t => t.Version + 1).SetProperty(t => t.UpdatedAt, now));
            }
            await tx.CommitAsync();
            return 0;
        });
    }

    public async Task ReorderStatusesAsync(string projectId, IReadOnlyList<string> ids, string now)
    {
        await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            // The status rows in id order first (as a delete of two statuses takes them), then the positions in the new order
            await LockStatusesAsync(l.Db, [.. ids]);
            for (var i = 0; i < ids.Count; i++)
            {
                var position = i;
                var id = ids[i];
                await l.Db.Set<TasksStatusEntity>().Where(s => s.Id == id && s.ProjectId == projectId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Position, position));
            }
            await tx.CommitAsync();
            return 0;
        });
    }

    public async Task<IReadOnlyList<MovedTask>> DeleteStatusAsync(string projectId, string id, string moveTo, CompletedEffect completed, string now)
    {
        return await RetryAsync<IReadOnlyList<MovedTask>>(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            var db = l.Db;
            // Both status rows first (in id order), then the tasks of the status: a task that is being moved meanwhile finishes first, and one that left the status is not touched
            await LockStatusesAsync(db, id, moveTo);
            foreach (var sid in new[] { id, moveTo })
                if (!await db.Set<TasksStatusEntity>().AnyAsync(s => s.Id == sid && s.ProjectId == projectId)) throw new StatusGoneException(sid);
            await LockTasksOfStatusAsync(db, id);
            // Every task of the status, deleted ones too (they keep a status), in their order, after the last task of the target
            var moving = (await db.Set<TasksTaskEntity>().Where(t => t.StatusId == id && t.ProjectId == projectId).Select(t => new { t.Id, t.Rank }).ToListAsync())
                .OrderBy(t => t.Rank, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
            var last = (await EdgeAsync(LiveColumn(db, moveTo, null), RankCollation(db), last: true))?.Rank;
            var longRank = false;
            var moved = new List<MovedTask>();
            foreach (var t in moving)
            {
                last = TasksRanks.After(last);
                longRank |= last.Length > TasksRanks.MaxLength;
                var rank = last;
                var taskId = t.Id;
                // Guarded by the status id: a task that is no longer in the status is not changed (and not reported)
                var effect = completed;
                var changed = effect switch
                {
                    CompletedEffect.Set => await db.Set<TasksTaskEntity>().Where(x => x.Id == taskId && x.StatusId == id)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.StatusId, moveTo).SetProperty(x => x.Rank, rank).SetProperty(x => x.CompletedAt, x => x.CompletedAt ?? now).SetProperty(x => x.Version, x => x.Version + 1).SetProperty(x => x.UpdatedAt, now)),
                    CompletedEffect.Clear => await db.Set<TasksTaskEntity>().Where(x => x.Id == taskId && x.StatusId == id)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.StatusId, moveTo).SetProperty(x => x.Rank, rank).SetProperty(x => x.CompletedAt, (string?)null).SetProperty(x => x.Version, x => x.Version + 1).SetProperty(x => x.UpdatedAt, now)),
                    _ => await db.Set<TasksTaskEntity>().Where(x => x.Id == taskId && x.StatusId == id)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.StatusId, moveTo).SetProperty(x => x.Rank, rank).SetProperty(x => x.Version, x => x.Version + 1).SetProperty(x => x.UpdatedAt, now)),
                };
                if (changed == 0) continue;
                var after = await db.Set<TasksTaskEntity>().Where(x => x.Id == taskId).Select(x => new { x.Number, x.Version, x.DeletedAt }).FirstAsync();
                if (after.DeletedAt == null) moved.Add(new MovedTask(taskId, after.Number, after.Version));
            }
            await db.Set<TasksStatusEntity>().Where(s => s.Id == id).ExecuteDeleteAsync();
            // Positions stay a gapless order
            var rest = await db.Set<TasksStatusEntity>().Where(s => s.ProjectId == projectId).OrderBy(s => s.Position).ThenBy(s => s.Id).Select(s => s.Id).ToListAsync();
            for (var i = 0; i < rest.Count; i++)
            {
                var position = i;
                var sid = rest[i];
                await db.Set<TasksStatusEntity>().Where(s => s.Id == sid).ExecuteUpdateAsync(s => s.SetProperty(x => x.Position, position));
            }
            if (longRank) await RenumberAsync(db, moveTo, now);
            await tx.CommitAsync();
            return moved;
        });
    }

    // ---------------------------------------------------------------- labels

    public async Task<IReadOnlyList<LabelRecord>> ListLabelsAsync(string projectId)
    {
        await using var l = await OpenAsync();
        return [.. (await l.Db.Set<TasksLabelEntity>().Where(x => x.ProjectId == projectId).OrderBy(x => x.Name.ToLower()).ThenBy(x => x.Id).ToListAsync()).Select(ToLabel)];
    }

    public async Task<IReadOnlyList<LabelRecord>> GetLabelsAsync(IReadOnlyCollection<string> ids)
    {
        await using var l = await OpenAsync();
        var found = new List<LabelRecord>();
        foreach (var chunk in Chunks(ids.Distinct())) found.AddRange((await l.Db.Set<TasksLabelEntity>().Where(x => chunk.Contains(x.Id)).ToListAsync()).Select(ToLabel));
        return found;
    }

    public async Task InsertLabelAsync(LabelRecord label, string now)
    {
        await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            l.Db.Add(new TasksLabelEntity { Id = label.Id, ProjectId = label.ProjectId, Name = label.Name, Color = label.Color });
            try
            {
                await l.Db.SaveChangesAsync();
            }
            catch (Exception e) when (QcliEfStoreSchema.IsUniqueViolation(e))
            {
                // Two creates of one name at the same moment: the unique key (project, name) is the arbiter
                throw new NameTakenException(label.Name);
            }
            return 0;
        });
    }

    public async Task UpdateLabelAsync(LabelRecord label, string now)
    {
        await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            try
            {
                await l.Db.Set<TasksLabelEntity>().Where(x => x.Id == label.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Name, label.Name).SetProperty(x => x.Color, label.Color));
            }
            catch (Exception e) when (QcliEfStoreSchema.IsUniqueViolation(e))
            {
                throw new NameTakenException(label.Name);
            }
            return 0;
        });
    }

    public async Task DeleteLabelAsync(string projectId, string id)
    {
        await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            if (await l.Db.Set<TasksLabelEntity>().AnyAsync(x => x.Id == id && x.ProjectId == projectId))
            {
                await l.Db.Set<TasksTaskLabelEntity>().Where(x => x.LabelId == id).ExecuteDeleteAsync();
                await l.Db.Set<TasksLabelEntity>().Where(x => x.Id == id).ExecuteDeleteAsync();
            }
            await tx.CommitAsync();
            return 0;
        });
    }

    // ---------------------------------------------------------------- the place of a task in a column

    /// <summary>
    /// The binary collation the rank is compared and sorted with in a query: the provider's (<see cref="TasksModelBuilderExtensions.RankCollationOf"/>) whatever the column was
    /// created with, so a host's own <c>DbContext</c> that forgot the model's collation gets the same order everywhere (null: SQLite, which compares by code unit already).
    /// </summary>
    private static string? RankCollation(DbContext db) => TasksModelBuilderExtensions.RankCollationOf(db.Database.ProviderName);

    /// <summary>The tasks in the order of the board: by rank (by code unit), then id.</summary>
    internal static IOrderedQueryable<TasksTaskEntity> ByRank(IQueryable<TasksTaskEntity> q, string? collation, bool descending = false)
    {
        if (collation == null) return descending ? q.OrderByDescending(t => t.Rank).ThenByDescending(t => t.Id) : q.OrderBy(t => t.Rank).ThenBy(t => t.Id);
        return descending ? q.OrderByDescending(t => EF.Functions.Collate(t.Rank, collation)).ThenByDescending(t => t.Id) : q.OrderBy(t => EF.Functions.Collate(t.Rank, collation)).ThenBy(t => t.Id);
    }

    /// <summary>The tasks of a column that come before (<paramref name="after"/> false: after) a task of it in the board's order.</summary>
    internal static IQueryable<TasksTaskEntity> Beyond(IQueryable<TasksTaskEntity> q, string? collation, Anchor from, bool after)
    {
        var (rank, id) = (from.Rank, from.Id);
        if (collation == null)
            return after ? q.Where(t => t.Rank.CompareTo(rank) > 0 || (t.Rank == rank && t.Id.CompareTo(id) > 0)) : q.Where(t => t.Rank.CompareTo(rank) < 0 || (t.Rank == rank && t.Id.CompareTo(id) < 0));
        return after
            ? q.Where(t => EF.Functions.Collate(t.Rank, collation).CompareTo(rank) > 0 || (EF.Functions.Collate(t.Rank, collation) == rank && t.Id.CompareTo(id) > 0))
            : q.Where(t => EF.Functions.Collate(t.Rank, collation).CompareTo(rank) < 0 || (EF.Functions.Collate(t.Rank, collation) == rank && t.Id.CompareTo(id) < 0));
    }

    private static IQueryable<TasksTaskEntity> LiveColumn(DbContext db, string statusId, string? excludeId)
    {
        var q = db.Set<TasksTaskEntity>().Where(t => t.StatusId == statusId && t.DeletedAt == null);
        return excludeId == null ? q : q.Where(t => t.Id != excludeId);
    }

    private static async Task<Anchor?> EdgeAsync(IQueryable<TasksTaskEntity> q, string? collation, bool last)
    {
        var row = await ByRank(q, collation, descending: last).Select(t => new { t.Id, t.Rank }).FirstOrDefaultAsync();
        return row == null ? null : new Anchor(row.Id, row.Rank);
    }

    /// <summary>The live tasks of a status as (id, rank) in their order (by code unit: the order is made here, not by the database's collation). Only a renumbering reads a whole column.</summary>
    private static async Task<List<Anchor>> ColumnAsync(DbContext db, string statusId, string? excludeId) =>
        [.. (await db.Set<TasksTaskEntity>().Where(t => t.StatusId == statusId && t.DeletedAt == null && t.Id != excludeId).Select(t => new { t.Id, t.Rank }).ToListAsync())
            .OrderBy(t => t.Rank, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal).Select(t => new Anchor(t.Id, t.Rank))];

    /// <summary>The last task of the column and the neighbours of the tasks a move names: the rows read are those few, not the column.</summary>
    private static async Task<MoveWindow> WindowAsync(DbContext db, string statusId, string? excludeId, string? before, string? after)
    {
        var collation = RankCollation(db);
        var column = LiveColumn(db, statusId, excludeId);
        var last = await EdgeAsync(column, collation, last: true);
        async Task<Anchor?> Find(string id)
        {
            var row = await column.Where(t => t.Id == id).Select(t => new { t.Id, t.Rank }).FirstOrDefaultAsync();
            return row == null ? null : new Anchor(row.Id, row.Rank);
        }
        BeforeInfo? b = null;
        AfterInfo? a = null;
        if (before != null && await Find(before) is { } bAnchor) b = new BeforeInfo(bAnchor, await EdgeAsync(Beyond(column, collation, bAnchor, after: false), collation, last: true));
        if (after != null && await Find(after) is { } aAnchor) a = new AfterInfo(aAnchor, await EdgeAsync(Beyond(column, collation, aAnchor, after: true), collation, last: false));
        return new MoveWindow { Last = last, Before = b, After = a };
    }

    private static async Task RenumberAsync(DbContext db, string statusId, string now)
    {
        var column = await ColumnAsync(db, statusId, null);
        var ranks = TasksRanks.Spread(column.Count);
        for (var i = 0; i < column.Count; i++)
        {
            if (column[i].Rank == ranks[i]) continue;
            var id = column[i].Id;
            var rank = ranks[i];
            await db.Set<TasksTaskEntity>().Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Rank, rank));
        }
    }

    public async Task<MoveWindow> ColumnWindowAsync(string statusId, string? excludeId, string? before, string? after)
    {
        await using var l = await OpenAsync();
        return await WindowAsync(l.Db, statusId, excludeId, before, after);
    }

    public async Task RenumberColumnAsync(string statusId, string now)
    {
        await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            await LockStatusesAsync(l.Db, statusId);
            await RenumberAsync(l.Db, statusId, now);
            await tx.CommitAsync();
            return 0;
        });
    }

    public async Task<Anchor?> LastRankAsync(string statusId)
    {
        await using var l = await OpenAsync();
        return await EdgeAsync(LiveColumn(l.Db, statusId, null), RankCollation(l.Db), last: true);
    }

    // ---------------------------------------------------------------- tasks

    /// <summary>
    /// Inserts rows that may already be there (a watcher added by two requests at once): the database's unique key is the arbiter, so a duplicate is ignored, never an error.
    /// Inside a transaction each insert runs under a savepoint, so a refused one does not abort the transaction (PostgreSQL).
    /// </summary>
    private static async Task InsertIgnoringDuplicatesAsync<T>(DbContext db, IEnumerable<T> rows) where T : class
    {
        foreach (var row in rows)
        {
            var tx = db.Database.CurrentTransaction;
            const string savepoint = "tasks_dup";
            if (tx != null) await tx.CreateSavepointAsync(savepoint);
            db.Add(row);
            try
            {
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }
            catch (Exception e) when (QcliEfStoreSchema.IsUniqueViolation(e))
            {
                db.ChangeTracker.Clear();
                if (tx != null) await tx.RollbackToSavepointAsync(savepoint);
            }
        }
    }

    /// <summary>Adds watchers that are not there yet.</summary>
    private static async Task AddWatchersCoreAsync(DbContext db, string taskId, IEnumerable<string> userIds)
    {
        var wanted = userIds.Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0) return;
        var have = (await db.Set<TasksWatcherEntity>().Where(w => w.TaskId == taskId && wanted.Contains(w.UserId)).Select(w => w.UserId).ToListAsync()).ToHashSet(StringComparer.Ordinal);
        await InsertIgnoringDuplicatesAsync(db, wanted.Where(u => !have.Contains(u)).Select(u => new TasksWatcherEntity { TaskId = taskId, UserId = u }));
    }

    public async Task<int> CountFlowTasksAsync(string? sourceRefPrefix = null, string? reporterId = null, string? since = null)
    {
        await using var l = await OpenAsync();
        var q = l.Db.Set<TasksTaskEntity>().Where(t => t.Source == "flows");
        if (sourceRefPrefix != null)
        {
            // The tasks of a run: the run's own id (commands and tools) or `<runId>:<nodeId>:<visit>` (a step); deleted tasks count
            var nested = sourceRefPrefix + ":";
            return await q.CountAsync(t => t.SourceRef == sourceRefPrefix || (t.SourceRef != null && t.SourceRef.StartsWith(nested)));
        }
        var from = since ?? "";
        return await q.CountAsync(t => t.ReporterId == reporterId && string.Compare(t.CreatedAt, from) >= 0);
    }

    public async Task<CreatedTask> CreateTaskOnceAsync(NewTask input, string now)
    {
        return await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            var db = l.Db;
            var t = input.Task;
            // The status row first (so a delete of it waits for this insert, or this insert sees it gone), then the project row for the next number
            await LockStatusesAsync(db, t.StatusId);
            if (!await db.Set<TasksStatusEntity>().AnyAsync(s => s.Id == t.StatusId && s.ProjectId == t.ProjectId)) throw new StatusGoneException(t.StatusId);
            var taken = await db.Set<TasksProjectEntity>().Where(p => p.Id == t.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.NextNumber, p => p.NextNumber + 1));
            if (taken == 0) throw new InvalidOperationException("unknown project");
            // The project row is locked now: a step of a flow that runs again (here or on another copy of the server) finds the task the first one made, which was committed before
            // this one got the lock (its key is <runId>:<nodeId>:<visit>); the number just taken goes back with the rollback. Only the create of a step asks for it (spec 19.2)
            if (input.DedupeBySourceRef && t.Source == "flows" && !string.IsNullOrEmpty(t.SourceRef))
            {
                var there = await db.Set<TasksTaskEntity>().Where(x => x.Source == "flows" && x.SourceRef == t.SourceRef && x.ProjectId == t.ProjectId && x.DeletedAt == null).Select(x => x.Id).FirstOrDefaultAsync();
                if (there != null)
                {
                    var existing = (await TaskOfAsync(db, there))!;
                    await tx.RollbackAsync();
                    return new CreatedTask(existing, true);
                }
            }
            var number = await db.Set<TasksProjectEntity>().Where(p => p.Id == t.ProjectId).Select(p => p.NextNumber - 1).FirstAsync();
            var rank = input.Rank ?? TasksRanks.After((await EdgeAsync(LiveColumn(db, t.StatusId, null), RankCollation(db), last: true))?.Rank);
            var row = Row(t);
            row.Number = number;
            row.Rank = rank;
            row.Version = 1;
            row.DeletedAt = null;
            row.UpdatedAt = t.CreatedAt;
            db.Add(row);
            foreach (var a in t.Assignees.Distinct()) db.Add(new TasksAssigneeEntity { TaskId = t.Id, UserId = a });
            foreach (var label in t.Labels.Distinct()) db.Add(new TasksTaskLabelEntity { TaskId = t.Id, LabelId = label });
            foreach (var a in input.Activity) db.Add(Row(a));
            foreach (var m in input.Mentions) db.Add(Row(m));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await AddWatchersCoreAsync(db, t.Id, input.Watchers);
            if (input.Rank == null && rank.Length > TasksRanks.MaxLength) await RenumberAsync(db, t.StatusId, now);
            var created = await TaskOfAsync(db, t.Id);
            await tx.CommitAsync();
            return new CreatedTask(created!);
        });
    }

    public async Task<TaskRecord?> GetTaskByIdAsync(string id)
    {
        await using var l = await OpenAsync();
        return await TaskOfAsync(l.Db, id);
    }

    public async Task<TaskRecord?> GetTaskByNumberAsync(string projectId, int number)
    {
        await using var l = await OpenAsync();
        var e = await l.Db.Set<TasksTaskEntity>().FirstOrDefaultAsync(t => t.ProjectId == projectId && t.Number == number && t.DeletedAt == null);
        return e == null ? null : (await HydrateAsync(l.Db, [e]))[0];
    }

    public async Task<Page<TaskRow>> ListTasksAsync(TaskQuery query)
    {
        await using var l = await OpenAsync();
        var db = l.Db;
        var visible = VisibleProjectIds(db, query.Scope);
        var statuses = db.Set<TasksStatusEntity>();
        var q = db.Set<TasksTaskEntity>().Where(t => t.DeletedAt == null && visible.Contains(t.ProjectId));
        if (query.ProjectId != null) q = q.Where(t => t.ProjectId == query.ProjectId);
        if (query.StatusId != null) q = q.Where(t => t.StatusId == query.StatusId);
        if (query.StatusName != null)
        {
            // Like TasksRules.LooseName (the commands' matcher), in one statement: case ignored, spaces, dashes and underscores one separator, runs collapsed (the stored name: five
            // halving passes cover runs up to 32; stored names are trimmed). LOWER and REPLACE exist on SQLite, PostgreSQL and SQL Server.
            var name = TasksRules.LooseName(query.StatusName);
            q = q.Where(t => statuses.Any(s => s.Id == t.StatusId
                && s.Name.ToLower().Replace("-", " ").Replace("_", " ").Replace("  ", " ").Replace("  ", " ").Replace("  ", " ").Replace("  ", " ").Replace("  ", " ") == name));
        }
        if (query.Category == "open") q = q.Where(t => !statuses.Any(s => s.Id == t.StatusId && s.Category == "done"));
        else if (query.Category != null)
        {
            var category = query.Category;
            q = q.Where(t => statuses.Any(s => s.Id == t.StatusId && s.Category == category));
        }
        if (query.AssigneeId != null)
        {
            var who = query.AssigneeId;
            q = q.Where(t => db.Set<TasksAssigneeEntity>().Any(a => a.TaskId == t.Id && a.UserId == who));
        }
        if (query.ReporterId != null) q = q.Where(t => t.ReporterId == query.ReporterId);
        if (query.LabelId != null)
        {
            var label = query.LabelId;
            q = q.Where(t => db.Set<TasksTaskLabelEntity>().Any(a => a.TaskId == t.Id && a.LabelId == label));
        }
        if (query.LabelName != null)
        {
            var name = query.LabelName.ToLowerInvariant();
            q = q.Where(t => db.Set<TasksTaskLabelEntity>().Any(a => a.TaskId == t.Id && db.Set<TasksLabelEntity>().Any(x => x.Id == a.LabelId && x.Name.ToLower() == name)));
        }
        if (query.Priority != null) q = q.Where(t => t.Priority == query.Priority);
        if (query.ParentId == "none") q = q.Where(t => t.ParentId == null);
        else if (query.ParentId != null) q = q.Where(t => t.ParentId == query.ParentId);
        var (startOfToday, endOfToday, endOfWeek) = (query.StartOfToday, query.EndOfToday, query.EndOfWeek);
        switch (query.Due)
        {
            case "none": q = q.Where(t => t.DueAt == null); break;
            case "overdue": q = q.Where(t => t.DueAt != null && t.DueAt.CompareTo(startOfToday) < 0 && !statuses.Any(s => s.Id == t.StatusId && s.Category == "done")); break;
            case "today": q = q.Where(t => t.DueAt != null && t.DueAt.CompareTo(startOfToday) >= 0 && t.DueAt.CompareTo(endOfToday) < 0); break;
            case "week": q = q.Where(t => t.DueAt != null && t.DueAt.CompareTo(startOfToday) >= 0 && t.DueAt.CompareTo(endOfWeek) < 0); break;
        }
        if (query.DueFrom != null || query.DueTo != null)
        {
            var (from, to) = (query.DueFrom, query.DueTo);
            q = q.Where(t => t.DueAt != null);
            if (from != null) q = q.Where(t => t.DueAt!.CompareTo(from) >= 0);
            if (to != null) q = q.Where(t => t.DueAt!.CompareTo(to) < 0);
        }
        var needle = query.Q?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(needle))
        {
            var qref = query.QRef;
            var projects = db.Set<TasksProjectEntity>();
            if (qref is { } r)
            {
                var (key, number) = (r.Key, r.Number);
                q = q.Where(t => (t.Number == number && projects.Any(p => p.Id == t.ProjectId && p.Key == key)) || t.Title.ToLower().Contains(needle) || t.Description.ToLower().Contains(needle));
            }
            else q = q.Where(t => t.Title.ToLower().Contains(needle) || t.Description.ToLower().Contains(needle));
        }
        var total = await q.CountAsync();
        var desc = query.Sort.Desc;
        var projectKeys = db.Set<TasksProjectEntity>();
        IOrderedQueryable<TasksTaskEntity> ordered = query.Sort.Field switch
        {
            "created" => desc ? q.OrderByDescending(t => t.CreatedAt) : q.OrderBy(t => t.CreatedAt),
            "updated" => desc ? q.OrderByDescending(t => t.UpdatedAt) : q.OrderBy(t => t.UpdatedAt),
            // No due time sorts last in both directions
            "due" => (desc ? q.OrderBy(t => t.DueAt == null ? 1 : 0).ThenByDescending(t => t.DueAt) : q.OrderBy(t => t.DueAt == null ? 1 : 0).ThenBy(t => t.DueAt)),
            "priority" => desc ? q.OrderByDescending(t => t.Priority == "urgent" ? 4 : t.Priority == "high" ? 3 : t.Priority == "medium" ? 2 : t.Priority == "low" ? 1 : 0)
                : q.OrderBy(t => t.Priority == "urgent" ? 4 : t.Priority == "high" ? 3 : t.Priority == "medium" ? 2 : t.Priority == "low" ? 1 : 0),
            "title" => desc ? q.OrderByDescending(t => t.Title.ToLower()) : q.OrderBy(t => t.Title.ToLower()),
            "number" => desc ? q.OrderByDescending(t => projectKeys.Where(p => p.Id == t.ProjectId).Select(p => p.Key).FirstOrDefault()).ThenByDescending(t => t.Number)
                : q.OrderBy(t => projectKeys.Where(p => p.Id == t.ProjectId).Select(p => p.Key).FirstOrDefault()).ThenBy(t => t.Number),
            _ => q.OrderBy(t => t.Id),
        };
        var page = await ordered.ThenBy(t => t.Id).Skip(query.Paging.Skip).Take(query.Paging.Size).ToListAsync();
        return new Page<TaskRow>(await RowsAsync(db, page), total);
    }

    public async Task<IReadOnlyList<BoardColumn>> BoardAsync(string projectId, int perStatus)
    {
        await using var l = await OpenAsync();
        var output = new List<BoardColumn>();
        foreach (var s in await l.Db.Set<TasksStatusEntity>().Where(s => s.ProjectId == projectId).OrderBy(s => s.Position).ThenBy(s => s.Id).ToListAsync())
        {
            var live = l.Db.Set<TasksTaskEntity>().Where(t => t.StatusId == s.Id && t.DeletedAt == null);
            var total = await live.CountAsync();
            var first = await ByRank(live, RankCollation(l.Db)).Take(perStatus).ToListAsync();
            output.Add(new BoardColumn(s.Id, total, await RowsAsync(l.Db, first)));
        }
        return output;
    }

    public async Task<Page<TaskRow>> BoardPageAsync(string projectId, string statusId, TasksPageRequest paging)
    {
        await using var l = await OpenAsync();
        if (!await l.Db.Set<TasksStatusEntity>().AnyAsync(s => s.Id == statusId && s.ProjectId == projectId)) return new Page<TaskRow>([], 0);
        var live = l.Db.Set<TasksTaskEntity>().Where(t => t.StatusId == statusId && t.DeletedAt == null);
        var page = await ByRank(live, RankCollation(l.Db)).Skip(paging.Skip).Take(paging.Size).ToListAsync();
        return new Page<TaskRow>(await RowsAsync(l.Db, page), await live.CountAsync());
    }

    public async Task<Updated<TaskRecord>> UpdateTaskAsync(string id, TaskChange change)
    {
        return await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            var db = l.Db;
            var target = change.Place?.StatusId ?? change.StatusId;
            // A write into a status takes the status row's lock before anything else is read (the first statement of the transaction is a locking read: MySQL takes its snapshot
            // there), then the task row; the task's project is the one the caller names, so no plain read comes first
            if (target != null) await LockStatusesAsync(db, target);
            await LockTaskRowsAsync(db, id);
            var current = await LiveTaskAsync(db, id);
            if (current == null) return Updated<TaskRecord>.NotFound;
            if (target != null && !await db.Set<TasksStatusEntity>().AnyAsync(s => s.Id == target && s.ProjectId == current.ProjectId)) throw new StatusGoneException(target);
            if (change.ExpectedVersion != null && current.Version != change.ExpectedVersion) return Updated<TaskRecord>.Conflict((await HydrateAsync(db, [current]))[0]);
            var rank = current.Rank;
            var renumberAfter = change.RenumberColumn;
            if (change.Place is { } place)
            {
                var plan = await TasksRules.PlanPlacementAsync(() => WindowAsync(db, place.StatusId, id, place.Before, place.After), () => RenumberAsync(db, place.StatusId, change.Now));
                rank = plan.Rank;
                renumberAfter |= plan.Renumber;
                // Renumbering may have changed the stored rank of the task itself (it is in the column when it stays there)
                current = (await db.Set<TasksTaskEntity>().FirstAsync(t => t.Id == id));
            }
            var version = current.Version;
            var title = change.Title ?? current.Title;
            var description = change.Description ?? current.Description;
            var statusId = change.StatusId ?? current.StatusId;
            var priority = change.Priority ?? current.Priority;
            var parentId = change.SetParent ? change.ParentId : current.ParentId;
            var dueAt = change.SetDue ? change.DueAt : current.DueAt;
            var startAt = change.SetStart ? change.StartAt : current.StartAt;
            var completedAt = change.SetCompleted ? change.CompletedAt : current.CompletedAt;
            var newRank = change.Place != null ? rank : current.Rank;
            var now = change.Now;
            var written = await db.Set<TasksTaskEntity>().Where(t => t.Id == id && t.Version == version && t.DeletedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Title, title).SetProperty(t => t.Description, description).SetProperty(t => t.StatusId, statusId).SetProperty(t => t.Priority, priority)
                    .SetProperty(t => t.ParentId, parentId).SetProperty(t => t.DueAt, dueAt).SetProperty(t => t.StartAt, startAt).SetProperty(t => t.CompletedAt, completedAt)
                    .SetProperty(t => t.Rank, newRank).SetProperty(t => t.Version, version + 1).SetProperty(t => t.UpdatedAt, now));
            if (written == 0) return Updated<TaskRecord>.NotFound;
            if (change.Assignees != null)
            {
                await db.Set<TasksAssigneeEntity>().Where(a => a.TaskId == id).ExecuteDeleteAsync();
                foreach (var a in change.Assignees.Distinct()) db.Add(new TasksAssigneeEntity { TaskId = id, UserId = a });
            }
            if (change.Labels != null)
            {
                await db.Set<TasksTaskLabelEntity>().Where(a => a.TaskId == id).ExecuteDeleteAsync();
                foreach (var label in change.Labels.Distinct()) db.Add(new TasksTaskLabelEntity { TaskId = id, LabelId = label });
            }
            foreach (var a in change.Activity) db.Add(Row(a));
            foreach (var m in change.Mentions) db.Add(Row(m));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await AddWatchersCoreAsync(db, id, change.Watchers);
            if (renumberAfter) await RenumberAsync(db, statusId, now);
            var next = await TaskOfAsync(db, id);
            await tx.CommitAsync();
            return Updated<TaskRecord>.Success(next!);
        });
    }

    public async Task<int> CountSubtasksAsync(string taskId)
    {
        await using var l = await OpenAsync();
        return await l.Db.Set<TasksTaskEntity>().CountAsync(t => t.ParentId == taskId && t.DeletedAt == null);
    }

    public async Task<Updated<TaskRecord>> SoftDeleteTaskAsync(string id, int? expectedVersion, ActivityRecord activity, string now)
    {
        return await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            var db = l.Db;
            await LockTaskRowsAsync(db, id);
            var current = await LiveTaskAsync(db, id);
            if (current == null) return Updated<TaskRecord>.NotFound;
            if (expectedVersion != null && current.Version != expectedVersion) return Updated<TaskRecord>.Conflict((await HydrateAsync(db, [current]))[0]);
            await db.Set<TasksTaskEntity>().Where(t => t.ParentId == id && t.DeletedAt == null).ExecuteUpdateAsync(s => s.SetProperty(t => t.DeletedAt, now).SetProperty(t => t.Version, t => t.Version + 1).SetProperty(t => t.UpdatedAt, now));
            var version = current.Version;
            await db.Set<TasksTaskEntity>().Where(t => t.Id == id && t.Version == version).ExecuteUpdateAsync(s => s.SetProperty(t => t.DeletedAt, now).SetProperty(t => t.Version, version + 1).SetProperty(t => t.UpdatedAt, now));
            db.Add(Row(activity));
            await db.SaveChangesAsync();
            var deleted = await db.Set<TasksTaskEntity>().FirstAsync(t => t.Id == id);
            var hydrated = (await HydrateAsync(db, [deleted]))[0];
            await tx.CommitAsync();
            return Updated<TaskRecord>.Success(hydrated);
        });
    }

    public async Task<int> PurgeDeletedAsync(string before)
    {
        return await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            var db = l.Db;
            var ids = await db.Set<TasksTaskEntity>().Where(t => t.DeletedAt != null && t.DeletedAt.CompareTo(before) < 0).Select(t => t.Id).ToListAsync();
            foreach (var chunk in Chunks(ids))
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                await db.Set<TasksAssigneeEntity>().Where(a => chunk.Contains(a.TaskId)).ExecuteDeleteAsync();
                await db.Set<TasksTaskLabelEntity>().Where(a => chunk.Contains(a.TaskId)).ExecuteDeleteAsync();
                await db.Set<TasksCommentEntity>().Where(a => chunk.Contains(a.TaskId)).ExecuteDeleteAsync();
                await db.Set<TasksActivityEntity>().Where(a => chunk.Contains(a.TaskId)).ExecuteDeleteAsync();
                await db.Set<TasksWatcherEntity>().Where(a => chunk.Contains(a.TaskId)).ExecuteDeleteAsync();
                await db.Set<TasksMentionEntity>().Where(a => chunk.Contains(a.TaskId)).ExecuteDeleteAsync();
                await db.Set<TasksTaskEntity>().Where(t => chunk.Contains(t.Id)).ExecuteDeleteAsync();
                await tx.CommitAsync();
            }
            return ids.Count;
        });
    }

    // ---------------------------------------------------------------- comments, activity, watchers, mentions

    public async Task<CommentRecord?> InsertCommentAsync(CommentRecord comment, ActivityRecord activity, IReadOnlyList<MentionRecord> mentions, IReadOnlyList<string> watchers)
    {
        return await RetryAsync<CommentRecord?>(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            var db = l.Db;
            if (!string.IsNullOrEmpty(comment.SourceRef))
            {
                var there = await db.Set<TasksCommentEntity>().FirstOrDefaultAsync(c => c.TaskId == comment.TaskId && c.SourceRef == comment.SourceRef && c.DeletedAt == null);
                if (there != null) return ToComment(there);
            }
            db.Add(new TasksCommentEntity { Id = comment.Id, TaskId = comment.TaskId, AuthorId = comment.AuthorId, Body = comment.Body, EditedAt = comment.EditedAt, DeletedAt = comment.DeletedAt, CreatedAt = comment.CreatedAt, UpdatedAt = comment.UpdatedAt, SourceRef = comment.SourceRef });
            db.Add(Row(activity));
            foreach (var m in mentions) db.Add(Row(m));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await AddWatchersCoreAsync(db, comment.TaskId, watchers);
            await tx.CommitAsync();
            return null;
        });
    }

    public async Task<CommentRecord?> GetCommentAsync(string id)
    {
        await using var l = await OpenAsync();
        var e = await l.Db.Set<TasksCommentEntity>().FirstOrDefaultAsync(c => c.Id == id);
        return e == null ? null : ToComment(e);
    }

    public async Task<CommentRecord?> UpdateCommentAsync(string id, CommentPatch patch, ActivityRecord activity, IReadOnlyList<MentionRecord> mentions, string now)
    {
        return await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            await using var tx = await l.Db.Database.BeginTransactionAsync();
            var db = l.Db;
            var c = await db.Set<TasksCommentEntity>().FirstOrDefaultAsync(x => x.Id == id);
            if (c == null) return null;
            var body = patch.Body ?? c.Body;
            var editedAt = patch.SetEditedAt ? patch.EditedAt : c.EditedAt;
            var deletedAt = patch.SetDeletedAt ? patch.DeletedAt : c.DeletedAt;
            await db.Set<TasksCommentEntity>().Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Body, body).SetProperty(x => x.EditedAt, editedAt).SetProperty(x => x.DeletedAt, deletedAt).SetProperty(x => x.UpdatedAt, now));
            db.Add(Row(activity));
            foreach (var m in mentions) db.Add(Row(m));
            await db.SaveChangesAsync();
            var next = await db.Set<TasksCommentEntity>().FirstAsync(x => x.Id == id);
            await tx.CommitAsync();
            return ToComment(next);
        });
    }

    public async Task<Page<CommentRecord>> ListCommentsAsync(string taskId, TasksPageRequest paging)
    {
        await using var l = await OpenAsync();
        var q = l.Db.Set<TasksCommentEntity>().Where(c => c.TaskId == taskId);
        var items = await q.OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).Skip(paging.Skip).Take(paging.Size).ToListAsync();
        return new Page<CommentRecord>([.. items.Select(ToComment)], await q.CountAsync());
    }

    public async Task<Page<ActivityRecord>> ListActivityAsync(string taskId, TasksPageRequest paging)
    {
        await using var l = await OpenAsync();
        var q = l.Db.Set<TasksActivityEntity>().Where(a => a.TaskId == taskId);
        var items = await q.OrderByDescending(a => a.At).ThenByDescending(a => a.Id).Skip(paging.Skip).Take(paging.Size).ToListAsync();
        return new Page<ActivityRecord>([.. items.Select(ToActivity)], await q.CountAsync());
    }

    public async Task AddWatchersAsync(string taskId, IReadOnlyList<string> userIds, string now)
    {
        await using var l = await OpenWriteAsync();
        await AddWatchersCoreAsync(l.Db, taskId, userIds);
    }

    public async Task RemoveWatcherAsync(string taskId, string userId)
    {
        await using var l = await OpenWriteAsync();
        await l.Db.Set<TasksWatcherEntity>().Where(w => w.TaskId == taskId && w.UserId == userId).ExecuteDeleteAsync();
    }

    public async Task<IReadOnlyList<string>> ListWatchersAsync(string taskId)
    {
        await using var l = await OpenAsync();
        return [.. (await l.Db.Set<TasksWatcherEntity>().Where(w => w.TaskId == taskId).Select(w => w.UserId).ToListAsync()).Order(StringComparer.Ordinal)];
    }

    public async Task<int> MarkMentionsReadAsync(string userId, AccessScope scope, string now, IReadOnlyList<string>? taskIds = null)
    {
        return await RetryAsync(async () =>
        {
            await using var l = await OpenWriteAsync();
            var db = l.Db;
            var visible = VisibleProjectIds(db, scope);
            var live = db.Set<TasksTaskEntity>().Where(t => t.DeletedAt == null && visible.Contains(t.ProjectId)).Select(t => t.Id);
            var total = 0;
            foreach (var chunk in taskIds == null ? [(List<string>?)null] : Chunks(taskIds).Select(c => (List<string>?)c))
            {
                var q = db.Set<TasksMentionEntity>().Where(m => m.UserId == userId && m.ReadAt == null && live.Contains(m.TaskId));
                if (chunk != null) q = q.Where(m => chunk.Contains(m.TaskId));
                total += await q.ExecuteUpdateAsync(s => s.SetProperty(m => m.ReadAt, now));
            }
            return total;
        });
    }

    // ---------------------------------------------------------------- the daily reminders

    public async Task<bool> ClaimReminderRunAsync(string day, string now)
    {
        await using var l = await OpenWriteAsync();
        l.Db.Add(new TasksReminderRunEntity { Day = day, StartedAt = now });
        try
        {
            await l.Db.SaveChangesAsync();
            return true;
        }
        catch (Exception e) when (QcliEfStoreSchema.IsUniqueViolation(e))
        {
            return false;
        }
    }

    public async Task<int> PruneReminderRunsAsync(string before)
    {
        await using var l = await OpenWriteAsync();
        return await l.Db.Set<TasksReminderRunEntity>().Where(r => r.StartedAt.CompareTo(before) < 0).ExecuteDeleteAsync();
    }

    // ---------------------------------------------------------------- my work

    private static IQueryable<TasksTaskEntity> MyTasks(DbContext db, string kind, MyWorkQuery q)
    {
        var visible = VisibleProjectIds(db, q.Scope);
        var user = q.UserId;
        var open = db.Set<TasksTaskEntity>().Where(t => t.DeletedAt == null && visible.Contains(t.ProjectId)
            && !db.Set<TasksStatusEntity>().Any(s => s.Id == t.StatusId && s.Category == "done")
            && db.Set<TasksProjectEntity>().Any(p => p.Id == t.ProjectId && p.ArchivedAt == null));
        var dueBefore = q.DueBefore;
        return kind switch
        {
            "assigned" => open.Where(t => db.Set<TasksAssigneeEntity>().Any(a => a.TaskId == t.Id && a.UserId == user)),
            "due" => open.Where(t => t.DueAt != null && t.DueAt.CompareTo(dueBefore) < 0 && db.Set<TasksAssigneeEntity>().Any(a => a.TaskId == t.Id && a.UserId == user)),
            "watching" => open.Where(t => db.Set<TasksWatcherEntity>().Any(w => w.TaskId == t.Id && w.UserId == user)),
            // A mention counts for a task the caller sees, done or not; a deleted one never
            "mentioned" => db.Set<TasksTaskEntity>().Where(t => t.DeletedAt == null && visible.Contains(t.ProjectId) && db.Set<TasksMentionEntity>().Any(m => m.TaskId == t.Id && m.UserId == user && m.ReadAt == null)),
            _ => db.Set<TasksTaskEntity>().Where(_ => false),
        };
    }

    public async Task<IReadOnlyList<MyWorkRow>> MyWorkAsync(string kind, MyWorkQuery query)
    {
        await using var l = await OpenAsync();
        var db = l.Db;
        var user = query.UserId;
        var tasks = MyTasks(db, kind, query);
        // The time of an entry: the newest unread mention for a mention, else when the task was created
        var at = kind == "mentioned"
            ? tasks.Select(t => new { Task = t, At = db.Set<TasksMentionEntity>().Where(m => m.TaskId == t.Id && m.UserId == user && m.ReadAt == null).Max(m => m.At) })
            : tasks.Select(t => new { Task = t, At = (string?)null });
        var rows = await at.OrderByDescending(x => x.Task.Priority == "urgent" ? 4 : x.Task.Priority == "high" ? 3 : x.Task.Priority == "medium" ? 2 : x.Task.Priority == "low" ? 1 : 0)
            .ThenByDescending(x => x.At ?? x.Task.CreatedAt).ThenBy(x => x.Task.Id).Take(query.Limit).ToListAsync();
        var views = await RowsAsync(db, [.. rows.Select(r => r.Task)]);
        var byId = views.ToDictionary(v => v.Task.Id);
        return [.. rows.Select(r => new MyWorkRow(kind, byId[r.Task.Id], r.At))];
    }

    public async Task<IReadOnlyDictionary<string, int>> MyWorkCountsAsync(MyWorkQuery query)
    {
        await using var l = await OpenAsync();
        var counts = new Dictionary<string, int>();
        foreach (var kind in MyWorkKinds.All) counts[kind] = await MyTasks(l.Db, kind, query).CountAsync();
        return counts;
    }
}

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Reports.EfCore;

/// <summary>Options of the EF Core reports store (<c>AddReportsEfCore(..., o =&gt; ...)</c>).</summary>
public sealed class EfCoreReportsStoreOptions : QcliTableNameOptions
{
    /// <summary>
    /// Creates the reports tables on first use when they do not exist. On for the plugin's own context; off for the host's
    /// (<c>AddReportsEfCore&lt;THostContext&gt;()</c>), whose migrations create them (<c>modelBuilder.ApplyQcliReports()</c>).
    /// Set it explicitly to change that.
    /// </summary>
    public bool? EnsureCreated { get; set; }
}

/// <summary>
/// <see cref="IReportsStore"/> in a database through EF Core, over <typeparamref name="TContext"/>: the plugin's
/// <see cref="ReportsDbContext"/>, or a host's <c>DbContext</c> whose model has the reports entities
/// (<see cref="ReportsModelBuilderExtensions.ApplyQcliReports"/>). Dates are ISO 8601 UTC text, JSON columns are text.
/// </summary>
public sealed class EfCoreReportsStore<TContext> : IReportsStore where TContext : DbContext
{
    private static readonly JsonSerializerOptions Json = ReportsJson.Options;
    private const int Chunk = 400;

    /// <summary>The columns of the runs table added after the first release (migration <c>2</c>).</summary>
    public static readonly string[] RunColumns = ["Worker"];

    private readonly IServiceProvider _services;
    private readonly bool _ensureCreated;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public EfCoreReportsStore(IServiceProvider services, EfCoreReportsStoreOptions? options = null)
    {
        _services = services;
        _ensureCreated = options?.EnsureCreated ?? typeof(TContext) == typeof(ReportsDbContext);
    }

    // ---------------------------------------------------------------- context

    private sealed class Lease(TContext context, AsyncServiceScope? scope) : IAsyncDisposable
    {
        public TContext Db { get; } = context;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            if (scope != null) await scope.Value.DisposeAsync();
        }
    }

    private async Task<Lease> OpenAsync(CancellationToken ct)
    {
        Lease lease;
        if (_services.GetService<IDbContextFactory<TContext>>() is { } factory)
        {
            lease = new Lease(await factory.CreateDbContextAsync(ct), null);
        }
        else
        {
            var scope = _services.CreateAsyncScope();
            lease = new Lease(scope.ServiceProvider.GetRequiredService<TContext>(), scope);
        }
        lease.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        if (!_initialized && _ensureCreated)
        {
            await _initLock.WaitAsync(ct);
            try
            {
                if (!_initialized)
                {
                    await QcliEfStoreSchema.EnsureAsync(lease.Db, new Dictionary<string, string>(), ct);
                    // a store of an earlier release: the column of the runs handed to workers (the ReportWorkers table is created by EnsureAsync)
                    await QcliEfStoreSchema.EnsureColumnsAsync(lease.Db, lease.Db.Model.FindEntityType(typeof(ReportRunEntity))!.GetTableName()!, RunColumns, ct);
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

    private static string Ser<T>(T value) => JsonSerializer.Serialize(value, Json);

    private static T De<T>(string? json, T fallback) =>
        string.IsNullOrEmpty(json) ? fallback : JsonSerializer.Deserialize<T>(json, Json) ?? fallback;

    private static string Now() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    public async Task EnsureReadyAsync(CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
    }

    // ---------------------------------------------------------------- definitions

    public async Task<IReadOnlyList<ReportDefinition>> ListDefinitionsAsync(CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        var rows = await l.Db.Set<ReportEntity>().OrderBy(r => r.Id).Select(r => r.Definition).ToListAsync(cancellationToken);
        return rows.Select(r => De<ReportDefinition?>(r, null)).OfType<ReportDefinition>().ToList();
    }

    public async Task<ReportDefinition?> GetDefinitionAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        var row = await l.Db.Set<ReportEntity>().Where(r => r.Id == id).Select(r => r.Definition).FirstOrDefaultAsync(cancellationToken);
        return row == null ? null : De<ReportDefinition?>(row, null);
    }

    public async Task<bool> SaveDefinitionAsync(ReportDefinition definition, int? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        var text = Ser(definition);
        var now = Now();
        if (expectedVersion == null)
        {
            if (await l.Db.Set<ReportEntity>().AnyAsync(r => r.Id == definition.Id, cancellationToken)) return false;
            l.Db.Set<ReportEntity>().Add(new ReportEntity
            {
                Id = definition.Id, Title = definition.Title, Category = definition.Category, Definition = text, Version = definition.Version,
                CreatedAt = definition.CreatedAt ?? now, UpdatedAt = definition.UpdatedAt ?? now, UpdatedBy = definition.UpdatedBy,
            });
            try
            {
                await l.Db.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException ex) when (QcliEfStoreSchema.IsUniqueViolation(ex))
            {
                return false; // another writer took the id between the check and the insert
            }
        }
        var version = expectedVersion.Value;
        var updatedAt = definition.UpdatedAt ?? now;
        // one statement: only the row still at the expected version is changed
        var changed = await l.Db.Set<ReportEntity>().Where(r => r.Id == definition.Id && r.Version == version).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Title, definition.Title).SetProperty(r => r.Category, definition.Category).SetProperty(r => r.Definition, text)
            .SetProperty(r => r.Version, definition.Version).SetProperty(r => r.UpdatedAt, updatedAt).SetProperty(r => r.UpdatedBy, definition.UpdatedBy), cancellationToken);
        return changed > 0;
    }

    public async Task<bool> DeleteDefinitionAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        return await l.Db.Set<ReportEntity>().Where(r => r.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;
    }

    // ---------------------------------------------------------------- runs

    private static StoredRun Map(ReportRunEntity e) => new()
    {
        Id = e.Id, ReportId = e.ReportId, ReportVersion = e.ReportVersion, Status = e.Status, Trigger = e.Trigger, User = e.User,
        Params = De<Dictionary<string, object?>>(e.Params, []), TimeZone = e.TimeZone, StartedAt = e.StartedAt, Duration = e.Duration,
        Summary = De(e.Summary, new RunSummary()), Data = e.Data == null ? null : De<Dictionary<string, List<object?[]>>?>(e.Data, null),
        Files = De<List<ReportFile>>(e.Files, []),
    };

    private static void Fill(ReportRunEntity e, StoredRun r)
    {
        e.Id = r.Id; e.ReportId = r.ReportId; e.ReportVersion = r.ReportVersion; e.Status = r.Status; e.Trigger = r.Trigger; e.User = r.User;
        e.Params = Ser(r.Params); e.TimeZone = r.TimeZone; e.StartedAt = r.StartedAt; e.Duration = r.Duration; e.Summary = Ser(r.Summary);
        e.Data = r.Data == null ? null : Ser(r.Data); e.Files = Ser(r.Files);
    }

    public async Task ReplaceRunAsync(StoredRun run, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var existing = await l.Db.Set<ReportRunEntity>().FirstOrDefaultAsync(r => r.Id == run.Id, cancellationToken);
        if (existing == null) return;
        Fill(existing, run);
        await l.Db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<StoredRun>> ListWorkAsync(IReadOnlyCollection<string> statuses, int limit, CancellationToken cancellationToken = default)
    {
        if (statuses.Count == 0) return [];
        var wanted = statuses.ToList();
        await using var l = await OpenAsync(cancellationToken);
        var rows = await l.Db.Set<ReportRunEntity>().Where(r => wanted.Contains(r.Status)).OrderBy(r => r.StartedAt).ThenBy(r => r.Id).Take(Math.Max(0, limit)).ToListAsync(cancellationToken);
        return rows.Select(Map).ToList();
    }

    public async Task<bool> ClaimRunAsync(string id, string worker, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        // one UPDATE decides the winner (the others find the status changed); the row says who it was
        await l.Db.Set<ReportRunEntity>().Where(r => r.Id == id && r.Status == "queued").ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, "running").SetProperty(r => r.Worker, worker), cancellationToken);
        var row = await l.Db.Set<ReportRunEntity>().Where(r => r.Id == id).Select(r => new { r.Status, r.Worker }).FirstOrDefaultAsync(cancellationToken);
        return row is { Status: "running" } && row.Worker == worker;
    }

    public async Task SaveWorkerAsync(ReportWorker worker, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var l = await OpenAsync(cancellationToken);
            var formats = Ser(worker.Formats);
            var changed = await l.Db.Set<ReportWorkerEntity>().Where(w => w.Id == worker.Id).ExecuteUpdateAsync(s => s.SetProperty(w => w.Formats, formats).SetProperty(w => w.At, worker.At), cancellationToken);
            if (changed > 0) return;
            l.Db.Set<ReportWorkerEntity>().Add(new ReportWorkerEntity { Id = worker.Id, Formats = formats, At = worker.At });
            try
            {
                await l.Db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateException ex) when (attempt == 0 && QcliEfStoreSchema.IsUniqueViolation(ex))
            {
                // the same worker saved at once: the second attempt updates it
            }
        }
    }

    public async Task DeleteWorkerAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        await l.Db.Set<ReportWorkerEntity>().Where(w => w.Id == id).ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ReportWorker>> ListWorkersAsync(CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        return (await l.Db.Set<ReportWorkerEntity>().OrderBy(w => w.Id).ToListAsync(cancellationToken)).Select(w => new ReportWorker { Id = w.Id, Formats = De<List<string>>(w.Formats, []), At = w.At }).ToList();
    }

    public async Task SaveRunAsync(StoredRun run, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var l = await OpenAsync(cancellationToken);
            l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            var existing = await l.Db.Set<ReportRunEntity>().FirstOrDefaultAsync(r => r.Id == run.Id, cancellationToken);
            if (existing != null) Fill(existing, run);
            else
            {
                var entity = new ReportRunEntity();
                Fill(entity, run);
                l.Db.Set<ReportRunEntity>().Add(entity);
            }
            try
            {
                await l.Db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateException ex) when (attempt == 0 && existing == null && QcliEfStoreSchema.IsUniqueViolation(ex))
            {
                // the same run saved at once by another writer: the second attempt updates it
            }
        }
    }

    public async Task UpdateRunAsync(string id, List<ReportFile>? files, Dictionary<string, List<object?[]>>? data, CancellationToken cancellationToken = default)
    {
        if (files == null && data == null) return;
        await using var l = await OpenAsync(cancellationToken);
        var filesText = files == null ? null : Ser(files);
        var dataText = data == null ? null : Ser(data);
        var q = l.Db.Set<ReportRunEntity>().Where(r => r.Id == id);
        if (filesText != null && dataText != null) await q.ExecuteUpdateAsync(s => s.SetProperty(r => r.Files, filesText).SetProperty(r => r.Data, dataText), cancellationToken);
        else if (filesText != null) await q.ExecuteUpdateAsync(s => s.SetProperty(r => r.Files, filesText), cancellationToken);
        else await q.ExecuteUpdateAsync(s => s.SetProperty(r => r.Data, dataText), cancellationToken);
    }

    public async Task<StoredRun?> GetRunAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        var row = await l.Db.Set<ReportRunEntity>().FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        return row == null ? null : Map(row);
    }

    public async Task<(IReadOnlyList<StoredRun> Items, int Total)> ListRunsAsync(string reportId, int skip, int take, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        var q = l.Db.Set<ReportRunEntity>().Where(r => r.ReportId == reportId);
        var total = await q.CountAsync(cancellationToken);
        var rows = await q.OrderByDescending(r => r.StartedAt).ThenBy(r => r.Id).Skip(Math.Max(0, skip)).Take(Math.Max(0, take)).ToListAsync(cancellationToken);
        return (rows.Select(Map).ToList(), total);
    }

    public async Task<IReadOnlyList<string>> DeleteRunsAsync(string? before = null, string? reportId = null, CancellationToken cancellationToken = default)
    {
        if (before == null && reportId == null) return [];
        await using var l = await OpenAsync(cancellationToken);
        var q = l.Db.Set<ReportRunEntity>().AsQueryable();
        // either condition selects a run (as the in-memory store does)
        q = before != null && reportId != null ? q.Where(r => r.StartedAt.CompareTo(before) < 0 || r.ReportId == reportId)
            : before != null ? q.Where(r => r.StartedAt.CompareTo(before) < 0)
            : q.Where(r => r.ReportId == reportId);
        var ids = await q.Select(r => r.Id).ToListAsync(cancellationToken);
        var deleted = new List<string>();
        for (var i = 0; i < ids.Count; i += Chunk)
        {
            var part = ids.GetRange(i, Math.Min(Chunk, ids.Count - i));
            await l.Db.Set<ReportRunEntity>().Where(r => part.Contains(r.Id)).ExecuteDeleteAsync(cancellationToken);
            deleted.AddRange(part);
        }
        return deleted;
    }

    // ---------------------------------------------------------------- schedules

    private static ReportSchedule Map(ReportScheduleEntity e) => new()
    {
        Id = e.Id, ReportId = e.ReportId, Name = e.Name, Cron = e.Cron, TimeZone = e.TimeZone, Params = De<Dictionary<string, object?>>(e.Params, []),
        Formats = De<List<string>>(e.Formats, []), Delivery = e.Delivery == null ? null : De<ScheduleDelivery?>(e.Delivery, null), Enabled = e.Enabled,
        LastRunAt = e.LastRunAt, LastRunId = e.LastRunId, LastStatus = e.LastStatus, CreatedAt = e.CreatedAt, UpdatedAt = e.UpdatedAt,
    };

    private static void Fill(ReportScheduleEntity e, ReportSchedule s)
    {
        e.Id = s.Id; e.ReportId = s.ReportId; e.Name = s.Name; e.Cron = s.Cron; e.TimeZone = s.TimeZone; e.Params = Ser(s.Params); e.Formats = Ser(s.Formats);
        e.Delivery = s.Delivery == null ? null : Ser(s.Delivery); e.Enabled = s.Enabled; e.LastRunAt = s.LastRunAt; e.LastRunId = s.LastRunId;
        e.LastStatus = s.LastStatus; e.CreatedAt = s.CreatedAt; e.UpdatedAt = s.UpdatedAt;
    }

    public async Task<IReadOnlyList<ReportSchedule>> ListSchedulesAsync(string? reportId = null, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        var q = l.Db.Set<ReportScheduleEntity>().AsQueryable();
        if (reportId != null) q = q.Where(s => s.ReportId == reportId);
        return (await q.OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).ToListAsync(cancellationToken)).Select(Map).ToList();
    }

    public async Task<ReportSchedule?> GetScheduleAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        var row = await l.Db.Set<ReportScheduleEntity>().FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        return row == null ? null : Map(row);
    }

    public async Task SaveScheduleAsync(ReportSchedule schedule, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var l = await OpenAsync(cancellationToken);
            l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            var existing = await l.Db.Set<ReportScheduleEntity>().FirstOrDefaultAsync(s => s.Id == schedule.Id, cancellationToken);
            if (existing != null) Fill(existing, schedule);
            else
            {
                var entity = new ReportScheduleEntity();
                Fill(entity, schedule);
                l.Db.Set<ReportScheduleEntity>().Add(entity);
            }
            try
            {
                await l.Db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateException ex) when (attempt == 0 && existing == null && QcliEfStoreSchema.IsUniqueViolation(ex))
            {
                // saved at once by another writer: the second attempt updates it
            }
        }
    }

    public async Task<bool> DeleteScheduleAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        return await l.Db.Set<ReportScheduleEntity>().Where(s => s.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;
    }

    // ---------------------------------------------------------------- favorites

    public async Task<IReadOnlyList<string>> ListFavoritesAsync(string userId, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        return await l.Db.Set<ReportFavoriteEntity>().Where(f => f.UserId == userId).OrderBy(f => f.ReportId).Select(f => f.ReportId).ToListAsync(cancellationToken);
    }

    public async Task SetFavoriteAsync(string userId, string reportId, bool favorite, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        if (!favorite)
        {
            await l.Db.Set<ReportFavoriteEntity>().Where(f => f.UserId == userId && f.ReportId == reportId).ExecuteDeleteAsync(cancellationToken);
            return;
        }
        if (await l.Db.Set<ReportFavoriteEntity>().AnyAsync(f => f.UserId == userId && f.ReportId == reportId, cancellationToken)) return;
        l.Db.Set<ReportFavoriteEntity>().Add(new ReportFavoriteEntity { UserId = userId, ReportId = reportId });
        try
        {
            await l.Db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (QcliEfStoreSchema.IsUniqueViolation(ex))
        {
            // already a favorite (set at once by another writer)
        }
    }

    public async Task DeleteFavoritesAsync(string reportId, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        await l.Db.Set<ReportFavoriteEntity>().Where(f => f.ReportId == reportId).ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<string?> EnsureSharedSettingAsync(string key, string candidate, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        var existing = await l.Db.Set<ReportSettingEntity>().Where(x => x.Name == key).Select(x => x.Value).FirstOrDefaultAsync(cancellationToken);
        if (existing != null) return existing;
        l.Db.Set<ReportSettingEntity>().Add(new ReportSettingEntity { Name = key, Value = candidate });
        try
        {
            await l.Db.SaveChangesAsync(cancellationToken);
            return candidate;
        }
        catch (DbUpdateException ex) when (QcliEfStoreSchema.IsUniqueViolation(ex))
        {
            // another process inserted it first: read its value back
        }
        await using var again = await OpenAsync(cancellationToken);
        return await again.Db.Set<ReportSettingEntity>().Where(x => x.Name == key).Select(x => x.Value).FirstAsync(cancellationToken);
    }
}

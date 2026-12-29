using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugin.Jobs.Definitions;

namespace Qodalis.Server.Plugin.Jobs.EfCore;

/// <summary>
/// <see cref="IQdJobDefinitionStore"/> in a database through EF Core, over the jobs plugin's <see cref="JobStorageDbContext"/> (tables <c>QdJobDefinitions</c> and
/// <c>QdJobDefinitionVersions</c>, created on first use beside the job tables, or by the databases plugin's <c>qd-jobs</c> source). Dates are ISO text and the definition JSON text; reads track
/// nothing and the revision check of an update is one conditional <c>ExecuteUpdate</c>, never a read-modify-write on the client.
/// </summary>
public sealed class EfCoreJobDefinitionStore : IQdJobDefinitionStore
{
    private readonly IDbContextFactory<JobStorageDbContext> _dbFactory;
    private readonly IReadOnlyDictionary<string, string> _renames;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private volatile bool _initialized;

    /// <param name="dbFactory">The factory of the jobs plugin's context.</param>
    /// <param name="renames">The previous release's tables to rename on first use (registered by <c>AddEfCoreJobStorage</c>): the first store to run adopts them before anything is created.</param>
    public EfCoreJobDefinitionStore(IDbContextFactory<JobStorageDbContext> dbFactory, QdEfStoreRenames<JobStorageDbContext>? renames = null)
    {
        _dbFactory = dbFactory;
        _renames = renames?.Renames ?? new Dictionary<string, string>();
    }

    public string Kind => "sql";

    private sealed class Lease(JobStorageDbContext db, SemaphoreSlim? gate) : IAsyncDisposable
    {
        public JobStorageDbContext Db { get; } = db;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            gate?.Release();
        }
    }

    private async Task<Lease> OpenAsync(bool write, CancellationToken ct)
    {
        var db = await _dbFactory.CreateDbContextAsync(ct);
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        try
        {
            if (!_initialized)
            {
                await _initLock.WaitAsync(ct);
                try
                {
                    if (!_initialized)
                    {
                        await QdEfStoreSchema.EnsureAsync(db, _renames, ct);
                        await QdEfStoreSchema.EnsureIndexesAsync(db, ct);
                        await RewritePreviousNamesAsync(db, ct);
                        _initialized = true;
                    }
                }
                finally
                {
                    _initLock.Release();
                }
            }
            // SQLite lets one writer in and a writer that finds the file locked fails or sleeps: this process queues its writes
            if (write && db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
            {
                await _writeGate.WaitAsync(ct);
                return new Lease(db, _writeGate);
            }
            return new Lease(db, null);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// The permissions of 3.0.0 a definition names (<c>dashboard:install</c> → <c>console:install</c>, in the keys <c>permission</c> and <c>permissions</c>; the rule of
    /// <c>fixtures/upgrade/stored-names.json</c>), in the definitions and in their versions. Only the rows that may hold one are read. Idempotent.
    /// </summary>
    private static async Task RewritePreviousNamesAsync(JobStorageDbContext db, CancellationToken ct)
    {
        var changed = false;
        foreach (var d in await db.Definitions.AsTracking().Where(d => d.DefinitionJson.ToLower().Contains("dashboard")).ToListAsync(ct))
        {
            var text = QdPreviousNames.RewriteDocument(d.DefinitionJson);
            if (text != d.DefinitionJson) { d.DefinitionJson = text; changed = true; }
        }
        foreach (var v in await db.DefinitionVersions.AsTracking().Where(v => v.DefinitionJson.ToLower().Contains("dashboard")).ToListAsync(ct))
        {
            var text = QdPreviousNames.RewriteDocument(v.DefinitionJson);
            if (text != v.DefinitionJson) { v.DefinitionJson = text; changed = true; }
        }
        if (changed) await db.SaveChangesAsync(ct);
    }

    public async Task ReadyAsync(CancellationToken ct = default)
    {
        await using var _ = await OpenAsync(false, ct);
    }

    private static JobDefinitionRecord ToRecord(JobDefinitionEntity e) =>
        new(e.Name, Parse(e.DefinitionJson), e.Revision, e.Version, e.CreatedAt, e.CreatedBy, e.UpdatedAt, e.UpdatedBy);

    private static JsonObject Parse(string json) => JsonNode.Parse(json) as JsonObject ?? new JsonObject();

    private static JobDefinitionVersionEntity ToEntity(JobDefinitionVersionRecord v) =>
        new() { Name = v.Name, Version = v.Version, DefinitionJson = v.Definition.ToJsonString(), SavedAt = v.SavedAt, SavedBy = v.SavedBy, Note = v.Note };

    public async Task<IReadOnlyList<JobDefinitionRecord>> ListAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(false, ct);
        var rows = await l.Db.Definitions.ToListAsync(ct);
        // Ordered here, not by the database: its collation may ignore the dash or fold the case
        return [.. rows.OrderBy(r => r.Name, StringComparer.Ordinal).Select(ToRecord)];
    }

    public async Task<JobDefinitionRecord?> GetAsync(string name, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(false, ct);
        var row = await l.Db.Definitions.Where(d => d.Name == name).FirstOrDefaultAsync(ct);
        return row == null ? null : ToRecord(row);
    }

    public async Task<bool> InsertAsync(JobDefinitionRecord record, JobDefinitionVersionRecord version, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(true, ct);
        await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
        try
        {
            l.Db.Definitions.Add(new JobDefinitionEntity
            {
                Name = record.Name, DefinitionJson = record.Definition.ToJsonString(), Revision = record.Revision, Version = record.Version,
                CreatedAt = record.CreatedAt, CreatedBy = record.CreatedBy, UpdatedAt = record.UpdatedAt, UpdatedBy = record.UpdatedBy,
            });
            l.Db.DefinitionVersions.Add(ToEntity(version));
            await l.Db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (QdEfStoreSchema.IsUniqueViolation(e))
        {
            return false;
        }
    }

    public async Task<bool> UpdateAsync(JobDefinitionRecord record, int expectedRevision, JobDefinitionVersionRecord version, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(true, ct);
        await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
        var json = record.Definition.ToJsonString();
        var changed = await l.Db.Definitions.Where(d => d.Name == record.Name && d.Revision == expectedRevision)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DefinitionJson, json).SetProperty(d => d.Revision, record.Revision).SetProperty(d => d.Version, record.Version)
                .SetProperty(d => d.UpdatedAt, record.UpdatedAt).SetProperty(d => d.UpdatedBy, record.UpdatedBy), ct);
        if (changed == 0) return false;
        l.Db.DefinitionVersions.Add(ToEntity(version));
        await l.Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task RemoveAsync(string name, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(true, ct);
        await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
        await l.Db.DefinitionVersions.Where(v => v.Name == name).ExecuteDeleteAsync(ct);
        await l.Db.Definitions.Where(d => d.Name == name).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<JobDefinitionPage<JobDefinitionVersionRow>> ListVersionsAsync(string name, int skip, int size, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(false, ct);
        var query = l.Db.DefinitionVersions.Where(v => v.Name == name);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(v => v.Version).Skip(skip).Take(size)
            .Select(v => new { v.Name, v.Version, v.SavedAt, v.SavedBy, v.Note }).ToListAsync(ct);
        return new([.. rows.Select(v => new JobDefinitionVersionRow(v.Name, v.Version, v.SavedAt, v.SavedBy, v.Note))], total);
    }

    public async Task<JobDefinitionVersionRecord?> GetVersionAsync(string name, int version, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(false, ct);
        var row = await l.Db.DefinitionVersions.Where(v => v.Name == name && v.Version == version).FirstOrDefaultAsync(ct);
        return row == null ? null : new JobDefinitionVersionRecord(row.Name, row.Version, Parse(row.DefinitionJson), row.SavedAt, row.SavedBy, row.Note);
    }
}

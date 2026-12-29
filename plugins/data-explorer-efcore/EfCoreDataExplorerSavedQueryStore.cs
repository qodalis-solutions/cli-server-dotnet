using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.DataExplorer.EfCore;

/// <summary>Options of the EF Core saved query store (<c>AddDataExplorerEfCore(..., o =&gt; ...)</c>).</summary>
public sealed class EfCoreDataExplorerStoreOptions : QdTableNameOptions
{
    /// <summary>
    /// Creates the table on first use when it does not exist. On for the plugin's own context; off for the host's
    /// (<c>AddDataExplorerEfCore&lt;THostContext&gt;()</c>), whose migrations create it (<c>modelBuilder.ApplyQdDataExplorer()</c>).
    /// Set it explicitly to change that.
    /// </summary>
    public bool? EnsureCreated { get; set; }
}

/// <summary>
/// <see cref="IDataExplorerSavedQueryStore"/> in a database through EF Core, over <typeparamref name="TContext"/>: the
/// plugin's <see cref="DataExplorerDbContext"/>, or a host's <c>DbContext</c> whose model has the table
/// (<see cref="DataExplorerModelBuilderExtensions.ApplyQdDataExplorer"/>). Dates are ISO 8601 UTC text, the parameters
/// are JSON text. An update is <c>UPDATE ... WHERE Id = @id AND Version = @expected</c>, so of several updates with the
/// same version exactly one wins and a lost race is a conflict, never an overwrite.
/// </summary>
public sealed class EfCoreDataExplorerSavedQueryStore<TContext> : IDataExplorerSavedQueryStore where TContext : DbContext
{
    private readonly IServiceProvider _services;
    private readonly bool _ensureCreated;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public EfCoreDataExplorerSavedQueryStore(IServiceProvider services, EfCoreDataExplorerStoreOptions? options = null)
    {
        _services = services;
        _ensureCreated = options?.EnsureCreated ?? typeof(TContext) == typeof(DataExplorerDbContext);
        _time = services.GetService<TimeProvider>() ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string Kind => "database";

    /// <inheritdoc />
    public Task Ready => EnsureReadyAsync();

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
                    await QdEfStoreSchema.EnsureAsync(lease.Db, new Dictionary<string, string>(), ct);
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

    private async Task EnsureReadyAsync()
    {
        await using var lease = await OpenAsync(CancellationToken.None);
    }

    private string Now() => DataExplorerSavedQueryRules.Iso(_time.GetUtcNow());

    private static DataExplorerSavedQuery ToRecord(DataExplorerSavedQueryEntity e) => new()
    {
        Id = e.Id,
        Name = e.Name,
        Description = e.Description,
        Source = e.Source,
        Language = e.Language,
        Query = e.Query,
        Parameters = ParametersOf(e.Parameters),
        Shared = e.Shared,
        OwnerId = e.OwnerId,
        OwnerName = e.OwnerName,
        CreatedAt = e.CreatedAt,
        UpdatedAt = e.UpdatedAt,
        Version = e.Version,
    };

    private static JsonObject? ParametersOf(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<DataExplorerSavedQueryPage> ListAsync(DataExplorerSavedQueryFilter f, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        // The same rule as DataExplorerSavedQueryFilter.Matches, in SQL: own, or shared and visible by source, language or (managers) orphaned source
        var userId = f.UserId;
        var sources = f.Sources;
        var known = f.KnownSources;
        var languages = f.Languages;
        var manage = f.Manage;
        IQueryable<DataExplorerSavedQueryEntity> query = l.Db.Set<DataExplorerSavedQueryEntity>();
        query = f.Scope switch
        {
            DataExplorerSavedQueryScope.Mine => query.Where(e => e.OwnerId == userId),
            DataExplorerSavedQueryScope.Shared => query.Where(e => e.Shared && (e.OwnerId == userId
                || (e.Source != null && sources.Contains(e.Source)) || (e.Source == null && languages.Contains(e.Language))
                || (manage && e.Source != null && !known.Contains(e.Source)))),
            _ => query.Where(e => e.OwnerId == userId
                || (e.Shared && ((e.Source != null && sources.Contains(e.Source)) || (e.Source == null && languages.Contains(e.Language))
                    || (manage && e.Source != null && !known.Contains(e.Source))))),
        };
        if (f.Source != null)
        {
            var source = f.Source;
            var language = f.SourceLanguage;
            query = language != null
                ? query.Where(e => e.Source == source || (e.Source == null && e.Language == language))
                : query.Where(e => e.Source == source);
        }
        if (!string.IsNullOrEmpty(f.Q))
        {
            var needle = f.Q.ToLowerInvariant();
            query = query.Where(e => e.Name.ToLower().Contains(needle) || e.Description.ToLower().Contains(needle));
        }
        var total = await query.CountAsync(cancellationToken);
        var skip = (f.Page - 1) * f.Size;
        var rows = await query.OrderBy(e => e.Name.ToLower()).ThenByDescending(e => e.UpdatedAt).ThenBy(e => e.Id)
            .Skip(skip).Take(f.Size).ToListAsync(cancellationToken);
        return new DataExplorerSavedQueryPage(rows.Select(ToRecord).ToList(), total);
    }

    /// <inheritdoc />
    public async Task<DataExplorerSavedQuery?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        var row = await l.Db.Set<DataExplorerSavedQueryEntity>().FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        return row == null ? null : ToRecord(row);
    }

    /// <inheritdoc />
    public async Task<DataExplorerSavedQuery> CreateAsync(DataExplorerSavedQueryInput input, DataExplorerSavedQueryOwner owner, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        var now = Now();
        var entity = new DataExplorerSavedQueryEntity
        {
            Id = Guid.NewGuid().ToString(),
            Name = input.Name,
            Description = input.Description,
            Source = input.Source,
            Language = input.Language,
            Query = input.Query,
            Parameters = input.Parameters?.ToJsonString(),
            Shared = input.Shared,
            OwnerId = owner.Id,
            OwnerName = owner.Name,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1,
        };
        l.Db.Set<DataExplorerSavedQueryEntity>().Add(entity);
        await l.Db.SaveChangesAsync(cancellationToken);
        return ToRecord(entity);
    }

    /// <inheritdoc />
    public async Task<DataExplorerSavedQueryUpdate> UpdateAsync(string id, DataExplorerSavedQueryInput input, int expectedVersion, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        var parameters = input.Parameters?.ToJsonString();
        var updatedAt = Now();
        // One UPDATE ... WHERE Id AND Version decides the winner (rows affected), and the row is read back inside the same
        // transaction: the writer that won is handed its own row, never the record of a later writer
        await using var transaction = await l.Db.Database.BeginTransactionAsync(cancellationToken);
        var changed = await l.Db.Set<DataExplorerSavedQueryEntity>().Where(e => e.Id == id && e.Version == expectedVersion)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Name, input.Name)
                .SetProperty(e => e.Description, input.Description)
                .SetProperty(e => e.Source, input.Source)
                .SetProperty(e => e.Language, input.Language)
                .SetProperty(e => e.Query, input.Query)
                .SetProperty(e => e.Parameters, parameters)
                .SetProperty(e => e.Shared, input.Shared)
                .SetProperty(e => e.UpdatedAt, updatedAt)
                .SetProperty(e => e.Version, expectedVersion + 1), cancellationToken);
        var row = await l.Db.Set<DataExplorerSavedQueryEntity>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (row == null) return DataExplorerSavedQueryUpdate.NotFound();
        return changed == 1 ? DataExplorerSavedQueryUpdate.Updated(ToRecord(row)) : DataExplorerSavedQueryUpdate.Conflict(ToRecord(row));
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        return await l.Db.Set<DataExplorerSavedQueryEntity>().Where(e => e.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    public async Task<int> CountByOwnerAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        await using var l = await OpenAsync(cancellationToken);
        return await l.Db.Set<DataExplorerSavedQueryEntity>().CountAsync(e => e.OwnerId == ownerId, cancellationToken);
    }
}

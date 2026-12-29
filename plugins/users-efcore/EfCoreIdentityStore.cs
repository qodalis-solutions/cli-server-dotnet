using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugin.Identity;

namespace Qodalis.Server.Plugin.Users.EfCore;

/// <summary>Options of <see cref="EfCoreIdentityStore"/> (<c>AddEfCoreIdentityStore(..., o =&gt; ...)</c>): the table's name.</summary>
public sealed class EfCoreIdentityStoreOptions : QdTableNameOptions;

/// <summary>
/// <see cref="IQdIdentityStore"/> backed by EF Core (table <c>QdIdentities</c>): the linked sign-in accounts survive restarts and are shared
/// by every instance of the server. The table is created on first use, also inside a database that already has other tables.
/// </summary>
public class EfCoreIdentityStore : IQdIdentityStore
{
    private readonly IDbContextFactory<IdentityStorageDbContext> _dbFactory;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public EfCoreIdentityStore(IDbContextFactory<IdentityStorageDbContext> dbFactory) => _dbFactory = dbFactory;

    private async Task<IdentityStorageDbContext> CreateDbContextAsync()
    {
        var db = await _dbFactory.CreateDbContextAsync();
        if (_initialized) return db;
        await _initLock.WaitAsync();
        try
        {
            if (!_initialized)
            {
                await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());
                _initialized = true;
            }
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
        finally
        {
            _initLock.Release();
        }
        return db;
    }

    /// <inheritdoc />
    public async Task<IdentityLink?> FindAsync(string provider, string subject)
    {
        await using var db = await CreateDbContextAsync();
        var row = await db.Identities.AsNoTracking().FirstOrDefaultAsync(e => e.Provider == provider && e.Subject == subject);
        return row == null ? null : ToLink(row);
    }

    /// <inheritdoc />
    public async Task<List<IdentityLink>> ListForUserAsync(string userId)
    {
        await using var db = await CreateDbContextAsync();
        return (await db.Identities.AsNoTracking().Where(e => e.UserId == userId).OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToListAsync()).Select(ToLink).ToList();
    }

    /// <inheritdoc />
    public async Task<IdentityLink> AddAsync(IdentityLink link)
    {
        await using var db = await CreateDbContextAsync();
        if (await db.Identities.AnyAsync(e => (e.Provider == link.Provider && e.Subject == link.Subject) || (e.UserId == link.UserId && e.Provider == link.Provider)))
            throw new IdentityLinkConflictException();
        db.Identities.Add(new IdentityEntity
        {
            Id = link.Id, UserId = link.UserId, Provider = link.Provider, Subject = link.Subject, Login = link.Login, Email = link.Email,
            CreatedAt = link.CreatedAt, LastUsedAt = link.LastUsedAt,
        });
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // A concurrent add took the (provider, subject) or the user's slot between the check and the insert
            if (await db.Database.CanConnectAsync() && await IsTakenAsync(link)) throw new IdentityLinkConflictException();
            throw;
        }
        return link.Clone();
    }

    private async Task<bool> IsTakenAsync(IdentityLink link)
    {
        await using var other = await _dbFactory.CreateDbContextAsync();
        return await other.Identities.AnyAsync(e => (e.Provider == link.Provider && e.Subject == link.Subject) || (e.UserId == link.UserId && e.Provider == link.Provider));
    }

    /// <inheritdoc />
    public async Task TouchAsync(string id, string? login, string? email, long now)
    {
        await using var db = await CreateDbContextAsync();
        await db.Identities.Where(e => e.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.LastUsedAt, now)
            .SetProperty(e => e.Login, e => login ?? e.Login)
            .SetProperty(e => e.Email, e => email ?? e.Email));
    }

    /// <inheritdoc />
    public async Task<bool> RemoveAsync(string userId, string provider)
    {
        await using var db = await CreateDbContextAsync();
        return await db.Identities.Where(e => e.UserId == userId && e.Provider == provider).ExecuteDeleteAsync() > 0;
    }

    /// <inheritdoc />
    public async Task<IdentityUnlinkResult> UnlinkAsync(string userId, string provider, bool keepOne)
    {
        // One transaction that counts and deletes (serializable, retried when the database aborts a concurrent one): two unlinks cannot both pass the count
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await CreateDbContextAsync();
            try
            {
                await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                var mine = await db.Identities.Where(e => e.UserId == userId).Select(e => e.Provider).ToListAsync();
                if (!mine.Contains(provider)) return IdentityUnlinkResult.NotLinked;
                if (keepOne && mine.Count == 1) return IdentityUnlinkResult.Last;
                await db.Identities.Where(e => e.UserId == userId && e.Provider == provider).ExecuteDeleteAsync();
                await tx.CommitAsync();
                return IdentityUnlinkResult.Removed;
            }
            catch (System.Data.Common.DbException) when (attempt < 3)
            {
                await Task.Delay(20 * attempt);
            }
        }
    }

    /// <inheritdoc />
    public async Task<int> CountForUserAsync(string userId)
    {
        await using var db = await CreateDbContextAsync();
        return await db.Identities.CountAsync(e => e.UserId == userId);
    }

    /// <inheritdoc />
    public async Task RemoveAllForUserAsync(string userId)
    {
        await using var db = await CreateDbContextAsync();
        await db.Identities.Where(e => e.UserId == userId).ExecuteDeleteAsync();
    }

    private static IdentityLink ToLink(IdentityEntity e) => new()
    {
        Id = e.Id, UserId = e.UserId, Provider = e.Provider, Subject = e.Subject, Login = e.Login, Email = e.Email, CreatedAt = e.CreatedAt, LastUsedAt = e.LastUsedAt,
    };
}

namespace Qodalis.Server.Plugin.Identity;

/// <summary>The default store: links live in memory and are lost on a restart.</summary>
public sealed class InMemoryIdentityStore : IQdIdentityStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, IdentityLink> _links = [];

    public Task<IdentityLink?> FindAsync(string provider, string subject)
    {
        lock (_lock)
            return Task.FromResult(_links.Values.FirstOrDefault(l => l.Provider == provider && l.Subject == subject)?.Clone());
    }

    public Task<List<IdentityLink>> ListForUserAsync(string userId)
    {
        lock (_lock)
            return Task.FromResult(_links.Values.Where(l => l.UserId == userId).OrderBy(l => l.CreatedAt).Select(l => l.Clone()).ToList());
    }

    public Task<IdentityLink> AddAsync(IdentityLink link)
    {
        lock (_lock)
        {
            if (_links.Values.Any(l => (l.Provider == link.Provider && l.Subject == link.Subject) || (l.UserId == link.UserId && l.Provider == link.Provider)))
                throw new IdentityLinkConflictException();
            _links[link.Id] = link.Clone();
            return Task.FromResult(link.Clone());
        }
    }

    public Task TouchAsync(string id, string? login, string? email, long now)
    {
        lock (_lock)
        {
            if (!_links.TryGetValue(id, out var link)) return Task.CompletedTask;
            if (login != null) link.Login = login;
            if (email != null) link.Email = email;
            link.LastUsedAt = now;
        }
        return Task.CompletedTask;
    }

    public Task<bool> RemoveAsync(string userId, string provider)
    {
        lock (_lock)
        {
            var found = _links.Values.FirstOrDefault(l => l.UserId == userId && l.Provider == provider);
            return Task.FromResult(found != null && _links.Remove(found.Id));
        }
    }

    public Task<IdentityUnlinkResult> UnlinkAsync(string userId, string provider, bool keepOne)
    {
        lock (_lock)
        {
            var mine = _links.Values.Where(l => l.UserId == userId).ToList();
            var found = mine.FirstOrDefault(l => l.Provider == provider);
            if (found == null) return Task.FromResult(IdentityUnlinkResult.NotLinked);
            if (keepOne && mine.Count == 1) return Task.FromResult(IdentityUnlinkResult.Last);
            _links.Remove(found.Id);
            return Task.FromResult(IdentityUnlinkResult.Removed);
        }
    }

    public Task<int> CountForUserAsync(string userId)
    {
        lock (_lock) return Task.FromResult(_links.Values.Count(l => l.UserId == userId));
    }

    public Task RemoveAllForUserAsync(string userId)
    {
        lock (_lock)
            foreach (var id in _links.Values.Where(l => l.UserId == userId).Select(l => l.Id).ToList()) _links.Remove(id);
        return Task.CompletedTask;
    }
}

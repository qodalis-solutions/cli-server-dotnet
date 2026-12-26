using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Cache;

/// <summary>A refused call of the cache API: the HTTP status, the error code and the message.</summary>
public sealed class CliCacheApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>
/// What <c>GET /cache/entry</c> answers: the value is the JSON text, cut at 4,096 characters. A private entry (the server's <c>users</c> namespace, a per-caller HTTP answer)
/// answers <c>{ key, private: true, size, bytes, expiresAt, tags, value: "" }</c>, the value present and empty, in every store and as the Node and Python servers do (contract 24.1).
/// </summary>
public sealed record CliCacheEntryAnswer(
    [property: System.Text.Json.Serialization.JsonPropertyOrder(1)] string Key,
    [property: System.Text.Json.Serialization.JsonPropertyOrder(4)] int Bytes,
    [property: System.Text.Json.Serialization.JsonPropertyOrder(5)] string ExpiresAt,
    [property: System.Text.Json.Serialization.JsonPropertyOrder(6)] IReadOnlyList<string> Tags,
    [property: System.Text.Json.Serialization.JsonPropertyOrder(7)] string Value,
    [property: System.Text.Json.Serialization.JsonPropertyOrder(8), System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Truncated,
    [property: System.Text.Json.Serialization.JsonPropertyOrder(2), System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Private = null)
{
    /// <summary>The size of the value in bytes (the same as <see cref="Bytes"/>), the one field a private entry shows besides its key; absent from any other entry.</summary>
    [System.Text.Json.Serialization.JsonPropertyOrder(3), System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Size => Private == true ? Bytes : null;
}

/// <summary>What the cache routes and the <c>cache</c> command share (contract sections 14 and 24.1). Permission checks are the routes' and the command's.</summary>
public sealed class CliCacheApi(CliCache cache, IServiceProvider services)
{
    public const int ValueLimit = 4096;

    private CliCacheTarget Target(string? store) =>
        cache.FindStore(store) ?? throw new CliCacheApiException(400, "unknown_store", $"unknown cache store {store}: one of {string.Join(", ", cache.StoreIds)}");

    public async Task<CliCacheStats> StatsAsync(string? store = null)
    {
        Target(store);
        return await cache.StatisticsAsync(store);
    }

    public async Task<(IReadOnlyList<CliCacheKeyInfo> Items, int Total)> KeysAsync(string? store, string? ns, string? q, int page, int size)
    {
        Target(store);
        var (items, total) = await cache.KeysAsync(string.IsNullOrWhiteSpace(ns) ? null : ns, q ?? "", page, size, store);
        return ([.. items.Select(i => i with { Private = cache.IsPrivate(i.Key) })], total);
    }

    /// <summary>Whether the value of an entry is never shown by its key alone: every entry of the server's <c>users</c> namespace (principals) and the per-caller HTTP answers.</summary>
    public static bool IsPrivate(string key) =>
        key.StartsWith("users:", StringComparison.Ordinal)
        || key.StartsWith("http:", StringComparison.Ordinal) && key[(key.LastIndexOf('|') + 1)..].StartsWith("token:", StringComparison.Ordinal);

    /// <summary>One entry of a store with its value text (cut at 4,096 characters); throws a 404 <c>not_found</c>, a 400 <c>not_supported</c> for a store that cannot list.</summary>
    public async Task<CliCacheEntryAnswer> EntryAsync(string? store, string? key)
    {
        var target = Target(store);
        if (string.IsNullOrEmpty(key) || CliCacheLimitsAndNames.KeyProblem(key) != null) throw new CliCacheApiException(400, "invalid_request", "key is a cache key");
        if (!target.Store.Lists) throw new CliCacheApiException(400, "not_supported", $"the {target.Id} store cannot show entries: it offers stats and clear only");
        var entry = await cache.EntryAsync(key, store) ?? throw new CliCacheApiException(404, "not_found", $"no cache entry {key}");
        if (cache.IsPrivate(entry.Key)) return new CliCacheEntryAnswer(entry.Key, entry.Bytes, entry.ExpiresAt, entry.Tags, "", null, true);
        var cut = entry.Value.Length > ValueLimit;
        return new CliCacheEntryAnswer(entry.Key, entry.Bytes, entry.ExpiresAt, entry.Tags, cut ? entry.Value[..ValueLimit] : entry.Value, cut ? true : null);
    }

    /// <summary>
    /// Clears a store by exactly one of <paramref name="key"/>, <paramref name="tag"/>, <paramref name="ns"/>, <paramref name="all"/> or empties the cache a plugin keeps in its own
    /// process (<paramref name="registered"/>, this copy only, contract 35.4); audited as <c>cache.clear</c>.
    /// </summary>
    public async Task<int> ClearAsync(string? store, string? key, string? tag, string? ns, bool all, CliPrincipal? principal, string? registered = null)
    {
        var given = (key != null ? 1 : 0) + (tag != null ? 1 : 0) + (ns != null ? 1 : 0) + (all ? 1 : 0) + (registered != null ? 1 : 0);
        if (given != 1) throw new CliCacheApiException(400, "invalid_request", "give exactly one of key, tag, namespace, all or registered");
        if (registered != null) return await ClearRegisteredAsync(registered, principal);
        var target = Target(store);
        int deleted;
        string what;
        try
        {
            if (key != null) { deleted = await cache.DeleteInAsync(target.Id, key) ? 1 : 0; what = $"key {key}"; }
            else if (tag != null) { deleted = await cache.DeleteTagInAsync(target.Id, tag); what = $"tag {tag}"; }
            else if (ns != null) { deleted = await cache.ClearNamespaceInAsync(target.Id, ns); what = $"namespace {ns}"; }
            else { deleted = await cache.ClearAllInAsync(target.Id); what = "everything"; }
        }
        catch (ArgumentException e)
        {
            throw new CliCacheApiException(400, "invalid_request", e.Message);
        }
        await AuditAsync(principal, $"{(target.Id == CliCache.MainStore ? "" : target.Id + ": ")}{what} ({deleted})");
        return deleted;
    }

    private async Task<int> ClearRegisteredAsync(string name, CliPrincipal? principal)
    {
        if (name.Length == 0) throw new CliCacheApiException(400, "invalid_request", "registered is text");
        var found = cache.FindRegistered(name) ?? throw new CliCacheApiException(404, "not_found", $"no registered cache {name}");
        if (found.Clear == null) throw new CliCacheApiException(400, "invalid_request", $"the cache {name} cannot be cleared");
        int Entries() => cache.RegisteredStats().FirstOrDefault(r => r.Id == name)?.Entries ?? 0;
        var before = Entries();
        try
        {
            found.Clear();
        }
        catch (Exception e)
        {
            throw new CliCacheApiException(500, "clear_failed", $"clearing {name} failed: {e.Message}");
        }
        var cleared = Math.Max(0, before - Entries());
        await AuditAsync(principal, $"registered {name} (this copy only): {cleared} cleared");
        return cleared;
    }

    private async Task AuditAsync(CliPrincipal? principal, string target)
    {
        try
        {
            if (services.GetService(typeof(IAuditStore)) is not IAuditStore store) return;
            await store.LogAsync(new AuditEntry
            {
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Event = "cache.clear", Username = principal?.UserName ?? "anonymous", UserId = principal?.UserId,
                Actor = principal?.UserName, ActorId = principal?.UserId, Target = target,
            });
        }
        catch
        {
            // an audit that fails never fails the call
        }
    }
}

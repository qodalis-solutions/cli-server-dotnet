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

/// <summary>What <c>GET /cache/entry</c> answers: the value is the JSON text, cut at 4,096 characters.</summary>
public sealed record CliCacheEntryAnswer(string Key, int Bytes, string ExpiresAt, IReadOnlyList<string> Tags, string Value,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Truncated,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Private = null);

/// <summary>What the cache routes and the <c>cache</c> command share (contract section 14). Permission checks are the routes' and the command's.</summary>
public sealed class CliCacheApi(CliCache cache, IServiceProvider services)
{
    public const int ValueLimit = 4096;

    public Task<CliCacheStats> StatsAsync() => cache.StatisticsAsync();

    public async Task<(IReadOnlyList<CliCacheKeyInfo> Items, int Total)> KeysAsync(string? ns, string? q, int page, int size)
    {
        var (items, total) = await cache.KeysAsync(string.IsNullOrWhiteSpace(ns) ? null : ns, q ?? "", page, size);
        return (items, total);
    }

    /// <summary>One entry with its value text (cut at 4,096 characters); throws a 404 <c>not_found</c>.</summary>
    public async Task<CliCacheEntryAnswer> EntryAsync(string? key)
    {
        if (string.IsNullOrEmpty(key) || CliCacheLimitsAndNames.KeyProblem(key) != null) throw new CliCacheApiException(400, "invalid_request", "key is a cache key");
        var entry = await cache.EntryAsync(key) ?? throw new CliCacheApiException(404, "not_found", $"no cache entry {key}");
        // A stored HTTP answer is per caller (a token, a language): its existence and size are shown, never its value (contract 22)
        if (key.StartsWith("http:", StringComparison.Ordinal)) return new CliCacheEntryAnswer(entry.Key, entry.Bytes, entry.ExpiresAt, entry.Tags, "", null, true);
        var cut = entry.Value.Length > ValueLimit;
        return new CliCacheEntryAnswer(entry.Key, entry.Bytes, entry.ExpiresAt, entry.Tags, cut ? entry.Value[..ValueLimit] : entry.Value, cut ? true : null);
    }

    /// <summary>Clears by exactly one of <paramref name="key"/>, <paramref name="tag"/>, <paramref name="ns"/> or <paramref name="all"/>; audited as <c>cache.clear</c>.</summary>
    public async Task<int> ClearAsync(string? key, string? tag, string? ns, bool all, CliPrincipal? principal)
    {
        var given = (key != null ? 1 : 0) + (tag != null ? 1 : 0) + (ns != null ? 1 : 0) + (all ? 1 : 0);
        if (given != 1) throw new CliCacheApiException(400, "invalid_request", "give exactly one of key, tag, namespace or all");
        int deleted;
        string what;
        try
        {
            if (key != null) { deleted = await cache.DeleteAsync(key) ? 1 : 0; what = $"key {key}"; }
            else if (tag != null) { deleted = await cache.DeleteByTagAsync(tag); what = $"tag {tag}"; }
            else if (ns != null) { deleted = await cache.ClearNamespaceAsync(ns); what = $"namespace {ns}"; }
            else { deleted = await cache.ClearAllAsync(); what = "everything"; }
        }
        catch (ArgumentException e)
        {
            throw new CliCacheApiException(400, "invalid_request", e.Message);
        }
        await AuditAsync(principal, $"{what} ({deleted})");
        return deleted;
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

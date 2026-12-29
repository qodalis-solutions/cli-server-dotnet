using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Cache;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>
/// The Plugin store's lists and details kept in the server's cache for 300 seconds (namespace <c>admin</c>, key
/// <c>marketplace:&lt;kind&gt;:&lt;search|details&gt;:&lt;hash&gt;</c>, tag <c>marketplace</c>), one store request at a time for each; <c>?refresh=1</c> asks the store again, at most once
/// every 10 seconds for each list or detail (contract 20.3). Only searches and details are kept: installs ask the store. Without a cache every call asks the store.
/// </summary>
public sealed class StoreListCache(string kind)
{
    public const int Seconds = 300;

    private readonly QdRefreshGate _gate = new();

    /// <summary>The server's cache (its namespace <c>admin</c>); null: nothing is kept.</summary>
    public IQdCache? Cache { get; set; }

    // Names and queries are caller data: only their hash is in the key
    private string Key(string entry, string text) => $"marketplace:{kind}:{entry}:{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text))).Replace('+', '-').Replace('/', '_')[..32]}";

    public async Task<JsonObject> ReadAsync(string entry, string text, Func<Task<JsonObject>> load)
    {
        if (Cache is not { } cache) return await load();
        return await cache.GetOrCreateAsync(Key(entry, text), load, new QdCacheOptions { Ttl = Seconds, Tags = ["marketplace"] });
    }

    /// <summary><c>refresh=1</c>: forgets every kept list (<c>search</c>) or one kept detail (<c>details</c> with its name), unless that entry was refreshed in the last 10 seconds. True when it did.</summary>
    public async Task<bool> RefreshAsync(string entry, string text = "")
    {
        if (Cache is not { } cache || !_gate.Allow($"{kind}:{entry}:{text}")) return false;
        if (entry == "search") await cache.DeleteByPrefixAsync($"marketplace:{kind}:search:");
        else await cache.DeleteAsync(Key(entry, text));
        return true;
    }
}

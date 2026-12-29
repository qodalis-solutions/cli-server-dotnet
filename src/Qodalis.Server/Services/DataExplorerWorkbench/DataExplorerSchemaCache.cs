using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Cache;

namespace Qodalis.Server.Services;

/// <summary>
/// The one place a source's schema is read through: the <c>/schema</c> route, the <c>data schema</c> command and the <c>data_schema</c> MCP tool all
/// call <see cref="SchemaOfAsync"/>. The schema as its callers see it (allowed tables, without dropped columns) is kept in the cache namespace
/// <c>data-explorer</c> (key <c>data-explorer:schema:&lt;source&gt;:&lt;filter hash&gt;</c>, 600 seconds, one introspection at a time per source), a
/// <b>private</b> namespace: the Cache tab and the cache API list its keys and never show a value (the table and column names of a source whose
/// <c>RequiredPermissions</c> the cache routes do not check). <c>refresh</c> reads the source again, at most once every 10 seconds per source. A source that
/// gives no schema is not kept (<c>null</c>). Without a cache the schema is read every time.
/// </summary>
public sealed class DataExplorerSchemaCache : Microsoft.Extensions.Hosting.IHostedService
{
    /// <summary>The cache namespace of the schemas.</summary>
    public const string Namespace = "data-explorer";

    /// <summary>How long a schema is kept, in seconds.</summary>
    public const int TtlSeconds = 600;

    /// <summary>No cache: every read goes to the provider.</summary>
    internal static readonly DataExplorerSchemaCache None = new(null, null);

    private readonly IQdCache? _cache;
    private readonly QdRefreshGate? _refresh;

    /// <summary>Initializes the schema cache.</summary>
    /// <param name="cache">The server's cache (the namespace is declared private here, at start); <c>null</c> reads the source every time.</param>
    /// <param name="refresh">The gate that lets a refresh through once every 10 seconds per source.</param>
    public DataExplorerSchemaCache(IQdCache? cache, QdRefreshGate? refresh)
    {
        _cache = cache?.Namespace(Namespace, new QdCacheNamespaceOptions { Private = true });
        _refresh = refresh;
    }

    /// <summary>
    /// The schema of a source as its callers see it, or <c>null</c> when the provider gives none. Errors of the provider are thrown; a cancelled
    /// <paramref name="cancellationToken"/> stops the wait of this caller, not the read that other callers share.
    /// </summary>
    public async Task<DataExplorerSchemaResult?> SchemaOfAsync(IDataExplorerProvider provider, DataExplorerProviderOptions options, bool refresh, CancellationToken cancellationToken)
    {
        async Task<DataExplorerSchemaResult?> Read(CancellationToken token)
        {
            var schema = await provider.GetSchemaAsync(options, token);
            return schema == null ? null : DataExplorerPolicy.FilterSchema(schema, options);
        }
        if (_cache == null) return await Read(cancellationToken);
        // The key has a hash of what filters the schema: hiding a table changes the key, so a kept schema of the old options is never served
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            System.Text.Json.JsonSerializer.Serialize(new[] { options.AllowedObjects, options.DropColumns })))).Replace('+', '-').Replace('/', '_')[..16];
        var prefix = $"schema:{Uri.EscapeDataString(options.Name)}:";
        if (refresh && (_refresh?.Allow("schema:" + options.Name) ?? true)) await _cache.DeleteByPrefixAsync(prefix);
        // A source that gives no schema (null: unsupported, or a failure) is not kept: the factory throws, so nothing is stored
        try
        {
            return await _cache.GetOrCreateAsync(prefix + hash, async () => await Read(CancellationToken.None) ?? throw new NoSchema(), new QdCacheOptions { Ttl = TtlSeconds }, cancellationToken);
        }
        catch (NoSchema)
        {
            return null;
        }
    }

    private sealed class NoSchema : Exception;

    /// <summary>Drops every kept schema of a source (it was changed or removed).</summary>
    public async Task DropAsync(string source)
    {
        if (_cache == null) return;
        try { await _cache.DeleteByPrefixAsync($"schema:{Uri.EscapeDataString(source)}:"); }
        catch (Exception) { /* a stale schema expires with its time to live */ }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

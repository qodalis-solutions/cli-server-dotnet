using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Expressions;

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>
/// The <c>cache: { key, ttlSeconds }</c> option of <c>action.http</c> (GET) and <c>action.command</c> (contract 35.6): a hit skips the call and answers the stored output with
/// <c>cached: true</c>; a success of at most 256 KB is stored under the key and the flow's tag. A debug run reads but never stores. A cache that fails never fails the step.
/// </summary>
public static class FlowStepCache
{
    /// <summary>The cache namespace of step results.</summary>
    public const string Namespace = "flows.steps";

    /// <summary>A result whose JSON is larger than this (256 KB) is never stored.</summary>
    public const int MaxBytes = 256 * 1024;

    public const int MaxTtlSeconds = 86_400;

    // Counted as Node's JSON.stringify writes it: non-ASCII text is not escaped
    private static readonly JsonSerializerOptions Measure = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The entry key inside the namespace: <c>&lt;flowId&gt;:&lt;nodeId&gt;:&lt;sha256 hex of the rendered key as UTF-8&gt;</c>.</summary>
    public static string EntryKey(string flowId, string nodeId, string key) =>
        $"{flowId}:{nodeId}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()}";

    /// <summary>The tag of every entry of a flow; publishing, disabling or deleting the flow deletes it.</summary>
    public static string Tag(string flowId) => $"flow:{flowId}";

    /// <summary>Wraps an executor with the <c>cache</c> option. <paramref name="cache"/> is the view of <see cref="Namespace"/>; null (no cache service): the step just runs.</summary>
    public static Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Wrap(Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> execute, Func<ICliCache?> cache) => async (ctx, ct) =>
    {
        if (ctx.Config["cache"] is not JsonObject spec || cache() is not { } store) return await execute(ctx, ct);
        var key = FlowExpression.IsString(spec["key"], out var text) ? text : null;
        var ttl = FlowExpression.IsNumber(spec["ttlSeconds"], out var seconds) && seconds >= 1 && seconds == Math.Floor(seconds) ? (int)Math.Min(seconds, MaxTtlSeconds) : (int?)null;
        if (key == null || ttl == null) return await execute(ctx, ct);
        var entryKey = EntryKey(ctx.Flow.Id, ctx.NodeId, key);
        try
        {
            var hit = await store.GetAsync<JsonNode>(entryKey, ct);
            if (hit.Found && hit.Value != null)
            {
                var stored = hit.Value;
                if (stored is JsonObject obj) obj["cached"] = true;
                else stored = new JsonObject { ["value"] = stored, ["cached"] = true };
                return FlowStepResult.Next("out", stored);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ctx.Logger?.Log("warn", $"flows: reading the step cache failed: {ex.Message}");
        }
        var result = await execute(ctx, ct);
        if (!ctx.Debug && result is FlowStepNext { Port: "out", Output: { } output } && Encoding.UTF8.GetByteCount(output.ToJsonString(Measure)) <= MaxBytes)
        {
            try
            {
                await store.SetAsync(entryKey, output, new CliCacheOptions { Ttl = ttl, Tags = [Tag(ctx.Flow.Id)] }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ctx.Logger?.Log("warn", $"flows: storing a step result in the cache failed: {ex.Message}");
            }
        }
        return result;
    };
}

/// <summary><c>cache.invalidate</c>: deletes entries of a cache namespace by tag and by key (tags and keys are those of the namespace).</summary>
public static class FlowCacheInvalidateStep
{
    /// <summary>At most this many tags and this many keys in one step.</summary>
    public const int Max = 50;

    /// <summary>The namespaces a flow may invalidate: <c>flows.steps</c> and those of the option.</summary>
    public static IReadOnlyList<string> Allowed(IEnumerable<string> options) => [FlowStepCache.Namespace, .. options.Where(n => n != FlowStepCache.Namespace)];

    private static List<string> Strings(JsonNode? node) => node is JsonArray a ? [.. a.Select(x => FlowExpression.IsString(x, out var s) && s.Length > 0 ? s : null).OfType<string>()] : [];

    /// <param name="cache">The server's cache as plugins get it; null: the step is unavailable.</param>
    /// <param name="namespaces">The plugin option <c>cacheNamespaces</c>.</param>
    public static Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Create(Func<ICliCache?> cache, Func<IReadOnlyList<string>> namespaces) => async (ctx, ct) =>
    {
        var ns = FlowExpression.IsString(ctx.Config["namespace"], out var text) ? text : "";
        // Checked again here: the definition may predate a change of the option
        var allowed = Allowed(namespaces());
        if (!allowed.Contains(ns)) throw new FlowStepException("namespace_not_allowed", $"a flow may invalidate only {string.Join(", ", allowed)}, not {ns}");
        var tags = Strings(ctx.Config["tags"]);
        var keys = Strings(ctx.Config["keys"]);
        if (tags.Count > Max || keys.Count > Max) throw new FlowStepException("config_error", $"at most {Max} tags and {Max} keys");
        if (tags.Count == 0 && keys.Count == 0) throw new FlowStepException("config_error", "give tags or keys");
        if (cache() is not { } root) throw new FlowStepException("step_unavailable", "the server has no cache service");
        var deleted = 0;
        try
        {
            var view = root.Namespace(ns);
            foreach (var tag in tags) deleted += await view.DeleteByTagAsync(tag, ct);
            foreach (var key in keys) if (await view.DeleteAsync(key, ct)) deleted++;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new FlowStepException("cache_error", ex.Message);
        }
        return FlowStepResult.Next("out", new JsonObject { ["namespace"] = ns, ["deleted"] = deleted });
    };
}

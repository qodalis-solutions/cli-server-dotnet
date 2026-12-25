using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Expressions;

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>
/// <c>trigger.webhook</c> (contract section 7d): <c>POST /api/qcli/flows/hooks/&lt;token&gt;</c> starts the flow that owns the token. The token (32 random bytes as hex) is
/// the only credential; a <c>secret</c> in the trigger asks for <c>X-Signature: sha256=&lt;hmac of the body&gt;</c> as well.
/// </summary>
public sealed partial class FlowWebhooks
{
    /// <summary>Public, so outside the versioned API (the server does not let a plugin open a public prefix under <c>/api/v1/qcli</c>, as the messaging and reports files do).</summary>
    public const string Prefix = "/api/qcli/flows/hooks";

    public const int MaxBodyBytes = 256 * 1024;
    public const int CallsPerMinute = 60;

    private static readonly HashSet<string> DroppedHeaders = new(["authorization", "cookie"], StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"^\{\{\s*secrets\.([A-Za-z0-9_]+)\s*\}\}$", RegexOptions.CultureInvariant)]
    private static partial Regex SecretRef();

    private readonly IFlowsStore _store;
    private readonly TimeProvider _time;
    private readonly FlowSecretResolver? _secrets;
    private readonly Action? _wake;
    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, (long Minute, int Count)> _calls = new(StringComparer.Ordinal);

    public FlowWebhooks(IFlowsStore store, TimeProvider? time = null, FlowSecretResolver? secrets = null, Action? wake = null, ILogger? logger = null)
    {
        _store = store;
        _time = time ?? TimeProvider.System;
        _secrets = secrets;
        _wake = wake;
        _logger = logger;
    }

    private string Now() => FlowTime.Iso(_time.GetUtcNow());

    /// <summary>The flow's token: made on first use, so a flow without a webhook trigger never gets one.</summary>
    public async Task<string> TokenOfAsync(string flowId, CancellationToken ct = default) => await _store.HookOfFlowAsync(flowId, ct) ?? await RotateAsync(flowId, ct);

    /// <summary>A new token (the old one stops working).</summary>
    public async Task<string> RotateAsync(string flowId, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            if (await _store.SetHookAsync(flowId, token, Now(), ct)) return token;
        }
        throw new FlowsException(500, "token_failed", "a webhook token could not be made");
    }

    /// <summary>The minute the map was last swept of expired entries.</summary>
    private long _sweptMinute;

    /// <summary>How many tokens the rate limit holds an entry for (tests read it).</summary>
    internal int RateEntries
    {
        get
        {
            lock (_gate) return _calls.Count;
        }
    }

    /// <summary>At most <see cref="CallsPerMinute"/> calls a minute per token (in this process). Called for known tokens only, and the map is swept of expired entries once a minute.</summary>
    private bool Limited(string token)
    {
        var minute = _time.GetUtcNow().ToUnixTimeMilliseconds() / 60_000;
        lock (_gate)
        {
            if (_sweptMinute != minute)
            {
                _sweptMinute = minute;
                foreach (var key in _calls.Where(c => c.Value.Minute != minute).Select(c => c.Key).ToList()) _calls.Remove(key);
            }
            if (!_calls.TryGetValue(token, out var entry) || entry.Minute != minute)
            {
                _calls[token] = (minute, 1);
                return false;
            }
            _calls[token] = (minute, entry.Count + 1);
            return entry.Count + 1 > CallsPerMinute;
        }
    }

    private static (int Status, JsonObject Body) Answer(int status, string error, string message) => (status, new JsonObject { ["error"] = error, ["message"] = message });

    /// <summary>
    /// Handles one call: the HTTP status and body. <paramref name="raw"/> holds the body's bytes (at most <see cref="MaxBodyBytes"/> + 1 of them are read); a body that is not
    /// JSON is 400 <c>invalid_json</c>, an empty one is <c>{}</c>.
    /// </summary>
    public Task<(int Status, JsonObject Body)> ReceiveAsync(string token, IReadOnlyDictionary<string, string> headers, byte[] raw, CancellationToken ct = default) =>
        ReceiveAsync(token, headers, _ => Task.FromResult(raw), ct);

    /// <summary>
    /// As above, but the body is read (by <paramref name="readBody"/>, at most <see cref="MaxBodyBytes"/> + 1 bytes) only after the token and the flow checks passed. An unknown token
    /// answers 404 without a rate-limit entry and without the body being read.
    /// </summary>
    public async Task<(int Status, JsonObject Body)> ReceiveAsync(string token, IReadOnlyDictionary<string, string> headers, Func<CancellationToken, Task<byte[]>> readBody, CancellationToken ct = default)
    {
        var notFound = Answer(404, "not_found", "webhook not found");
        if (!TokenPattern().IsMatch(token)) return notFound;
        var flowId = await _store.FlowOfHookAsync(token, ct);
        if (flowId == null) return notFound;
        if (Limited(token)) return Answer(429, "rate_limited", $"at most {CallsPerMinute} calls a minute");
        var flow = await _store.GetFlowAsync(flowId, ct);
        if (flow == null || !flow.Enabled || flow.PublishedVersion == null || flow.Trigger.Type != "trigger.webhook") return notFound;
        var raw = await readBody(ct);
        if (raw.Length > MaxBodyBytes) return Answer(413, "too_large", $"the body is at most {MaxBodyBytes / 1024} KB");

        var version = await _store.GetVersionAsync(flow.Id, flow.PublishedVersion.Value, ct);
        var triggerNode = (version?.Definition["nodes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(n => FlowModel.Text(n, "id") == FlowModel.TriggerNodeId);
        var secret = SecretOf((triggerNode?["config"] as JsonObject)?["secret"], flow.Name);
        if (secret != null)
        {
            var given = headers.TryGetValue("x-signature", out var sig) ? sig : "";
            var expected = $"sha256={Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), raw)).ToLowerInvariant()}";
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected)))
                return Answer(401, "bad_signature", "X-Signature does not match the body");
        }

        JsonNode data;
        try
        {
            data = raw.Length == 0 || raw.All(b => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') ? new JsonObject() : FlowExpression.WholeNumbers(JsonNode.Parse(raw))!;
        }
        catch (Exception e) when (e is JsonException or ArgumentNullException)
        {
            return Answer(400, "invalid_json", "the body is not JSON");
        }

        var counts = (await _store.RunCountsAsync([flow.Id], ct)).GetValueOrDefault(flow.Id) ?? new FlowRunCounts(0, 0);
        var limits = flow.Limits;
        if ((limits.Overlap == "skip" && counts.Queued + counts.Active >= limits.MaxConcurrentRuns) || counts.Queued >= limits.MaxQueued)
            return Answer(429, "flow_busy", "the flow has too many runs queued or running");

        var lower = new JsonObject();
        foreach (var (name, value) in headers) if (!DroppedHeaders.Contains(name)) lower[name.ToLowerInvariant()] = value;
        var state = FlowRunRecord.EmptyState();
        state["tokens"] = new JsonArray(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["nodeId"] = FlowModel.TriggerNodeId, ["visit"] = 1, ["attempt"] = 1 });
        var run = new FlowRunRecord
        {
            Id = Guid.NewGuid().ToString(), FlowId = flow.Id, FlowName = flow.Name, FlowVersion = flow.PublishedVersion.Value, Status = FlowRunStatuses.Queued, CorrelationId = Guid.NewGuid().ToString(),
            Hops = 0, CreatedAt = Now(), Trigger = new JsonObject { ["kind"] = "webhook", ["data"] = data.DeepClone(), ["headers"] = lower, ["input"] = data.DeepClone() }, Input = data.DeepClone(), State = state,
        };
        await _store.InsertRunAsync(run, ct);
        _wake?.Invoke();
        return (202, new JsonObject { ["runId"] = run.Id });
    }

    /// <summary>The signature secret: written out, or <c>{{ secrets.NAME }}</c> (a secret of the server).</summary>
    private string? SecretOf(JsonNode? value, string flowName)
    {
        if (!FlowExpression.IsString(value, out var text) || text.Length == 0) return null;
        var reference = SecretRef().Match(text.Trim());
        var resolved = reference.Success ? _secrets?.Invoke(reference.Groups[1].Value) : null;
        if (string.IsNullOrEmpty(resolved))
        {
            // A secret that is missing, or written out as a literal (a definition older than that rule), makes the webhook unusable: nothing for the caller, the name in the log
            _logger?.LogWarning("flows: the webhook of flow {Flow} is not configured: {Why}", flowName, reference.Success ? $"the secret {reference.Groups[1].Value} is not set" : "its secret is not a reference {{ secrets.NAME }}");
            throw new FlowsException(503, "not_configured", "the webhook is not configured");
        }
        return resolved;
    }

    internal void LogFailure(Exception ex) => _logger?.LogWarning("flows: a webhook call failed: {Message}", ex.Message);
}

/// <summary>
/// Keeps MVC from reading a form-typed body (<c>application/x-www-form-urlencoded</c>, <c>multipart/form-data</c>) while it builds the value providers: that would use up the
/// request body before the hook reads its raw bytes, and the signature (an HMAC of the raw bytes, whatever the content type) could never match.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class RawBodyAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        foreach (var factory in context.ValueProviderFactories.Where(f => f is FormValueProviderFactory or FormFileValueProviderFactory or JQueryFormValueProviderFactory).ToList()) context.ValueProviderFactories.Remove(factory);
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}

/// <summary><c>POST /api/qcli/flows/hooks/{token}</c>: public (the token is the credential, a <c>secret</c> adds a signature of the body).</summary>
[ApiController]
[Route(FlowWebhooks.Prefix)]
[FlowsJson]
[RawBody]
public sealed class FlowsHooksController(FlowWebhooks hooks) : ControllerBase
{
    [HttpPost("{token}")]
    public async Task<IActionResult> Receive(string token, CancellationToken ct)
    {
        try
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, values) in Request.Headers) headers[name.ToLowerInvariant()] = string.Join(", ", values.ToArray());
            var (status, body) = await hooks.ReceiveAsync(token, headers, ReadBodyAsync, ct);
            return new ContentResult { Content = body.ToJsonString(), ContentType = "application/json", StatusCode = status };
        }
        catch (FlowsException ex)
        {
            return new ContentResult { Content = ex.ToBody().ToJsonString(), ContentType = "application/json", StatusCode = ex.Status };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            hooks.LogFailure(ex);
            return new ContentResult { Content = new JsonObject { ["error"] = "internal_error", ["message"] = "the webhook failed" }.ToJsonString(), ContentType = "application/json", StatusCode = 500 };
        }
    }

    /// <summary>The body's bytes, at most one more than the limit: enough to know it is too large.</summary>
    private async Task<byte[]> ReadBodyAsync(CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while (buffer.Length <= FlowWebhooks.MaxBodyBytes && (read = await Request.Body.ReadAsync(chunk, ct)) > 0) buffer.Write(chunk, 0, read);
        return buffer.ToArray();
    }

    /// <summary>Anything else under the prefix.</summary>
    [Route("{**rest}")]
    [AcceptVerbs("GET", "PUT", "DELETE", "PATCH")]
    public IActionResult NotFoundFallback() => StatusCode(404, new { error = "not_found", message = "webhook not found" });
}

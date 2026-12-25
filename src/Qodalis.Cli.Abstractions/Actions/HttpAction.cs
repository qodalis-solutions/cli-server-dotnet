using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Http;

namespace Qodalis.Cli.Abstractions.Actions;

/// <summary>The input of <see cref="HttpAction"/>.</summary>
public sealed class HttpActionInput
{
    /// <summary>Default <c>GET</c>.</summary>
    public string? Method { get; init; }

    /// <summary>An http or https URL.</summary>
    public required string Url { get; init; }

    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>
    /// <c>null</c> (also a JSON null) sends no body; a JSON string is sent as is; any other value as JSON with
    /// <c>Content-Type: application/json</c> unless <see cref="Headers"/> set one.
    /// </summary>
    public JsonNode? Body { get; init; }

    /// <summary>Status codes or classes, as strings or numbers (<c>"2xx"</c>, <c>404</c>); default <c>["2xx"]</c>.</summary>
    public IReadOnlyList<object>? ExpectStatus { get; init; }

    /// <summary>When not empty the host must match: exact, or <c>*.example.com</c> for its sub-domains (not <c>example.com</c> itself).</summary>
    public IReadOnlyList<string>? AllowedHosts { get; init; }

    /// <summary>Sent as the header <c>Idempotency-Key</c>.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>Default 30000.</summary>
    public int TimeoutMs { get; init; } = HttpAction.DefaultTimeoutMs;
}

/// <summary>What <see cref="HttpAction"/> answers.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Headers">The answer's headers, lower-case names (repeated ones joined with <c>, </c>).</param>
/// <param name="Body">Parsed JSON for a JSON answer that parses, else the text (a JSON string).</param>
/// <param name="Truncated">True when the answer was longer than <see cref="HttpAction.MaxBodyBytes"/> (the body is what was read).</param>
public sealed record HttpActionResult(int Status, IReadOnlyDictionary<string, string> Headers, JsonNode? Body, bool Truncated = false);

/// <summary>What <see cref="HttpAction"/> sends the request through; tests reach a local server with it.</summary>
public sealed class HttpActionDeps
{
    /// <summary>Sends the requests (not disposed). Default: a guarded handler (<see cref="CliGuardedHttp.CreateHandler"/>).</summary>
    public HttpMessageHandler? Handler { get; init; }

    /// <summary>With the default handler: also connect to loopback, private and other special addresses.</summary>
    public bool AllowPrivate { get; init; }

    /// <summary>With the default handler: resolves host names (default DNS).</summary>
    public CliHostResolver? Resolver { get; init; }
}

/// <summary>
/// The shared HTTP action: one call through the SSRF-guarded client, http and https only, every resolved address checked, no
/// redirects (a 3xx is the answer), at most <see cref="MaxBodyBytes"/> of the answer read. Errors are
/// <see cref="CliActionException"/>: <c>http_blocked</c> (scheme, address or host refused), <c>http_status</c> (a status outside
/// <see cref="HttpActionInput.ExpectStatus"/>; the answer is the error's <c>Output</c>) and <c>http_error</c> (network failure or timeout).
/// </summary>
public static class HttpAction
{
    /// <summary>The most answer bytes read; a longer body is cut and marked truncated (256 KB).</summary>
    public const int MaxBodyBytes = 256 * 1024;

    /// <summary>The default time limit.</summary>
    public const int DefaultTimeoutMs = 30_000;

    /// <summary>True when <paramref name="host"/> is allowed by one entry of <paramref name="allowed"/>: exact (ignoring case) or <c>*.suffix</c> for sub-domains.</summary>
    public static bool HostAllowed(string host, IEnumerable<string> allowed)
    {
        var h = host.ToLowerInvariant().TrimStart('[').TrimEnd(']');
        return allowed.Any(entry =>
        {
            var e = (entry ?? "").Trim().ToLowerInvariant();
            return e.StartsWith("*.", StringComparison.Ordinal)
                ? h.EndsWith(e[1..], StringComparison.Ordinal) && h.Length > e.Length - 1
                : h == e;
        });
    }

    private static bool StatusExpected(int status, IEnumerable<object> expected) => expected.Any(item =>
    {
        var text = (item is JsonValue value ? value.ToString() : Convert.ToString(item, System.Globalization.CultureInfo.InvariantCulture) ?? "").Trim().ToLowerInvariant();
        return text.Length == 3 && text[0] is >= '1' and <= '5' && text.EndsWith("xx", StringComparison.Ordinal)
            ? status / 100 == text[0] - '0'
            : text == status.ToString(System.Globalization.CultureInfo.InvariantCulture);
    });

    /// <summary>Makes the call of <paramref name="input"/>.</summary>
    /// <exception cref="CliActionException">See the type's remarks.</exception>
    public static async Task<HttpActionResult> RunAsync(HttpActionDeps deps, HttpActionInput input, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(input.Url, UriKind.Absolute, out var url)) throw new CliActionException("http_blocked", "the URL is not valid");
        if (url.Scheme is not ("http" or "https")) throw new CliActionException("http_blocked", "the URL must be http or https");
        if (input.AllowedHosts is { Count: > 0 } allowed && !HostAllowed(url.DnsSafeHost, allowed))
            throw new CliActionException("http_blocked", $"the host {url.DnsSafeHost} is not allowed");
        if (deps.Handler == null && !deps.AllowPrivate && IPAddress.TryParse(url.DnsSafeHost, out var literal) && !Qodalis.Cli.Security.CliAddressGuard.IsPublicAddress(literal))
            throw new CliActionException("http_blocked", CliGuardedHttp.RefusedMessage);

        using var request = new HttpRequestMessage(new HttpMethod((input.Method ?? "GET").ToUpperInvariant()), url);
        var headers = new Dictionary<string, string>(input.Headers ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        byte[]? body = null;
        if (input.Body is JsonValue text && text.TryGetValue<string>(out var raw)) body = Encoding.UTF8.GetBytes(raw);
        else if (input.Body != null)
        {
            body = Encoding.UTF8.GetBytes(input.Body.ToJsonString());
            if (!headers.ContainsKey("Content-Type")) headers["Content-Type"] = "application/json";
        }
        if (!string.IsNullOrEmpty(input.IdempotencyKey)) headers["Idempotency-Key"] = input.IdempotencyKey;
        if (body != null) request.Content = new ByteArrayContent(body);
        foreach (var (name, value) in headers)
        {
            if (!request.Headers.TryAddWithoutValidation(name, value)) request.Content?.Headers.TryAddWithoutValidation(name, value);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(1, input.TimeoutMs)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using var client = deps.Handler != null
            ? new HttpClient(deps.Handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan }
            : new HttpClient(CliGuardedHttp.CreateHandler(deps.Resolver, deps.AllowPrivate), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

        HttpActionResult result;
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            var answerHeaders = new Dictionary<string, string>();
            foreach (var header in response.Headers.Concat(response.Content.Headers))
                answerHeaders[header.Key.ToLowerInvariant()] = string.Join(", ", header.Value);
            var (content, truncated) = await ReadBodyAsync(response, linked.Token);
            JsonNode? parsed = JsonValue.Create(content);
            if (!truncated && answerHeaders.TryGetValue("content-type", out var contentType) && contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    parsed = Qodalis.Cli.Expressions.FlowExpression.WholeNumbers(JsonNode.Parse(content));
                }
                catch (JsonException)
                {
                    parsed = JsonValue.Create(content);
                }
            }
            result = new HttpActionResult((int)response.StatusCode, answerHeaders, parsed, truncated);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            if (ex is CliHostBlockedException blocked || ex.InnerException is CliHostBlockedException) throw new CliActionException("http_blocked", (ex.InnerException ?? ex).Message);
            if (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested) throw new CliActionException("http_error", "the request timed out");
            if (cancellationToken.IsCancellationRequested) throw new CliActionException("http_error", "the request was cancelled");
            throw new CliActionException("http_error", string.IsNullOrEmpty(ex.Message) ? "the request failed" : ex.Message);
        }

        if (!StatusExpected(result.Status, input.ExpectStatus is { Count: > 0 } ? input.ExpectStatus : ["2xx"]))
            throw new CliActionException("http_status", $"HTTP {result.Status}", result);
        return result;
    }

    /// <summary>Reads at most <see cref="MaxBodyBytes"/> of the body; one more byte available marks it truncated.</summary>
    private static async Task<(string Text, bool Truncated)> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[MaxBodyBytes + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
            if (n == 0) break;
            read += n;
        }
        var truncated = read > MaxBodyBytes;
        return (Encoding.UTF8.GetString(buffer, 0, Math.Min(read, MaxBodyBytes)), truncated);
    }
}

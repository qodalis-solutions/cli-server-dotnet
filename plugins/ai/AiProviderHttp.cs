using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Text;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>
/// The timing of the HTTP calls of a model provider. The defaults are those of Node's <c>fetch</c> (undici): 10 s to connect, 300 s for the response headers, 300 s of silence between two
/// chunks of a body, and no total time for a streamed answer. A model listing is bounded as a whole at 15 s.
/// </summary>
public sealed class AiHttpOptions
{
    /// <summary>The handler that makes the calls (tests give a fake one; it is never disposed). Default: a <see cref="SocketsHttpHandler"/>.</summary>
    public HttpMessageHandler? Handler { get; init; }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan HeadersTimeout { get; init; } = TimeSpan.FromSeconds(300);
    public TimeSpan BodyIdleTimeout { get; init; } = TimeSpan.FromSeconds(300);

    /// <summary>The whole of a short call (a model listing): sending, the headers and the body.</summary>
    public TimeSpan ListingTimeout { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>
/// A call that failed below HTTP (nothing was answered, a connection broke, a wait ran out, the URL was not usable). It carries a short code (<c>ECONNREFUSED</c>, <c>ENOTFOUND</c>, <c>ETIMEDOUT</c>, the name of the
/// failure's class) and never the text of the failure: that text may name the URL, a key or a credential.
/// </summary>
public sealed class AiTransportException(string code) : Exception($"network failure ({code})")
{
    public string Code { get; } = code;
}

/// <summary>The answer of <see cref="AiHttp.RequestAsync"/>: the status, the headers (lower-case names, the first value) and the text of the body.</summary>
public sealed record AiHttpAnswer(int Status, IReadOnlyDictionary<string, string> Headers, string Body);

/// <summary>
/// The HTTP plumbing the model-provider plugins share. A stop (the cancellation token) ends every wait at once, also while waiting for the headers or for the next chunk, even when the handler or the stream
/// does not look at the token, and a response that arrives after the stop is disposed. Every failure below HTTP is an <see cref="AiTransportException"/> (a code, never the text of the framework's error), so a URL,
/// a query or a key is never in a message. No client-wide timeout: <see cref="HttpClient.Timeout"/> is infinite and the three phases are bounded here.
/// </summary>
public sealed class AiHttp : IDisposable
{
    private readonly HttpClient _client;

    public AiHttp(AiHttpOptions? options = null)
    {
        Options = options ?? new AiHttpOptions();
        _client = Options.Handler is { } handler
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient(new SocketsHttpHandler
            {
                ConnectTimeout = Options.ConnectTimeout,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            });
        // HttpClient's default total timeout of 100 s would cut a long stream
        _client.Timeout = Timeout.InfiniteTimeSpan;
    }

    public AiHttpOptions Options { get; }

    internal HttpClient Client => _client;

    public void Dispose() => _client.Dispose();

    /// <summary>
    /// Sends a request and gives the response once its headers are in (the body is still to be read; the caller disposes the response). Throws <see cref="OperationCanceledException"/> for a stop and
    /// <see cref="AiTransportException"/> for everything else that goes wrong before the headers (including the headers wait running out).
    /// </summary>
    public Task<HttpResponseMessage> OpenAsync(HttpMethod method, string url, IReadOnlyDictionary<string, string> headers, string? body, CancellationToken cancellationToken) =>
        SendAsync(method, url, headers, body, Options.HeadersTimeout, cancellationToken, cancellationToken);

    /// <summary>
    /// A short call read whole (a model listing, a model's description): the answer, all within <paramref name="total"/> (default <see cref="AiHttpOptions.ListingTimeout"/>). A body that fails or runs out of
    /// time is an empty text, as Node's <c>response.text().catch(() =&gt; '')</c>.
    /// </summary>
    public async Task<AiHttpAnswer> RequestAsync(HttpMethod method, string url, IReadOnlyDictionary<string, string> headers, string? body, CancellationToken cancellationToken, TimeSpan? total = null)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(total ?? Options.ListingTimeout);
        using var response = await SendAsync(method, url, headers, body, Options.HeadersTimeout, bound.Token, cancellationToken);
        var text = await ReadTextAsync(response, bound.Token, cancellationToken);
        var answerHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in response.Headers) answerHeaders[h.Key.ToLowerInvariant()] = h.Value.FirstOrDefault() ?? "";
        foreach (var h in response.Content.Headers) answerHeaders[h.Key.ToLowerInvariant()] = h.Value.FirstOrDefault() ?? "";
        return new AiHttpAnswer((int)response.StatusCode, answerHeaders, text);
    }

    /// <summary>The text of a response body (the part that arrived when it fails, none at all after a stop). The response stays the caller's.</summary>
    public Task<string> ReadTextAsync(HttpResponseMessage response, CancellationToken cancellationToken) => ReadTextAsync(response, cancellationToken, cancellationToken);

    private async Task<string> ReadTextAsync(HttpResponseMessage response, CancellationToken bound, CancellationToken user)
    {
        try
        {
            var stream = await ContentStreamAsync(response, bound, user);
            var decoder = Encoding.UTF8.GetDecoder();
            var bytes = new byte[8192];
            var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            var text = new StringBuilder();
            for (;;)
            {
                var n = await ReadChunkAsync(stream, bytes, bound, user);
                if (n == 0) break;
                text.Append(chars, 0, decoder.GetChars(bytes, 0, n, chars, 0, flush: false));
            }
            text.Append(chars, 0, decoder.GetChars(bytes, 0, 0, chars, 0, flush: true));
            return text.ToString();
        }
        catch (AiTransportException)
        {
            return "";
        }
        catch (OperationCanceledException) when (!user.IsCancellationRequested)
        {
            return "";
        }
    }

    /// <summary>
    /// The lines of a response body as received: split on line feeds (a carriage return before one is dropped), a multi-byte character cut between chunks kept whole. The body is read as it arrives, never buffered
    /// whole. Silence longer than <see cref="AiHttpOptions.BodyIdleTimeout"/> is an <see cref="AiTransportException"/>; a stop throws <see cref="OperationCanceledException"/> at once. The response stays the caller's
    /// to dispose (also when it leaves the lines early).
    /// </summary>
    public async IAsyncEnumerable<string> ReadLinesAsync(HttpResponseMessage response, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var stream = await ContentStreamAsync(response, cancellationToken, cancellationToken);
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[8192];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        var pending = "";
        for (;;)
        {
            var n = await ReadChunkAsync(stream, bytes, cancellationToken, cancellationToken);
            if (n == 0) break;
            pending += new string(chars, 0, decoder.GetChars(bytes, 0, n, chars, 0, flush: false));
            int at;
            while ((at = pending.IndexOf('\n')) >= 0)
            {
                var line = pending[..at];
                pending = pending[(at + 1)..];
                yield return line.EndsWith('\r') ? line[..^1] : line;
            }
        }
        pending += new string(chars, 0, decoder.GetChars(bytes, 0, 0, chars, 0, flush: true));
        if (pending.Length > 0) yield return pending.EndsWith('\r') ? pending[..^1] : pending;
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, IReadOnlyDictionary<string, string> headers, string? body, TimeSpan headersTimeout, CancellationToken bound, CancellationToken user)
    {
        user.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) throw new AiTransportException("ERR_INVALID_URL");
        HttpRequestMessage request;
        try
        {
            request = new HttpRequestMessage(method, uri);
            foreach (var (name, value) in headers)
            {
                if (!name.Equals("content-type", StringComparison.OrdinalIgnoreCase)) request.Headers.TryAddWithoutValidation(name, value);
            }
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new AiTransportException(FailureCode(e));
        }
        using (request)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(bound);
            wait.CancelAfter(headersTimeout);
            Task<HttpResponseMessage> send;
            try
            {
                send = _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, wait.Token);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new AiTransportException(FailureCode(e));
            }
            HttpResponseMessage response;
            try
            {
                response = await send.WaitAsync(wait.Token);
            }
            catch (OperationCanceledException)
            {
                // the call may still finish, and nobody would read its response
                Abandon(send);
                if (user.IsCancellationRequested) throw new OperationCanceledException(user);
                throw new AiTransportException("ETIMEDOUT");
            }
            catch (Exception e)
            {
                throw new AiTransportException(FailureCode(e));
            }
            if (user.IsCancellationRequested)
            {
                response.Dispose();
                throw new OperationCanceledException(user);
            }
            return response;
        }
    }

    private static async Task<Stream> ContentStreamAsync(HttpResponseMessage response, CancellationToken bound, CancellationToken user)
    {
        var open = response.Content.ReadAsStreamAsync(bound);
        try
        {
            return await open.WaitAsync(bound);
        }
        catch (OperationCanceledException)
        {
            Observe(open);
            if (user.IsCancellationRequested) throw new OperationCanceledException(user);
            throw new AiTransportException("ETIMEDOUT");
        }
        catch (Exception e)
        {
            throw new AiTransportException(FailureCode(e));
        }
    }

    /// <summary>One read of a body, bounded by the silence limit and by the stop (which wins even when the stream ignores its token).</summary>
    private async Task<int> ReadChunkAsync(Stream stream, byte[] buffer, CancellationToken bound, CancellationToken user)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(bound);
        wait.CancelAfter(Options.BodyIdleTimeout);
        Task<int>? read = null;
        try
        {
            read = stream.ReadAsync(buffer.AsMemory(), wait.Token).AsTask();
            return await read.WaitAsync(wait.Token);
        }
        catch (OperationCanceledException)
        {
            if (read is not null) Observe(read);
            if (user.IsCancellationRequested) throw new OperationCanceledException(user);
            throw new AiTransportException("ETIMEDOUT");
        }
        catch (Exception e) when (e is not AiTransportException)
        {
            throw new AiTransportException(FailureCode(e));
        }
    }

    private static void Abandon(Task<HttpResponseMessage> send) =>
        _ = send.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) t.Result.Dispose();
            else _ = t.Exception;
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private static void Observe(Task task) => _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The system's name for why a call failed (<c>ECONNREFUSED</c>, <c>ENOTFOUND</c>, <c>ETIMEDOUT</c>...), else the name of the failure's class; never the failure's text, which may carry the address or a credential.
    /// </summary>
    public static string FailureCode(Exception error)
    {
        for (var e = error; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case SocketException s:
                    switch (s.SocketErrorCode)
                    {
                        case SocketError.ConnectionRefused: return "ECONNREFUSED";
                        case SocketError.HostNotFound:
                        case SocketError.NoData: return "ENOTFOUND";
                        case SocketError.TryAgain: return "EAI_AGAIN";
                        case SocketError.TimedOut: return "ETIMEDOUT";
                        case SocketError.ConnectionReset: return "ECONNRESET";
                        case SocketError.ConnectionAborted: return "ECONNABORTED";
                        case SocketError.NetworkUnreachable: return "ENETUNREACH";
                        case SocketError.HostUnreachable: return "EHOSTUNREACH";
                    }
                    break;
                case AuthenticationException: return "ERR_TLS";
                case TimeoutException: return "ETIMEDOUT";
            }
        }
        if (error is HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } http) return http.HttpRequestError.ToString();
        return error.GetType().Name;
    }

    /// <summary>The origin of a URL (<c>https://host</c>, the port only when it is not the default): no user info, path, query or fragment. Null for text that is not an http(s) URL.</summary>
    public static string? OriginOf(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return null;
        return $"{uri.Scheme}://{uri.Host}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}";
    }
}

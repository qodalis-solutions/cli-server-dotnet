using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Plugin.Docker;

// A small client of the Docker Engine API over plain HTTP, as cli-server-node's engine.ts: unix sockets, TCP and TLS.
// It speaks the unversioned paths (the engine uses its own latest API), buffers answers with a timeout, streams the
// long ones (logs, pulls, events, exec) and hijacks the connection for an interactive exec. A hand-rolled client over
// SocketsHttpHandler (its ConnectCallback opens the unix socket or the TLS connection) instead of Docker.DotNet: the
// service works on the engine's raw JSON and the fixtures are raw JSON too.

/// <summary>An error with the HTTP status a route answers with; <see cref="IsConnection"/> when the host could not be reached (502).</summary>
public class DockerEngineException(int status, string message, bool isConnection = false) : Exception(message)
{
    /// <summary>What the audit log records instead of the message (a message that can quote values).</summary>
    public string? AuditText { get; init; }

    public int Status { get; } = status;

    /// <summary>The engine was not reached (connection refused, timeout, TLS failure), as opposed to its own refusal.</summary>
    public bool IsConnection { get; } = isConnection;
}

/// <summary>How a docker CLI reaches a host: its socket or <c>tcp://host:port</c> and the TLS files.</summary>
public sealed record DockerConnection(string? UnixPath, string? Tcp, bool Tls, bool TlsVerify, string? TlsCa, string? TlsCert, string? TlsKey);

/// <summary>An endpoint split into how to connect.</summary>
public sealed record DockerEndpoint(string? SocketPath, string? Host, int Port, bool Tls, string Display)
{
    /// <summary>Parses <c>unix:///var/run/docker.sock</c>, <c>tcp://host:2375</c>, <c>http(s)://host:port</c> or a bare socket path.</summary>
    public static DockerEndpoint Parse(DockerHostConfig config)
    {
        var raw = (config.Endpoint ?? "").Trim();
        if (raw.Length == 0) throw new InvalidOperationException("the endpoint is empty");
        if (raw.StartsWith('/')) return new DockerEndpoint(raw, null, 0, false, $"unix://{raw}");
        if (raw.StartsWith("unix://", StringComparison.Ordinal))
        {
            var path = raw["unix://".Length..];
            if (!path.StartsWith('/')) throw new InvalidOperationException($"invalid unix endpoint: {raw}");
            return new DockerEndpoint(path, null, 0, false, $"unix://{path}");
        }
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || !Regex.IsMatch(raw, "^[a-zA-Z][a-zA-Z0-9+.-]*://")) throw new InvalidOperationException($"invalid endpoint: {raw}");
        var scheme = url.Scheme.ToLowerInvariant();
        if (scheme is not ("tcp" or "http" or "https")) throw new InvalidOperationException($"unsupported endpoint scheme: {scheme}");
        var host = url.Host.Trim('[', ']');
        if (host.Length == 0) throw new InvalidOperationException($"invalid endpoint: {raw}");
        var defaultPort = scheme == "https" ? 2376 : 2375;
        var port = url.IsDefaultPort ? defaultPort : url.Port;
        var tls = scheme == "https" || !string.IsNullOrEmpty(config.TlsCert) || !string.IsNullOrEmpty(config.TlsCa) || port == 2376;
        var shown = host.Contains(':') ? $"[{host}]" : host;
        return new DockerEndpoint(null, host, port, tls, $"{scheme}://{shown}:{port}");
    }
}

public sealed class EngineRequestOptions
{
    /// <summary>Query values: strings, numbers, booleans (as <c>true</c>/<c>false</c>); null values are left out.</summary>
    public IEnumerable<KeyValuePair<string, object?>>? Query { get; init; }

    /// <summary>The JSON body (an anonymous object, a <see cref="JsonNode"/>, ...), serialized with <see cref="DockerJson.Engine"/>.</summary>
    public object? Body { get; init; }

    /// <summary>Whole-request timeout; for streams the time to the response headers (default: the client's).</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>304 is an answer (start of a running container), not an error.</summary>
    public bool Allow304 { get; init; }

    /// <summary>More request headers (<c>X-Registry-Auth</c> of a pull).</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
}

public sealed record EngineResponse(int Status, byte[] Body);

public enum DockerStreamKind : byte { Stdin = 0, Stdout = 1, Stderr = 2 }

public readonly record struct DockerFrame(DockerStreamKind Kind, byte[] Payload);

/// <summary>
/// The demultiplexer of the Engine API's stream format (a non-TTY container's logs and exec output): frames of an
/// 8-byte header (kind, three zero bytes, big-endian payload size) and the payload. Push chunks as they arrive.
/// </summary>
public sealed class DockerFrameDecoder
{
    /// <summary>A frame's payload is cut at this size (a hostile engine can claim gigabytes); the rest of it is dropped.</summary>
    public const int MaxFramePayload = 1024 * 1024;

    private byte[] _buffer = new byte[8192];
    private int _length;
    private long _skip;

    public IEnumerable<DockerFrame> Push(ReadOnlySpan<byte> chunk)
    {
        if (_length + chunk.Length > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + chunk.Length));
        chunk.CopyTo(_buffer.AsSpan(_length));
        _length += chunk.Length;
        var frames = new List<DockerFrame>();
        var offset = 0;
        while (true)
        {
            if (_skip > 0)
            {
                var drop = (int)Math.Min(_skip, _length - offset);
                offset += drop;
                _skip -= drop;
                if (_skip > 0) break;
                continue;
            }
            if (_length - offset < 8) break;
            var size = (long)(uint)System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(_buffer.AsSpan(offset + 4));
            var take = (int)Math.Min(size, MaxFramePayload);
            if (_length - offset - 8 < take) break;
            frames.Add(new DockerFrame((DockerStreamKind)_buffer[offset], _buffer.AsSpan(offset + 8, take).ToArray()));
            offset += 8 + take;
            _skip = size - take;
        }
        if (offset > 0)
        {
            Buffer.BlockCopy(_buffer, offset, _buffer, 0, _length - offset);
            _length -= offset;
        }
        return frames;
    }

    /// <summary>The payload of a frame the stream ended in the middle of (the header and what came of the payload), if any.</summary>
    public DockerFrame? Flush()
    {
        if (_length < 8 || _skip > 0) return null;
        var frame = new DockerFrame((DockerStreamKind)_buffer[0], _buffer.AsSpan(8, Math.Min(_length - 8, MaxFramePayload)).ToArray());
        _length = 0;
        return frame;
    }
}

/// <summary>
/// Splits text that arrives in pieces into lines (<c>\n</c>; a trailing <c>\r</c> goes). A line longer than
/// <paramref name="maxLine"/> characters is dropped whole: the rest of it is discarded as it arrives instead of buffered.
/// </summary>
public sealed class DockerLineSplitter(int maxLine)
{
    private readonly StringBuilder _partial = new();
    private bool _dropping;

    public List<string> Push(string text)
    {
        var lines = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var nl = text.IndexOf('\n', start);
            var end = nl < 0 ? text.Length : nl;
            if (!_dropping)
            {
                _partial.Append(text, start, end - start);
                if (_partial.Length > maxLine)
                {
                    _partial.Clear();
                    _dropping = true;
                }
            }
            if (nl < 0) break;
            if (_dropping) _dropping = false;
            else
            {
                var line = _partial.ToString();
                lines.Add(line.EndsWith('\r') ? line[..^1] : line);
                _partial.Clear();
            }
            start = nl + 1;
        }
        return lines;
    }

    /// <summary>The last line, when the stream ended without a newline.</summary>
    public string? Finish()
    {
        if (_dropping || _partial.Length == 0) return null;
        var line = _partial.ToString();
        _partial.Clear();
        return line;
    }
}

public static class DockerStreams
{
    /// <summary>The frames of a multiplexed stream until it ends (a frame cut short by the end of the stream is still returned).</summary>
    public static async IAsyncEnumerable<DockerFrame> ReadFramesAsync(Stream stream, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var decoder = new DockerFrameDecoder();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            foreach (var frame in decoder.Push(buffer.AsSpan(0, read))) yield return frame;
        if (decoder.Flush() is { } rest) yield return rest;
    }

    /// <summary>The longest line of a stream of lines that is read (a longer one is dropped).</summary>
    public const int MaxLine = 1024 * 1024;

    /// <summary>The JSON values of a stream of lines (pull progress: <c>\r\n</c> between them, events: <c>\n</c>); blank lines are skipped, lines that are not JSON too, lines over 1 MB are dropped.</summary>
    public static async IAsyncEnumerable<JsonNode> ReadJsonLinesAsync(Stream stream, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var splitter = new DockerLineSplitter(MaxLine);
        var buffer = new byte[16 * 1024];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            var n = decoder.GetChars(buffer, 0, read, chars, 0);
            foreach (var line in splitter.Push(new string(chars, 0, n)))
                if (Parse(line) is { } node) yield return node;
        }
        if (splitter.Finish() is { } rest && Parse(rest) is { } last) yield return last;
    }

    private static JsonNode? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try { return JsonNode.Parse(line); }
        catch (JsonException) { return null; }
    }
}

/// <summary>A connection to one Docker host (the service works against this interface; tests may fake it).</summary>
public interface IDockerEngine : IDisposable
{
    /// <summary>The host's name, used in the messages.</summary>
    string Name { get; }

    /// <summary>The endpoint as shown: no credentials, no paths of keys.</summary>
    string Display { get; }

    /// <summary>Whether the host is a unix socket (the compose file can then be read from the server's disk).</summary>
    bool IsUnixSocket { get; }

    /// <summary>How a docker CLI reaches this host (the compose CLI is started with it).</summary>
    DockerConnection Connection { get; }

    /// <summary>A request whose whole answer is buffered; errors become <see cref="DockerEngineException"/> (the engine's status and message, or 502).</summary>
    Task<EngineResponse> RequestAsync(string method, string path, EngineRequestOptions? options = null, CancellationToken ct = default);

    /// <summary>The engine's JSON answer; null for an empty body.</summary>
    Task<JsonNode?> JsonAsync(string method, string path, EngineRequestOptions? options = null, CancellationToken ct = default);

    /// <summary>A streamed answer (logs, pulls, events, exec output): completes at the response headers with the body to read; disposing it ends the request; <paramref name="ct"/> aborts it.</summary>
    Task<Stream> StreamAsync(string method, string path, EngineRequestOptions? options = null, CancellationToken ct = default);

    /// <summary>Hijacks the connection of a POST (an interactive exec): the raw duplex stream after the <c>101</c> (bytes that came with the headers are read first).</summary>
    Task<Stream> UpgradeAsync(string path, object body, TimeSpan? timeout = null, CancellationToken ct = default);
}

/// <summary>The Engine API client over HTTP/1.1: unix socket, TCP and TLS (CA, client certificate and key, verification on or off).</summary>
public sealed class DockerEngine : IDockerEngine
{
    private readonly DockerHostConfig _config;
    private readonly DockerEndpoint _endpoint;
    private readonly TimeSpan _defaultTimeout;
    private readonly Lazy<HttpClient> _http;
    private readonly object _tlsLock = new();
    private (X509Certificate2Collection? Ca, X509Certificate2? Client)? _tls;

    public DockerEngine(string name, DockerHostConfig config, TimeSpan? defaultTimeout = null)
    {
        Name = name;
        _config = config;
        _endpoint = DockerEndpoint.Parse(config);
        _defaultTimeout = defaultTimeout ?? TimeSpan.FromSeconds(15);
        _http = new Lazy<HttpClient>(() => new HttpClient(new SocketsHttpHandler
        {
            // A connection attempt is the pool's, not the request's: a request that times out while the attempt is still running is not cancelled into it, so what the attempt has done so
            // far is written on the request's Attempt as it happens (started, connected, failed), and the request reads it when its own time runs out
            ConnectTimeout = _defaultTimeout,
            ConnectCallback = async (context, ct) =>
            {
                Attempt? attempt = null;
                if (context.InitialRequestMessage?.Options.TryGetValue(AttemptKey, out var found) == true) attempt = found;
                if (attempt != null) attempt.ConnectStarted = true;
                try
                {
                    var stream = await ConnectAsync(ct).ConfigureAwait(false);
                    if (attempt != null) attempt.Connected = true;
                    return stream;
                }
                catch
                {
                    // The connection of this request could not be made (also when the time ran out while it was made): that is the host not being there
                    if (attempt != null) attempt.ConnectFailed = true;
                    throw;
                }
            },
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        }, true)
        { Timeout = System.Threading.Timeout.InfiniteTimeSpan, BaseAddress = new Uri("http://docker/") });
    }

    /// <summary>The most a buffered answer may be (a hostile engine could send gigabytes); over it the call fails like an unreachable engine.</summary>
    internal long MaxBodyBytes { get; set; } = 64L * 1024 * 1024;

    private const int MaxRefusalBytes = 64 * 1024;

    public string Name { get; }

    /// <summary>The health entry of this host (<c>docker:&lt;host&gt;</c>): ok when the engine answered (any status), failing when it could not be reached (contract 37).</summary>
    internal Qodalis.Cli.Abstractions.Health.CliPluginHealthHandle? Reach { get; set; }

    public string Display => _endpoint.Display;
    public bool IsUnixSocket => _endpoint.SocketPath != null;

    public DockerConnection Connection => new(
        _endpoint.SocketPath,
        _endpoint.SocketPath != null ? null : $"tcp://{(_endpoint.Host!.Contains(':') ? $"[{_endpoint.Host}]" : _endpoint.Host)}:{_endpoint.Port}",
        _endpoint.Tls, _config.TlsVerify, _config.TlsCa, _config.TlsCert, _config.TlsKey);

    public void Dispose()
    {
        if (_http.IsValueCreated) _http.Value.Dispose();
        _tls?.Client?.Dispose();
    }

    // ---- connection -----------------------------------------------------------------------------------------------

    private DockerEngineException CannotReach(string message) => new(502, $"cannot reach Docker at {Name}: {message}", true);

    private static IEnumerable<Exception> Chain(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException!)
        {
            yield return e;
            if (e.InnerException == null) yield break;
        }
    }

    /// <summary>What one request found out about its connection: whether making it failed.</summary>
    private sealed class Attempt
    {
        public volatile bool ConnectFailed;

        /// <summary>The connection of this request was being made (a request on a connection that was already there never starts one).</summary>
        public volatile bool ConnectStarted, Connected;
    }

    private static readonly HttpRequestOptionsKey<Attempt> AttemptKey = new("qcli.docker.attempt");

    /// <summary>
    /// The error of a request that could not complete. The health entry fails only when the host could not be reached: a refused or failed connection. A timeout or a cancellation
    /// on a connection that worked (the engine took it and was slow to answer, the caller gave up) leaves the entry as it was (contract 38).
    /// </summary>
    private DockerEngineException Unreachable(Exception ex, Attempt attempt, bool timedOut = false)
    {
        var error = Describe(ex, timedOut);
        var slow = timedOut || error.Message.EndsWith("timed out", StringComparison.Ordinal);
        // A request whose time ran out while its connection was still being made (never made) is the host not being there as well
        if (error.IsConnection && (attempt.ConnectFailed || (attempt.ConnectStarted && !attempt.Connected) || !slow)) Reach?.Failing(error.Message);
        return error;
    }

    private DockerEngineException Describe(Exception ex, bool timedOut)
    {
        if (timedOut) return CannotReach("timed out");
        var chain = Chain(ex).ToList();
        if (chain.OfType<DockerEngineException>().FirstOrDefault() is { } known) return known;
        if (chain.OfType<SocketException>().FirstOrDefault() is { } socket)
            return CannotReach(socket.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => "connection refused",
                SocketError.AccessDenied => "permission denied",
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => "host not found",
                SocketError.TimedOut => "timed out",
                _ => socket.Message,
            });
        if (chain.OfType<AuthenticationException>().FirstOrDefault() is { } auth) return CannotReach($"TLS failure: {auth.Message}");
        if (chain.OfType<TimeoutException>().Any()) return CannotReach("timed out");
        return CannotReach(string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message);
    }

    private (X509Certificate2Collection? Ca, X509Certificate2? Client) LoadTls()
    {
        lock (_tlsLock)
        {
            if (_tls is { } cached) return cached;
            try
            {
                X509Certificate2Collection? ca = null;
                if (!string.IsNullOrEmpty(_config.TlsCa))
                {
                    ca = [];
                    ca.ImportFromPemFile(_config.TlsCa);
                }
                X509Certificate2? client = null;
                if (!string.IsNullOrEmpty(_config.TlsCert))
                {
                    using var pem = string.IsNullOrEmpty(_config.TlsKey) ? X509Certificate2.CreateFromPemFile(_config.TlsCert) : X509Certificate2.CreateFromPemFile(_config.TlsCert, _config.TlsKey);
                    // Re-imported so the key is usable by SslStream on every platform
                    client = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pfx), null);
                }
                else if (!string.IsNullOrEmpty(_config.TlsKey)) throw new InvalidOperationException("a key without a certificate");
                return (_tls = (ca, client)).Value;
            }
            catch (Exception)
            {
                // The paths are never part of an error text
                throw new DockerEngineException(502, $"cannot read the TLS files of {Name}", true);
            }
        }
    }

    private bool ValidateServerCertificate(X509Certificate2Collection? ca, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (_config.TlsVerify == false) return true;
        if (ca == null) return errors == SslPolicyErrors.None;
        if (certificate == null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0) return false;
        using var custom = new X509Chain();
        custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        custom.ChainPolicy.CustomTrustStore.AddRange(ca);
        custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        if (chain != null) foreach (var element in chain.ChainElements.Skip(1)) custom.ChainPolicy.ExtraStore.Add(element.Certificate);
        return custom.Build(new X509Certificate2(certificate));
    }

    /// <summary>Opens the connection to the host: the unix socket, or TCP (with TLS when the endpoint says so).</summary>
    private async ValueTask<Stream> ConnectAsync(CancellationToken ct)
    {
        if (_endpoint.SocketPath is { } path)
        {
            if (!File.Exists(path)) throw CannotReach("the socket does not exist");
            var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await unix.ConnectAsync(new UnixDomainSocketEndPoint(path), ct).ConfigureAwait(false);
                return new NetworkStream(unix, true);
            }
            catch
            {
                unix.Dispose();
                throw;
            }
        }
        var (ca, client) = _endpoint.Tls ? LoadTls() : (null, null);
        var tcp = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(_endpoint.Host!, _endpoint.Port, ct).ConfigureAwait(false);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
        var network = new NetworkStream(tcp, true);
        if (!_endpoint.Tls) return network;
        // The certificate check is given once, in the options of the handshake (SslStream refuses it in both places)
        var ssl = new SslStream(network, false);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = _endpoint.Host,
                ClientCertificates = client == null ? null : new X509CertificateCollection { client },
                RemoteCertificateValidationCallback = (_, cert, chain, errors) => ValidateServerCertificate(ca, cert, chain, errors),
            }, ct).ConfigureAwait(false);
            return ssl;
        }
        catch
        {
            ssl.Dispose();
            throw;
        }
    }

    // ---- requests -------------------------------------------------------------------------------------------------

    private static string Format(object value) => value switch
    {
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private static string QueryString(IEnumerable<KeyValuePair<string, object?>>? query)
    {
        if (query == null) return "";
        var parts = query.Where(p => p.Value != null).Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(Format(p.Value!))}").ToList();
        return parts.Count > 0 ? $"?{string.Join('&', parts)}" : "";
    }

    private static byte[]? Payload(object? body) => body == null ? null : JsonSerializer.SerializeToUtf8Bytes(body, DockerJson.Engine);

    private HttpRequestMessage Build(string method, string path, EngineRequestOptions options, Attempt attempt)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), $"http://docker{path}{QueryString(options.Query)}")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        request.Options.Set(AttemptKey, attempt);
        var payload = Payload(options.Body);
        if (payload != null)
        {
            request.Content = new ByteArrayContent(payload);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        else if (method == "POST") request.Content = new ByteArrayContent([]);
        if (options.Headers != null)
            foreach (var (name, value) in options.Headers) request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    private static async Task<DockerEngineException> RefusalAsync(int status, string? reason, string text)
    {
        await Task.CompletedTask;
        text = text.Trim();
        var message = text;
        try
        {
            if (JsonNode.Parse(text) is JsonObject o && o["message"] is JsonValue m && m.TryGetValue<string>(out var s)) message = s;
        }
        catch (JsonException)
        {
            // plain text
        }
        return new DockerEngineException(status, !string.IsNullOrEmpty(message) ? message : !string.IsNullOrEmpty(reason) ? reason : $"the engine answered {status}");
    }

    private static async Task<DockerEngineException> RefusalAsync(HttpResponseMessage res, CancellationToken ct) =>
        await RefusalAsync((int)res.StatusCode, res.ReasonPhrase, Encoding.UTF8.GetString(await ReadBoundedAsync(res, MaxRefusalBytes, false, ct).ConfigureAwait(false))).ConfigureAwait(false);

    private static string Size(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024 * 1024)} MB" : $"{bytes} bytes";

    /// <summary>The body of an answer, at most <see cref="MaxBodyBytes"/>: more is a 502-style engine error.</summary>
    private async Task<byte[]> ReadBodyAsync(HttpResponseMessage res, CancellationToken ct) => await ReadBoundedAsync(res, MaxBodyBytes, true, ct, CannotReach).ConfigureAwait(false);

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage res, long limit, bool fail, CancellationToken ct, Func<string, DockerEngineException>? tooBig = null)
    {
        if (fail && res.Content.Headers.ContentLength > limit) throw tooBig!($"the engine sent more than {Size(limit)}");
        await using var body = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + read > limit)
            {
                if (fail) throw tooBig!($"the engine sent more than {Size(limit)}");
                memory.Write(buffer, 0, (int)(limit - memory.Length));
                break;
            }
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    public async Task<EngineResponse> RequestAsync(string method, string path, EngineRequestOptions? options = null, CancellationToken ct = default)
    {
        options ??= new EngineRequestOptions();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(options.Timeout ?? _defaultTimeout);
        var attempt = new Attempt();
        try
        {
            using var request = Build(method, path, options, attempt);
            using var res = await _http.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            Reach?.Ok();
            var status = (int)res.StatusCode;
            if (status >= 400 || (status == 304 && !options.Allow304)) throw await RefusalAsync(res, cts.Token).ConfigureAwait(false);
            return new EngineResponse(status, await ReadBodyAsync(res, cts.Token).ConfigureAwait(false));
        }
        catch (DockerEngineException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex) { throw Unreachable(ex, attempt, timedOut: true); }
        catch (Exception ex) { throw Unreachable(ex, attempt); }
    }

    public async Task<JsonNode?> JsonAsync(string method, string path, EngineRequestOptions? options = null, CancellationToken ct = default)
    {
        var res = await RequestAsync(method, path, options, ct).ConfigureAwait(false);
        if (res.Body.Length == 0) return null;
        try
        {
            return JsonNode.Parse(res.Body);
        }
        catch (JsonException)
        {
            throw CannotReach("the engine sent an answer that is not JSON");
        }
    }

    public async Task<Stream> StreamAsync(string method, string path, EngineRequestOptions? options = null, CancellationToken ct = default)
    {
        options ??= new EngineRequestOptions();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(options.Timeout ?? _defaultTimeout);
        HttpRequestMessage? request = null;
        HttpResponseMessage? res = null;
        var attempt = new Attempt();
        try
        {
            request = Build(method, path, options, attempt);
            res = await _http.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            Reach?.Ok();
            if ((int)res.StatusCode >= 400) throw await RefusalAsync(res, cts.Token).ConfigureAwait(false);
            var body = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return new OwnedStream(body, ct, request, res);
        }
        catch (Exception ex)
        {
            res?.Dispose();
            request?.Dispose();
            if (ex is DockerEngineException) throw;
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw Unreachable(ex, attempt, timedOut: ex is OperationCanceledException);
        }
    }

    public async Task<Stream> UpgradeAsync(string path, object body, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? _defaultTimeout);
        Stream? connection = null;
        var attempt = new Attempt();
        try
        {
            try
            {
                connection = await ConnectAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                attempt.ConnectFailed = true;
                throw;
            }
            var payload = Payload(body)!;
            var head = Encoding.ASCII.GetBytes($"POST {path} HTTP/1.1\r\nHost: docker\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n");
            await connection.WriteAsync(head, cts.Token).ConfigureAwait(false);
            await connection.WriteAsync(payload, cts.Token).ConfigureAwait(false);
            await connection.FlushAsync(cts.Token).ConfigureAwait(false);

            // The response headers, then whatever came with them
            var received = new MemoryStream();
            var buffer = new byte[4096];
            int end;
            while ((end = IndexOfHeaderEnd(received)) < 0)
            {
                if (received.Length > 64 * 1024) throw CannotReach("the engine sent oversized headers");
                var read = await connection.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                if (read == 0) throw CannotReach("the engine closed the connection");
                received.Write(buffer, 0, read);
            }
            var all = received.ToArray();
            var header = Encoding.ASCII.GetString(all, 0, end);
            var rest = all.AsSpan(end + 4).ToArray();
            var statusLine = header.Split("\r\n")[0].Split(' ', 3);
            var status = statusLine.Length > 1 && int.TryParse(statusLine[1], out var code) ? code : 502;
            Reach?.Ok();
            if (status == 101) return new HijackedStream(connection, rest);

            // A refusal: the body is the engine's JSON message
            var length = Regex.Match(header, @"^content-length:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Multiline) is { Success: true } m ? int.Parse(m.Groups[1].Value) : -1;
            var bodyBytes = new MemoryStream();
            bodyBytes.Write(rest);
            while ((length < 0 || bodyBytes.Length < length) && bodyBytes.Length < MaxRefusalBytes)
            {
                var read = await connection.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                if (read == 0) break;
                bodyBytes.Write(buffer, 0, read);
            }
            throw await RefusalAsync(status, statusLine.Length > 2 ? statusLine[2] : null, Encoding.UTF8.GetString(bodyBytes.GetBuffer(), 0, (int)Math.Min(bodyBytes.Length, MaxRefusalBytes))).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            connection?.Dispose();
            if (ex is DockerEngineException) throw;
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw Unreachable(ex, attempt, timedOut: ex is OperationCanceledException);
        }
    }

    private static int IndexOfHeaderEnd(MemoryStream stream)
    {
        var span = stream.GetBuffer().AsSpan(0, (int)stream.Length);
        return span.IndexOf("\r\n\r\n"u8);
    }

    /// <summary>The body of a streamed answer; disposing it releases the request and the connection.</summary>
    private sealed class OwnedStream : Stream
    {
        private readonly Stream _inner;
        private readonly IDisposable[] _owners;
        private readonly CancellationTokenRegistration _abort;

        public OwnedStream(Stream inner, CancellationToken abort, params IDisposable[] owners)
        {
            _inner = inner;
            _owners = owners;
            _abort = abort.CanBeCanceled ? abort.Register(() => Dispose()) : default;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _abort.Dispose();
                _inner.Dispose();
                foreach (var o in _owners) o.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>The raw duplex stream of a hijacked connection: reads give the bytes that came with the headers first.</summary>
    private sealed class HijackedStream(Stream connection, byte[] head) : Stream
    {
        private int _headOffset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => connection.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => connection.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_headOffset < head.Length)
            {
                var n = Math.Min(buffer.Length, head.Length - _headOffset);
                head.AsSpan(_headOffset, n).CopyTo(buffer);
                _headOffset += n;
                return n;
            }
            return connection.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_headOffset < head.Length) return ValueTask.FromResult(Read(buffer.Span));
            return connection.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => connection.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => connection.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => connection.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) connection.Dispose();
            base.Dispose(disposing);
        }
    }
}

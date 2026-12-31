using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>
/// The Plugin store client other plugins use (the site plugin's themes), shared as the plugin service <c>plugin-store</c>. Rules (the Node server's, "Themes from the Plugin store"):
/// the store's JSON is never followed to another address (a redirect is an error); a download goes only to an allowed host (the store's, the npm registry's, the configured ones, the
/// caller's extra ones) over https (http only for the first address and only when the store itself is http), with no credentials in the address and no IP literal, and every redirect
/// is followed by hand, at most 3 hops, each checked like the first. On the real network the host is resolved first, a private, loopback, link-local or unique-local address is refused
/// (the store's own host excepted: an operator may run it locally) and the connection goes to the address that was checked, with the original host name for TLS; with a proxy named in the
/// environment a download is refused (the proxy would resolve the name itself). The size cap is checked against <c>Content-Length</c> before anything is read and again while the body streams.
/// An error never carries what the other side answered.
/// </summary>
public sealed class PluginStoreClient : IQdPluginStore, IDisposable
{
    public const string DefaultNpmRegistry = "https://registry.npmjs.org";
    public const int MaxHops = 3;
    private const long MaxJsonBytes = 8L * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly HashSet<string> _hosts;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _downloadDeadline;
    private readonly bool _realNetwork;
    private readonly string _storeHost;
    private readonly Func<string, string?> _env;

    public PluginStoreClient(ConsoleMarketplaceOptions options, Func<string, string?>? environment = null, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
        : this(options, environment, resolve, null)
    {
    }

    /// <summary>
    /// <paramref name="testCertificateValidation"/> is a test seam for a real-socket test: it replaces the certificate validation of the TLS handshake (the test decides what to trust and still checks the host name itself).
    /// Never set in production.
    /// </summary>
    internal PluginStoreClient(ConsoleMarketplaceOptions options, Func<string, string?>? environment, Func<string, CancellationToken, Task<IPAddress[]>>? resolve, System.Net.Security.RemoteCertificateValidationCallback? testCertificateValidation)
    {
        Url = (options.Url ?? ConsoleMarketplaceOptions.DefaultUrl).Trim().TrimEnd('/');
        var registry = (options.NpmRegistry ?? DefaultNpmRegistry).Trim().TrimEnd('/');
        _storeHost = new Uri(Url).Host.ToLowerInvariant();
        _hosts = new HashSet<string>(new[] { new Uri(Url).Authority, new Uri(registry).Authority }.Concat(options.DownloadHosts ?? []).Select(h => h.Trim().ToLowerInvariant()), StringComparer.Ordinal);
        _timeout = options.Timeout;
        _downloadDeadline = options.DownloadTimeout ?? (options.Timeout > TimeSpan.FromMinutes(1) ? options.Timeout : TimeSpan.FromMinutes(1));
        _env = environment ?? Environment.GetEnvironmentVariable;
        _realNetwork = options.HttpHandler == null;
        var resolver = resolve ?? (async (host, ct) => await Dns.GetHostAddressesAsync(host, ct));
        HttpMessageHandler handler = options.HttpHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectCallback = (context, ct) => ConnectAsync(context, resolver, _storeHost, ct),
            SslOptions = testCertificateValidation == null ? new System.Net.Security.SslClientAuthenticationOptions() : new System.Net.Security.SslClientAuthenticationOptions { RemoteCertificateValidationCallback = testCertificateValidation },
        };
        _http = new HttpClient(handler, disposeHandler: options.HttpHandler == null) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    public string Url { get; }

    /// <summary>False when the host gave its own HTTP handler: the address checks of the downloads are then the handler's.</summary>
    internal bool ChecksDownloadAddresses => _realNetwork;

    public string Integrity(ReadOnlySpan<byte> bytes) => $"sha512-{Convert.ToBase64String(SHA512.HashData(bytes))}";

    public NpmTarballResult Unpack(byte[] bytes, long maxInflatedBytes) => NpmTarball.Read(bytes, new NpmTarballLimits { MaxInflatedBytes = maxInflatedBytes });

    // ------------------------------------------------------------------------------------------------ JSON

    public async Task<JsonNode?> JsonAsync(string path, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Url}{ConsoleMarketplace.MarketplaceApiPath}{path}");
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            // a redirect (plain http above all) is an error: the store's answers decide what is trusted
            if (!response.IsSuccessStatusCode) throw Unreachable();
            var bytes = await ReadAsync(response, MaxJsonBytes, _timeout, timeout.Token);
            // a key that appears twice is refused here (the node would throw when a caller first reads it, far from this try)
            return JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (QdPluginStoreException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or IOException or InvalidOperationException or ArgumentException)
        {
            throw Unreachable();
        }
    }

    private static QdPluginStoreException Unreachable() => new(QdPluginStoreFailure.Unreachable, "plugin store unreachable");

    // ------------------------------------------------------------------------------------------------ downloads

    public async Task<byte[]> DownloadAsync(string url, long maxBytes, IReadOnlyCollection<string>? extraHosts = null, CancellationToken cancellationToken = default)
    {
        var extra = (extraHosts ?? []).Select(h => h.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var current = url;
        // one deadline for the whole download (every hop and the body): a server that sends a byte at a time cannot hold it open
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_downloadDeadline);
        for (var hop = 0; hop <= MaxHops; hop++)
        {
            if (!Uri.TryCreate(current, UriKind.Absolute, out var parsed)) throw Refused("not an address");
            var secure = parsed.Scheme == Uri.UriSchemeHttps || (hop == 0 && parsed.Scheme == Uri.UriSchemeHttp && Url.StartsWith("http:", StringComparison.OrdinalIgnoreCase));
            var authority = parsed.Authority.ToLowerInvariant();
            if (!secure || !(_hosts.Contains(authority) || extra.Contains(authority)) || !string.IsNullOrEmpty(parsed.UserInfo) || IsIpLiteral(parsed))
                throw Refused($"{Cut(parsed.Authority)} is not a host the plugin store's downloads may come from");
            var isStore = string.Equals(parsed.Host, _storeHost, StringComparison.OrdinalIgnoreCase);
            if (_realNetwork && !isStore && EnvProxyConfigured(_env)) throw Refused("an environment proxy is configured, so the address cannot be checked");
            HttpResponseMessage response;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, parsed);
                request.Headers.UserAgent.ParseAdd("qodalis-server");
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            }
            catch (Exception ex)
            {
                if (FindRefusal(ex) is { } refusal) throw refusal;
                throw new QdPluginStoreException(QdPluginStoreFailure.Failed, "download failed: tarball");
            }
            using (response)
            {
                var status = (int)response.StatusCode;
                if (status is >= 300 and < 400)
                {
                    var location = response.Headers.Location;
                    if (location == null || hop == MaxHops) throw Refused("too many redirects");
                    current = new Uri(parsed, location).ToString();
                    continue;
                }
                if (!response.IsSuccessStatusCode) throw new QdPluginStoreException(QdPluginStoreFailure.Failed, "download failed: tarball");
                try
                {
                    return await ReadAsync(response, maxBytes, _timeout, deadline.Token);
                }
                catch (QdPluginStoreException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    throw new QdPluginStoreException(QdPluginStoreFailure.Failed, "download failed: tarball");
                }
            }
        }
        throw Refused("too many redirects");
    }

    private static string Cut(string text) => text.Length > 100 ? text[..100] : text;

    private static QdPluginStoreException Refused(string why) => new(QdPluginStoreFailure.Refused, $"download refused: {why}");

    private static QdPluginStoreException? FindRefusal(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is QdPluginStoreException { Failure: QdPluginStoreFailure.Refused } r) return r;
        return null;
    }

    /// <summary>The body, at most <paramref name="maxBytes"/>: refused by <c>Content-Length</c> before anything is read, and again while the body streams.</summary>
    private static async Task<byte[]> ReadAsync(HttpResponseMessage response, long maxBytes, TimeSpan readTimeout, CancellationToken ct)
    {
        var length = response.Content.Headers.ContentLength;
        if (length > maxBytes) throw new QdPluginStoreException(QdPluginStoreFailure.TooLarge, "tarball too large");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            // each read has its own timeout (a stalled server) inside the deadline of the whole download (a slow drip)
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
            read.CancelAfter(readTimeout);
            var n = await stream.ReadAsync(buffer, read.Token);
            if (n == 0) break;
            if (output.Length + n > maxBytes) throw new QdPluginStoreException(QdPluginStoreFailure.TooLarge, "tarball too large");
            output.Write(buffer, 0, n);
        }
        return output.ToArray();
    }

    /// <summary>An IP address as the host: a name is what a download needs (the address check resolves it), a literal is never allowed. Short forms such as <c>2130706433</c> or <c>0x7f.1</c> count too.</summary>
    internal static bool IsIpLiteral(Uri uri)
    {
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6) return true;
        var host = uri.Host.Trim('[', ']');
        return host.Length > 0 && (host.All(c => c is >= '0' and <= '9' or '.') || host.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out _));
    }

    // ------------------------------------------------------------------------------------------------ addresses

    /// <summary>Whether a download must not go to this address: private, loopback, link-local, unspecified, multicast, carrier-grade NAT, benchmarking, documentation, unique-local, and the IPv6 forms that carry an IPv4 address or hide one (IPv4-mapped, IPv4-compatible, IPv4-translated, NAT64, 6to4, Teredo) and the discard-only 100::/64.</summary>
    public static bool IsPrivateAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return IsPrivateV4(address.MapToIPv4().GetAddressBytes());
        var b = address.GetAddressBytes();
        if (b.Length == 4) return IsPrivateV4(b);
        static bool V4(byte[] x, int at) => IsPrivateV4([x[at], x[at + 1], x[at + 2], x[at + 3]]);
        if (b.Take(12).All(x => x == 0)) return true; // ::, ::1 and the IPv4-compatible ::a.b.c.d
        if (b.Take(8).All(x => x == 0) && b[8] == 0xff && b[9] == 0xff && b[10] == 0 && b[11] == 0) return V4(b, 12); // IPv4-translated ::ffff:0:a.b.c.d (RFC 2765)
        if (b[0] == 0x01 && b.Skip(1).Take(7).All(x => x == 0)) return true; // discard-only 100::/64
        if (b[0] == 0 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b) return b.Skip(4).Take(8).All(x => x == 0) ? V4(b, 12) : true; // NAT64
        if (b[0] == 0x20 && b[1] == 0x02) return V4(b, 2); // 6to4
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0) return true; // Teredo
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return true; // documentation
        return (b[0] & 0xfe) == 0xfc || b[0] == 0xff || (b[0] == 0xfe && ((b[1] & 0xc0) == 0x80 || (b[1] & 0xc0) == 0xc0));
    }

    private static bool IsPrivateV4(byte[] ip)
    {
        int a = ip[0], b = ip[1], c = ip[2];
        return a == 0 || a == 10 || a == 127 || (a == 100 && b is >= 64 and <= 127) || (a == 169 && b == 254) || (a == 172 && b is >= 16 and <= 31) || (a == 192 && b == 168)
            || (a == 192 && b == 0 && c <= 2) || (a == 198 && b is 18 or 19) || (a == 198 && b == 51 && c == 100) || (a == 203 && b == 0 && c == 113) || a >= 224;
    }

    /// <summary>The addresses a host resolved to when every one may be connected to; a refusal when there is none, or one is private (unless <paramref name="allowPrivate"/>).</summary>
    internal static IPAddress[] CheckedAddresses(IReadOnlyList<IPAddress> resolved, bool allowPrivate)
    {
        if (resolved.Count == 0) throw Refused("the host does not resolve");
        if (!allowPrivate && resolved.Any(IsPrivateAddress)) throw Refused("the host resolves to a private address");
        return [.. resolved];
    }

    /// <summary>Whether a proxy is named in the environment (<c>HTTPS_PROXY</c>, <c>HTTP_PROXY</c>, <c>ALL_PROXY</c>, any case): the proxy would resolve names itself, so the checked address could not be the one connected to.</summary>
    public static bool EnvProxyConfigured(Func<string, string?> env) =>
        new[] { "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy", "ALL_PROXY", "all_proxy" }.Any(n => !string.IsNullOrWhiteSpace(env(n)));

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, Func<string, CancellationToken, Task<IPAddress[]>> resolve, string storeHost, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var resolved = IPAddress.TryParse(host, out var literal) ? [literal] : await resolve(host, ct);
        var addresses = CheckedAddresses(resolved, string.Equals(host, storeHost, StringComparison.OrdinalIgnoreCase));
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            // the address that was checked, never a second lookup; TLS still uses the request's host name
            await socket.ConnectAsync(new IPEndPoint(addresses[0], context.DnsEndPoint.Port), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Shares the Plugin store client as the plugin service <c>plugin-store</c> when the server starts (nothing when the store is off).</summary>
internal sealed class PluginStoreShare(PluginStoreClient? client, Qodalis.Server.Plugins.QdPluginServices? services, Microsoft.Extensions.Logging.ILogger? logger = null) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (client != null && !client.ChecksDownloadAddresses)
            logger?.LogWarning("plugin store: the marketplace option HttpHandler is set, so the checks of download addresses (private addresses refused, the address checked when connecting, an environment proxy refused) are off: the handler is responsible for them");
        if (client != null && services != null) services.Set(IQdPluginStore.Name, client);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

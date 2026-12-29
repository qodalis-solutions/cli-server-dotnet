using System.Net;
using Microsoft.Extensions.DependencyInjection;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>
/// Downloads a definition (<c>reports import --url</c> and the url definition source): https only, no local or private address (the host is
/// resolved and every address checked; a redirect is refused), 15 seconds, 1 MB.
/// </summary>
/// <summary>Test seam: the client a fetch uses instead of the pinned one (a stub that answers without a network).</summary>
internal interface IReportsFetchClient
{
    HttpClient Create();
}

/// <summary>Opens the connection to an already checked address (DI: tests record the endpoint).</summary>
internal interface IReportsConnector
{
    Task<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken);
}

internal sealed class SocketConnector : IReportsConnector
{
    public static readonly SocketConnector Instance = new();

    public async Task<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken);
            return new System.Net.Sockets.NetworkStream(socket, true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

internal static class ReportsUrlFetcher
{
    /// <param name="label">How the URL is called in messages (<c>--url</c> for the command).</param>
    public static async Task<string> FetchAsync(string url, IServiceProvider services, IReadOnlyDictionary<string, string>? headers, string label, CancellationToken ct)
    {
        var limits = services.GetService<ReportsImportLimits>() ?? ReportsImportLimits.Default;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) throw ReportException.Of("invalid_parameter", $"{label} is not a URL: {url}");
        if (uri.Scheme != Uri.UriSchemeHttps) throw ReportException.Of("invalid_parameter", $"{label} must be an https URL");
        var refused = $"{label} may not point to a local or private address";
        var host = uri.Host.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            throw ReportException.Of("invalid_parameter", refused);
        IPAddress[] addresses;
        try
        {
            var resolver = services.GetService<IReportsHostResolver>();
            addresses = resolver != null ? await resolver.ResolveAsync(host, ct) : IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException)
        {
            throw ReportException.Of("invalid_parameter", $"{label}: the host \"{host}\" cannot be resolved");
        }
        if (addresses.Length == 0) throw ReportException.Of("invalid_parameter", $"{label}: the host \"{host}\" cannot be resolved");
        if (addresses.Any(IsPrivate)) throw ReportException.Of("invalid_parameter", refused);

        // The connection goes to an address that was just checked, never to a name resolved again (DNS rebinding could swap it between the check and
        // the connect). The request keeps the host name for SNI and the Host header. No proxy, no redirects.
        using var owned = services.GetService<IReportsFetchClient>() == null ? new HttpClient(Pinned(addresses, services.GetService<IReportsConnector>() ?? SocketConnector.Instance)) { Timeout = Timeout.InfiniteTimeSpan } : null;
        var client = owned ?? services.GetRequiredService<IReportsFetchClient>().Create();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limits.Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (headers != null)
                foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400 || response.RequestMessage?.RequestUri is { } final && final != uri) throw ReportException.Of("invalid_parameter", $"{label} answered a redirect, which is refused: give the final address");
            if (!response.IsSuccessStatusCode) throw ReportException.Of("invalid_parameter", $"{label} answered {status}");
            if (response.Content.Headers.ContentLength > limits.MaxBytes) throw ReportException.Of("invalid_parameter", "the definition is larger than 1 MB");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, deadline.Token)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > limits.MaxBytes) throw ReportException.Of("invalid_parameter", "the definition is larger than 1 MB");
            }
            return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw ReportException.Of("invalid_parameter", $"{label} did not answer within {(int)Math.Ceiling(limits.Timeout.TotalSeconds)} seconds");
        }
        catch (HttpRequestException ex)
        {
            throw ReportException.Of("invalid_parameter", $"{label} could not be fetched: {ex.Message}");
        }
    }

    private static SocketsHttpHandler Pinned(IPAddress[] checkedAddresses, IReportsConnector connector) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = async (context, token) =>
        {
            Exception? last = null;
            foreach (var address in checkedAddresses)
            {
                try
                {
                    return await connector.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token);
                }
                catch (Exception e) when (e is System.Net.Sockets.SocketException or IOException)
                {
                    last = e;
                }
            }
            throw last ?? new IOException("no address to connect to");
        },
    };

    public static bool IsPrivate(IPAddress address)
    {
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var v6 = ip.GetAddressBytes();
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (v6[0] & 0xFE) == 0xFC;
        }
        var b = ip.GetAddressBytes();
        return b[0] is 0 or 10 or 127 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254 || b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] >= 224;
    }
}

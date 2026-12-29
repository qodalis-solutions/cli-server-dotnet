using System.Net;
using System.Net.Sockets;
using Qodalis.Server.Security;

namespace Qodalis.Server.Abstractions.Http;

/// <summary>A request the guard refused: the host is, or resolves to, a private, loopback, link-local or other special address.</summary>
public sealed class QdHostBlockedException(string message) : HttpRequestException(message);

/// <summary>Resolves a host name to its addresses (the default is DNS); tests and hosts inject their own.</summary>
public delegate Task<IPAddress[]> QdHostResolver(string host, CancellationToken cancellationToken);

/// <summary>
/// The SSRF-guarded HTTP client shared by the messaging plugin's webhooks and the plugin actions (<see cref="Actions.HttpAction"/>):
/// a client that never follows redirects and connects only to an address that passed <see cref="QdAddressGuard.IsPublicAddress"/>.
/// The check and the connection use the same resolved addresses, so a name cannot change its answer between them (DNS rebinding).
/// </summary>
public static class QdGuardedHttp
{
    /// <summary>The default text of a refusal.</summary>
    public const string RefusedMessage = "the host is not allowed (a private, loopback or link-local address)";

    /// <summary>The addresses of <paramref name="host"/>: the literal itself for an IP address, else <paramref name="resolver"/> (default DNS).</summary>
    public static async Task<IPAddress[]> ResolveAsync(string host, QdHostResolver? resolver, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal)) return [literal];
        return resolver != null ? await resolver(host, cancellationToken) : await Dns.GetHostAddressesAsync(host, cancellationToken);
    }

    /// <summary>
    /// A handler without redirects and without a proxy whose connections go only to a public address of the host (or to any
    /// address when <paramref name="allowPrivate"/>); a host without one is refused with <see cref="QdHostBlockedException"/>.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(QdHostResolver? resolver = null, bool allowPrivate = false, string? refusedMessage = null)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        handler.ConnectCallback = async (context, cancellationToken) =>
        {
            var addresses = await ResolveAsync(context.DnsEndPoint.Host, resolver, cancellationToken);
            var address = (allowPrivate ? addresses.FirstOrDefault() : addresses.FirstOrDefault(QdAddressGuard.IsPublicAddress))
                ?? throw new QdHostBlockedException(refusedMessage ?? RefusedMessage);
            // one non-public address among the answers refuses the name, as the pre-check does
            if (!allowPrivate && addresses.Any(a => !QdAddressGuard.IsPublicAddress(a)))
                throw new QdHostBlockedException(refusedMessage ?? RefusedMessage);
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
        return handler;
    }

    /// <summary><see cref="CreateHandler"/> in an <see cref="HttpClient"/> that owns it, with <paramref name="timeout"/>.</summary>
    public static HttpClient CreateClient(TimeSpan timeout, QdHostResolver? resolver = null, bool allowPrivate = false, string? refusedMessage = null) =>
        new(CreateHandler(resolver, allowPrivate, refusedMessage), disposeHandler: true) { Timeout = timeout };

    /// <summary>
    /// Refuses a host before any request: an IP literal or a name with an address that is not public throws
    /// <see cref="QdHostBlockedException"/> (a name that cannot be resolved throws <see cref="SocketException"/>).
    /// </summary>
    public static async Task CheckHostAsync(string host, QdHostResolver? resolver, CancellationToken cancellationToken, string? refusedMessage = null)
    {
        var addresses = await ResolveAsync(host, resolver, cancellationToken);
        if (addresses.Length == 0 || addresses.Any(a => !QdAddressGuard.IsPublicAddress(a)))
            throw new QdHostBlockedException(refusedMessage ?? RefusedMessage);
    }
}

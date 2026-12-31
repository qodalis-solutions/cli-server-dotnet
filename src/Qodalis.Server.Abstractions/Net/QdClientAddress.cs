using System.Net;

namespace Qodalis.Server.Abstractions.Net;

/// <summary>
/// The address a public limit counts (the site actions, the weather route): an IPv6 address by its /56 (one person holds billions of /64s), an IPv4-mapped one as IPv4. Behind a reverse proxy every visitor has the
/// proxy's address unless the server trusts it (forwarded headers of the host application): without that all visitors share one bucket.
/// </summary>
public static class QdClientAddress
{
    /// <summary>The key of an address; the text itself when it is not an address, null for none.</summary>
    public static string? Key(string? ip) => Prefix(ip, 7, "/56");

    /// <summary>The first <paramref name="bytes"/> bytes of an IPv6 address with <paramref name="label"/> (its /56, /48), an IPv4 address as it is.</summary>
    public static string? Prefix(string? ip, int bytes, string label)
    {
        if (string.IsNullOrEmpty(ip) || !IPAddress.TryParse(ip.Split('%')[0], out var a)) return ip;
        if (a.IsIPv4MappedToIPv6) return a.MapToIPv4().ToString();
        if (a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return a.ToString();
        var b = a.GetAddressBytes();
        var keep = new byte[16];
        Array.Copy(b, keep, bytes);
        return new IPAddress(keep) + "::" + label;
    }
}

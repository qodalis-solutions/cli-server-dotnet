using System.Net;

namespace Qodalis.Server.Security;

/// <summary>Tells public internet addresses from private ones: the guard of server-side fetches (the content importer, the messaging webhook).</summary>
public static class QdAddressGuard
{
    /// <summary>
    /// Whether an address is routable on the public internet: not loopback, private (10/8, 172.16/12, 192.168/16), link-local
    /// (169.254/16, fe80::/10), carrier-grade NAT (100.64/10), unique local (fc00::/7), multicast or unspecified; IPv6 forms that carry an
    /// IPv4 address (mapped, NAT64, 6to4, Teredo, compatible) are judged as that address.
    /// </summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            // IPv6 forms that carry an IPv4 address are judged by it; ranges that are never public are refused
            var v6 = address.GetAddressBytes();
            static bool Prefix(byte[] bytes, params byte[] prefix) => bytes.Take(prefix.Length).SequenceEqual(prefix);
            if (Prefix(v6, 0x20, 0x01, 0x0d, 0xb8) || Prefix(v6, 0x01, 0x00, 0, 0, 0, 0, 0, 0)) return false; // documentation 2001:db8::/32, discard 100::/64
            if (Prefix(v6, 0x00, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0)) return IsPublicAddress(new IPAddress(v6[12..])); // NAT64 64:ff9b::/96
            if (Prefix(v6, 0x00, 0x64, 0xff, 0x9b, 0x00, 0x01)) return IsPublicAddress(new IPAddress(v6[12..])); // local-use NAT64 64:ff9b:1::/48
            if (Prefix(v6, 0x20, 0x02)) return IsPublicAddress(new IPAddress(v6[2..6])); // 6to4 2002::/16
            if (Prefix(v6, 0x20, 0x01, 0x00, 0x00)) return IsPublicAddress(new IPAddress(v6[12..].Select(x => (byte)~x).ToArray())); // Teredo 2001::/32: the client address is inverted
            if (v6.Take(12).All(x => x == 0) && !address.Equals(IPAddress.IPv6Loopback) && !address.Equals(IPAddress.IPv6Any)) return IsPublicAddress(new IPAddress(v6[12..])); // IPv4-compatible ::a.b.c.d
            if (v6.Take(8).All(x => x == 0) && v6[8] == 0xff && v6[9] == 0xff && v6[10] == 0 && v6[11] == 0) return IsPublicAddress(new IPAddress(v6[12..])); // ::ffff:0:a.b.c.d
        }
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None)) return false;
        var b = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return !(b[0] == 0 || b[0] == 10 || b[0] >= 224
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || (b[0] == 198 && b[1] is 18 or 19));
        }
        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal) return false;
        return true;
    }

}

using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace Dcms.Shared.Security;

/// <summary>
/// The caller's address as a key for per-address limits. An IPv6 address counts by its /64, the
/// block one client is usually given and can walk through freely, so it cannot multiply a limit by
/// rotating addresses; an IPv4-mapped one counts as the IPv4 address it is.
/// </summary>
public static class ClientAddress
{
    public static string Of(HttpContext http) => Of(http.Connection.RemoteIpAddress);

    public static string Of(IPAddress? ip)
    {
        if (ip is null) return "unknown";
        if (ip.IsIPv4MappedToIPv6) return ip.MapToIPv4().ToString();
        if (ip.AddressFamily != AddressFamily.InterNetworkV6) return ip.ToString();
        var bytes = ip.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }
}

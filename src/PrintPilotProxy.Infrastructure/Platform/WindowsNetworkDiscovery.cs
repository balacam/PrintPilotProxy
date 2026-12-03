using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.Infrastructure.Platform;

/// <summary>
/// Kept for source compatibility: the discovery was never Windows-specific. New code uses
/// <see cref="NetworkInterfaceDiscovery"/>.
/// </summary>
public class WindowsNetworkDiscovery : NetworkInterfaceDiscovery
{
}

/// <summary>
/// Usable local addresses per adapter, for the Auto and SpecificAdapter listener modes and the adapter list shown to
/// management clients. Built on <see cref="NetworkInterface"/>, which .NET implements on Windows (IP Helper), Linux
/// (getifaddrs and /sys/class/net) and macOS (getifaddrs). Adapter names are the OS names: "Ethernet" or "Wi-Fi" on
/// Windows, "eth0", "ens18", "wlp2s0" on Linux, "en0" on macOS; SpecificAdapter mode matches them as they are listed.
/// </summary>
public class NetworkInterfaceDiscovery : INetworkInterfaceDiscovery
{
    /// <summary>
    /// Up, or (off Windows) Unknown: Linux reports operstate "unknown" for links that carry traffic but have no carrier
    /// notion (tun/VPN, ppp, some virtual and container interfaces). Excluding them would leave a VPN-only server with
    /// no usable address in Auto mode. Windows behaviour is unchanged (Up only).
    /// </summary>
    public static bool IsOperational(NetworkInterface ni)
        => ni.OperationalStatus == OperationalStatus.Up ||
           (!OperatingSystem.IsWindows() && ni.OperationalStatus == OperationalStatus.Unknown);

    public Task<IEnumerable<DiscoveredNetworkInterface>> GetInterfacesAsync()
    {
        var interfaces = NetworkInterface.GetAllNetworkInterfaces()
            .Where(ni => IsOperational(ni) &&
                         ni.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(ni =>
            {
                var ipProps = ni.GetIPProperties();
                var addresses = ipProps.UnicastAddresses
                    .Select(ua => ua.Address)
                    .Where(IsUsableLocalAddress)
                    .ToList();

                int? ipv6Index = null;
                try
                {
                    if (ni.Supports(NetworkInterfaceComponent.IPv6))
                    {
                        ipv6Index = ipProps.GetIPv6Properties()?.Index;
                    }
                }
                catch
                {
                    // Adapter does not expose IPv6 properties on this host.
                }

                var isPrivate = addresses.Any(IsPrivateIp);
                if (addresses.Count == 0 && ni.OperationalStatus != OperationalStatus.Up)
                {
                    return null;
                }

                return (DiscoveredNetworkInterface?)new DiscoveredNetworkInterface
                {
                    Name = ni.Name,
                    Description = ni.Description,
                    InterfaceType = ni.NetworkInterfaceType.ToString(),
                    IsOperational = true,
                    IsPrivate = isPrivate,
                    Addresses = addresses.Select(a => a.ToString()).ToList(),
                    Ipv6InterfaceIndex = ipv6Index
                };
            })
            .Where(ni => ni is not null)
            .Select(ni => ni!);

        return Task.FromResult<IEnumerable<DiscoveredNetworkInterface>>(interfaces.ToList());
    }

    public async Task<IEnumerable<IPAddress>> GetUsablePrivateIpAddressesAsync()
    {
        var interfaces = await GetInterfacesAsync();
        return interfaces
            // The historical interface name is kept for binary compatibility.
            // Automatic mode intentionally supports any usable local address,
            // including networks that do not use RFC1918 IPv4 ranges.
            .SelectMany(ni => ni.Addresses)
            .Select(addrStr => IPAddress.TryParse(addrStr, out var ip) ? ip : null)
            .Where(ip => ip != null && IsUsableLocalAddress(ip))
            .Select(ip => ip!)
            .ToList();
    }

    private static bool IsUsableLocalAddress(IPAddress ipAddress)
    {
        if (IPAddress.Any.Equals(ipAddress) || IPAddress.IPv6Any.Equals(ipAddress) ||
            IPAddress.None.Equals(ipAddress) || IPAddress.IPv6None.Equals(ipAddress) ||
            IPAddress.IsLoopback(ipAddress) || ipAddress.IsIPv6Multicast)
        {
            return false;
        }

        return ipAddress.AddressFamily switch
        {
            System.Net.Sockets.AddressFamily.InterNetwork => IsUsableIpv4Address(ipAddress.GetAddressBytes()),
            System.Net.Sockets.AddressFamily.InterNetworkV6 => !ipAddress.IsIPv6LinkLocal,
            _ => false
        };
    }

    private static bool IsUsableIpv4Address(byte[] bytes)
        => bytes[0] is not (>= 224 and <= 239) && !(bytes[0] == 169 && bytes[1] == 254);

    private static bool IsPrivateIp(IPAddress ipAddress)
    {
        if (ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            byte[] v6Bytes = ipAddress.GetAddressBytes();
            // Unique Local Addresses (fc00::/7, typically fd00::/8)
            return (v6Bytes[0] & 0xfe) == 0xfc;
        }

        if (ipAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;

        byte[] ipBytes = ipAddress.GetAddressBytes();
        
        // 10.0.0.0/8
        if (ipBytes[0] == 10) return true;
        
        // 172.16.0.0/12
        if (ipBytes[0] == 172 && ipBytes[1] >= 16 && ipBytes[1] <= 31) return true;
        
        // 192.168.0.0/16
        if (ipBytes[0] == 192 && ipBytes[1] == 168) return true;
        
        return false;
    }
}

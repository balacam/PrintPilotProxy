using System.Net;
using System.Net.Sockets;

namespace PrintPilotProxy.Core.Validation;

/// <summary>
/// One allow-list entry (a single IP address or a CIDR range) parsed once, so matching a request does not parse the
/// entry string again. <see cref="Matches"/> gives exactly the result of
/// <see cref="NetworkValidator.IsMatch(IPAddress, string)"/> for the entry it was parsed from, including its quirks:
/// IPv4-mapped IPv6 addresses are compared as IPv4 on both sides, a single address compares with
/// <see cref="IPAddress.Equals(object)"/> (so an IPv6 scope id must match too) while a CIDR range compares only the
/// prefix bits, and the parts of a CIDR entry are parsed untrimmed exactly as <c>IsInCidrRange</c> does.
/// </summary>
public sealed class IpAddressRule
{
    // Exactly one of the two forms is set.
    private readonly IPAddress? _exact;
    private readonly byte[]? _network;
    private readonly AddressFamily _networkFamily;
    private readonly int _prefixLength;

    private IpAddressRule(IPAddress exact)
    {
        _exact = exact;
    }

    private IpAddressRule(IPAddress network, int prefixLength)
    {
        _network = network.GetAddressBytes();
        _networkFamily = network.AddressFamily;
        _prefixLength = prefixLength;
    }

    /// <summary>The entry text this rule was parsed from.</summary>
    public string Source { get; private init; } = string.Empty;

    /// <summary>
    /// Parses an entry. Returns <c>null</c> for an entry that <see cref="NetworkValidator.IsMatch(IPAddress, string)"/>
    /// can never match (empty, unparsable, or a prefix length outside its address family's range).
    /// </summary>
    public static IpAddressRule? TryCreate(string? ipOrCidr)
    {
        if (string.IsNullOrWhiteSpace(ipOrCidr))
        {
            return null;
        }

        var slashIndex = ipOrCidr.IndexOf('/');
        if (slashIndex < 0)
        {
            return IPAddress.TryParse(ipOrCidr.Trim(), out var exact)
                ? new IpAddressRule(NetworkValidator.NormalizeIp(exact)) { Source = ipOrCidr }
                : null;
        }

        // Same slicing and parsing as NetworkValidator.IsInCidrRange: no trimming of either part.
        if (!IPAddress.TryParse(ipOrCidr[..slashIndex], out var networkAddress) ||
            !int.TryParse(ipOrCidr[(slashIndex + 1)..], out var prefixLength))
        {
            return null;
        }

        networkAddress = NetworkValidator.NormalizeIp(networkAddress);

        // IsInCidrRange only compares addresses of the network's family and checks the prefix against that family's
        // maximum, so an out-of-range prefix never matches anything.
        var maxPrefix = networkAddress.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
        if (prefixLength < 0 || prefixLength > maxPrefix)
        {
            return null;
        }

        return new IpAddressRule(networkAddress, prefixLength) { Source = ipOrCidr };
    }

    /// <summary>Whether <paramref name="address"/> matches this entry.</summary>
    public bool Matches(IPAddress address)
    {
        address = NetworkValidator.NormalizeIp(address);
        if (_exact is not null)
        {
            return address.Equals(_exact);
        }

        if (address.AddressFamily != _networkFamily)
        {
            return false;
        }

        Span<byte> addressBytes = stackalloc byte[16];
        if (!address.TryWriteBytes(addressBytes, out var length) || length != _network!.Length)
        {
            return false;
        }

        var fullBytes = _prefixLength / 8;
        var remainingBits = _prefixLength % 8;
        for (var i = 0; i < fullBytes; i++)
        {
            if (addressBytes[i] != _network[i])
            {
                return false;
            }
        }

        if (remainingBits > 0 && fullBytes < length)
        {
            var mask = (byte)(0xFF << (8 - remainingBits));
            if ((addressBytes[fullBytes] & mask) != (_network[fullBytes] & mask))
            {
                return false;
            }
        }

        return true;
    }
}

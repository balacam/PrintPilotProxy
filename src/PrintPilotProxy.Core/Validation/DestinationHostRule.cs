using System.Globalization;
using System.Net;

namespace PrintPilotProxy.Core.Validation;

/// <summary>
/// One entry of <c>Security.AllowedDestinationHosts</c> (PX-05): an exact host name, a <c>*.example.com</c> wildcard
/// (any subdomain, not the apex itself), a single IP address or a CIDR range.
/// <para>
/// Matching is on the host the client asked for, never on what it resolves to. A name entry matches only that name
/// (case-insensitive, a trailing dot ignored, internationalised names compared in their punycode form); an IP or CIDR
/// entry matches only a request that names a literal IP address. Nothing here resolves DNS, so a name entry does not
/// cover the IP it points to and does not stop that name from resolving to an internal address.
/// </para>
/// </summary>
public sealed class DestinationHostRule
{
    private readonly string? _exactName;
    private readonly string? _wildcardSuffix; // ".example.com"
    private readonly IpAddressRule? _address;

    private DestinationHostRule(string? exactName, string? wildcardSuffix, IpAddressRule? address)
    {
        _exactName = exactName;
        _wildcardSuffix = wildcardSuffix;
        _address = address;
    }

    /// <summary>Parses an entry; <c>false</c> (with a reason) when it is none of the supported forms.</summary>
    public static bool TryCreate(string? entry, out DestinationHostRule? rule, out string? error)
    {
        rule = null;
        error = null;
        if (string.IsNullOrWhiteSpace(entry))
        {
            error = "an empty entry";
            return false;
        }

        var value = entry.Trim();
        if (value.Contains('/'))
        {
            var cidr = NetworkValidator.IsValidCidr(value) ? IpAddressRule.TryCreate(value) : null;
            if (cidr is null)
            {
                error = $"'{entry}' is not a valid CIDR range";
                return false;
            }

            rule = new DestinationHostRule(null, null, cidr);
            return true;
        }

        var unbracketed = StripBrackets(value);
        if (IPAddress.TryParse(unbracketed, out _) && IpAddressRule.TryCreate(unbracketed) is { } single)
        {
            rule = new DestinationHostRule(null, null, single);
            return true;
        }

        var isWildcard = value.StartsWith("*.", StringComparison.Ordinal);
        var name = NormalizeName(isWildcard ? value[2..] : value);
        if (name is null || name.Contains('*') || Uri.CheckHostName(name) != UriHostNameType.Dns)
        {
            error = $"'{entry}' is not a host name, a *.domain wildcard, an IP address or a CIDR range";
            return false;
        }

        rule = isWildcard
            ? new DestinationHostRule(null, "." + name, null)
            : new DestinationHostRule(name, null, null);
        return true;
    }

    /// <summary>
    /// Whether the requested host matches. <paramref name="requestedHost"/> is the host part of the request URI
    /// (brackets around an IPv6 literal are allowed).
    /// </summary>
    public bool Matches(string requestedHost, IPAddress? requestedAddress)
    {
        if (_address is not null)
        {
            return requestedAddress is not null && _address.Matches(requestedAddress);
        }

        if (requestedAddress is not null)
        {
            return false;
        }

        if (_exactName is not null)
        {
            return string.Equals(requestedHost, _exactName, StringComparison.OrdinalIgnoreCase);
        }

        return requestedHost.Length > _wildcardSuffix!.Length &&
               requestedHost.EndsWith(_wildcardSuffix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Brings a requested host into the form the rules compare against: no IPv6 brackets, no trailing dot, punycode
    /// for an internationalised name. Returns the literal IP address when the host is one.
    /// </summary>
    public static (string Host, IPAddress? Address) NormalizeRequestedHost(string? host)
    {
        var value = StripBrackets((host ?? string.Empty).Trim());
        if (IPAddress.TryParse(value, out var address))
        {
            return (value, address);
        }

        return (NormalizeName(value) ?? value, null);
    }

    private static string StripBrackets(string value)
        => value.Length > 2 && value[0] == '[' && value[^1] == ']' ? value[1..^1] : value;

    private static string? NormalizeName(string value)
    {
        var name = value.EndsWith('.') ? value[..^1] : value;
        if (name.Length == 0)
        {
            return null;
        }

        try
        {
            // Uri.IdnHost reports internationalised names in punycode; entries are brought to the same form.
            // IdnMapping instances are not documented as thread-safe, and this path is rare (non-ASCII names only).
            return (name.Any(c => c > 127) ? new IdnMapping().GetAscii(name) : name).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

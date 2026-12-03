using System.Collections.Generic;
using System.Linq;
using System.Net;
using FluentAssertions;
using PrintPilotProxy.Core.Validation;
using Xunit;

namespace PrintPilotProxy.Core.Tests.Validation;

/// <summary>
/// The pre-parsed rule behind the lock-free ACL must answer exactly as NetworkValidator.IsMatch does for the same
/// entry string, quirks included. The grid below is compared entry by entry, address by address.
/// </summary>
public class IpAddressRuleTests
{
    private static readonly string?[] Entries =
    {
        null, "", "   ", "not-an-ip", "192.168.1.300", "1.2.3",
        "192.168.1.100", " 192.168.1.100 ", "10.0.0.0/8", "10.0.0.0/24", "10.0.0.7/24", "10.0.0.0/33", "10.0.0.0/-1",
        "10.0.0.0/0", "0.0.0.0/0", "10.0.0.0/+8", " 10.0.0.0/8", "10.0.0.0 /8", "10.0.0.0/ 8", "10.0.0.0/8 ",
        "10.0.0.1/24/1", "10.0.0.0/abc", "/24", "10.0.0.0/", "192.168.1.0/25", "192.168.1.128/25", "172.16.0.0/12",
        "::1", "::/0", "2001:db8::/32", "2001:db8::1", "2001:db8::/129", "fe80::1", "fe80::1%3", "fe80::/10",
        "::ffff:192.168.1.5", "::ffff:192.168.1.0/120", "::ffff:10.0.0.0/104", "::ffff:10.0.0.0/8", "127.0.0.1/32",
        "255.255.255.255/31"
    };

    private static readonly string[] Addresses =
    {
        "192.168.1.100", "192.168.1.101", "192.168.1.5", "192.168.1.200", "10.0.0.1", "10.0.0.7", "10.255.255.255",
        "11.0.0.1", "172.20.1.1", "1.2.0.3", "0.0.0.0", "127.0.0.1", "255.255.255.254", "255.255.255.255",
        "::1", "2001:db8::1", "2001:db8:1::5", "2001:db9::1", "fe80::1", "fe80::1%3", "fe80::1%4", "fe80::abcd",
        "::ffff:192.168.1.5", "::ffff:192.168.1.100", "::ffff:10.0.0.1", "::", "::ffff:0.0.0.0"
    };

    public static IEnumerable<object?[]> Grid()
        => from entry in Entries from address in Addresses select new object?[] { entry, address };

    [Theory]
    [MemberData(nameof(Grid))]
    public void Matches_AgreesWithNetworkValidatorIsMatch(string? entry, string address)
    {
        var ip = IPAddress.Parse(address);
        var expected = NetworkValidator.IsMatch(ip, entry!);

        var rule = IpAddressRule.TryCreate(entry);

        (rule?.Matches(ip) ?? false).Should().Be(expected, $"entry '{entry}' and address {address}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("10.0.0.0/33")]
    [InlineData("2001:db8::/129")]
    [InlineData("::ffff:10.0.0.0/104")] // the network is compared as IPv4, so its prefix must fit 32 bits
    public void TryCreate_EntryThatCanNeverMatch_ReturnsNull(string? entry)
    {
        IpAddressRule.TryCreate(entry).Should().BeNull();
    }

    [Fact]
    public void SingleAddress_ComparesTheIpv6ScopeToo()
    {
        // IPAddress.Equals compares the scope id, so does IsMatch, so does the rule.
        var rule = IpAddressRule.TryCreate("fe80::1%3")!;
        rule.Matches(IPAddress.Parse("fe80::1%3")).Should().BeTrue();
        rule.Matches(IPAddress.Parse("fe80::1%4")).Should().BeFalse();
    }

    [Fact]
    public void Cidr_IgnoresTheIpv6Scope()
    {
        IpAddressRule.TryCreate("fe80::/10")!.Matches(IPAddress.Parse("fe80::1%4")).Should().BeTrue();
    }

    [Fact]
    public void Ipv4MappedClient_MatchesIpv4Entries()
    {
        IpAddressRule.TryCreate("192.168.1.0/24")!.Matches(IPAddress.Parse("::ffff:192.168.1.5")).Should().BeTrue();
        IpAddressRule.TryCreate("192.168.1.5")!.Matches(IPAddress.Parse("::ffff:192.168.1.5")).Should().BeTrue();
    }
}

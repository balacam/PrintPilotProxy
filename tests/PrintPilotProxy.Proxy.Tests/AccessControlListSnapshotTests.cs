using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;
using Xunit;

namespace PrintPilotProxy.Proxy.Tests;

/// <summary>The lock-free, pre-parsed access control list: same answers as before, plus the destination host list.</summary>
public class AccessControlListSnapshotTests
{
    private static ProxyConfiguration AllowList(params (string Entry, bool Enabled)[] clients)
    {
        var config = new ProxyConfiguration();
        config.ClientAccess.Mode = ClientAccessMode.AllowList;
        config.ClientAccess.AllowedClients = clients
            .Select((c, i) => new AllowedClient { Name = $"c{i}", IpOrCidr = c.Entry, Enabled = c.Enabled })
            .ToList();
        return config;
    }

    [Fact]
    public void IsAllowed_AgreesWithNetworkValidator_ForEveryEnabledEntry()
    {
        var entries = new[] { "192.168.1.0/24", "10.1.2.3", "::ffff:172.16.0.9", "2001:db8::/48", "fe80::1%7", "bogus", "10.0.0.0/40" };
        var addresses = new[] { "192.168.1.77", "::ffff:192.168.1.77", "10.1.2.3", "10.1.2.4", "172.16.0.9", "2001:db8:0:1::1", "2001:db8:1::1", "fe80::1%7", "fe80::1", "8.8.8.8" };
        var acl = new AccessControlList(AllowList(entries.Select(e => (e, true)).ToArray()));

        foreach (var address in addresses.Select(IPAddress.Parse))
        {
            var expected = entries.Any(entry => NetworkValidator.IsMatch(address, entry));
            acl.IsAllowed(address).Should().Be(expected, $"address {address}");
        }
    }

    [Fact]
    public void NeverRefreshed_DeniesClients()
    {
        var acl = new AccessControlList();

        acl.IsAllowed(IPAddress.Parse("203.0.113.1")).Should().BeFalse("the service has yet to load an allow list");
        acl.IsDestinationPortAllowed(443).Should().BeTrue();
        acl.IsDestinationPortAllowed(587).Should().BeFalse("the initial port list was 80 and 443");
        acl.IsDestinationHostAllowed("anything.example").Should().BeTrue();
    }

    [Fact]
    public void OnlyInvalidEntries_DenyEveryone()
    {
        var acl = new AccessControlList(AllowList(("not-an-ip", true), ("10.0.0.0/99", true)));

        acl.IsAllowed(IPAddress.Parse("10.0.0.1")).Should().BeFalse();
    }

    [Fact]
    public void MissingSecuritySection_KeepsTheOldPortDefaults()
    {
        var config = new ProxyConfiguration { Security = null! };

        var acl = new AccessControlList(config);

        acl.IsDestinationPortAllowed(80).Should().BeTrue();
        acl.IsDestinationPortAllowed(443).Should().BeTrue();
        acl.IsDestinationPortAllowed(587).Should().BeFalse();
        acl.IsDestinationHostAllowed("anything.example").Should().BeTrue();
    }

    [Fact]
    public void Refresh_TakesASnapshot_LaterConfigurationEditsNeedAnotherRefresh()
    {
        var config = AllowList(("192.168.1.10", true));
        config.Security.DestinationPortRestrictionsEnabled = true;
        config.Security.AllowedDestinationPorts = new List<int> { 443 };
        var acl = new AccessControlList(config);

        config.ClientAccess.AllowedClients[0].Enabled = false;
        config.Security.AllowedDestinationPorts.Add(25);

        acl.IsAllowed(IPAddress.Parse("192.168.1.10")).Should().BeTrue();
        acl.IsDestinationPortAllowed(25).Should().BeFalse();

        acl.Refresh(config);
        acl.IsAllowed(IPAddress.Parse("192.168.1.10")).Should().BeFalse();
        acl.IsDestinationPortAllowed(25).Should().BeTrue();
    }

    [Fact]
    public void DestinationHosts_OffByDefault_AnyHostAllowed()
    {
        var config = new ProxyConfiguration();
        config.Security.AllowedDestinationHosts = new List<string> { "smtp.example.com" };

        new AccessControlList(config).IsDestinationHostAllowed("intranet.local").Should().BeTrue();
    }

    [Theory]
    [InlineData("smtp.office365.com", true)]
    [InlineData("SMTP.OFFICE365.COM", true)]
    [InlineData("eu.smtp.sendgrid.net", true)]
    [InlineData("sendgrid.net", false)]
    [InlineData("203.0.113.10", true)]
    [InlineData("198.51.100.77", true)]
    [InlineData("[2001:db8::1]", true)]
    [InlineData("intranet.local", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("", false)]
    public void DestinationHosts_Enabled_OnlyListedHostsAllowed(string host, bool expected)
    {
        var config = new ProxyConfiguration();
        config.Security.DestinationHostRestrictionsEnabled = true;
        config.Security.AllowedDestinationHosts = new List<string>
        {
            "smtp.office365.com", "*.sendgrid.net", "203.0.113.10", "198.51.100.0/24", "2001:db8::/32", "not a host"
        };

        new AccessControlList(config).IsDestinationHostAllowed(host).Should().Be(expected);
    }

    [Fact]
    public async Task ConcurrentRefreshAndChecks_SeeOneRuleSetOrTheOther()
    {
        var open = AllowList(("10.0.0.0/8", true));
        var closed = AllowList(("192.168.0.0/16", true));
        var acl = new AccessControlList(open);
        using var cts = new CancellationTokenSource(System.TimeSpan.FromMilliseconds(300));

        var writer = Task.Run(() =>
        {
            var flip = false;
            while (!cts.IsCancellationRequested)
            {
                acl.Refresh((flip = !flip) ? closed : open);
            }
        });
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            var a = IPAddress.Parse("10.1.1.1");
            var b = IPAddress.Parse("192.168.1.1");
            while (!cts.IsCancellationRequested)
            {
                // Each check reads one whole snapshot; across the two calls either rule set may be in force.
                var either = acl.IsAllowed(a) | acl.IsAllowed(b);
                System.GC.KeepAlive(either);
            }
        })).ToArray();

        await Task.WhenAll(readers.Append(writer));
    }
}

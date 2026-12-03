using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Infrastructure.Platform;
using Xunit;

namespace PrintPilotProxy.Infrastructure.Tests.Platform;

/// <summary>
/// The service's firewall rules: inbound TCP on the listener port and inbound UDP 37421, for the service executable.
/// Verified on the rule objects and the generated netsh command line only; the machine's firewall is never touched.
/// </summary>
public class ManagedFirewallRulesTests
{
    private const string ServiceExe = @"C:\Program Files\PrintPilotProxy\PrintPilotProxy.Service.exe";

    private static ProxyConfiguration Config(int port = 3128)
    {
        var config = new ProxyConfiguration();
        config.Listener.Port = port;
        config.ClientAccess.Mode = ClientAccessMode.AllowList;
        config.ClientAccess.AllowedClients = new List<AllowedClient>
        {
            new() { Name = "Office", IpOrCidr = "192.168.10.0/24", Enabled = true },
            new() { Name = "Old", IpOrCidr = "192.168.20.5", Enabled = false },
            new() { Name = "Printer", IpOrCidr = "10.0.0.7", Enabled = true }
        };
        return config;
    }

    [Fact]
    public void Build_GivesTcpOnTheListenerPortAndUdpDiscovery()
    {
        var rules = ManagedFirewallRules.Build(Config(), ServiceExe);

        rules.Should().HaveCount(2);
        var proxy = rules.Single(r => r.Name == FirewallRuleNames.ManagedRule);
        proxy.Protocol.Should().Be("TCP");
        proxy.Port.Should().Be(3128);
        var discovery = rules.Single(r => r.Name == FirewallRuleNames.DiscoveryRule);
        discovery.Protocol.Should().Be("UDP");
        discovery.Port.Should().Be(37421);

        foreach (var rule in rules)
        {
            rule.Direction.Should().Be("Inbound");
            rule.Action.Should().Be("Allow");
            rule.Program.Should().Be(ServiceExe);
            // Every profile on purpose: many customer LANs are classified Public.
            rule.Profile.Should().Be("Any");
            rule.RemoteAddresses.Should().Equal("192.168.10.0/24", "10.0.0.7");
            rule.LocalAddresses.Should().BeEmpty();
            rule.InterfaceScope.Should().Be("Any");
        }
    }

    [Fact]
    public void Build_FollowsAListenerPortChange()
    {
        ManagedFirewallRules.Build(Config(8080), ServiceExe)
            .Single(r => r.Name == FirewallRuleNames.ManagedRule).Port.Should().Be(8080);
    }

    [Fact]
    public void Build_AllowAll_HasNoRemoteScope_AndKeepsTheInterfaceScope()
    {
        var config = Config();
        config.ClientAccess.Mode = ClientAccessMode.AllowAll;
        config.Firewall.InterfaceScope = "LAN";

        var rules = ManagedFirewallRules.Build(config, ServiceExe);

        rules.Should().OnlyContain(r => r.RemoteAddresses.Count == 0 && r.InterfaceScope == "LAN");
    }

    [Fact]
    public void NetshArguments_ProxyRule_IsTcpOnThePort_ForTheServiceOnly()
    {
        var rule = ManagedFirewallRules.Build(Config(), ServiceExe).Single(r => r.Name == FirewallRuleNames.ManagedRule);

        WindowsFirewallManager.BuildAddRuleArguments(rule).Should().Be(
            "advfirewall firewall add rule name=\"PrintPilotProxy\" dir=in action=allow protocol=TCP localport=3128 " +
            $"program=\"{ServiceExe}\" remoteip=\"192.168.10.0/24,10.0.0.7\" localip=\"any\" interfacetype=any profile=any enable=yes");
    }

    [Fact]
    public void NetshArguments_DiscoveryRule_IsUdp37421()
    {
        var config = Config();
        config.ClientAccess.Mode = ClientAccessMode.AllowAll;
        var rule = ManagedFirewallRules.Build(config, ServiceExe).Single(r => r.Name == FirewallRuleNames.DiscoveryRule);

        WindowsFirewallManager.BuildAddRuleArguments(rule).Should().Be(
            "advfirewall firewall add rule name=\"PrintPilotProxy Discovery (UDP-In)\" dir=in action=allow protocol=UDP localport=37421 " +
            $"program=\"{ServiceExe}\" remoteip=\"any\" localip=\"any\" interfacetype=any profile=any enable=yes");
    }

    [Fact]
    public void NetshArguments_NeverAllowEveryProtocol()
    {
        foreach (var rule in ManagedFirewallRules.Build(Config(), ServiceExe))
        {
            WindowsFirewallManager.BuildAddRuleArguments(rule).Should().NotContain("protocol=any");
        }
    }
}

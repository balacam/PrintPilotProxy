using PrintPilotProxy.Core.Constants;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.Infrastructure.Platform;

/// <summary>
/// The inbound Windows Firewall rules the service keeps for itself: TCP on the configured listener port (the proxy)
/// and UDP on the discovery port. Both are scoped to the service executable, to the enabled allow-list entries in
/// AllowList mode (any remote address otherwise), to the configured interface type, and to every firewall profile.
/// <para>
/// Every profile on purpose: Windows classifies many hospital and bank LANs as Public, and a rule limited to Private
/// or Domain would silently cut those proxies off. Up to 1.0.2 a single rule named <see cref="FirewallRuleNames.ManagedRule"/>
/// allowed every protocol and port for the executable; the first time the service applies its firewall configuration
/// the rule is replaced by name, so an upgrade narrows it without manual steps.
/// </para>
/// </summary>
public static class ManagedFirewallRules
{
    /// <summary>The rules for <paramref name="configuration"/>, for the executable at <paramref name="programPath"/>.</summary>
    public static IReadOnlyList<FirewallRule> Build(ProxyConfiguration configuration, string? programPath)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var remoteAddresses = configuration.ClientAccess.Mode == ClientAccessMode.AllowList
            ? configuration.ClientAccess.AllowedClients
                .Where(client => client.Enabled)
                .Select(client => client.IpOrCidr)
                .ToList()
            : new List<string>();

        FirewallRule Rule(string name, string protocol, int port) => new()
        {
            Name = name,
            Protocol = protocol,
            Port = port,
            Direction = "Inbound",
            Action = "Allow",
            Profile = "Any",
            LocalAddresses = new List<string>(),
            RemoteAddresses = new List<string>(remoteAddresses),
            InterfaceScope = configuration.Firewall.InterfaceScope,
            Program = programPath
        };

        return new[]
        {
            Rule(FirewallRuleNames.ManagedRule, "TCP", configuration.Listener.Port),
            // Discovery answers the same clients as the proxy, so it gets the same remote scope.
            Rule(FirewallRuleNames.DiscoveryRule, "UDP", DiscoveryConstants.DefaultUdpPort)
        };
    }
}

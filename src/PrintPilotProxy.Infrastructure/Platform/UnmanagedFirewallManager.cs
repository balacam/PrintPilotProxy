using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;

namespace PrintPilotProxy.Infrastructure.Platform;

/// <summary>
/// Linux and macOS: the service does not touch iptables, nftables, firewalld, ufw or pf. Those are owned by the
/// distribution or by configuration management, and a service that rewrites them would fight both. The administrator
/// opens TCP on the listener port and UDP 37421 once (commands in docs/LINUX.md); this manager says so instead of
/// pretending a rule was created.
/// </summary>
public sealed class UnmanagedFirewallManager : IPlatformFirewallManager, IUnmanagedFirewall
{
    public const string Reason =
        "PrintPilotProxy does not manage the firewall on this platform. Open TCP on the listener port (default 3128) and UDP 37421 for the allowed clients with the system's own firewall tool; see docs/LINUX.md (Firewall).";

    public string NotManagedReason => Reason;

    /// <summary>False: the service skips firewall synchronisation entirely, as it does for an unprivileged Windows process.</summary>
    public bool HasPermission => false;

    public Task<bool> CreateRuleAsync(FirewallRule rule, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<bool> RemoveRuleAsync(string ruleName, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<FirewallStatus> GetStatusAsync(string ruleName, CancellationToken cancellationToken = default)
        => Task.FromResult(new FirewallStatus
        {
            FirewallEnabled = false,
            RuleExists = false,
            Managed = false,
            ErrorMessage = Reason
        });
}

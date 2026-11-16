using System.Collections.Frozen;
using System.Net;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;

namespace PrintPilotProxy.Proxy;

/// <summary>
/// Thread-safe implementation of IAccessControlList.
/// Evaluates whether a client IP, destination port and destination host are authorized
/// to use the proxy based on the configured rules.
/// <para>
/// Every request is checked, so the checks take no lock and parse nothing: <see cref="Refresh"/> builds an immutable
/// snapshot with the entries already parsed and swaps it in with one reference write. A request sees either the old
/// or the new rules, never a mix. The snapshot copies the configuration, so changing the configuration object after
/// <see cref="Refresh"/> has no effect until the next <see cref="Refresh"/>.
/// </para>
/// </summary>
public sealed class AccessControlList : IAccessControlList
{
    private sealed record Snapshot(
        ClientAccessMode ClientAccessMode,
        IpAddressRule[] AllowedClients,
        bool DestinationPortRestrictionsEnabled,
        FrozenSet<int> AllowedDestinationPorts,
        bool DestinationHostRestrictionsEnabled,
        DestinationHostRule[] AllowedDestinationHosts);

    // The state of a list that was never refreshed: what the previous lock-based implementation started with.
    private static readonly Snapshot Initial = new(
        ClientAccessMode.AllowAll,
        Array.Empty<IpAddressRule>(),
        DestinationPortRestrictionsEnabled: true,
        new[] { 80, 443 }.ToFrozenSet(),
        DestinationHostRestrictionsEnabled: false,
        Array.Empty<DestinationHostRule>());

    private volatile Snapshot _snapshot = Initial;

    /// <summary>
    /// Initializes a new instance of AccessControlList.
    /// </summary>
    public AccessControlList()
    {
    }

    /// <summary>
    /// Initializes a new instance of AccessControlList with the provided configuration.
    /// </summary>
    public AccessControlList(ProxyConfiguration configuration)
    {
        Refresh(configuration);
    }

    /// <inheritdoc />
    public bool IsAllowed(IPAddress clientAddress)
    {
        var snapshot = _snapshot;
        if (snapshot.ClientAccessMode == ClientAccessMode.AllowAll)
            return true;

        foreach (var rule in snapshot.AllowedClients)
        {
            if (rule.Matches(clientAddress))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public bool IsDestinationPortAllowed(int port)
    {
        var snapshot = _snapshot;
        return !snapshot.DestinationPortRestrictionsEnabled || snapshot.AllowedDestinationPorts.Contains(port);
    }

    /// <inheritdoc />
    public bool IsDestinationHostAllowed(string host)
    {
        var snapshot = _snapshot;
        if (!snapshot.DestinationHostRestrictionsEnabled)
            return true;

        var (normalizedHost, address) = DestinationHostRule.NormalizeRequestedHost(host);
        foreach (var rule in snapshot.AllowedDestinationHosts)
        {
            if (rule.Matches(normalizedHost, address))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public void Refresh(ProxyConfiguration configuration)
    {
        // Disabled clients and entries that can never match are dropped here; matching the rest gives the same answer
        // NetworkValidator.IsMatch gives for the entry string (see IpAddressRule).
        var clients = (configuration.ClientAccess.AllowedClients ?? new List<AllowedClient>())
            .Where(client => client.Enabled)
            .Select(client => IpAddressRule.TryCreate(client.IpOrCidr))
            .Where(rule => rule is not null)
            .Select(rule => rule!)
            .ToArray();

        var hosts = new List<DestinationHostRule>();
        foreach (var entry in configuration.Security?.AllowedDestinationHosts ?? new List<string>())
        {
            // Invalid entries are refused by ConfigurationValidator; one that slips through simply never matches.
            if (DestinationHostRule.TryCreate(entry, out var rule, out _))
            {
                hosts.Add(rule!);
            }
        }

        _snapshot = new Snapshot(
            configuration.ClientAccess.Mode,
            clients,
            configuration.Security?.DestinationPortRestrictionsEnabled ?? true,
            (configuration.Security?.AllowedDestinationPorts ?? new List<int> { 80, 443 }).ToFrozenSet(),
            configuration.Security?.DestinationHostRestrictionsEnabled ?? false,
            hosts.ToArray());
    }
}

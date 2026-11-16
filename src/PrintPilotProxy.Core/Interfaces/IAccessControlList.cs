using System.Net;

namespace PrintPilotProxy.Core.Interfaces;

/// <summary>
/// Evaluates whether a client IP is authorized to use the proxy
/// based on the configured ACL rules.
/// </summary>
public interface IAccessControlList
{
    /// <summary>
    /// Returns whether the specified client IP is allowed to use the proxy.
    /// </summary>
    bool IsAllowed(IPAddress clientAddress);

    /// <summary>
    /// Returns whether the specified destination port is allowed.
    /// </summary>
    bool IsDestinationPortAllowed(int port);

    /// <summary>
    /// Returns whether the requested destination host is allowed: always true while
    /// <c>Security.DestinationHostRestrictionsEnabled</c> is off, otherwise true only when the host matches an entry of
    /// <c>Security.AllowedDestinationHosts</c>. <paramref name="host"/> is the host the client asked for; it is never
    /// resolved.
    /// </summary>
    bool IsDestinationHostAllowed(string host);

    /// <summary>
    /// Refreshes the ACL from the current configuration.
    /// </summary>
    void Refresh(Models.ProxyConfiguration configuration);
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Constants;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;

namespace PrintPilotProxy.Infrastructure.Discovery;

/// <summary>
/// Implements the PrintPilotProxy LAN Discovery Service coordinating transports, dynamic interface routing,
/// instance identity, and versioned discovery responses.
/// </summary>
public sealed class ProxyDiscoveryService : IProxyDiscoveryService
{
    private readonly ILogger<ProxyDiscoveryService> _logger;
    private readonly IProxyDiscoveryTransport _transport;
    private readonly IProxyEngine _proxyEngine;
    private readonly IConfigurationManager _configManager;
    private readonly INetworkInterfaceDiscovery _networkDiscovery;
    private readonly IProxyInstanceProvider _instanceProvider;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private bool _isRunning;
    private long _totalRequestsReceived;
    private long _totalResponsesSent;
    private DateTimeOffset? _lastRequestReceivedAt;
    private string? _lastError;

    public event EventHandler<DiscoveryRequestEventArgs>? RequestReceived;
    public event EventHandler<DiscoveryResponseEventArgs>? ResponseSent;

    public bool IsRunning => _isRunning;

    public ProxyDiscoveryService(
        IProxyDiscoveryTransport transport,
        IProxyEngine proxyEngine,
        IConfigurationManager configManager,
        INetworkInterfaceDiscovery networkDiscovery,
        IProxyInstanceProvider instanceProvider,
        ILogger<ProxyDiscoveryService>? logger = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _proxyEngine = proxyEngine ?? throw new ArgumentNullException(nameof(proxyEngine));
        _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
        _networkDiscovery = networkDiscovery ?? throw new ArgumentNullException(nameof(networkDiscovery));
        _instanceProvider = instanceProvider ?? throw new ArgumentNullException(nameof(instanceProvider));
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ProxyDiscoveryService>.Instance;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            if (_isRunning)
            {
                return;
            }

            _logger.LogInformation("Starting PrintPilotProxy discovery service...");
            await _transport.StartAsync(HandleDiscoveryRequestAsync, cancellationToken);
            _isRunning = true;
            _logger.LogInformation("PrintPilotProxy discovery service started successfully on transport {TransportName}.", _transport.TransportName);
        }
        catch (Exception ex)
        {
            _isRunning = false;
            _lastError = ex.Message;
            _logger.LogError(ex, "Failed to start PrintPilotProxy discovery service.");
            throw;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            if (!_isRunning)
            {
                return;
            }

            _logger.LogInformation("Stopping PrintPilotProxy discovery service...");
            await _transport.StopAsync(cancellationToken);
            _isRunning = false;
            _logger.LogInformation("PrintPilotProxy discovery service stopped.");
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _logger.LogWarning(ex, "Error while stopping PrintPilotProxy discovery service.");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public DiscoveryStatus GetStatus()
    {
        return new DiscoveryStatus
        {
            IsRunning = _isRunning && _transport.IsRunning,
            Port = _transport.Port,
            TotalRequestsReceived = Interlocked.Read(ref _totalRequestsReceived),
            TotalResponsesSent = Interlocked.Read(ref _totalResponsesSent),
            LastRequestReceivedAt = _lastRequestReceivedAt,
            LastError = _lastError
        };
    }

    public async Task<DiscoveryResponse?> HandleDiscoveryRequestAsync(DiscoveryRequest request, IPEndPoint clientEndPoint)
    {
        try
        {
            Interlocked.Increment(ref _totalRequestsReceived);
            _lastRequestReceivedAt = DateTimeOffset.UtcNow;

            // Validate service name and action
            if (!string.Equals(request.Service, DiscoveryConstants.ServiceName, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug("Ignored discovery request for unknown service '{Service}' from {ClientEndPoint}.", request.Service, clientEndPoint);
                return null;
            }

            if (!string.Equals(request.Request, DiscoveryConstants.DiscoverRequestAction, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug("Ignored discovery request with unknown action '{Action}' from {ClientEndPoint}.", request.Request, clientEndPoint);
                return null;
            }

            if (request.ProtocolVersion < 1)
            {
                _logger.LogDebug("Ignored discovery request with unsupported protocol version {Version} from {ClientEndPoint}.", request.ProtocolVersion, clientEndPoint);
                return null;
            }

            RequestReceived?.Invoke(this, new DiscoveryRequestEventArgs(request, clientEndPoint));

            var status = _proxyEngine.GetStatus();
            var listeners = ParseEffectiveListeners(status.ListeningAddress);

            // Determine active proxy port: the port the engine really listens on wins over the saved configuration (PROXY-013).
            var proxyPort = listeners.Port ?? await DetermineActiveProxyPortAsync();

            var clientAddress = NetworkValidator.NormalizeIp(clientEndPoint.Address);

            // Determine optimal local host IP matching the client's address family and network interface
            var (hostIp, interfaceName) = await ResolveHostAddressForClientAsync(clientAddress, listeners.Addresses);

            // A loopback-only listener must never be advertised under a LAN address (interface inventory can change at runtime, so other binds are not restricted).
            if (listeners.Addresses is { Count: > 0 } listening && listening.All(IPAddress.IsLoopback) && !listening.Contains(hostIp))
            {
                var wanted = IPAddress.IsLoopback(clientAddress)
                    ? listening.FirstOrDefault(a => a.AddressFamily == clientAddress.AddressFamily && IPAddress.IsLoopback(a))
                      ?? listening.FirstOrDefault(IPAddress.IsLoopback)
                    : listening.FirstOrDefault(a => !IPAddress.IsLoopback(a));
                hostIp = wanted ?? listening[0];
                interfaceName = null;
            }

            hostIp = StripIpv6ScopeId(hostIp);

            var instanceId = _instanceProvider.GetInstanceId();
            var appVersion = typeof(ProxyDiscoveryService).Assembly.GetName().Version?.ToString(3) ?? "0.5.0";

            var response = new DiscoveryResponse
            {
                Service = DiscoveryConstants.ServiceName,
                ProtocolVersion = DiscoveryConstants.ProtocolVersion,
                Version = appVersion,
                Host = hostIp.ToString(),
                ProxyPort = proxyPort,
                InstanceId = instanceId,
                Protocol = DiscoveryConstants.HttpConnectProtocol,
                AuthProtocol = DiscoveryConstants.AuthScheme,
                InterfaceName = interfaceName,
                Status = status.State.ToString()
            };

            Interlocked.Increment(ref _totalResponsesSent);
            ResponseSent?.Invoke(this, new DiscoveryResponseEventArgs(response, clientEndPoint));

            _logger.LogInformation("Discovery request from {ClientEndPoint} answered with host {Host}:{Port} (instance: {InstanceId}).",
                clientEndPoint, response.Host, response.ProxyPort, response.InstanceId);

            return response;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _logger.LogError(ex, "Error handling discovery request from {ClientEndPoint}.", clientEndPoint);
            return null;
        }
    }

    /// <summary>
    /// Reads the engine's effective listener inventory ("ip:port, ip:port"). A wildcard bind or no listener
    /// means there is nothing to restrict the advertised address to.
    /// </summary>
    public static (List<IPAddress>? Addresses, int? Port) ParseEffectiveListeners(string? listeningAddress)
    {
        if (string.IsNullOrWhiteSpace(listeningAddress))
        {
            return (null, null);
        }

        var addresses = new List<IPAddress>();
        int? port = null;
        foreach (var part in listeningAddress.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = part.LastIndexOf(':');
            if (colon <= 0 || !IPAddress.TryParse(part.Substring(0, colon).Trim('[', ']'), out var address) ||
                !int.TryParse(part.Substring(colon + 1), out var parsedPort) || parsedPort is < 1 or > 65535)
            {
                return (null, null);
            }

            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            {
                return (null, parsedPort);
            }

            addresses.Add(address);
            port ??= parsedPort;
        }

        return (addresses.Count > 0 ? addresses : null, port);
    }

    private async Task<int> DetermineActiveProxyPortAsync()
    {
        try
        {
            var config = await _configManager.LoadAsync();
            if (config.Listener.Port > 0)
            {
                return config.Listener.Port;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read port from configuration manager, using default 3128.");
        }

        return 3128;
    }

    private async Task<(IPAddress HostIp, string? InterfaceName)> ResolveHostAddressForClientAsync(
        IPAddress clientAddress,
        List<IPAddress>? activeListeners)
    {
        // 1. If client is loopback, respond with the matching family loopback
        if (IPAddress.IsLoopback(clientAddress))
        {
            return clientAddress.AddressFamily == AddressFamily.InterNetworkV6
                ? (IPAddress.IPv6Loopback, "Loopback")
                : (IPAddress.Loopback, "Loopback");
        }

        // 2. Fetch fresh network interfaces to handle dynamic DHCP / SLAAC IP changes without stale caching
        var interfaces = (await _networkDiscovery.GetInterfacesAsync()).ToList();

        // 3. IPv6 client resolution: prefer the receiving interface (ScopeId) or matching /64, /48 prefix
        if (clientAddress.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // 3a. Link-local multicast requests arrive from fe80::...%scopeId on the receiving NIC.
            // Prefer a routable (ULA or GUA) IPv6 address on that same adapter.
            if (clientAddress.IsIPv6LinkLocal && clientAddress.ScopeId != 0)
            {
                var matchingAdapter = interfaces.FirstOrDefault(i => i.Ipv6InterfaceIndex == (int)clientAddress.ScopeId);
                if (matchingAdapter != null)
                {
                    var onAdapter = SelectBestIpv6Address(matchingAdapter.Addresses, activeListeners);
                    if (onAdapter != null)
                    {
                        return (onAdapter, matchingAdapter.Name);
                    }
                }
            }

            // 3b. Prefix match (/64 first, then /48) for non-link-local IPv6 clients (ULA / GUA)
            if (!clientAddress.IsIPv6LinkLocal)
            {
                var clientBytes = clientAddress.GetAddressBytes();
                var prefixMatch = FindIpv6PrefixMatch(interfaces, clientBytes, 8, activeListeners)
                    ?? FindIpv6PrefixMatch(interfaces, clientBytes, 6, activeListeners);
                if (prefixMatch.HasValue)
                {
                    return prefixMatch.Value;
                }
            }

            // 3c. Any operational non-link-local IPv6 address across interfaces
            (IPAddress Ip, string Name)? bestOperationalV6 = null;
            foreach (var iface in interfaces)
            {
                if (!iface.IsOperational) continue;
                var candidate = SelectBestIpv6Address(iface.Addresses, activeListeners);
                if (candidate == null) continue;

                if (bestOperationalV6 is null || IsBetterIpv6Candidate(candidate, bestOperationalV6.Value.Ip, activeListeners))
                {
                    bestOperationalV6 = (candidate, iface.Name);
                }
            }

            if (bestOperationalV6.HasValue)
            {
                return bestOperationalV6.Value;
            }

            // 3d. Fallback to any usable IPv6 address reported by network discovery
            var usableV6 = (await _networkDiscovery.GetUsablePrivateIpAddressesAsync())
                .Where(ip => ip.AddressFamily == AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(ip) && !IsLinkLocal(ip))
                .ToList();
            if (usableV6.Count > 0)
            {
                var best = usableV6.OrderByDescending(ip => ScoreIpv6Candidate(ip, activeListeners)).First();
                return (best, null);
            }

            // 3e. If the proxy is explicitly bound to an IPv6 address (e.g. SpecificAddress link-local), advertise it without server ScopeId
            var listeningV6 = activeListeners?.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(a));
            if (listeningV6 != null)
            {
                return (StripIpv6ScopeId(listeningV6), null);
            }
        }

        // 4. IPv4 client subnet match (/24 first, then /16, then /8)
        if (clientAddress.AddressFamily == AddressFamily.InterNetwork)
        {
            var clientBytes = clientAddress.GetAddressBytes();

            foreach (var iface in interfaces)
            {
                foreach (var addrStr in iface.Addresses)
                {
                    if (IPAddress.TryParse(addrStr, out var localIp) && localIp.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var localBytes = localIp.GetAddressBytes();
                        if (localBytes[0] == clientBytes[0] && localBytes[1] == clientBytes[1] && localBytes[2] == clientBytes[2])
                        {
                            return (localIp, iface.Name);
                        }
                    }
                }
            }

            foreach (var iface in interfaces)
            {
                foreach (var addrStr in iface.Addresses)
                {
                    if (IPAddress.TryParse(addrStr, out var localIp) && localIp.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var localBytes = localIp.GetAddressBytes();
                        if (localBytes[0] == clientBytes[0] && localBytes[1] == clientBytes[1])
                        {
                            return (localIp, iface.Name);
                        }
                    }
                }
            }

            foreach (var iface in interfaces)
            {
                foreach (var addrStr in iface.Addresses)
                {
                    if (IPAddress.TryParse(addrStr, out var localIp) && localIp.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var localBytes = localIp.GetAddressBytes();
                        if (localBytes[0] == clientBytes[0])
                        {
                            return (localIp, iface.Name);
                        }
                    }
                }
            }
        }

        // 5. If no subnet match found, pick the best private non-loopback operational IPv4 interface
        foreach (var iface in interfaces)
        {
            if (!iface.IsOperational) continue;

            foreach (var addrStr in iface.Addresses)
            {
                if (IPAddress.TryParse(addrStr, out var localIp) &&
                    !IPAddress.IsLoopback(localIp) &&
                    !IsLinkLocal(localIp) &&
                    localIp.AddressFamily == AddressFamily.InterNetwork)
                {
                    return (localIp, iface.Name);
                }
            }
        }

        // 6. Fallback to any usable private IP from network discovery (matching family first)
        var usableIps = (await _networkDiscovery.GetUsablePrivateIpAddressesAsync()).ToList();
        var fallbackIp = usableIps.FirstOrDefault(ip => ip.AddressFamily == clientAddress.AddressFamily && !IPAddress.IsLoopback(ip) && !IsLinkLocal(ip))
            ?? usableIps.FirstOrDefault(ip => !IPAddress.IsLoopback(ip) && !IsLinkLocal(ip));
        if (fallbackIp != null)
        {
            return (fallbackIp, null);
        }

        // 7. Last resort
        return clientAddress.AddressFamily == AddressFamily.InterNetworkV6
            ? (IPAddress.IPv6Loopback, "Loopback")
            : (IPAddress.Loopback, "Loopback");
    }

    private static (IPAddress Ip, string Name)? FindIpv6PrefixMatch(
        List<DiscoveredNetworkInterface> interfaces,
        byte[] clientBytes,
        int prefixBytes,
        List<IPAddress>? activeListeners)
    {
        (IPAddress Ip, string Name)? best = null;
        foreach (var iface in interfaces)
        {
            foreach (var addrStr in iface.Addresses)
            {
                if (!IPAddress.TryParse(addrStr, out var localIp) ||
                    localIp.AddressFamily != AddressFamily.InterNetworkV6 ||
                    IPAddress.IsLoopback(localIp) ||
                    IsLinkLocal(localIp) ||
                    localIp.IsIPv6Multicast)
                {
                    continue;
                }

                var localBytes = localIp.GetAddressBytes();
                var matched = true;
                for (var i = 0; i < prefixBytes; i++)
                {
                    if (localBytes[i] != clientBytes[i])
                    {
                        matched = false;
                        break;
                    }
                }

                if (!matched) continue;

                if (best is null || IsBetterIpv6Candidate(localIp, best.Value.Ip, activeListeners))
                {
                    best = (localIp, iface.Name);
                }
            }
        }

        return best;
    }

    private static IPAddress? SelectBestIpv6Address(IEnumerable<string> addressStrings, List<IPAddress>? activeListeners)
    {
        IPAddress? best = null;
        foreach (var addrStr in addressStrings)
        {
            if (!IPAddress.TryParse(addrStr, out var localIp) ||
                localIp.AddressFamily != AddressFamily.InterNetworkV6 ||
                IPAddress.IsLoopback(localIp) ||
                IsLinkLocal(localIp) ||
                localIp.IsIPv6Multicast)
            {
                continue;
            }

            if (best is null || IsBetterIpv6Candidate(localIp, best, activeListeners))
            {
                best = localIp;
            }
        }

        return best;
    }

    private static bool IsBetterIpv6Candidate(IPAddress candidate, IPAddress current, List<IPAddress>? activeListeners)
        => ScoreIpv6Candidate(candidate, activeListeners) > ScoreIpv6Candidate(current, activeListeners);

    private static int ScoreIpv6Candidate(IPAddress address, List<IPAddress>? activeListeners)
    {
        var score = 0;
        if (activeListeners != null && activeListeners.Contains(address))
        {
            score += 4;
        }
        // Prefer Unique Local Addresses (fc00::/7) for LAN traffic over global unicast
        var bytes = address.GetAddressBytes();
        if ((bytes[0] & 0xfe) == 0xfc)
        {
            score += 2;
        }
        return score;
    }

    private static IPAddress StripIpv6ScopeId(IPAddress address)
        => address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0
            ? new IPAddress(address.GetAddressBytes())
            : address;

    private static bool IsLinkLocal(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 169 && bytes[1] == 254;
        }

        return address.IsIPv6LinkLocal;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _lifecycleLock.Dispose();
    }
}

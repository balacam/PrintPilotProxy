using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Constants;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;

namespace PrintPilotProxy.Infrastructure.Discovery;

/// <summary>
/// Dual-stack UDP transport for LAN discovery on port 37421:
/// listens for IPv4 broadcasts (0.0.0.0:37421) and IPv6 unicast/link-local multicast ([::]:37421, ff12::5050:922d).
/// </summary>
public sealed class UdpBroadcastDiscoveryTransport : IProxyDiscoveryTransport
{
    private static readonly IPAddress Ipv6MulticastGroup = IPAddress.Parse(DiscoveryConstants.Ipv6MulticastAddress);

    private readonly ILogger<UdpBroadcastDiscoveryTransport> _logger;
    private readonly IDiscoveryRateLimiter _rateLimiter;
    private readonly int _port;
    private UdpClient? _ipv4Client;
    private UdpClient? _ipv6Client;
    private Task? _ipv4ReceiveLoopTask;
    private Task? _ipv6ReceiveLoopTask;
    private CancellationTokenSource? _cts;
    private Func<DiscoveryRequest, IPEndPoint, Task<DiscoveryResponse?>>? _handler;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _multicastSync = new();
    private NetworkAddressChangedEventHandler? _networkAddressChangedHandler;
    private bool _isRunning;

    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public string TransportName => "UDP Broadcast";
    public int Port => _port;
    public bool IsRunning => _isRunning;

    public UdpBroadcastDiscoveryTransport(
        IDiscoveryRateLimiter rateLimiter,
        ILogger<UdpBroadcastDiscoveryTransport>? logger = null,
        int port = DiscoveryConstants.DefaultUdpPort)
    {
        _rateLimiter = rateLimiter;
        _port = port;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<UdpBroadcastDiscoveryTransport>.Instance;
    }

    public async Task StartAsync(
        Func<DiscoveryRequest, IPEndPoint, Task<DiscoveryResponse?>> messageHandler,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            if (_isRunning)
            {
                return;
            }

            _handler = messageHandler ?? throw new ArgumentNullException(nameof(messageHandler));
            _cts = new CancellationTokenSource();

            Exception? ipv4Error = null;
            Exception? ipv6Error = null;

            if (Socket.OSSupportsIPv4)
            {
                try
                {
                    var ipv4 = new UdpClient(AddressFamily.InterNetwork);
                    ipv4.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    ipv4.EnableBroadcast = true;
                    ipv4.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
                    _ipv4Client = ipv4;
                }
                catch (Exception ex)
                {
                    ipv4Error = ex;
                    _logger.LogWarning(ex, "Could not start IPv4 UDP discovery socket on port {Port}.", _port);
                }
            }

            if (Socket.OSSupportsIPv6)
            {
                try
                {
                    var ipv6 = new UdpClient(AddressFamily.InterNetworkV6);
                    ipv6.Client.DualMode = false;
                    ipv6.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    ipv6.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, _port));
                    _ipv6Client = ipv6;
                    JoinIpv6MulticastGroups(ipv6);
                }
                catch (Exception ex)
                {
                    ipv6Error = ex;
                    _logger.LogWarning(ex, "Could not start IPv6 UDP discovery socket on port {Port}.", _port);
                }
            }

            if (_ipv4Client is null && _ipv6Client is null)
            {
                throw ipv4Error ?? ipv6Error ?? new InvalidOperationException($"Could not bind UDP discovery socket on port {_port}.");
            }

            if (_ipv6Client is not null)
            {
                _networkAddressChangedHandler = (_, _) => RefreshIpv6MulticastMembership();
                try
                {
                    NetworkChange.NetworkAddressChanged += _networkAddressChangedHandler;
                }
                catch (Exception ex)
                {
                    _networkAddressChangedHandler = null;
                    _logger.LogDebug(ex, "Could not subscribe to network address changes for IPv6 discovery multicast.");
                }
            }

            _isRunning = true;
            if (_ipv4Client is not null)
            {
                var client = _ipv4Client;
                _ipv4ReceiveLoopTask = Task.Run(() => ReceiveLoopAsync(client, "IPv4", _cts.Token), CancellationToken.None);
            }
            if (_ipv6Client is not null)
            {
                var client = _ipv6Client;
                _ipv6ReceiveLoopTask = Task.Run(() => ReceiveLoopAsync(client, "IPv6", _cts.Token), CancellationToken.None);
            }

            _logger.LogInformation(
                "PrintPilotProxy UDP discovery transport started on port {Port} (IPv4={Ipv4Enabled}, IPv6={Ipv6Enabled}, IPv6Group={Ipv6Group}).",
                _port, _ipv4Client is not null, _ipv6Client is not null, DiscoveryConstants.Ipv6MulticastAddress);
        }
        catch (Exception ex)
        {
            _isRunning = false;
            CleanupSockets();
            _logger.LogError(ex, "Failed to start UDP discovery transport on port {Port}.", _port);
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

            _isRunning = false;

            if (_cts != null)
            {
                try
                {
                    _cts.Cancel();
                }
                catch { }
            }

            CleanupSockets();

            var loops = new List<Task>(2);
            if (_ipv4ReceiveLoopTask != null) loops.Add(_ipv4ReceiveLoopTask);
            if (_ipv6ReceiveLoopTask != null) loops.Add(_ipv6ReceiveLoopTask);
            if (loops.Count > 0)
            {
                try
                {
                    await Task.WhenAll(loops).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
                }
                catch { }
                _ipv4ReceiveLoopTask = null;
                _ipv6ReceiveLoopTask = null;
            }

            if (_cts != null)
            {
                _cts.Dispose();
                _cts = null;
            }

            _logger.LogInformation("PrintPilotProxy UDP discovery transport stopped.");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void RefreshIpv6MulticastMembership()
    {
        lock (_multicastSync)
        {
            if (!_isRunning || _ipv6Client is null)
            {
                return;
            }

            JoinIpv6MulticastGroups(_ipv6Client);
        }
    }

    private void JoinIpv6MulticastGroups(UdpClient ipv6Client)
    {
        var joinedAny = false;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up &&
                    (OperatingSystem.IsWindows() || ni.OperationalStatus != OperationalStatus.Unknown))
                {
                    continue;
                }

                if (!ni.Supports(NetworkInterfaceComponent.IPv6))
                {
                    continue;
                }

                int index;
                try
                {
                    index = ni.GetIPProperties().GetIPv6Properties().Index;
                }
                catch
                {
                    continue;
                }

                try
                {
                    ipv6Client.Client.SetSocketOption(
                        SocketOptionLevel.IPv6,
                        SocketOptionName.AddMembership,
                        new IPv6MulticastOption(Ipv6MulticastGroup, index));
                    joinedAny = true;
                }
                catch (SocketException ex)
                {
                    // Already joined on this interface, or multicast unsupported on this virtual adapter.
                    _logger.LogDebug(ex, "Skipped IPv6 multicast group join on interface {Interface} (index {Index}).", ni.Name, index);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error enumerating interfaces for IPv6 multicast discovery.");
        }

        if (!joinedAny)
        {
            try
            {
                ipv6Client.JoinMulticastGroup(Ipv6MulticastGroup);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not join default IPv6 multicast group {Group}.", Ipv6MulticastGroup);
            }
        }
    }

    private async Task ReceiveLoopAsync(UdpClient udpClient, string familyLabel, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested && _isRunning)
        {
            try
            {
                var receiveResult = await udpClient.ReceiveAsync(stoppingToken);
                var clientEndPoint = receiveResult.RemoteEndPoint;
                var normalizedAddress = NetworkValidator.NormalizeIp(clientEndPoint.Address);

                // Rate limiting per client IP
                if (!_rateLimiter.ShouldAllow(normalizedAddress))
                {
                    _logger.LogDebug("Throttled {Family} discovery request from {ClientEndPoint}.", familyLabel, clientEndPoint);
                    continue;
                }

                // Defensive packet length check (ignore excessively large packets)
                if (receiveResult.Buffer.Length == 0 || receiveResult.Buffer.Length > 8192)
                {
                    continue;
                }

                DiscoveryRequest? request = null;
                try
                {
                    request = JsonSerializer.Deserialize<DiscoveryRequest>(receiveResult.Buffer, _jsonOptions);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Ignored malformed or non-JSON {Family} UDP discovery packet from {ClientEndPoint}.", familyLabel, clientEndPoint);
                    continue;
                }

                if (request == null || _handler == null)
                {
                    continue;
                }

                var response = await _handler(request, clientEndPoint);
                if (response != null && _isRunning)
                {
                    var responseBytes = JsonSerializer.SerializeToUtf8Bytes(response, _jsonOptions);
                    await udpClient.SendAsync(responseBytes, responseBytes.Length, clientEndPoint);
                    _logger.LogDebug("Sent {Family} discovery response to {ClientEndPoint} for service {Service}.", familyLabel, clientEndPoint, response.Service);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex) when (stoppingToken.IsCancellationRequested || !_isRunning)
            {
                _logger.LogDebug(ex, "{Family} UDP discovery socket closed during shutdown.", familyLabel);
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error processing {Family} UDP discovery packet.", familyLabel);
            }
        }
    }

    private void CleanupSockets()
    {
        if (_networkAddressChangedHandler is not null)
        {
            try
            {
                NetworkChange.NetworkAddressChanged -= _networkAddressChangedHandler;
            }
            catch { }
            _networkAddressChangedHandler = null;
        }

        lock (_multicastSync)
        {
            DisposeClient(ref _ipv4Client);
            DisposeClient(ref _ipv6Client);
        }
    }

    private static void DisposeClient(ref UdpClient? client)
    {
        try
        {
            client?.Close();
            client?.Dispose();
        }
        catch { }
        finally
        {
            client = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _lifecycleLock.Dispose();
    }
}

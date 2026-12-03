using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Constants;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;

namespace PrintPilotProxy.Proxy;

/// <summary>
/// Implementation of IProxyEngine using Unobtanium.Web.Proxy.
/// <para>
/// Logging: lifecycle events (start, stop, listener changes) are Information. The step-by-step trace of a single
/// connection (accepted, CONNECT received, authentication, destination check, tunnel established) is Debug, so it
/// costs nothing at the default level; set <c>Logging.MinimumLevel</c> to Debug to see it. The outcome of each request,
/// denials and failures included, is reported once through <see cref="RequestProcessed"/>, which the service writes as
/// one line.
/// </para>
/// </summary>
public sealed partial class UnobtaniumProxyEngine : IProxyEngine
{
    private readonly ILogger<UnobtaniumProxyEngine> _logger;
    private readonly IAccessControlList _acl;
    private readonly ListenerAddressResolver _addressResolver;
    private readonly IProxyAuthenticator? _authenticator;
    private readonly IDataProtector _dataProtector;
    private readonly string _dataDirectory;
    private ProxyServer? _proxyServer;
    // Mutated by the lifecycle methods and read by GetStatus from any thread (IPC, discovery): every access takes
    // lock (_explicitEndPoints), and callers that need to iterate take a snapshot.
    private readonly List<ExplicitProxyEndPoint> _explicitEndPoints = new();
    private ProxyConfiguration? _configuration;

    private ProxyState _state = ProxyState.Stopped;
    private DateTimeOffset? _startedAt;

    private long _totalRequests;
    private long _totalErrors;
    private long _totalBytesTransferred;

    private DateTimeOffset? _lastSuccessfulRequest;
    private DateTimeOffset? _lastFailedRequest;

    private readonly ConcurrentQueue<ProxyRequestEntry> _recentRequests = new();
    private const int MaxRecentRequests = 1000;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly BoundedConnectionHistory _seenConnections = new();

    public event EventHandler<ProxyRequestEntry>? RequestProcessed;
    public event EventHandler<ProxyErrorEventArgs>? ErrorOccurred;

    private string GetConnectionId(Guid twpConnectionId)
    {
        return $"PPP-{DateTime.UtcNow:yyyyMMdd}-{twpConnectionId.ToString("N").Substring(0, 8)}";
    }

    /// <summary>
    /// The connection id used by the Debug trace, plus the one-time "connection accepted" line. Below Debug nothing is
    /// computed or remembered, so the trace costs nothing per request at the default level.
    /// </summary>
    private string TraceConnection(SessionEventArgsBase e)
    {
        if (!_logger.IsEnabled(LogLevel.Debug))
        {
            return string.Empty;
        }

        var connectionId = GetConnectionId(e.ClientConnectionId);
        if (_seenConnections.TryAdd(e.ClientConnectionId))
        {
            var endpoint = e.ClientRemoteEndPoint as IPEndPoint;
            LogClientConnectionAccepted(connectionId, endpoint?.Address, endpoint?.Port);
        }

        return connectionId;
    }

    public UnobtaniumProxyEngine(
        ILogger<UnobtaniumProxyEngine> logger,
        IAccessControlList acl,
        INetworkInterfaceDiscovery networkDiscovery,
        IDataProtector dataProtector,
        IProxyAuthenticator? authenticator = null,
        IPlatformPathProvider? pathProvider = null)
    {
        _logger = logger;
        _acl = acl;
        _addressResolver = new ListenerAddressResolver(networkDiscovery);
        _dataProtector = dataProtector;
        _authenticator = authenticator;
        // The engine library insists on a root certificate file even though interception is off. It lives next to
        // config.json on Windows (C:\ProgramData\PrintPilotProxy\rootCert.pfx) and in the state folder on Linux and macOS
        // (IPlatformPathProvider.EngineDirectory), never next to the binaries. The fallback keeps the Windows location
        // for hosts that construct the engine without a path provider.
        _dataDirectory = pathProvider?.EngineDirectory
                         ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PrintPilotProxy");
    }

    public async Task StartAsync(ProxyConfiguration configuration, CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            if (_state is ProxyState.Running or ProxyState.Starting)
            {
                _logger.LogInformation("UnobtaniumProxyEngine is already running.");
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (configuration.Security.RequireAuthentication && _authenticator is null)
                throw new InvalidOperationException("Proxy authentication is enabled but no authenticator is registered.");
            _configuration = configuration;
            _state = ProxyState.Starting;
            ResetRunStatistics();
            _proxyServer = new ProxyServer(userTrustRootCertificate: false);

            // The configured idle timeout is an engine setting; without this the engine's own default applied
            // whatever the operator entered.
            _proxyServer.ConnectionTimeOutSeconds = configuration.Listener.ConnectionTimeoutSeconds;

            if (!Directory.Exists(_dataDirectory)) Directory.CreateDirectory(_dataDirectory);
            _proxyServer.CertificateManager.RootCertificateName = "PrintPilotProxyRoot";
            _proxyServer.CertificateManager.PfxFilePath = Path.Combine(_dataDirectory, "rootCert.pfx");
            _proxyServer.ExceptionFunc = async (exception) =>
            {
                Interlocked.Increment(ref _totalErrors);
                _lastFailedRequest = DateTimeOffset.UtcNow;
                ErrorOccurred?.Invoke(this, new ProxyErrorEventArgs(exception, "ProxyServer Exception"));
            };

            if (configuration.UpstreamProxy.Mode == UpstreamProxyMode.Manual && !string.IsNullOrWhiteSpace(configuration.UpstreamProxy.Host))
            {
                var upstreamPassword = _dataProtector.Unprotect(configuration.UpstreamProxy.ProtectedPassword ?? string.Empty);
                var externalProxy = new ExternalProxy
                {
                    HostName = configuration.UpstreamProxy.Host,
                    Port = configuration.UpstreamProxy.Port,
                    UserName = configuration.UpstreamProxy.Username,
                    Password = upstreamPassword,
                    ProxyType = ExternalProxyType.Http
                };
                _proxyServer.UpStreamHttpProxy = externalProxy;
                _proxyServer.UpStreamHttpsProxy = externalProxy;
            }

            _proxyServer.BeforeRequest += OnBeforeRequest;
            _proxyServer.BeforeResponse += OnBeforeResponse;
            lock (_explicitEndPoints)
            {
                _explicitEndPoints.Clear();
            }

            _logger.LogInformation("[DIAG] ProxyStartStarted Mode={ListenerMode} ConfiguredAddress={ListenAddress} Port={Port}",
                configuration.Listener.Mode, configuration.Listener.ListenAddress, configuration.Listener.Port);

            // The same resolver the service uses to check the port before a start, so the check and the bind agree.
            foreach (var address in await _addressResolver.ResolveAsync(configuration.Listener))
            {
                AddEndPoint(address, configuration.Listener.Port);
            }

            WarnAboutExposure(configuration);

#pragma warning disable CS0618
            _proxyServer.Start(false); // Starting proxy server
#pragma warning restore CS0618

            // AllInterfaces binds IPAddress.Any first so existing IPv4 behaviour is guaranteed. Adding IPv6Any
            // afterwards lets IPv6 LAN clients connect on Windows (and Linux when bindv6only=1) without failing
            // startup on dual-stack Linux kernels where IPv6Any would collide with the already-bound IPv4 socket.
            if (configuration.Listener.Mode == ListenerMode.AllInterfaces && System.Net.Sockets.Socket.OSSupportsIPv6)
            {
                try
                {
                    AddEndPoint(IPAddress.IPv6Any, configuration.Listener.Port);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not add companion IPv6 wildcard listener on port {Port}; continuing with IPv4 listener.", configuration.Listener.Port);
                }
            }

            _state = ProxyState.Running;
            _startedAt = DateTimeOffset.UtcNow;

            _logger.LogInformation("[DIAG] ProxyStartSucceeded ListeningOn=[{ListeningEndpoints}]", DescribeEndPoints(SnapshotEndPoints()));
            _logger.LogInformation("UnobtaniumProxyEngine started on {ListenerMode} mode on port {Port}", configuration.Listener.Mode, configuration.Listener.Port);
        }
        catch (Exception ex)
        {
            _state = ProxyState.Faulted;
            try
            {
                DisposeServer();
            }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(cleanupEx, "Error during proxy server cleanup after start failure.");
            }

            _logger.LogError(ex, "[DIAG] ProxyStartFailed ExceptionType={ExceptionType} ExceptionMessage={ExceptionMessage}",
                ex.GetType().Name, ex.Message);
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
            if (_state == ProxyState.Stopped && _proxyServer is null)
            {
                return;
            }

            _state = ProxyState.Stopping;
            DisposeServer();
            _state = ProxyState.Stopped;
            _logger.LogInformation("UnobtaniumProxyEngine stopped.");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<bool> RefreshListenersAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            var configuration = _configuration;
            var server = _proxyServer;
            if (_state != ProxyState.Running || server is null || configuration is null)
            {
                return false;
            }

            var mode = configuration.Listener.Mode;
            if (mode is not (ListenerMode.Auto or ListenerMode.SpecificAdapter))
            {
                // AllInterfaces binds the wildcard and SpecificAddress a fixed address: neither follows address changes.
                return false;
            }

            // No address at all is a valid outcome here (cable pulled): the listeners close and come back later.
            var wanted = await _addressResolver.ResolveAsync(configuration.Listener, requireAddress: false);

            var current = SnapshotEndPoints();
            var stale = current.Where(endpoint => !wanted.Contains(endpoint.IpAddress)).ToList();
            var added = wanted.Where(address => current.All(endpoint => !endpoint.IpAddress.Equals(address))).ToList();
            if (stale.Count == 0 && added.Count == 0)
            {
                return false;
            }

            // Only the endpoints that changed are touched. ProxyServer.RemoveEndPoint closes that listener socket but not
            // the client connections it already accepted, so tunnels on every other address keep running.
            foreach (var endpoint in stale)
            {
                RemoveEndPoint(server, endpoint);
            }

            var failed = new List<IPAddress>();
            foreach (var address in added)
            {
                try
                {
                    AddEndPoint(address, configuration.Listener.Port);
                }
                catch (Exception ex)
                {
                    // One address that cannot be bound (still tentative, port taken) must not take down the others;
                    // the next address change or supervision pass tries it again.
                    failed.Add(address);
                    _logger.LogWarning(ex, "[DIAG] ListenerBindFailed Address={Address} Port={Port}", address, configuration.Listener.Port);
                }
            }

            var listening = SnapshotEndPoints();
            _logger.LogInformation("[DIAG] ListenersRefreshed Mode={Mode} Removed=[{Removed}] Added=[{Added}] ListeningOn=[{ListeningEndpoints}]",
                mode, string.Join(", ", stale.Select(e => e.IpAddress)), string.Join(", ", added.Except(failed)), DescribeEndPoints(listening));
            if (listening.Count == 0)
            {
                _logger.LogWarning("The proxy has no usable local address to listen on ({Mode} mode). It binds again as soon as an address appears.", mode);
            }
            else if (added.Count > failed.Count)
            {
                WarnAboutExposure(configuration);
            }

            return true;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public ProxyStatus GetStatus()
    {
        var currentState = _state;
        var endpoints = SnapshotEndPoints();
        var listeningAddress = endpoints.Count > 0 ? DescribeEndPoints(endpoints) : null;

        return new ProxyStatus
        {
            State = currentState,
            ListeningAddress = listeningAddress,
            StartedAt = _startedAt,
            TotalRequests = Interlocked.Read(ref _totalRequests),
            TotalErrors = Interlocked.Read(ref _totalErrors),
            TotalBytesTransferred = Interlocked.Read(ref _totalBytesTransferred),
            LastSuccessfulRequest = _lastSuccessfulRequest,
            LastFailedRequest = _lastFailedRequest,
            ActiveConnections = _proxyServer?.ClientConnectionCount ?? 0,
            EngineName = "Unobtanium Web Proxy",
            EngineVersion = typeof(ProxyServer).Assembly.GetName().Version?.ToString(3) ?? "unknown"
        };
    }

    public IReadOnlyList<ProxyRequestEntry> GetRecentRequests(int count = 100)
    {
        var entries = _recentRequests.ToArray();
        return entries.Skip(Math.Max(0, entries.Length - count)).ToList();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _lifecycleLock.Dispose();
    }

    private Task OnBeforeTunnelConnectRequest(object sender, TunnelConnectSessionEventArgs e)
    {
        e.DecryptSsl = false;

        var connectionId = TraceConnection(e);

        var targetHost = e.HttpClient.Request.RequestUri?.Host ?? "unknown";
        var targetPort = e.HttpClient.Request.RequestUri?.Port ?? 0;
        LogConnectReceived(connectionId, targetHost, targetPort);

        var clientIp = (e.ClientRemoteEndPoint as IPEndPoint)?.Address;

        if (EvaluateAccess(e, clientIp, connectionId) is { } denial)
        {
            if (denial.StatusCode == 407)
            {
                e.HttpClient.Response.HttpVersion = e.HttpClient.Request.HttpVersion;
                e.HttpClient.Response.StatusCode = 407;
                e.HttpClient.Response.StatusDescription = "Proxy Authentication Required";
                e.HttpClient.Response.Headers.AddHeader("Proxy-Authenticate", AuthenticateChallenge);
                e.HttpClient.Response.ContentLength = 0;
            }

            e.DenyConnect = true;
            LogRequest(e, clientIp, denial.StatusCode, denial.LogReason, ProxyRequestOutcome.Denied);
            return Task.CompletedTask;
        }

        // Tunnel bytes are deliberately not counted. For a tunnel that is not decrypted, Unobtanium 0.1.5 raises
        // DataSent for the client-to-destination direction only; DataReceived and the Decrypted* events never fire,
        // so the destination-to-client half (the larger one for most traffic) is invisible. Half a figure under the
        // name "total" would mislead, and the engine is due to be replaced. ProxyStatus.TotalBytesTransferred is
        // documented as plain-HTTP bodies only.

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            var externalProxy = e.CustomUpStreamProxy ?? _proxyServer?.UpStreamHttpsProxy;
            LogOutboundConnectionStarted(connectionId, targetHost, targetPort,
                externalProxy is null ? "Direct" : $"Upstream {externalProxy.HostName}:{externalProxy.Port}");
        }

        // The outcome is only known once the destination (or upstream proxy) answered, so it is recorded in
        // OnBeforeTunnelConnectResponse.
        return Task.CompletedTask;
    }

    private Task OnBeforeTunnelConnectResponse(object sender, TunnelConnectSessionEventArgs e)
    {
        // A denied CONNECT was already recorded when it was refused.
        if (e.DenyConnect) return Task.CompletedTask;

        var connectionId = _logger.IsEnabled(LogLevel.Debug) ? GetConnectionId(e.ClientConnectionId) : string.Empty;
        var clientIp = (e.ClientRemoteEndPoint as IPEndPoint)?.Address;
        var statusCode = e.HttpClient.Response.StatusCode;
        var targetHost = e.HttpClient.Request.RequestUri?.Host ?? "unknown";
        var targetPort = e.HttpClient.Request.RequestUri?.Port ?? 0;

        if (statusCode >= 200 && statusCode < 300)
        {
            LogTunnelEstablished(connectionId, targetHost, targetPort, statusCode);
            LogRequest(e, clientIp, statusCode, null, ProxyRequestOutcome.Forwarded);
        }
        else
        {
            // The exception detail is in the Debug trace; the request line written by the service carries the status.
            LogTunnelFailed(connectionId, targetHost, targetPort, statusCode,
                e.Exception?.GetType().Name ?? "Unknown", e.Exception?.Message ?? $"Status code: {statusCode}");
            LogRequest(e, clientIp, statusCode, $"Tunnel failed with status: {statusCode}", ProxyRequestOutcome.Failed);
        }

        return Task.CompletedTask;
    }

    private Task OnBeforeRequest(object sender, SessionEventArgs e)
    {
        var connectionId = TraceConnection(e);

        var clientIp = (e.ClientRemoteEndPoint as IPEndPoint)?.Address;

        if (EvaluateAccess(e, clientIp, connectionId) is { } denial)
        {
            var headers = denial.StatusCode == 407
                ? new List<HttpHeader> { new("Proxy-Authenticate", AuthenticateChallenge) }
                : new List<HttpHeader>();
            e.GenericResponse(denial.ResponseMessage, (HttpStatusCode)denial.StatusCode, headers);
            LogRequest(e, clientIp, denial.StatusCode, denial.LogReason, ProxyRequestOutcome.Denied);
            return Task.CompletedTask;
        }

        // The outcome is only known once the upstream answers, so it is recorded in OnBeforeResponse.
        e.UserData = AllowedRequestMarker;
        return Task.CompletedTask;
    }

    private const string AllowedRequestMarker = "printpilot-allowed";

    private Task OnBeforeResponse(object sender, SessionEventArgs e)
    {
        // Requests rejected locally were already logged with their own status; only allowed ones are completed here.
        if (!Equals(e.UserData, AllowedRequestMarker))
        {
            return Task.CompletedTask;
        }

        e.UserData = null;
        var clientIp = (e.ClientRemoteEndPoint as IPEndPoint)?.Address;
        var status = e.HttpClient.Response.StatusCode;
        var length = e.HttpClient.Response.ContentLength;
        // An error status from the destination is still a forwarded request: the proxy did its job.
        LogRequest(e, clientIp, status, status >= 400 ? $"Upstream responded with status {status}" : null,
            ProxyRequestOutcome.Forwarded, length > 0 ? length : 0);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Tells the operator when the proxy is open to the internet or to every client on the network. Nothing is blocked;
    /// existing setups keep working, but the risk is visible in the log.
    /// </summary>
    private void WarnAboutExposure(ProxyConfiguration configuration)
    {
        var addresses = SnapshotEndPoints().Select(e => e.IpAddress).ToList();

        foreach (var address in addresses.Where(PrintPilotProxy.Core.Validation.NetworkAddressClassifier.IsPubliclyRoutable))
        {
            _logger.LogWarning(
                "The proxy is listening on {Address}, a publicly routable address. Anyone who can reach it from the internet can try to use it. " +
                "Bind a specific private address or put a firewall in front of it.", address);
        }

        var open = configuration.ClientAccess.Mode == ClientAccessMode.AllowAll && !configuration.Security.RequireAuthentication;
        if (open && addresses.Any(a => !IPAddress.IsLoopback(a)))
        {
            _logger.LogWarning(
                "Client access is AllowAll with no authentication: every client that can reach the proxy may use it. " +
                "Switch ClientAccess.Mode to AllowList or enable authentication.");
        }
    }

    private long _lastLimitWarningTicks;

    /// <summary>
    /// Reports when more client connections are open than <c>Listener.MaxConnections</c>. This is deliberately a
    /// warning and not a refusal: the engine's connection count includes half-open connections and ones that only
    /// disappear after the idle timeout, so refusing on it would let any LAN host lock every client out by opening
    /// connections without finishing a request. The idle timeout (<c>ConnectionTimeoutSeconds</c>) is enforced.
    /// </summary>
    private void WarnIfOverConnectionLimit()
    {
        var current = _proxyServer?.ClientConnectionCount ?? 0;
        var max = _configuration?.Listener.MaxConnections ?? int.MaxValue;
        if (!ConnectionLimit.IsExceeded(current, max)) return;

        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastLimitWarningTicks);
        if (now - last < TimeSpan.FromMinutes(1).Ticks) return;
        if (Interlocked.CompareExchange(ref _lastLimitWarningTicks, now, last) != last) return;

        _logger.LogWarning(
            "{Current} client connections are open (configured maximum {Max}). The limit is advisory: connections are not refused.",
            current, max);
    }

    private static readonly string AuthenticateChallenge = $"{DiscoveryConstants.AuthScheme} realm=\"PrintPilotProxy\"";

    /// <summary>Why a request is refused: the status code, the reason recorded in the request log, and the body text.</summary>
    private sealed record AccessDenial(int StatusCode, string LogReason, string ResponseMessage);

    /// <summary>
    /// Applies the deny-by-default checks shared by CONNECT tunnels and plain HTTP requests, in order: client ACL,
    /// proxy authentication, destination port, then the optional destination host allow list. Returns <c>null</c> when
    /// the request may proceed.
    /// </summary>
    private AccessDenial? EvaluateAccess(SessionEventArgsBase e, IPAddress? clientIp, string connectionId)
    {
        var isAllowed = clientIp != null
            ? _acl.IsAllowed(clientIp)
            : _configuration?.ClientAccess.Mode == ClientAccessMode.AllowAll;

        if (!isAllowed)
        {
            LogAccessCheck(connectionId, "ClientAcl", "Denied");
            return new AccessDenial(403, "Access denied by ACL", "Access denied by ACL");
        }

        WarnIfOverConnectionLimit();

        if (_authenticator != null && _configuration?.Security.RequireAuthentication == true)
        {
            var authHeader = GetHeaderValue(e.HttpClient.Request.Headers, "Proxy-Authorization")
                ?? GetHeaderValue(e.HttpClient.Request.Headers, "X-PrintPilot-Auth");
            var authResult = _authenticator.Authenticate(authHeader, clientIp ?? IPAddress.Any);
            if (!authResult.IsSuccess)
            {
                LogAccessCheck(connectionId, "Authentication", $"Denied: {authResult.FailureReason}");
                return new AccessDenial(407, $"Proxy authentication required: {authResult.FailureReason}", "Proxy Authentication Required");
            }

            LogAccessCheck(connectionId, "Authentication", "Allowed");
        }

        var destinationUri = e.HttpClient.Request.RequestUri;
        if (destinationUri is null)
        {
            return new AccessDenial(400, "Destination URI is missing", "Destination URI is required");
        }

        var destPort = destinationUri.Port;
        if (!_acl.IsDestinationPortAllowed(destPort))
        {
            LogDestinationCheck(connectionId, destinationUri.Host, destPort, "PortDenied");
            return new AccessDenial(403, $"Destination port {destPort} is not allowed", $"Destination port {destPort} is not allowed");
        }

        // Matched on the host the client asked for (IdnHost: punycode for internationalised names, the form an entry is
        // compared in). Nothing is resolved here; see DestinationHostRule.
        var destHost = destinationUri.IdnHost;
        if (!_acl.IsDestinationHostAllowed(destHost))
        {
            LogDestinationCheck(connectionId, destHost, destPort, "HostDenied");
            return new AccessDenial(403, $"Destination host {destHost} is not allowed", $"Destination host {destHost} is not allowed");
        }

        LogDestinationCheck(connectionId, destinationUri.Host, destPort, "Allowed");
        return null;
    }

    /// <summary>
    /// Registers a listener. Before the server starts this only records it; on a running server the library binds the
    /// socket immediately and throws when it cannot.
    /// </summary>
    private void AddEndPoint(IPAddress address, int port)
    {
        var server = _proxyServer!;
        var endpoint = new ExplicitProxyEndPoint(address, port, decryptSsl: false);
        endpoint.BeforeTunnelConnectRequest += OnBeforeTunnelConnectRequest;
        endpoint.BeforeTunnelConnectResponse += OnBeforeTunnelConnectResponse;
        try
        {
            server.AddEndPoint(endpoint);
        }
        catch
        {
            // The library adds the endpoint to its list before it tries to bind, so a failed bind leaves a dead entry
            // that RemoveEndPoint cannot clean up (it would try to stop a listener that never started).
            server.ProxyEndPoints.Remove(endpoint);
            endpoint.BeforeTunnelConnectRequest -= OnBeforeTunnelConnectRequest;
            endpoint.BeforeTunnelConnectResponse -= OnBeforeTunnelConnectResponse;
            throw;
        }

        lock (_explicitEndPoints)
        {
            _explicitEndPoints.Add(endpoint);
        }
    }

    private void RemoveEndPoint(ProxyServer server, ExplicitProxyEndPoint endpoint)
    {
        lock (_explicitEndPoints)
        {
            _explicitEndPoints.Remove(endpoint);
        }

        endpoint.BeforeTunnelConnectRequest -= OnBeforeTunnelConnectRequest;
        endpoint.BeforeTunnelConnectResponse -= OnBeforeTunnelConnectResponse;
        try
        {
            server.RemoveEndPoint(endpoint);
        }
        catch (Exception ex)
        {
            // The address may already be gone from the machine; the listener is useless either way.
            _logger.LogDebug(ex, "Removing the listener on {Address}:{Port} reported an error.", endpoint.IpAddress, endpoint.Port);
        }
    }

    private List<ExplicitProxyEndPoint> SnapshotEndPoints()
    {
        lock (_explicitEndPoints)
        {
            return _explicitEndPoints.ToList();
        }
    }

    private static string DescribeEndPoints(IEnumerable<ExplicitProxyEndPoint> endpoints)
        => string.Join(", ", endpoints.Select(e => FormatEndPoint(e.IpAddress, e.Port)));

    private static string FormatEndPoint(IPAddress address, int port)
        => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{address}]:{port}"
            : $"{address}:{port}";

    private void LogRequest(SessionEventArgsBase e, IPAddress? clientIp, int statusCode, string? error,
        ProxyRequestOutcome outcome, long bytesTransferred = 0)
    {
        Interlocked.Increment(ref _totalRequests);

        if (statusCode >= 400 || !string.IsNullOrEmpty(error))
        {
            Interlocked.Increment(ref _totalErrors);
            _lastFailedRequest = DateTimeOffset.UtcNow;
        }
        else
        {
            _lastSuccessfulRequest = DateTimeOffset.UtcNow;
        }

        var entry = new ProxyRequestEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            ClientIp = clientIp?.ToString() ?? "Unknown",
            Method = e.HttpClient.Request.Method ?? "UNKNOWN",
            Destination = PrintPilotProxy.Core.Validation.RequestUriMasker.Mask(e.HttpClient.Request.RequestUri),
            StatusCode = statusCode,
            BytesTransferred = bytesTransferred,
            ErrorMessage = error,
            Outcome = outcome
        };

        Interlocked.Add(ref _totalBytesTransferred, entry.BytesTransferred);

        _recentRequests.Enqueue(entry);
        while (_recentRequests.Count > MaxRecentRequests)
        {
            _recentRequests.TryDequeue(out _);
        }

        RequestProcessed?.Invoke(this, entry);
    }

    private void DisposeServer()
    {
        if (_proxyServer is null)
        {
            return;
        }

        try
        {
            _proxyServer.BeforeRequest -= OnBeforeRequest;
            _proxyServer.BeforeResponse -= OnBeforeResponse;
            foreach (var endpoint in SnapshotEndPoints())
            {
                RemoveEndPoint(_proxyServer, endpoint);
            }

            lock (_explicitEndPoints)
            {
                _explicitEndPoints.Clear();
            }

            try
            {
                _proxyServer.Stop();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "ProxyServer.Stop() encountered an exception during cleanup (ignorable if server was not running).");
            }

            try
            {
                _proxyServer.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "ProxyServer.Dispose() encountered an exception during cleanup.");
            }
        }
        finally
        {
            _proxyServer = null;
        }
    }

    private void ResetRunStatistics()
    {
        Interlocked.Exchange(ref _totalRequests, 0);
        Interlocked.Exchange(ref _totalErrors, 0);
        Interlocked.Exchange(ref _totalBytesTransferred, 0);
        _lastSuccessfulRequest = null;
        _lastFailedRequest = null;
        _startedAt = null;
        _recentRequests.Clear();
        _seenConnections.Clear();
    }

    private static string? GetHeaderValue(HeaderCollection? headers, string headerName)
    {
        if (headers == null) return null;
        return headers.FirstOrDefault(h => string.Equals(h.Name, headerName, StringComparison.OrdinalIgnoreCase))?.Value;
    }

    // ─── Per-connection trace (Debug) ────────────────────────────────────────────────────────────────────────────
    // Source-generated so that, below Debug, a call costs one level check: no argument boxing, no params array.
    // The "[DIAG] Name Key=Value" shape is the one support has always grepped for.

    [LoggerMessage(Level = LogLevel.Debug, Message = "[DIAG] ClientConnectionAccepted ConnectionId={ConnectionId} ClientIP={ClientIP} ClientPort={ClientPort}")]
    private partial void LogClientConnectionAccepted(string connectionId, IPAddress? clientIP, int? clientPort);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[DIAG] CONNECT_RECEIVED ConnectionId={ConnectionId} TargetHost={TargetHost} TargetPort={TargetPort}")]
    private partial void LogConnectReceived(string connectionId, string targetHost, int targetPort);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[DIAG] AccessCheck ConnectionId={ConnectionId} Check={Check} Result={Result}")]
    private partial void LogAccessCheck(string connectionId, string check, string result);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[DIAG] DestinationAclCheck ConnectionId={ConnectionId} TargetHost={TargetHost} TargetPort={TargetPort} Result={Result}")]
    private partial void LogDestinationCheck(string connectionId, string targetHost, int targetPort, string result);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[DIAG] OutboundConnectionStarted ConnectionId={ConnectionId} TargetHost={TargetHost} TargetPort={TargetPort} Route={Route}")]
    private partial void LogOutboundConnectionStarted(string connectionId, string targetHost, int targetPort, string route);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[DIAG] TunnelEstablished ConnectionId={ConnectionId} TargetHost={TargetHost} TargetPort={TargetPort} StatusCode={StatusCode}")]
    private partial void LogTunnelEstablished(string connectionId, string targetHost, int targetPort, int statusCode);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[DIAG] TunnelFailed ConnectionId={ConnectionId} TargetHost={TargetHost} TargetPort={TargetPort} StatusCode={StatusCode} ExceptionType={ExceptionType} ErrorMessage={ErrorMessage}")]
    private partial void LogTunnelFailed(string connectionId, string targetHost, int targetPort, int statusCode, string exceptionType, string errorMessage);
}

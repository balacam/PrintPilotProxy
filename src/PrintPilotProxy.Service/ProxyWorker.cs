using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PrintPilotProxy.Core.Constants;
using PrintPilotProxy.Core.Interfaces;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;
using PrintPilotProxy.Infrastructure.Hosting;
using PrintPilotProxy.Infrastructure.Platform;
using Serilog.Core;
using Serilog.Events;
using IConfigurationManager = PrintPilotProxy.Core.Interfaces.IConfigurationManager;

namespace PrintPilotProxy.Service;

/// <summary>Hosts the proxy engine and its local named-pipe management API.</summary>
public sealed class ProxyWorker : BackgroundService
{
    private readonly ILogger<ProxyWorker> _logger;
    private readonly IProxyEngine _proxyEngine;
    private readonly IProxyDiscoveryService _discoveryService;
    private readonly IConfigurationManager _configManager;
    private readonly IPlatformFirewallManager _firewallManager;
    private readonly IPlatformNetworkManager _networkManager;
    private readonly INetworkInterfaceDiscovery _networkDiscovery;
    private readonly ListenerAddressResolver _listenerAddresses;
    private readonly IIpcServer _ipcServer;
    private readonly IAccessControlList _acl;
    private readonly IDiagnosticsRunner _diagnostics;
    private readonly IInternetConnectivityTester _internetTester;
    private readonly ISecurityAuditor _securityAuditor;
    private readonly IIpcSecurityValidator? _securityValidator;
    private readonly LoggingLevelSwitch? _levelSwitch;
    private readonly IDataProtector? _dataProtector;
    private readonly IPlatformPathProvider? _paths;

    // Backups and hand-edited files may name enums ("AllowList") where config.json written by the service uses numbers.
    private static readonly JsonSerializerOptions TolerantReadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true) }
    };
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    // State-changing commands run one at a time, and a repeated command (same correlation id, e.g. a client retry
    // after a timeout) gets the earlier answer instead of being applied twice.
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly PrintPilotProxy.Infrastructure.Ipc.RecentCommandResults _recentCommands = new();
    private static readonly HashSet<string> MutatingCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        IpcMessageTypes.StartProxy,
        IpcMessageTypes.StopProxy,
        IpcMessageTypes.RestartProxy,
        IpcMessageTypes.UpdateConfiguration,
        IpcMessageTypes.UpdateConfigurationWithUpstreamPassword,
        IpcMessageTypes.ApplyFirewallRule,
        IpcMessageTypes.RemoveFirewallRule,
        IpcMessageTypes.BackupConfiguration,
        IpcMessageTypes.RestoreConfiguration,
        IpcMessageTypes.UpdateUpstreamProxy
    };
    private volatile bool _requestLoggingEnabled = true;

    // Keeps the engine and discovery in the operator's desired state; shares _mutationGate with the commands above.
    private readonly ProxySupervisor _supervisor;

    // Set (under the gate) once shutdown has stopped the engine: a command that was still waiting for the gate must
    // not start it again.
    private bool _shuttingDown;

    // Why config.json could not be read, while it cannot; shown in the status response. Read without the gate.
    private volatile string? _configurationError;

    // The service started without a readable configuration, so it could not know whether AutoStartProxy is on. The
    // first valid configuration applied over the management channel makes that decision. Mutated under the gate.
    private bool _awaitingValidConfiguration;

    // GetConfiguration is polled by the management app; an unreadable file is reported once per distinct reason.
    private string? _reportedConfigurationError;

    private static readonly TimeSpan ShutdownGateTimeout = TimeSpan.FromSeconds(15);

    public ProxyWorker(
        ILogger<ProxyWorker> logger,
        IProxyEngine proxyEngine,
        IProxyDiscoveryService discoveryService,
        IConfigurationManager configManager,
        IPlatformFirewallManager firewallManager,
        IPlatformNetworkManager networkManager,
        INetworkInterfaceDiscovery networkDiscovery,
        IIpcServer ipcServer,
        IAccessControlList acl,
        IDiagnosticsRunner diagnostics,
        IInternetConnectivityTester internetTester,
        ISecurityAuditor securityAuditor,
        IIpcSecurityValidator? securityValidator = null,
        INetworkChangeMonitor? networkMonitor = null,
        LoggingLevelSwitch? levelSwitch = null,
        IDataProtector? dataProtector = null,
        IPlatformPathProvider? paths = null)
    {
        _dataProtector = dataProtector;
        _paths = paths;
        _logger = logger;
        _proxyEngine = proxyEngine;
        _discoveryService = discoveryService;
        _configManager = configManager;
        _firewallManager = firewallManager;
        _networkManager = networkManager;
        _networkDiscovery = networkDiscovery;
        _listenerAddresses = new ListenerAddressResolver(networkDiscovery);
        _ipcServer = ipcServer;
        _acl = acl;
        _diagnostics = diagnostics;
        _internetTester = internetTester;
        _securityAuditor = securityAuditor;
        _securityValidator = securityValidator;
        _levelSwitch = levelSwitch;
        _supervisor = new ProxySupervisor(
            _proxyEngine, _discoveryService, _configManager, StartEngineAsync, _mutationGate, _logger, networkMonitor);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("PrintPilotProxy service worker starting.");
        _ipcServer.MessageReceived += HandleIpcMessageAsync;
        _proxyEngine.RequestProcessed += OnRequestProcessed;

        try
        {
            await _ipcServer.StartAsync(stoppingToken);
            if (_firewallManager is IUnmanagedFirewall unmanaged)
            {
                _logger.LogInformation("Firewall: {Reason}", unmanaged.NotManagedReason);
            }

            // Loaded under the gate: the management channel is already answering, and a configuration applied in the
            // meantime must not be overtaken by settings read before it.
            await _mutationGate.WaitAsync(stoppingToken);
            try
            {
                ProxyConfiguration? configuration = null;
                try
                {
                    configuration = await _configManager.LoadAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Without a readable configuration nothing may be served on guessed settings. The management
                    // channel is already up and supervision still runs below, so a valid configuration applied over the
                    // pipe (or a StartProxy after the file was repaired) brings the proxy up without a service restart.
                    _configurationError = ex.Message;
                    _logger.LogCritical(ex,
                        "The configuration could not be loaded at service start; the proxy stays stopped. " +
                        "Apply a valid configuration from the management app (the unreadable file is kept as a backup), " +
                        "or repair config.json and start the proxy.");
                    _acl.Refresh(ClosedConfiguration());
                }

                if (configuration is not null)
                {
                    ApplyServiceSettings(configuration);
                    _acl.Refresh(configuration);
                    if (configuration.Service.AutoStartProxy)
                    {
                        _supervisor.SetDesiredRunning(true);
                    }
                }
                else
                {
                    _awaitingValidConfiguration = true;
                }
            }
            finally
            {
                _mutationGate.Release();
            }

            // The supervisor makes the initial start (and every later recovery) in its own passes, so the management
            // channel above is already answering while a start is being retried, e.g. until DHCP hands out an address.
            await _supervisor.RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during service shutdown.
        }
        catch (Exception ex)
        {
            // Keep the Windows Service alive when the engine fails. The IPC
            // endpoint remains usable so an administrator can inspect and fix
            // the configuration instead of being left with a restart loop.
            _logger.LogCritical(ex, "PrintPilotProxy service worker failed to start the proxy; the management channel stays open.");
            // Do not fall through to the finally block yet: it stops the IPC server, which would lock the administrator
            // out of the very channel that is needed to see and repair a broken configuration. The proxy itself stays
            // stopped; the worker only waits for the service to be shut down.
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Expected during service shutdown.
            }
        }
        finally
        {
            _proxyEngine.RequestProcessed -= OnRequestProcessed;
            _ipcServer.MessageReceived -= HandleIpcMessageAsync;

            // A command dispatched just before the handler was removed may still be running or waiting for the gate.
            // Stopping under the gate means it cannot interleave with the stop, and _shuttingDown stops a waiting
            // StartProxy from bringing the engine back afterwards. The wait is bounded so a hung command cannot hold
            // up the service stop beyond what the Service Control Manager allows.
            var gateHeld = await _mutationGate.WaitAsync(ShutdownGateTimeout);
            if (!gateHeld)
            {
                _logger.LogWarning("A management command was still running after {Seconds} s; stopping the proxy anyway.", ShutdownGateTimeout.TotalSeconds);
            }

            try
            {
                _shuttingDown = true;
                await TryStopDiscoveryAsync("Error stopping discovery service during service shutdown.");

                if (IsEngineActive())
                {
                    try
                    {
                        await _proxyEngine.StopAsync(CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Error stopping proxy engine during service shutdown.");
                    }
                }
            }
            finally
            {
                if (gateHeld)
                {
                    _mutationGate.Release();
                }
            }

            await _ipcServer.StopAsync(CancellationToken.None);
            _supervisor.Dispose();
            _logger.LogInformation("PrintPilotProxy service worker stopped.");
        }
    }

    /// <summary>
    /// One line per request. Refusals and failed tunnels are always written, as warnings, because they are what an
    /// administrator looks for when a client cannot connect; forwarded requests are written only while
    /// <c>Logging.RequestLoggingEnabled</c> is on. The step-by-step trace of a connection is Debug (engine).
    /// </summary>
    private void OnRequestProcessed(object? sender, ProxyRequestEntry request)
    {
        switch (request.Outcome)
        {
            case ProxyRequestOutcome.Denied:
                _logger.LogWarning("Proxy request denied: {ClientIp} {Method} {Destination} - {StatusCode}: {Reason}",
                    request.ClientIp, request.Method, request.Destination, request.StatusCode, request.ErrorMessage);
                return;
            case ProxyRequestOutcome.Failed:
                _logger.LogWarning("Proxy request failed: {ClientIp} {Method} {Destination} - {StatusCode}: {Reason}",
                    request.ClientIp, request.Method, request.Destination, request.StatusCode, request.ErrorMessage);
                return;
        }

        if (!_requestLoggingEnabled)
        {
            return;
        }

        _logger.LogInformation("Proxy request: {ClientIp} {Method} {Destination} - {StatusCode}",
            request.ClientIp, request.Method, request.Destination, request.StatusCode);
    }

    private async Task<IpcMessage> HandleIpcMessageAsync(IpcMessage request)
    {
        try
        {
            var clientIdentity = request.ClientIdentity ?? IpcClientIdentity.Unknown;
            if (_securityValidator is not null && !_securityValidator.IsAuthorized(clientIdentity, request.Type, out var failureReason))
            {
                return Error(request, failureReason ?? "Access denied: Unauthorized IPC caller.");
            }

            if (MutatingCommands.Contains(request.Type))
            {
                return await DispatchMutatingAsync(request);
            }

            return await DispatchAsync(request);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling IPC request {RequestType}.", request.Type);
            return Error(request, ex.Message);
        }
    }

    private async Task<IpcMessage> DispatchMutatingAsync(IpcMessage request)
    {
        await _mutationGate.WaitAsync();
        try
        {
            if (_shuttingDown)
            {
                return Error(request, "The service is shutting down.");
            }

            if (_recentCommands.TryGet(request.CorrelationId, request.Type, out var earlier))
            {
                _logger.LogWarning("IPC command {Command} was repeated (correlation {CorrelationId}); returning the earlier result without applying it again.",
                    request.Type, request.CorrelationId);
                return earlier;
            }

            var result = await DispatchAsync(request);
            _recentCommands.Store(request.CorrelationId, request.Type, result);
            return result;
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private async Task<IpcMessage> DispatchAsync(IpcMessage request)
    {
        return request.Type switch
        {
            IpcMessageTypes.GetStatus => HandleGetStatus(request),
            IpcMessageTypes.StartProxy => await HandleStartProxyAsync(request),
            IpcMessageTypes.StopProxy => await HandleStopProxyAsync(request),
            IpcMessageTypes.RestartProxy => await HandleRestartProxyAsync(request),
            IpcMessageTypes.GetConfiguration => await HandleGetConfigurationAsync(request),
            IpcMessageTypes.UpdateConfiguration => await HandleUpdateConfigurationAsync(request),
            IpcMessageTypes.UpdateConfigurationWithUpstreamPassword => await HandleConfigurationAndPasswordAsync(request),
            IpcMessageTypes.GetRecentRequests => HandleGetRecentRequests(request),
            IpcMessageTypes.GetNetworkInterfaces => await HandleGetNetworkInterfacesAsync(request),
            IpcMessageTypes.GetFirewallStatus => await HandleGetFirewallStatusAsync(request),
            IpcMessageTypes.ApplyFirewallRule => await HandleApplyFirewallRuleAsync(request),
            IpcMessageTypes.RemoveFirewallRule => await HandleRemoveFirewallRuleAsync(request),
            IpcMessageTypes.RunDiagnostics => await HandleRunDiagnosticsAsync(request),
            IpcMessageTypes.RunInternetTest => await HandleRunInternetTestAsync(request),
            IpcMessageTypes.GetSecurityAudit => await HandleGetSecurityAuditAsync(request),
            IpcMessageTypes.GetBackups => HandleGetBackups(request),
            IpcMessageTypes.BackupConfiguration => await HandleBackupConfigurationAsync(request),
            IpcMessageTypes.RestoreConfiguration => await HandleRestoreConfigurationAsync(request),
            IpcMessageTypes.UpdateUpstreamProxy => await HandleUpdateUpstreamProxyAsync(request),
            _ => Error(request, "Unknown management request.")
        };
    }

    private IpcMessage HandleGetStatus(IpcMessage request)
    {
        // The engine only knows its own state; whether a start is being retried, and why the last one failed, is
        // supervision state. Without it a client could only show "Stopped" while the service is busy retrying.
        var status = _proxyEngine.GetStatus();
        var supervision = _supervisor.State;
        status.DesiredRunning = supervision.DesiredRunning;
        status.StartRetryPending = supervision.StartRetryPending;
        status.FailedStartAttempts = supervision.FailedStartAttempts;
        status.NextStartAttempt = supervision.NextStartAttempt;
        status.LastStartError = supervision.LastStartError;
        status.ConfigurationError = _configurationError;
        try
        {
            var discovery = _discoveryService.GetStatus();
            status.DiscoveryRunning = discovery.IsRunning;
            status.DiscoveryPort = discovery.Port;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Discovery status unavailable.");
        }

        status.Platform = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
        return JsonResponse(request, IpcMessageTypes.StatusResponse, status);
    }

    // The three lifecycle handlers run under _mutationGate (DispatchMutatingAsync), which is what the supervisor's
    // "caller holds the gate" methods require. Each is an explicit operator decision, so it also settles the open
    // AutoStartProxy question of a service that started without a readable configuration.
    private async Task<IpcMessage> HandleStartProxyAsync(IpcMessage request)
    {
        _awaitingValidConfiguration = false;
        _supervisor.SetDesiredRunning(true);
        var status = _proxyEngine.GetStatus();
        if (status.State is ProxyState.Running or ProxyState.Starting)
        {
            return Success(request, "Proxy is already running.");
        }

        // A failure is reported to the caller; with AutoRestartOnFailure the supervisor keeps retrying in the background.
        await _supervisor.StartNowAsync(CancellationToken.None);
        return Success(request, "Proxy started.");
    }

    private async Task<IpcMessage> HandleStopProxyAsync(IpcMessage request)
    {
        // Recorded first: a deliberate stop is never undone by supervision.
        _awaitingValidConfiguration = false;
        _supervisor.SetDesiredRunning(false);
        await TryStopDiscoveryAsync("Error stopping discovery service on proxy stop.");
        await _proxyEngine.StopAsync();
        return Success(request, "Proxy stopped.");
    }

    private async Task<IpcMessage> HandleRestartProxyAsync(IpcMessage request)
    {
        await TryStopDiscoveryAsync("Error stopping discovery service on proxy restart.");

        if (IsEngineActive())
        {
            await _proxyEngine.StopAsync();
        }

        _awaitingValidConfiguration = false;
        _supervisor.SetDesiredRunning(true);
        await _supervisor.StartNowAsync(CancellationToken.None);
        return Success(request, "Proxy restarted.");
    }

    private async Task<IpcMessage> HandleGetConfigurationAsync(IpcMessage request)
    {
        ProxyConfiguration configuration;
        try
        {
            configuration = await _configManager.LoadAsync();
        }
        catch (ConfigurationUnreadableException ex)
        {
            // The management app edits what this returns and sends the whole configuration back, so answering with an
            // error would leave no way to repair the file from the app. It gets the closed defaults a fresh install
            // starts with; the status and the security audit say that the stored file is unreadable.
            _configurationError = ex.Message;
            if (!string.Equals(_reportedConfigurationError, ex.Message, StringComparison.Ordinal))
            {
                _reportedConfigurationError = ex.Message;
                _logger.LogWarning("config.json is unreadable; management clients are shown the closed default configuration until a valid one is applied. {Reason}", ex.Message);
            }

            configuration = ClosedConfiguration();
        }

        return JsonResponse(request, IpcMessageTypes.ConfigurationResponse, MaskSecrets(configuration));
    }

    /// <summary>
    /// Management clients never receive the stored upstream password ciphertext, only a placeholder. Sending the
    /// placeholder back unchanged keeps the stored value.
    /// </summary>
    private ProxyConfiguration MaskSecrets(ProxyConfiguration configuration)
    {
        var copy = JsonSerializer.Deserialize<ProxyConfiguration>(JsonSerializer.Serialize(configuration, _jsonOptions), _jsonOptions)
                   ?? new ProxyConfiguration();
        copy.UpstreamProxy ??= new UpstreamProxySettings();
        copy.UpstreamProxy.ProtectedPassword = ConfigurationSecrets.Mask(copy.UpstreamProxy.ProtectedPassword);

        return copy;
    }

    private async Task<IpcMessage> HandleConfigurationAndPasswordAsync(IpcMessage request)
    {
        using var enclosing = JsonDocument.Parse(request.Payload ?? "{}");
        var root = enclosing.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("configuration", out var configuration)
            || configuration.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("upstreamPassword", out var passwordValue)
            || passwordValue.ValueKind != JsonValueKind.String
            || passwordValue.GetString() is not { Length: > 0 } password)
        {
            return Error(request, "A configuration and a replacement upstream password are required.");
        }

        return await HandleUpdateConfigurationAsync(request, configuration.GetRawText(), password);
    }

    private async Task<IpcMessage> HandleUpdateConfigurationAsync(IpcMessage request,
        string? configurationPayload = null, string? upstreamPassword = null)
    {
        var payload = configurationPayload ?? request.Payload;
        if (string.IsNullOrWhiteSpace(payload))
        {
            return Error(request, "A configuration payload is required.");
        }

        // PX-03, for the management channel: a payload without an explicit client access mode would deserialize to the
        // model default AllowAll. It is refused rather than guessed (the management app always sends the mode).
        if (!HasClientAccessMode(payload))
        {
            return Error(request, "The configuration payload has no clientAccess.mode. It was not applied, so that a partial configuration cannot open the proxy to every client.");
        }

        var updatedConfiguration = JsonSerializer.Deserialize<ProxyConfiguration>(payload, _jsonOptions);
        if (updatedConfiguration is null)
        {
            return Error(request, "The configuration payload is invalid.");
        }

        // Null when config.json is unreadable: there is nothing to compare with or keep, and the file is replaced.
        ProxyConfiguration? previousConfiguration;
        try
        {
            previousConfiguration = await _configManager.LoadAsync();
        }
        catch (ConfigurationUnreadableException ex)
        {
            _configurationError = ex.Message;
            previousConfiguration = null;
        }

        if (updatedConfiguration.UpstreamProxy?.ProtectedPassword == ConfigurationSecrets.UnchangedSentinel)
        {
            // An unreadable file has no password to keep; the placeholder then resolves to none.
            updatedConfiguration.UpstreamProxy.ProtectedPassword =
                ConfigurationSecrets.Resolve(updatedConfiguration.UpstreamProxy.ProtectedPassword, previousConfiguration?.UpstreamProxy?.ProtectedPassword);
        }

        var validationErrors = _configManager.Validate(updatedConfiguration);
        if (validationErrors.Count > 0)
        {
            return Error(request, string.Join(" ", validationErrors));
        }

        if (upstreamPassword is not null)
        {
            if (updatedConfiguration.UpstreamProxy is not { Mode: UpstreamProxyMode.Manual } upstream)
                return Error(request, "A replacement password requires a manual upstream proxy.");
            if (_dataProtector is null)
                return Error(request, "The service has no data protector. No changes were applied.");

            try
            {
                upstream.ProtectedPassword = _dataProtector.Protect(upstreamPassword);
            }
            catch
            {
                // Preserve the old configuration if the new password cannot be protected.
                return Error(request, "The service could not protect the upstream password. No changes were applied.");
            }
        }

        // The backup copies the file byte for byte, so an unreadable config.json is preserved here before it is replaced.
        string backupPath;
        try
        {
            backupPath = await _configManager.BackupAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Configuration apply cancelled because the pre-change backup could not be created.");
            return Error(request, "Could not create a configuration backup. No changes were applied.");
        }

        var wasRunning = _proxyEngine.GetStatus().State == ProxyState.Running;
        var requiresRestart = previousConfiguration is null || RequiresProxyRestart(previousConfiguration, updatedConfiguration);

        _logger.LogInformation("[DIAG] ProxyConfigurationApplyStarted ListenMode={Mode} AdapterName={Adapter} ListenAddress={ListenAddress} Port={Port} RequiresRestart={RequiresRestart}",
            updatedConfiguration.Listener.Mode, updatedConfiguration.Listener.AdapterName, updatedConfiguration.Listener.ListenAddress, updatedConfiguration.Listener.Port, requiresRestart);

        try
        {
            if (wasRunning && requiresRestart)
            {
                await _proxyEngine.StopAsync();
            }

            if (requiresRestart || !wasRunning)
            {
                await ValidateRuntimeConfigurationAsync(updatedConfiguration, CancellationToken.None);
            }
            await _configManager.SaveAsync(updatedConfiguration);
            _acl.Refresh(updatedConfiguration);
            ApplyServiceSettings(updatedConfiguration);
            await ConfigureFirewallAsync(updatedConfiguration, CancellationToken.None);

            if (previousConfiguration is null)
            {
                _logger.LogWarning("The unreadable configuration file was replaced by the configuration applied over the management channel. The unreadable file was kept as {BackupPath}.", backupPath);
                _configurationError = null;
                _reportedConfigurationError = null;
            }

            if (wasRunning && requiresRestart)
            {
                await _proxyEngine.StartAsync(updatedConfiguration);
                if (_proxyEngine.GetStatus().State != ProxyState.Running)
                {
                    throw new InvalidOperationException("Proxy engine did not enter the Running state after configuration apply.");
                }
            }

            if (_awaitingValidConfiguration)
            {
                // The service started without a readable configuration: this is the first one it can trust, so its
                // AutoStartProxy decides, as it would have at service start. The supervisor's next pass starts the proxy.
                _awaitingValidConfiguration = false;
                _supervisor.SetDesiredRunning(updatedConfiguration.Service.AutoStartProxy);
            }

            // A proxy that should run but is waiting out a failed start retries at once with the new settings.
            _supervisor.NotifyConfigurationChanged();
            return Success(request, requiresRestart
                ? "Configuration applied and proxy restarted."
                : "Configuration applied.");
        }
        catch (Exception ex)
        {
            _supervisor.NotifyConfigurationChanged();
            if (previousConfiguration is null)
            {
                // Restoring would put the unreadable file back and fail on it again. Nothing was written unless
                // SaveAsync itself completed, in which case the new configuration is in place and stays.
                _logger.LogError(ex, "[DIAG] ConfigurationApplyFailed (the stored configuration was unreadable; its copy is {BackupPath}) Reason={Reason}", backupPath, ex.Message);
                return Error(request, $"Configuration apply failed: {ex.Message} The previous configuration file was unreadable; a copy of it is at {backupPath}.");
            }

            _logger.LogError(ex, "[DIAG] ConfigurationApplyFailed RestoringBackup={BackupPath} Reason={Reason}", backupPath, ex.Message);
            try
            {
                var restoredConfiguration = await _configManager.RestoreAsync(backupPath);
                _acl.Refresh(restoredConfiguration);
                ApplyServiceSettings(restoredConfiguration);
                await ConfigureFirewallAsync(restoredConfiguration, CancellationToken.None);
                if (wasRunning && requiresRestart)
                {
                    await _proxyEngine.StartAsync(restoredConfiguration);
                }

                return Error(request, $"Configuration apply failed and the previous configuration was restored: {ex.Message}");
            }
            catch (Exception restoreException)
            {
                _logger.LogCritical(restoreException, "[DIAG] ConfigurationRestoreFailed after an apply error.");
                return Error(request, $"Configuration apply failed and automatic restore failed: {ex.Message}");
            }
        }
    }

    /// <summary>Whether the payload states <c>clientAccess.mode</c> (camelCase, as the payload is deserialized).</summary>
    private static bool HasClientAccessMode(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("clientAccess", out var clientAccess) &&
                   clientAccess.ValueKind == JsonValueKind.Object &&
                   clientAccess.TryGetProperty("mode", out var mode) &&
                   mode.ValueKind != JsonValueKind.Null;
        }
        catch (JsonException)
        {
            // Reported by the deserializer with its own message.
            return true;
        }
    }

    private IpcMessage HandleGetRecentRequests(IpcMessage request)
        => JsonResponse(request, IpcMessageTypes.RecentRequestsResponse, _proxyEngine.GetRecentRequests(100));

    private async Task<IpcMessage> HandleGetNetworkInterfacesAsync(IpcMessage request)
    {
        var interfaces = await _networkDiscovery.GetInterfacesAsync();
        return JsonResponse(request, IpcMessageTypes.NetworkInterfacesResponse, interfaces);
    }

    private async Task<IpcMessage> HandleGetFirewallStatusAsync(IpcMessage request)
    {
        var status = await _firewallManager.GetStatusAsync(FirewallRuleNames.ManagedRule);
        return JsonResponse(request, IpcMessageTypes.FirewallStatusResponse, status);
    }

    private async Task<IpcMessage> HandleApplyFirewallRuleAsync(IpcMessage request)
    {
        if (_firewallManager is IUnmanagedFirewall unmanaged)
        {
            // Nothing would be applied: say so rather than flipping Firewall.RuleEnabled and reporting success.
            return Error(request, unmanaged.NotManagedReason);
        }

        var configuration = await _configManager.LoadAsync();
        configuration.Firewall.RuleEnabled = true;
        await _configManager.SaveAsync(configuration);
        await ConfigureFirewallAsync(configuration, CancellationToken.None);
        return Success(request, "Firewall rule created or updated.");
    }

    private async Task<IpcMessage> HandleRemoveFirewallRuleAsync(IpcMessage request)
    {
        if (_firewallManager is IUnmanagedFirewall unmanaged)
        {
            return Error(request, unmanaged.NotManagedReason);
        }

        var configuration = await _configManager.LoadAsync();
        configuration.Firewall.RuleEnabled = false;
        await _configManager.SaveAsync(configuration);
        await _firewallManager.RemoveRuleAsync(FirewallRuleNames.ManagedRule);
        await _firewallManager.RemoveRuleAsync(FirewallRuleNames.DiscoveryRule);
        return Success(request, "Firewall rule removed.");
    }

    private async Task<IpcMessage> HandleRunDiagnosticsAsync(IpcMessage request)
    {
        var results = await _diagnostics.RunAllAsync();
        return JsonResponse(request, IpcMessageTypes.DiagnosticsResponse, results);
    }

    private async Task<IpcMessage> HandleRunInternetTestAsync(IpcMessage request)
    {
        var configuration = await _configManager.LoadAsync();
        var result = await _internetTester.RunTestAsync(configuration);
        return new IpcMessage
        {
            Type = IpcMessageTypes.InternetTestResponse,
            CorrelationId = request.CorrelationId,
            Payload = result
        };
    }

    private async Task<IpcMessage> HandleGetSecurityAuditAsync(IpcMessage request)
    {
        try
        {
            var configuration = await _configManager.LoadAsync();
            return JsonResponse(request, IpcMessageTypes.SecurityAuditResponse, _securityAuditor.Audit(configuration));
        }
        catch (ConfigurationUnreadableException ex)
        {
            // Auditing the closed defaults would report a healthy configuration that does not exist. The audit says
            // what is actually wrong, with the existing "configuration invalid" check so every client can show it.
            _configurationError = ex.Message;
            var audit = new SecurityAudit();
            audit.Checks.Add(new SecurityCheck
            {
                Id = "SEC007",
                Name = "Configuration valid",
                Description = "Configuration must pass all validation checks.",
                Passed = false,
                Level = SecurityLevel.Critical,
                Message = "Sec.Check.Sec007.MsgFail",
                MessageArgs = new[] { "1", $"{ex.Message} The proxy stays stopped until a valid configuration is applied." },
                Remediation = "Sec.Check.Sec007.Fix"
            });
            return JsonResponse(request, IpcMessageTypes.SecurityAuditResponse, audit);
        }
    }

    private IpcMessage HandleGetBackups(IpcMessage request)
    {
        var backups = _configManager.GetBackups()
            .Select(path => new FileInfo(path))
            .Where(file => file.Exists)
            .Select(file => new ConfigurationBackupInfo
            {
                Name = file.Name,
                CreatedAt = file.LastWriteTimeUtc,
                SizeBytes = file.Length
            })
            .ToList();
        return JsonResponse(request, IpcMessageTypes.BackupsResponse, backups);
    }

    private async Task<IpcMessage> HandleBackupConfigurationAsync(IpcMessage request)
    {
        var path = await _configManager.BackupAsync();
        return Success(request, $"Configuration backed up as {Path.GetFileName(path)}.");
    }

    /// <summary>
    /// Applies a backup through the same path as <see cref="IpcMessageTypes.UpdateConfiguration"/> (validation, a
    /// backup of the current file, engine restart when needed, rollback on failure). Only a file name from the backup
    /// folder is accepted: the service runs privileged and must not be made to read arbitrary files.
    /// </summary>
    private async Task<IpcMessage> HandleRestoreConfigurationAsync(IpcMessage request)
    {
        var name = request.Payload?.Trim();
        if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name) || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return Error(request, "Name a backup file from the backup list (a file name such as config_backup_20261116_101500_000.json, no folder).");
        }

        var match = _configManager.GetBackups().FirstOrDefault(path => string.Equals(Path.GetFileName(path), name, StringComparison.Ordinal));
        if (match is null)
        {
            return Error(request, $"No backup named {name} exists.");
        }

        string normalized;
        try
        {
            var json = await File.ReadAllTextAsync(match);
            var configuration = JsonSerializer.Deserialize<ProxyConfiguration>(json, TolerantReadOptions)
                                ?? throw new JsonException("The backup holds no configuration.");
            using var document = JsonDocument.Parse(json);
            if (!(document.RootElement.TryGetProperty("clientAccess", out var access) && access.ValueKind == JsonValueKind.Object &&
                  access.TryGetProperty("mode", out _)))
            {
                // PX-03, as for a file being loaded: no stated mode means AllowList.
                configuration.ClientAccess ??= new ClientAccessSettings();
                configuration.ClientAccess.Mode = ClientAccessMode.AllowList;
            }

            normalized = JsonSerializer.Serialize(configuration, _jsonOptions);
        }
        catch (JsonException ex)
        {
            return Error(request, $"The backup {name} cannot be read: {ex.Message}");
        }

        var result = await HandleUpdateConfigurationAsync(new IpcMessage
        {
            Type = IpcMessageTypes.UpdateConfiguration,
            CorrelationId = request.CorrelationId,
            Payload = normalized,
            ClientIdentity = request.ClientIdentity
        });

        if (result.Type == IpcMessageTypes.Success)
        {
            _logger.LogInformation("Configuration restored from backup {Backup}.", name);
            return Success(request, $"Configuration restored from {name}. {result.Payload}");
        }

        return result;
    }

    /// <summary>
    /// The upstream proxy, with its password protected here by the service's own data protector (DPAPI on Windows,
    /// the AES-GCM key file on Linux/macOS). A management client then never needs the protection key, which on Unix
    /// only the service account can read.
    /// </summary>
    private async Task<IpcMessage> HandleUpdateUpstreamProxyAsync(IpcMessage request)
    {
        UpstreamProxyUpdate? update;
        try
        {
            update = string.IsNullOrWhiteSpace(request.Payload) ? null : JsonSerializer.Deserialize<UpstreamProxyUpdate>(request.Payload, TolerantReadOptions);
        }
        catch (JsonException)
        {
            update = null;
        }

        if (update is null)
        {
            return Error(request, "The upstream proxy payload is invalid.");
        }

        ProxyConfiguration configuration;
        try
        {
            configuration = await _configManager.LoadAsync();
        }
        catch (ConfigurationUnreadableException ex)
        {
            return Error(request, $"config.json cannot be read ({ex.Message}); apply or restore a complete configuration first.");
        }

        configuration.UpstreamProxy ??= new UpstreamProxySettings();
        var upstream = configuration.UpstreamProxy;
        upstream.Mode = update.Mode;
        if (update.Mode == UpstreamProxyMode.Direct)
        {
            upstream.Host = null;
            upstream.Username = null;
            upstream.ProtectedPassword = null;
        }
        else
        {
            upstream.Host = update.Host;
            upstream.Port = update.Port;
            upstream.Username = string.IsNullOrWhiteSpace(update.Username) ? null : update.Username;
            if (!update.KeepPassword)
            {
                if (string.IsNullOrEmpty(update.Password))
                {
                    upstream.ProtectedPassword = null;
                }
                else if (_dataProtector is null)
                {
                    return Error(request, "The service has no data protector; the password was not changed.");
                }
                else
                {
                    upstream.ProtectedPassword = _dataProtector.Protect(update.Password);
                }
            }
        }

        return await HandleUpdateConfigurationAsync(new IpcMessage
        {
            Type = IpcMessageTypes.UpdateConfiguration,
            CorrelationId = request.CorrelationId,
            Payload = JsonSerializer.Serialize(configuration, _jsonOptions),
            ClientIdentity = request.ClientIdentity
        });
    }

    // Called by the supervisor under the gate, with the configuration it has just loaded from the file.
    private async Task StartEngineAsync(ProxyConfiguration configuration, CancellationToken cancellationToken)
    {
        // The file was readable this time (hand-repaired, or replaced over the pipe).
        _configurationError = null;
        _reportedConfigurationError = null;
        _awaitingValidConfiguration = false;
        ApplyServiceSettings(configuration);
        await ValidateRuntimeConfigurationAsync(configuration, cancellationToken);
        await ConfigureFirewallAsync(configuration, cancellationToken);
        _acl.Refresh(configuration);
        await _proxyEngine.StartAsync(configuration, cancellationToken);
    }

    /// <summary>The configuration a fresh install starts with: AllowList with nobody on it.</summary>
    private static ProxyConfiguration ClosedConfiguration()
    {
        var configuration = new ProxyConfiguration();
        configuration.ClientAccess.Mode = ClientAccessMode.AllowList;
        return configuration;
    }

    /// <summary>Settings the service itself applies, without the engine: request logging and the log level.</summary>
    private void ApplyServiceSettings(ProxyConfiguration configuration)
    {
        _requestLoggingEnabled = configuration.Logging?.RequestLoggingEnabled ?? true;
        ApplyMinimumLogLevel(configuration);
    }

    /// <summary>
    /// <c>Logging.MinimumLevel</c> takes effect at once, so an operator can switch to Debug to trace connections and
    /// back without restarting the service. Retention and size limits belong to the file sink and still need a restart.
    /// </summary>
    private void ApplyMinimumLogLevel(ProxyConfiguration configuration)
    {
        if (_levelSwitch is null)
        {
            return;
        }

        var level = Enum.Parse<LogEventLevel>(LoggingPolicy.NormalizeMinimumLevel(configuration.Logging));
        var previous = _levelSwitch.MinimumLevel;
        if (level == previous)
        {
            return;
        }

        // Written on the more verbose side of the change, so the line itself is not filtered out by it.
        if (level < previous)
        {
            _levelSwitch.MinimumLevel = level;
        }

        _logger.LogInformation("Minimum log level changed from {Previous} to {Level}.", previous, level);
        _levelSwitch.MinimumLevel = level;
    }

    private bool IsEngineActive()
        => _proxyEngine.GetStatus().State is ProxyState.Running or ProxyState.Starting or ProxyState.Faulted;

    private async Task TryStopDiscoveryAsync(string failureMessage)
    {
        try
        {
            await _discoveryService.StopAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, failureMessage);
        }
    }

    /// <summary>
    /// Checks the port is free on exactly the addresses the engine will bind (the same resolver), so validation and
    /// binding cannot disagree.
    /// </summary>
    private async Task ValidateRuntimeConfigurationAsync(ProxyConfiguration configuration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidateAddresses = await _listenerAddresses.ResolveAsync(configuration.Listener);
        _logger.LogInformation("[DIAG] ListenAddressResolved Mode={Mode} ResolvedIPs=[{IPList}] TargetPort={Port}",
            configuration.Listener.Mode, string.Join(", ", candidateAddresses), configuration.Listener.Port);

        foreach (var address in candidateAddresses)
        {
            if (!_networkManager.IsPortAvailable(configuration.Listener.Port, address.ToString()))
            {
                throw new InvalidOperationException($"Proxy port {configuration.Listener.Port} is unavailable on {address}.");
            }
        }
    }

    private async Task ConfigureFirewallAsync(ProxyConfiguration configuration, CancellationToken cancellationToken)
    {
        try
        {
            if (!configuration.Firewall.RuleEnabled)
            {
                if (_firewallManager.HasPermission)
                {
                    await _firewallManager.RemoveRuleAsync(FirewallRuleNames.ManagedRule, cancellationToken);
                    await _firewallManager.RemoveRuleAsync(FirewallRuleNames.DiscoveryRule, cancellationToken);
                }
                return;
            }

            if (!_firewallManager.HasPermission)
            {
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update Windows Firewall rule during configuration sync.");
            return;
        }

        // Inbound TCP on the listener port and inbound UDP for discovery, both for this executable only. Each rule is
        // replaced by name, which is also how the single all-protocol rule of 1.0.2 and earlier is narrowed on upgrade,
        // and how a listener port change moves the rule. One failing rule does not keep the other from being applied.
        foreach (var rule in ManagedFirewallRules.Build(configuration, Environment.ProcessPath))
        {
            try
            {
                await _firewallManager.CreateRuleAsync(rule, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update Windows Firewall rule {RuleName} during configuration sync.", rule.Name);
            }
        }
    }

    private static bool RequiresProxyRestart(ProxyConfiguration before, ProxyConfiguration after)
        => PrintPilotProxy.Core.Validation.ConfigurationRestartPolicy.RequiresProxyRestart(before, after);

    private IpcMessage JsonResponse<T>(IpcMessage request, string type, T payload) => new()
    {
        Type = type,
        CorrelationId = request.CorrelationId,
        Payload = JsonSerializer.Serialize(payload, _jsonOptions)
    };

    private static IpcMessage Success(IpcMessage request, string message) => new()
    {
        Type = IpcMessageTypes.Success,
        CorrelationId = request.CorrelationId,
        Payload = message
    };

    private static IpcMessage Error(IpcMessage request, string message) => new()
    {
        Type = IpcMessageTypes.Error,
        CorrelationId = request.CorrelationId,
        Payload = message
    };
}

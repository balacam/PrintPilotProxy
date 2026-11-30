using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintPilotProxy.App.Localization;
using PrintPilotProxy.App.Services;
using PrintPilotProxy.Core.Models;
using PrintPilotProxy.Core.Validation;

namespace PrintPilotProxy.App.ViewModels;

/// <summary>
/// View model for the Network Settings page.
/// Allows selection of listener mode (Auto / All Interfaces / Specific Adapter / Specific IP),
/// proxy port, max connections, and connection timeout.
/// </summary>
public partial class NetworkSettingsViewModel : ObservableObject, IDisposable
{
    private readonly IpcClientService _ipc;
    private readonly IDialogService? _dialogs;
    private readonly AppBehaviorOptions _options;
    private readonly System.ComponentModel.PropertyChangedEventHandler _onLanguageChanged;

    // ─── Listener Mode ───────────────────────────────────────────────────────

    [ObservableProperty] private bool _modeAuto = true;
    [ObservableProperty] private bool _modeAllInterfaces;
    [ObservableProperty] private bool _modeSpecificAdapter = false;
    [ObservableProperty] private bool _modeSpecificIp = false;

    // ─── Adapter selection ───────────────────────────────────────────────────

    public ObservableCollection<AdapterItem> DetectedAdapters { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAdapterSelectionEnabled))]
    private AdapterItem? _selectedAdapter;

    public bool IsAdapterSelectionEnabled => ModeSpecificAdapter && DetectedAdapters.Count > 0;

    // ─── Specific IP ─────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSpecificIpEnabled))]
    private string _specificIpAddress = string.Empty;

    public bool IsSpecificIpEnabled => ModeSpecificIp;

    // ─── Port & Limits ───────────────────────────────────────────────────────

    [ObservableProperty] private string _proxyPort = "3128";
    [ObservableProperty] private string _maxConnections = "1000";
    [ObservableProperty] private string _connectionTimeoutSeconds = "120";

    // ─── Upstream Proxy ──────────────────────────────────────────────────────
    
    [ObservableProperty] private bool _upstreamModeDirect = true;
    [ObservableProperty] private bool _upstreamModeManual = false;
    
    [ObservableProperty] private string _upstreamHost = string.Empty;
    [ObservableProperty] private string _upstreamPort = "8080";
    [ObservableProperty] private string _upstreamUsername = string.Empty;
    [ObservableProperty] private string _upstreamPassword = string.Empty;

    // ─── UI state ────────────────────────────────────────────────────────────

    [ObservableProperty] private bool _isBusy = false;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool _statusIsError = false;
    [ObservableProperty] private bool _isDirty = false;

    // ─── Security & Access ───────────────────────────────────────────────────

    [ObservableProperty] private bool _allowAllDestinationPorts = true;
    [ObservableProperty] private string _allowedDestinationPortsText = "80, 443";

    [ObservableProperty] private bool _clientAccessAllowAll = true;
    [ObservableProperty] private bool _clientAccessAllowList = false;

    private ProxyConfiguration? _originalConfig;

    public NetworkSettingsViewModel(IpcClientService ipc, IDialogService? dialogs = null, AppBehaviorOptions? options = null)
    {
        _ipc = ipc;
        _dialogs = dialogs;
        _options = options ?? AppBehaviorOptions.AsReleased;
        _onLanguageChanged = (_, _) => _ = LoadAsync();
        LocalizationService.Instance.PropertyChanged += _onLanguageChanged;
        _ = LoadAsync();
    }

    /// <summary>Stops reloading on language changes once the page is left (the main view model disposes it).</summary>
    public void Dispose() => LocalizationService.Instance.PropertyChanged -= _onLanguageChanged;

    // ─── Mode radio helpers ──────────────────────────────────────────────────

    partial void OnModeAutoChanged(bool value)
    {
        if (value) { ModeAllInterfaces = false; ModeSpecificAdapter = false; ModeSpecificIp = false; }
        OnPropertyChanged(nameof(IsAdapterSelectionEnabled));
        OnPropertyChanged(nameof(IsSpecificIpEnabled));
        IsDirty = true;
    }

    partial void OnModeAllInterfacesChanged(bool value)
    {
        if (value) { ModeAuto = false; ModeSpecificAdapter = false; ModeSpecificIp = false; }
        IsDirty = true;
    }

    partial void OnModeSpecificAdapterChanged(bool value)
    {
        if (value) { ModeAuto = false; ModeAllInterfaces = false; ModeSpecificIp = false; }
        OnPropertyChanged(nameof(IsAdapterSelectionEnabled));
        OnPropertyChanged(nameof(IsSpecificIpEnabled));
        IsDirty = true;
    }

    partial void OnModeSpecificIpChanged(bool value)
    {
        if (value) { ModeAuto = false; ModeAllInterfaces = false; ModeSpecificAdapter = false; }
        OnPropertyChanged(nameof(IsAdapterSelectionEnabled));
        OnPropertyChanged(nameof(IsSpecificIpEnabled));
        IsDirty = true;
    }

    partial void OnProxyPortChanged(string value) => IsDirty = true;
    partial void OnMaxConnectionsChanged(string value) => IsDirty = true;
    partial void OnConnectionTimeoutSecondsChanged(string value) => IsDirty = true;
    partial void OnSpecificIpAddressChanged(string value) => IsDirty = true;
    partial void OnSelectedAdapterChanged(AdapterItem? value) => IsDirty = true;
    partial void OnAllowAllDestinationPortsChanged(bool value) => IsDirty = true;
    partial void OnAllowedDestinationPortsTextChanged(string value) => IsDirty = true;
    
    partial void OnUpstreamModeDirectChanged(bool value)
    {
        if (value) UpstreamModeManual = false;
        IsDirty = true;
    }
    partial void OnUpstreamModeManualChanged(bool value)
    {
        if (value) UpstreamModeDirect = false;
        IsDirty = true;
    }
    partial void OnUpstreamHostChanged(string value) => IsDirty = true;
    partial void OnUpstreamPortChanged(string value) => IsDirty = true;
    partial void OnUpstreamUsernameChanged(string value) => IsDirty = true;
    partial void OnUpstreamPasswordChanged(string value) => IsDirty = true;

    partial void OnClientAccessAllowAllChanged(bool value)
    {
        if (value) ClientAccessAllowList = false;
        IsDirty = true;
    }
    partial void OnClientAccessAllowListChanged(bool value)
    {
        if (value) ClientAccessAllowAll = false;
        IsDirty = true;
    }

    // ─── Load ────────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task LoadAsync()
    {
        try
        {
            IsBusy = true;
            StatusMessage = string.Empty;

            // Load adapters from service
            var interfaces = await _ipc.GetNetworkInterfacesAsync();
            DetectedAdapters.Clear();
            foreach (var ni in interfaces)
            {
                foreach (var addrStr in ni.Addresses)
                {
                    DetectedAdapters.Add(new AdapterItem
                    {
                        DisplayName = $"{ni.Name}  –  {addrStr}  ({(ni.IsPrivate ? LocalizationService.Instance["Common.Private"] : LocalizationService.Instance["Common.Public"])})",
                        InterfaceName = ni.Name,
                        IpAddress = addrStr
                    });
                }
            }

            // Load current config
            _originalConfig = await _ipc.GetConfigurationAsync();
            if (_originalConfig == null)
            {
                SetStatus(LocalizationService.Instance["Net.Msgs.LoadFailed"], isError: true);
                return;
            }

            ApplyConfigToUi(_originalConfig);
            IsDirty = false;
        }
        catch (Exception ex)
        {
            SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.LoadError", ex.Message), isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyConfigToUi(ProxyConfiguration config)
    {
        ModeAuto = config.Listener.Mode == ListenerMode.Auto;
        ModeAllInterfaces = config.Listener.Mode == ListenerMode.AllInterfaces;
        ModeSpecificAdapter = config.Listener.Mode == ListenerMode.SpecificAdapter;
        ModeSpecificIp = config.Listener.Mode == ListenerMode.SpecificAddress;

        SelectedAdapter = null;
        if (ModeSpecificAdapter)
        {
            // A stored adapter name wins over the (DHCP-dependent) address, so the selection survives a round trip.
            var match = (config.Listener.Mode == ListenerMode.SpecificAdapter && !string.IsNullOrWhiteSpace(config.Listener.AdapterName)
                    ? DetectedAdapters.FirstOrDefault(a => string.Equals(a.InterfaceName, config.Listener.AdapterName, StringComparison.OrdinalIgnoreCase))
                    : null)
                ?? DetectedAdapters.FirstOrDefault(a => a.IpAddress == config.Listener.ListenAddress);
            SelectedAdapter = match;
        }

        SpecificIpAddress = config.Listener.ListenAddress ?? string.Empty;
        ProxyPort = config.Listener.Port.ToString();
        MaxConnections = config.Listener.MaxConnections.ToString();
        ConnectionTimeoutSeconds = config.Listener.ConnectionTimeoutSeconds.ToString();

        AllowAllDestinationPorts = !config.Security.DestinationPortRestrictionsEnabled;
        AllowedDestinationPortsText = string.Join(", ", config.Security.AllowedDestinationPorts);

        ClientAccessAllowAll = config.ClientAccess.Mode == ClientAccessMode.AllowAll;
        ClientAccessAllowList = config.ClientAccess.Mode == ClientAccessMode.AllowList;

        if (config.UpstreamProxy.Mode == UpstreamProxyMode.Manual)
        {
            UpstreamModeManual = true;
            UpstreamModeDirect = false;
        }
        else
        {
            UpstreamModeDirect = true;
            UpstreamModeManual = false;
        }
        UpstreamHost = config.UpstreamProxy.Host ?? string.Empty;
        UpstreamPort = config.UpstreamProxy.Port.ToString();
        UpstreamUsername = config.UpstreamProxy.Username ?? string.Empty;
        UpstreamPassword = string.IsNullOrEmpty(config.UpstreamProxy.ProtectedPassword) ? string.Empty : ConfigurationSecrets.UnchangedSentinel;
    }

    // ─── Validate ────────────────────────────────────────────────────────────

    [RelayCommand]
    private void Reset()
    {
        if (_originalConfig != null)
        {
            ApplyConfigToUi(_originalConfig);
            IsDirty = false;
            SetStatus(LocalizationService.Instance["Net.Msgs.ResetDone"], isError: false);
        }
    }

    // ─── Apply ───────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task ApplyAsync()
    {
        try
        {
            IsBusy = true;
            StatusMessage = string.Empty;

            // ── Validate port ──
            if (!int.TryParse(ProxyPort, out var port) || !NetworkValidator.IsValidPort(port))
            {
                SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.PortInvalid", ProxyPort), isError: true);
                return;
            }

            if (!int.TryParse(MaxConnections, out var maxConn) || maxConn < 1 || maxConn > 100000)
            {
                SetStatus(LocalizationService.Instance["Net.Msgs.MaxConnectionsInvalid"], isError: true);
                return;
            }

            if (!int.TryParse(ConnectionTimeoutSeconds, out var timeout) || timeout < 1 || timeout > 3600)
            {
                SetStatus(LocalizationService.Instance["Net.Msgs.TimeoutInvalid"], isError: true);
                return;
            }

            // ── Resolve listen address ──
            ListenerMode mode;
            string? listenAddress = null;

            if (ModeAuto)
            {
                mode = ListenerMode.Auto;
            }
            else if (ModeAllInterfaces)
            {
                mode = ListenerMode.AllInterfaces;
            }
            else if (ModeSpecificAdapter)
            {
                if (SelectedAdapter == null)
                {
                    SetStatus(LocalizationService.Instance["Net.Msgs.SelectAdapter"], isError: true);
                    return;
                }
                // Keep the adapter mode: the service resolves the adapter's current address when it starts (DHCP-aware).
                mode = ListenerMode.SpecificAdapter;
                listenAddress = SelectedAdapter.IpAddress;
            }
            else // ModeSpecificIp
            {
                var trimmed = SpecificIpAddress.Trim();
                if (!NetworkValidator.IsValidListenAddress(trimmed))
                {
                    SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.IpInvalid", trimmed), isError: true);
                    return;
                }

                // Verify the IP actually exists on this machine
                if (!IsIpAssignedLocally(trimmed, out var allLocalIps))
                {
                    SetStatus(
                        LocalizationService.Instance.GetFormat("Net.Msgs.IpNotLocal", trimmed, string.Join(", ", allLocalIps)),
                        isError: true);
                    return;
                }

                mode = ListenerMode.SpecificAddress;
                listenAddress = trimmed;
            }

            // ── Build updated config ──
            var current = await _ipc.GetConfigurationAsync();
            if (current == null)
            {
                SetStatus(LocalizationService.Instance["Net.Msgs.ReadConfigFailed"], isError: true);
                return;
            }

            // Deployed PrintPilot clients connect to a fixed port (3128 by default): moving the listener cuts them off
            // until each one is changed too, so the desktop app asks first.
            if (_options.ConfirmListenerPortChange && _dialogs is not null && current.Listener.Port != port)
            {
                var confirmed = await _dialogs.ConfirmAsync(
                    LocalizationService.Instance["Net.Confirm.PortTitle"],
                    LocalizationService.Instance.GetFormat("Net.Confirm.PortText", current.Listener.Port, port),
                    LocalizationService.Instance["Common.Continue"],
                    LocalizationService.Instance["Common.Cancel"]);
                if (!confirmed)
                {
                    SetStatus(LocalizationService.Instance["Net.Msgs.PortChangeCancelled"], isError: false);
                    return;
                }
            }

            current.Listener.Mode = mode;
            current.Listener.ListenAddress = listenAddress;
            current.Listener.AdapterName = ModeSpecificAdapter ? SelectedAdapter?.InterfaceName : null;
            current.Listener.Port = port;
            current.Listener.MaxConnections = maxConn;
            current.Listener.ConnectionTimeoutSeconds = timeout;

            // ── Update Security & Access ──
            current.Security.DestinationPortRestrictionsEnabled = !AllowAllDestinationPorts;
            var portStrings = AllowedDestinationPortsText.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var ports = new List<int>();
            foreach (var ps in portStrings)
            {
                if (int.TryParse(ps, out var p) && p > 0 && p <= 65535)
                {
                    ports.Add(p);
                }
            }
            if (ports.Any())
            {
                current.Security.AllowedDestinationPorts = ports;
            }

            current.ClientAccess.Mode = ClientAccessAllowAll ? ClientAccessMode.AllowAll : ClientAccessMode.AllowList;

            // ── Update Upstream Proxy ──
            current.UpstreamProxy.Mode = UpstreamModeManual ? UpstreamProxyMode.Manual : UpstreamProxyMode.Direct;
            current.UpstreamProxy.Host = UpstreamModeManual ? UpstreamHost.Trim() : null;
            if (UpstreamModeManual && int.TryParse(UpstreamPort, out var upPort))
            {
                current.UpstreamProxy.Port = upPort;
            }
            current.UpstreamProxy.Username = UpstreamModeManual ? UpstreamUsername.Trim() : null;
            // An empty box or the placeholder keeps the stored password: `current` still carries the service's
            // placeholder, which the service resolves back to the stored value.
            var newPassword = UpstreamModeManual && UpstreamPassword != ConfigurationSecrets.UnchangedSentinel && !string.IsNullOrEmpty(UpstreamPassword)
                ? UpstreamPassword
                : null;
            if (newPassword is not null && OperatingSystem.IsWindows())
            {
                // A new password is protected with machine-scope DPAPI before it leaves the UI, so it never travels
                // over the named pipe in plain text. The service unprotects it with the same scope and entropy.
                try
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(newPassword);
                    var protectedBytes = System.Security.Cryptography.ProtectedData.Protect(bytes, System.Text.Encoding.UTF8.GetBytes("PrintPilotProxy"), System.Security.Cryptography.DataProtectionScope.LocalMachine);
                    current.UpstreamProxy.ProtectedPassword = Convert.ToBase64String(protectedBytes);
                }
                catch (Exception ex)
                {
                    // Without this the old password would be kept silently while the user believes it was changed.
                    SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.PasswordProtectFailed", ex.Message), isError: true);
                    return;
                }
            }
            else if (!UpstreamModeManual)
            {
                current.UpstreamProxy.ProtectedPassword = null;
            }

            current.LastModified = DateTimeOffset.UtcNow;

            // ── Send to service ──
            var (success, message) = newPassword is not null && !OperatingSystem.IsWindows()
                ? await _ipc.UpdateConfigurationWithUpstreamPasswordAsync(current, newPassword)
                : await _ipc.UpdateConfigurationAsync(current);

            if (success)
            {
                if (newPassword is not null)
                {
                    current.UpstreamProxy.ProtectedPassword = ConfigurationSecrets.UnchangedSentinel;
                    UpstreamPassword = ConfigurationSecrets.UnchangedSentinel;
                }
                _originalConfig = current;
                IsDirty = false;
                if (!_options.RestartAfterNetworkApply)
                {
                    SetStatus(LocalizationService.Instance["Net.Msgs.Applied"], isError: false);
                    return;
                }

                var (restarted, restartMessage) = await _ipc.RestartProxyAsync();
                if (restarted)
                {
                    SetStatus(LocalizationService.Instance["Net.Msgs.Applied"], isError: false);
                }
                else
                {
                    SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.ApplyFailed", restartMessage), isError: true);
                }
            }
            else
            {
                SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.ApplyFailed", message), isError: true);
            }
        }
        catch (Exception ex)
        {
            SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.UnexpectedError", ex.Message), isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        try
        {
            IsBusy = true;
            SetStatus(LocalizationService.Instance["Net.Msgs.TestRunning"], isError: false);

            var result = await _ipc.RunInternetTestAsync();
            switch (result)
            {
                case null or "":
                    SetStatus(LocalizationService.Instance["Net.Msgs.TestNoResult"], isError: true);
                    break;
                case "ConnectedDirect":
                    SetStatus(LocalizationService.Instance["Net.Msgs.TestConnectedDirect"], isError: false);
                    break;
                case "ConnectedViaUpstream":
                    SetStatus(LocalizationService.Instance["Net.Msgs.TestConnectedViaUpstream"], isError: false);
                    break;
                default:
                    SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.TestFailed", DescribeTestFailure(result)), isError: true);
                    break;
            }
        }
        catch (Exception ex)
        {
            SetStatus(LocalizationService.Instance.GetFormat("Net.Msgs.TestError", ex.Message), isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Turns a failure code from the service's internet test into a sentence. An unknown code (for example an
    /// error text from the service) is shown as it is.
    /// </summary>
    private static string DescribeTestFailure(string code)
    {
        var key = "Net.Test." + code;
        var text = LocalizationService.Instance[key];
        return text == key ? code : text;
    }

    private static bool IsIpAssignedLocally(string ip, out List<string> allLocalIps)
    {
        allLocalIps = new List<string>();
        try
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            allLocalIps = host.AddressList
                .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                         || a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                .Select(a => a.ToString())
                .ToList();
            allLocalIps.Add("127.0.0.1");
            allLocalIps.Add("0.0.0.0");

            // Also enumerate adapters directly
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    allLocalIps.Add(ua.Address.ToString());
                }
            }

            return allLocalIps.Contains(ip);
        }
        catch
        {
            // If we can't check, allow it (service will validate)
            return true;
        }
    }

    private void SetStatus(string message, bool isError)
    {
        StatusMessage = message;
        StatusIsError = isError;
    }
}

public class AdapterItem
{
    public string DisplayName { get; set; } = string.Empty;
    public string InterfaceName { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public override string ToString() => DisplayName;
}
